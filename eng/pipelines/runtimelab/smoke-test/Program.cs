// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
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

    private static async Task<int> Main(string[] args)
    {
        Console.WriteLine($"Hello from NativeAOT-LLVM on {Environment.Version} ({RuntimeInformationText()})");

        Check(!RuntimeFeature.IsDynamicCodeSupported, "dynamic code must not be supported");
        Check(!RuntimeFeature.IsMultithreadingSupported, "the single-threaded runtime must report no multithreading");
        Check(Environment.ProcessorCount == 1, "a single processor is expected without multithreading");

        // Generics over value and reference types, LINQ, and string formatting.
        Dictionary<string, List<int>> groups = Enumerable.Range(1, 100)
            .GroupBy(i => i % 3 == 0 ? "fizz" : "other")
            .ToDictionary(g => g.Key, g => g.ToList());
        Check(groups["fizz"].Count == 33 && groups["other"].Sum() == 3367, "LINQ");

        // Exception handling, including filters and finally blocks.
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
        }
        Check(finallyCount == 2, "exception handling");

        // Starting a thread must fail cleanly rather than hang.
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

        // Trimming-safe JSON serialization via the source generator.
        string json = JsonSerializer.Serialize(new Message("wasm", 11), SmokeTestJsonContext.Default.Message);
        Message? message = JsonSerializer.Deserialize(json, SmokeTestJsonContext.Default.Message);
        Check(message is { Name: "wasm", Version: 11 }, "System.Text.Json");

        // The entry point has to return to the event loop and be resumed by it: timers, yields and
        // the thread pool are all driven by the host here.
        await Task.Yield();
        await Task.Delay(20);
        int fromPool = await Task.Run(() => 42);
        Check(fromPool == 42, "thread pool work item");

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
        GC.WaitForPendingFinalizers();

        Console.WriteLine("PASSED");
        return Pass;
    }

    private static string RuntimeInformationText() =>
        $"{System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier}, {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}";

    private static void Check(bool condition, string what)
    {
        if (!condition)
        {
            Console.WriteLine($"FAILED: {what}");
            Environment.Exit(1);
        }
    }
}

internal sealed record Message(string Name, int Version);

[JsonSerializable(typeof(Message))]
internal sealed partial class SmokeTestJsonContext : JsonSerializerContext;
