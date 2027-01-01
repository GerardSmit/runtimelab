// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

// A small end-to-end test of the published NativeAOT-LLVM packages: it is compiled against the
// packages exactly like a user's application would be and exercises the parts of the runtime
// that differ the most on WebAssembly (the event loop, the async entry point, exceptions).
internal static class Program
{
    private const int Pass = 100;

    // Only the console host records progress. Other builds omit the calls.
    [System.Diagnostics.Conditional("EMBEDDED_LLVM")]
    [DllImport("__Internal", EntryPoint = "smoke_report")]
    private static extern void Report(int stage, int detail);

#if EMBEDDED_LLVM
    // NAOT-LLVM: Console hosts call the same managed entry point and display its exit code.
    [UnmanagedCallersOnly(EntryPoint = "package_smoke_run")]
    public static int Run()
    {
        try
        {
            return Main(Array.Empty<string>()).GetAwaiter().GetResult();
        }
        catch (Exception error)
        {
            Report(-1, error.HResult);
            return 1;
        }
    }
#else
    // Keep this library out of the direct P/Invoke list. A native LLVM build must
    // resolve it lazily, then reuse the fixup cell on the second invocation.
    [DllImport("SmokeTestNative", EntryPoint = "GetCurrentProcessId", ExactSpelling = true)]
    private static extern uint GetCurrentProcessId();

    [DllImport("SmokeTestNative", EntryPoint = "getpid", ExactSpelling = true)]
    private static extern int getpid();

    private static uint GetProcessId() => OperatingSystem.IsWindows() ? GetCurrentProcessId() : (uint)getpid();

    // Native LLVM targets (Windows, Linux, ...), as opposed to WebAssembly.
    private static bool IsNative => !OperatingSystem.IsBrowser() && !OperatingSystem.IsWasi();

#if NATIVE_LLVM
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Callback(int value);

    private static unsafe void CheckThunkGrowth()
    {
        // Keep enough distinct callbacks alive to fill several thunk blocks and force a new mapping.
        Callback[] callbacks = new Callback[2048];
        IntPtr[] addresses = new IntPtr[callbacks.Length];
        for (int i = 0; i < callbacks.Length; i++)
        {
            int offset = i;
            callbacks[i] = value => value + offset;
            addresses[i] = Marshal.GetFunctionPointerForDelegate(callbacks[i]);
        }
        GC.Collect();
        for (int i = callbacks.Length - 1; i >= 0; i--)
        {
            Check(((delegate* unmanaged[Cdecl]<int, int>)addresses[i])(23) == i + 23, "callback context after thunk growth");
            Check(ReferenceEquals(Marshal.GetDelegateForFunctionPointer<Callback>(addresses[i]), callbacks[i]), "callback identity");
        }
        GC.KeepAlive(callbacks);
    }
#endif
#endif

    // Keep arguments unknown to the compiler so the tests exercise the runtime import ABI.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CheckMathImports(double x, float y)
    {
        Check(Math.Acosh(x) > 2 && Math.Acosh(x) < 3, "double math import");
        Check(MathF.Asinh(y) < -1 && MathF.Asinh(y) > -2, "float math import");
        Check(x % y == 2 && y % 2f == -1, "floating-point remainder");
        Check(double.IsNegative(Math.Atan2(-0.0, x)), "Atan2 negative zero");
        Check(float.IsNaN(MathF.Acos(y)), "Acos domain error");
    }

#if !EMBEDDED_LLVM
    // The host writes to stdin only after it has read "TIMER", so a read which blocks the event loop never ends.
    private static async Task<int> ReadStdinAsynchronously()
    {
        Task<string> line = Console.In.ReadLineAsync();
        await Task.Delay(20);
        Check(!line.IsCompleted, "ReadLineAsync of stdin must not complete before there is input");
        Console.WriteLine("TIMER");
        Check(await line == "hello", "ReadLineAsync of piped stdin");
        Console.WriteLine("PASSED");
        return Pass;
    }

#endif
    private static async Task<int> Main(string[] args)
    {
#if !EMBEDDED_LLVM
        Console.WriteLine($"Hello from NativeAOT-LLVM on {Environment.Version} ({RuntimeInformationText()})");

        if (args is ["stdin"])
        {
            return await ReadStdinAsynchronously();
        }
#endif
        CheckMathImports(8, -3);
        Check(!RuntimeFeature.IsDynamicCodeSupported, "dynamic code must not be supported");
#if EMBEDDED_LLVM
        // NAOT-LLVM: Static linking and invariant globalization on 32-bit consoles.
        Report(1, 0);
        Check(IntPtr.Size == 4, "console pointer size");
#else
        if (IsNative)
        {
            Check(RuntimeFeature.IsMultithreadingSupported, "native threading");
#if NATIVE_LLVM
            CheckThunkGrowth();
            // The LLVM code generation model must not leak WebAssembly into the target's description.
            Architecture architecture = RuntimeInformation.ProcessArchitecture;
            Check(architecture != Architecture.Wasm && IntPtr.Size == (architecture is Architecture.X86 or Architecture.Arm or Architecture.Armv6 ? 4 : 8), "native LLVM targets report their real architecture");
#endif
            int resolutions = 0;
            NativeLibrary.SetDllImportResolver(typeof(Program).Assembly, (name, _, _) =>
            {
                if (name != "SmokeTestNative")
                    return IntPtr.Zero;
                resolutions++;
                return NativeLibrary.Load(OperatingSystem.IsWindows() ? "kernel32.dll" : OperatingSystem.IsMacOS() ? "libSystem.dylib" : "libc.so.6");
            });
            Check(GetProcessId() == Environment.ProcessId && GetProcessId() == Environment.ProcessId && resolutions == 1, "lazy P/Invoke");
            Check(System.Globalization.CultureInfo.GetCultureInfo("nl-NL").NumberFormat.NumberDecimalSeparator == ",", "globalization");
        }
        else
        {
            Check(!RuntimeFeature.IsMultithreadingSupported, "the single-threaded runtime must report no multithreading");
            Check(Environment.ProcessorCount == 1, "a single processor is expected without multithreading");
        }

#endif
        // Generics over value and reference types, LINQ, and string formatting.
        Report(2, 0);
        Dictionary<string, List<int>> groups = Enumerable.Range(1, 100)
            .GroupBy(i => i % 3 == 0 ? "fizz" : "other")
            .ToDictionary(g => g.Key, g => g.ToList());
        Check(groups["fizz"].Count == 33 && groups["other"].Sum() == 3367, "LINQ");

        // Exception handling, including filters and finally blocks.
        Report(3, 0);
        int finallyCount = 0;
        try
        {
            try
            {
                throw new InvalidOperationException("expected");
            }
            finally
            {
                finallyCount++;
            }
        }
        catch (Exception e) when (e.Message == "expected")
        {
            finallyCount++;
            string? originalStack = e.StackTrace;
            try
            {
                ExceptionDispatchInfo.Capture(e).Throw();
            }
            catch (InvalidOperationException rethrown)
            {
                Check(ReferenceEquals(e, rethrown), "exception dispatch identity");
                if (!string.IsNullOrEmpty(originalStack))
                    Check(rethrown.StackTrace?.StartsWith(originalStack, StringComparison.Ordinal) == true, "exception dispatch stack");
            }
        }
        Check(finallyCount == 2, "exception handling");

#if !EMBEDDED_LLVM
        if (!IsNative)
        {
            bool threadStartThrew = false;
            try
            {
                new Thread(() => { }).Start();
            }
            catch (PlatformNotSupportedException)
            {
                threadStartThrew = true;
            }
            Check(threadStartThrew, "Thread.Start must throw PlatformNotSupportedException");
        }

#endif
        // Trimming-safe JSON serialization via the source generator.
        Report(4, 0);
        string json = JsonSerializer.Serialize(new Message("wasm", 11), SmokeTestJsonContext.Default.Message);
        Report(40, 0);
        Message? message = JsonSerializer.Deserialize(json, SmokeTestJsonContext.Default.Message);
        Report(41, 0);
        Check(message is { Name: "wasm", Version: 11 }, "System.Text.Json");

#if !EMBEDDED_LLVM
        // NAOT-LLVM: The embedded SDK has no System.IO.Compression.Native.
        // The compression native library: zlib backs GZip, Deflate, ZLib and ZIP. There is no Brotli on WebAssembly.
        byte[] original = new byte[10000];
        for (int i = 0; i < original.Length; i++) original[i] = (byte)(i % 251 ^ i / 97);
        Check(RoundTrip(original, s => new GZipStream(s, CompressionLevel.Optimal, leaveOpen: true),
                        s => new GZipStream(s, CompressionMode.Decompress)), "GZipStream");
        Check(RoundTrip(original, s => new DeflateStream(s, CompressionLevel.Optimal, leaveOpen: true),
                        s => new DeflateStream(s, CompressionMode.Decompress)), "DeflateStream");
        Check(RoundTrip(original, s => new ZLibStream(s, CompressionLevel.Optimal, leaveOpen: true),
                        s => new ZLibStream(s, CompressionMode.Decompress)), "ZLibStream");

        var zipBytes = new MemoryStream();
        using (var zip = new ZipArchive(zipBytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            using Stream entryStream = zip.CreateEntry("data.bin").Open();
            entryStream.Write(original);
        }
        zipBytes.Position = 0;
        using (var zip = new ZipArchive(zipBytes, ZipArchiveMode.Read))
        {
            using var entryContent = new MemoryStream();
            using (Stream entryStream = zip.GetEntry("data.bin")!.Open()) entryStream.CopyTo(entryContent);
            Check(entryContent.ToArray().AsSpan().SequenceEqual(original), "ZipArchive");
        }

        // Native targets link the full compression library, Brotli included.
        bool brotliUnsupported = false;
        try
        {
            using var brotli = new BrotliStream(new MemoryStream(), CompressionMode.Compress);
        }
        catch (PlatformNotSupportedException)
        {
            brotliUnsupported = true;
        }
        bool isWasm = OperatingSystem.IsBrowser() || OperatingSystem.IsWasi();
        Check(brotliUnsupported == isWasm, isWasm ? "BrotliStream must throw PlatformNotSupportedException" : "BrotliStream");
        // The smoke tests run with piped output and error, which is not a terminal.
        Check(!OperatingSystem.IsWasi() || (Console.IsOutputRedirected && Console.IsErrorRedirected), "Console.IsOutputRedirected and IsErrorRedirected with piped output");

#endif
        // The entry point has to return to the event loop and be resumed by it: timers, yields and
        // the thread pool are all driven by the host here.
        Report(5, 0);
        await Task.Yield();
        Report(6, 0);
        await Task.Delay(20);
        Report(7, 0);
        int fromPool = await Task.Run(() => 42);
        Check(fromPool == 42, "thread pool work item");

        Report(8, 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
        bool canceled = false;
        try
        {
            await Task.Delay(Timeout.Infinite, timeout.Token);
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }
        Check(canceled, "cancellation via a timer");

        GC.Collect();
        Report(9, 0);
        GC.WaitForPendingFinalizers();

#if NATIVE_LLVM
        // OpenSSL, which the app loads at run time.
        if (OperatingSystem.IsLinux())
        {
            Check(await TlsRoundTrip(), "TLS over loopback");
        }
#endif

#if !EMBEDDED_LLVM
        Console.WriteLine("PASSED");
#endif
        return Pass;
    }

#if NATIVE_LLVM
    private static async Task<bool> TlsRoundTrip()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var client = new TcpClient();
            Task connect = client.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
            using TcpClient server = await listener.AcceptTcpClientAsync();
            await connect;

            using var serverStream = new SslStream(server.GetStream());
            using var clientStream = new SslStream(client.GetStream(), false, (_, remote, _, _) => remote?.GetCertHashString() == certificate.GetCertHashString());
            await Task.WhenAll(serverStream.AuthenticateAsServerAsync(certificate), clientStream.AuthenticateAsClientAsync("localhost"));

            await clientStream.WriteAsync(new byte[] { 42 });
            var received = new byte[1];
            await serverStream.ReadExactlyAsync(received);
            return received[0] == 42;
        }
        finally
        {
            listener.Stop();
        }
    }
#endif

    private static bool RoundTrip(byte[] original, Func<Stream, Stream> compress, Func<Stream, Stream> decompress)
    {
        var compressed = new MemoryStream();
        using (Stream compressor = compress(compressed))
        {
            compressor.Write(original);
        }
        if (compressed.Length >= original.Length) return false;

        compressed.Position = 0;
        var result = new MemoryStream();
        using (Stream decompressor = decompress(compressed))
        {
            decompressor.CopyTo(result);
        }
        return result.ToArray().AsSpan().SequenceEqual(original);
    }

    private static string RuntimeInformationText() =>
        $"{System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier}, {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}";

    private static void Check(bool condition, string what)
    {
        if (!condition)
        {
#if EMBEDDED_LLVM
            throw new InvalidOperationException(what);
#else
            Console.WriteLine($"FAILED: {what}");
            Environment.Exit(1);
#endif
        }
    }
}

internal sealed record Message(string Name, int Version);

[JsonSerializable(typeof(Message))]
internal sealed partial class SmokeTestJsonContext : JsonSerializerContext;
