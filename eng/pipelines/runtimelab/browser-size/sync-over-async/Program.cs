// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace SyncOverAsync;

internal static class Program
{
    private static int Main()
    {
        byte[] data = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 40_000).Select(i => $"Line {i}: the quick brown fox jumps over the lazy dog {i % 97}\n")));
        bool ok = true;
#if HOST_COMPRESSION
        HostDeflateStream.MeasureWaits();
        ok &= Measure("host (CompressionStream)", data, s => new HostDeflateStream(s, CompressionMode.Compress), s => new HostDeflateStream(s, CompressionMode.Decompress));
#endif
#if NATIVE_COMPRESSION
        ok &= Measure("native (zlib)", data, s => new DeflateStream(s, CompressionLevel.Optimal, leaveOpen: true), s => new DeflateStream(s, CompressionMode.Decompress));
#endif
        Console.WriteLine(ok ? "PASSED" : "FAILED");
        return ok ? 100 : 1;
    }

    private static bool Measure(string name, byte[] data, Func<Stream, Stream> compressor, Func<Stream, Stream> decompressor)
    {
        // The first call includes the one-time costs (JIT of the JS glue, stream setup); the rest are timed.
        byte[] compressed = [];
        byte[] roundTrip = [];
        const int Runs = 10;
        Stopwatch compressTime = new(), decompressTime = new();
        for (int i = 0; i <= Runs; i++)
        {
            if (i == 1) { compressTime.Reset(); decompressTime.Reset(); }
            compressTime.Start();
            MemoryStream output = new();
            using (Stream stream = compressor(output))
            {
                stream.Write(data);
            }
            compressed = output.ToArray();
            compressTime.Stop();

            decompressTime.Start();
            MemoryStream result = new();
            using (Stream stream = decompressor(new MemoryStream(compressed)))
            {
                stream.CopyTo(result);
            }
            roundTrip = result.ToArray();
            decompressTime.Stop();
        }

        bool same = roundTrip.AsSpan().SequenceEqual(data);
        Console.WriteLine($"RESULT name=\"{name}\" input={data.Length} compressed={compressed.Length} compress_ms={compressTime.Elapsed.TotalMilliseconds / Runs:F2} decompress_ms={decompressTime.Elapsed.TotalMilliseconds / Runs:F2} roundtrip={same}");
        return same;
    }
}

#if HOST_COMPRESSION
// A synchronous raw deflate stream over the host's CompressionStream. Compression collects what is written
// and compresses it when the stream is disposed; decompression reads the whole input on the first read.
// A streaming version would keep the transform open between calls instead.
internal sealed unsafe class HostDeflateStream(Stream stream, CompressionMode mode) : Stream
{
    private readonly MemoryStream _buffer = new();
    private MemoryStream? _decompressed;

    [DllImport("*", EntryPoint = "NaotHost_Plain")]
    private static extern int Plain();

    [DllImport("*", EntryPoint = "NaotHost_Settled")]
    private static extern int Settled();

    [DllImport("*", EntryPoint = "NaotHost_NextTurn")]
    private static extern int NextTurn();

    // The cost of suspending and resuming the WebAssembly stack, next to a plain call into JS.
    public static void MeasureWaits()
    {
        static double Time(Func<int> call, int count)
        {
            call();
            Stopwatch watch = Stopwatch.StartNew();
            for (int i = 0; i < count; i++) call();
            return watch.Elapsed.TotalMicroseconds / count;
        }
        Console.WriteLine($"RESULT name=\"waits\" plain_call_us={Time(Plain, 20000):F3} settled_promise_us={Time(Settled, 20000):F3} next_turn_us={Time(NextTurn, 200):F1}");
    }

    [DllImport("*", EntryPoint = "NaotHost_Transform")]
    private static extern int Transform(int mode, byte* source, int length, byte** result);

    private static byte[] Run(int mode, ReadOnlySpan<byte> input)
    {
        byte* result;
        int length;
        fixed (byte* source = input)
        {
            length = Transform(mode, source, input.Length, &result);
        }
        if (length < 0)
        {
            throw new InvalidDataException();
        }
        byte[] output = new ReadOnlySpan<byte>(result, length).ToArray();
        NativeMemory.Free(result);
        return output;
    }

    public override bool CanRead => mode == CompressionMode.Decompress;
    public override bool CanWrite => mode == CompressionMode.Compress;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => _buffer.Write(buffer, offset, count);
    public override void Write(ReadOnlySpan<byte> buffer) => _buffer.Write(buffer);

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_decompressed is null)
        {
            MemoryStream input = new();
            stream.CopyTo(input);
            _decompressed = new MemoryStream(Run(16, input.GetBuffer().AsSpan(0, (int)input.Length)));
        }
        return _decompressed.Read(buffer);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && mode == CompressionMode.Compress)
        {
            stream.Write(Run(0, _buffer.GetBuffer().AsSpan(0, (int)_buffer.Length)));
        }
        base.Dispose(disposing);
    }
}
#endif
