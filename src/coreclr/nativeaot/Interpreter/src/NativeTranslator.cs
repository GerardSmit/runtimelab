// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NativeAot.Interpreter
{
    // Keep these in sync with "translate.h".
    internal enum NativeKind { Type = 1, Field, InterpretedMethod, HostMethod, ArrayMethod, AsyncCall, DelegateConstructor }
    [Flags] internal enum NativeTypeFlags { Value = 1, Interpreted = 2, Interface = 4, Parameter = 8, Nullable = 16, Loaded = 32, CctorDone = 64, HasReferences = 128 }
    [Flags] internal enum NativeFieldFlags { Static = 1, Host = 2, InitOnly = 4 }
    [Flags] internal enum NativeMethodFlags { Static = 1, Virtual = 2, Host = 4, Dispatch = 8, Invoke = 16, Callable = 32, Cctor = 64, NoInline = 128, String = 256 }
    internal enum NativeIntrinsic { None, TypeFromHandle, InitializeArray, CreateSpan, ConstantResult, GetChars, GetLength, ObjectCtor, MathSqrt }
    internal unsafe struct NativeType { public NativeKind What; public int Kind; public NativeTypeFlags Flags; public int Size, Align, Handle, RuntimeHandle; public NativeType* Element, ByRef, Array; public nint Table; }
    internal unsafe struct NativeField { public NativeKind What; public NativeFieldFlags Flags; public int Offset, Handle; public NativeType* Owner, Type; public nint Address, Reference; public int RvaSize; }
    internal unsafe struct NativeContext { public void* Image; public int Handle, TypeArgCount, MethodArgCount; public NativeType** TypeArgs, MethodArgs; public void* Cache; public int CacheSize, CacheCount, IsLibrary; }
    internal unsafe struct NativeTarget
    {
        public NativeKind What; public NativeMethodFlags Flags; public int Handle, Id;
        public NativeType* Owner, Return; public NativeType** Parameters; public int Count;
        public int Shape, CallInfo, Key; public NativeIntrinsic Intrinsic; public int IntrinsicValue;
        public nint Code; public NativeContext* Context; public int Rva;
        public uint Row; public int Attributes, Slot, Arity, IsOverride;
        public NativeMembers* Declaring; public byte* Name; public byte* Signature;
        public NativeTarget* Overrides;
    }
    // The start of "Members" in "members.h".
    internal unsafe struct NativeMembers
    {
        public void* Image; public NativeContext* Context; public NativeMembers* Base; public NativeType* Type; public NativeTarget* Methods; public NativeTarget** Vtable;
        public uint Row; public int FirstRow, Count, VtableCount;
    }
    internal unsafe struct NativeMemberCallbacks
    {
        public delegate* unmanaged<NativeMembers*, int, NativeTarget*> Declaration;
        private static Exception s_error;     // The callers hold "InterpType.Lock".

        public static NativeMemberCallbacks Get() => new() { Declaration = &DeclarationOf };

        // An exception cannot pass through C.
        public static void Check()
        {
            int described = sig_error();
            Exception error = described != 0 ? (Exception)NativeTranslator.ObjectOf(described) : s_error;
            s_error = null;
            if (error != null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }

        [DllImport("interploop"), SuppressGCTransition] private static extern int sig_error();

        [UnmanagedCallersOnly]
        private static NativeTarget* DeclarationOf(NativeMembers* members, int token)
        {
            try
            {
                InterpType type = NativeTranslator.TypeOf(members->Type);
                object method = (type.GenericDefinition ?? type).Assembly.ResolveMethod(token, type.Context);
                return method is InterpMethod interpreted ? interpreted.Member : method is HostMethod host ? NativeTranslator.Get(host) : null;
            }
            catch (Exception e)
            {
                s_error ??= e;
                return null;
            }
        }
    }
    internal unsafe struct NativeClause { public ClauseKind Kind; public int TryStart, TryEnd, HandlerStart, HandlerEnd, FilterStart, Handler, Filter, Slot, StackSlot; public NativeType* CatchType; public nint CatchTable; }
    internal unsafe struct NativeResult
    {
        public int* Code, Data, ArgOffsets; public NativeClause* Clauses;
        public int CodeSize, DataCount, ArgCount, ClauseCount, FrameSize, LinkOffset, ArgsSize, ZeroStart, ZeroSize, RegionSlot, IsLeaf, Error;
    }

    /// <summary>
    /// The C# side of "translate.c": it tells the translator about types and members. Each has a description that C
    /// can read. The translator runs in preemptive mode, so it only has numbers ("handles") for the objects here.
    /// </summary>
    internal static unsafe class NativeTranslator
    {
        private static readonly List<object> s_objects = new() { null };
        private static int* s_error;

        private struct Callbacks
        {
            public delegate* unmanaged<NativeContext*, int, int, nint> Resolve;
            public delegate* unmanaged<NativeType*, int> Load;
            public delegate* unmanaged<NativeType*, nint> Table;
            public delegate* unmanaged<NativeType*, int, NativeType*> Derive;
            public delegate* unmanaged<NativeType*, NativeType**, int, NativeType*> Instantiate;
            public delegate* unmanaged<int, NativeType*> Parameter;
            public delegate* unmanaged<NativeType*, NativeTarget*, NativeTarget*> FindOverride;
            public delegate* unmanaged<NativeType*, NativeTarget*, nint> FindUnboxed;
            public delegate* unmanaged<int, void*, int, int> Make;
            public delegate* unmanaged<NativeType*, int> RuntimeType;
            public delegate* unmanaged<NativeType*, int> StaticStructs;
            public delegate* unmanaged<NativeTarget*, nint> FunctionPointer;
        }

        private static void Initialize()
        {
            Type[] known = [typeof(void), typeof(sbyte), typeof(byte), typeof(short), typeof(ushort), typeof(int), typeof(uint), typeof(long), typeof(ulong), typeof(nint), typeof(nuint),
                typeof(float), typeof(double), typeof(object), typeof(string), typeof(bool), typeof(char), typeof(Exception), typeof(Type), typeof(RuntimeTypeHandle)];
            NativeType** types = stackalloc NativeType*[known.Length];
            for (int i = 0; i < known.Length; i++)
                types[i] = Get(InterpType.FromHost(known[i]));
            Callbacks callbacks = new()
            {
                Resolve = &Resolve, Load = &Load, Table = &MethodTableOf, Derive = &Derive, Instantiate = &Instantiate, Parameter = &Parameter, FindOverride = &FindOverride,
                FindUnboxed = &FindUnboxed, Make = &Make, RuntimeType = &RuntimeType, StaticStructs = &StaticStructs, FunctionPointer = &FunctionPointer,
            };
            s_error = translate_init(&callbacks, types, Interpreter.s_optimize ? 1 : 0);
        }

        /// <summary>
        /// Translates the IL of a method to the bytecode of "Loop". The evaluation stack becomes frame slots, so an
        /// instruction like "a + b" on locals is one instruction without pushes and pops.
        /// </summary>
        public static void Translate(InterpMethod method)
        {
#if ALL_LOOPS
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            s_depth++;
            try { TranslateCore(method); }
            finally
            {
                if (--s_depth == 0)
                    s_total += System.Diagnostics.Stopwatch.GetTimestamp() - start;
                s_methods++;
            }
        }

        internal static long s_total, s_resolve, s_methods;
        private static int s_depth, s_nesting;

        private static void TranslateCore(InterpMethod method)
        {
#endif
            if (s_error == null)
                Initialize();
            NativeTarget* target = Get(method);
            if (target->Rva == 0)
                throw new NotSupportedException($"'{method}' has no IL. Loaded assemblies cannot have P/Invokes.");
            NativeResult result;
            if (translate_method(target, &result) == 0)
                throw (Exception)s_objects[result.Error];
            method.ArgsSize = result.ArgsSize;
            method.ZeroStart = result.ZeroStart;
            method.ZeroSize = result.ZeroSize;
            method.LinkOffset = result.LinkOffset;
            method.RegionSlot = result.RegionSlot;
            method.FrameSize = result.FrameSize;
            method.IsLeaf = result.IsLeaf != 0;
            method.ArgOffsets = new ReadOnlySpan<int>(result.ArgOffsets, result.ArgCount).ToArray();
            method.Data = GC.AllocateArray<object>(Math.Max(1, result.DataCount), pinned: true); // The loop reads this without the GC knowing.
            for (int i = 0; i < result.DataCount; i++)
                method.Data[i] = s_objects[result.Data[i]];
            method.Clauses = result.ClauseCount == 0 ? null : result.Clauses;
            method.ClauseCount = result.ClauseCount;
            NativeMemory.Free(result.ArgOffsets);
            NativeMemory.Free(result.Data);
            if (Interpreter.s_dump)
                Dump(method, result.Code, result.CodeSize);
            method.Code = result.Code; // Last: other threads look at this to see whether the method is ready.
        }

        private static void Dump(InterpMethod method, int* code, int count)
        {
            System.Text.StringBuilder text = new($"## {method}\n");
            for (int i = 0; i < count;)
            {
                Op op = (Op)code[i];
                int length = op == Op.Switch ? 2 + code[i + 2] : Interpreter.s_lengths[(int)op];
                text.Append($" {i,-4}{op}");
                for (int j = 1; j <= length; j++)
                    text.Append(' ').Append(code[i + j]);
                text.Append('\n');
                i += length + 1;
            }
            Console.Error.Write(text.ToString());
        }

        // ---- Descriptions ----------------------------------------------------------------------------------------

        private static T* New<T>() where T : unmanaged => (T*)NativeMemory.AllocZeroed((nuint)sizeof(T));

        private static int Handle(object value)
        {
            s_objects.Add(value);
            return s_objects.Count - 1;
        }

        private static NativeType** Get(ReadOnlySpan<InterpType> types)
        {
            NativeType** result = (NativeType**)NativeMemory.AllocZeroed((nuint)Math.Max(1, types.Length), (nuint)sizeof(void*));
            for (int i = 0; i < types.Length; i++)
                result[i] = Get(types[i]);
            return result;
        }

        public static NativeType* Get(InterpType type)
        {
            if (type == null)
                return null;
            if (type.Native != null)
                return type.Native;
            NativeType* native = New<NativeType>();
            type.Native = native;
            native->What = NativeKind.Type;
            native->Kind = (int)type.Kind;
            native->Size = -1;
            native->Handle = Handle(type);
            native->Flags = (type.IsValueType ? NativeTypeFlags.Value : 0) | (type.IsInterpreted ? NativeTypeFlags.Interpreted : 0) | (type.IsInterface ? NativeTypeFlags.Interface : 0) |
                (type.IsGenericParameter ? NativeTypeFlags.Parameter : 0) | (type.IsNullable ? NativeTypeFlags.Nullable : 0) | (type.CctorDone ? NativeTypeFlags.CctorDone : 0);
            native->Element = Get(type.IsNullable ? type.Args[0] : type.Element);
            return native;
        }

        private static NativeField* Get(InterpField field)
        {
            if (field.Native != null)
                return field.Native;
            NativeField* native = New<NativeField>();
            native->What = NativeKind.Field;
            native->Flags = (field.IsStatic ? NativeFieldFlags.Static : 0) | (field.Host != null ? NativeFieldFlags.Host : 0) | (field.Host?.IsInitOnly == true ? NativeFieldFlags.InitOnly : 0);
            native->Offset = field.Offset;
            native->Handle = Handle(field);
            native->Owner = Get(field.Owner);
            native->Type = Get(field.Type);
            native->Address = field.StaticAddress;
            if (field.IsStatic && field.Host == null && field.StaticAddress == 0)
                native->Reference = (nint)Unsafe.AsPointer(ref field.Owner.StaticRefs[field.StaticIndex]);
            return field.Native = native;
        }

        /// <summary>Reads a signature: see "sig_read".</summary>
        public static InterpType[] ReadSignature(LoadedAssembly assembly, GenericContext context, byte* signature, int what, out int genericCount)
        {
            lock (InterpType.Lock)
            {
                NativeContext* shared = ContextOf(assembly);
                int typeCount = context.TypeArgs.Length, methodCount = context.MethodArgs.Length;
                NativeType** args = stackalloc NativeType*[typeCount + methodCount];
                for (int i = 0; i < typeCount; i++)
                    args[i] = Get(context.TypeArgs[i]);
                for (int i = 0; i < methodCount; i++)
                    args[typeCount + i] = Get(context.MethodArgs[i]);
                NativeContext native = new()
                {
                    Image = shared->Image, Handle = shared->Handle, TypeArgCount = typeCount, TypeArgs = args, MethodArgCount = methodCount, MethodArgs = args + typeCount,
                };
                // This can be inside a translation, which has its own error.
                int outer = *s_error, generics;
                *s_error = 0;
                NativeType** types;
                int count = sig_read(&native, signature, what, &types, &generics);
                int error = *s_error;
                *s_error = outer;
                genericCount = generics;
                InterpType[] result = new InterpType[error == 0 ? count : 0];
                for (int i = 0; i < result.Length; i++)
                    result[i] = TypeOf(types[i]);
                NativeMemory.Free(types);
                return error == 0 ? result : throw (Exception)s_objects[error];
            }
        }

        /// <summary>The fields of a type of a loaded assembly. The caller frees them.</summary>
        public static FieldPlace* ReadFields(InterpType type, out int count)
        {
            lock (InterpType.Lock)
            {
                int outer = *ErrorOf();
                *s_error = 0;
                FieldPlace* fields;
                count = sig_fields(ContextOf(type), (uint)type.Definition, &fields);
                int error = *s_error;
                *s_error = outer;
                return error == 0 ? fields : throw (Exception)s_objects[error];
            }
        }

        private static int* ErrorOf()
        {
            if (s_error == null)
                Initialize();
            return s_error;
        }

        /// <summary>The context for tokens that need no type parameters.</summary>
        public static NativeContext* ContextOf(LoadedAssembly assembly)
        {
            if (assembly.TypeContext == null)
            {
                ErrorOf();
                NativeContext* native = New<NativeContext>();
                native->Image = assembly.Metadata.Native;
                native->Handle = Handle(assembly);
                native->IsLibrary = assembly.Name == "NativeAot.Interpreter.Library" ? 1 : 0;
                assembly.TypeContext = native;
            }
            return assembly.TypeContext;
        }

        /// <summary>The same for the signatures of a type. The callers keep it.</summary>
        public static NativeContext* ContextOf(InterpType type)
        {
            NativeContext* shared = ContextOf((type.GenericDefinition ?? type).Assembly);
            if (type.Args.Length == 0)
                return shared;
            NativeContext* native = New<NativeContext>();
            *native = *shared;
            native->TypeArgCount = type.Args.Length;
            native->TypeArgs = Get(type.Args);
            return native;
        }

        private static NativeContext* ContextOf(InterpMethod method)
        {
            LoadedAssembly assembly = method.Assembly;
            bool isGeneric = method.Owner.Args.Length != 0 || method.MethodArgs.Length != 0;
            if (!isGeneric && assembly.NativeContext != null)
                return assembly.NativeContext;
            NativeContext* native = New<NativeContext>();
            native->Image = assembly.Metadata.Native;
            native->Handle = Handle(method);
            native->TypeArgCount = method.Owner.Args.Length;
            native->TypeArgs = Get(method.Owner.Args);
            native->MethodArgCount = method.MethodArgs.Length;
            native->MethodArgs = Get(method.MethodArgs);
            if (!isGeneric)
                assembly.NativeContext = native;
            return native;
        }

        private static NativeTarget* Get(InterpMethod method)
        {
            NativeTarget* native = method.Target;
            if (native != null && native->Handle != 0)
                return native;
            if (native == null)
            {
                // An instantiation of a generic method has its own.
                native = New<NativeTarget>();
                *native = *method.Member;
                native->Handle = 0;
                method.Target = native;
            }
            if (method.Name == "Invoke" && method.Owner.IsDelegate)
                native->Flags |= NativeMethodFlags.Invoke;
            native->Id = method.Native->Id;
            native->Context = ContextOf(method);
            if (native != method.Member)
                Describe(native, method.Owner, method.ReturnType, method.Parameters);
            native->Handle = Handle(method);
            return native;
        }

        public static void Describe(NativeTarget* native, InterpType owner, InterpType returnType, InterpType[] parameters)
        {
            native->Owner = Get(owner);
            native->Return = Get(returnType);
            native->Parameters = Get(parameters);
            native->Count = parameters.Length;
        }

        public static NativeTarget* Get(HostMethod method)
        {
            if (method.Target != null)
                return method.Target;
            NativeTarget* native = New<NativeTarget>();
            native->What = NativeKind.HostMethod;
            native->Flags = NativeMethodFlags.Host | (method.IsStatic ? NativeMethodFlags.Static : 0) | (method.IsCallable ? NativeMethodFlags.Callable : 0) |
                (method.IsVirtual && !method.Method.IsFinal && method.Owner.Host?.IsSealed != true ? NativeMethodFlags.Dispatch : 0) |
                (method.Owner.Kind == Kind.Ref && method.Method.Name == "Invoke" && typeof(Delegate).IsAssignableFrom(method.Owner.Host) ? NativeMethodFlags.Invoke : 0) |
                (method.Owner.Host == typeof(string) ? NativeMethodFlags.String : 0);
            native->Handle = Handle(method);
            native->Shape = method.DirectShape;
            native->CallInfo = method.CallInfo;
            native->Key = method.Key;
            native->Code = method.Code;
            native->Name = (byte*)Marshal.StringToCoTaskMemUTF8(method.Method.Name);
            native->Slot = -1;
            native->Intrinsic = IntrinsicOf(method, out native->IntrinsicValue);
            Describe(native, method.Owner, method.ReturnType, method.Parameters);
            return method.Target = native;
        }

        private static NativeIntrinsic IntrinsicOf(HostMethod method, out int value)
        {
            Type owner = method.Owner.GenericDefinition?.Host ?? method.Owner.Host;
            string name = method.Method.Name;
            value = 0;
            if (owner == typeof(RuntimeHelpers))
            {
                switch (name)
                {
                    case nameof(RuntimeHelpers.InitializeArray):
                        return NativeIntrinsic.InitializeArray;
                    case nameof(RuntimeHelpers.CreateSpan) when method.ReturnType.Args.Length == 1 && !method.ReturnType.Args[0].IsGenericParameter:
                        value = method.ReturnType.Args[0].Size;
                        return NativeIntrinsic.CreateSpan;
                    case nameof(RuntimeHelpers.IsReferenceOrContainsReferences) when !method.Method.ContainsGenericParameters:
                        value = InterpType.FromHost(method.Method.GetGenericArguments()[0]).ContainsReferences ? 1 : 0;
                        return NativeIntrinsic.ConstantResult;
                }
            }
            return owner == typeof(Type) && name == nameof(Type.GetTypeFromHandle) ? NativeIntrinsic.TypeFromHandle
                : owner == typeof(string) && name == "get_Chars" ? NativeIntrinsic.GetChars
                : (owner == typeof(string) || owner == typeof(Array)) && name == "get_Length" ? NativeIntrinsic.GetLength
                : owner == typeof(object) && name == ".ctor" ? NativeIntrinsic.ObjectCtor
                : owner == typeof(Math) && name == nameof(Math.Sqrt) ? NativeIntrinsic.MathSqrt
                : NativeIntrinsic.None;
        }

        private static NativeTarget* GetMethod(object method)
        {
            switch (method)
            {
                case InterpMethod interpreted: return Get(interpreted);
                case HostMethod host: return Get(host);
            }
            NativeTarget* native = New<NativeTarget>();
            native->Handle = Handle(method);
            switch (method)
            {
                case ArrayMethod array:
                    native->What = NativeKind.ArrayMethod;
                    native->Owner = Get(array.Type);
                    native->Count = -array.Type.Rank;
                    native->Intrinsic = (NativeIntrinsic)(array.Name == "Set" ? 1 : array.Name == "Get" ? 0 : 2);
                    break;
                case AsyncCall async:
                    native->What = NativeKind.AsyncCall;
                    native->Count = async.ArgumentCount;
                    break;
                case DelegateConstructor constructor:
                    native->What = NativeKind.DelegateConstructor;
                    native->Owner = Get(constructor.Type);
                    break;
            }
            return native;
        }

        public static object ObjectOf(int handle) => s_objects[handle];
        public static InterpType TypeOf(NativeType* type) => (InterpType)s_objects[type->Handle];

        // ---- Answers ---------------------------------------------------------------------------------------------

        // An exception cannot pass through C.
        private static void Fail(Exception e)
        {
            if (*s_error == 0)
                *s_error = Handle(e);
        }

#if ALL_LOOPS
        private static long Start() => s_nesting++ == 0 ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        private static void End(long start)
        {
            if (--s_nesting == 0)
                s_resolve += System.Diagnostics.Stopwatch.GetTimestamp() - start;
        }
#else
        private static long Start() => 0;
        private static void End(long start) { }
#endif

        [UnmanagedCallersOnly]
        private static nint Resolve(NativeContext* native, int use, int token)
        {
            long start = Start();
            try
            {
                // Signatures that C# reads only ask about definitions and references, which need no method.
                if (s_objects[native->Handle] is LoadedAssembly loaded)
                    return (nint)Get(loaded.ResolveType(token, default));
                InterpMethod method = (InterpMethod)s_objects[native->Handle];
                LoadedAssembly assembly = method.Assembly;
                return use switch
                {
                    0 => (nint)Get(assembly.ResolveType(token, method.Context)),
                    1 => (nint)GetMethod(assembly.ResolveMethod(token, method.Context)),
                    2 => (nint)Get(assembly.ResolveField(token, method.Context)),
                    3 => Handle(assembly.GetString(token)),
                    _ => assembly.IsField(token) ? (nint)Get(assembly.ResolveField(token, method.Context)) : (nint)Get(assembly.ResolveType(token, method.Context)),
                };
            }
            catch (Exception e)
            {
                Fail(e);
                return 0;
            }
            finally
            {
                End(start);
            }
        }

        private static T* Try<T>(Func<nint> f) where T : unmanaged => (T*)Try(f);
        private static nint Try(Func<nint> f)
        {
            long start = Start();
            try
            {
                return f();
            }
            catch (Exception e)
            {
                Fail(e);
                return 0;
            }
            finally
            {
                End(start);
            }
        }

        [UnmanagedCallersOnly]
        private static int Load(NativeType* type) => (int)Try(() =>
        {
            InterpType t = TypeOf(type);
            t.Load();
            if (t.Kind == Kind.Struct)
            {
                type->Align = t.Align;
                type->Size = t.Size;
                if (t.ContainsReferences)
                    type->Flags |= NativeTypeFlags.HasReferences;
            }
            type->Flags |= NativeTypeFlags.Loaded | (t.CctorDone ? NativeTypeFlags.CctorDone : 0);
            return 1;
        });

        [UnmanagedCallersOnly] private static nint MethodTableOf(NativeType* type) => Try(() => TypeOf(type).MethodTable);
        [UnmanagedCallersOnly]
        private static NativeType* Derive(NativeType* type, int rank) => Try<NativeType>(() => (nint)Get(rank == 0 ? TypeOf(type).MakeByRef() : rank == -100 ? TypeOf(type).MakePointer() : TypeOf(type).MakeArray(rank)));
        [UnmanagedCallersOnly]
        private static NativeType* Instantiate(NativeType* type, NativeType** args, int count) => Try<NativeType>(() =>
        {
            InterpType[] types = new InterpType[count];
            for (int i = 0; i < count; i++)
                types[i] = TypeOf(args[i]);
            return (nint)Get(TypeOf(type).Instantiate(types));
        });
        [UnmanagedCallersOnly] private static NativeType* Parameter(int index) => Try<NativeType>(() => (nint)Get(SignatureReader.MethodParameter(index)));
        [UnmanagedCallersOnly]
        private static NativeTarget* FindOverride(NativeType* type, NativeTarget* declared) => Try<NativeTarget>(() =>
        {
            InterpType t = TypeOf(type);
            t.Load();
            InterpMethod result;
            if (s_objects[declared->Handle] is InterpMethod method)
            {
                result = t.FindOverride(method);
                if (result != null && method.IsInstantiation)
                    result = result.Instantiate(method.MethodArgs);
            }
            else
                result = t.FindOverride((HostMethod)s_objects[declared->Handle]);
            return result == null ? 0 : (nint)Get(result);
        });
        [UnmanagedCallersOnly] private static nint FindUnboxed(NativeType* type, NativeTarget* declared) => Try(() => FindUnboxedCode(TypeOf(type), (HostMethod)s_objects[declared->Handle]));
        [UnmanagedCallersOnly] private static int RuntimeType(NativeType* type) => (int)Try(() => Handle(TypeOf(type).RuntimeType));
        [UnmanagedCallersOnly] private static int StaticStructs(NativeType* type) => (int)Try(() => { TypeOf(type).InitializeStaticStructs(); return 1; });
        [UnmanagedCallersOnly] private static nint FunctionPointer(NativeTarget* target) => Try(() => FunctionPointers.Get(s_objects[target->Handle]));

        [UnmanagedCallersOnly]
        private static int Make(int what, void* of, int value) => (int)Try(() =>
        {
            object MethodOf() => s_objects[((NativeTarget*)of)->Handle];
            return Handle(what switch
            {
                0 => new FunctionReference { Method = MethodOf(), IsVirtual = value != 0 },
                1 => new PointerSignature { ReturnType = TypeOf((NativeType*)of), ArgsSize = value },
                2 => new NotSupportedException($"The interpreter does not support the IL instruction 0x{value:X} yet (in '{MethodOf()}')."),
                3 => new MissingMethodException($"The code of '{MethodOf()}' is not in the app. Keep it from being trimmed to use it from a loaded assembly."),
                4 => new NotSupportedException($"Interpreted code cannot use the address of the static field '{FieldName((NativeField*)of)}' of the app."),
                6 => new NotSupportedException("A delegate from a function pointer is not supported."),
                _ => new InvalidProgramException(),
            });
        });

        /// <summary>
        /// Finds the code that a virtual or interface call runs for a compiled value type, if that needs no box. Such
        /// code expects one, but only skips its header. Zero if the method is not the type's own.
        /// </summary>
        private static nint FindUnboxedCode(InterpType type, HostMethod declared)
        {
            if (declared.DirectShape < 0 || declared.Resolver == 0 || declared.Method.IsGenericMethod || type.IsEnum || type.IsNullable || Array.Exists(type.Args, a => a.ContainsReferences) ||
                (declared.Owner.IsInterface && !declared.Method.IsAbstract))
                return 0;
            try
            {
                nint code = RuntimeAccess.ResolveVirtualOfType(declared, type.MethodTable);
                // What a struct inherits does look at the header.
                return declared.Owner.IsInterface || code != RuntimeAccess.ResolveVirtualOfType(declared, typeof(ValueType).TypeHandle.Value) ? code : 0;
            }
            catch (Exception e) when (e is NotSupportedException or EntryPointNotFoundException)
            {
                return 0;
            }
        }

        private static string FieldName(NativeField* field) => s_objects[field->Handle] is InterpField f ? $"{f.Owner}.{f.Host?.Name}" : "";

        [DllImport("interploop", EntryPoint = "translate_init")] private static extern int* translate_init(Callbacks* callbacks, NativeType** types, int canInline);
        [DllImport("interploop", EntryPoint = "sig_read")] private static extern int sig_read(NativeContext* context, byte* at, int what, NativeType*** types, int* generics);
        [DllImport("interploop", EntryPoint = "sig_fields")] private static extern int sig_fields(NativeContext* context, uint type, FieldPlace** fields);
        [DllImport("interploop", EntryPoint = "translate_method")] private static extern int translate_method(NativeTarget* method, NativeResult* result);
    }
}
