// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Reflection.Metadata;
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
        private static void Run(InterpMethod method, byte* fp, byte* limit)
        {
            if (method.Code == null)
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
            object target = Unsafe.AsRef<object>(args) ?? throw new NullReferenceException();
            InterpMethod method = InterpType.OfObject(target).FindOverride(declared) ?? throw new EntryPointNotFoundException(declared.ToString());
            if (declared.GenericArity != 0)
                method = method.Instantiate(declared.MethodArgs);
            if (method.Owner.IsValueType)
                *(nint*)args += IntPtr.Size;
            Run(method, args, limit);
        }

        /// <summary>Calls compiled code. "code" is the override to call, or zero for the method itself.</summary>
        private static void CallHost(HostMethod method, byte* args, nint code)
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
            switch (method.ReturnType.Kind)
            {
                case Kind.ByRef: *(void**)result = returned; break;
                case Kind.I1: *(int*)result = *(sbyte*)result; break;
                case Kind.U1: *(int*)result = *result; break;
                case Kind.I2: *(int*)result = *(short*)result; break;
                case Kind.U2: *(int*)result = *(ushort*)result; break;
            }
        }

        /// <summary>The methods of "Nullable", which reflection cannot call.</summary>
        private static void CallNullable(HostMethod method, byte* args)
        {
            InterpType type = method.Owner.Args[0];
            byte* self = *(byte**)args;
            byte* value = self + NullableValueOffset(method.Owner);
            switch (method.Method.Name)
            {
                case ".ctor":
                    *self = 1;
                    StoreValue(type, args + 8, value);
                    break;
                case "get_HasValue":
                    *(int*)args = *self;
                    break;
                case "get_Value" when *self == 0:
                    throw new InvalidOperationException();
                case "GetValueOrDefault" when *self == 0 && method.Parameters.Length == 1:
                    Buffer.MemoryCopy(args + 8, args, Math.Max(8, type.Size), Math.Max(8, type.Size));
                    break;
                case "get_Value" or "GetValueOrDefault":
                    LoadValue(type, value, args);
                    break;
                case "ToString":
                    Unsafe.AsRef<object>(args) = Box(method.Owner, self)?.ToString() ?? "";
                    break;
                default:
                    throw new NotSupportedException($"'{method}' is not supported by the interpreter yet.");
            }
        }

        /// <summary>A virtual call of a compiled method, which can land in compiled or interpreted code.</summary>
        internal sealed class HostCallSite
        {
            public readonly HostMethod Method;
            public Target Last;

            public HostCallSite(HostMethod method) => Method = method;

            public sealed class Target
            {
                public nint MethodTable, Code;
                public InterpMethod Interpreted;
            }
        }

        private static void CallHostVirtual(HostCallSite site, byte* args, byte* limit)
        {
            object self = Unsafe.AsRef<object>(args) ?? throw new NullReferenceException();
            nint methodTable = RuntimeAccess.MethodTableOf(self);
            HostCallSite.Target target = site.Last;
            if (target == null || target.MethodTable != methodTable)
            {
                target = new HostCallSite.Target { MethodTable = methodTable };
                InterpType type = InterpType.FromMethodTable(methodTable);
                if (type.IsInterpreted)
                    target.Interpreted = type.FindOverride(site.Method);
                if (target.Interpreted == null)
                    target.Code = site.Method.Resolver == 0 ? site.Method.Code : RuntimeAccess.ResolveVirtual(site.Method, methodTable);
                site.Last = target;
            }
            if (target.Interpreted is InterpMethod method)
            {
                if (method.Owner.IsValueType)
                    *(nint*)args += IntPtr.Size;
                Run(method, args, limit);
                return;
            }
            CallHost(site.Method, args, target.Code);
        }

        /// <summary>"constrained. T callvirt" on a value type of the app: calls a box, and copies the changes back.</summary>
        private static void CallHostConstrained(HostCallSite site, InterpType type, byte* args, byte* limit)
        {
            byte* self = *(byte**)args;
            object box = Box(type, self);
            Unsafe.AsRef<object>(args) = box;
            CallHostVirtual(site, args, limit);
            if (box != null && !type.IsInterpreted)
                RuntimeAccess.CopyWithBarrier(self, (byte*)*(nint*)Unsafe.AsPointer(ref box) + IntPtr.Size, type.Size);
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
        }

        /// <summary>Called by the stubs, with their arguments in 8-byte slots.</summary>
        internal static void Enter(object self, nint stub, byte* args, void* result)
        {
            Objects256 chunk = default;
            byte* fp = (byte*)(((nint)Unsafe.AsPointer(ref chunk) + 7) & ~7);
            byte* limit = (byte*)Unsafe.AsPointer(ref chunk) + 256 * IntPtr.Size;

            InterpMethod method;
            if (self is Closure closure)
            {
                method = closure.Method;
                self = closure.Target;
            }
            else
            {
                method = InterpType.OfObject(self).Stubs[stub];
            }
            byte* arg = fp;
            if (!method.IsStatic)
            {
                Unsafe.AsRef<object>(fp) = self;
                if (method.Owner.IsValueType)
                    *(nint*)fp += IntPtr.Size;
                arg += 8;
            }
            foreach (InterpType type in method.Parameters)
            {
                int slotSize = (type.Size + 7) & ~7;
                LoadValue(type, args, arg);
                args += slotSize;
                arg += slotSize;
            }
            Run(method, fp, limit);
            StoreValue(method.ReturnType, fp, (byte*)result);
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
                        code = RuntimeAccess.ResolveVirtual(host, RuntimeAccess.MethodTableOf(target));
                }
                if (function == host)
                {
                    if (type.IsInterpreted)
                        throw new NotSupportedException($"A delegate of type '{type}' cannot call compiled code yet.");
                    if (!host.IsCallable)
                        throw new MissingMethodException($"The code of '{host}' was trimmed.");
                    return RuntimeAccess.NewDelegate(type.MethodTable, code, target, host.IsStatic, isOpen: target == null);
                }
            }
            InterpMethod interpreted = (InterpMethod)function;
            if (isVirtual && interpreted.IsVirtual)
                interpreted = InterpType.OfObject(target).FindOverride(interpreted);
            nint stub = type.IsInterpreted ? StubTable.Any : StubTable.Find(interpreted, 0); // Compiled code only sees the base class of a plugin's delegate.
            return RuntimeAccess.NewDelegate(type.MethodTable, stub, new Closure { Method = interpreted, Target = target }, isStatic: false, isOpen: false);
        }

        private static void CallDelegate(object invoke, byte* args, byte* limit)
        {
            Delegate target = Unsafe.AsRef<Delegate>(args) ?? throw new NullReferenceException();
            if (target.HasSingleTarget && target.Target is Closure closure)
            {
                // From interpreted code to interpreted code.
                InterpMethod method = closure.Method;
                if (!method.IsStatic)
                {
                    Unsafe.AsRef<object>(args) = closure.Target;
                    if (method.Owner.IsValueType)
                        *(nint*)args += IntPtr.Size;
                    Run(method, args, limit);
                    return;
                }
                Run(method, args + 8, limit);
                int size = method.ReturnType.Size;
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
            if (target.HasSingleTarget)
                throw new NotSupportedException($"A delegate of type '{signature.Owner}' cannot call compiled code yet.");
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
                        ref Clause clause = ref method.Clauses[pending];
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

        // The region is the index of the innermost clause whose try block has the current instruction, plus one. The
        // clauses that follow in the table and cover the same block are the next ones to look at.
        private static bool Covers(InterpMethod method, int region, int clause)
        {
            ref Clause current = ref method.Clauses[region - 1];
            ref Clause other = ref method.Clauses[clause];
            return other.TryStart <= current.TryStart && other.TryEnd >= current.TryEnd;
        }

        private static int FindHandler(InterpMethod method, byte* fp, Exception exception, int scopeStart, int scopeEnd)
        {
            int region = *(int*)(fp + method.RegionSlot);
            if (region == 0)
                return -1;
            for (int i = region - 1; i < method.Clauses.Length; i++)
            {
                ref Clause clause = ref method.Clauses[i];
                if (clause.TryStart < scopeStart || clause.TryEnd > scopeEnd || !Covers(method, region, i))
                    continue;
                if (clause.Kind == ExceptionRegionKind.Catch && IsInstance(exception, clause.CatchType))
                    return i;
                if (clause.Kind == ExceptionRegionKind.Filter && RunFilter(method, ref clause, fp, exception))
                    return i;
            }
            return -1;
        }

        private static bool RunFilter(InterpMethod method, ref Clause clause, byte* fp, Exception exception)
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
            for (int i = region - 1; i < method.Clauses.Length && i < until; i++)
            {
                Clause clause = method.Clauses[i];
                if (clause.Kind is not (ExceptionRegionKind.Finally or ExceptionRegionKind.Fault) ||
                    clause.TryStart < scopeStart || clause.TryEnd > scopeEnd || !Covers(method, region, i))
                {
                    continue;
                }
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

        private static int NullableValueOffset(InterpType type) => Math.Max(1, type.Args[0].Align);

        private static object Box(InterpType type, byte* value)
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

        private static bool IsInstance(object o, InterpType type)
        {
            if (type.IsNullable)
                type = type.Args[0];
            return RuntimeAccess.IsAssignable(type.MethodTable, RuntimeAccess.MethodTableOf(o));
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

        private static void StoreHostStatic(InterpField field, byte* from) =>
            field.Host.SetValue(null, field.Type.IsValueType ? Box(field.Type, from) : Unsafe.AsRef<object>(from));

        private static void InitializeArray(Array array, InterpField field)
        {
            byte* data = (byte*)*(nint*)Unsafe.AsPointer(ref array);
            int elementSize = InterpType.OfObject(array).Element.Size;
            int size = elementSize * array.Length;
            byte* first = (byte*)Unsafe.AsPointer(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(array));
            Buffer.MemoryCopy((void*)field.StaticAddress, first, size, size);
        }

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

        /// <summary>Get, Set, Address and the constructor of a multi-dimensional array.</summary>
        private static void CallArray(ArrayMethod method, byte* args, int argCount)
        {
            int rank = -method.Type.Rank;
            InterpType element = method.Type.Element;
            if (method.Name == ".ctor")
            {
                int[] lengths = new int[rank];
                for (int i = 0; i < rank; i++)
                    lengths[i] = *(int*)(args + i * 8);
                Unsafe.AsRef<Array>(args) = Array.CreateInstanceFromArrayType(method.Type.RuntimeType, lengths);
                return;
            }
            Array array = Unsafe.AsRef<Array>(args) ?? throw new NullReferenceException();
            nint index = 0;
            for (int i = 0; i < rank; i++)
            {
                int length = array.GetLength(i), current = *(int*)(args + 8 + i * 8) - array.GetLowerBound(i);
                if ((uint)current >= (uint)length)
                    throw new IndexOutOfRangeException();
                index = index * length + current;
            }
            byte* address = (byte*)Unsafe.AsPointer(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(array)) + index * element.Size;
            if (method.Name == "Get")
                LoadValue(element, address, args);
            else if (method.Name == "Set")
                StoreValue(element, args + 8 + rank * 8, address);
            else
                *(byte**)args = address;
        }

        /// <summary>The checked conversions. They are rare, so they share one instruction.</summary>
        private static void ConvertChecked(byte* to, byte* from, int what)
        {
            Kind source = (Kind)(what & 0xFF), target = (Kind)((what >> 8) & 0xFF);
            if (source is Kind.R4 or Kind.R8)
            {
                double value = source == Kind.R4 ? *(float*)from : *(double*)from;
                switch (target)
                {
                    case Kind.I1: *(int*)to = checked((sbyte)value); break;
                    case Kind.U1: *(int*)to = checked((byte)value); break;
                    case Kind.I2: *(int*)to = checked((short)value); break;
                    case Kind.U2: *(int*)to = checked((ushort)value); break;
                    case Kind.I4: *(int*)to = checked((int)value); break;
                    case Kind.U4: *(uint*)to = checked((uint)value); break;
                    case Kind.I8: *(long*)to = checked((long)value); break;
                    default: *(ulong*)to = checked((ulong)value); break;
                }
                return;
            }
            Int128 integer = source switch
            {
                Kind.I4 => *(int*)from,
                Kind.U4 => *(uint*)from,
                Kind.I8 => *(long*)from,
                _ => *(ulong*)from,
            };
            (Int128 min, Int128 max) = target switch
            {
                Kind.I1 => ((Int128)sbyte.MinValue, (Int128)sbyte.MaxValue),
                Kind.U1 => (0, byte.MaxValue),
                Kind.I2 => (short.MinValue, short.MaxValue),
                Kind.U2 => (0, ushort.MaxValue),
                Kind.I4 => (int.MinValue, int.MaxValue),
                Kind.U4 => (0, uint.MaxValue),
                Kind.I8 => (long.MinValue, long.MaxValue),
                _ => (0, ulong.MaxValue),
            };
            if (integer < min || integer > max)
                throw new OverflowException();
            if (target is Kind.I8 or Kind.U8)
                *(long*)to = unchecked((long)(ulong)(UInt128)integer);
            else
                *(int*)to = unchecked((int)(ulong)(UInt128)integer);
        }
    }

    /// <summary>What "ldftn" and "ldvirtftn" push.</summary>
    internal sealed class FunctionReference
    {
        public object Method;
        public bool IsVirtual;
    }
}
