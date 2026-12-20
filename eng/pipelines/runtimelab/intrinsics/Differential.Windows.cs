// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Threading;

internal static unsafe partial class Differential
{
    private static string ManagedName(Type t) => t == typeof(void) ? "void" : t.IsPointer ? ManagedName(t.GetElementType()!) + "*" :
        t.IsGenericType ? t.GetGenericTypeDefinition().FullName!.Split('`')[0] + "<" +
            string.Join(",", t.GenericTypeArguments.Select(ManagedName)) + ">" : t.FullName!.Replace('+', '.');

    private static MethodInfo[] WinMethods()
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.DeclaredOnly;
        Type[] extra = { typeof(X86Base), typeof(Aes), typeof(Pclmulqdq), typeof(Sse42), typeof(Popcnt), typeof(Lzcnt) };
        return s_families.Where(t => !t.Name.StartsWith("Avx512", StringComparison.Ordinal)).Concat(extra)
            .SelectMany(t => t.GetNestedTypes().Where(n => n.Name is "X64" or "V256").Append(t))
            .Where(t => t.GetProperty("IsSupported", flags)?.GetValue(null) is true)
            .SelectMany(t => t.GetMethods(flags)).Where(m => !m.IsSpecialName)
            .OrderBy(EncodeName, StringComparer.Ordinal).ToArray();
    }

    private static int[] LaneControls()
    {
        int[] lanes = { 0, 1, 2, 3, 8 };
        return lanes.SelectMany(high => lanes.Select(low => (high << 4) | low)).ToArray();
    }

    private static readonly string[] s_workloads = typeof(SimdWorkloads)
        .GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
        .Select(m => m.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray();

    private static int WorkloadId(int index) => -200 - index;

    private static void Generate(MethodInfo[] methods)
    {
        using var w = new StreamWriter("Fuzz.cs");
        w.WriteLine("""
            using System;
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;
            using System.Runtime.Intrinsics;
            using System.Runtime.Intrinsics.X86;

            unsafe class Fuzz
            {
                [UnmanagedCallersOnly(EntryPoint = "Collect")]
                public static void Collect() => GC.Collect();

                [UnmanagedCallersOnly(EntryPoint = "Reenter")]
                public static int Reenter(delegate* unmanaged<int, byte*, int> callback, byte* p)
                {
                    // Keep a managed reference live over a nested native transition.
                    var sentinel = new byte[32];
                    sentinel[0] = p[0];
                    int result = callback(-1, p);
                    return sentinel[0] == p[0] ? result : -1;
                }

                // Check constant immediates and intermediate values kept live across iterations.
                [MethodImpl(MethodImplOptions.NoInlining)]
                static void Mix(byte* p)
                {
                    var x = Unsafe.ReadUnaligned<Vector256<int>>(p);
                    var y = Unsafe.ReadUnaligned<Vector256<int>>(p + 64);
                    for (int n = 0; n < p[128]; n++)
                    {
                        x = Avx2.Add(x, Avx2.Permute2x128(y, x, 0x21));
                        y = Avx2.Xor(Avx2.Shuffle(y, 0x93), Avx2.Blend(x, y, 0x55));
                    }
                    Unsafe.WriteUnaligned(p + 320, x);
                    Unsafe.WriteUnaligned(p + 352, y);
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                static void MixLocal(byte* p)
                {
                    var x = Unsafe.ReadUnaligned<Vector256<int>>(p);
                    var y = Unsafe.ReadUnaligned<Vector256<int>>(p + 64);
                    for (int n = 0; n < p[128]; n++)
                        x = Avx2.Add(Avx2.Shuffle(x, 0x93), y);
                    Unsafe.WriteUnaligned(p + 320, x);
                }

                // A wider limit must keep the back-edge poll even after
                // all of the calls in the loop become instructions.
                [MethodImpl(MethodImplOptions.NoInlining)]
                static void MixAlias(byte* p)
                {
                    var x = Unsafe.ReadUnaligned<Vector256<byte>>(p);
                    for (int i = 0; i < p[128]; i++)
                        Unsafe.WriteUnaligned(p + 128 + i * 32, Avx2.Add(x, x));
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                static void MixNegative(byte* p)
                {
                    var x = Unsafe.ReadUnaligned<Vector256<int>>(p);
                    for (int i = 0; i < p[128]; i++)
                        x = Avx2.Add(x, Unsafe.ReadUnaligned<Vector256<int>>(p + i * 32 - 32));
                    Unsafe.WriteUnaligned(p + 320, x);
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                static void MixWide(byte* p)
                {
                    var x = Unsafe.ReadUnaligned<Vector256<int>>(p);
                    var y = Unsafe.ReadUnaligned<Vector256<int>>(p + 64);
                    for (int n = 0; n < Unsafe.ReadUnaligned<int>(p + 128); n++)
                        x = Avx2.Add(Avx2.Shuffle(x, 0x93), y);
                    Unsafe.WriteUnaligned(p + 320, x);
                }
            """);
        // Exercise all pairs of input lanes, including duplicated and zeroed
        // halves. Use literal controls so the shuffle is known at compile time.
        foreach (int control in LaneControls())
        {
            w.WriteLine($$"""
                [MethodImpl(MethodImplOptions.NoInlining)]
                static void Lanes{{control}}(byte* p)
                {
                    var x = Unsafe.ReadUnaligned<Vector256<long>>(p);
                    var y = Unsafe.ReadUnaligned<Vector256<long>>(p + 64);
                    for (int n = 0; n < p[128]; n++)
                    {
                        x = Avx2.Subtract(x, Avx2.Permute2x128(x, y, {{control}}));
                        y = Avx2.Xor(x, y);
                    }
                    Unsafe.WriteUnaligned(p + 320, x);
                    Unsafe.WriteUnaligned(p + 352, y);
                }
                """);
        }
        w.WriteLine("[UnmanagedCallersOnly(EntryPoint=\"RunCase\")] public static int Run(int id,byte* p){try {switch(id){");
        for (int i = 0; i < methods.Length; i++)
            w.WriteLine($"case {i}: Op{i}(p);return 0;");
        for (int i = 0; i < s_workloads.Length; i++)
            w.WriteLine($"case {WorkloadId(i)}: SimdWorkloads.{s_workloads[i]}(p);return 0;");
        foreach (int control in LaneControls())
            w.WriteLine($"case {-4 - control}: Lanes{control}(p);return 0;");
        w.WriteLine("""
            case -151: MixAlias(p); return 0;
            case -150: MixNegative(p); return 0;
            case -1: Mix(p); return 0;
            case -3: MixLocal(p); return 0;
            case -2: MixWide(p); return 0;
            default: return -1;
            }}
            catch (ArgumentOutOfRangeException) { return 1; }
            catch (OverflowException) { return 2; }
            catch (DivideByZeroException) { return 3; }
            catch (PlatformNotSupportedException) { return 4; }
            catch (NullReferenceException) { return 5; }
            }
            """);
        for (int i = 0; i < methods.Length; i++)
        {
            MethodInfo m = methods[i];
            string args = string.Join(",", m.GetParameters().Select((x, k) => x.ParameterType.IsPointer
                ? $"({ManagedName(x.ParameterType)})(p+768)" : $"Unsafe.ReadUnaligned<{ManagedName(x.ParameterType)}>(p+{k * SlotBytes})"));
            string call = $"{ManagedName(m.DeclaringType!)}.{m.Name}({args})";
            if (m.ReturnType != typeof(void))
                call = $"Unsafe.WriteUnaligned(p+320,{call})";
            w.WriteLine($"[MethodImpl(MethodImplOptions.NoInlining)] static void Op{i}(byte* p) => {call};");
        }
        w.WriteLine("}");
        File.WriteAllLines("methods.txt", methods.Select(EncodeName));
    }

    // Attach fresh native callers and reenter through a nested unmanaged
    // call while the same NativeAOT runtime repeatedly suspends its threads.
    private static void StressTransitions(nint library)
    {
        nint run = NativeLibrary.GetExport(library, "RunCase");
        nint reenter = NativeLibrary.GetExport(library, "Reenter");
        var collect = (delegate* unmanaged<void>)NativeLibrary.GetExport(library, "Collect");
        using var ready = new CountdownEvent(4);
        int stop = 0;
        var workers = new Thread[4];
        for (int i = 0; i < workers.Length; i++)
        {
            workers[i] = new Thread(() =>
            {
                var nested = (delegate* unmanaged<nint, byte*, int>)reenter;
                byte* data = stackalloc byte[BufferBytes];
                new Span<byte>(data, BufferBytes).Fill(17);
                if (nested(run, data) != 0)
                    throw new Exception("Initial reverse P/Invoke failed");
                ready.Signal();
                do
                {
                    data[0]++;
                    data[128] = data[0];
                    if (nested(run, data) != 0)
                        throw new Exception("Nested reverse P/Invoke failed");
                } while (Volatile.Read(ref stop) == 0);
            });
            workers[i].Start();
        }
        ready.Wait();
        for (int i = 0; i < 100; i++)
            collect();
        Volatile.Write(ref stop, 1);
        foreach (Thread worker in workers)
            worker.Join();
        Console.WriteLine("Nested reverse P/Invoke passed during 100 collections");
    }

    // Include the unmanaged transition and dispatcher on both sides.
    // Alternate order and report medians without a timing-based pass threshold.
    private static void Benchmark(delegate* unmanaged<int, byte*, int> stock,
                                  delegate* unmanaged<int, byte*, int> llvm, byte* p, bool allLengths,
                                  int id = -1, string name = "Mix")
    {
        // Keep the host call site at the same optimization tier throughout the sweep.
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
        double Measure(delegate* unmanaged<int, byte*, int> run, byte* data)
        {
            int calls = id == -1 ? 40000 : 8000;
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < calls; i++)
                if (run(id, data) != 0)
                    throw new Exception($"{name} failed during measurement");
            return Stopwatch.GetElapsedTime(start).TotalNanoseconds / calls;
        }

        double[] a = new double[21], b = new double[21];
        // Cover short loops densely and sample both sides of larger
        // unroll boundaries to include the cost of the remainder.
        IEnumerable<int> limits = allLengths ? Enumerable.Range(0, 256)
            : id != -1 ? Enumerable.Range(0, 33).Concat(new[] { 63, 64, 65, 127, 128, 129, 191, 192, 193, 254, 255 })
            : new[] { 0, 1, 2, 4, 8, 16, 128, 255 };
        foreach (int limit in limits)
        {
            p[128] = (byte)limit;
            Measure(stock, p);
            Measure(llvm, p);
            for (int i = 0; i < a.Length; i++)
            {
                if ((i & 1) == 0)
                {
                    a[i] = Measure(stock, p);
                    b[i] = Measure(llvm, p);
                }
                else
                {
                    b[i] = Measure(llvm, p);
                    a[i] = Measure(stock, p);
                }
            }
            Array.Sort(a);
            Array.Sort(b);
            Console.WriteLine($"{name} {limit,3} iterations, median ns/call  NativeAOT {a[10]:F2}  LLVM {b[10]:F2}");
        }
    }

    private static int RunWorkloads(delegate* unmanaged<int, byte*, int> stock,
                                    delegate* unmanaged<int, byte*, int> llvm, int seed, bool benchmark,
                                    string[]? sweep = null)
    {
        const int Stride = SimdWorkloads.Bytes + 64;
        byte* data = (byte*)NativeMemory.AlignedAlloc(2 * Stride, 64);
        int checks = 0;
        try
        {
            var random = new Random(seed);
            Span<byte> expected = new(data, Stride), actual = new(data + Stride, Stride);
            for (int i = 0; i < s_workloads.Length; i++)
            {
                string name = s_workloads[i];
                int id = WorkloadId(i);
                if (!benchmark && (stock(id, null) != 5 || llvm(id, null) != 5))
                    throw new Exception($"Expected NullReferenceException from {name}");
                for (int n = 0; n < (benchmark ? 1 : 256); n++)
                {
                    int offset = benchmark ? 0 : random.Next(32);
                    random.NextBytes(expected);
                    byte* p = data + offset;
                    if (name is "FmaDot" or "FloatScale")
                    {
                        // Finite operands keep NaN payload selection out of the byte comparison.
                        for (int j = 0; j < SimdWorkloads.Bytes; j += sizeof(float))
                            System.Runtime.CompilerServices.Unsafe.WriteUnaligned(p + j, random.NextSingle() - 0.5f);
                    }
                    p[128] = (byte)n;
                    if (benchmark)
                    {
                        // Generate identical input data whether we time one workload or all of them.
                        if (sweep == null || sweep.Length == 0 || sweep.Contains(name))
                            Benchmark(stock, llvm, p, sweep != null, id, name);
                        break;
                    }
                    expected.CopyTo(actual);
                    if (stock(id, p) != 0 || llvm(id, p + Stride) != 0 || !actual.SequenceEqual(expected))
                        throw new Exception($"{name} failed at seed {seed}, count {n}, offset {offset}");
                    checks++;
                }
            }
        }
        finally
        {
            NativeMemory.AlignedFree(data);
        }
        return checks;
    }

    public static int CompareWin(string[] args)
    {
        if (!Avx2.IsSupported || !Fma.IsSupported || !Bmi1.X64.IsSupported || !Bmi2.X64.IsSupported ||
            !Aes.IsSupported || !Pclmulqdq.IsSupported || !Lzcnt.X64.IsSupported)
            throw new PlatformNotSupportedException("Requires x86-64-v3 with AES and PCLMULQDQ.");
        MethodInfo[] methods = WinMethods();
        if (args.Length == 0)
        {
            Generate(methods);
            Console.WriteLine($"{methods.Length} methods, {string.Join(",", methods.Select(m => m.DeclaringType!.FullName!.Split('.').Last()).Distinct())}");
            return 0;
        }
        if (!methods.Select(EncodeName).SequenceEqual(File.ReadLines("methods.txt")))
            throw new Exception("Different method inventory");
        var stock = (delegate* unmanaged<int, byte*, int>)NativeLibrary.GetExport(NativeLibrary.Load(Path.GetFullPath("stock.dll")), "RunCase");
        nint llvmLibrary = NativeLibrary.Load(Path.GetFullPath("llvm.dll"));
        var llvm = (delegate* unmanaged<int, byte*, int>)NativeLibrary.GetExport(llvmLibrary, "RunCase");
        if (args[0] is "--benchmark-workloads" or "--benchmark-workloads-all")
        {
            string[]? sweep = args[0] == "--benchmark-workloads-all" ? args[1..] : null;
            if (sweep != null && sweep.Except(s_workloads).Any())
                throw new ArgumentException($"Available workloads include {string.Join(", ", s_workloads)}");
            RunWorkloads(stock, llvm, 13, true, sweep);
            return 0;
        }
        if (args[0] == "--stress-transitions")
        {
            StressTransitions(llvmLibrary);
            return 0;
        }
        // Exercise the throwing edge of a leaf whose fast path needs no unwind frame.
        int add = Array.FindIndex(methods, m => EncodeName(m) == "Avx2_Add_V256UInt64_V256UInt64");
        if (add < 0 || stock(add, null) != 5 || llvm(add, null) != 5)
            throw new Exception("Expected NullReferenceException from a null input buffer");

        if (stock(-1, null) != 5 || llvm(-1, null) != 5)
            throw new Exception("Expected NullReferenceException from Mix");

        byte* a = (byte*)NativeMemory.AlignedAlloc(BufferBytes * 2, 64);
        byte* b = a + BufferBytes;
        Span<byte> data = new(a, BufferBytes), other = new(b, BufferBytes);
        if (args[0] is "--benchmark" or "--benchmark-all")
        {
            new Random(13).NextBytes(data);
            Benchmark(stock, llvm, a, args[0] == "--benchmark-all");
            NativeMemory.AlignedFree(a);
            return 0;
        }

        int seed = int.Parse(args[0]), count = int.Parse(args[1]), checks = 0, differences = 0, failed = 0, nan = 0;
        checks += RunWorkloads(stock, llvm, seed, false);
        var mixInputs = new Random(seed);
        mixInputs.NextBytes(data);
        // The first store changes the loop bound from eight to two.
        data[0] = 1;
        data[128] = 8;
        data.CopyTo(other);
        if (stock(-151, a) != 0 || llvm(-151, b) != 0 || !data.SequenceEqual(other))
            throw new Exception($"Overlapping SIMD store failed at seed {seed}");
        checks++;

        data[32 + 128] = 8;
        data.CopyTo(other);
        if (stock(-150, a + 32) != 0 || llvm(-150, b + 32) != 0 || !data.SequenceEqual(other))
            throw new Exception($"Negative displacement failed at seed {seed}");
        checks++;

        foreach (int limit in new[] { -1, 0, 1, 255, 256, 65537 })
        {
            mixInputs.NextBytes(data);
            *(int*)(a + 128) = limit;
            data.CopyTo(other);
            if (stock(-2, a) != 0 || llvm(-2, b) != 0 || !data.SequenceEqual(other))
                throw new Exception($"AVX2 MixWide failed at seed {seed}, limit {limit}");
            checks++;
        }

        foreach (int id in LaneControls().Select(control => -4 - control).Append(-3))
        {
            for (int j = 0; j < 256; j++)
            {
                mixInputs.NextBytes(data);
                data[128] = (byte)j;
                data.CopyTo(other);
                if (stock(id, a) != 0 || llvm(id, b) != 0 || !data.SequenceEqual(other))
                    throw new Exception($"AVX2 lane test {id} failed at seed {seed}, limit {j}");
                checks++;
            }
        }

        for (int j = 0; j < count; j++)
        {
            mixInputs.NextBytes(data);
            data[128] = (byte)j;
            data.CopyTo(other);
            if (stock(-1, a) != 0 || llvm(-1, b) != 0 || !data.SequenceEqual(other))
                throw new Exception($"AVX2 Mix failed at seed {seed}, iteration {j}");
            checks++;
        }

        for (int i = 0; i < methods.Length; i++)
        {
            MethodInfo m = methods[i];
            var pars = m.GetParameters();
            bool gather = m.Name.StartsWith("Gather", StringComparison.Ordinal);
            var random = new Random(seed ^ (i * 7919));
            int misses = 0;
            for (int j = 0; j < count; j++)
            {
                random.NextBytes(data);
                if (j < 2) data[..320].Fill((byte)(j * 255));
                for (int k = 0; k < pars.Length; k++)
                    PrepareArgument(pars[k], a + k * SlotBytes, gather, j, random);
                // Leaf zero is stable across processor migrations.
                if (m.Name == "CpuId")
                {
                    *(int*)a = 0;
                    *(int*)(a + SlotBytes) = 0;
                }
                data.CopyTo(other);
                int x = stock(i, a);
                Sse2.MemoryFence();
                int y = llvm(i, b);
                Sse2.MemoryFence();
                checks++;
                if (x == y && data.SequenceEqual(other) && (x == 0 || (m.Name == "DivRem" && x is 2 or 3)))
                    continue;
                if (x == 0 && y == 0 && m.DeclaringType == typeof(Fma) &&
                    data[..320].SequenceEqual(other[..320]) && data[384..].SequenceEqual(other[384..]) &&
                    EquivalentFmaNaNs(m, data, other.Slice(320, 64), data.Slice(320, 64)))
                {
                    nan++;
                    continue;
                }
                differences++;
                if (misses++ == 0)
                {
                    failed++;
                    int pos = 0;
                    while (pos < BufferBytes && a[pos] == b[pos])
                        pos++;
                    Console.WriteLine($"DIFF {i} {EncodeName(m)} seed={seed} iteration={j} status={x}/{y} offset={pos} stock={Convert.ToHexString(data.Slice(320, 32))} llvm={Convert.ToHexString(other.Slice(320, 32))}");
                }
            }
        }
        NativeMemory.AlignedFree(a);
        Console.WriteLine($"{checks} comparisons, {differences} differences in {failed} methods, {nan} equivalent FMA NaNs");
        return failed == 0 ? 0 : 1;
    }
}

internal static class WindowsFuzz
{
    private static int Main(string[] args) => Differential.CompareWin(args);
}
