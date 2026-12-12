// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Runtime.CompilerServices;

// The first exception thrown on a thread must be dispatchable when the GC heap is full. Here the first exception
// is the OutOfMemoryException of the allocation that exhausts the heap: nothing is thrown before, so the dispatch
// data cannot have been created lazily by an earlier throw. The project sets a GC heap hard limit so that the heap
// can be exhausted quickly.
internal static class Program
{
    private const int Pass = 100;
    private const int Fail = -1;

    // Only referenced from a static so that the memory can be reliably released (the shadow stack is scanned
    // conservatively).
    private static Node? s_list;
    private static OutOfMemoryException? s_oom;
    private static bool s_finallyRan;
    private static bool s_nestedFinallyRan;
    private static bool s_caughtNested;

    private sealed class Node
    {
        public Node? Next;

        public Node(Node? next) => Next = next;
    }

    private static int Main()
    {
        // Nothing may allocate (or print) until the heap has been released again.
        ExhaustHeapAndCatchOutOfMemory();
        CatchNestedWithExhaustedHeap();
        bool heapWasExhausted = s_list != null;

        s_list = null;
        GC.Collect();

        bool success = true;
        success &= Check(s_oom != null, "first exception on the thread caught with the heap full");
        success &= Check(s_finallyRan, "finally ran while dispatching the first exception");
        success &= Check(heapWasExhausted, "live objects kept");
        success &= Check(s_nestedFinallyRan, "finally ran while dispatching the nested exception");
        success &= Check(s_caughtNested, "exception thrown in a finally during another dispatch caught with the heap full");
        return success ? Pass : Fail;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ExhaustHeapAndCatchOutOfMemory()
    {
        try
        {
            try
            {
                while (true)
                {
                    s_list = new Node(s_list);
                }
            }
            finally
            {
                s_finallyRan = true;
            }
        }
        catch (OutOfMemoryException e)
        {
            s_oom = e;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CatchNestedWithExhaustedHeap()
    {
        OutOfMemoryException? oom = s_oom;
        if (oom == null)
        {
            return;
        }

        try
        {
            try
            {
                ThrowException(oom);
            }
            finally
            {
                s_nestedFinallyRan = true;
                ThrowException(oom);
            }
        }
        catch (OutOfMemoryException e) when (e == oom)
        {
            s_caughtNested = true;
        }
    }

    private static bool Check(bool condition, string description)
    {
        Console.WriteLine((condition ? "Ok: " : "Failed: ") + description);
        return condition;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowException(Exception e) => throw e;
}
