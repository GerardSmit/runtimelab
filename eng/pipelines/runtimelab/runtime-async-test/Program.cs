// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

// Tests of runtime async ("runtime-async=on") on NativeAOT-LLVM. The async methods of this project have no
// compiler-generated state machines: they use the async calling convention and are suspended and resumed
// by the code that the LLVM backend generates for them, which is what is being tested here.
internal static class Program
{
    private const int Pass = 100;

    private static int s_failures;

    private static async Task<int> Main()
    {
        await Run(nameof(TestIsRuntimeAsync), TestIsRuntimeAsync);
        await Run(nameof(TestSynchronousCompletion), TestSynchronousCompletion);
        await Run(nameof(TestAwaitInLoops), TestAwaitInLoops);
        await Run(nameof(TestLocalsAcrossAwaits), TestLocalsAcrossAwaits);
        await Run(nameof(TestThreadStaticsAcrossAwaits), TestThreadStaticsAcrossAwaits);
        await Run(nameof(TestArgumentsAcrossAwaits), TestArgumentsAcrossAwaits);
        await Run(nameof(TestNativeIntArguments), TestNativeIntArguments);
        await Run(nameof(TestReturnValues), TestReturnValues);
        await Run(nameof(TestTryCatchFinally), TestTryCatchFinally);
        await Run(nameof(TestAwaitsInHandlers), TestAwaitsInHandlers);
        await Run(nameof(TestExceptionsAfterResumption), TestExceptionsAfterResumption);
        await Run(nameof(TestValueTasks), TestValueTasks);
        await Run(nameof(TestCancellation), TestCancellation);
        await Run(nameof(TestGenerics), TestGenerics);
        await Run(nameof(TestVirtualAndInterfaceCalls), TestVirtualAndInterfaceCalls);
        await Run(nameof(TestDelegatesAndLambdas), TestDelegatesAndLambdas);
        await Run(nameof(TestCustomAwaiters), TestCustomAwaiters);
        await Run(nameof(TestAsyncLocals), TestAsyncLocals);
        await Run(nameof(TestAsyncEnumerablesAndDisposables), TestAsyncEnumerablesAndDisposables);
        await Run(nameof(TestConcurrency), TestConcurrency);
        await Run(nameof(TestRecursion), TestRecursion);

        if (s_failures != 0)
        {
            Console.WriteLine($"FAILED: {s_failures} test(s)");
            return 1;
        }

        Console.WriteLine("PASSED");
        return Pass;
    }

    private static async Task Run(string name, Func<Task> test)
    {
        try
        {
            await test();
            Console.WriteLine($"[ OK ] {name}");
        }
        catch (Exception e)
        {
            s_failures++;
            Console.WriteLine($"[FAIL] {name}: {e}");
        }
    }

    private static void Check(
        bool condition,
        [CallerArgumentExpression(nameof(condition))] string? what = null,
        [CallerLineNumber] int line = 0)
    {
        if (!condition)
        {
            throw new TestFailedException($"{what} (line {line})");
        }
    }

    // Moves objects around (when the GC is able to) so that stale references in resumed frames get noticed.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Collect()
    {
        for (int i = 0; i < 16; i++)
        {
            GC.KeepAlive(new byte[64 + i]);
        }
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<int> YieldAndReturn(int value)
    {
        await Task.Yield();
        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<int> ReturnSynchronously(int value) => value;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<int> ThrowSynchronously(string message) => throw new InvalidOperationException(message);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<int> YieldAndThrow(string message)
    {
        await Task.Yield();
        throw new InvalidOperationException(message);
    }

    // ---------------------------------------------------------------------------------------------------------

    private static async Task TestIsRuntimeAsync()
    {
        // Make sure that we are testing what we think we are: with runtime async, the compiler emits async methods
        // with the "async" implementation flag and without a state machine.
        const MethodImplAttributes Async = (MethodImplAttributes)0x2000;
        MethodInfo? method = typeof(Program).GetMethod(nameof(YieldAndReturn), BindingFlags.NonPublic | BindingFlags.Static);
        Check(method is not null);
        Check((method!.MethodImplementationFlags & Async) != 0);
        Check(method.GetCustomAttribute<AsyncStateMachineAttribute>() is null);

        Check(await YieldAndReturn(1) == 1);
    }

    private static async Task TestSynchronousCompletion()
    {
        long sum = 0;
        for (int i = 0; i < 10_000; i++)
        {
            sum += await ReturnSynchronously(i);
            sum += await Task.FromResult(1);
            sum += await new ValueTask<int>(2);
            await Task.CompletedTask;
            await default(ValueTask);
        }
        Check(sum == 49_995_000 + 30_000);
    }

    private static async Task TestAwaitInLoops()
    {
        // Loop-carried locals of various kinds, with suspensions on only some of the iterations.
        int sum = 0;
        long product = 1;
        string text = "";
        var list = new List<int>();
        for (int i = 0; i < 300; i++)
        {
            int value = (i % 3 == 0) ? await YieldAndReturn(i) : await ReturnSynchronously(i);
            sum += value;
            product = (product * 31 + value) % 1_000_000_007;
            if (i % 100 == 0)
            {
                text += value.ToString();
                Collect();
            }
            list.Add(value);
        }
        Check(sum == 44_850);
        Check(text == "0100200");
        Check(list.Count == 300 && list[299] == 299);

        long expectedProduct = 1;
        for (int i = 0; i < 300; i++)
        {
            expectedProduct = (expectedProduct * 31 + i) % 1_000_000_007;
        }
        Check(product == expectedProduct);

        // Nested loops, "break" and "continue" across awaits.
        int count = 0;
        for (int i = 0; i < 10; i++)
        {
            int j = 0;
            while (true)
            {
                j++;
                if (await YieldAndReturn(j) % 2 == 0)
                {
                    continue;
                }
                count += j;
                if (j >= i)
                {
                    break;
                }
            }
        }
        Check(count == 110);

        // A "foreach" over a collection, with the enumerator (a struct) live across the awaits.
        int total = 0;
        foreach (int item in list)
        {
            if (item % 50 == 0)
            {
                await Task.Yield();
            }
            total += item;
        }
        Check(total == 44_850);

        int k = 0;
        do
        {
            await Task.Delay(1);
            k++;
        }
        while (k < 3);
        Check(k == 3);
    }

    private struct Mixed
    {
        public long A;
        public string B;
        public double C;
        public object[] D;
        public Guid E;
        public int F;

        public readonly bool Matches(long a, string b, double c, int dLength, Guid e, int f) =>
            A == a && B == b && C == c && D.Length == dLength && E == e && F == f;
    }

    private static async Task TestLocalsAcrossAwaits()
    {
        int i = 42;
        long l = 0x1234_5678_9ABC_DEF0;
        float f = 1.5f;
        double d = Math.PI;
        decimal m = 123456789.123456789m;
        byte b = 0xAB;
        bool flag = true;
        char c = 'x';
        string s = string.Concat("run", "time");
        int[] array = [1, 2, 3, 4];
        object boxed = 12345;
        int? nullable = 7;
        (int, string, long) tuple = (1, "two", 3);
        Guid guid = new Guid(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11);
        Mixed mixed = new Mixed { A = -1, B = "mixed", C = 2.5, D = new object[3], E = guid, F = 77 };
        mixed.D[1] = s;
        Span<int> span = stackalloc int[4]; // Not live across the awaits.
        span[0] = 1;
        i += span[0] - 1;

        await Task.Yield();
        Collect();

        Check(i == 42 && l == 0x1234_5678_9ABC_DEF0 && f == 1.5f && d == Math.PI && m == 123456789.123456789m);
        Check(b == 0xAB && flag && c == 'x' && s == "runtime");
        Check(array.Length == 4 && array[3] == 4 && (int)boxed == 12345 && nullable == 7);
        Check(tuple == (1, "two", 3) && guid == new Guid(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11));
        Check(mixed.Matches(-1, "mixed", 2.5, 3, guid, 77) && ReferenceEquals(mixed.D[1], s));

        // Modify everything and suspend again, this time via a timer.
        i++; l++; f++; d++; m++; b++; flag = !flag; c++; s += "!"; array[3] = 40; boxed = "boxed"; nullable = null;
        tuple.Item2 = "2";
        mixed.A = 5;
        mixed.D = new object[5];

        await Task.Delay(1);
        Collect();

        Check(i == 43 && l == 0x1234_5678_9ABC_DEF1 && f == 2.5f && d == Math.PI + 1 && m == 123456790.123456789m);
        Check(b == 0xAC && !flag && c == 'y' && s == "runtime!");
        Check(array[3] == 40 && (string)boxed == "boxed" && nullable is null);
        Check(tuple == (1, "2", 3));
        Check(mixed.Matches(5, "mixed", 2.5, 5, guid, 77));

        // Values that are only live on one side of an await, and values defined between two of them.
        string before = new string('a', 3);
        int beforeLength = before.Length;
        await Task.Yield();
        string between = new string('b', beforeLength);
        await Task.Yield();
        Collect();
        Check(between == "bbb");
    }

    // The static constructor can run early, so the compiler can move the check for it out of a loop, together with the
    // address of the thread statics. Only the thread that runs it gets these values.
    private static class LazyThreadStatics
    {
        [ThreadStatic]
        public static int t_count = CreateCount();

        [ThreadStatic]
        public static string? t_text = CreateText();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int CreateCount() => 1000 + s_failures;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string CreateText() => new string('i', 1 + s_failures);
    }

    // Resumes on a new thread where there are threads.
    private readonly struct NewThreadAwaitable : INotifyCompletion
    {
        public static bool IsSupported => !OperatingSystem.IsBrowser() && !OperatingSystem.IsWasi();

        public bool IsCompleted => false;

        public NewThreadAwaitable GetAwaiter() => this;

        public void GetResult()
        {
        }

        public void OnCompleted(Action continuation)
        {
            if (IsSupported)
            {
                new Thread(() => continuation()).Start();
            }
            else
            {
                Task.Yield().GetAwaiter().OnCompleted(continuation);
            }
        }
    }

    private static async Task TestThreadStaticsAcrossAwaits()
    {
        const int Count = 50;

        // The accesses before and after an await are to the fields of different threads.
        int sum = 0;
        bool textsMatch = true;
        for (int i = 0; i < Count; i++)
        {
            LazyThreadStatics.t_count++;
            sum += LazyThreadStatics.t_count;
            LazyThreadStatics.t_text += "x";
            await new NewThreadAwaitable();
            sum += LazyThreadStatics.t_count;
            textsMatch &= LazyThreadStatics.t_text == (NewThreadAwaitable.IsSupported ? null : $"i{new string('x', i + 1)}");
        }

        if (NewThreadAwaitable.IsSupported)
        {
            // Each new thread starts with zero, and increments its own field once. The first thread starts with 1000.
            Check(sum == 1001 + (Count - 1));
            Check(LazyThreadStatics.t_count == 0);
        }
        else
        {
            Check(sum == 2 * (1000 * Count + Count * (Count + 1) / 2));
        }
        Check(textsMatch);

        // The next tests do not need the thread.
        await Task.Yield();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<string> ManyArguments(
        int a, long b, string c, double d, Mixed e, object f, byte g, Guid h, int[] i, float j, decimal k, char l)
    {
        await Task.Yield();
        Collect();
        string first = $"{a} {b} {c} {d} {e.B} {e.F} {f}";
        await Task.Delay(1);
        return $"{first} {g} {h} {i.Length} {j} {k} {l}";
    }

    private sealed class Counter
    {
        private int _count;

        public async Task<int> IncrementAsync(int by)
        {
            _count += by;
            await Task.Yield();
            _count += by;
            return _count;
        }
    }

    private struct ValueCounter
    {
        public int Count;

        // "this" is a copy here, as it is for state machines.
        public async Task<int> AddAsync(int by)
        {
            int count = Count;
            await Task.Yield();
            return count + by + Count;
        }
    }

    private static async Task TestArgumentsAcrossAwaits()
    {
        Guid guid = new Guid(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11);
        Mixed mixed = new Mixed { B = "m", F = 9 };
        string result = await ManyArguments(1, 2, "three", 4.5, mixed, "six", 7, guid, new int[8], 9.5f, 10.25m, 'L');
        Check(result == $"1 2 three 4.5 m 9 six 7 {guid} 8 9.5 10.25 L");

        var counter = new Counter();
        Check(await counter.IncrementAsync(2) == 4);
        Check(await counter.IncrementAsync(3) == 10);

        var valueCounter = new ValueCounter { Count = 10 };
        Check(await valueCounter.AddAsync(5) == 25);
    }

    private struct NativeInts
    {
        public nint A;
        public nuint B;
    }

    // A struct that wraps a single native integer is passed as that integer.
    private struct WrappedNativeInt
    {
        public nint Value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<nint> NativeIntArguments(
        nint a, nuint b, NativeInts pair, WrappedNativeInt wrapped, bool yield, nint last)
    {
        if (yield) await Task.Yield();
        Collect();
        nint sum = a + (nint)b + pair.A + (nint)pair.B + wrapped.Value;
        await Task.Delay(1);
        return sum + last;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WrappedNativeInt> ReturnWrappedNativeInt(nint value, bool yield)
    {
        if (yield) await Task.Yield();
        return new WrappedNativeInt { Value = value };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<T> PassThrough<T>(T value, bool yield)
    {
        if (yield) await Task.Yield();
        Collect();
        return value;
    }

    // Native integers and structs of them as the arguments and results of runtime async methods.
    private static async Task TestNativeIntArguments()
    {
        nint large = nint.MaxValue - 100;
        var pair = new NativeInts { A = -3, B = 5 };
        var wrapped = new WrappedNativeInt { Value = 11 };
        foreach (bool yield in new[] { false, true })
        {
            Check(await NativeIntArguments(large, 7, pair, wrapped, yield, -20) == large + 7 - 3 + 5 + 11 - 20);
            Check((await ReturnWrappedNativeInt(-42, yield)).Value == -42);
            Check(await PassThrough<nint>(nint.MinValue, yield) == nint.MinValue);
            Check(await PassThrough<nuint>(nuint.MaxValue, yield) == nuint.MaxValue);
            NativeInts passed = await PassThrough(pair, yield);
            Check(passed.A == -3 && passed.B == 5);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<long> ReturnLong(bool yield)
    {
        if (yield) await Task.Yield();
        return long.MinValue + 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<double> ReturnDouble(bool yield)
    {
        if (yield) await Task.Yield();
        return 0.1 + 0.2;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<Mixed> ReturnStruct(bool yield)
    {
        if (yield) await Task.Yield();
        return new Mixed { A = 1, B = "struct", C = 3, D = new object[4], E = Guid.Empty, F = 6 };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(int, string)> ReturnTuple(bool yield)
    {
        if (yield) await Task.Yield();
        return (1, "one");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<string?> ReturnNull(bool yield)
    {
        if (yield) await Task.Yield();
        return null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<byte> ReturnByte(bool yield)
    {
        if (yield) await Task.Yield();
        return 0xFE;
    }

    private static async Task TestReturnValues()
    {
        foreach (bool yield in new[] { false, true, true, false })
        {
            Check(await ReturnLong(yield) == long.MinValue + 1);
            Check(await ReturnDouble(yield) == 0.1 + 0.2);
            Check((await ReturnStruct(yield)).Matches(1, "struct", 3, 4, Guid.Empty, 6));
            Check(await ReturnTuple(yield) == (1, "one"));
            Check(await ReturnNull(yield) is null);
            Check(await ReturnByte(yield) == 0xFE);
        }

        // Tasks that are awaited later, or more than once.
        Task<long> task = ReturnLong(yield: true);
        Task<Mixed> structTask = ReturnStruct(yield: true);
        // Native targets run the yielded continuation on another thread, which may already have finished it.
        if (OperatingSystem.IsBrowser() || OperatingSystem.IsWasi())
        {
            Check(!task.IsCompleted);
        }
        Check((await structTask).F == 6);
        Check(await task == long.MinValue + 1);
        Check(await task == long.MinValue + 1);
    }

    private static async Task TestTryCatchFinally()
    {
        var log = new List<string>();

        // An exception thrown by the callee before it suspends.
        try
        {
            log.Add("try1");
            await ThrowSynchronously("sync");
            log.Add("unreachable");
        }
        catch (InvalidOperationException e)
        {
            log.Add("catch1:" + e.Message);
        }
        finally
        {
            log.Add("finally1");
        }

        // An exception thrown by the callee after we have been suspended.
        try
        {
            log.Add("try2");
            await YieldAndThrow("async");
            log.Add("unreachable");
        }
        catch (InvalidOperationException e) when (e.Message == "async")
        {
            log.Add("catch2:" + e.Message);
        }
        finally
        {
            log.Add("finally2");
        }

        // No exception: the "finally" must run exactly once, after the resumption.
        int local = 1;
        try
        {
            log.Add("try3");
            local += await YieldAndReturn(10);
            await Task.Delay(1);
            local += await ReturnSynchronously(100);
        }
        catch (Exception)
        {
            log.Add("unreachable");
        }
        finally
        {
            log.Add("finally3:" + local);
        }

        // Nested regions with awaits at every level and an exception thrown by this method after a resumption.
        try
        {
            log.Add("outer");
            await Task.Yield();
            try
            {
                log.Add("inner");
                try
                {
                    await Task.Yield();
                    log.Add("innermost");
                    if (local == 111)
                    {
                        throw new ArgumentException("thrown");
                    }
                }
                finally
                {
                    log.Add("innermost-finally");
                }
            }
            catch (InvalidOperationException)
            {
                log.Add("unreachable");
            }
            finally
            {
                log.Add("inner-finally");
            }
        }
        catch (ArgumentException e)
        {
            log.Add("outer-catch:" + e.Message);
        }

        // A filter that rejects the exception; the next region catches it.
        try
        {
            try
            {
                await YieldAndThrow("filtered");
            }
            catch (InvalidOperationException e) when (e.Message == "something else")
            {
                log.Add("unreachable");
            }
        }
        catch (InvalidOperationException e)
        {
            log.Add("catch5:" + e.Message);
        }

        // Loops inside protected regions and protected regions inside loops.
        int caught = 0;
        for (int i = 0; i < 20; i++)
        {
            try
            {
                if (i % 2 == 0)
                {
                    await YieldAndThrow(i.ToString());
                }
                else
                {
                    await Task.Yield();
                }
            }
            catch (InvalidOperationException e)
            {
                caught += int.Parse(e.Message);
            }
        }
        log.Add("caught:" + caught);

        string expected = "try1,catch1:sync,finally1,try2,catch2:async,finally2,try3,finally3:111,outer,inner,innermost," +
            "innermost-finally,inner-finally,outer-catch:thrown,catch5:filtered,caught:90";
        string actual = string.Join(",", log);
        Check(actual == expected, actual);
    }

    private static async Task TestAwaitsInHandlers()
    {
        var log = new List<string>();
        try
        {
            try
            {
                await YieldAndThrow("first");
            }
            catch (InvalidOperationException e)
            {
                // The C# compiler moves these awaits out of the handler.
                log.Add("catch:" + e.Message + ":" + await YieldAndReturn(1));
                throw;
            }
            finally
            {
                await Task.Yield();
                log.Add("finally:" + await YieldAndReturn(2));
            }
        }
        catch (InvalidOperationException e)
        {
            log.Add("rethrown:" + e.Message);
            Check(e.StackTrace is not null);
        }

        string actual = string.Join(",", log);
        Check(actual == "catch:first:1,finally:2,rethrown:first", actual);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<int> ThrowAtDepth(int depth, bool yield)
    {
        if (depth == 0)
        {
            if (yield)
            {
                await Task.Delay(1);
            }
            throw new CustomException(depth.ToString());
        }

        int local = depth * 2;
        try
        {
            return await ThrowAtDepth(depth - 1, yield) + local;
        }
        finally
        {
            s_unwoundFrames += local / depth / 2;
        }
    }

    private static int s_unwoundFrames;

    private static async Task TestExceptionsAfterResumption()
    {
        foreach (bool yield in new[] { false, true })
        {
            s_unwoundFrames = 0;
            CustomException? caught = null;
            try
            {
                await ThrowAtDepth(10, yield);
            }
            catch (CustomException e)
            {
                caught = e;
            }
            Check(caught is { Message: "0" });
            Check(s_unwoundFrames == 10);
            Check(!string.IsNullOrEmpty(caught!.StackTrace));
        }

        // An exception that is not handled by an async method ends up in its task.
        Task<int> faulted = YieldAndThrow("faulted");
        try
        {
            await Task.WhenAny(faulted);
            Check(faulted.IsFaulted && faulted.Exception!.InnerException is InvalidOperationException { Message: "faulted" });
            await faulted;
            Check(false, "unreachable");
        }
        catch (InvalidOperationException e)
        {
            Check(e.Message == "faulted");
        }

        // Exceptions that come from tasks which are not async methods.
        try
        {
            await Task.FromException<int>(new CustomException("from exception"));
            Check(false, "unreachable");
        }
        catch (CustomException e)
        {
            Check(e.Message == "from exception");
        }

        try
        {
            await Task.Run(static void () => throw new CustomException("from the pool"));
            Check(false, "unreachable");
        }
        catch (CustomException e)
        {
            Check(e.Message == "from the pool");
        }

        var source = new TaskCompletionSource<int>();
        Task<int> waiter = AwaitAndAdd(source.Task, 1);
        await Task.Yield();
        Check(!waiter.IsCompleted);
        source.SetException(new CustomException("from the source"));
        try
        {
            await waiter;
            Check(false, "unreachable");
        }
        catch (CustomException e)
        {
            Check(e.Message == "from the source");
        }

        // The method can go on after handling an exception that resumed it.
        Check(await YieldAndReturn(5) == 5);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<int> AwaitAndAdd(Task<int> task, int addend) => await task + addend;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async ValueTask<int> ValueTaskOf(int value, bool yield)
    {
        if (yield) await Task.Yield();
        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async ValueTask ValueTaskThatThrows(bool yield)
    {
        if (yield) await Task.Yield();
        throw new CustomException("value task");
    }

    private sealed class ManualSource : IValueTaskSource<int>
    {
        private ManualResetValueTaskSourceCore<int> _core;

        public ValueTask<int> AsValueTask() => new ValueTask<int>(this, _core.Version);
        public void SetResult(int result) => _core.SetResult(result);
        public void SetException(Exception e) => _core.SetException(e);
        public void Reset() => _core.Reset();

        public int GetResult(short token) => _core.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);
    }

    private static async Task TestValueTasks()
    {
        int sum = 0;
        for (int i = 0; i < 50; i++)
        {
            sum += await ValueTaskOf(i, yield: i % 5 == 0);
        }
        Check(sum == 1225);

        foreach (bool yield in new[] { false, true })
        {
            try
            {
                await ValueTaskThatThrows(yield);
                Check(false, "unreachable");
            }
            catch (CustomException e)
            {
                Check(e.Message == "value task");
            }
        }

        Check(await ValueTaskOf(3, yield: true).AsTask() == 3);
        Check(await ValueTaskOf(4, yield: true).ConfigureAwait(false) == 4);

        // Value tasks backed by a source: already completed, completed later, and faulted.
        var source = new ManualSource();
        source.SetResult(10);
        Check(await source.AsValueTask() == 10);

        source.Reset();
        ValueTask<int> pending = source.AsValueTask();
        Check(!pending.IsCompleted);
        Task completer = CompleteLater(source, 20);
        Check(await pending == 20);
        await completer;

        source.Reset();
        pending = source.AsValueTask();
        completer = FailLater(source);
        try
        {
            await pending;
            Check(false, "unreachable");
        }
        catch (CustomException e)
        {
            Check(e.Message == "source");
        }
        await completer;

        static async Task CompleteLater(ManualSource source, int result)
        {
            await Task.Delay(1);
            source.SetResult(result);
        }

        static async Task FailLater(ManualSource source)
        {
            await Task.Yield();
            source.SetException(new CustomException("source"));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<int> CountUntilCanceled(CancellationToken token)
    {
        int count = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            await Task.Yield();
            count++;
            if (count == 50)
            {
                s_cancelAfterFifty!.Cancel();
            }
        }
    }

    private static CancellationTokenSource? s_cancelAfterFifty;

    private static async Task TestCancellation()
    {
        // A token that is already canceled.
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            try
            {
                await Task.Delay(1000, canceled.Token);
                Check(false, "unreachable");
            }
            catch (OperationCanceledException e)
            {
                Check(e.CancellationToken == canceled.Token);
            }
        }

        // Cancellation by a timer while we are suspended.
        using (var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(10)))
        {
            bool sawCancellation = false;
            try
            {
                await Task.Delay(Timeout.Infinite, timeout.Token);
            }
            catch (TaskCanceledException)
            {
                sawCancellation = true;
            }
            finally
            {
                Check(timeout.IsCancellationRequested);
            }
            Check(sawCancellation);
        }

        // Cooperative cancellation observed by a loop after a resumption.
        using (var source = new CancellationTokenSource())
        {
            s_cancelAfterFifty = source;
            Task<int> counting = CountUntilCanceled(source.Token);
            try
            {
                await counting;
                Check(false, "unreachable");
            }
            catch (OperationCanceledException e)
            {
                Check(e.CancellationToken == source.Token);
            }
            Check(counting.IsCanceled);
        }

        // Cancellation of a task completion source through a registration, from another async flow.
        using (var source = new CancellationTokenSource())
        {
            var completion = new TaskCompletionSource<int>();
            using CancellationTokenRegistration registration =
                source.Token.Register(() => completion.TrySetCanceled(source.Token));

            Task<int> waiter = AwaitAndAdd(completion.Task, 1);
            Task canceler = CancelLater(source);
            try
            {
                await waiter;
                Check(false, "unreachable");
            }
            catch (OperationCanceledException)
            {
            }
            await canceler;
            Check(waiter.IsCanceled);
        }

        // Cancellation that loses the race: the result is observed instead.
        using (var source = new CancellationTokenSource())
        {
            Check(await Task.Run(() => 7, source.Token) == 7);
            source.Cancel();
        }

        static async Task CancelLater(CancellationTokenSource source)
        {
            await Task.Delay(1);
            source.Cancel();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<T> YieldAndReturnGeneric<T>(T value)
    {
        await Task.Yield();
        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<string> DescribeGeneric<T>(T value)
    {
        string name = typeof(T).Name;
        T copy = await YieldAndReturnGeneric(value);
        return $"{name}:{copy}:{typeof(List<T>).Name}";
    }

    private class GenericBox<T> where T : notnull
    {
        private readonly T _value;

        public GenericBox(T value) => _value = value;

        public async Task<T> GetAsync()
        {
            await Task.Yield();
            return _value;
        }

        public async Task<(T, U)> PairAsync<U>(U other)
        {
            Type before = typeof(Dictionary<T, U>);
            await Task.Delay(1);
            Check(before == typeof(Dictionary<T, U>));
            return (_value, other);
        }

        public static async Task<T[]> RepeatAsync(T value, int count)
        {
            var array = new T[count];
            for (int i = 0; i < count; i++)
            {
                array[i] = await YieldAndReturnGeneric(value);
            }
            return array;
        }
    }

    private static async Task TestGenerics()
    {
        Check(await YieldAndReturnGeneric(1) == 1);
        Check(await YieldAndReturnGeneric("s") == "s");
        Check(await YieldAndReturnGeneric(1.5) == 1.5);
        Check((await YieldAndReturnGeneric(new Mixed { B = "g", F = 3 })).F == 3);
        Check(await YieldAndReturnGeneric<object?>(null) is null);

        // Shared (over reference types) and unshared instantiations.
        Check(await DescribeGeneric(5) == "Int32:5:List`1");
        Check(await DescribeGeneric("str") == "String:str:List`1");
        Check(await DescribeGeneric(new Version(1, 2)) == "Version:1.2:List`1");

        Check(await new GenericBox<string>("boxed").GetAsync() == "boxed");
        Check(await new GenericBox<int>(11).GetAsync() == 11);
        Check(await new GenericBox<string>("a").PairAsync<object>("b") == ("a", (object)"b"));
        Check(await new GenericBox<Version>(new Version(3, 4)).PairAsync(5) == (new Version(3, 4), 5));
        Check(await new GenericBox<long>(6).PairAsync("seven") == (6, "seven"));

        string[] strings = await GenericBox<string>.RepeatAsync("r", 3);
        Check(strings.Length == 3 && strings[2] == "r");
        Guid[] guids = await GenericBox<Guid>.RepeatAsync(Guid.Empty, 2);
        Check(guids.Length == 2);
    }

    private abstract class Shape
    {
        public abstract Task<double> AreaAsync();

        public virtual async Task<string> NameAsync()
        {
            await Task.Yield();
            return "shape";
        }
    }

    private sealed class Square(double side) : Shape
    {
        public override async Task<double> AreaAsync()
        {
            await Task.Yield();
            return side * side;
        }

        public override async Task<string> NameAsync() => "square of " + await base.NameAsync();
    }

    private sealed class Circle(double radius) : Shape
    {
        // Not an async method: returns a task directly.
        public override Task<double> AreaAsync() => Task.FromResult(Math.PI * radius * radius);
    }

    private interface IAdder
    {
        Task<int> AddAsync(int a, int b);
        ValueTask<T> EchoAsync<T>(T value);
    }

    private sealed class ClassAdder : IAdder
    {
        public async Task<int> AddAsync(int a, int b)
        {
            await Task.Yield();
            return a + b;
        }

        public async ValueTask<T> EchoAsync<T>(T value)
        {
            await Task.Yield();
            return value;
        }
    }

    private struct StructAdder(int bias) : IAdder
    {
        public async Task<int> AddAsync(int a, int b)
        {
            int local = bias;
            await Task.Yield();
            return a + b + local;
        }

        public async ValueTask<T> EchoAsync<T>(T value)
        {
            await Task.Delay(1);
            return value;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<int> AddViaConstraint<TAdder>(TAdder adder, int a, int b) where TAdder : IAdder =>
        await adder.AddAsync(a, b) + await adder.EchoAsync(1);

    private static async Task TestVirtualAndInterfaceCalls()
    {
        Shape[] shapes = [new Square(3), new Circle(1), new Square(2)];
        double area = 0;
        foreach (Shape shape in shapes)
        {
            area += await shape.AreaAsync();
        }
        Check(Math.Abs(area - (13 + Math.PI)) < 1e-9);
        Check(await shapes[0].NameAsync() == "square of shape");
        Check(await shapes[1].NameAsync() == "shape");

        IAdder[] adders = [new ClassAdder(), new StructAdder(100)];
        int sum = 0;
        foreach (IAdder adder in adders)
        {
            sum += await adder.AddAsync(1, 2);
            sum += await adder.EchoAsync(10);
            Check(await adder.EchoAsync("echo") == "echo");
        }
        Check(sum == 126);

        Check(await AddViaConstraint(new ClassAdder(), 1, 2) == 4);
        Check(await AddViaConstraint(new StructAdder(10), 1, 2) == 14);
    }

    private static async Task TestDelegatesAndLambdas()
    {
        int captured = 10;
        Func<int, Task<int>> lambda = async x =>
        {
            await Task.Yield();
            captured += x;
            return captured;
        };
        Check(await lambda(5) == 15);
        Check(await lambda(5) == 20);
        Check(captured == 20);

        Func<int, Task<int>> methodGroup = YieldAndReturn;
        Check(await methodGroup(3) == 3);

        Func<Task> voidLambda = async () => await Task.Delay(1);
        await voidLambda();

        async Task<int> LocalFunction(int x)
        {
            await Task.Yield();
            return x * captured;
        }
        Check(await LocalFunction(2) == 40);

        static async ValueTask<string> StaticLocalFunction(string s)
        {
            await Task.Yield();
            return s + s;
        }
        Check(await StaticLocalFunction("ab") == "abab");

        // An async method used as a callback of non-async code.
        Task<int>[] tasks = Array.ConvertAll(new[] { 1, 2, 3 }, i => YieldAndReturn(i * 10));
        int[] results = await Task.WhenAll(tasks);
        Check(results is [10, 20, 30]);
    }

    private readonly struct CountdownAwaitable(int ticks)
    {
        public Awaiter GetAwaiter() => new Awaiter(ticks);

        public readonly struct Awaiter(int ticks) : ICriticalNotifyCompletion
        {
            public bool IsCompleted => ticks == 0;
            public int GetResult() => ticks;
            public void OnCompleted(Action continuation) => UnsafeOnCompleted(continuation);

            public void UnsafeOnCompleted(Action continuation)
            {
                s_customAwaiterSuspensions++;
                ThreadPool.QueueUserWorkItem(static state => ((Action)state!)(), continuation);
            }
        }
    }

    private sealed class ClassAwaitable : INotifyCompletion
    {
        private Action? _continuation;
        private string? _result;

        public ClassAwaitable GetAwaiter() => this;
        public bool IsCompleted => _result is not null;
        public string GetResult() => _result ?? throw new InvalidOperationException("not completed");
        public void OnCompleted(Action continuation)
        {
            Interlocked.Exchange(ref _continuation, continuation);
            // Complete can run between the check of IsCompleted and this call: then it found no continuation to run.
            if (Volatile.Read(ref _result) is not null && Interlocked.Exchange(ref _continuation, null) is Action pending)
            {
                ThreadPool.QueueUserWorkItem(static state => ((Action)state!)(), pending);
            }
        }

        public void Complete(string result)
        {
            Volatile.Write(ref _result, result);
            Interlocked.Exchange(ref _continuation, null)?.Invoke();
        }
    }

    private static int s_customAwaiterSuspensions;

    private static async Task TestCustomAwaiters()
    {
        s_customAwaiterSuspensions = 0;
        Check(await new CountdownAwaitable(0) == 0);
        Check(await new CountdownAwaitable(3) == 3);
        Check(s_customAwaiterSuspensions == 1);

        var awaitable = new ClassAwaitable();
        Task completer = CompleteLater(awaitable);
        Check(await awaitable == "completed");
        Check(await awaitable == "completed");
        await completer;

        // Awaitables of the core library that are not tasks.
        await Task.Yield();
        Check(await YieldAndReturn(1).ConfigureAwait(false) == 1);
        await Task.Delay(1).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await Task.FromException(new CustomException("suppressed")).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        static async Task CompleteLater(ClassAwaitable awaitable)
        {
            await Task.Delay(1);
            awaitable.Complete("completed");
        }
    }

    private static readonly AsyncLocal<string?> s_asyncLocal = new AsyncLocal<string?>();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<string?> ChangeAsyncLocal(string value, bool yield)
    {
        string? before = s_asyncLocal.Value;
        s_asyncLocal.Value = value;
        if (yield) await Task.Yield();
        Check(s_asyncLocal.Value == value);
        return before;
    }

    private static async Task TestAsyncLocals()
    {
        s_asyncLocal.Value = "outer";
        await Task.Yield();
        Check(s_asyncLocal.Value == "outer");

        // Changes made by an async callee do not leak into the caller, whether or not the callee suspends.
        Check(await ChangeAsyncLocal("inner", yield: true) == "outer");
        Check(s_asyncLocal.Value == "outer");
        Check(await ChangeAsyncLocal("inner", yield: false) == "outer");
        Check(s_asyncLocal.Value == "outer");

        Check(await Task.Run(static () => s_asyncLocal.Value) == "outer");

        s_asyncLocal.Value = "changed";
        await Task.Delay(1);
        Check(s_asyncLocal.Value == "changed");
        s_asyncLocal.Value = null;
    }

    private static async IAsyncEnumerable<int> RangeAsync(int count)
    {
        for (int i = 0; i < count; i++)
        {
            await Task.Yield();
            yield return i;
        }
    }

    private sealed class AsyncDisposable(List<string> log, string name) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Task.Yield();
            log.Add("disposed " + name);
        }
    }

    private static async Task TestAsyncEnumerablesAndDisposables()
    {
        int sum = 0;
        await foreach (int item in RangeAsync(20))
        {
            sum += item;
            if (item % 7 == 0)
            {
                await Task.Delay(1);
            }
        }
        Check(sum == 190);

        var log = new List<string>();
        await using (new AsyncDisposable(log, "outer"))
        {
            await using var inner = new AsyncDisposable(log, "inner");
            log.Add("body");
            await Task.Yield();
        }
        Check(string.Join(",", log) == "body,disposed inner,disposed outer");

        try
        {
            await using var throwing = new AsyncDisposable(log, "throwing");
            await YieldAndThrow("in using");
        }
        catch (InvalidOperationException)
        {
            log.Add("caught");
        }
        Check(log[^2] == "disposed throwing" && log[^1] == "caught");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<int> Worker(int id, TaskCompletionSource<int> gate)
    {
        int result = id;
        for (int i = 0; i < 5; i++)
        {
            await Task.Yield();
            result += i;
        }
        result += await gate.Task;
        await Task.Delay(id % 3);
        return result;
    }

    private static async Task TestConcurrency()
    {
        // Many methods suspended at the same time, on different kinds of awaits.
        var gate = new TaskCompletionSource<int>();
        var workers = new Task<int>[64];
        for (int i = 0; i < workers.Length; i++)
        {
            workers[i] = Worker(i, gate);
        }

        await Task.Delay(5);
        foreach (Task<int> worker in workers)
        {
            Check(!worker.IsCompleted);
        }
        Collect();
        gate.SetResult(1000);

        int[] results = await Task.WhenAll(workers);
        for (int i = 0; i < results.Length; i++)
        {
            Check(results[i] == i + 10 + 1000);
        }

        Task<int> slow = Slow();
        Task<int> fast = YieldAndReturn(1);
        Task<int> first = await Task.WhenAny(slow, fast);
        Check(first == fast && await first == 1);
        Check(await slow == 2);

        int fromPool = await Task.Run(async () =>
        {
            await Task.Yield();
            return await YieldAndReturn(42);
        });
        Check(fromPool == 42);

        static async Task<int> Slow()
        {
            await Task.Delay(30);
            return 2;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<long> Fibonacci(int n, bool yield)
    {
        if (n < 2)
        {
            if (yield)
            {
                await Task.Yield();
            }
            return n;
        }

        long first = await Fibonacci(n - 1, yield);
        long second = await Fibonacci(n - 2, yield);
        return first + second;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<int> Descend(int depth)
    {
        if (depth == 0)
        {
            await Task.Delay(1);
            return 0;
        }

        var filler = new Mixed { A = depth, B = "frame", F = depth };
        int below = await Descend(depth - 1);
        return below + (int)filler.A - filler.F + 1;
    }

    private static async Task TestRecursion()
    {
        Check(await Fibonacci(20, yield: false) == 6765);
        Check(await Fibonacci(15, yield: true) == 610);

        // A long chain of suspended callers, all resumed by one completion.
        Check(await Descend(500) == 500);
        Collect();
        Check(await Descend(500) == 500);
    }
}

internal sealed class TestFailedException(string message) : Exception(message);

internal sealed class CustomException(string message) : Exception(message);
