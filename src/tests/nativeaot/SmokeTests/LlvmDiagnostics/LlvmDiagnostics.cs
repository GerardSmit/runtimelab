// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

internal static class Program
{
    private const string Payload = "Native LLVM EventPipe probe";

    [EventSource(Name = "NativeLLVM-Diagnostics")]
    private sealed class TestSource : EventSource
    {
        [Event(1)]
        public void Ping(string message) => WriteEvent(1, message);
    }

    private static unsafe int Main(string[] args)
    {
        if (args.Length != 0)
        {
            switch (args[0])
            {
                case "trace":
                    using (var source = new TestSource())
                    {
                        source.Ping(Payload);
                        SampleLoop();
                    }
                    // Report the address out of band so finding it in the trace
                    // proves the profiler sampled a managed frame in this process.
                    Console.WriteLine((ulong)(delegate*<void>)&SampleLoop);
                    return 0;
                case "fault":
                    // A pointer to the unmapped low pages takes a hardware fault above the addresses that count as null.
                    return ReadAddress((int*)0x8000);
                case "overflow":
                    return Recurse(0);
                case "shadowoverflow":
                    return RecurseOnShadowStack(0);
                case "mixedoverflow":
                    return RecurseWithLargeFrame(0);
                case "tracer":
                    return TraceParent(int.Parse(args[1]));
                default:
                    return -1;
            }
        }

        CheckDescriptor();
        CheckShadowRoots();
        CheckManagedFaults();
        CheckForwardedFaults();
        string trace = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".nettrace");
        try
        {
            ulong method = ulong.Parse(RunChild("trace", trace));
            byte[] data = File.ReadAllBytes(trace);
            if (data.AsSpan().IndexOf(Encoding.Unicode.GetBytes(Payload)) < 0)
                throw new Exception("Missing EventSource payload in the trace.");
            byte[] address = IntPtr.Size == 8 ? BitConverter.GetBytes(method) : BitConverter.GetBytes((uint)method);
            if (method == 0 || data.AsSpan().IndexOf(address) < 0)
                throw new Exception("Missing managed SampleLoop frame in the trace.");
        }
        finally
        {
            File.Delete(trace);
        }
        RunChild("fault", null, "AccessViolationException");
        RunChild("overflow", null, "StackOverflowException");
        RunChild("shadowoverflow", null, "StackOverflowException");
        RunChild("mixedoverflow", null, "StackOverflowException");
        return 100;
    }

    private ref struct MixedSlots
    {
        public int[] Root;
        public nint Scalar;
        public ref int Interior;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference InitializeSlots(ref MixedSlots slots)
    {
        slots.Root = new[] { 17 };
        slots.Interior = ref new[] { 0, 29 }[1];
        object temporary = new object();
        var weak = new WeakReference(temporary);
        slots.Scalar = Unsafe.As<object, nint>(ref temporary);
        GC.KeepAlive(temporary);
        return weak;
    }

    [StackTraceHidden]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CheckShadowRoots()
    {
        // Passing the struct by reference forces one shadow home with mixed
        // fields. Only the object and interior pointer should survive a GC.
        MixedSlots slots = default;
        WeakReference weak = InitializeSlots(ref slots);
        int[] liveAcrossCall = new[] { Environment.TickCount };
        int expected = liveAcrossCall[0];
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        if (slots.Scalar == 0 || weak.IsAlive)
            throw new Exception("Scalar shadow slot retained a dead object.");
        if (slots.Root[0] != 17 || slots.Interior != 29 || ReadArray(liveAcrossCall) != expected)
            throw new Exception("Live reference lost across a compacting collection.");
        Console.WriteLine("Shadow roots passed");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReadArray(int[] value) => value[0];

    private sealed class Box
    {
        public int Value = 13;
        public long Wide = 1L << 41;
        public volatile int Ordered = 37;
        public byte Flags = 32;

        public void Touch() { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetFlag(bool enabled)
        {
            if (enabled)
                Flags |= 32;
            else
                Flags &= 0xdf;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Load(Box box) => box.Value;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long LoadWide(Box box) => box.Wide;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LoadOrdered(Box box) => box.Ordered;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Probe(Box box) => box.Touch();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreFlag(Box box, int mode, out bool enabled)
    {
        // The comparison can feed both stores across the null probe.
        enabled = (mode & 0xc000) == 0xc000;
        box.SetFlag(enabled);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Divide(int dividend, int divisor) => dividend / divisor;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long DivideWide(long dividend, long divisor) => dividend / divisor;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Remainder(uint dividend, uint divisor) => dividend % divisor;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong RemainderWide(ulong dividend, ulong divisor) => dividend % divisor;

    private static void Expect<T>(Action action) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }
        throw new Exception($"Missing {typeof(T).Name}.");
    }

    private static void CheckManagedFaults()
    {
        var box = new Box();
        Probe(box);
        StoreFlag(box, 0x1000, out bool enabled);
        if (enabled || box.Flags != 0)
            throw new Exception("Null check changed the comparison result.");
        if (Load(box) != 13 || LoadWide(box) != 1L << 41 || LoadOrdered(box) != 37 ||
            Divide(-18, 3) != -6 || DivideWide(long.MinValue, 2) != long.MinValue / 2 ||
            Remainder(uint.MaxValue, 7) != uint.MaxValue % 7 || RemainderWide(ulong.MaxValue, 7) != ulong.MaxValue % 7)
            throw new Exception("Incorrect load or division result.");

        Expect<NullReferenceException>(() => Probe(null));
        Expect<NullReferenceException>(() => Load(null));
        Expect<NullReferenceException>(() => LoadWide(null));
        Expect<NullReferenceException>(() => LoadOrdered(null)); // Explicit fallback for volatile loads.
        Expect<DivideByZeroException>(() => Divide(1, 0));
        Expect<DivideByZeroException>(() => DivideWide(1, 0));
        Expect<DivideByZeroException>(() => Remainder(1, 0));
        Expect<DivideByZeroException>(() => RemainderWide(1, 0));
        Expect<OverflowException>(() => Divide(int.MinValue, -1));
        Expect<OverflowException>(() => DivideWide(long.MinValue, -1));
        Console.WriteLine("Managed faults passed");
    }

    // A signal that the runtime forwards to SIG_DFL must not uninstall the fault
    // handler. Only a tracer can make the default action survivable, so a child
    // process ptraces this one, passes the first SIGSEGV and suppresses the default
    // action redelivered by the handler. Managed faults must still become exceptions.
    private static unsafe void* LibcExport(string name) =>
        (void*)NativeLibrary.GetExport(NativeLibrary.GetMainProgramHandle(), name);

    private static unsafe void CheckForwardedFaults()
    {
        if (!OperatingSystem.IsLinux())
            return;

        // TODO-LLVM: "test-native.ps1" runs the tests of 32-bit ARM in QEMU user mode, which does not emulate ptrace; remove
        // once it does. See issue #900.
        if (Environment.GetEnvironmentVariable("NAOT_LLVM_TEST_QEMU") == "1")
        {
            Console.WriteLine("Forwarded faults skipped in QEMU, which has no ptrace");
            return;
        }

        var startInfo = new ProcessStartInfo(Environment.ProcessPath, $"tracer {Environment.ProcessId}")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        };
        using Process tracer = Process.Start(startInfo);
        try
        {
            // Allow the child to attach when a Yama policy restricts tracing to descendants.
            const int PR_SET_PTRACER = 0x59616d61;
            ((delegate* unmanaged<int, nuint, nuint, nuint, nuint, int>)LibcExport("prctl"))(
                PR_SET_PTRACER, (nuint)tracer.Id, 0, 0, 0);
            tracer.StandardInput.WriteLine("go");
            tracer.StandardInput.Flush();
            string state = ReadTracerLine(tracer, "attached");
            if (state == "unavailable")
            {
                // CI must not lose the test without notice.
                if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") is not null)
                    throw new Exception("Forwarded faults cannot be tested: ptrace is not permitted.");
                Console.WriteLine("Forwarded faults skipped: ptrace is not permitted");
                return;
            }
            if (state != "attached")
                throw new Exception($"Unexpected tracer state '{state}'.");

            var raise = (delegate* unmanaged<int, int>)LibcExport("raise");
            // Forwarded to SIG_DFL and suppressed by the tracer, so the call returns.
            raise(11 /* SIGSEGV */);
            ExpectTracerLine(tracer, "pass");
            ExpectTracerLine(tracer, "suppress");

            byte* action = stackalloc byte[512];
            if (((delegate* unmanaged<int, void*, void*, int>)LibcExport("sigaction"))(11, null, action) != 0)
                throw new Exception("sigaction failed.");
            if (*(nint*)action == 0)
                throw new Exception("The fault handler was uninstalled by a forwarded signal.");

            Expect<NullReferenceException>(() => Probe(null));
            // Only x64 code dereferences null and relies on the fault (see "ImplicitChecks" in the LLVM Jit). Other
            // targets compare with null first, so the tracer sees no signal.
            if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
                ExpectTracerLine(tracer, "pass");
            Console.WriteLine("Forwarded faults passed");
        }
        finally
        {
            tracer.Kill();
            tracer.WaitForExit();
        }
    }

    private static string ReadTracerLine(Process tracer, string expected)
    {
        var line = tracer.StandardOutput.ReadLineAsync();
        if (!line.Wait(30000))
            throw new TimeoutException($"Tracer did not respond, expected '{expected}'.");
        return line.Result;
    }

    private static void ExpectTracerLine(Process tracer, string expected)
    {
        string line = ReadTracerLine(tracer, expected);
        if (line != expected)
            throw new Exception($"Expected tracer event '{expected}' but got '{line}'.");
    }

    private static unsafe int TraceParent(int parent)
    {
        const int PTRACE_CONT = 7;
        const int PTRACE_SEIZE = 0x4206;
        const int WALL = 0x40000000;
        const int SIGSEGV = 11;

        var ptrace = (delegate* unmanaged<nint, int, nint, nint, nint>)LibcExport("ptrace");
        var waitpid = (delegate* unmanaged<int, int*, int, int>)LibcExport("waitpid");

        Console.In.ReadLine();
        if (ptrace(PTRACE_SEIZE, parent, 0, 0) != 0)
        {
            Console.WriteLine("unavailable");
            return 0;
        }
        Console.WriteLine("attached");

        int segv = 0;
        while (true)
        {
            int status;
            if (waitpid(parent, &status, WALL) != parent)
                return 1;
            if ((status & 0x7f) != 0x7f)
                return 0; // exited or killed
            int signal = (status >> 8) & 0xff;
            int signalToDeliver = signal;
            if ((status >> 16) != 0)
            {
                signalToDeliver = 0; // group-stop and other event stops
            }
            else if (signal == SIGSEGV)
            {
                // The second SIGSEGV is the default action raised by the handler.
                signalToDeliver = ++segv == 2 ? 0 : signal;
                Console.WriteLine(signalToDeliver == 0 ? "suppress" : "pass");
            }
            ptrace(PTRACE_CONT, parent, 0, signalToDeliver);
        }
    }

    private static unsafe void CheckDescriptor()
    {
        // See contract-descriptor.h. The cDAC contract starts with the magic,
        // flags and JSON size, followed by a pointer to the JSON document.
        byte* descriptor = (byte*)NativeLibrary.GetExport(NativeLibrary.GetMainProgramHandle(), "DotNetRuntimeContractDescriptor");
        if (*(ulong*)descriptor != 0x0043414443434e44UL)
            throw new Exception("Invalid cDAC descriptor magic.");
        int size = *(int*)(descriptor + 12);
        string json = Marshal.PtrToStringUTF8(*(nint*)(descriptor + 16), size);
        if (!json.Contains("NativeAot") || !json.Contains("ThreadStore") || !json.Contains("ManagedTypes"))
            throw new Exception("Missing runtime contracts in the cDAC descriptor.");
    }

    private static string RunChild(string argument, string trace, string expectedError = null)
    {
        var startInfo = new ProcessStartInfo(Environment.ProcessPath, argument)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        if (trace != null)
        {
            startInfo.Environment["DOTNET_EnableEventPipe"] = "1";
            startInfo.Environment["DOTNET_EventPipeOutputPath"] = trace;
            startInfo.Environment["DOTNET_EventPipeConfig"] = "NativeLLVM-Diagnostics:0xffffffff:5,Microsoft-DotNETCore-SampleProfiler:0:5";
        }
        using Process child = Process.Start(startInfo);
        if (!child.WaitForExit(30000))
        {
            child.Kill();
            throw new TimeoutException(argument);
        }
        string error = child.StandardError.ReadToEnd();
        if (expectedError == null ? child.ExitCode != 0 : child.ExitCode == 0 || !error.Contains(expectedError))
            throw new Exception($"Child {argument} exited {child.ExitCode} with stderr '{error}'.");
        Console.WriteLine($"{argument} passed");
        return child.StandardOutput.ReadToEnd();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SampleLoop()
    {
        long start = Environment.TickCount64;
        do
        {
            Thread.SpinWait(1000);
        } while (Environment.TickCount64 - start < 250);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe int ReadAddress(int* address) => *address;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Recurse(int depth)
    {
        Span<byte> buffer = stackalloc byte[1024];
        buffer[0] = (byte)depth;
        int next = Recurse(depth + 1);
        return buffer[next & 1023];
    }

    // References whose address is taken live on the shadow stack, so these frames use more of the shadow stack
    // than of the native one. Small frames overflow into the guard page at the end of the shadow stack, while
    // frames larger than a page check the limit, also when a small frame left the stack in the guard zone.
    [InlineArray(16)]
    private struct SmallShadowFrame
    {
        private object _element;
    }

    [InlineArray(1024)]
    private struct LargeShadowFrame
    {
        private object _element;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Fill(Span<object> frame, int depth)
    {
        frame[depth % frame.Length] = frame.Length;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RecurseOnShadowStack(int depth)
    {
        SmallShadowFrame frame = default;
        Fill(frame, depth);
        return RecurseOnShadowStack(depth + 1) + (frame[depth % 16] != null ? 1 : 0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RecurseWithLargeFrame(int depth)
    {
        LargeShadowFrame frame = default;
        Fill(frame, depth);
        return RecurseWithSmallFrame(depth + 1) + (frame[depth % 1024] != null ? 1 : 0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RecurseWithSmallFrame(int depth)
    {
        SmallShadowFrame frame = default;
        Fill(frame, depth);
        return RecurseWithLargeFrame(depth + 1) + (frame[depth % 16] != null ? 1 : 0);
    }
}
