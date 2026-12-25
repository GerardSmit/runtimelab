// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

// Overflowing the shadow stack (deep recursion) or the native stack (deep recursion through native frames, or a large
// stackalloc) must fail fast with a stack overflow message instead of corrupting memory. The test script runs this
// program with each of the modes below and checks the message and exit code. Without arguments, it checks that the
// stacks can be used up to their limits, that "RuntimeHelpers.TryEnsureSufficientExecutionStack" and
// "RuntimeHelpers.EnsureSufficientExecutionStack" report the end of each stack before it overflows, and that 64 bit
// locals on the shadow stack are aligned for atomic accesses.
//
// To test frames at the exact end of the shadow stack, "Probe" returns the shadow stack pointer of its caller's
// callees, and "RunAt" recurses through methods with shadow frames of known sizes until the shadow stack pointer
// reaches a target, and calls a method there. "FindLimit" asks the runtime about shadow stack pointers until it
// finds the one 64 KB below the limit.
internal static unsafe class Program
{
    private const int Pass = 100;
    private const int Fail = -1;

    // The default stack size (IlcWasmStackSize) is 1 MB, for both stacks.
    private const int StackSize = 1024 * 1024;

    // What "TryEnsureSufficientExecutionStack" keeps free on the shadow stack.
    private const int SufficientShadowStackSize = 64 * 1024;

    private static int s_maxDepth;

    private static int Main(string[] args)
    {
        s_object = new object();
        if (args.Length != 0)
        {
            switch (args[0])
            {
                case "recurse":
                    Console.WriteLine("Recursing until the shadow stack overflows");
                    Recurse(0);
                    break;
                case "native":
                    Console.WriteLine("Recursing until the native stack overflows");
                    RecurseOnNativeStack(0);
                    break;
                case "stackalloc":
                    Console.WriteLine("Allocating more than the native stack with stackalloc");
                    StackAlloc(2 * StackSize);
                    break;
                case "padding":
                    Console.WriteLine("Calling a method whose frame only overflows with its alignment padding");
                    if (!OverflowWithPadding())
                    {
                        return Fail;
                    }
                    break;
                case "callback":
                    Console.WriteLine("Calling back into a method with a large frame near the end of the shadow stack");
                    CallBackNearLimit();
                    break;
                default:
                    Console.WriteLine($"Unknown mode: {args[0]}");
                    return Fail;
            }

            Console.WriteLine("FAILED: the stack did not overflow");
            return Fail;
        }

        bool success = true;

        // A large stackalloc that fits must still work.
        if (StackAlloc(StackSize / 2) != 0)
        {
            Console.WriteLine("FAILED: StackAlloc");
            success = false;
        }

        // Each level of the recursion uses a bit more than 1 KB of shadow stack, so the shadow stack can hold a
        // bit less than 1024 levels, minus the 64 KB that are left free. Only the shadow stack runs out: the
        // levels hardly use the native stack, and few enough levels fit in the stack of the WASM engine.
        int depth = RecurseWhileSufficientStack(0);
        Console.WriteLine($"TryEnsureSufficientExecutionStack returned false at depth {depth}");
        if (depth < 512 || depth > 1024)
        {
            Console.WriteLine("FAILED: TryEnsureSufficientExecutionStack");
            success = false;
        }

        // A recursion through native frames that fits must still work.
        if (RecurseOnNativeStack(0, maxDepth: 64) != 64)
        {
            Console.WriteLine("FAILED: RecurseOnNativeStack");
            success = false;
        }

        success &= TestSufficientNativeStack();
        success &= TestAlignedLocals();
        success &= TestExactFit();

        return success ? Pass : Fail;
    }

    [InlineArray(256)]
    private struct References
    {
        private object? _element;
    }

    // The references are live across the recursive call, so they are on the shadow stack.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Recurse(int depth)
    {
        References references = default;
        object boxedDepth = depth;
        for (int i = 0; i < 256; i++)
        {
            references[i] = boxedDepth;
        }

        s_maxDepth = depth;
        int result = Recurse(depth + 1);

        for (int i = 0; i < 256; i++)
        {
            result += (int)references[i]!;
        }
        return result;
    }

    [InlineArray(4096)]
    private struct Bytes
    {
        private byte _element;
    }

    // Has no GC references, so it has no shadow frame, but its 4 KB buffer stays on the native stack: only the native
    // stack check stops this recursion. Without the calls that get its address, LLVM removes the buffer and makes a loop
    // of the recursion.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RecurseOnNativeStack(int depth, int maxDepth = int.MaxValue)
    {
        Bytes bytes = default;
        bytes[depth % 4096] = (byte)depth;
        StoreAddress(&bytes);
        if (depth == maxDepth)
        {
            return depth;
        }

        int result = RecurseOnNativeStack(depth + 1, maxDepth);
        StoreAddress(&bytes);
        return bytes[depth % 4096] == (byte)depth ? result : -1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreAddress(void* address) => s_address = (nint)address;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RecurseWhileSufficientStack(int depth)
    {
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            return depth;
        }

        References references = default;
        object boxedDepth = depth;
        for (int i = 0; i < 256; i++)
        {
            references[i] = boxedDepth;
        }

        int result = RecurseWhileSufficientStack(depth + 1);

        GC.KeepAlive(references[depth % 256]);
        return result;
    }

    private static nint s_firstBuffer;
    private static nint s_lastBuffer;

    // These recursions only use the native stack. Both methods must report its end when 128 KB are left, well before
    // generated code fails fast, which it does when less than 64 KB are left.
    private static bool TestSufficientNativeStack()
    {
        bool success = RecurseWhileSufficientNativeStack(0) > 0;
        success &= CheckRemainingNativeStack("TryEnsureSufficientExecutionStack returned false");

        try
        {
            StackAllocUntilInsufficient(0);
        }
        catch (InsufficientExecutionStackException)
        {
        }
        success &= CheckRemainingNativeStack("EnsureSufficientExecutionStack threw");

        if (!success)
        {
            Console.WriteLine("FAILED: TestSufficientNativeStack");
        }
        return success;
    }

    // The distance between the buffers leaves out what the callers of the first level use, so a bit more than 128 KB
    // seem to be left.
    private static bool CheckRemainingNativeStack(string result)
    {
        nint remaining = StackSize - (s_firstBuffer - s_lastBuffer);
        Console.WriteLine($"{result} with about {remaining / 1024} KB of native stack left");
        return remaining >= 96 * 1024 && remaining <= 192 * 1024;
    }

    // Storing the address also keeps LLVM from removing the buffer.
    private static void RecordBuffer(int depth, void* buffer)
    {
        if (depth == 0)
        {
            s_firstBuffer = (nint)buffer;
        }
        s_lastBuffer = (nint)buffer;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RecurseWhileSufficientNativeStack(int depth)
    {
        Bytes bytes = default;
        bytes[depth % 4096] = (byte)depth;
        RecordBuffer(depth, &bytes);
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            return depth;
        }

        int result = RecurseWhileSufficientNativeStack(depth + 1);
        return bytes[depth % 4096] == (byte)depth ? result : -1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int StackAllocUntilInsufficient(int depth)
    {
        byte* buffer = stackalloc byte[4096];
        buffer[depth % 4096] = (byte)depth;
        RecordBuffer(depth, buffer);
        RuntimeHelpers.EnsureSufficientExecutionStack();
        return StackAllocUntilInsufficient(depth + 1) + buffer[depth % 4096];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int StackAlloc(int size)
    {
        byte* buffer = stackalloc byte[size];
        buffer[0] = 1;
        buffer[size - 1] = 1;
        return Consume(buffer, size);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Consume(byte* buffer, int size) => buffer[0] + buffer[size - 1] - 2;

    // ------------------------------------------------------------------------------------------------------------
    // Running code at a given shadow stack pointer.
    // ------------------------------------------------------------------------------------------------------------

    // This class has no static constructor, so that methods running at the end of the shadow stack can access its
    // static fields without calls.
    private static object s_object = null!;

    private static nint s_target;
    private static delegate*<void> s_action;
    private static bool s_measuring;
    private static nint s_measured;
    private static bool s_targetMissed;
    private static nint s_address;

    private static int s_largeStepSize;
    private static int s_mediumStepSize;
    private static int s_smallStepSize;
    private static int s_smallStep2Size;

    // Returns the shadow stack pointer of the caller's callees: the start of this method's frame, which holds only
    // the local (no alignment is needed for it).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static nint Probe()
    {
        object? local = null;
        return (nint)Unsafe.AsPointer(ref local);
    }

    // Calls "action" with "target" as its shadow stack pointer, which must be a bit above the caller's.
    private static bool RunAt(nint target, delegate*<void> action)
    {
        InitializeSteps();
        s_target = target;
        s_action = action;
        s_targetMissed = false;
        Descend();
        return !s_targetMissed;
    }

    // Has no GC references live across calls, so "Probe" and "s_action" get the same shadow stack pointer.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Descend()
    {
        nint shadowStack = Probe();
        if (s_measuring)
        {
            s_measured = shadowStack;
            return;
        }

        // Keep enough room for the small steps to reach the target exactly.
        nint remaining = s_target - shadowStack;
        int reserve = (s_smallStepSize / 4) * s_smallStep2Size;
        if (remaining == 0)
        {
            s_action();
        }
        else if (remaining < 0 || (remaining % 4) != 0)
        {
            Console.WriteLine($"FAILED: cannot reach the shadow stack target, {remaining} bytes left");
            s_targetMissed = true;
        }
        else if (remaining >= s_largeStepSize + s_mediumStepSize + reserve)
        {
            LargeStep();
        }
        else if (remaining >= s_mediumStepSize + reserve)
        {
            MediumStep();
        }
        else if ((remaining % s_smallStepSize) == 0)
        {
            SmallStep();
        }
        else
        {
            SmallStep2();
        }
    }

    [InlineArray(4096)]
    private struct LargeReferences
    {
        private object? _element;
    }

    [InlineArray(64)]
    private struct MediumReferences
    {
        private object? _element;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LargeStep()
    {
        LargeReferences references = default;
        references[0] = s_object;
        s_address = (nint)Unsafe.AsPointer(ref references); // Keeps all of it on the shadow stack.
        Descend();
        GC.KeepAlive(references[0]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void MediumStep()
    {
        MediumReferences references = default;
        references[0] = s_object;
        s_address = (nint)Unsafe.AsPointer(ref references); // Keeps all of it on the shadow stack.
        Descend();
        GC.KeepAlive(references[0]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SmallStep()
    {
        object reference = s_object;
        Descend();
        GC.KeepAlive(reference);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SmallStep2()
    {
        object reference = s_object;
        object reference2 = new object();
        Descend();
        GC.KeepAlive(reference);
        GC.KeepAlive(reference2);
    }

    private static void InitializeSteps()
    {
        if (s_smallStepSize != 0)
        {
            return;
        }

        s_largeStepSize = MeasureFrame(&LargeStep);
        s_mediumStepSize = MeasureFrame(&MediumStep);
        s_smallStepSize = MeasureFrame(&SmallStep);
        s_smallStep2Size = MeasureFrame(&SmallStep2);
        Console.WriteLine($"Shadow frames of the steps: {s_largeStepSize}, {s_mediumStepSize}, {s_smallStepSize} and {s_smallStep2Size} bytes");
        if (s_smallStepSize <= 0 || (s_smallStepSize % 4) != 0 || s_smallStep2Size != s_smallStepSize + 4 ||
            s_mediumStepSize <= s_smallStep2Size || s_largeStepSize <= s_mediumStepSize)
        {
            Console.WriteLine("FAILED: unexpected shadow frame sizes");
            Environment.Exit(Fail);
        }
    }

    // Returns the size of the shadow frame of "step", which calls "Descend".
    private static int MeasureFrame(delegate*<void> step)
    {
        nint start = Probe();
        s_measuring = true;
        step();
        s_measuring = false;
        return (int)(s_measured - start);
    }

    // The runtime function behind "TryEnsureSufficientExecutionStack" on WASM: whether the given shadow stack
    // pointer is at least 64 KB below the limit (the native stack is sufficient wherever this is called). Its argument
    // is the shadow stack that runtime functions expect.
    [DllImport("*", EntryPoint = "RhpHasSufficientExecutionStack")]
    [SuppressGCTransition]
    private static extern int HasSufficientExecutionStack(nint shadowStack);

    private static bool IsSufficientStackAt(nint shadowStack) => HasSufficientExecutionStack(shadowStack) != 0;

    // Returns the shadow stack limit.
    private static nint FindLimit()
    {
        // Less than 64 KB, so that the pointers stay below the limit (above it, the runtime function's subtraction
        // wraps around).
        const int Step = 32 * 1024;
        nint sufficient = Probe();
        if (!IsSufficientStackAt(sufficient))
        {
            Console.WriteLine("FAILED: too little shadow stack to find its limit");
            Environment.Exit(Fail);
        }
        while (IsSufficientStackAt(sufficient + Step))
        {
            sufficient += Step;
        }

        nint insufficient = sufficient + Step;
        while (insufficient - sufficient > 4)
        {
            nint middle = sufficient + ((insufficient - sufficient) / 8 * 4);
            if (IsSufficientStackAt(middle))
            {
                sufficient = middle;
            }
            else
            {
                insufficient = middle;
            }
        }

        nint limit = sufficient + SufficientShadowStackSize;
        Console.WriteLine($"Shadow stack limit: 0x{limit:x}");
        return limit;
    }

    // ------------------------------------------------------------------------------------------------------------
    // 64 bit locals on the shadow stack.
    // ------------------------------------------------------------------------------------------------------------

    // In a method with a finally, locals live on the shadow stack. 64 bit atomic accesses need eight byte aligned
    // addresses, so the 64 bit locals, and the frame that holds them, must be eight byte aligned.
    private static nint s_firstAddress;
    private static nint s_lastAddress;
    private static long s_firstValue;
    private static int s_middleValue;
    private static long s_lastValue;
    private static long s_extraValue;
    private static bool s_probeCallee;
    private static bool s_noCalls; // At the end of the shadow stack, where callees with frames would overflow.
    private static nint s_calleeShadowStack;

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static void AlignedLocalsMinOpts()
    {
        long first = 1;
        int middle = 2;
        long last = 3;
        try
        {
            s_firstAddress = (nint)(&first);
            s_lastAddress = (nint)(&last);
            *(&middle) += 1;
            if (s_noCalls)
            {
                first += 10;
                last = 30;
            }
            else
            {
                Interlocked.Add(ref first, 10);
                Interlocked.CompareExchange(ref last, 30, 3);
            }
            if (s_probeCallee)
            {
                s_calleeShadowStack = Probe();
            }
        }
        finally
        {
            s_firstValue = first;
            s_middleValue = middle;
            s_lastValue = last;
        }
    }

    // The same with one more local, to get a frame four bytes larger.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static void AlignedLocalsMinOpts2()
    {
        long first = 1;
        int middle = 2;
        long last = 3;
        int extra = 4;
        try
        {
            s_firstAddress = (nint)(&first);
            s_lastAddress = (nint)(&last);
            *(&middle) += 1;
            *(&extra) += 1;
            if (s_noCalls)
            {
                first += 10;
                last = 30;
            }
            else
            {
                Interlocked.Add(ref first, 10);
                Interlocked.CompareExchange(ref last, 30, 3);
            }
            if (s_probeCallee)
            {
                s_calleeShadowStack = Probe();
            }
        }
        finally
        {
            s_firstValue = first;
            s_middleValue = middle;
            s_lastValue = last;
            s_extraValue = extra;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AlignedLocalsOptimized()
    {
        long first = 1;
        int middle = 2;
        long last = 3;
        try
        {
            s_firstAddress = (nint)(&first);
            s_lastAddress = (nint)(&last);
            *(&middle) += 1;
            if (s_noCalls)
            {
                first += 10;
                last = 30;
            }
            else
            {
                Interlocked.Add(ref first, 10);
                Interlocked.CompareExchange(ref last, 30, 3);
            }
            if (s_probeCallee)
            {
                s_calleeShadowStack = Probe();
            }
        }
        finally
        {
            s_firstValue = first;
            s_middleValue = middle;
            s_lastValue = last;
        }
    }

    private static bool RunAlignedLocals(string name, delegate*<void> method, nint shadowStack)
    {
        s_firstAddress = s_lastAddress = 0;
        s_firstValue = s_lastValue = s_middleValue = 0;
        try
        {
            if (!RunAt(shadowStack, method))
            {
                return false;
            }
        }
        catch (DataMisalignedException)
        {
            Console.WriteLine($"FAILED: {name} at 0x{shadowStack:x}: DataMisalignedException");
            return false;
        }

        if ((s_firstAddress % 8) != 0 || (s_lastAddress % 8) != 0 || s_firstAddress == s_lastAddress ||
            s_firstValue != 11 || s_middleValue != 3 || s_lastValue != 30)
        {
            Console.WriteLine($"FAILED: {name} at 0x{shadowStack:x}: locals at 0x{s_firstAddress:x} and 0x{s_lastAddress:x}, values {s_firstValue}, {s_middleValue} and {s_lastValue}");
            return false;
        }
        return true;
    }

    private static bool TestAlignedLocals()
    {
        // Run the methods with both an eight byte aligned shadow stack pointer and one that is not.
        nint start = (Probe() + 4096) & ~(nint)7;
        bool success = true;
        for (nint shadowStack = start; shadowStack < start + 8; shadowStack += 4)
        {
            success &= RunAlignedLocals(nameof(AlignedLocalsMinOpts), &AlignedLocalsMinOpts, shadowStack);
            success &= RunAlignedLocals(nameof(AlignedLocalsMinOpts2), &AlignedLocalsMinOpts2, shadowStack);
            success &= RunAlignedLocals(nameof(AlignedLocalsOptimized), &AlignedLocalsOptimized, shadowStack);
        }
        if (success)
        {
            Console.WriteLine("64 bit locals on the shadow stack are aligned");
        }
        return success;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Frames at the end of the shadow stack.
    // ------------------------------------------------------------------------------------------------------------

    // Returns the size of the shadow frame of "method", one of the "AlignedLocals" methods.
    private static int MeasureAlignedFrame(delegate*<void> method)
    {
        nint shadowStack = (Probe() + 4096) & ~(nint)7; // No padding is needed here.
        s_probeCallee = true;
        bool reached = RunAt(shadowStack, method);
        s_probeCallee = false;
        if (!reached)
        {
            Environment.Exit(Fail);
        }
        return (int)(s_calleeShadowStack - shadowStack);
    }

    // Finds which of the two methods with eight byte aligned frames can end exactly at the limit (whose frame size
    // has the alignment of the limit), and which one would end four bytes after it when called four bytes below an
    // aligned address, with four bytes of padding.
    private static void GetAlignedFrames(nint limit, out delegate*<void> fitting, out int fittingSize,
        out delegate*<void> padded, out int paddedSize)
    {
        int size = MeasureAlignedFrame(&AlignedLocalsMinOpts);
        int size2 = MeasureAlignedFrame(&AlignedLocalsMinOpts2);
        Console.WriteLine($"Shadow frames with 64 bit locals: {size} and {size2} bytes");
        if (size2 != size + 4)
        {
            Console.WriteLine("FAILED: unexpected shadow frame sizes");
            Environment.Exit(Fail);
        }

        if (((limit - size) % 8) == 0)
        {
            fitting = &AlignedLocalsMinOpts;
            fittingSize = size;
            padded = &AlignedLocalsMinOpts2;
            paddedSize = size2;
        }
        else
        {
            fitting = &AlignedLocalsMinOpts2;
            fittingSize = size2;
            padded = &AlignedLocalsMinOpts;
            paddedSize = size;
        }
    }

    // A frame that ends exactly at the limit fits, with or without alignment padding before it.
    private static bool TestExactFit()
    {
        nint limit = FindLimit();
        GetAlignedFrames(limit, out delegate*<void> fitting, out int fittingSize, out _, out _);

        s_noCalls = true;
        bool success = RunAlignedLocals("exact fit", fitting, limit - fittingSize);
        success &= RunAlignedLocals("exact fit with padding", fitting, limit - fittingSize - 4);
        s_noCalls = false;
        if (success)
        {
            Console.WriteLine("Frames that end at the shadow stack limit fit");
        }
        return success;
    }

    // Called four bytes below an aligned address, so that the frame would end exactly at the limit without the
    // padding. With the padding, it ends four bytes after the limit and must fail fast.
    private static bool OverflowWithPadding()
    {
        nint limit = FindLimit();
        GetAlignedFrames(limit, out _, out _, out delegate*<void> padded, out int paddedSize);
        s_noCalls = true;
        return RunAlignedLocals("padding overflow", padded, limit - paddedSize);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Reverse P/Invoke near the end of the shadow stack.
    // ------------------------------------------------------------------------------------------------------------

    [InlineArray(8192)]
    private struct CallbackReferences
    {
        private object? _element;
    }

    // The 32 KB frame is larger than the guard zone above the limit, so it must be checked before the prolog
    // zeroes it.
    [UnmanagedCallersOnly]
    private static void LargeFrameCallback()
    {
        CallbackReferences references = default;
        for (int i = 0; i < 8192; i++)
        {
            references[i] = s_object;
        }
        GC.KeepAlive(references[8191]);
    }

    private static void CallLargeFrameCallback() => ((delegate* unmanaged<void>)&LargeFrameCallback)();

    private static void CallBackNearLimit()
    {
        nint limit = FindLimit();
        RunAt(limit - 1024, &CallLargeFrameCallback);
    }
}
