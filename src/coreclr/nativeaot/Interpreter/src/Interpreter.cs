// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Runtime.CompilerServices;

namespace NativeAot.Interpreter
{
    /// <summary>
    /// The execution side of the interpreter.
    ///
    /// Values live in frames. A frame starts with the arguments, then come the locals, then the evaluation stack.
    /// The frame of a called method starts at its arguments on the evaluation stack of the caller, so they are not
    /// copied, and the result replaces them.
    ///
    /// The memory of the frames is a local of a compiled method ("FrameChunk") whose elements are typed as objects.
    /// The GC of the LLVM targets reports those conservatively, so references, pointers into objects and plain
    /// numbers can share the slots. Every interpreted call is also a compiled call, so exceptions, threads and GC
    /// suspension work as they do in compiled code.
    /// </summary>
    internal static unsafe partial class Interpreter
    {
        // Large enough for a few nested calls. Entering the interpreter clears it.
        private const int SmallChunk = 1024;
        private const int LargeChunk = 64 * 1024;

        [InlineArray(256)]
        private struct Objects256 { public object First; }

        [InlineArray(64)]
        private struct Objects16K { public Objects256 First; }

        // ---- Calls -----------------------------------------------------------------------------------------------

        /// <summary>Runs a method whose arguments are at "fp". The result is written there too.</summary>
        internal static void Run(InterpMethod method, byte* fp, byte* limit)
        {
            method.EnsureCode();
            if (fp + method.FrameSize > limit)
            {
                RunOnNewChunk(method, fp);
                return;
            }
            byte* zero = fp + method.ZeroStart;
            for (byte* end = zero + method.ZeroSize; zero < end; zero += 8)
                *(long*)zero = 0;
            if (method.Clauses == null)
                Loop(method, method.Code, fp, limit);
            else
                RunWithHandlers(method, method.Code, fp, limit, 0, int.MaxValue);
        }

        private static void RunOnNewChunk(InterpMethod method, byte* args)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (method.FrameSize <= SmallChunk / 2)
                RunOnSmallChunk(method, args);
            else
                RunOnLargeChunk(method, args);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RunOnSmallChunk(InterpMethod method, byte* args)
        {
            Objects256 chunk = default;
            RunOn(method, args, (byte*)Unsafe.AsPointer(ref chunk), 256 * IntPtr.Size);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RunOnLargeChunk(InterpMethod method, byte* args)
        {
            Objects16K chunk = default;
            if (method.FrameSize > 64 * 256 * IntPtr.Size)
                throw new NotSupportedException($"The frame of '{method}' is too large for the interpreter.");
            RunOn(method, args, (byte*)Unsafe.AsPointer(ref chunk), 64 * 256 * IntPtr.Size);
        }

        private static void RunOn(InterpMethod method, byte* args, byte* chunk, int size)
        {
            byte* fp = (byte*)(((nint)chunk + 7) & ~7);
            Buffer.MemoryCopy(args, fp, method.ArgsSize, method.ArgsSize);
            Run(method, fp, chunk + size);
            int resultSize = method.ReturnType.Size;
            if (resultSize != 0)
                Buffer.MemoryCopy(fp, args, Math.Max(resultSize, 8), Math.Max(resultSize, 8));
        }

        private static void CallVirtual(InterpMethod declared, byte* args, byte* limit)
        {
            object self = Unsafe.AsRef<object>(args) ?? throw new NullReferenceException();
            nint methodTable = RuntimeAccess.MethodTableOf(self);
            int key = declared.Native->Id;
            VirtualTarget* target = FindVirtual(methodTable, key);
            if (target == null)
            {
                InterpType type = InterpType.FromMethodTable(methodTable);
                target = AddOverride(declared, type);
                if (target == null)
                {
                    InterpType wrapper = LoadedAssembly.Library.FindType("NativeAot.Interpreter.ArrayInterfaces`1").Instantiate([type.Element]);
                    wrapper.Load();
                    object wrapped = RuntimeAccess.NewObject(wrapper.MethodTable);
                    Invoke(wrapper.FindMethod(".ctor"), wrapped, [self]);
                    Unsafe.AsRef<object>(args) = wrapped;
                    CallVirtual(declared, args, limit);
                    return;
                }
            }
            *(nint*)args += target->Adjust;
            Run(Fast.Methods[target->Target->Id], args, limit);
        }

        /// <summary>Calls compiled code. "code" is the override to call, or zero for the method itself.</summary>
        internal static void CallHost(HostMethod method, byte* args, nint code)
        {
            if (method.IsNullable)
            {
                CallNullable(method, args);
                return;
            }
            InterpType[] parameters = method.Parameters;
            void** pointers = stackalloc void*[parameters.Length + 1];
            byte* arg = args;
            object box = null;
            nint self = 0;
            if (!method.IsStatic)
            {
                self = *(nint*)args;
                if (self == 0)
                    throw new NullReferenceException();
                arg += 8;
                if (method.Owner.IsValueType && code == 0)
                {
                    // The thunk calls the method as if its "this" is boxed. That only matters for shared code.
                    if (method.NeedsBox)
                        box = Box(method.Owner, (byte*)self);
                    else
                        self -= IntPtr.Size;
                }
            }
            for (int i = 0; i < parameters.Length; i++)
            {
                pointers[i] = parameters[i].Kind == Kind.ByRef ? *(void**)arg : arg;
                arg += (parameters[i].Size + 7) & ~7;
            }

            byte* result = args;
            var thunk = (delegate*<void*, void*, void*, void**, void*>)method.Thunk;
            void* returned = thunk((void*)(code == 0 ? method.Code : code), box == null ? &self : Unsafe.AsPointer(ref box), result, pointers);
            if (box != null)
                RuntimeAccess.CopyWithBarrier((byte*)self, (byte*)*(nint*)Unsafe.AsPointer(ref box) + IntPtr.Size, method.Owner.Size);
            if (method.ReturnType.Kind == Kind.ByRef)
                *(void**)result = returned;
            else
                Normalize(method.ReturnType.Kind, result);
        }

        // Only the low bytes of a small result count, but its slot has to have all of an "int".
        private static void Normalize(Kind kind, byte* result)
        {
            switch (kind)
            {
                case Kind.I1: *(int*)result = *(sbyte*)result; break;
                case Kind.U1: *(int*)result = *result; break;
                case Kind.I2: *(int*)result = *(short*)result; break;
                case Kind.U2: *(int*)result = *(ushort*)result; break;
            }
        }

        /// <summary>What "call_nullable" in "calls.h" leaves of the methods of "Nullable", which reflection cannot call.</summary>
        private static void CallNullable(HostMethod method, byte* args)
        {
            byte* self = *(byte**)args;
            if (self == null)
                throw new NullReferenceException();
            switch (method.Method.Name)
            {
                case "get_Value":
                    throw new InvalidOperationException();
                case "ToString":
                    Unsafe.AsRef<object>(args) = Box(method.Owner, self)?.ToString() ?? "";
                    break;
                default:
                    throw new NotSupportedException($"'{method}' is not supported by the interpreter yet.");
            }
        }

        /// <summary>A virtual call of a compiled method, which can land in compiled or interpreted code.</summary>
        private static void CallHostVirtual(HostMethod declared, byte* args, byte* limit)
        {
            object self = Unsafe.AsRef<object>(args) ?? throw new NullReferenceException();
            nint methodTable = RuntimeAccess.MethodTableOf(self);
            VirtualTarget* target = FindVirtual(methodTable, declared.Key);
            if (target == null)
                target = AddHostOverride(declared, self);
            if (target->Target != null)
            {
                *(nint*)args += target->Adjust;
                Run(Fast.Methods[target->Target->Id], args, limit);
                return;
            }
            CallHost(declared, args, target->Code);
        }

        /// <summary>"constrained. T callvirt" on a value type of the app: calls a box, and copies the changes back.</summary>
        private static void CallHostConstrained(HostMethod site, InterpType type, byte* args, byte* limit)
        {
            byte* self = *(byte**)args;
            object box = Box(type, self);
            if (box == null && type.IsNullable && site.Method.DeclaringType == typeof(object) && site.Method.Name != "GetType")
            {
                // What the methods of an empty "Nullable" give.
                if (site.Method.Name == "ToString")
                    Unsafe.AsRef<object>(args) = "";
                else
                    *(int*)args = site.Method.Name == "Equals" && Unsafe.AsRef<object>(args + 8) == null ? 1 : 0;
                return;
            }
            Unsafe.AsRef<object>(args) = box;
            CallHostVirtual(site, args, limit);
            if (box != null && !type.IsInterpreted && !type.IsNullable)
                RuntimeAccess.CopyWithBarrier(self, (byte*)*(nint*)Unsafe.AsPointer(ref box) + IntPtr.Size, type.Size);
        }

        private static void CallPointer(PointerSignature signature, byte* args, byte* limit)
        {
            nint pointer = *(nint*)(args + signature.ArgsSize);
            if (pointer == 0)
                throw new NullReferenceException();
            if (FunctionPointers.Find(pointer) is InterpMethod method)
                Run(method, args, limit);
            else
                CallHost((HostMethod)FunctionPointers.Find(pointer), args, 0);
        }

        // A delegate holds its first argument at an offset that "calls.h" has to know.
        private static void InitializeCalls()
        {
            object marker = new();
            Func<string> probe = marker.ToString;
            nint* fields = (nint*)Unsafe.As<Func<string>, nint>(ref probe);
            int i = 1;
            while (fields[i] != Unsafe.As<object, nint>(ref marker))
                i++;
            Closure closure = new();
            nint start = Unsafe.As<Closure, nint>(ref closure);
            int callOffset, codeOffset;
            fixed (HostCall** call = &closure.HostCall)
                callOffset = (int)((nint)call - start);
            fixed (nint* code = &closure.HostCode)
                codeOffset = (int)((nint)code - start);
            Func<string> both = probe + probe;
            nint delegateStart = Unsafe.As<Func<string>, nint>(ref both);
            int helperOffset, countOffset;
            fixed (object* helper = &HelperObject(both))
                helperOffset = (int)((nint)helper - delegateStart);
            fixed (nint* count = &ExtraData(both))
                countOffset = (int)((nint)count - delegateStart);
            interp_calls_init(i * IntPtr.Size, callOffset, codeOffset, helperOffset, countOffset, FunctionPointers.Targets, (nint)(delegate*<int, void>)&Prepare, (nint)(delegate*<int, int, byte*, void>)&Resolve, (nint)(delegate*<byte*, nint, void>)&ResolveStub);
        }

        [System.Runtime.InteropServices.DllImport("interploop", EntryPoint = "interp_calls_init"), System.Runtime.InteropServices.SuppressGCTransition]
        private static extern void interp_calls_init(int delegateTarget, int closureCall, int closureCode, int delegateHelper, int delegateCount, PointerTarget** pointers, nint prepare, nint resolve, nint resolveStub);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_helperObject")]
        private static extern ref object HelperObject(Delegate target);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_extraFunctionPointerOrData")]
        private static extern ref nint ExtraData(Delegate target);

        // What the loop in C calls when it needs something that only C# can make, and then goes on itself.
        private static void Prepare(int method) => Fast.Methods[method].EnsureCode();

        private static void Resolve(int method, int data, byte* self)
        {
            object o = Unsafe.AsRef<object>(self);
            if (Fast.Methods[method].Data[data] is InterpMethod declared)
                AddOverride(declared, InterpType.FromMethodTable(RuntimeAccess.MethodTableOf(o)));
            else
                AddHostOverride((HostMethod)Fast.Methods[method].Data[data], o);
        }

        private static void ResolveStub(byte* self, nint stub) => AddStub(RuntimeAccess.MethodTableOf(Unsafe.AsRef<object>(self)), stub);

        private static VirtualTarget* AddStub(nint methodTable, nint stub) =>
            AddVirtual(methodTable, -stub - 1, InterpType.FromMethodTable(methodTable).Stubs[stub], 0);

        // Null for an array with an interface of the library, which needs a wrapper.
        private static VirtualTarget* AddOverride(InterpMethod declared, InterpType type)
        {
            if (HasLibraryInterface(type, declared.Owner))
                return null;
            InterpMethod method = type.FindOverride(declared) ?? throw new EntryPointNotFoundException(declared.ToString());
            if (declared.GenericArity != 0)
                method = method.Instantiate(declared.MethodArgs);
            return AddVirtual(type.MethodTable, declared.Native->Id, method, 0);
        }

        private static VirtualTarget* AddHostOverride(HostMethod declared, object self)
        {
            nint methodTable = RuntimeAccess.MethodTableOf(self);
            InterpType type = InterpType.FromMethodTable(methodTable);
            InterpMethod method = type.IsInterpreted ? type.FindOverride(declared) : null;
            return AddVirtual(methodTable, declared.Key, method,
                method != null ? 0 : declared.Resolver == 0 ? declared.Code : RuntimeAccess.ResolveVirtual(declared, self), declared.CallInfo);
        }

        // ---- Calls from compiled code ----------------------------------------------------------------------------

        /// <summary>
        /// The first argument that a delegate to an interpreted method passes. Compiled code calls such a delegate
        /// like any other, and that lands in one of the stubs.
        /// </summary>
        internal sealed class Closure
        {
            public InterpMethod Method;
            public object Target;
            public bool PassTarget;     // A static method whose first argument is the target, such as an extension method.
            public HostMethod Host;     // Instead of "Method": a compiled method in a delegate type of a loaded assembly.
            public nint HostCode;
            public HostCall* HostCall;
            public NativeMethod* Native;
            public nint Adjust;

            public Closure() { }

            public Closure(InterpMethod method, object target, bool passTarget)
            {
                Method = method;
                Target = target;
                PassTarget = passTarget;
                Native = method.Native;
                Adjust = !method.IsStatic && method.Owner.IsValueType ? IntPtr.Size : 0;
            }
        }

        /// <summary>
        /// Called by the stubs, with "this" and their arguments in 8-byte slots that the GC looks at. The result goes into the
        /// first slot.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Enter(nint self, nint stub, long* args, int count)
        {
            if (((delegate*<nint, nint, long*, int, int>)Fast.EntryPoint)(self, stub, args, count) == 0)
                EnterSlow(*(object*)args, stub, args);
        }

        // For a method with exception handlers, which only C# can run.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void EnterSlow(object self, nint stub, long* args)
        {
            NativeMethod* method;
            nint adjust;
            bool passTarget = false;
            nint methodTable = RuntimeAccess.MethodTableOf(self);
            if (methodTable == Fast.ClosureTable)
            {
                Closure closure = Unsafe.As<Closure>(self);
                method = closure.Native;
                self = closure.Target;
                adjust = closure.Adjust;
                passTarget = closure.PassTarget;
            }
            else
            {
                VirtualTarget* target = FindVirtual(methodTable, -stub - 1);
                if (target == null)
                    target = AddStub(methodTable, stub);
                method = target->Target;
                adjust = target->Adjust;
            }
            InterpMethod interpreted = Fast.Methods[method->Id];
            interpreted.EnsureCode();
            long* from = args + 1;
            if (passTarget || !interpreted.IsStatic)
            {
                // This is a GC reference in a slot of the stub, which the GC looks at.
                from = args;
                *(nint*)from = Unsafe.As<object, nint>(ref self) + adjust;
            }
            EnterOther(interpreted, (byte*)from, passTarget);
            args[0] = *from;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void EnterOther(InterpMethod method, byte* args, bool passTarget)
        {
            Objects256 chunk = default;
            byte* fp = (byte*)(((nint)Unsafe.AsPointer(ref chunk) + 7) & ~7);
            byte* arg = fp, from = args, result = null;
            if (passTarget || !method.IsStatic)
            {
                *(nint*)arg = *(nint*)from;
                arg += 8;
                from += 8;
            }
            if (method.ReturnType.IsPassedByReference)
            {
                result = *(byte**)from;
                from += 8;
            }
            foreach (InterpType type in method.Parameters.AsSpan(passTarget ? 1 : 0))
            {
                LoadValue(type, type.IsPassedByReference ? *(byte**)from : from, arg);
                from += 8;
                arg += (type.Size + 7) & ~7;
            }
            Run(method, fp, (byte*)Unsafe.AsPointer(ref chunk) + 256 * IntPtr.Size);
            if (result != null)
            {
                StoreValue(method.ReturnType, fp, result);
            }
            else if (method.ReturnType.Kind == Kind.Struct)
            {
                // It has only one field, and the caller takes that for a whole number.
                *(long*)args = 0;
                Buffer.MemoryCopy(fp, args, 8, method.ReturnType.Size);
            }
            else if (method.ReturnType.Size != 0)
            {
                *(long*)args = *(long*)fp;
            }
        }

        public static object Invoke(InterpMethod method, object self, object[] args)
        {
            Objects256 chunk = default;
            byte* fp = (byte*)(((nint)Unsafe.AsPointer(ref chunk) + 7) & ~7);
            byte* limit = (byte*)Unsafe.AsPointer(ref chunk) + 256 * IntPtr.Size;
            byte* arg = fp;
            if (!method.IsStatic)
            {
                Unsafe.AsRef<object>(fp) = self ?? throw new NullReferenceException();
                if (method.Owner.IsValueType)
                    *(nint*)fp += IntPtr.Size;
                arg += 8;
            }
            if ((args?.Length ?? 0) != method.Parameters.Length)
                throw new System.Reflection.TargetParameterCountException();
            method.Owner.Load();
            if (method.Name != ".cctor" && !method.Owner.CctorDone)
                method.Owner.RunCctor();
            for (int i = 0; i < method.Parameters.Length; i++)
            {
                InterpType type = method.Parameters[i];
                if (type.IsValueType)
                    UnboxAny(type, (byte*)Unsafe.AsPointer(ref args[i]), arg);
                else
                    Unsafe.AsRef<object>(arg) = args[i];
                arg += (type.Size + 7) & ~7;
            }
            Run(method, fp, limit);
            return method.ReturnType.Kind == Kind.Void ? null
                : method.ReturnType.IsValueType ? Box(method.ReturnType, fp) : Unsafe.AsRef<object>(fp);
        }

        public static Delegate CreateDelegate(InterpType type, object function, object target)
        {
            bool isVirtual = false;
            if (function is FunctionReference reference)
            {
                function = reference.Method;
                isVirtual = reference.IsVirtual;
            }
            if (function is HostMethod host)
            {
                nint code = host.Code;
                if (isVirtual && host.IsVirtual)
                {
                    InterpType targetType = InterpType.OfObject(target);
                    if (targetType.IsInterpreted && targetType.FindOverride(host) is InterpMethod method)
                        function = method;
                    else
                        code = RuntimeAccess.ResolveVirtual(host, target);
                }
                if (function == host)
                {
                    if (!host.IsCallable)
                        throw new MissingMethodException($"The code of '{host}' was trimmed.");
                    if (type.IsInterpreted)
                    {
                        Closure compiled = new Closure { Host = host, HostCall = host.NativeCall, HostCode = host.IsVirtual ? code : 0, Target = target, PassTarget = host.IsStatic && target != null };
                        return RuntimeAccess.NewDelegate(type.MethodTable, StubTable.Any, compiled, isStatic: false, isOpen: false);
                    }
                    return RuntimeAccess.NewDelegate(type.MethodTable, code, target, host.IsStatic, isOpen: target == null);
                }
            }
            InterpMethod interpreted = (InterpMethod)function;
            if (isVirtual && interpreted.IsVirtual)
                interpreted = InterpType.OfObject(target).FindOverride(interpreted);
            bool passTarget = interpreted.IsStatic && target != null;
            nint stub = type.IsInterpreted ? StubTable.Any : StubTable.Find(interpreted, 0, passTarget ? 1 : 0); // Compiled code only sees the base class of a plugin's delegate.
            return RuntimeAccess.NewDelegate(type.MethodTable, stub, new Closure(interpreted, target, passTarget), isStatic: false, isOpen: false);
        }

        private static void CallDelegate(object invoke, byte* args, byte* limit)
        {
            Delegate target = Unsafe.AsRef<Delegate>(args) ?? throw new NullReferenceException();
            if (target.HasSingleTarget && target.Target is Closure closure)
            {
                // From interpreted code to interpreted code, or to compiled code with a delegate type of a loaded assembly.
                InterpMethod method = closure.Method;
                int size;
                if (closure.Host is HostMethod compiled)
                {
                    Unsafe.AsRef<object>(args) = closure.Target;
                    if (!compiled.IsStatic && compiled.Owner.IsValueType)
                        *(nint*)args += IntPtr.Size;
                    if (!compiled.IsStatic || closure.PassTarget)
                    {
                        CallHost(compiled, args, closure.HostCode);
                        return;
                    }
                    CallHost(compiled, args + 8, 0);
                    size = compiled.ReturnType.Size;
                }
                else
                {
                    if (!method.IsStatic || closure.PassTarget)
                    {
                        Unsafe.AsRef<object>(args) = closure.Target;
                        if (!method.IsStatic && method.Owner.IsValueType)
                            *(nint*)args += IntPtr.Size;
                        Run(method, args, limit);
                        return;
                    }
                    Run(method, args + 8, limit);
                    size = method.ReturnType.Size;
                }
                if (size != 0)
                    Buffer.MemoryCopy(args + 8, args, Math.Max(8, size), Math.Max(8, size));
                return;
            }
            if (invoke is HostMethod host)
            {
                CallHost(host, args, 0);
                return;
            }

            // A delegate type of a loaded assembly has no compiled "Invoke", so call one target after the other.
            InterpMethod signature = (InterpMethod)invoke;
            int argsSize = 8;
            foreach (InterpType parameter in signature.Parameters)
                argsSize += (parameter.Size + 7) & ~7;
            byte* copy = args + argsSize;
            foreach (Delegate single in Delegate.EnumerateInvocationList(target))
            {
                Buffer.MemoryCopy(args, copy, argsSize, argsSize);
                Unsafe.AsRef<Delegate>(copy) = single;
                CallDelegate(invoke, copy, limit);
            }
            int resultSize = signature.ReturnType.Size;
            if (resultSize != 0)
                Buffer.MemoryCopy(copy, args, Math.Max(8, resultSize), Math.Max(8, resultSize));
        }

        // ---- Exceptions ------------------------------------------------------------------------------------------

        /// <summary>
        /// Runs a method with exception handlers, or only one of its handlers, in which case just the handlers that
        /// are nested in it are considered. The first pass of the exception handling of the runtime gets to
        /// "FindHandler" and so runs the filters, and the second pass runs the finally and fault handlers.
        /// </summary>
        private static int RunWithHandlers(InterpMethod method, int* ip, byte* fp, byte* limit, int scopeStart, int scopeEnd)
        {
            int region = 0, pending = -1;
            Exception exception = null;
            while (true)
            {
                int found = -1;
                bool completed = false;
                try
                {
                    if (pending >= 0)
                    {
                        RunFinallys(method, fp, limit, region, pending, scopeStart, scopeEnd);
                        ref NativeClause clause = ref method.Clauses[pending];
                        Unsafe.AsRef<object>(fp + clause.StackSlot) = exception;
                        Unsafe.AsRef<object>(fp + clause.Slot) = exception;
                        ip = method.Code + clause.Handler;
                        pending = -1;
                    }
                    int result = Loop(method, ip, fp, limit);
                    completed = true;
                    return result;
                }
                catch (Exception e) when ((found = FindHandler(method, fp, e, scopeStart, scopeEnd)) >= 0)
                {
                    exception = e;
                    region = *(int*)(fp + method.RegionSlot);
                }
                finally
                {
                    if (!completed && found < 0)
                        RunFinallys(method, fp, limit, *(int*)(fp + method.RegionSlot), int.MaxValue, scopeStart, scopeEnd);
                }
                pending = found;
            }
        }

        /// <summary>Gets the next clause that "next_clause" in "loop.c" finds, which is a handler of "exception" or, without one, a finally.</summary>
        private static int NextClause(InterpMethod method, int region, int from, int scopeStart, int scopeEnd, Exception* exception)
        {
            NativeMethod* native = method.Native;
            if (System.Threading.Volatile.Read(ref *(nint*)&native->Clauses) == 0)
            {
                for (int i = 0; i < method.ClauseCount; i++)
                    if (method.Clauses[i].CatchType != null)
                        method.Clauses[i].CatchTable = NativeTranslator.TypeOf(method.Clauses[i].CatchType).MethodTable;
                native->ClauseCount = method.ClauseCount;
                System.Threading.Volatile.Write(ref *(nint*)&native->Clauses, (nint)method.Clauses);
            }
            return ((delegate*<NativeMethod*, int, int, int, int, void*, int>)s_nextClause)(native, region, from, scopeStart, scopeEnd, exception);
        }

        private static int FindHandler(InterpMethod method, byte* fp, Exception exception, int scopeStart, int scopeEnd)
        {
            int region = *(int*)(fp + method.RegionSlot);
            if (region == 0)
                return -1;
#pragma warning disable CS8500 // The address of a local that holds a reference.
            for (int i = region - 1; (i = NextClause(method, region, i, scopeStart, scopeEnd, &exception)) >= 0; i++)
#pragma warning restore CS8500
            {
                ref NativeClause clause = ref method.Clauses[i];
                if (clause.Kind == ClauseKind.Catch || RunFilter(method, ref clause, fp, exception))
                    return i;
            }
            return -1;
        }

        private static bool RunFilter(InterpMethod method, ref NativeClause clause, byte* fp, Exception exception)
        {
            // The frames of the methods that the exception leaves are still there, and their finally blocks have to
            // run after this, so put the part of the stack that the filter uses back.
            Objects256 saved = default;
            byte* stack = fp + clause.StackSlot;
            int size = method.FrameSize - clause.StackSlot;
            if (size > 256 * IntPtr.Size)
                throw new NotSupportedException("The exception filter uses too much stack for the interpreter.");
            int region = *(int*)(fp + method.RegionSlot);
            Buffer.MemoryCopy(stack, Unsafe.AsPointer(ref saved), size, size);
            try
            {
                Unsafe.AsRef<object>(stack) = exception;
                Unsafe.AsRef<object>(fp + clause.Slot) = exception;
                return Loop(method, method.Code + clause.Filter, fp, fp + method.FrameSize) == 3;
            }
            catch (Exception)
            {
                return false; // An exception in a filter counts as "false".
            }
            finally
            {
                Buffer.MemoryCopy(Unsafe.AsPointer(ref saved), stack, size, size);
                *(int*)(fp + method.RegionSlot) = region;
            }
        }

        private static void RunFinallys(InterpMethod method, byte* fp, byte* limit, int region, int until, int scopeStart, int scopeEnd)
        {
            if (region == 0)
                return;
            for (int i = region - 1; (i = NextClause(method, region, i, scopeStart, scopeEnd, null)) >= 0 && i < until; i++)
            {
                ref NativeClause clause = ref method.Clauses[i];
                *(int*)(fp + clause.Slot) = -1;
                RunWithHandlers(method, method.Code + clause.Handler, fp, limit, clause.HandlerStart, clause.HandlerEnd);
            }
        }

        // ---- Values ----------------------------------------------------------------------------------------------

        /// <summary>Copies a value from memory to a stack slot, where small integers are 32 bits.</summary>
        private static void LoadValue(InterpType type, byte* from, byte* to)
        {
            switch (type.Kind)
            {
                case Kind.Void: break;
                case Kind.I1: *(int*)to = *(sbyte*)from; break;
                case Kind.U1: *(int*)to = *from; break;
                case Kind.I2: *(int*)to = *(short*)from; break;
                case Kind.U2: *(int*)to = *(ushort*)from; break;
                case Kind.I4 or Kind.U4 or Kind.R4: *(int*)to = *(int*)from; break;
                case Kind.I8 or Kind.U8 or Kind.R8: *(long*)to = *(long*)from; break;
                case Kind.Struct: Buffer.MemoryCopy(from, to, type.Size, type.Size); break;
                default: *(nint*)to = *(nint*)from; break;
            }
        }

        private static void StoreValue(InterpType type, byte* from, byte* to)
        {
            switch (type.Kind)
            {
                case Kind.Void: break;
                case Kind.I1 or Kind.U1: *to = *from; break;
                case Kind.I2 or Kind.U2: *(short*)to = *(short*)from; break;
                case Kind.I4 or Kind.U4 or Kind.R4: *(int*)to = *(int*)from; break;
                case Kind.I8 or Kind.U8 or Kind.R8: *(long*)to = *(long*)from; break;
                case Kind.Struct:
                    if (type.ContainsReferences)
                        RuntimeAccess.CopyWithBarrier(to, from, type.Size);
                    else
                        Buffer.MemoryCopy(from, to, type.Size, type.Size);
                    break;
                case Kind.Ref: Unsafe.AsRef<object>(to) = Unsafe.AsRef<object>(from); break;
                default: *(nint*)to = *(nint*)from; break;
            }
        }

        internal static int NullableValueOffset(InterpType type) => Math.Max(1, type.Args[0].Align);

        internal static object Box(InterpType type, byte* value)
        {
            if (!type.IsValueType)
                return Unsafe.AsRef<object>(value);
            if (type.IsNullable)
                return *value == 0 ? null : Box(type.Args[0], value + NullableValueOffset(type));
            object box = RuntimeAccess.NewObject(type.MethodTable);
            StoreValue(type, value, (byte*)*(nint*)Unsafe.AsPointer(ref box) + IntPtr.Size);
            return box;
        }

        private static byte* Unbox(InterpType type, byte* slot)
        {
            object o = Unsafe.AsRef<object>(slot) ?? throw new NullReferenceException();
            nint actual = RuntimeAccess.MethodTableOf(o);
            if (actual != type.MethodTable && !(type.Kind != Kind.Struct && InterpType.FromMethodTable(actual).Kind == type.Kind))
                ThrowInvalidCast(o, type);
            return (byte*)*(nint*)slot + IntPtr.Size;
        }

        private static void UnboxAny(InterpType type, byte* slot, byte* to)
        {
            if (!type.IsValueType)
            {
                object o = Unsafe.AsRef<object>(slot);
                if (o != null && !IsInstance(o, type))
                    ThrowInvalidCast(o, type);
                Unsafe.AsRef<object>(to) = o;
            }
            else if (type.IsNullable)
            {
                object o = Unsafe.AsRef<object>(slot);
                new Span<byte>(to, type.Size).Clear();
                if (o != null)
                {
                    StoreValue(type.Args[0], Unbox(type.Args[0], (byte*)Unsafe.AsPointer(ref o)), to + NullableValueOffset(type));
                    *to = 1;
                }
            }
            else
            {
                LoadValue(type, Unbox(type, slot), to);
            }
        }

        /// <summary>Whether a type is an array of structs of a loaded assembly and has this interface from the library, which the runtime does not know.</summary>
        private static bool HasLibraryInterface(InterpType type, InterpType interfaceType) =>
            type.Rank == 1 && interfaceType.IsInterface && interfaceType.GenericDefinition is InterpType definition && definition.Assembly != null &&
            definition.Assembly == LoadedAssembly.Library && interfaceType.Args.Length == 1 && interfaceType.Args[0] == type.Element;

        private static bool IsInstance(object o, InterpType type)
        {
            if (type.IsNullable)
                type = type.Args[0];
            return RuntimeAccess.IsAssignable(type.MethodTable, RuntimeAccess.MethodTableOf(o)) ||
                (type.IsInterface && o is Array && HasLibraryInterface(InterpType.OfObject(o), type));
        }

        private static void ThrowInvalidCast(object o, InterpType type) =>
            throw new InvalidCastException($"Unable to cast object of type '{InterpType.OfObject(o)}' to type '{type}'.");

        private static void LoadHostStatic(InterpField field, byte* to)
        {
            object value = field.Host.GetValue(null);
            if (field.Type.IsValueType)
                LoadValue(field.Type, (byte*)*(nint*)Unsafe.AsPointer(ref value) + IntPtr.Size, to);
            else
                Unsafe.AsRef<object>(to) = value;
        }

        private static void LoadHostStaticAddress(InterpField field, byte* to)
        {
            // Nothing can write to the field through this, so the address of a copy is as good.
            object box = field.Host.GetValue(null);
            if (field.Type.IsValueType)
            {
                Unsafe.AsRef<object>(to) = box;
                *(nint*)to += IntPtr.Size;
            }
            else
            {
                object[] holder = [box];
                *(void**)to = Unsafe.AsPointer(ref holder[0]);
            }
        }

        /// <summary>Makes the exception for something that the translator could not resolve, when the code gets there.</summary>
        private static Exception Fail(Exception e) => e switch
        {
            MissingFieldException => new MissingFieldException(e.Message),
            MissingMethodException => new MissingMethodException(e.Message),
            TypeLoadException => new TypeLoadException(e.Message),
            NotSupportedException => new NotSupportedException(e.Message),
            _ => new InvalidProgramException(e.Message, e),
        };

        private static void StoreHostStatic(InterpField field, byte* from) =>
            field.Host.SetValue(null, field.Type.IsValueType ? Box(field.Type, from) : Unsafe.AsRef<object>(from));

        private static void NewString(HostMethod constructor, byte* args)
        {
            InterpType[] parameters = constructor.Parameters;
            string result;
            if (parameters.Length == 2)
                result = new string((char)*(int*)args, *(int*)(args + 8));
            else if (parameters.Length == 3)
                result = new string(Unsafe.AsRef<char[]>(args), *(int*)(args + 8), *(int*)(args + 16));
            else if (parameters[0].IsArray)
                result = new string(Unsafe.AsRef<char[]>(args));
            else if (parameters[0].Kind == Kind.Struct)
                result = new string(new ReadOnlySpan<char>(*(void**)args, ((int*)((nint*)args + 1))[0]));
            else
                throw new NotSupportedException(constructor.ToString());
            Unsafe.AsRef<string>(args) = result;
        }

        /// <summary>The constructor of a multi-dimensional array. The loop in C has the other methods.</summary>
        private static void NewMultiArray(ArrayMethod method, byte* args)
        {
            int[] lengths = new int[-method.Type.Rank];
            for (int i = 0; i < lengths.Length; i++)
                lengths[i] = *(int*)(args + i * 8);
            Unsafe.AsRef<Array>(args) = Array.CreateInstanceFromArrayType(method.Type.RuntimeType, lengths);
        }
    }

    /// <summary>What "ldftn" and "ldvirtftn" push.</summary>
    internal sealed class FunctionReference
    {
        public object Method;
        public bool IsVirtual;
    }

    /// <summary>The signature of a "calli". The pointer comes after the arguments.</summary>
    internal sealed class PointerSignature
    {
        public InterpType ReturnType;
        public int ArgsSize;
    }

    /// <summary>
    /// The values of pointers to interpreted methods. There is no code that they could point to, so only interpreted
    /// code can call them.
    /// </summary>
    internal static unsafe class FunctionPointers
    {
        private static readonly System.Collections.Generic.Dictionary<object, nint> s_pointers = new();
        private static readonly System.Collections.Generic.Dictionary<nint, object> s_methods = new();

        // The same for "find_pointer" in "calls.h".
        public static readonly PointerTarget** Targets = (PointerTarget**)System.Runtime.InteropServices.NativeMemory.AllocZeroed(256, (nuint)sizeof(void*));

        public static nint Get(object method)
        {
            lock (s_pointers)
            {
                if (!s_pointers.TryGetValue(method, out nint pointer))
                {
                    pointer = method is HostMethod { IsCallable: true } host ? host.Code : (nint)System.Runtime.InteropServices.NativeMemory.AllocZeroed(8);
                    s_pointers.Add(method, pointer);
                    s_methods[pointer] = method;

                    PointerTarget* target = (PointerTarget*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)sizeof(PointerTarget));
                    target->Pointer = pointer;
                    if (method is InterpMethod interpreted)
                        target->Method = interpreted.Native;
                    else
                        target->Call = ((HostMethod)method).NativeCall;
                    PointerTarget** bucket = &Targets[(pointer >> 3) & 255];
                    target->Next = *bucket;
                    System.Threading.Volatile.Write(ref *(nint*)bucket, (nint)target);
                }
                return pointer;
            }
        }

        public static object Find(nint pointer)
        {
            lock (s_pointers)
                return s_methods.TryGetValue(pointer, out object method) ? method : throw new NotSupportedException("Interpreted code cannot call a function pointer from compiled code.");
        }
    }
}
