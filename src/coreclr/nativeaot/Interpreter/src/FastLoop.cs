// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;

namespace NativeAot.Interpreter
{
    /// <summary>What the fast loop needs to know about a method. Keep these in sync with "loop.c".</summary>
    internal unsafe struct NativeMethod { public int* Code; public void* Data; public int FrameSize, ZeroStart, ZeroSize, HasClauses, Id, LinkOffset; public EntryKind Entry; public byte* SmallArgs; public int* Shape; public int StaticArgs, ArgsSize, ResultSize; public HostCall** HostCalls; public NativeClause* Clauses; public int ClauseCount; }
    [Flags] internal enum EntryKind { None = 0, Ready = 1, HasThis = 2, FitsStub = 4, Plain = 8 }
    internal unsafe struct LoopState { public int* Ip; public byte* Fp; public byte* Limit; public NativeMethod* Method; public int Depth; public void* Alloc; public int Error; }
    internal unsafe struct HostCall { public nint Thunk, Code; public int Shape, Flags, Result, Count; public nint BoxType; public int BoxSize; }
    internal unsafe struct PointerTarget { public PointerTarget* Next; public nint Pointer; public NativeMethod* Method; public HostCall* Call; }
    internal unsafe struct VirtualTarget { public nint MethodTable, Key; public NativeMethod* Target; public nint Code; public int Adjust, Call; }

    internal static unsafe partial class Interpreter
    {
        internal static bool s_optimize = Environment.GetEnvironmentVariable("INTERP_INLINE") != "0";
        internal static bool s_dump = Environment.GetEnvironmentVariable("INTERP_DUMP") == "1";
        private const int MaxMethods = 65536, VirtualTableSize = 4096;
        private static readonly Dictionary<(nint, nint), nint> s_allVirtuals = new();
        private static int s_methodCount;

        /// <summary>
        /// What every call needs. None of these has an initializer, so that the compiled code does not have to check
        /// whether those have run. "Initialize" comes before any other code of the interpreter.
        /// </summary>
        internal static class Fast
        {
            public static InterpMethod[] Methods;
            public static VirtualTarget** Virtuals;
            public static NativeMethod** Natives;
            public static nint ClosureTable, Run, EntryPoint;

            public static void Initialize()
            {
                if (Methods != null)
                    return;
                Virtuals = (VirtualTarget**)NativeMemory.AllocZeroed(VirtualTableSize, (nuint)sizeof(void*));
                Natives = (NativeMethod**)NativeMemory.AllocZeroed(MaxMethods, (nuint)sizeof(void*));
                ClosureTable = typeof(Closure).TypeHandle.Value;
                Closure closure = new();
                fixed (NativeMethod** native = &closure.Native)
                fixed (object* target = &closure.Target)
                fixed (nint* adjust = &closure.Adjust)
                fixed (bool* passTarget = &closure.PassTarget)
                {
                    nint start = Unsafe.As<Closure, nint>(ref closure);
                    ClosureLayout layout = new()
                    {
                        Type = ClosureTable, Native = (int)((nint)native - start), Target = (int)((nint)target - start), Adjust = (int)((nint)adjust - start), PassTarget = (int)((nint)passTarget - start),
                    };
                    interp_init(Natives, Virtuals, typeof(object).TypeHandle.Value, &layout);
                }
                InitializeCalls();
                nint* functions = stackalloc nint[2];
                interp_clause_functions(functions);
                s_nextClause = functions[0];
                interp_frame_functions(functions);
                s_measured = functions[1];
                ((delegate*<delegate*<void>, void>)functions[0])(&MeasureFrame);
                EntryPoint = interp_entry_point((nint)(delegate*<LoopState*, int>)&Resume, (nint)(delegate*<LoopState*, void>)&RunFrom);
                SetMode(OperatingSystem.IsBrowser() || OperatingSystem.IsWasi() ? 1 : 2); // What is faster there.
                Methods = new InterpMethod[MaxMethods];
            }

            /// <summary>1: the switch in C, 2: computed goto in C. Only the tests have both.</summary>
            public static void SetMode(int mode)
            {
                Run = interp_entry(mode);
            }
        }

        private static nint s_measured, s_nextClause;

        /// <summary>The loop in C makes its frames like the one of this method, so that the runtime can read them.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void MeasureFrame()
        {
            Objects256 frame = default;
            ((delegate*<void*, void>)s_measured)(Unsafe.AsPointer(ref frame));
        }

        internal static NativeMethod* Register(InterpMethod method)
        {
            lock (s_allVirtuals)
            {
                if (method.NativeOrNull != null)
                    return method.NativeOrNull;
                NativeMethod* native = (NativeMethod*)NativeMemory.AllocZeroed((nuint)sizeof(NativeMethod));
                native->Id = s_methodCount++;
                Fast.Methods[native->Id] = method;
                Fast.Natives[native->Id] = native;
                return method.NativeOrNull = native;
            }
        }

        // ---- Virtual calls ---------------------------------------------------------------------------------------

        // The key is the method that is called: the ID of an interpreted one, a number after those for a compiled one
        // (see "HostMethod.Key"), or a negative number for a stub.
        internal const int FirstHostKey = MaxMethods;

        /// <summary>Finds what a call runs for a type, or null if that is not known yet. The table is shared with "loop.c".</summary>
        private static VirtualTarget* FindVirtual(nint methodTable, nint key)
        {
            VirtualTarget* target = (VirtualTarget*)System.Threading.Volatile.Read(ref *(nint*)&Fast.Virtuals[HashOf(methodTable, key)]);
            return target != null && target->MethodTable == methodTable && target->Key == key ? target : null;
        }

        private static uint HashOf(nint methodTable, nint key) => unchecked((uint)((nuint)methodTable >> 3) * 0x9E3779B1u + (uint)key * 0x85EBCA6Bu) >> 20;

        /// <summary>Adds a target. Other threads can be looking at the old one in its place, so that stays as it is.</summary>
        private static VirtualTarget* AddVirtual(nint methodTable, nint key, InterpMethod interpreted, nint code, int call = 0)
        {
            lock (s_allVirtuals)
            {
                VirtualTarget* target;
                if (s_allVirtuals.TryGetValue((methodTable, key), out nint known))
                {
                    target = (VirtualTarget*)known;
                }
                else
                {
                    target = (VirtualTarget*)NativeMemory.AllocZeroed((nuint)sizeof(VirtualTarget));
                    target->MethodTable = methodTable;
                    target->Key = key;
                    target->Code = code;
                    target->Call = call;
                    if (interpreted != null)
                    {
                        target->Target = interpreted.Native;
                        target->Adjust = interpreted.Owner.IsValueType ? IntPtr.Size : 0;
                    }
                    s_allVirtuals.Add((methodTable, key), (nint)target);
                }
                System.Threading.Volatile.Write(ref *(nint*)&Fast.Virtuals[HashOf(methodTable, key)], (nint)target);
                return target;
            }
        }

        private static byte* Pointer(int* p) => (byte*)Unsafe.ReadUnaligned<nint>(p);

        /// <summary>
        /// Lets the loop in C run what it can. This is a small method on purpose: "LoopSlow" has a large frame, which
        /// takes longer to set up than a short interpreted method takes to run.
        /// </summary>
        private static int Loop(InterpMethod method, int* ip, byte* fp, byte* limit) => LoopFast(method.Native, ip, fp, limit);

        private static int LoopFast(NativeMethod* method, int* ip, byte* fp, byte* limit)
        {
            LoopState state;
            state.Ip = ip;
            state.Fp = fp;
            state.Limit = limit;
            state.Method = method;
            state.Depth = 0;
            state.Alloc = null;
            state.Error = 0;
            if (*ip < (int)Op.FirstSlow)
            {
                int result = ((delegate*<LoopState*, int>)Fast.Run)(&state);
                if (result >= 0)
                    return result;
            }
            return Resume(&state);
        }

        // For what the loop in C cannot run itself.
        private static void RunFrom(LoopState* state) => Run(Fast.Methods[state->Method->Id], state->Fp, state->Limit);

        /// <summary>Goes on with an instruction that the fast loop leaves.</summary>
        private static int Resume(LoopState* state)
        {
            nint run = Fast.Run;
            while (true)
            {
                if (state->Error != 0)
                    ThrowError(state);
                int result = LoopSlow(state);
                if (result >= 0)
                    return result;
                if (*state->Ip < (int)Op.FirstSlow)
                {
                    result = ((delegate*<LoopState*, int>)run)(state);
                    if (result >= 0)
                        return result;
                }
            }
        }

        /// <summary>Throws for the loop in C, which cannot. The numbers are those of "FAIL" in "loop.c".</summary>
        private static void ThrowError(LoopState* state)
        {
            int* ip = state->Ip;
            if (state->Error == 7)
                ThrowInvalidCast(Unsafe.AsRef<object>(state->Fp + ip[2]), (InterpType)Fast.Methods[state->Method->Id].Data[ip[3]]);
            throw state->Error switch
            {
                1 => new NullReferenceException(),
                2 => new IndexOutOfRangeException(),
                3 => new OverflowException(),
                4 => new DivideByZeroException(),
                5 => new ArithmeticException(),
                6 => new ArrayTypeMismatchException(),
                8 => new OutOfMemoryException(),
                _ => new InvalidProgramException(),
            };
        }

        private struct ClosureLayout { public nint Type; public int Native, Target, Adjust, PassTarget; }

        [DllImport("interploop", EntryPoint = "interp_clause_functions"), SuppressGCTransition] private static extern void interp_clause_functions(nint* functions);
        [DllImport("interploop", EntryPoint = "interp_frame_functions"), SuppressGCTransition] private static extern void interp_frame_functions(nint* functions);
        [DllImport("interploop", EntryPoint = "interp_init"), SuppressGCTransition] private static extern void interp_init(NativeMethod** methods, VirtualTarget** virtuals, nint objectTable, ClosureLayout* closure);
        [DllImport("interploop", EntryPoint = "interp_entry_point"), SuppressGCTransition] private static extern nint interp_entry_point(nint resume, nint run); // "Enter" in C.
        [DllImport("interploop", EntryPoint = "interp_entry"), SuppressGCTransition] private static extern nint interp_entry(int mode); // Has the calling convention of managed code, so it can call compiled code itself.
    }
}
