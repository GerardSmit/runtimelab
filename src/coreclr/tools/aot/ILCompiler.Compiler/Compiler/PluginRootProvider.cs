// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Text;

using Internal.IL;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

using ILCompiler.DependencyAnalysis.Wasm;

namespace ILCompiler
{
    /// <summary>
    /// Prepares an app for assemblies that the interpreter ("nativeaot/Interpreter") loads at run time.
    ///
    /// The app is given the plugins it will load ("--plugin"), which are only read and not compiled, or the assemblies
    /// whose public API plugins can use ("--pluginapi"). This keeps what they use from being trimmed, compiles the
    /// entry points from compiled to interpreted code with the signatures that they need, and knows which types can
    /// have derived types that the compiler does not see.
    ///
    /// Compiled generic code is never used with a struct of a plugin. For those, the interpreter takes the type from
    /// its library: a loaded assembly with types like "List" under their own name. See "Redirect".
    /// </summary>
    public sealed class PluginRootProvider : ICompilationRootProvider
    {
        private const string Reason = "Used by a plugin";

        // How many entry points a signature gets if the plugins are not known: the largest number of methods with the
        // same signature in one type that compiled code can call.
        private const int MaxApiStubs = 16;

        private readonly CompilerTypeSystemContext _context;
        private readonly string[] _pluginPaths, _apiAssemblies;
        private readonly List<EcmaModule> _callers = new();

        private HashSet<ModuleDesc> _plugins;
        private EcmaModule _library;
        private readonly HashSet<TypeDesc> _openTypes = new();
        private readonly HashSet<TypeDesc> _types = new();
        private readonly HashSet<MethodDesc> _methods = new();
        private readonly HashSet<FieldDesc> _fields = new();
        private readonly Dictionary<string, int> _stubs = new(StringComparer.Ordinal);

        private readonly HashSet<TypeDesc> _visitedTypes = new();
        private readonly HashSet<MethodDesc> _visitedMethods = new();
        private readonly Queue<MethodDesc> _queue = new();

        /// <param name="callers">The modules of the app, which say what delegates they make for interpreted methods.</param>
        public PluginRootProvider(CompilerTypeSystemContext context, string[] pluginPaths, string[] apiAssemblies, IEnumerable<string> callers)
        {
            _context = context;
            _pluginPaths = pluginPaths;
            _apiAssemblies = apiAssemblies;
            foreach (string caller in callers)
            {
                if (context.GetModuleFromPath(caller, throwOnFailureToLoad: false) is EcmaModule module)
                    _callers.Add(module);
            }
        }

        public DevirtualizationManager Extend(DevirtualizationManager manager) => new PluginDevirtualizationManager(manager, this);

        /// <summary>Whether a plugin can derive from the type or implement it.</summary>
        public bool IsOpen(TypeDesc type) => _openTypes.Contains(type.GetTypeDefinition());

        public void AddCompilationRoots(IRootingServiceProvider rootProvider)
        {
            // This runs for the scanner and for the compilation, with the same result.
            if (_plugins == null)
                Analyze();

            foreach (TypeDesc type in _types)
                TryRoot(() => rootProvider.AddReflectionRoot(type, Reason));
            foreach (MethodDesc method in _methods)
                RootingHelpers.TryRootMethod(rootProvider, method, Reason);
            foreach (FieldDesc field in _fields)
                RootingHelpers.TryRootField(rootProvider, field, Reason);

            EcmaModule interpreter = _context.GetModuleForSimpleName("NativeAot.Interpreter", throwIfNotFound: false)
                ?? throw new InvalidOperationException("Plugins need the interpreter: reference the package 'Microsoft.DotNet.ILCompiler.LLVM.Interpreter'.");
            foreach ((string shape, int count) in _stubs)
                RootStubs(rootProvider, interpreter, shape, count);
        }

        private static void TryRoot(Action root)
        {
            try
            {
                root();
            }
            catch (TypeSystemException)
            {
                // The app works without it. The plugin gets an exception if it uses it.
            }
        }

        // ---- Plugins ---------------------------------------------------------------------------------------------

        private void Analyze()
        {
            _plugins = new();
            foreach (string path in _pluginPaths)
            {
                EcmaModule plugin = _context.GetModuleFromPath(path);
                _plugins.Add(plugin);
                if (plugin.Assembly.GetName().Name == "NativeAot.Interpreter.Library")
                    _library = plugin;
            }

            foreach (ModuleDesc plugin in _plugins)
            {
                foreach (MetadataType type in plugin.GetAllTypes())
                    TryRoot(() => Visit(Close(type)));
            }
            Drain();

            foreach (string assembly in _apiAssemblies)
                AddApi(_context.GetModuleForSimpleName(assembly));
            foreach (EcmaModule caller in _callers)
                FindDelegates(caller);
        }

        private void Drain()
        {
            while (_queue.TryDequeue(out MethodDesc method))
                TryRoot(() => Scan(method));
        }

        private bool IsPlugin(TypeDesc type) => type.GetTypeDefinition() is MetadataType definition && _plugins.Contains(definition.Module);

        private bool IsPluginStruct(TypeDesc type)
        {
            if (!type.IsValueType)
                return false;
            return IsPlugin(type) || HasPluginStruct(type.Instantiation);
        }

        private bool HasPluginStruct(Instantiation args)
        {
            foreach (TypeDesc arg in args)
            {
                if (IsPluginStruct(arg))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Takes generic types from the library if they have a struct of a plugin as an argument, and only then. The
        /// interpreter does the same in "InterpType.Instantiate".
        /// </summary>
        private TypeDesc Redirect(TypeDesc type)
        {
            if (_library == null || !type.HasInstantiation || type.IsGenericDefinition)
                return type;
            MetadataType definition = (MetadataType)type.GetTypeDefinition();
            TypeDesc[] args = new TypeDesc[type.Instantiation.Length];
            for (int i = 0; i < args.Length; i++)
                args[i] = Redirect(type.Instantiation[i]);
            Instantiation instantiation = new Instantiation(args);
            bool needsLibrary = HasPluginStruct(instantiation);
            if (needsLibrary ? !IsPlugin(definition) : definition.Module == _library)
                definition = FindSame(definition, needsLibrary ? _library : (ModuleDesc)_context.SystemModule) ?? definition;
            return definition.MakeInstantiatedType(instantiation);
        }

        private static MetadataType FindSame(MetadataType type, ModuleDesc module)
        {
            if (type.ContainingType is MetadataType outer)
                return FindSame(outer, module)?.GetNestedType(type.Name);
            return module.GetType(type.Namespace, type.Name, NotFoundBehavior.ReturnNull) as MetadataType;
        }

        /// <summary>
        /// Replaces the classes of plugins by "object", because compiled generic code is the same for all classes.
        /// Returns null if there cannot be compiled code: generics over structs of plugins.
        /// </summary>
        private TypeDesc Erase(TypeDesc type)
        {
            switch (type)
            {
                case ParameterizedType parameterized:
                {
                    TypeDesc element = Erase(parameterized.ParameterType);
                    return element == null ? null : type.IsByRef ? element.MakeByRefType() : type.IsPointer ? element.MakePointerType()
                        : type.IsSzArray ? element.MakeArrayType() : element.MakeArrayType(((ArrayType)type).Rank);
                }
                case FunctionPointerType:
                    return type;
                case GenericParameterDesc or SignatureVariable:
                    return null;
            }
            if (IsPlugin(type))
                return type.IsValueType ? null : _context.GetWellKnownType(WellKnownType.Object);
            if (!type.HasInstantiation)
                return type;
            return EraseAll(type.Instantiation) is TypeDesc[] args ? ((MetadataType)type.GetTypeDefinition()).MakeInstantiatedType(args) : null;
        }

        private TypeDesc[] EraseAll(Instantiation instantiation)
        {
            TypeDesc[] args = new TypeDesc[instantiation.Length];
            for (int i = 0; i < args.Length; i++)
            {
                args[i] = Erase(instantiation[i]);
                if (args[i] == null && instantiation[i].IsGCPointer)
                    args[i] = _context.GetWellKnownType(WellKnownType.Object);
                if (args[i] == null)
                    return null;
            }
            return args;
        }

        private MethodDesc Erase(MethodDesc method)
        {
            if (Erase(method.OwningType) is not TypeDesc owner)
                return null;
            MethodDesc result = owner == method.OwningType ? method.GetMethodDefinition()
                : _context.GetMethodForInstantiatedType(method.GetTypicalMethodDefinition(), (InstantiatedType)owner);
            if (!method.HasInstantiation)
                return result;
            return EraseAll(method.Instantiation) is TypeDesc[] args ? result.MakeInstantiatedMethod(args) : null;
        }

        // Generic code without known arguments is looked at as if they are classes. The library is for structs.
        private TypeDesc Close(TypeDesc type) => type.IsGenericDefinition && ((MetadataType)type).Module == _library ? ((MetadataType)type).MakeInstantiatedType(AnyStructs(type.Instantiation.Length))
            : type.IsGenericDefinition ? ((MetadataType)type).MakeInstantiatedType(Arguments(type.Instantiation)) : type;

        private Instantiation AnyStructs(int count)
        {
            TypeDesc[] args = new TypeDesc[count];
            Array.Fill(args, _library.GetType("NativeAot.Interpreter"u8, "AnyStruct"u8));
            return new Instantiation(args);
        }

        private Instantiation Arguments(Instantiation parameters)
        {
            Instantiation result = TypeExtensions.GetInstantiationThatMeetsConstraints(parameters, allowCanon: false);
            if (!result.IsNull)
                return result;
            TypeDesc[] args = new TypeDesc[parameters.Length];
            Array.Fill(args, _context.GetWellKnownType(WellKnownType.Object));
            return new Instantiation(args);
        }

        // "class Foo<T> { Foo<Foo<T>> _next; }" would never end.
        private static int DepthOf(TypeDesc type)
        {
            int depth = 0;
            if (type is ParameterizedType parameterized)
                return DepthOf(parameterized.ParameterType);
            foreach (TypeDesc arg in type.Instantiation)
                depth = Math.Max(depth, 1 + DepthOf(arg));
            return depth;
        }

        /// <summary>Looks at a type of a plugin: its members, and the code of the app that it can be called by.</summary>
        private void Visit(TypeDesc type)
        {
            if (type.ContainsSignatureVariables() || DepthOf(type) > 4 || !_visitedTypes.Add(type))
                return;

            if (type.BaseType is TypeDesc baseType)
                UseType(baseType);
            for (DefType @base = type.BaseType; @base != null; @base = @base.BaseType)
            {
                if (!IsPlugin(@base))
                    _openTypes.Add(@base.GetTypeDefinition());
            }
            foreach (DefType @interface in type.RuntimeInterfaces)
            {
                UseType(@interface);
                if (!IsPlugin(@interface))
                    _openTypes.Add(@interface.GetTypeDefinition());
            }
            foreach (FieldDesc field in type.GetFields())
                TryRoot(() => UseType(field.FieldType));
            foreach (MethodDesc method in type.GetMethods())
                Visit(method.HasInstantiation ? method.MakeInstantiatedMethod(Arguments(method.Instantiation)) : method);
            if (!type.IsInterface && type is not MetadataType { IsModuleType: true })
                AddEntryPoints((MetadataType)type);
        }

        private void Visit(MethodDesc method)
        {
            foreach (TypeDesc arg in method.Instantiation)
            {
                if (DepthOf(arg) > 4)
                    return;
            }
            if (_visitedMethods.Add(method))
                _queue.Enqueue(method);
        }

        private void UseType(TypeDesc type)
        {
            while (type is ParameterizedType parameterized)
                type = parameterized.ParameterType;
            foreach (TypeDesc arg in type.Instantiation)
                UseType(arg);
            if (type is GenericParameterDesc or SignatureVariable or FunctionPointerType || type.IsVoid)
                return;
            type = Redirect(type);
            if (IsPlugin(type))
                Visit(Close(type));
            else if (!type.IsGenericDefinition && Erase(type) is TypeDesc erased)
                _types.Add(erased);
            else if (type.IsGenericDefinition)
                _types.Add(type);
        }

        private void UseMethod(MethodDesc method, TypeDesc constrained)
        {
            TypeDesc owner = Redirect(method.OwningType);
            UseType(owner);
            foreach (TypeDesc arg in method.Instantiation)
                UseType(arg);
            if (owner.IsArray)
                return;

            if (constrained != null && !constrained.IsGCPointer || method.Signature.IsStatic && constrained != null)
                UseConstrained(method, constrained);

            if (owner != method.OwningType)
            {
                // All methods of the library's types are looked at with the type.
                if (IsPlugin(owner))
                    return;
                method = Array.Find([.. owner.GetMethods()], m => m.Name == method.Name && m.GetTypicalMethodDefinition().Signature.EquivalentTo(method.GetTypicalMethodDefinition().Signature)) is MethodDesc same
                    ? (method.HasInstantiation ? same.MakeInstantiatedMethod(method.Instantiation) : same) : null;
                if (method == null)
                    return;
            }
            if (IsPlugin(owner))
            {
                if (method.HasInstantiation)
                    Visit(method);
                return;
            }
            if (Erase(method) is not MethodDesc erased)
                return;
            _methods.Add(erased);
            if (owner.IsDelegate && method.IsConstructor)
                AddDelegate(erased.OwningType);
            if (method.Name == "AwaitUnsafeOnCompleted"u8 || method.Name == "AwaitOnCompleted"u8)
                UseAwaiter(erased.OwningType, method.Instantiation[0]);
        }

        // A call through a type parameter that is known to be a value type goes to the method itself.
        private void UseConstrained(MethodDesc method, TypeDesc constrained)
        {
            UseType(constrained);
            if (IsPlugin(constrained) || Erase(constrained) is not MetadataType type)
                return;
            MethodDesc target = null;
            if (!method.OwningType.IsInterface)
                target = type.FindVirtualFunctionTargetMethodOnObjectType(method);
            else if (Erase(method.OwningType) != null)
                target = method.Signature.IsStatic ? type.ResolveVariantInterfaceMethodToStaticVirtualMethodOnType(method.GetMethodDefinition()) : type.ResolveInterfaceMethodTarget(method.GetMethodDefinition());
            if (target != null && !target.HasInstantiation && !target.IsAbstract && Erase(target) is MethodDesc erased)
                _methods.Add(erased);
        }

        // The state machine of an async method is a struct of the plugin, so the interpreter does the work of the
        // builder's "AwaitUnsafeOnCompleted". It needs the awaiter and the task.
        private void UseAwaiter(TypeDesc builder, TypeDesc awaiter)
        {
            if (!IsPlugin(awaiter) && Erase(awaiter) is TypeDesc erased)
            {
                foreach (MethodDesc method in erased.GetMethods())
                {
                    if (method.Name == "OnCompleted"u8 || method.Name == "UnsafeOnCompleted"u8)
                        _methods.Add(method);
                }
            }
            if (builder.GetMethod("get_Task"u8, null) is MethodDesc task)
                _methods.Add(task);
        }

        private void UseField(FieldDesc field)
        {
            UseType(field.OwningType);
            if (!IsPlugin(field.OwningType) && Erase(field.OwningType) is TypeDesc owner)
                _fields.Add(owner == field.OwningType ? field : _context.GetFieldForInstantiatedType(field.GetTypicalFieldDefinition(), (InstantiatedType)owner));
        }

        private void Scan(MethodDesc method)
        {
            Instantiation typeArgs = method.OwningType.Instantiation, methodArgs = method.Instantiation;
            foreach (TypeDesc parameter in method.Signature)
                UseType(parameter);
            UseType(method.Signature.ReturnType);

            if (EcmaMethodIL.Create((EcmaMethod)method.GetTypicalMethodDefinition()) is not EcmaMethodIL il)
                return;
            foreach (LocalVariableDefinition local in il.GetLocals())
                TryRoot(() => UseType(local.Type.InstantiateSignature(typeArgs, methodArgs)));
            foreach (ILExceptionRegion region in il.GetExceptionRegions())
            {
                if (region.Kind == ILExceptionRegionKind.Catch)
                    UseType(((TypeDesc)il.GetObject(region.ClassToken)).InstantiateSignature(typeArgs, methodArgs));
            }

            TypeDesc constrained = null;
            ILReader reader = new ILReader(il.GetILBytes());
            while (reader.HasNext)
            {
                ILOpcode opcode = reader.ReadILOpcode();
                switch (opcode)
                {
                    case ILOpcode.ldstr or ILOpcode.calli:
                        reader.Skip(opcode);
                        continue;
                    case ILOpcode.constrained:
                        constrained = ((TypeDesc)il.GetObject(reader.ReadILToken())).InstantiateSignature(typeArgs, methodArgs);
                        continue;
                }
                if (!HasToken(opcode))
                {
                    reader.Skip(opcode);
                    continue;
                }

                TypeDesc callee = constrained;
                constrained = null;
                int token = reader.ReadILToken();
                TryRoot(() =>
                {
                    switch (il.GetObject(token))
                    {
                        case TypeDesc type: UseType(type.InstantiateSignature(typeArgs, methodArgs)); break;
                        case MethodDesc target: UseMethod(target.InstantiateSignature(typeArgs, methodArgs), callee); break;
                        case FieldDesc field: UseField(field.InstantiateSignature(typeArgs, methodArgs)); break;
                    }
                });
            }
        }

        private static bool HasToken(ILOpcode opcode) => opcode is ILOpcode.jmp or ILOpcode.call or ILOpcode.callvirt or ILOpcode.cpobj or
            ILOpcode.ldobj or ILOpcode.newobj or ILOpcode.castclass or ILOpcode.isinst or ILOpcode.unbox or ILOpcode.ldfld or ILOpcode.ldflda or
            ILOpcode.stfld or ILOpcode.ldsfld or ILOpcode.ldsflda or ILOpcode.stsfld or ILOpcode.stobj or ILOpcode.box or ILOpcode.newarr or
            ILOpcode.ldelema or ILOpcode.ldelem or ILOpcode.stelem or ILOpcode.unbox_any or ILOpcode.refanyval or ILOpcode.mkrefany or
            ILOpcode.ldtoken or ILOpcode.ldftn or ILOpcode.ldvirtftn or ILOpcode.initobj or ILOpcode.sizeof_;

        // ---- Entry points ----------------------------------------------------------------------------------------

        /// <summary>Finds the methods of a plugin's type that compiled code can call, through a base class or an interface.</summary>
        private void AddEntryPoints(MetadataType type)
        {
            HashSet<MethodDesc> implementations = new();
            Dictionary<string, int> shapes = new(StringComparer.Ordinal);

            void Add(MethodDesc declaration, MethodDesc implementation)
            {
                if (implementation == null || !IsPlugin(implementation.OwningType))
                    return;
                if (Erase(declaration) is MethodDesc erased && declaration.Name != "Finalize"u8)
                    _methods.Add(erased);
                if (implementations.Add(MetadataVirtualMethodAlgorithm.FindSlotDefiningMethodForVirtualMethod(implementation)))
                {
                    string shape = ShapeOf(declaration.Signature);
                    shapes[shape] = shapes.GetValueOrDefault(shape) + 1;
                }
            }

            for (MetadataType @base = type.BaseType; @base != null; @base = @base.BaseType)
            {
                if (IsPlugin(@base))
                    continue;
                foreach (MethodDesc declaration in @base.GetAllVirtualMethods())
                {
                    if (declaration.IsNewSlot && !declaration.HasInstantiation && !declaration.Signature.IsStatic)
                        TryRoot(() => Add(declaration, type.FindVirtualFunctionTargetMethodOnObjectType(declaration)));
                }
            }
            foreach (DefType @interface in type.RuntimeInterfaces)
            {
                if (IsPlugin(@interface) || Erase(@interface) == null)
                    continue;
                foreach (MethodDesc declaration in @interface.GetAllVirtualMethods())
                {
                    if (declaration.HasInstantiation || declaration.Signature.IsStatic)
                        continue;
                    TryRoot(() =>
                    {
                        MethodDesc implementation = type.ResolveInterfaceMethodTarget(declaration);
                        if (implementation != null)
                            implementation = type.FindVirtualFunctionTargetMethodOnObjectType(implementation);
                        else
                            type.ResolveInterfaceMethodToDefaultImplementationOnType(declaration, out implementation);
                        Add(declaration, implementation);
                    });
                }
            }
            foreach ((string shape, int count) in shapes)
                AddStubs(shape, count);
        }

        private void AddDelegate(TypeDesc type)
        {
            if (type.GetMethod("Invoke"u8, null) is not MethodDesc invoke || Erase(type) is not TypeDesc erased)
                return;
            _types.Add(erased);
            _methods.Add(Erase(invoke));
            AddStubs(ShapeOf(invoke.Signature), 1);
        }

        private void AddStubs(string shape, int count) => _stubs[shape] = Math.Max(_stubs.GetValueOrDefault(shape), count);

        /// <summary>
        /// The signature as the code generator sees it: the result (v if there is none), then the parameters. i, l, f
        /// and d are the numbers of WebAssembly. Keep in sync with "StubTable.ShapeOf" of the interpreter.
        /// </summary>
        private string ShapeOf(MethodSignature signature)
        {
            string result = signature.ReturnType.IsVoid ? "v" : LetterOf(signature.ReturnType, out bool isBuffer) is var letter && isBuffer ? "v" + letter : letter;
            foreach (TypeDesc parameter in signature)
                result += LetterOf(parameter, out _);
            return result;
        }

        private string LetterOf(TypeDesc type, out bool isReference)
        {
            string pointer = _context.Target.PointerSize == 4 ? "i" : "l";
            isReference = false;
            if (type.IsValueType && !type.IsPrimitive && !type.IsEnum)
            {
                UseFields(type);
                if (LlvmMethodAbi.GetPrimitiveTypeForTrivialWasmStruct(type) is not TypeDesc scalar)
                {
                    isReference = true;
                    return pointer;
                }
                type = scalar;
            }
            return type.UnderlyingType.Category switch
            {
                TypeFlags.Boolean or TypeFlags.Char or TypeFlags.SByte or TypeFlags.Byte or TypeFlags.Int16 or TypeFlags.UInt16 or
                    TypeFlags.Int32 or TypeFlags.UInt32 => "i",
                TypeFlags.Int64 or TypeFlags.UInt64 => "l",
                TypeFlags.Single => "f",
                TypeFlags.Double => "d",
                _ => pointer,
            };
        }

        // The interpreter has to find out too whether a struct has a single field.
        private void UseFields(TypeDesc type)
        {
            if (type.GetElementSize().AsInt > 8 || Erase(type) is not TypeDesc erased)
                return;
            foreach (FieldDesc field in erased.GetFields())
            {
                if (field.IsStatic)
                    continue;
                _fields.Add(field);
                if (field.FieldType.IsValueType && !field.FieldType.IsPrimitive && !field.FieldType.IsEnum)
                    UseFields(field.FieldType);
            }
        }

        private void RootStubs(IRootingServiceProvider rootProvider, EcmaModule interpreter, string shape, int count)
        {
            // "EntryStub<TIndex, TResult, T1, ...>" and "VoidEntryStub<TIndex, T1, ...>".
            bool isVoid = shape[0] == 'v';
            int arity = isVoid ? shape.Length : shape.Length + 1;
            MetadataType definition = (MetadataType)interpreter.GetType("NativeAot.Interpreter"u8, Encoding.UTF8.GetBytes((isVoid ? "VoidEntryStub`" : "EntryStub`") + arity), NotFoundBehavior.ReturnNull);
            if (definition == null)
                return; // Too many parameters. The plugin gets an exception that says so.

            MetadataType next = interpreter.GetType("NativeAot.Interpreter"u8, "NextStub`1"u8);
            TypeDesc index = interpreter.GetType("NativeAot.Interpreter"u8, "FirstStub"u8);
            for (int i = 0; i < count; i++)
            {
                TypeDesc[] args = new TypeDesc[arity];
                args[0] = index;
                for (int a = 1; a < arity; a++)
                {
                    args[a] = _context.GetWellKnownType(shape[isVoid ? a : a - 1] switch
                    {
                        'i' => WellKnownType.Int32,
                        'l' => WellKnownType.Int64,
                        'f' => WellKnownType.Single,
                        _ => WellKnownType.Double,
                    });
                }
                MetadataType stub = definition.MakeInstantiatedType(args);
                rootProvider.AddReflectionRoot(stub, Reason);
                RootingHelpers.RootMethod(rootProvider, stub.GetKnownMethod("GetAddress"u8, null), Reason);
                index = next.MakeInstantiatedType(index);
            }
        }

        // ---- The app ---------------------------------------------------------------------------------------------

        /// <summary>Keeps the public API of an assembly, for plugins that do not exist yet.</summary>
        private void AddApi(EcmaModule module)
        {
            Dictionary<string, int> shapes = new(StringComparer.Ordinal);
            foreach (MetadataType definition in module.GetAllTypes())
            {
                if (!IsVisible((EcmaType)definition))
                    continue;
                TryRoot(() =>
                {
                    _types.Add(definition);
                    TypeDesc type = Close(definition);
                    _types.Add(type);
                    if (type.IsDelegate)
                        AddDelegate(type);

                    bool isOpen = !definition.IsSealed && !type.IsValueType;
                    if (isOpen)
                    {
                        for (TypeDesc @base = definition; @base != null; @base = @base.BaseType)
                            _openTypes.Add(@base.GetTypeDefinition());
                        foreach (DefType @interface in type.RuntimeInterfaces)
                            _openTypes.Add(@interface.GetTypeDefinition());
                    }

                    foreach (MethodDesc method in type.GetMethods())
                    {
                        if (!IsVisible(method))
                            continue;
                        TryRoot(() =>
                        {
                            _methods.Add(method.HasInstantiation ? method.MakeInstantiatedMethod(Arguments(method.Instantiation)) : method);
                            foreach (TypeDesc parameter in method.Signature)
                            {
                                if (parameter.IsDelegate && !parameter.ContainsSignatureVariables())
                                    AddDelegate(parameter);
                            }
                        });
                    }
                    foreach (FieldDesc field in type.GetFields())
                    {
                        if (((EcmaField)field.GetTypicalFieldDefinition()).Attributes is var attributes &&
                            (attributes & System.Reflection.FieldAttributes.FieldAccessMask) is System.Reflection.FieldAttributes.Public or
                                System.Reflection.FieldAttributes.Family or System.Reflection.FieldAttributes.FamORAssem)
                            _fields.Add(field);
                    }

                    if (!isOpen)
                        return;
                    HashSet<MethodDesc> declarations = new();
                    for (TypeDesc @base = type; @base != null; @base = @base.BaseType)
                        declarations.UnionWith(@base.GetAllVirtualMethods());
                    foreach (DefType @interface in type.RuntimeInterfaces)
                        declarations.UnionWith(@interface.GetAllVirtualMethods());
                    foreach (MethodDesc method in declarations)
                    {
                        if (method.HasInstantiation || method.Signature.IsStatic || (method.IsFinal && !method.OwningType.IsInterface) || !method.IsNewSlot)
                            continue;
                        if (method.Name != "Finalize"u8)
                            _methods.Add(method);
                        string shape = ShapeOf(method.Signature);
                        shapes[shape] = shapes.GetValueOrDefault(shape) + 1;
                    }
                });
            }
            foreach ((string shape, int count) in shapes)
                AddStubs(shape, Math.Min(count, MaxApiStubs));
        }

        private static bool IsVisible(EcmaType type)
        {
            for (; type != null; type = (EcmaType)type.ContainingType)
            {
                if ((type.Attributes & System.Reflection.TypeAttributes.VisibilityMask) is not (System.Reflection.TypeAttributes.Public or
                    System.Reflection.TypeAttributes.NestedPublic or System.Reflection.TypeAttributes.NestedFamily or System.Reflection.TypeAttributes.NestedFamORAssem))
                    return false;
            }
            return true;
        }

        private static bool IsVisible(MethodDesc method) =>
            (((EcmaMethod)method.GetTypicalMethodDefinition()).Attributes & System.Reflection.MethodAttributes.MemberAccessMask) is
                System.Reflection.MethodAttributes.Public or System.Reflection.MethodAttributes.Family or System.Reflection.MethodAttributes.FamORAssem;

        /// <summary>Finds the types of the delegates in calls of "LoadedAssembly.CreateDelegate&lt;T&gt;".</summary>
        private void FindDelegates(EcmaModule module)
        {
            System.Reflection.Metadata.MetadataReader reader = module.MetadataReader;
            for (int row = 1; row <= System.Reflection.Metadata.Ecma335.MetadataReaderExtensions.GetTableRowCount(reader, System.Reflection.Metadata.Ecma335.TableIndex.MethodSpec); row++)
            {
                var handle = System.Reflection.Metadata.Ecma335.MetadataTokens.MethodSpecificationHandle(row);
                if (reader.GetMethodSpecification(handle).Method.Kind != System.Reflection.Metadata.HandleKind.MemberReference)
                    continue;
                TryRoot(() =>
                {
                    if (module.GetObject(handle) is MethodDesc { Name: var name } method && name == "CreateDelegate"u8 &&
                        method.OwningType is MetadataType owner && owner.Name == "LoadedAssembly"u8 && owner.Namespace == "NativeAot.Interpreter"u8 &&
                        !method.Instantiation[0].ContainsSignatureVariables())
                        AddDelegate(method.Instantiation[0]);
                });
            }
        }

        /// <summary>The results of the whole program analysis, without the conclusions that a plugin could make wrong.</summary>
        private sealed class PluginDevirtualizationManager : DevirtualizationManager
        {
            private readonly DevirtualizationManager _inner;
            private readonly PluginRootProvider _plugins;

            public PluginDevirtualizationManager(DevirtualizationManager inner, PluginRootProvider plugins)
            {
                _inner = inner;
                _plugins = plugins;
            }

            public override bool IsEffectivelySealed(TypeDesc type) =>
                _plugins.IsOpen(type) ? base.IsEffectivelySealed(type) : _inner.IsEffectivelySealed(type);

            public override bool IsEffectivelySealed(MethodDesc method) =>
                _plugins.IsOpen(method.OwningType) ? base.IsEffectivelySealed(method) : _inner.IsEffectivelySealed(method);

            protected override MethodDesc ResolveVirtualMethod(MethodDesc declMethod, DefType implType, out Internal.JitInterface.CORINFO_DEVIRTUALIZATION_DETAIL devirtualizationDetail) =>
                _inner.ResolveVirtualMethod(declMethod, implType, out devirtualizationDetail);

            public override TypeDesc[] GetImplementingClasses(TypeDesc type) => _plugins.IsOpen(type) ? null : _inner.GetImplementingClasses(type);

            public override bool IsGenericDefinitionMethodTableReflectionVisible(TypeDesc type) => _inner.IsGenericDefinitionMethodTableReflectionVisible(type);
            public override bool CanReferenceConstructedMethodTable(TypeDesc type) => _inner.CanReferenceConstructedMethodTable(type);
            public override bool CanReferenceMetadataMethodTable(TypeDesc type) => _inner.CanReferenceMetadataMethodTable(type);
            public override bool CanReferenceConstructedTypeOrCanonicalFormOfType(TypeDesc type) => _inner.CanReferenceConstructedTypeOrCanonicalFormOfType(type);
            public override bool CanHaveDynamicInterfaceImplementations(TypeDesc type) => _inner.CanHaveDynamicInterfaceImplementations(type);
        }
    }
}
