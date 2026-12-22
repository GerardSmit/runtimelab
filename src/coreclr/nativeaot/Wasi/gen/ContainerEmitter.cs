// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security;
using ILCompiler.Wit;

#nullable enable

namespace ILCompiler.WitGenerator
{
    /// <summary>Writes the C# code for the imports or exports of one interface or world.</summary>
    internal sealed class ContainerEmitter
    {
        private const string Runtime = "global::System.Runtime.InteropServices.Wasi.";
        private const string Import = "[global::System.Runtime.InteropServices.WasmImportLinkage, global::System.Runtime.InteropServices.DllImport";

        private readonly WorldContext _context;
        private readonly Container _container;
        private readonly string _accessibility;
        private string? _implementation;
        private readonly CodeWriter _interop = new CodeWriter(2);
        private readonly NameScope _interopNames;
        // The streams and futures of the functions, by their type.
        private readonly List<(string Key, string ClassName, AbiType Type, string Function, int Index)> _channels = new List<(string, string, AbiType, string, int)>();
        // Whether the call can end without that the other side takes what it gets.
        private bool _givesBack;
        // The size of the largest result that an export returns in memory.
        private int _returnAreaSize;
        // The resource whose handle a constructor reads.
        private WitTypeDefinition? _constructed;

        /// <param name="context">The world.</param>
        /// <param name="container">What to write.</param>
        /// <param name="isPublic">Whether the types are public.</param>
        public ContainerEmitter(WorldContext context, Container container, bool isPublic)
        {
            _context = context;
            _container = container;
            _accessibility = isPublic ? "public" : "internal";
            _interopNames = new NameScope(container.InteropName, "ReturnArea");
            foreach (WitTypeDefinition type in container.Types)
            {
                type.Functions.ForEach(function => AddChannels(function, type));
            }
            container.Functions.ForEach(function => AddChannels(function, null));
        }

        public Container Container => _container;

        private bool IsExport => _container.IsExport;

        /// <summary>Returns the functions that the generator does not support, which it leaves out.</summary>
        public static IEnumerable<WitFunction> GetUnsupportedFunctions(Container container) => GetFunctions(container).Where(function => !IsSupported(function));

        /// <summary>Returns the functions that need WASI preview 3.</summary>
        public static IEnumerable<WitFunction> GetAsyncFunctions(Container container) => GetFunctions(container).Where(function => function.IsAsync || HasChannels(function));

        /// <summary>
        /// Returns the exports that are not async, but return a stream or future. Only an async export can go on after it returned.
        /// </summary>
        public static IEnumerable<WitFunction> GetFunctionsWithUnfinishedResults(Container container) => container.IsExport
            ? GetFunctions(container).Where(function => !function.IsAsync && function.Result is not null && IsSupported(function) && AbiType.Create(function.Result).HasChannels)
            : Enumerable.Empty<WitFunction>();

        private static IEnumerable<WitFunction> GetFunctions(Container container) => container.Types.SelectMany(type => type.Functions).Concat(container.Functions);

        private static IEnumerable<AbiType> GetTypes(WitFunction function)
        {
            IEnumerable<AbiType> parameters = function.Parameters.Select(parameter => AbiType.Create(parameter.Type!));
            return function.Result is null ? parameters : parameters.Append(AbiType.Create(function.Result));
        }

        private static bool HasChannels(WitFunction function) => GetTypes(function).Any(type => type.HasChannels);

        // The functions of the component model for a stream or future have the name of a function with it in its type, but
        // work for all that have the same element.
        private void AddChannels(WitFunction function, WitTypeDefinition? resource)
        {
            if (!IsSupported(function))
            {
                return;
            }
            int index = 0;
            foreach (AbiType type in GetTypes(function).SelectMany(type => type.GetChannels()))
            {
                string key = GetChannelKey(type);
                if (!_channels.Exists(channel => channel.Key == key))
                {
                    _channels.Add((key, _interopNames.Add($"{type.Kind}{_channels.Count + 1}"), type, GetAbiName(function, resource), index));
                }
                index++;
            }
        }

        private string GetChannelKey(AbiType type) => type.Kind + " " + (type.Elements[0] is AbiType element ? GetTypeName(element) : "");

        private string? FindChannel(string key)
        {
            int index = _channels.FindIndex(channel => channel.Key == key);
            return index < 0 ? null : $"{_container.FullInteropName}.{_channels[index].ClassName}.Instance";
        }

        // A type with a stream can be in an interface that has no function with it.
        private string GetChannel(AbiType type) => FindChannel(GetChannelKey(type)) ?? _context.Emitters.Select(emitter => emitter.FindChannel(GetChannelKey(type))).First(channel => channel is not null)!;

        private static bool IsSupported(WitFunction function) => function.Parameters.All(parameter => AbiType.Create(parameter.Type!).IsSupported)
            && (function.Result is null || AbiType.Create(function.Result).IsSupported);

        /// <param name="implementation">The class of the application that implements an exported interface.</param>
        public string Emit(string? implementation)
        {
            _implementation = implementation;
            CodeWriter writer = new CodeWriter();
            writer.Line("// <auto-generated/>");
            writer.Line("#nullable enable");
            writer.Line("#pragma warning disable");
            writer.Line();
            writer.Open($"namespace {_container.Namespace}");
            if (_container.Parent is not null)
            {
                writer.Open($"{_accessibility} {(IsExport ? "partial interface" : "static partial class")} {_container.Parent.Name}");
            }
            EmitDocumentation(writer, _container.Source.Documentation);
            // A world is partial for its inline interfaces.
            string partial = _container.IsWorld ? "partial " : "";
            writer.Open($"{_accessibility} {(IsExport ? $"{partial}interface" : $"static {partial}class")} {_container.Name}");
            bool isFirst = true;
            void Separate()
            {
                if (!isFirst)
                {
                    writer.Line();
                }
                isFirst = false;
            }

            foreach (WitTypeDefinition type in _container.Types)
            {
                if (type.Kind is WitDefinitionKind.Record or WitDefinitionKind.Variant
                    && !type.Members.All(member => member.Type is null || CanConvert(AbiType.Create(member.Type))))
                {
                    continue;
                }
                Separate();
                EmitDocumentation(writer, type.Documentation);
                switch (type.Kind)
                {
                    case WitDefinitionKind.Record:
                        EmitRecord(writer, type);
                        break;
                    case WitDefinitionKind.Variant:
                        EmitVariant(writer, type);
                        break;
                    case WitDefinitionKind.Enum:
                    case WitDefinitionKind.Flags:
                        EmitEnum(writer, type);
                        break;
                    case WitDefinitionKind.Resource when IsExport:
                        EmitExportedResource(writer, type);
                        break;
                    case WitDefinitionKind.Resource:
                        EmitImportedResource(writer, type);
                        break;
                }
            }

            if (IsExport)
            {
                foreach (WitTypeDefinition type in _container.Types)
                {
                    foreach (WitFunction function in type.Functions.Where(IsSupported))
                    {
                        if (function.Kind == WitFunctionKind.Method)
                        {
                            continue;
                        }
                        // An interface can only require these from the class that implements it.
                        string resource = _container.TypeNames[type];
                        string name = _container.Names.Add(NameScope.GetStaticName(function, resource));
                        Separate();
                        EmitDocumentation(writer, function.Documentation);
                        EmitExportDeclaration(writer, function, type, name, "static abstract");
                    }
                }
            }
            foreach (WitFunction function in _container.Functions.Where(IsSupported))
            {
                Separate();
                EmitDocumentation(writer, function.Documentation);
                string name = _container.Names.Add(NameScope.GetMethodName(function, _container.Name));
                if (IsExport)
                {
                    EmitExportDeclaration(writer, function, null, name, "static abstract");
                }
                else
                {
                    EmitImport(writer, function, null, name);
                }
            }
            writer.Close();
            if (_container.Parent is not null)
            {
                writer.Close();
            }

            EmitChannels();
            if (_interop.Length != 0)
            {
                writer.Line();
                writer.Open($"internal static unsafe class {_container.InteropName}");
                if (_returnAreaSize != 0)
                {
                    writer.Line("// The results of exports. The caller reads one before it can call another export.");
                    writer.Line("private static ReturnArea s_returnArea;");
                    writer.Line();
                    writer.Open("private struct ReturnArea");
                    writer.Line("// The memory that the result refers to, see WitScope.ReturnResult. This also aligns the result.");
                    writer.Line("public long Memory;");
                    writer.Line($"public fixed byte Result[{_returnAreaSize}];");
                    writer.Close();
                    writer.Line();
                }
                writer.Append(_interop.ToString().TrimEnd('\n') + "\n");
                writer.Close();
            }
            writer.Close();
            return writer.ToString();
        }

        // A type with a stream that no function uses has no functions to work on the stream.
        private bool CanConvert(AbiType type) => type.IsSupported
            && type.GetChannels().All(channel => _context.Emitters.Any(emitter => emitter.FindChannel(GetChannelKey(channel)) is not null));

        private static void EmitDocumentation(CodeWriter writer, string? documentation)
        {
            if (string.IsNullOrWhiteSpace(documentation))
            {
                return;
            }
            writer.Line("/// <summary>");
            foreach (string line in documentation!.Split('\n'))
            {
                writer.Line(("/// " + SecurityElement.Escape(line.TrimEnd('\r'))).TrimEnd());
            }
            writer.Line("/// </summary>");
        }

        private string GetTypeName(AbiType type)
        {
            switch (type.Kind)
            {
                case AbiKind.Bool: return "bool";
                case AbiKind.S8: return "sbyte";
                case AbiKind.U8: return "byte";
                case AbiKind.S16: return "short";
                case AbiKind.U16: return "ushort";
                case AbiKind.S32: return "int";
                case AbiKind.U32: return "uint";
                case AbiKind.S64: return "long";
                case AbiKind.U64: return "ulong";
                case AbiKind.F32: return "float";
                case AbiKind.F64: return "double";
                case AbiKind.Char: return "global::System.Text.Rune";
                case AbiKind.String: return "string";
                case AbiKind.List: return GetTypeName(type.Elements[0]!) + "[]";
                case AbiKind.Option:
                    string element = GetTypeName(type.Elements[1]!);
                    return IsNestedOption(type) ? $"{Runtime}WitOption<{element}>" : element + "?";
                case AbiKind.Result:
                    return $"{Runtime}WitResult<{GetTypeNameOrUnit(type.Elements[0])}, {GetTypeNameOrUnit(type.Elements[1])}>";
                case AbiKind.Stream:
                    return type.Elements[0]?.Kind == AbiKind.U8
                        ? "global::System.IO.Stream"
                        : $"global::System.Collections.Generic.IAsyncEnumerable<{GetTypeNameOrUnit(type.Elements[0])}>";
                case AbiKind.Future:
                    return GetTaskName(GetResult(type.Elements[0]).Value);
                case AbiKind.Tuple:
                    return type.Elements.Length == 1
                        ? $"global::System.ValueTuple<{GetTypeName(type.Elements[0]!)}>"
                        : $"({string.Join(", ", type.Elements.Select(item => GetTypeName(item!)))})";
                default:
                    return _context.GetTypeName(type.Definition!, IsExport);
            }
        }

        private string GetTaskName(AbiType? value) => "global::System.Threading.Tasks.Task" + (value is null ? "" : $"<{GetTypeName(value)}>");

        private string GetTypeNameOrUnit(AbiType? type) => type is null ? "global::System.ValueTuple" : GetTypeName(type);

        private static bool IsNestedOption(AbiType option) => option.Elements[1]!.Kind == AbiKind.Option;

        private static bool IsReferenceType(AbiType type) => type.Kind is AbiKind.String or AbiKind.List or AbiKind.Own or AbiKind.Borrow or AbiKind.Stream or AbiKind.Future;

        // The type of a member of a definition.
        private static string GetPayloadProperty(WitTypeDefinition variant, int index) => "As" + GetCaseNames(variant)[index];

        private static string[] GetMemberNames(WitTypeDefinition type, params string[] reserved)
        {
            NameScope names = new NameScope(reserved);
            return type.Members.Select(member => names.Add(NameScope.ToPascalCase(member.Name))).ToArray();
        }

        private static string[] GetCaseNames(WitTypeDefinition variant)
        {
            string name = NameScope.ToPascalCase(variant.Name);
            return GetMemberNames(variant, name, name + "Variant", "Tag", "Case", "CaseTag").ToArray();
        }

        // The enum with the cases of a variant.
        private static string GetCaseEnum(string variant) => variant == "Case" ? "CaseTag" : "Case";

        private string[] GetFieldNames(WitTypeDefinition record)
        {
            string name = _context.GetContainer(record, IsExport).TypeNames[record];
            return GetMemberNames(record, name);
        }

        private void EmitRecord(CodeWriter writer, WitTypeDefinition type)
        {
            string name = _container.TypeNames[type];
            string[] fields = GetFieldNames(type);
            AbiType abi = AbiType.Create(new WitType(WitTypeKind.Named, type.Span) { Definition = type });
            string parameters = string.Join(", ", type.Members.Select((member, i) => $"{GetTypeName(abi.Elements[i]!)} {NameScope.ToCamelCase(member.Name)}"));
            writer.Open($"public readonly struct {name}({parameters})");
            for (int i = 0; i < fields.Length; i++)
            {
                EmitDocumentation(writer, type.Members[i].Documentation);
                writer.Line($"public {GetTypeName(abi.Elements[i]!)} {fields[i]} {{ get; init; }} = {NameScope.ToCamelCase(type.Members[i].Name)};");
            }
            writer.Close();

            string fullName = _container.FullName + "." + name;
            _interop.Open($"internal static void Lower{name}(in {fullName} value, nint target, ref {Runtime}WitScope scope_)");
            for (int i = 0; i < fields.Length; i++)
            {
                LowerToMemory(_interop, abi.Elements[i]!, "value." + fields[i], GetAddress("target", abi.Offsets[i]));
            }
            _interop.Close();
            _interop.Line();
            _interop.Open($"internal static {fullName} Lift{name}(nint source, ref {Runtime}WitScope scope_)");
            string[] values = fields.Select((_, i) => LiftFromMemory(_interop, abi.Elements[i]!, GetAddress("source", abi.Offsets[i]), isEvaluated: true)).ToArray();
            _interop.Line($"return new {fullName}({string.Join(", ", values)});");
            _interop.Close();
            _interop.Line();
        }

        private void EmitVariant(CodeWriter writer, WitTypeDefinition type)
        {
            string name = _container.TypeNames[type];
            string[] cases = GetCaseNames(type);
            string caseEnum = GetCaseEnum(name);
            AbiType abi = AbiType.Create(new WitType(WitTypeKind.Named, type.Span) { Definition = type });
            bool hasPayload = abi.Elements.Any(element => element is not null);
            writer.Open($"public readonly struct {name}");
            if (hasPayload)
            {
                writer.Line("private readonly object? _value;");
                writer.Line();
            }
            writer.Open(hasPayload ? $"internal {name}({caseEnum} tag, object? value = null)" : $"internal {name}({caseEnum} tag)");
            writer.Line("Tag = tag;");
            if (hasPayload)
            {
                writer.Line("_value = value;");
            }
            writer.Close();
            writer.Line();
            writer.Line("/// <summary>The case that the value has.</summary>");
            writer.Line($"public {caseEnum} Tag {{ get; }}");
            for (int i = 0; i < cases.Length; i++)
            {
                writer.Line();
                EmitDocumentation(writer, type.Members[i].Documentation);
                if (abi.Elements[i] is AbiType payload)
                {
                    string payloadType = GetTypeName(payload);
                    writer.Line($"public static {name} {cases[i]}({payloadType} value) => new {name}({caseEnum}.{cases[i]}, value);");
                    writer.Line();
                    writer.Line($"/// <summary>The value of the case <see cref=\"{caseEnum}.{cases[i]}\"/>.</summary>");
                    writer.Line($"public {payloadType} As{cases[i]} => Tag == {caseEnum}.{cases[i]} ? ({payloadType})_value! : throw {Runtime}WitScope.InvalidCase();");
                }
                else
                {
                    writer.Line($"public static {name} {cases[i]} => new {name}({caseEnum}.{cases[i]});");
                }
            }
            writer.Line();
            writer.Line("public override string ToString() => Tag.ToString();");
            writer.Line();
            writer.Open($"public enum {caseEnum} : {GetUnsigned(abi.DiscriminantSize)}");
            foreach (string item in cases)
            {
                writer.Line(item + ",");
            }
            writer.Close();
            writer.Close();

            string fullName = _container.FullName + "." + name;
            _interop.Open($"internal static void Lower{name}(in {fullName} value, nint target, ref {Runtime}WitScope scope_)");
            LowerCasesToMemory(_interop, abi, "value", "target");
            _interop.Close();
            _interop.Line();
            _interop.Open($"internal static {fullName} Lift{name}(nint source, ref {Runtime}WitScope scope_)");
            _interop.Line($"return {LiftCasesFromMemory(_interop, abi, "source")};");
            _interop.Close();
            _interop.Line();
        }

        private static string GetUnsigned(int size) => size switch { 1 => "byte", 2 => "ushort", _ => "uint" };

        private void EmitEnum(CodeWriter writer, WitTypeDefinition type)
        {
            string name = _container.TypeNames[type];
            string[] members = GetMemberNames(type);
            AbiType abi = AbiType.Create(new WitType(WitTypeKind.Named, type.Span) { Definition = type });
            if (type.Kind == WitDefinitionKind.Flags)
            {
                writer.Line("[global::System.Flags]");
            }
            writer.Open($"public enum {name} : {GetUnsigned(abi.Size)}");
            for (int i = 0; i < members.Length; i++)
            {
                EmitDocumentation(writer, type.Members[i].Documentation);
                writer.Line(type.Kind == WitDefinitionKind.Flags ? $"{members[i]} = 0x{1u << i:x}," : $"{members[i]},");
            }
            writer.Close();
        }

        private void EmitImportedResource(CodeWriter writer, WitTypeDefinition type)
        {
            string name = _container.TypeNames[type];
            NameScope names = new NameScope(name, "Handle", "TakeHandle", "SetHandle", "DropHandle", "Dispose", "IsDisposed", "SetOrigins");
            string drop = EmitImportDeclaration($"[resource-drop]{type.Name}", name + "Drop", "i", "");
            writer.Open($"public sealed class {name} : {Runtime}WitResource");
            writer.Open($"internal {name}({Runtime}WitHandle handle) : base(handle)");
            writer.Close();
            foreach (WitFunction function in type.Functions.Where(IsSupported))
            {
                writer.Line();
                EmitDocumentation(writer, function.Documentation);
                EmitImport(writer, function, type, function.Kind == WitFunctionKind.Constructor
                    ? name
                    : names.Add(NameScope.GetMethodName(function, name)));
            }
            writer.Line();
            writer.Line($"protected override void DropHandle(int handle) => {drop}(handle);");
            writer.Close();
        }

        private void EmitExportedResource(CodeWriter writer, WitTypeDefinition type)
        {
            string name = _container.TypeNames[type];
            string module = "[export]" + (_container.ModuleName.Length == 0 ? "$root" : _container.ModuleName);
            string drop = EmitImportDeclaration($"[resource-drop]{type.Name}", name + "Drop", "i", "", module);
            string create = EmitImportDeclaration($"[resource-new]{type.Name}", name + "New", "i", "i", module);
            EmitImportDeclaration($"[resource-rep]{type.Name}", GetRepresentationFunction(name), "i", "i", module);
            NameScope names = new NameScope(name, "NewHandle", "TakeHandle", "DropHandle", "Dispose", "FromHandle", "FromRepresentation", "Destroy");
            writer.Open($"public abstract class {name} : {Runtime}WitExportedResource");
            foreach (WitFunction function in type.Functions.Where(function => function.Kind == WitFunctionKind.Method && IsSupported(function)))
            {
                EmitDocumentation(writer, function.Documentation);
                EmitExportDeclaration(writer, function, type, names.Add(NameScope.GetMethodName(function, name)), "abstract");
                writer.Line();
            }
            writer.Line($"protected sealed override int NewHandle(int representation) => {create}(representation);");
            writer.Line();
            writer.Line($"protected sealed override void DropHandle(int handle) => {drop}(handle);");
            writer.Close();

            if (_implementation is not null)
            {
                _interop.Line(GetExportAttribute($"{_container.ModuleName}#[dtor]{type.Name}"));
                _interop.Line($"internal static void {_interopNames.Add(name + "Destroy")}(int representation) => {Runtime}WitExportedResource.Destroy(representation);");
                _interop.Line();
            }
        }

        private static string GetRepresentationFunction(string resource) => resource + "Representation";

        private static string GetExportAttribute(string name) =>
            $"[global::System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = \"{name}\")]";

        private static string GetFlatType(char type) => type switch { 'i' => "int", 'l' => "long", 'f' => "float", _ => "double" };

        // Declares an import, and returns the full name of its method.
        private string EmitImportDeclaration(string name, string methodName, string parameters, string result, string? module = null)
        {
            methodName = _interopNames.Add(methodName);
            _interop.Line($"{Import}(\"{module ?? _container.ModuleName}\", EntryPoint = \"{name}\")]");
            string list = string.Join(", ", parameters.Select((type, i) => $"{GetFlatType(type)} p{i}"));
            _interop.Line($"internal static extern {(result.Length == 0 ? "void" : GetFlatType(result[0]))} {methodName}({list});");
            _interop.Line();
            return _container.FullInteropName + "." + methodName;
        }

        private static string GetAbiName(WitFunction function, WitTypeDefinition? resource) => function.Kind switch
        {
            WitFunctionKind.Constructor => $"[constructor]{resource!.Name}",
            WitFunctionKind.Method => $"[method]{resource!.Name}.{function.Name}",
            WitFunctionKind.Static => $"[static]{resource!.Name}.{function.Name}",
            _ => function.Name,
        };

        // The type that the function returns, or null, and the one of the error that it throws.
        private static (AbiType? Value, bool IsResult, AbiType? Error) GetResult(AbiType? result) =>
            result is { Kind: AbiKind.Result } ? (result.Elements[0], true, result.Elements[1]) : (result, false, null);

        private static AbiType? GetResultType(WitFunction function, WitTypeDefinition? resource) =>
            function.Result is not null ? AbiType.Create(function.Result)
                : function.Kind == WitFunctionKind.Constructor ? AbiType.CreateHandle(resource!, isOwned: true) : null;

        private string GetParameterList(WitFunction function, string tokenDefault = "")
        {
            IEnumerable<string> parameters = function.Parameters.Select(parameter => $"{GetTypeName(AbiType.Create(parameter.Type!))} {NameScope.ToCamelCase(parameter.Name)}");
            return string.Join(", ", function.IsAsync ? parameters.Append($"global::System.Threading.CancellationToken {GetTokenName(function)}{tokenDefault}") : parameters);
        }

        private void EmitImport(CodeWriter writer, WitFunction function, WitTypeDefinition? resource, string name)
        {
            AbiType? result = GetResultType(function, resource);
            (AbiType? value, bool isResult, AbiType? error) = GetResult(result);
            bool isConstructor = function.Kind == WitFunctionKind.Constructor;
            _givesBack = function.IsAsync;
            List<(string Name, AbiType Type)> parameters = function.Parameters.Select(parameter => (NameScope.ToCamelCase(parameter.Name), AbiType.Create(parameter.Type!))).ToList();
            string isStatic = function.Kind is WitFunctionKind.Freestanding or WitFunctionKind.Static ? "static " : "";
            string token = GetTokenName(function);
            string returnType = isConstructor ? "" : (function.IsAsync ? GetTaskName(value) : value is null ? "void" : GetTypeName(value)) + " ";
            writer.Open($"public {isStatic}unsafe {returnType}{name}({GetParameterList(function, " = default")})");
            if (function.Kind == WitFunctionKind.Method)
            {
                parameters.Insert(0, ("this", AbiType.CreateHandle(resource!, isOwned: false)));
            }

            CodeWriter body = new CodeWriter(writer.Indent);
            bool isIndirect = parameters.Sum(parameter => parameter.Type.Flat.Length) > (function.IsAsync ? AbiType.MaxFlatAsyncParameters : AbiType.MaxFlatParameters);
            List<string> arguments = new List<string>();
            string flatParameters = "";
            bool isPinned = false;
            if (isIndirect)
            {
                flatParameters = "i";
                (int[] offsets, int size, int alignment) = GetLayout(parameters.Select(parameter => parameter.Type));
                string area = body.NewVariable("parameters");
                body.Line($"nint {area} = scope_.Allocate({size}, {alignment});");
                for (int i = 0; i < parameters.Count; i++)
                {
                    LowerToMemory(body, parameters[i].Type, parameters[i].Name, GetAddress(area, offsets[i]));
                }
                arguments.Add($"(int){area}");
            }
            else
            {
                // An array of numbers stays where it is.
                Dictionary<int, string> pinned = new Dictionary<int, string>();
                for (int i = 0; i < parameters.Count; i++)
                {
                    // The memory of an async call has to stay in place after this method returned.
                    if (!function.IsAsync && parameters[i].Type is { Kind: AbiKind.List } list && list.Elements[0]!.IsNumber)
                    {
                        pinned[i] = body.NewVariable("pointer");
                        writer.Line($"fixed ({GetTypeName(list.Elements[0]!)}* {pinned[i]} = {parameters[i].Name})");
                    }
                }
                isPinned = pinned.Count != 0;
                if (isPinned)
                {
                    writer.Open();
                    CodeWriter indented = new CodeWriter(writer.Indent);
                    // Keeps the numbers of the variables apart from the ones of the pointers.
                    pinned.Keys.ToList().ForEach(_ => indented.NewVariable(""));
                    body = indented;
                }
                for (int i = 0; i < parameters.Count; i++)
                {
                    flatParameters += parameters[i].Type.Flat;
                    if (pinned.TryGetValue(i, out string? pointer))
                    {
                        arguments.Add($"(int){pointer}");
                        arguments.Add($"{parameters[i].Name}.Length");
                    }
                    else
                    {
                        arguments.AddRange(LowerToFlat(body, parameters[i].Type, parameters[i].Name));
                    }
                }
            }

            string methodName = (resource is null ? "" : _container.TypeNames[resource]) + (isConstructor ? "Create" : name);
            if (function.IsAsync)
            {
                EmitAsyncCall(body, parameters, arguments, result, EmitImportDeclaration(
                    "[async-lower]" + GetAbiName(function, resource), methodName, result is null ? flatParameters : flatParameters + "i", "i"), token);
                writer.Line($"{Runtime}WitCall call_ = new {Runtime}WitCall();");
                if (body.ToString().Contains("scope_"))
                {
                    writer.Line($"ref {Runtime}WitScope scope_ = ref call_.Scope;");
                }
                writer.Append(body.ToString());
                writer.Close();
                _givesBack = false;
                return;
            }

            string flatResult = result?.Flat ?? "";
            string? resultArea = null;
            if (flatResult.Length > AbiType.MaxFlatResults)
            {
                flatResult = "";
                flatParameters += "i";
                string buffer = body.NewVariable("buffer");
                resultArea = body.NewVariable("result");
                body.Line($"long* {buffer} = stackalloc long[{AbiType.Align(result!.Size, 8) / 8}];");
                body.Line($"nint {resultArea} = (nint){buffer};");
                arguments.Add($"(int){resultArea}");
            }

            string method = EmitImportDeclaration(GetAbiName(function, resource), methodName, flatParameters, flatResult);
            string call = $"{method}({string.Join(", ", arguments)})";
            string? flat = null;
            if (flatResult.Length != 0)
            {
                flat = body.NewVariable("result");
                body.Line($"{GetFlatType(flatResult[0])} {flat} = {call};");
            }
            else
            {
                body.Line(call + ";");
            }
            // A finalizer must not drop a handle during the call.
            foreach ((string parameter, AbiType type) in parameters)
            {
                if (type.Contains(item => item.Kind == AbiKind.Borrow))
                {
                    body.Line($"global::System.GC.KeepAlive({parameter});");
                }
            }
            bool usesScope = body.ToString().Contains("scope_");
            if (usesScope)
            {
                body.Line("scope_.Free();");
            }
            if (parameters.Any(parameter => parameter.Type.HasChannels))
            {
                body.Line("scope_.RunCopies();");
            }
            if (!isConstructor)
            {
                EmitOrigins(body, parameters, result);
            }

            if (result is not null)
            {
                _constructed = isConstructor ? resource : null;
                string? lifted = resultArea is null
                    ? LiftResult(body, result, flat!, isInMemory: false)
                    : LiftResult(body, result, resultArea, isInMemory: true);
                if (lifted is not null)
                {
                    body.Line(isConstructor ? $"SetHandle({lifted});" : $"return {lifted};");
                }
                _constructed = null;
            }

            if (body.ToString().Contains("scope_"))
            {
                writer.Line($"{Runtime}WitScope scope_ = default;");
            }
            writer.Append(body.ToString());
            if (isPinned)
            {
                writer.Close();
            }
            writer.Close();
        }

        // Makes the returned resources depend on the borrowed ones.
        private static void EmitOrigins(CodeWriter body, List<(string Name, AbiType Type)> parameters, AbiType? result)
        {
            if (result is null || !result.Contains(item => item.Kind == AbiKind.Own))
            {
                return;
            }
            foreach ((string parameter, AbiType type) in parameters)
            {
                if (type.Kind == AbiKind.Borrow)
                {
                    body.Line($"scope_.AddOrigin({parameter});");
                }
            }
        }

        // Writes code that reads what a function or future returned: throws the error of a result, and returns the expression
        // of the value, or null without one.
        private string? LiftResult(CodeWriter body, AbiType result, string source, bool isInMemory)
        {
            (AbiType? value, bool isResult, AbiType? error) = GetResult(result);
            if (isResult)
            {
                body.Open(isInMemory ? $"if ({Pointer("byte", source)} != 0)" : $"if ({source} != 0)");
                string exception = error is null
                    ? $"new {Runtime}WitException()"
                    : $"new {Runtime}WitException<{GetTypeName(error)}>({LiftFromMemory(body, error, AddOffset(source, result.PayloadOffset))})";
                body.Line($"throw {exception};");
                body.Close();
                source = isInMemory ? AddOffset(source, result.PayloadOffset) : source;
            }
            return value is null ? null
                : isInMemory ? LiftFromMemory(body, value, source)
                : LiftFromFlat(body, value, new Queue<string>(new[] { source }));
        }

        private static string GetTokenName(WitFunction function)
        {
            string name = "cancellationToken";
            while (function.Parameters.Exists(parameter => NameScope.ToCamelCase(parameter.Name) == name))
            {
                name += "2";
            }
            return name;
        }

        // The rest of an async import, after its parameters are converted.
        private void EmitAsyncCall(CodeWriter body, List<(string Name, AbiType Type)> parameters, List<string> arguments, AbiType? result, string method, string token)
        {
            string? area = null;
            if (result is not null)
            {
                area = body.NewVariable("result");
                body.Line($"nint {area} = scope_.Allocate({result.Size}, {result.Alignment});");
                arguments.Add($"(int){area}");
            }
            foreach ((string parameter, AbiType type) in parameters)
            {
                // A finalizer must not drop a handle during the call.
                if (type.Contains(item => item.Kind == AbiKind.Borrow))
                {
                    body.Line($"scope_.Keep({parameter});");
                }
            }
            EmitOrigins(body, parameters, result);
            string status = body.NewVariable("status");
            body.Line($"int {status} = {method}({string.Join(", ", arguments)});");
            if (result is null)
            {
                body.Line($"return call_.CompleteAsync({status}, {token});");
                return;
            }

            string typeName = GetTypeNameOrUnit(GetResult(result).Value);
            body.Open($"return call_.CompleteAsync<{typeName}>({status}, {area}, static (nint source, ref {Runtime}WitScope scope_) =>");
            body.Line($"return {LiftResult(body, result, "source", isInMemory: true) ?? "default"};");
            body.Close($"}}, {token});");
        }

        // The classes with the functions for the streams and futures.
        private void EmitChannels()
        {
            string module = (IsExport ? "[export]" : "") + (_container.ModuleName.Length == 0 ? "$root" : _container.ModuleName);
            foreach ((_, string className, AbiType type, string function, int index) in _channels)
            {
                AbiType? element = type.Elements[0];
                bool isStream = type.Kind == AbiKind.Stream;
                bool isBytes = isStream && element?.Kind == AbiKind.U8;
                (AbiType? value, bool isResult, AbiType? error) = isStream ? (element, false, null) : GetResult(element);
                string kind = isStream ? "stream" : "future";
                string valueType = GetTypeNameOrUnit(value);
                _interop.Open($"internal sealed class {className} : {Runtime}WitChannel{(isBytes ? "" : $"<{valueType}>")}");
                _interop.Line($"internal static readonly {className} Instance = new {className}();");
                void EmitFunction(string signature, string call, string import, string returnType, string importParameters)
                {
                    _interop.Line();
                    _interop.Line($"{Import}(\"{module}\", EntryPoint = \"{import.Replace("*", kind)}-{index}]{function}\")]");
                    _interop.Line($"private static extern {returnType} {call.Substring(0, call.IndexOf('('))}({importParameters});");
                    _interop.Line($"public override {returnType} {signature} => {call};");
                }
                EmitFunction("Create()", "CreateCore()", "[*-new", "long", "");
                string count = isStream ? ", count" : "";
                string copyParameters = isStream ? "int handle, int buffer, int count" : "int handle, int buffer";
                EmitFunction("Read(int handle, nint buffer, int count)", $"ReadCore(handle, (int)buffer{count})", "[async-lower][*-read", "int", copyParameters);
                EmitFunction("Write(int handle, nint buffer, int count)", $"WriteCore(handle, (int)buffer{count})", "[async-lower][*-write", "int", copyParameters);
                EmitFunction("CancelRead(int handle)", "CancelReadCore(handle)", "[*-cancel-read", "int", "int handle");
                EmitFunction("CancelWrite(int handle)", "CancelWriteCore(handle)", "[*-cancel-write", "int", "int handle");
                EmitFunction("DropReadable(int handle)", "DropReadableCore(handle)", "[*-drop-readable", "void", "int handle");
                EmitFunction("DropWritable(int handle)", "DropWritableCore(handle)", "[*-drop-writable", "void", "int handle");
                if (!isBytes)
                {
                    _interop.Line();
                    _interop.Line($"public override int Size => {element?.Size ?? 0};");
                    if (isStream && (element is null || element.IsNumber))
                    {
                        _interop.Line("public override bool HasNumbers => true;");
                    }
                    _interop.Line();
                    _interop.Open($"public override {valueType} Lift(nint source)");
                    CodeWriter body = new CodeWriter(_interop.Indent);
                    string? lifted = element is null ? null : isResult ? LiftResult(body, element, "source", isInMemory: true) : LiftFromMemory(body, element, "source");
                    body.Line($"return {lifted ?? "default"};");
                    if (body.ToString().Contains("scope_"))
                    {
                        _interop.Line($"{Runtime}WitScope scope_ = default;");
                    }
                    _interop.Append(body.ToString());
                    _interop.Close();
                    _interop.Line();
                    _interop.Open($"public override void Lower({valueType} value, nint target, ref {Runtime}WitScope scope_)");
                    _givesBack = true;
                    if (isResult)
                    {
                        _interop.Line("*(byte*)target = 0;");
                    }
                    if (value is not null)
                    {
                        LowerToMemory(_interop, value, "value", GetAddress("target", isResult ? element!.PayloadOffset : 0));
                    }
                    _interop.Close();
                    if (isResult)
                    {
                        _interop.Line();
                        _interop.Open($"public override bool TryLowerError(global::System.Exception exception, nint target, ref {Runtime}WitScope scope_)");
                        _interop.Open(error is null ? $"if (exception is not {Runtime}WitException)" : $"if (exception is not {Runtime}WitException<{GetTypeName(error)}> error)");
                        _interop.Line("return false;");
                        _interop.Close();
                        _interop.Line("*(byte*)target = 1;");
                        if (error is not null)
                        {
                            LowerToMemory(_interop, error, "error.Error", GetAddress("target", element!.PayloadOffset));
                        }
                        _interop.Line("return true;");
                        _interop.Close();
                    }
                    _givesBack = false;
                }
                _interop.Close();
                _interop.Line();
            }
        }

        // Writes the member that the application implements, and the export that calls it.
        private void EmitExportDeclaration(CodeWriter writer, WitFunction function, WitTypeDefinition? resource, string name, string modifiers)
        {
            AbiType? result = GetResultType(function, resource);
            (AbiType? value, bool isResult, AbiType? error) = GetResult(result);
            string returnType = function.IsAsync ? GetTaskName(value) : value is null ? "void" : GetTypeName(value);
            writer.Line($"{(resource is not null && function.Kind == WitFunctionKind.Method ? "public " : "")}{modifiers} {returnType} {name}({GetParameterList(function)});");
            if (_implementation is null)
            {
                return;
            }

            List<AbiType> parameters = function.Parameters.Select(parameter => AbiType.Create(parameter.Type!)).ToList();
            if (function.Kind == WitFunctionKind.Method)
            {
                parameters.Insert(0, AbiType.CreateHandle(resource!, isOwned: false));
            }
            string flatParameters = string.Concat(parameters.Select(parameter => parameter.Flat));
            bool isIndirect = flatParameters.Length > AbiType.MaxFlatParameters;
            flatParameters = isIndirect ? "i" : flatParameters;
            string flatResult = result?.Flat ?? "";
            bool returnsArea = flatResult.Length > AbiType.MaxFlatResults;
            flatResult = returnsArea ? "i" : flatResult;
            // Only strings and lists have memory of their own.
            bool ownsMemory = returnsArea && result!.Contains(type => type.Kind is AbiKind.String or AbiKind.List);
            if (returnsArea)
            {
                _returnAreaSize = Math.Max(_returnAreaSize, result!.Size);
            }

            string abiName = (_container.ModuleName.Length == 0 ? "" : _container.ModuleName + "#") + GetAbiName(function, resource);
            string methodName = _interopNames.Add((resource is null || function.Kind != WitFunctionKind.Method ? "" : _container.TypeNames[resource]) + name);
            CodeWriter body = new CodeWriter(_interop.Indent + 1);
            List<string> arguments = new List<string>();
            if (isIndirect)
            {
                (int[] offsets, _, _) = GetLayout(parameters);
                for (int i = 0; i < parameters.Count; i++)
                {
                    arguments.Add(LiftFromMemory(body, parameters[i], GetAddress("p0", offsets[i]), isEvaluated: true));
                }
                body.Line($"{Runtime}WitScope.FreeList(p0, 1);");
            }
            else
            {
                Queue<string> flat = new Queue<string>(flatParameters.Select((_, i) => $"p{i}"));
                arguments.AddRange(parameters.Select(parameter => LiftFromFlat(body, parameter, flat, isEvaluated: true)));
            }

            string target = _implementation;
            if (function.Kind == WitFunctionKind.Method)
            {
                target = arguments[0];
                arguments.RemoveAt(0);
            }
            if (function.IsAsync)
            {
                EmitAsyncExport(flatParameters, result, abiName, methodName, body, $"{target}.{name}", arguments);
                return;
            }

            string call = $"{target}.{name}({string.Join(", ", arguments)})";
            string? resultValue = null;
            if (value is not null)
            {
                resultValue = body.NewVariable("result");
                body.Line($"{returnType} {resultValue};");
                call = $"{resultValue} = {call}";
            }
            bool hasBorrows = parameters.Any(parameter => parameter.Contains(type => type.Kind == AbiKind.Borrow && !IsExportedResource(type)));
            void EmitReturn(int discriminant, AbiType? type, string? expression)
            {
                if (hasBorrows)
                {
                    body.Line("scope_.EndBorrows();");
                }
                if (returnsArea)
                {
                    string area = body.NewVariable("area");
                    body.Line($"nint {area} = (nint)global::System.Runtime.CompilerServices.Unsafe.AsPointer(ref s_returnArea.Result[0]);");
                    if (isResult)
                    {
                        body.Line($"*(byte*){area} = {discriminant};");
                    }
                    if (type is not null)
                    {
                        LowerToMemory(body, type, expression!, GetAddress(area, isResult ? result!.PayloadOffset : 0));
                    }
                    if (type is not null && type.HasChannels)
                    {
                        body.Line("scope_.RunCopies();");
                    }
                    body.Line(ownsMemory ? $"return scope_.ReturnResult({area});" : $"return (int){area};");
                }
                else if (isResult)
                {
                    body.Line($"return {discriminant};");
                }
                else if (type is not null)
                {
                    string returned = LowerToFlat(body, type, expression!).Single();
                    if (type.HasChannels)
                    {
                        string handle = body.NewVariable("handle");
                        body.Line($"int {handle} = {returned};");
                        body.Line("scope_.RunCopies();");
                        returned = handle;
                    }
                    body.Line($"return {returned};");
                }
            }

            if (isResult)
            {
                body.Open("try");
                body.Line(call + ";");
                body.Close();
                string exception = body.NewVariable("exception");
                body.Open(error is null ? $"catch ({Runtime}WitException)" : $"catch ({Runtime}WitException<{GetTypeName(error)}> {exception})");
                EmitReturn(1, error, exception + ".Error");
                body.Close();
            }
            else
            {
                body.Line(call + ";");
            }
            EmitReturn(0, value, resultValue);

            string parameterList = string.Join(", ", flatParameters.Select((type, i) => $"{GetFlatType(type)} p{i}"));
            _interop.Line(GetExportAttribute(abiName));
            _interop.Open($"internal static {(flatResult.Length == 0 ? "void" : GetFlatType(flatResult[0]))} {methodName}({parameterList})");
            string text = body.ToString();
            if (text.Contains("scope_"))
            {
                _interop.Line($"{Runtime}WitScope scope_ = default;");
            }
            _interop.Append(text);
            _interop.Close();
            _interop.Line();
            if (ownsMemory)
            {
                _interop.Line(GetExportAttribute("cabi_post_" + abiName));
                _interop.Line($"internal static void {_interopNames.Add(methodName + "PostReturn")}(int result) => {Runtime}WitScope.FreeResult(result);");
                _interop.Line();
            }
        }

        private void EmitAsyncExport(string flatParameters, AbiType? result, string abiName, string methodName, CodeWriter body, string target, List<string> arguments)
        {
            (AbiType? value, bool isResult, AbiType? error) = GetResult(result);
            string call = $"() => {target}({string.Join(", ", arguments.Append("cancellationToken"))})";
            string run = (value is null, isResult, error is null) switch
            {
                (false, false, _) => $"RunAsync<{GetTypeName(value!)}>",
                (true, false, _) => "RunVoidAsync",
                (false, true, false) => $"RunResultAsync<{GetTypeName(value!)}, {GetTypeName(error!)}>",
                (true, true, false) => $"RunVoidResultAsync<{GetTypeName(error!)}>",
                (false, true, true) => $"RunUnitResultAsync<{GetTypeName(value!)}>",
                (true, true, true) => "RunVoidUnitResultAsync",
            };

            string flatResult = result?.Flat ?? "";
            bool isIndirect = flatResult.Length > AbiType.MaxFlatParameters;
            // "abiName" has the interface in front of the name of the function.
            string returnMethod = _interopNames.Add(methodName + "Return");
            _interop.Line($"{Import}(\"[export]{(_container.ModuleName.Length == 0 ? "$root" : _container.ModuleName)}\", EntryPoint = \"[task-return]{abiName.Substring(abiName.IndexOf('#') + 1)}\")]");
            _interop.Line($"private static extern void {returnMethod}({string.Join(", ", (isIndirect ? "i" : flatResult).Select((type, i) => $"{GetFlatType(type)} p{i}"))});");
            _interop.Line();

            _interop.Line(GetExportAttribute("[async-lift]" + abiName));
            _interop.Open($"internal static int {methodName}({string.Join(", ", flatParameters.Select((type, i) => $"{GetFlatType(type)} p{i}"))})");
            _interop.Line($"{Runtime}WitCall call_ = new {Runtime}WitCall();");
            if (body.ToString().Contains("scope_"))
            {
                _interop.Line($"ref {Runtime}WitScope scope_ = ref call_.Scope;");
            }
            _interop.Append(body.ToString());
            _interop.Line($"return {Runtime}WasiAsync.Export(");
            _interop.Line($"    cancellationToken => call_.{run}({call}),");
            _interop.Open("    result =>");
            CodeWriter returns = new CodeWriter(_interop.Indent);
            List<string> values = new List<string>();
            if (result is not null && isIndirect)
            {
                string area = returns.NewVariable("area");
                returns.Line($"nint {area} = scope_.Allocate({result.Size}, {result.Alignment});");
                LowerToMemory(returns, result, "result", area);
                values.Add($"(int){area}");
            }
            else if (result is not null)
            {
                values = LowerToFlat(returns, result, "result");
            }
            returns.Line($"{returnMethod}({string.Join(", ", values)});");
            if (returns.ToString().Contains("scope_"))
            {
                _interop.Line($"ref {Runtime}WitScope scope_ = ref call_.Scope;");
                returns.Line("scope_.Free();");
            }
            _interop.Append(returns.ToString());
            _interop.Close("}, _ => call_.Finish()!);");
            _interop.Close();
            _interop.Line();
            _interop.Line(GetExportAttribute("[callback][async-lift]" + abiName));
            _interop.Line($"internal static int {_interopNames.Add(methodName + "Callback")}(int code, int waitable, int payload) => {Runtime}WasiAsync.ExportCallback(code, waitable, payload);");
            _interop.Line();
        }

        private bool IsExportedResource(AbiType type) => _context.GetContainer(type.Definition!, IsExport).IsExport;

        private static (int[] Offsets, int Size, int Alignment) GetLayout(IEnumerable<AbiType> types)
        {
            List<int> offsets = new List<int>();
            int size = 0;
            int alignment = 1;
            foreach (AbiType type in types)
            {
                offsets.Add(AbiType.Align(size, type.Alignment));
                size = offsets[offsets.Count - 1] + type.Size;
                alignment = Math.Max(alignment, type.Alignment);
            }
            return (offsets.ToArray(), AbiType.Align(size, alignment), alignment);
        }

        private static string GetAddress(string address, int offset) => offset == 0 ? address : $"{address} + {offset}";

        private static string AddOffset(string address, int offset)
        {
            // Keeps "source + 4" and an offset of 8 to "source + 12".
            int plus = address.LastIndexOf(" + ", StringComparison.Ordinal);
            return offset != 0 && plus >= 0 && int.TryParse(address.Substring(plus + 3), out int first)
                ? GetAddress(address.Substring(0, plus), first + offset)
                : GetAddress(address, offset);
        }

        private static string Pointer(string type, string address) => address.Contains(' ') ? $"*({type}*)({address})" : $"*({type}*){address}";

        private string GetConversion(string prefix, AbiType type)
        {
            Container container = _context.GetContainer(type.Definition!, IsExport);
            return $"{container.FullInteropName}.{prefix}{container.TypeNames[type.Definition!]}";
        }

        // The discriminant of a value and its payloads, as C# expressions.
        private static (string Discriminant, Func<int, string> GetPayload) GetCases(AbiType type, string value)
        {
            switch (type.Kind)
            {
                case AbiKind.Option when IsNestedOption(type):
                    return ($"{value}.HasValue ? 1 : 0", _ => value + ".Value");
                case AbiKind.Option:
                    return IsReferenceType(type.Elements[1]!) ? ($"{value} is not null ? 1 : 0", _ => value) : ($"{value}.HasValue ? 1 : 0", _ => value + ".Value");
                case AbiKind.Result:
                    return ($"{value}.IsOk ? 0 : 1", i => value + (i == 0 ? ".Value" : ".Error"));
                default:
                    return ($"(int){value}.Tag", i => $"{value}.{GetPayloadProperty(type.Definition!, i)}");
            }
        }

        // Writes code for the cases with a payload.
        private static void EmitCases(CodeWriter writer, AbiType type, string discriminant, Action<int, AbiType> emit)
        {
            int[] cases = Enumerable.Range(0, type.Elements.Length).Where(i => type.Elements[i] is not null).ToArray();
            if (cases.Length == 0)
            {
                return;
            }
            writer.Open($"switch ({discriminant})");
            foreach (int i in cases)
            {
                writer.Line($"case {i}:");
                writer.Open();
                emit(i, type.Elements[i]!);
                writer.Line("break;");
                writer.Close();
            }
            writer.Close();
        }

        // Writes a value to memory.
        private void LowerToMemory(CodeWriter writer, AbiType type, string value, string address)
        {
            switch (type.Kind)
            {
                case AbiKind.Bool:
                    writer.Line($"{Pointer("byte", address)} = {value} ? (byte)1 : (byte)0;");
                    break;
                case >= AbiKind.S8 and <= AbiKind.F64:
                    writer.Line($"{Pointer(GetTypeName(type), address)} = {value};");
                    break;
                case AbiKind.Char:
                    writer.Line($"{Pointer("int", address)} = {value}.Value;");
                    break;
                case AbiKind.Enum:
                case AbiKind.Flags:
                    writer.Line($"{Pointer(GetUnsigned(type.Size), address)} = ({GetUnsigned(type.Size)}){value};");
                    break;
                case AbiKind.Own:
                case AbiKind.Borrow:
                case AbiKind.Stream:
                case AbiKind.Future:
                    writer.Line($"{Pointer("int", address)} = {LowerHandle(type, value)};");
                    break;
                case AbiKind.String:
                    writer.Line($"scope_.LowerString({value}, {address});");
                    break;
                case AbiKind.List when type.Elements[0]!.IsNumber:
                    writer.Line($"scope_.LowerArray({value}, {address});");
                    break;
                case AbiKind.List:
                {
                    (string list, string count) = LowerList(writer, type, value);
                    writer.Line($"{Pointer("int", address)} = {list};");
                    writer.Line($"{Pointer("int", AddOffset(address, 4))} = {count};");
                    break;
                }
                case AbiKind.Record:
                case AbiKind.Variant:
                    writer.Line($"{GetConversion("Lower", type)}({value}, {address}, ref scope_);");
                    break;
                case AbiKind.Tuple:
                {
                    string tuple = Evaluate(writer, type, value);
                    for (int i = 0; i < type.Elements.Length; i++)
                    {
                        LowerToMemory(writer, type.Elements[i]!, $"{tuple}.Item{i + 1}", AddOffset(address, type.Offsets[i]));
                    }
                    break;
                }
                default:
                    LowerCasesToMemory(writer, type, Evaluate(writer, type, value), address);
                    break;
            }
        }

        private string Evaluate(CodeWriter writer, AbiType type, string value)
        {
            string variable = writer.NewVariable("value");
            writer.Line($"{GetTypeName(type)} {variable} = {value};");
            return variable;
        }

        private void LowerCasesToMemory(CodeWriter writer, AbiType type, string value, string address)
        {
            (string discriminant, Func<int, string> getPayload) = GetCases(type, value);
            string tag = writer.NewVariable("tag");
            writer.Line($"int {tag} = {discriminant};");
            writer.Line($"{Pointer(GetUnsigned(type.DiscriminantSize), address)} = ({GetUnsigned(type.DiscriminantSize)}){tag};");
            EmitCases(writer, type, tag, (i, payload) => LowerToMemory(writer, payload, getPayload(i), AddOffset(address, type.PayloadOffset)));
        }

        private string LowerHandle(AbiType type, string value) => type.Kind switch
        {
            AbiKind.Stream or AbiKind.Future => $"scope_.Pass({GetChannel(type)}, {value})",
            AbiKind.Borrow => value + ".Handle",
            _ => _givesBack ? $"scope_.Give({value})" : value + ".TakeHandle()",
        };

        private (string List, string Count) LowerList(CodeWriter writer, AbiType type, string value)
        {
            AbiType element = type.Elements[0]!;
            string array = writer.NewVariable("array");
            string list = writer.NewVariable("list");
            string index = writer.NewVariable("i");
            string target = writer.NewVariable("element");
            writer.Line($"{GetTypeName(type)} {array} = {value};");
            writer.Line($"nint {list} = scope_.AllocateList({array}.Length, {element.Size}, {element.Alignment});");
            writer.Open($"for (int {index} = 0; {index} < {array}.Length; {index}++)");
            writer.Line($"nint {target} = {list} + {index} * {element.Size};");
            LowerToMemory(writer, element, $"{array}[{index}]", target);
            writer.Close();
            return ($"(int){list}", $"{array}.Length");
        }

        // Writes code that converts a value to WebAssembly values, and returns them.
        private List<string> LowerToFlat(CodeWriter writer, AbiType type, string value)
        {
            switch (type.Kind)
            {
                case AbiKind.Bool:
                    return new List<string> { $"({value} ? 1 : 0)" };
                case AbiKind.S32:
                case AbiKind.S64:
                case AbiKind.F32:
                case AbiKind.F64:
                    return new List<string> { value };
                case AbiKind.U64:
                    return new List<string> { $"unchecked((long){value})" };
                case >= AbiKind.S8 and <= AbiKind.U32:
                case AbiKind.Enum:
                case AbiKind.Flags:
                    return new List<string> { $"unchecked((int){value})" };
                case AbiKind.Char:
                    return new List<string> { $"{value}.Value" };
                case AbiKind.Own:
                case AbiKind.Borrow:
                case AbiKind.Stream:
                case AbiKind.Future:
                    return new List<string> { LowerHandle(type, value) };
                case AbiKind.String:
                {
                    string address = writer.NewVariable("string");
                    string length = writer.NewVariable("length");
                    writer.Line($"int {address} = scope_.LowerString({value}, out int {length});");
                    return new List<string> { address, length };
                }
                case AbiKind.List when type.Elements[0]!.IsNumber:
                {
                    string array = writer.NewVariable("array");
                    string address = writer.NewVariable("list");
                    writer.Line($"{GetTypeName(type)} {array} = {value};");
                    writer.Line($"int {address} = scope_.LowerArray({array});");
                    return new List<string> { address, array + ".Length" };
                }
                case AbiKind.List:
                {
                    (string list, string count) = LowerList(writer, type, value);
                    return new List<string> { list, count };
                }
                case AbiKind.Record:
                case AbiKind.Tuple:
                {
                    string variable = Evaluate(writer, type, value);
                    string[] names = type.Kind == AbiKind.Record ? GetFieldNames(type.Definition!) : type.Elements.Select((_, i) => $"Item{i + 1}").ToArray();
                    return type.Elements.SelectMany((element, i) => LowerToFlat(writer, element!, $"{variable}.{names[i]}")).ToList();
                }
                default:
                {
                    string variable = Evaluate(writer, type, value);
                    (string discriminant, Func<int, string> getPayload) = GetCases(type, variable);
                    string tag = writer.NewVariable("tag");
                    writer.Line($"int {tag} = {discriminant};");
                    List<string> result = new List<string> { tag };
                    foreach (char flat in type.Flat.Skip(1))
                    {
                        string joined = writer.NewVariable("flat");
                        writer.Line($"{GetFlatType(flat)} {joined} = 0;");
                        result.Add(joined);
                    }
                    EmitCases(writer, type, tag, (i, payload) =>
                    {
                        List<string> values = LowerToFlat(writer, payload, getPayload(i));
                        for (int j = 0; j < values.Count; j++)
                        {
                            writer.Line($"{result[j + 1]} = {Join(values[j], payload.Flat[j], type.Flat[j + 1])};");
                        }
                    });
                    return result;
                }
            }
        }

        // The conversion of the WebAssembly value of a payload to the one that all cases share.
        private static string Join(string value, char from, char to)
        {
            if (from == to)
            {
                return value;
            }
            string bits = from switch
            {
                'f' => $"global::System.BitConverter.SingleToInt32Bits({value})",
                'd' => $"global::System.BitConverter.DoubleToInt64Bits({value})",
                _ => value,
            };
            return to == 'l' && from != 'd' ? $"unchecked((long)(uint)({bits}))" : bits;
        }

        private static string Split(string value, char from, char to)
        {
            if (from == to)
            {
                return value;
            }
            string bits = from == 'l' && to != 'd' ? $"unchecked((int){value})" : value;
            return to switch
            {
                'f' => $"global::System.BitConverter.Int32BitsToSingle({bits})",
                'd' => $"global::System.BitConverter.Int64BitsToDouble({bits})",
                _ => bits,
            };
        }

        // Writes code that reads a value from memory, and returns the expression of it.
        private string LiftFromMemory(CodeWriter writer, AbiType type, string address, bool isEvaluated = false)
        {
            string result;
            switch (type.Kind)
            {
                case AbiKind.Bool:
                    result = $"{Pointer("byte", address)} != 0";
                    break;
                case >= AbiKind.S8 and <= AbiKind.F64:
                    result = Pointer(GetTypeName(type), address);
                    break;
                case AbiKind.Enum:
                case AbiKind.Flags:
                    result = $"({GetTypeName(type)})({Pointer(GetUnsigned(type.Size), address)})";
                    break;
                case AbiKind.Char:
                case AbiKind.Own:
                case AbiKind.Borrow:
                case AbiKind.Stream:
                case AbiKind.Future:
                    result = LiftFromFlat(writer, type, new Queue<string>(new[] { Pointer("int", address) }));
                    break;
                case AbiKind.String:
                case AbiKind.List:
                    result = LiftFromFlat(writer, type, new Queue<string>(new[] { Pointer("int", address), Pointer("int", AddOffset(address, 4)) }));
                    break;
                case AbiKind.Record:
                case AbiKind.Variant:
                    result = $"{GetConversion("Lift", type)}({address}, ref scope_)";
                    break;
                case AbiKind.Tuple:
                    result = CreateTuple(type, type.Elements.Select((element, i) => LiftFromMemory(writer, element!, AddOffset(address, type.Offsets[i]), isEvaluated: true)));
                    break;
                default:
                    result = LiftCasesFromMemory(writer, type, address);
                    break;
            }
            return isEvaluated ? Evaluate(writer, type, result) : result;
        }

        private string CreateTuple(AbiType type, IEnumerable<string> elements)
        {
            string[] values = elements.ToArray();
            return values.Length == 1 ? $"new {GetTypeName(type)}({values[0]})" : $"({string.Join(", ", values)})";
        }

        private string LiftCasesFromMemory(CodeWriter writer, AbiType type, string address) =>
            LiftCases(writer, type, Pointer(GetUnsigned(type.DiscriminantSize), address),
                (_, payload) => LiftFromMemory(writer, payload, AddOffset(address, type.PayloadOffset)));

        private string LiftCases(CodeWriter writer, AbiType type, string discriminant, Func<int, AbiType, string> liftPayload)
        {
            string typeName = GetTypeName(type);
            string tag = writer.NewVariable("tag");
            string result = writer.NewVariable("value");
            writer.Line($"int {tag} = {discriminant};");
            string[]? cases = type.Kind == AbiKind.Variant ? GetCaseNames(type.Definition!) : null;
            // The cases without a payload.
            writer.Line(type.Kind switch
            {
                AbiKind.Option => $"{typeName} {result} = default;",
                AbiKind.Result => $"{typeName} {result} = {tag} == 0 ? {typeName}.Ok(default!) : {typeName}.Err(default!);",
                _ => $"{typeName} {result} = {tag} < {type.Elements.Length} ? new {typeName}(({typeName}.{GetCaseEnum(typeName.Substring(typeName.LastIndexOf('.') + 1))}){tag}) : throw {Runtime}WitScope.InvalidCase();",
            });
            EmitCases(writer, type, tag, (i, payload) =>
            {
                string value = liftPayload(i, payload);
                writer.Line($"{result} = " + type.Kind switch
                {
                    AbiKind.Option => IsNestedOption(type) ? $"new {typeName}({value});" : $"{value};",
                    AbiKind.Result => $"{typeName}.{(i == 0 ? "Ok" : "Err")}({value});",
                    _ => $"{typeName}.{cases![i]}({value});",
                });
            });
            return result;
        }

        // Writes code that converts WebAssembly values, and returns the expression of the value.
        private string LiftFromFlat(CodeWriter writer, AbiType type, Queue<string> flat, bool isEvaluated = false)
        {
            string result;
            switch (type.Kind)
            {
                case AbiKind.Bool:
                    result = $"{flat.Dequeue()} != 0";
                    break;
                case AbiKind.S32:
                case AbiKind.S64:
                case AbiKind.F32:
                case AbiKind.F64:
                    result = flat.Dequeue();
                    break;
                case >= AbiKind.S8 and <= AbiKind.U64:
                case AbiKind.Enum:
                case AbiKind.Flags:
                    result = $"unchecked(({GetTypeName(type)}){flat.Dequeue()})";
                    break;
                case AbiKind.Char:
                    result = $"new global::System.Text.Rune({flat.Dequeue()})";
                    break;
                case AbiKind.Own:
                case AbiKind.Borrow:
                    result = LiftHandle(type, flat.Dequeue());
                    break;
                case AbiKind.Stream:
                    result = $"{GetChannel(type)}.{(type.Elements[0]?.Kind == AbiKind.U8 ? "ReceiveBytes" : "ReceiveItems")}({flat.Dequeue()})";
                    break;
                case AbiKind.Future:
                    result = $"{GetChannel(type)}.ReceiveValue({flat.Dequeue()})";
                    break;
                case AbiKind.String:
                    result = $"{Runtime}WitScope.LiftString({flat.Dequeue()}, {flat.Dequeue()})";
                    break;
                case AbiKind.List when type.Elements[0]!.IsNumber:
                    result = $"{Runtime}WitScope.LiftArray<{GetTypeName(type.Elements[0]!)}>({flat.Dequeue()}, {flat.Dequeue()})";
                    break;
                case AbiKind.List:
                    return LiftList(writer, type, flat.Dequeue(), flat.Dequeue());
                case AbiKind.Record:
                case AbiKind.Tuple:
                {
                    List<string> elements = new List<string>();
                    foreach (AbiType? element in type.Elements)
                    {
                        elements.Add(LiftFromFlat(writer, element!, flat, isEvaluated: true));
                    }
                    result = type.Kind == AbiKind.Tuple ? CreateTuple(type, elements) : $"new {GetTypeName(type)}({string.Join(", ", elements)})";
                    break;
                }
                default:
                {
                    string[] values = type.Flat.Select(_ => flat.Dequeue()).ToArray();
                    return LiftCases(writer, type, values[0], (_, payload) => LiftFromFlat(writer, payload,
                        new Queue<string>(payload.Flat.Select((to, j) => Split(values[j + 1], type.Flat[j + 1], to)))));
                }
            }
            return isEvaluated ? Evaluate(writer, type, result) : result;
        }

        private string LiftHandle(AbiType type, string handle)
        {
            WitTypeDefinition resource = type.Definition!;
            if (resource == _constructed)
            {
                return handle;
            }
            string typeName = GetTypeName(type);
            if (IsExportedResource(type))
            {
                Container container = _context.GetContainer(resource, isExport: true);
                string getRepresentation = $"{container.FullInteropName}.{GetRepresentationFunction(container.TypeNames[resource])}";
                return type.Kind == AbiKind.Borrow
                    ? $"({typeName}){Runtime}WitExportedResource.FromRepresentation({handle})"
                    : $"({typeName}){Runtime}WitExportedResource.FromHandle({handle}, {getRepresentation}({handle}))";
            }
            return $"scope_.{type.Kind}(new {typeName}(new {Runtime}WitHandle({handle})))";
        }

        private string LiftList(CodeWriter writer, AbiType type, string address, string length)
        {
            AbiType element = type.Elements[0]!;
            string elementType = GetTypeName(element);
            string source = writer.NewVariable("list");
            string array = writer.NewVariable("array");
            string index = writer.NewVariable("i");
            string item = writer.NewVariable("element");
            writer.Line($"nint {source} = {address};");
            writer.Line($"{elementType}[] {array} = {Runtime}WitScope.CreateArray<{elementType}>({length});");
            writer.Open($"for (int {index} = 0; {index} < {array}.Length; {index}++)");
            writer.Line($"nint {item} = {source} + {index} * {element.Size};");
            writer.Line($"{array}[{index}] = {LiftFromMemory(writer, element, item)};");
            writer.Close();
            writer.Line($"{Runtime}WitScope.FreeList((int){source}, {array}.Length);");
            return array;
        }
    }
}
