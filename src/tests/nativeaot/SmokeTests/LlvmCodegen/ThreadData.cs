// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Generated code needs the data of the current thread to allocate, to call native code and to be called by it, to
// access thread statics and to check the limits of its two stacks. It finds this data through thread-local variables
// or, on macOS, through the shadow stack pointer. This test uses all of it on threads with stacks of different sizes,
// in callbacks from native code and at the end of a deep recursion, and checks that each thread has its own.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

internal static unsafe class Program
{
    private const int ThreadCount = 16;
    private const int RoundCount = 10;
    private const int ShortLivedThreadCount = 500;
    private const int SmallStackSize = 128 * 1024;
    private const int SmallBufferSize = 16 * 1024;

    // A 32-bit process may not have the address space for larger stacks.
    private static int LargeStackSize => (IntPtr.Size == 8 ? 256 : 64) * 1024 * 1024;

    private sealed class Node(int value)
    {
        public int Value { get; } = value;
    }

    private struct Pair
    {
        public Node Reference;
        public int Number;
    }

    private static class Generic<T>
    {
        [ThreadStatic]
        public static T t_value;
    }

    [ThreadStatic]
    private static int t_number;

    [ThreadStatic]
    private static Node t_node;

    [ThreadStatic]
    private static Pair t_pair;

    [ThreadStatic]
    private static int t_comparisonCount;

    [ThreadStatic]
    private static Node t_lastComparison;

    private static int s_failures;

    private static int Main()
    {
        Check(UseThread(1, SmallBufferSize), "wrong result on the main thread");
        ManyThreads();
        SmallStacks();
        LargeStack();
        ShortLivedThreads();
        DeepRecursion();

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

    private static void RunThreads(int count, int maxStackSize, Func<int, bool> body, [CallerMemberName] string test = "")
    {
        bool[] succeeded = new bool[count];
        Thread[] threads = new Thread[count];
        for (int i = 0; i < count; i++)
        {
            int index = i;
            threads[i] = new Thread(() => succeeded[index] = body(index), maxStackSize);
            threads[i].Start();
        }

        for (int i = 0; i < count; i++)
        {
            threads[i].Join();
            Check(succeeded[i], $"wrong result on thread {i}", test);
        }
    }

    // The threads have different values at the same time, and each collection moves the objects that they refer to.
    private static void ManyThreads()
    {
        using var barrier = new Barrier(ThreadCount);
        RunThreads(ThreadCount, maxStackSize: 0, index =>
        {
            bool success = HasNoThreadStatics();
            for (int round = 0; round < RoundCount; round++)
            {
                int value = round * ThreadCount + index + 1;
                AllocateGarbage();
                SetThreadStatics(value);
                barrier.SignalAndWait();
                if (index == round % ThreadCount)
                {
                    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                }
                barrier.SignalAndWait();
                success &= HasThreadStatics(value);
            }
            return success;
        });
    }

    private static void SmallStacks() =>
        RunThreads(ThreadCount, SmallStackSize, index => UseThread(index + 1, SmallBufferSize));

    // The buffer is larger than the whole stack of any other thread.
    private static void LargeStack() => RunThreads(1, LargeStackSize, index => UseThread(index + 1, LargeStackSize / 2));

    // The stack of a new thread can be at the address of the stack of one that ended, whose data must be gone.
    private static void ShortLivedThreads()
    {
        for (int i = 0; i < ShortLivedThreadCount; i++)
        {
            int value = i + 1;
            RunThreads(1, SmallStackSize, _ => UseThread(value, SmallBufferSize));
        }
    }

    // The frames of the last levels are far away from the start of both stacks.
    private static void DeepRecursion() =>
        RunThreads(1, LargeStackSize, _ => Recurse(LargeStackSize / 1024) && t_number == 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Recurse(int depth)
    {
        if (depth == 0)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            return SortInNativeCode(depth);
        }

        Node node = CreateNode(depth);
        int level = ++t_number;
        return Recurse(depth - 1) && node.Value == depth && t_number-- == level;
    }

    // The JIT does not know that the caller keeps the object to itself, so it allocates it on the heap.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Node CreateNode(int value) => new Node(value);

    // Expects a thread that has not used its thread statics yet.
    private static bool UseThread(int value, int bufferSize)
    {
        bool success = HasNoThreadStatics();
        SetThreadStatics(value);
        success &= UseBuffer(bufferSize);
        success &= SortInNativeCode(value);
        return success & HasThreadStatics(value);
    }

    private static void SetThreadStatics(int value)
    {
        t_number = value;
        t_node = new Node(value);
        t_pair = new Pair { Reference = new Node(value), Number = value };
        Generic<int>.t_value = value;
        Generic<string>.t_value = value.ToString();
        SetInSharedCode(new Node(value));
    }

    private static bool HasThreadStatics(int value) =>
        t_number == value && t_node?.Value == value && t_pair.Reference?.Value == value && t_pair.Number == value &&
        Generic<int>.t_value == value && Generic<string>.t_value == value.ToString() &&
        GetInSharedCode<Node>()?.Value == value;

    private static bool HasNoThreadStatics() =>
        t_number == 0 && t_node == null && t_pair.Reference == null && t_pair.Number == 0 &&
        Generic<int>.t_value == 0 && Generic<string>.t_value == null && GetInSharedCode<Node>() == null;

    // The code for all reference types is the same, so it has to look up which field to access.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SetInSharedCode<T>(T value) where T : class => Generic<T>.t_value = value;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static T GetInSharedCode<T>() where T : class => Generic<T>.t_value;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AllocateGarbage()
    {
        for (int i = 0; i < 100; i++)
        {
            GC.KeepAlive(new byte[i * 8]);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [SkipLocalsInit]
    private static bool UseBuffer(int size)
    {
        byte* buffer = stackalloc byte[size];
        buffer[0] = 1;
        buffer[size - 1] = 2;
        AllocateGarbage();
        return buffer[0] == 1 && buffer[size - 1] == 2;
    }

    private static bool SortInNativeCode(int seed)
    {
        const int Count = 64;
        int* numbers = stackalloc int[Count];
        for (int i = 0; i < Count; i++)
        {
            // The factor and the count have no common divisor, so this gives each number below the count once.
            numbers[i] = (seed + i * 37) % Count;
        }

        t_comparisonCount = 0;
        t_lastComparison = new Node(0);
        if (OperatingSystem.IsWindows())
        {
            WindowsSort(numbers, Count, sizeof(int), &Compare);
        }
        else
        {
            UnixSort(numbers, Count, sizeof(int), &Compare);
        }

        bool success = t_comparisonCount >= Count - 1 && t_lastComparison.Value == t_comparisonCount;
        for (int i = 0; i < Count; i++)
        {
            success &= numbers[i] == i;
        }
        return success;
    }

    // Uses the thread statics of the method that called the native code.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Compare(int* left, int* right)
    {
        t_comparisonCount++;
        t_lastComparison = new Node(t_lastComparison.Value + 1);
        return *left - *right;
    }

    [DllImport("libc", EntryPoint = "qsort")]
    private static extern void UnixSort(int* items, nint count, nint size, delegate* unmanaged[Cdecl]<int*, int*, int> compare);

    [DllImport("msvcrt", EntryPoint = "qsort", CallingConvention = CallingConvention.Cdecl)]
    private static extern void WindowsSort(int* items, nint count, nint size, delegate* unmanaged[Cdecl]<int*, int*, int> compare);
}
