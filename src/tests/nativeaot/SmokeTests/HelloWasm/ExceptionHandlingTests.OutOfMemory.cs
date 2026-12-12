// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Runtime.CompilerServices;

// Exceptions must remain catchable when the GC heap is exhausted, which means that the exception dispatcher
// must not depend on allocating on the GC heap. The project sets a GC heap hard limit so that the heap can be
// exhausted quickly.
internal static class Program
{
    private const int Pass = 100;
    private const int Fail = -1;

    // Only referenced from a static so that the memory can be reliably released (the shadow stack is scanned
    // conservatively).
    private static Node? s_list;
    private static byte[]? s_largeArray;
    private static OutOfMemoryException? s_oom;
    private static bool s_finallyRan;
    private static bool s_caughtAgain;
    private static bool s_caughtNested;
    private static bool s_nestedFinallyRan;

    private sealed class Node
    {
        public Node? Next;

        public Node(Node? next) => Next = next;
    }

    private static int Main()
    {
        // Get the exception handling machinery into its steady state while there is still memory to spare. This
        // includes the lazily allocated state used to create OutOfMemoryExceptions, which is what an allocation
        // that is too large to ever succeed takes care of.
        try
        {
            ThrowInvalidOperationException();
        }
        catch (InvalidOperationException)
        {
        }
        bool caughtLargeAllocationOom = false;
        try
        {
            s_largeArray = new byte[int.MaxValue - 1024];
        }
        catch (OutOfMemoryException)
        {
            caughtLargeAllocationOom = true;
        }

        // Nothing may allocate (or print) until the heap has been released again.
        ExhaustHeapAndCatchOutOfMemory();
        CatchWithExhaustedHeap();
        CatchNestedWithExhaustedHeap();
        bool heapWasExhausted = s_list != null;

        s_list = null;
        GC.Collect();

        bool success = true;
        success &= Check(caughtLargeAllocationOom, "OutOfMemoryException caught for a large allocation");
        success &= Check(s_oom != null, "OutOfMemoryException caught");
        success &= Check(s_finallyRan, "finally ran while dispatching the OutOfMemoryException");
        success &= Check(heapWasExhausted, "live objects kept");
        success &= Check(s_caughtAgain, "exception caught again with the heap still exhausted");
        success &= Check(s_nestedFinallyRan, "finally ran while dispatching the first exception");
        success &= Check(s_caughtNested, "exception thrown in a finally during another dispatch caught with the heap still exhausted");
        success &= Check(CatchAfterRecovery(), "exception caught after the heap was released");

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
    private static void CatchWithExhaustedHeap()
    {
        OutOfMemoryException? oom = s_oom;
        if (oom == null)
        {
            return;
        }

        try
        {
            ThrowException(oom);
        }
        catch (OutOfMemoryException e) when (e == oom)
        {
            s_caughtAgain = true;
        }
    }

    // An exception thrown in a finally while another dispatch is active is a nested dispatch.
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
            ThrowFromFinally(oom);
        }
        catch (OutOfMemoryException e) when (e == oom)
        {
            s_caughtNested = true;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowFromFinally(Exception e)
    {
        try
        {
            ThrowException(e);
        }
        finally
        {
            s_nestedFinallyRan = true;
            ThrowException(e);
        }
    }

    private static bool Check(bool condition, string description)
    {
        Console.WriteLine((condition ? "Ok: " : "Failed: ") + description);
        return condition;
    }

    private static bool CatchAfterRecovery()
    {
        try
        {
            ThrowInvalidOperationException();
        }
        catch (InvalidOperationException e)
        {
            return e.Message == "Expected";
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowInvalidOperationException() => throw new InvalidOperationException("Expected");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowException(Exception e) => throw e;
}
