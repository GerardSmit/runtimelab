// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.IO.Compression;
using System.Text;

// The deflate, zlib and gzip streams over the CompressionStream and DecompressionStream of the host
// ("WasmUseBrowserCompression"), without zlib in the module.
public static class Program
{
    // The text below, compressed by zlib (level 9) as a zlib stream, a raw deflate stream and a gzip file.
    private const string ZLibData = "eNqV1slRAzEQRuG7o1AI7s32EIOTYBnALB4wmC16CvQrgHdWvZO+6u794Ti39UV7v5/b6/lw/diuTsvnsd0uX+3h/Pzy1paP+fT//HT5891ulru2Xu3/KmOV9cpZ5b0KVkWvklXZq2JV9WrDqk2vtqza9mrHql2vJlZN+mWIw4YOykM+DAIxCTFIxGTEIBKTEoNMTE4MQjFJMUjFZMUgFpMWg1xMXhx6cXlx6MXHPKEDRV4cenF5cejF5cWhF5cXh15cXhx6cXlx6MXlxaEXl5eAXkJeAnoJeQnoJcYGoitIXgJ6CXkJ6CXkJaCXkJeAXkJeAnoJeQnoJeQloZeUl4ReUl4Sekl5Seglx81CjxZ5Segl5SWhl5SXhF5SXhJ6SXlJ6CXlpaCXkpeCXkpeCnopeSnopeSloJcaVy49c+WloJeSl4JeSl4Keil5KeilptUvTDFtcQ==";
    private const string RawData = "ldbJUQMxEEbhu6NQCO7N9hCDk2AZwCweMJgtegr0K4B3Vr2Tvuru/eE4t/VFe7+f2+v5cP3Yrk7L57HdLl/t4fz88taWj/n0//x0+fPdbpa7tl7t/ypjlfXKWeW9ClZFr5JV2atiVfVqw6pNr7as2vZqx6pdryZWTfpliMOGDspDPgwCMQkxSMRkxCASkxKDTExODEIxSTFIxWTFIBaTFoNcTF4cenF5cejFxzyhA0VeHHpxeXHoxeXFoReXF4deXF4cenF5cejF5cWhF5eXgF5CXgJ6CXkJ6CXGBqIrSF4Cegl5Cegl5CWgl5CXgF5CXgJ6CXkJ6CXkJaGXlJeEXlJeEnpJeUnoJcfNQo8WeUnoJeUloZeUl4ReUl4Sekl5Segl5aWgl5KXgl5KXgp6KXkp6KXkpaCXGlcuPXPlpaCXkpeCXkpeCnopeSnopabVLw==";
    private const string GZipData = "H4sIAAAAAAAC/5XWyVEDMRBG4bujUAjuzfYQg5NgGcAsHjCYLXoK9CuAd1a9k77q7v3hOLf1RXu/n9vr+XD92K5Oy+ex3S5f7eH8/PLWlo/59P/8dPnz3W6Wu7Ze7f8qY5X1ylnlvQpWRa+SVdmrYlX1asOqTa+2rNr2aseqXa8mVk36ZYjDhg7KQz4MAjEJMUjEZMQgEpMSg0xMTgxCMUkxSMVkxSAWkxaDXExeHHpxeXHoxcc8oQNFXhx6cXlx6MXlxaEXlxeHXlxeHHpxeXHoxeXFoReXl4BeQl4Cegl5CeglxgaiK0heAnoJeQnoJeQloJeQl4BeQl4Cegl5Cegl5CWhl5SXhF5SXhJ6SXlJ6CXHzUKPFnlJ6CXlJaGXlJeEXlJeEnpJeUnoJeWloJeSl4JeSl4Keil5Keil5KWglxpXLj1z5aWgl5KXgl5KXgp6KXkp6KWm1S8FlsXrDA0AAA==";

    private static readonly byte[] s_text = CreateText();

    private static byte[] CreateText()
    {
        StringBuilder text = new();
        for (int i = 0; i < 60; i++)
        {
            text.Append($"Line {i}: the quick brown fox jumps over the lazy dog {i % 97}\n");
        }
        return Encoding.ASCII.GetBytes(text.ToString());
    }

    private static int s_failures;

    public static int Main()
    {
        Run(nameof(DecompressZLibProducedData), DecompressZLibProducedData);
        Run("RoundTripDeflate", () => RoundTrip(s => new DeflateStream(s, CompressionLevel.Optimal, leaveOpen: true), s => new DeflateStream(s, CompressionMode.Decompress)));
        Run("RoundTripZLib", () => RoundTrip(s => new ZLibStream(s, CompressionLevel.Optimal, leaveOpen: true), s => new ZLibStream(s, CompressionMode.Decompress)));
        Run("RoundTripGZip", () => RoundTrip(s => new GZipStream(s, CompressionLevel.Optimal, leaveOpen: true), s => new GZipStream(s, CompressionMode.Decompress)));
        Run(nameof(SmallWritesAndReads), SmallWritesAndReads);
        Run(nameof(LargeData), LargeData);
        Run(nameof(InvalidData), InvalidData);
        Run(nameof(ZipArchiveRoundTrip), ZipArchiveRoundTrip);

        Console.WriteLine(s_failures == 0 ? "All passed. PASSED" : $"{s_failures} failed. FAILED");
        return s_failures == 0 ? 100 : 1;
    }

    private static void Run(string name, Action test)
    {
        System.Diagnostics.Stopwatch stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            test();
            Console.WriteLine($"PASS {name} ({stopwatch.ElapsedMilliseconds} ms)");
        }
        catch (Exception e)
        {
            s_failures++;
            Console.WriteLine($"FAIL {name}: {e}");
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    private static byte[] ReadAll(Stream stream, int bufferSize = 4096)
    {
        MemoryStream result = new();
        byte[] buffer = new byte[bufferSize];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            result.Write(buffer, 0, read);
        }
        return result.ToArray();
    }

    private static void DecompressZLibProducedData()
    {
        Check(ReadAll(new ZLibStream(new MemoryStream(Convert.FromBase64String(ZLibData)), CompressionMode.Decompress)).AsSpan().SequenceEqual(s_text), "zlib stream");
        Check(ReadAll(new DeflateStream(new MemoryStream(Convert.FromBase64String(RawData)), CompressionMode.Decompress)).AsSpan().SequenceEqual(s_text), "raw deflate stream");
        Check(ReadAll(new GZipStream(new MemoryStream(Convert.FromBase64String(GZipData)), CompressionMode.Decompress)).AsSpan().SequenceEqual(s_text), "gzip file");
    }

    private static void RoundTrip(Func<Stream, Stream> compressor, Func<Stream, Stream> decompressor)
    {
        MemoryStream compressed = new();
        using (Stream stream = compressor(compressed))
        {
            stream.Write(s_text, 0, s_text.Length);
        }
        Check(compressed.Length > 0 && compressed.Length < s_text.Length, "the data was not compressed");
        compressed.Position = 0;
        Check(ReadAll(decompressor(compressed)).AsSpan().SequenceEqual(s_text), "the round trip changed the data");
    }

    // Writes of a few bytes, reads of a few bytes, and a flush in between.
    private static void SmallWritesAndReads()
    {
        MemoryStream compressed = new();
        using (Stream stream = new GZipStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            for (int i = 0; i < s_text.Length; i += 7)
            {
                stream.Write(s_text, i, Math.Min(7, s_text.Length - i));
                if (i % 700 == 0)
                {
                    stream.Flush();
                }
            }
        }

        compressed.Position = 0;
        using Stream decompressor = new GZipStream(compressed, CompressionMode.Decompress);
        byte[] result = new byte[s_text.Length];
        int total = 0;
        byte[] one = new byte[3];
        while (total < result.Length)
        {
            int read = decompressor.Read(one, 0, one.Length);
            Check(read > 0, "the stream ended early at " + total);
            Array.Copy(one, 0, result, total, read);
            total += read;
        }
        Check(decompressor.Read(one, 0, one.Length) == 0, "the stream did not end");
        Check(result.AsSpan().SequenceEqual(s_text), "partial reads changed the data");
    }

    private static void LargeData()
    {
        byte[] data = new byte[3_000_000];
        new Random(42).NextBytes(data.AsSpan(0, 1_000_000));
        for (int i = 1_000_000; i < data.Length; i++)
        {
            data[i] = (byte)(i % 251);
        }

        MemoryStream compressed = new();
        using (Stream stream = new DeflateStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            stream.Write(data, 0, data.Length);
        }
        compressed.Position = 0;
        Check(ReadAll(new DeflateStream(compressed, CompressionMode.Decompress), 65536).AsSpan().SequenceEqual(data), "large data changed");
    }

    private static void InvalidData()
    {
        byte[] garbage = new byte[200];
        new Random(1).NextBytes(garbage);
        garbage[0] = 0x07; // not a valid zlib header or deflate block
        try
        {
            ReadAll(new ZLibStream(new MemoryStream(garbage), CompressionMode.Decompress));
        }
        catch (InvalidDataException)
        {
            return;
        }
        throw new Exception("invalid data was accepted");
    }

    // ZipArchive checks the CRC-32 of the data, which the library computes too.
    private static void ZipArchiveRoundTrip()
    {
        MemoryStream zip = new();
        using (ZipArchive archive = new(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            using Stream entry = archive.CreateEntry("text.txt").Open();
            entry.Write(s_text, 0, s_text.Length);
        }

        zip.Position = 0;
        using ZipArchive read = new(zip, ZipArchiveMode.Read);
        Check(ReadAll(read.GetEntry("text.txt")!.Open()).AsSpan().SequenceEqual(s_text), "the zip entry changed");
    }
}
