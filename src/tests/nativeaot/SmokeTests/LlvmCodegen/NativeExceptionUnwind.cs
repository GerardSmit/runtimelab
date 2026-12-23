// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// With the native exception handling model, the runtime unwinds the native stack to the landing pad of a handler. On
// some targets it does so without the unwinder of the OS, and has to find the frames, their landing pads and their
// saved registers itself. This test throws through frames of different kinds and checks that the right handlers run
// and that locals that live across the try keep their values, which are often in nonvolatile registers.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

internal static unsafe class Program
{
    private const int ThreadCount = 8;
    private const int ThrowsPerThread = 500;
    private const int ManyFrames = 30;
    private const int LargeFrameSize = 100_000;
    private const int ThrownValue = 1234;

    private sealed class TestException(int value) : Exception
    {
        public int Value { get; } = value;
    }

    private struct LargeStruct
    {
        public long A;
        public long B;
        public long C;
        public long D;
        public double E;
        public double F;
    }

    private struct LargeBuffer
    {
        public fixed byte Bytes[LargeFrameSize];
    }

    private sealed class Node(int value)
    {
        public int Value = value;
    }

    private static int s_failures;
    private static int s_finallyCount;
    private static int s_startedThreads;

    // The compiler does not know the value, so it cannot compute what depends on it in advance.
    private static volatile int s_one = 1;

    private static int Main()
    {
        // This is the first test, so that the threads also do the first throw of the process at the same time.
        ManyThreads();

        SameFrame();
        ManyFramesUp();
        LiveIntegers();
        LiveDoubles();
        FinallyFrames();
        FaultFrames();
        ThrowInFinally();
        CatchInFinally();
        ThrowInCatch();
        Rethrow();
        Filters();
        ManyArgumentsAndStructReturn();
        NullReference();
        LargeFrames();
        CollectInFinally();

        Console.WriteLine(s_failures == 0 ? "PASSED" : $"{s_failures} checks FAILED");
        return s_failures == 0 ? 100 : 1;
    }

    private static void Check(bool condition, string what, [CallerMemberName] string test = "")
    {
        if (!condition)
        {
            s_failures++;
            Console.WriteLine($"FAILED: {test}: {what}");
        }
    }

    private static long Opaque(long value) => value * s_one;

    private static double Opaque(double value) => value * s_one;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Throw(int value)
    {
        // The condition keeps the code after the calls of this method alive.
        if (s_one != 0)
        {
            throw new TestException(value);
        }
    }

    private static void ManyThreads()
    {
        bool[] succeeded = new bool[ThreadCount];
        Thread[] threads = new Thread[ThreadCount];
        for (int i = 0; i < ThreadCount; i++)
        {
            int index = i;
            threads[i] = new Thread(() => succeeded[index] = ThrowOnThread(index));
            threads[i].Start();
        }

        for (int i = 0; i < ThreadCount; i++)
        {
            threads[i].Join();
            Check(succeeded[i], $"wrong result on thread {i}");
        }
    }

    private static bool ThrowOnThread(int index)
    {
        Interlocked.Increment(ref s_startedThreads);
        while (Volatile.Read(ref s_startedThreads) != ThreadCount)
        {
            Thread.SpinWait(1);
        }

        bool success = true;
        for (int i = 0; i < ThrowsPerThread; i++)
        {
            success &= IntegersAcrossTry(index * 1000 + i, depth: i % 5);
            success &= DoublesAcrossTry(index * 1000 + i, depth: i % 5);
        }
        return success;
    }

    private static void SameFrame()
    {
        int sum = 0;
        for (int i = 1; i <= 3; i++)
        {
            try
            {
                throw new TestException(i);
            }
            catch (TestException e)
            {
                sum += e.Value;
            }
        }
        Check(sum == 6, $"sum is {sum}");
    }

    private static void ManyFramesUp()
    {
        int value = 0;
        try
        {
            OverwriteRegistersAndThrow(ManyFrames);
        }
        catch (TestException e)
        {
            value = e.Value;
        }
        Check(value == ThrownValue, $"value is {value}");
    }

    private static void LiveIntegers()
    {
        for (int depth = 0; depth < 4; depth++)
        {
            Check(IntegersAcrossTry(depth * 100, depth), $"wrong values with {depth} frames");
        }
    }

    private static void LiveDoubles()
    {
        for (int depth = 0; depth < 4; depth++)
        {
            Check(DoublesAcrossTry(depth * 100, depth), $"wrong values with {depth} frames");
        }
    }

    // Has enough values that live across the call for all nonvolatile registers.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IntegersAcrossTry(int seed, int depth)
    {
        long a = Opaque(seed + 1L);
        long b = Opaque(seed + 2L);
        long c = Opaque(seed + 3L);
        long d = Opaque(seed + 4L);
        long e = Opaque(seed + 5L);
        long f = Opaque(seed + 6L);
        long g = Opaque(seed + 7L);
        long h = Opaque(seed + 8L);
        long i = Opaque(seed + 9L);
        long j = Opaque(seed + 10L);
        long k = Opaque(seed + 11L);
        long l = Opaque(seed + 12L);
        bool caught = false;
        try
        {
            OverwriteRegistersAndThrow(depth);
        }
        catch (TestException exception)
        {
            caught = (exception.Value == ThrownValue) &&
                (a == seed + 1) && (d == seed + 4) && (g == seed + 7) && (j == seed + 10);
        }

        return caught &&
            (a == seed + 1) && (b == seed + 2) && (c == seed + 3) && (d == seed + 4) && (e == seed + 5) && (f == seed + 6) &&
            (g == seed + 7) && (h == seed + 8) && (i == seed + 9) && (j == seed + 10) && (k == seed + 11) && (l == seed + 12);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool DoublesAcrossTry(int seed, int depth)
    {
        double a = Opaque(seed + 0.5);
        double b = Opaque(seed + 1.5);
        double c = Opaque(seed + 2.5);
        double d = Opaque(seed + 3.5);
        double e = Opaque(seed + 4.5);
        double f = Opaque(seed + 5.5);
        double g = Opaque(seed + 6.5);
        double h = Opaque(seed + 7.5);
        double i = Opaque(seed + 8.5);
        double j = Opaque(seed + 9.5);
        bool caught = false;
        try
        {
            OverwriteRegistersAndThrow(depth);
        }
        catch (TestException exception)
        {
            caught = (exception.Value == ThrownValue) && (a == seed + 0.5) && (d == seed + 3.5) && (g == seed + 6.5);
        }

        return caught &&
            (a == seed + 0.5) && (b == seed + 1.5) && (c == seed + 2.5) && (d == seed + 3.5) && (e == seed + 4.5) &&
            (f == seed + 5.5) && (g == seed + 6.5) && (h == seed + 7.5) && (i == seed + 8.5) && (j == seed + 9.5);
    }

    // The values live across the calls, so each frame saves the nonvolatile registers and uses them for its own values.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double OverwriteRegistersAndThrow(int depth)
    {
        long a = Opaque(-1L);
        long b = Opaque(-2L);
        long c = Opaque(-3L);
        long d = Opaque(-4L);
        long e = Opaque(-5L);
        long f = Opaque(-6L);
        long g = Opaque(-7L);
        long h = Opaque(-8L);
        long i = Opaque(-9L);
        long j = Opaque(-10L);
        double m = Opaque(-1.25);
        double n = Opaque(-2.25);
        double o = Opaque(-3.25);
        double p = Opaque(-4.25);
        double q = Opaque(-5.25);
        double r = Opaque(-6.25);
        double s = Opaque(-7.25);
        double t = Opaque(-8.25);

        double result = 0;
        if (depth == 0)
        {
            Throw(ThrownValue);
        }
        else
        {
            result = OverwriteRegistersAndThrow(depth - 1);
        }

        return result + (a ^ b ^ c ^ d ^ e ^ f ^ g ^ h ^ i ^ j) + m * n + o * p + q * r + s * t;
    }

    private static void FinallyFrames()
    {
        s_finallyCount = 0;
        int value = 0;
        try
        {
            RecurseWithFinally(ManyFrames);
        }
        catch (TestException e)
        {
            value = e.Value;
        }
        Check(value == ThrownValue, $"value is {value}");
        Check(s_finallyCount == ManyFrames + 1, $"{s_finallyCount} finally handlers ran in order");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long RecurseWithFinally(int depth)
    {
        long expectedCount = Opaque((long)depth);
        try
        {
            if (depth == 0)
            {
                Throw(ThrownValue);
                return 0;
            }
            return RecurseWithFinally(depth - 1) + expectedCount;
        }
        finally
        {
            // The innermost finally, with depth zero, runs first.
            if (s_finallyCount == expectedCount)
            {
                s_finallyCount++;
            }
        }
    }

    private static void FaultFrames()
    {
        s_finallyCount = 0;
        int value = 0;
        int sum = 0;
        try
        {
            foreach (int depth in Iterate(4))
            {
                sum += depth;
            }
        }
        catch (TestException e)
        {
            value = e.Value;
        }
        Check(value == ThrownValue, $"value is {value}");
        Check(sum == 10, $"sum is {sum}");
        Check(s_finallyCount == 5, $"{s_finallyCount} finally handlers ran");
    }

    // The C# compiler emits a fault handler around the body of an iterator with a finally.
    private static IEnumerable<int> Iterate(int depth)
    {
        try
        {
            yield return depth;
            if (depth == 0)
            {
                Throw(ThrownValue);
            }
            else
            {
                foreach (int inner in Iterate(depth - 1))
                {
                    yield return inner;
                }
            }
        }
        finally
        {
            s_finallyCount++;
        }
    }

    private static void ThrowInFinally()
    {
        int value = 0;
        try
        {
            ReplaceExceptionInFinally();
        }
        catch (TestException e)
        {
            value = e.Value;
        }
        Check(value == 2, $"value is {value}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ReplaceExceptionInFinally()
    {
        try
        {
            Throw(1);
        }
        finally
        {
            Throw(2);
        }
    }

    private static void CatchInFinally()
    {
        s_finallyCount = 0;
        int value = 0;
        try
        {
            ThrowAndCatchInFinally();
        }
        catch (TestException e)
        {
            value = e.Value;
        }
        Check(value == 1, $"value is {value}");
        Check(s_finallyCount == 2, $"the finally caught {s_finallyCount}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowAndCatchInFinally()
    {
        try
        {
            Throw(1);
        }
        finally
        {
            try
            {
                Throw(2);
            }
            catch (TestException e)
            {
                s_finallyCount = e.Value;
            }
        }
    }

    private static void ThrowInCatch()
    {
        int inner = 0;
        int outer = 0;
        try
        {
            try
            {
                Throw(1);
            }
            catch (TestException e)
            {
                inner = e.Value;
                Throw(2);
            }
        }
        catch (TestException e)
        {
            outer = e.Value;
        }
        Check(inner == 1 && outer == 2, $"values are {inner} and {outer}");
    }

    private static void Rethrow()
    {
        s_finallyCount = 0;
        TestException exception = new TestException(ThrownValue);
        Exception caught = null;
        try
        {
            CatchAndRethrow(exception, depth: 3);
        }
        catch (Exception e)
        {
            caught = e;
        }
        Check(ReferenceEquals(caught, exception), "another exception was caught");
        Check(s_finallyCount == 4, $"{s_finallyCount} handlers rethrew the exception");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CatchAndRethrow(TestException exception, int depth)
    {
        try
        {
            if (depth == 0)
            {
                throw exception;
            }
            CatchAndRethrow(exception, depth - 1);
        }
        catch (TestException)
        {
            s_finallyCount++;
            throw;
        }
    }

    private static void Filters()
    {
        s_finallyCount = 0;
        int handler = 0;
        int finallyCountInFilter = -1;
        try
        {
            FilterOut(ThrownValue + 1);
        }
        catch (InvalidOperationException)
        {
            handler = 1;
        }
        catch (TestException e) when (e.Value == ThrownValue + 1)
        {
            handler = 2;
        }
        catch (TestException e) when (IsValue(e, ThrownValue, out finallyCountInFilter))
        {
            handler = 3;
        }
        Check(handler == 3, $"handler {handler} ran");
        Check(finallyCountInFilter == 0, "a finally ran before the filter");
        Check(s_finallyCount == 1, $"{s_finallyCount} finally handlers ran");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FilterOut(int value)
    {
        try
        {
            OverwriteRegistersAndThrow(1);
        }
        catch (TestException e) when (e.Value == value)
        {
            Check(false, "the handler of a false filter ran");
        }
        finally
        {
            s_finallyCount++;
        }
    }

    private static bool IsValue(TestException exception, int value, out int finallyCount)
    {
        finallyCount = s_finallyCount;
        return exception.Value == value;
    }

    private static void ManyArgumentsAndStructReturn()
    {
        long before = Opaque(17L);
        double beforeDouble = Opaque(17.5);
        LargeStruct result = default;
        result.A = before;
        int value = 0;
        try
        {
            result = ReturnStruct(3, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 1.5, 2.5, 3.5, 4.5, 5.5, 6.5, 7.5, 8.5, 9.5, 10.5);
        }
        catch (TestException e)
        {
            value = e.Value;
        }
        Check(value == ThrownValue, $"value is {value}");
        Check(result.A == 17 && result.F == 0, "the result was assigned");
        Check(before == 17 && beforeDouble == 17.5, "a local has another value");
    }

    // The result does not fit in registers, and neither do the arguments.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static LargeStruct ReturnStruct(int depth,
        long a, long b, long c, long d, long e, long f, long g, long h, long i, long j,
        double k, double l, double m, double n, double o, double p, double q, double r, double s, double t)
    {
        LargeStruct result = default;
        if (depth == 0)
        {
            Throw(ThrownValue);
        }
        else
        {
            result = ReturnStruct(depth - 1, j, a, b, c, d, e, f, g, h, i, t, k, l, m, n, o, p, q, r, s);
        }

        result.A += a + b + c;
        result.B += d + e + f;
        result.C += g + h;
        result.D += i + j;
        result.E += k + l + m + n + o;
        result.F += p + q + r + s + t;
        return result;
    }

    private static void NullReference()
    {
        long before = Opaque(17L);
        s_finallyCount = 0;
        bool caught = false;
        try
        {
            ReadValueWithFinally(s_one == 0 ? new Node(1) : null);
        }
        catch (NullReferenceException)
        {
            caught = true;
        }
        Check(caught, "no exception");
        Check(s_finallyCount == 1, $"{s_finallyCount} finally handlers ran");
        Check(before == 17, "a local has another value");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReadValueWithFinally(Node node)
    {
        try
        {
            return ReadValue(node);
        }
        finally
        {
            s_finallyCount++;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReadValue(Node node) => node.Value;

    private static void LargeFrames()
    {
        long before = Opaque(17L);
        int value = 0;
        try
        {
            ThrowThroughFixedFrame(LargeFrameSize - 1);
        }
        catch (TestException e)
        {
            value = e.Value;
        }
        Check(value == ThrownValue, $"value is {value} after a frame with a fixed size");

        value = 0;
        try
        {
            ThrowThroughDynamicFrame(LargeFrameSize);
        }
        catch (TestException e)
        {
            value = e.Value;
        }
        Check(value == ThrownValue, $"value is {value} after a frame with a dynamic size");
        Check(before == 17, "a local has another value");

        value = CatchInDynamicFrame(LargeFrameSize);
        Check(value == ThrownValue + 42, $"value is {value} in a frame with a dynamic size");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ThrowThroughFixedFrame(int index)
    {
        LargeBuffer buffer;
        buffer.Bytes[index] = 1;
        WriteAndThrow(&buffer.Bytes[index]);
        return buffer.Bytes[index];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ThrowThroughDynamicFrame(int size)
    {
        byte* buffer = stackalloc byte[size];
        buffer[size - 1] = 1;
        WriteAndThrow(&buffer[size - 1]);
        return buffer[size - 1];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CatchInDynamicFrame(int size)
    {
        byte* buffer = stackalloc byte[size];
        buffer[size - 1] = 1;
        int value = 0;
        try
        {
            WriteAndThrow(&buffer[size - 1]);
        }
        catch (TestException e)
        {
            value = e.Value;
        }
        return value + buffer[size - 1];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void WriteAndThrow(byte* pByte)
    {
        *pByte = 42;
        OverwriteRegistersAndThrow(1);
    }

    private static void CollectInFinally()
    {
        Node before = new Node(17);
        int value = 0;
        try
        {
            ThrowAndCollectInFinally();
        }
        catch (TestException e)
        {
            value = e.Value;
        }
        Check(value == ThrownValue, $"value is {value}");
        Check(before.Value == 17, "an object has another value");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowAndCollectInFinally()
    {
        Node local = new Node(18);
        try
        {
            Throw(ThrownValue);
        }
        finally
        {
            GC.Collect();
            Check(local.Value == 18, "an object has another value");
        }
    }
}
