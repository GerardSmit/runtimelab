// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

using ILCompiler.DependencyAnalysis;
using ILCompiler.DependencyAnalysis.Wasm;
using ILCompiler.DependencyAnalysisFramework;
using Internal.JitInterface;
using ObjectData = ILCompiler.DependencyAnalysis.ObjectNode.ObjectData;

using Internal.Text;
using Internal.TypeSystem;

//
// A target-independent object writer that emits the compiler's data and stubs as LLVM IR, which the LLVM Jit library
// converts to bitcode (the text is only an in-memory intermediate and is never written to a file, as it has no
// compatibility guarantee across LLVM versions). The resulting module is compiled to a native object file by a stock LLVM toolchain (e. g. clang),
// for whatever target triple the compilation was configured with. This allows NativeAOT-LLVM to
// target any architecture and object file format that LLVM supports, without a per-target writer.
//
// - Data nodes become (packed struct) global variables, with relocations expressed as constant
//   pointer expressions. All relocations are pointer-sized and absolute (the LLVM targets do not
//   use relative pointers).
// - Code nodes are the compiler-generated stubs (unboxing stubs, ReadyToRun helpers, etc.). They are written
//   once, against "IStubEmitter", and emitted as LLVM IR functions by "LlvmIrEmitter" (the same code produces
//   WASM bytecode via "LlvmWasmEmitter" for the WASM object writer). The function types come from "LlvmAbi", which
//   mirrors what the LLVM Jit uses for the same functions, so the (cross-module) calls and definitions match.
// - TODO-LLVM: debug info.
//
namespace ILCompiler.ObjectWriter
{
    internal sealed class LlvmIrObjectWriter : ILlvmIrModule
    {
        private readonly LLVMCodegenCompilation _compilation;
        private readonly NodeFactory _factory;
        private readonly int _pointerSize;
        private readonly Dictionary<ISymbolNode, int> _symbolDataSizes = new();
        private readonly string _intPtrType;

        private readonly StringBuilder _body = new();
        private readonly Dictionary<ISymbolNode, string> _symbolNames = [];
        private readonly HashSet<string> _definedNames = [];
        private readonly Dictionary<string, ISymbolNode> _referencedNames = [];
        private readonly Utf8StringBuilder _utf8StringBuilder = new();
        private readonly List<string> _usedGlobals = [];
        private bool _referencesImageBase;
        private int _nextGlobalIndex;
        // The private global and offset of each data symbol defined in this module (the symbols are aliases into them).
        private readonly Dictionary<ISymbolNode, (string Global, int Offset)> _dataSymbolLocations = [];

        private LlvmIrObjectWriter(LLVMCodegenCompilation compilation)
        {
            _compilation = compilation;
            _factory = compilation.NodeFactory;
            _pointerSize = _factory.Target.PointerSize;
            _intPtrType = _pointerSize == 8 ? "i64" : "i32";
        }

        public static void EmitObject(string objectFilePath, IEnumerable<DependencyNode> nodes, LLVMCodegenCompilation compilation, IObjectDumper dumper)
        {
            LlvmIrObjectWriter writer = new LlvmIrObjectWriter(compilation);
            NodeFactory factory = compilation.NodeFactory;

            // The data of all nodes is computed up front: "IMAGE_REL_SYMBOL_SIZE" needs the size of nodes emitted later.
            List<(ObjectNode Node, ObjectData Contents, string GlobalName)> emittedNodes = [];
            foreach (DependencyNode depNode in nodes)
            {
                ObjectNode node = depNode as ObjectNode;
                if (node == null)
                {
                    if (dumper != null && depNode is LLVMMethodCodeNode methodCodeNode)
                        dumper.DumpExternalObjectNode(factory, methodCodeNode);
                    continue;
                }

                if (node.ShouldSkipEmittingObjectNode(factory))
                    continue;

                ObjectData nodeContents = node.GetData(factory);
                dumper?.DumpObjectNode(factory, node, nodeContents);
                if (node is ISymbolNode symbol)
                    writer._symbolDataSizes[symbol] = nodeContents.Data.Length;

                // Image-relative references need the global behind a symbol, which may be emitted later.
                string globalName = null;
                if (node.GetSection(factory).Type != SectionType.Executable)
                {
                    globalName = $"@__ilc_data_{writer._nextGlobalIndex++}";
                    foreach (ISymbolDefinitionNode definedSymbol in nodeContents.DefinedSymbols)
                        writer._dataSymbolLocations[definedSymbol] = (globalName, definedSymbol.Offset);
                }
                emittedNodes.Add((node, nodeContents, globalName));
            }

            foreach ((ObjectNode node, ObjectData nodeContents, string globalName) in emittedNodes)
            {
                if (node is ExternMethodCellNode methodCell)
                {
                    methodCell.EmitWarnings(compilation);
                }

                ObjectNodeSection section = node.GetSection(factory);
                if (section.Type == SectionType.Executable)
                {
                    writer.EmitFunction(node, nodeContents);
                }
                else
                {
                    writer.EmitData(section, nodeContents, globalName);
                }
            }

            LLVMCompilationResults compilationResults = compilation.GetCompilationResults();

            // Remove .tmp, then .o. Like the modules of the methods, the file is left alone if its content is unchanged.
            string bitcodeFilePath = Path.ChangeExtension(Path.ChangeExtension(objectFilePath, null), ".data.bc");
            writer.WriteModule(bitcodeFilePath);
            compilationResults.Add(bitcodeFilePath);

            // Keep an (empty) file at the requested object path so that incremental build logic is satisfied.
            File.WriteAllBytes(objectFilePath, []);

            compilationResults.SerializeToFile(Path.ChangeExtension(Path.ChangeExtension(objectFilePath, null), "results.txt"));
        }

        private void WriteModule(string path)
        {
            StringWriter output = new StringWriter { NewLine = "\n" };
            output.Write("; ModuleID = 'ILC data'\n");
            output.Write($"target datalayout = \"{_compilation.Options.DataLayout}\"\n");
            output.Write($"target triple = \"{_compilation.Options.Target}\"\n\n");

            List<string> attributeGroups = [];
            foreach ((string name, ISymbolNode symbol) in _referencedNames)
            {
                if (_definedNames.Contains(name))
                    continue;

                if (!WasmFunctionType.IsFunction(symbol))
                {
                    output.Write($"{name} = external global i8\n");
                    continue;
                }

                // Declare functions with their real signatures: some linkers (e. g. wasm-ld) check them, and the
                // definitions (e. g. in the code compiled by the Jit) have to match the declarations.
                if (!TryGetFunctionType(symbol, out LlvmFunctionType type))
                {
                    throw new NotSupportedException($"Unknown signature for function symbol: {symbol}");
                }
                string declaration = $"declare {GetLlvmReturnType(type)} {name}({string.Join(", ", GetLlvmParameterTypes(type))})";
                if (symbol is ExternWasmMethodNode wasmImport &&
                    wasmImport.GetImportModuleAndName(_compilation, out string importModule, out string importName))
                {
                    declaration += $" #{attributeGroups.Count}";
                    attributeGroups.Add($"\"wasm-import-module\"=\"{importModule}\" \"wasm-import-name\"=\"{importName}\"");
                }
                output.Write(declaration);
                output.Write('\n');
            }
            if (_referencesImageBase)
            {
                output.Write("@__ImageBase = external dso_local constant i8\n");
            }
            output.Write('\n');
            output.Write(_body);

            if (_usedGlobals.Count != 0)
            {
                string usedList = string.Join(", ", _usedGlobals.Select(g => "ptr " + g));
                output.Write($"@llvm.used = appending global [{_usedGlobals.Count} x ptr] [{usedList}], section \"llvm.metadata\"\n");
            }

            for (int i = 0; i < attributeGroups.Count; i++)
            {
                output.Write($"attributes #{i} = {{ {attributeGroups[i]} }}\n");
            }

            // NAOT-LLVM: the Jit library owns the LLVM version, so it writes the bitcode.
            CorInfoImpl.JitConvertIRToBitcode(Encoding.UTF8.GetBytes(output.ToString()), path);
        }

        //
        // Symbols.
        //

        private string GetSymbolName(ISymbolNode symbol)
        {
            if (!_symbolNames.TryGetValue(symbol, out string name))
            {
                symbol.AppendMangledName(_compilation.NameMangler, _utf8StringBuilder.Clear());
                name = QuoteName(_utf8StringBuilder.ToString());
                _symbolNames.Add(symbol, name);
            }
            return name;
        }

        private string ReferenceSymbol(ISymbolNode symbol)
        {
            string name = GetSymbolName(symbol);
            _referencedNames.TryAdd(name, symbol);
            return name;
        }

        // LLVM lowers "symbol - __ImageBase" to an image-relative relocation only for global objects, not for aliases.
        private string ImageRelativeTargetExpression(ISymbolNode target, long addend)
        {
            if (!_dataSymbolLocations.TryGetValue(target, out (string Global, int Offset) location))
            {
                return SymbolAddressExpression(target, addend);
            }

            ReferenceSymbol(target); // Keeps the target from being declared as external.
            addend += location.Offset + target.Offset;
            return addend == 0 ? location.Global : $"getelementptr (i8, ptr {location.Global}, {_intPtrType} {addend})";
        }

        // The linker-defined start of the Windows image, for image-relative addresses.
        private string ReferenceImageBase()
        {
            _referencesImageBase = true;
            return "@__ImageBase";
        }

        private void DefineName(string name)
        {
            if (!_definedNames.Add(name))
            {
                throw new InvalidOperationException($"Duplicate symbol definition: {name}");
            }
        }

        private static string QuoteName(string name)
        {
            StringBuilder sb = new StringBuilder(name.Length + 3);
            sb.Append("@\"");
            foreach (byte b in Encoding.UTF8.GetBytes(name))
            {
                if (b < 0x20 || b >= 0x7F || b == '"' || b == '\\')
                {
                    sb.Append('\\').Append(b.ToString("X2"));
                }
                else
                {
                    sb.Append((char)b);
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        // A constant expression for "symbol + offset" of pointer type.
        private string SymbolAddressExpression(ISymbolNode target, long addend)
        {
            string name = ReferenceSymbol(target);
            addend += target.Offset;
            return addend == 0 ? name : $"getelementptr (i8, ptr {name}, {_intPtrType} {addend})";
        }

        //
        // Data.
        //

        private int GetSymbolDataSize(ISymbolNode target)
        {
            return _symbolDataSizes.TryGetValue(target, out int size) ? size :
                throw new NotSupportedException($"Size of a symbol that is not emitted: {target}");
        }

        private void EmitData(ObjectNodeSection section, ObjectData data, string globalName)
        {
            byte[] bytes = (byte[])data.Data.Clone();

            // Build the initializer as a packed struct of byte arrays and pointers.
            List<string> types = [];
            List<string> values = [];
            Relocation[] relocs = (Relocation[])data.Relocs.Clone();
            Array.Sort(relocs, (x, y) => x.Offset.CompareTo(y.Offset));

            int position = 0;
            foreach (Relocation reloc in relocs)
            {
                if (reloc.RelocType == RelocType.IMAGE_REL_SYMBOL_SIZE)
                {
                    // Not a real relocation: the size of the target's data, known at compile time.
                    unsafe
                    {
                        fixed (byte* location = &bytes[reloc.Offset])
                        {
                            long sizeAddend = Relocation.ReadValue(reloc.RelocType, location);
                            Relocation.WriteValue(reloc.RelocType, location, GetSymbolDataSize(reloc.Target) + sizeAddend);
                        }
                    }
                    continue;
                }

                int size;
                switch (reloc.RelocType)
                {
                    case RelocType.IMAGE_REL_BASED_DIR64 when _pointerSize == 8:
                    case RelocType.IMAGE_REL_BASED_HIGHLOW when _pointerSize == 4:
                        size = _pointerSize;
                        break;
                    case RelocType.IMAGE_REL_BASED_ABSOLUTE when _factory.Target.IsWindows:
                        size = 4; // Image-relative (RVA), e. g. in the Win32 resources.
                        break;
                    default:
                        throw new NotSupportedException($"Unsupported data relocation type: {reloc.RelocType}");
                }

                AppendBytes(types, values, bytes, position, reloc.Offset - position);

                long addend;
                unsafe
                {
                    fixed (byte* location = &bytes[reloc.Offset])
                    {
                        addend = Relocation.ReadValue(reloc.RelocType, location);
                    }
                }

                if (reloc.RelocType == RelocType.IMAGE_REL_BASED_ABSOLUTE)
                {
                    // The form clang uses for image-relative addresses, which LLVM emits as an "ADDR32NB" relocation.
                    types.Add("i32");
                    values.Add($"i32 trunc (i64 sub (i64 ptrtoint (ptr {ImageRelativeTargetExpression(reloc.Target, addend)} to i64), " +
                        $"i64 ptrtoint (ptr {ReferenceImageBase()} to i64)) to i32)");
                }
                else
                {
                    types.Add("ptr");
                    values.Add("ptr " + SymbolAddressExpression(reloc.Target, addend));
                }
                position = reloc.Offset + size;
            }
            AppendBytes(types, values, bytes, position, bytes.Length - position);

            bool isReadOnly = section.Type == SectionType.ReadOnly;
            bool isZeroInit = relocs.Length == 0 && Array.TrueForAll(bytes, b => b == 0);
            string sectionAttribute = GetSectionAttribute(section);

            _body.Append(globalName).Append(" = private ");
            _body.Append(isReadOnly ? "constant " : "global ");
            if (isZeroInit)
            {
                _body.Append($"[{bytes.Length} x i8] zeroinitializer");
            }
            else
            {
                _body.Append("<{ ").Append(string.Join(", ", types)).Append(" }> <{ ");
                _body.Append(string.Join(", ", values)).Append(" }>");
            }
            if (sectionAttribute != null)
            {
                _body.Append(", section \"").Append(sectionAttribute).Append('"');
            }
            _body.Append($", align {Math.Max(1, data.Alignment)}\n");

            foreach (ISymbolDefinitionNode definedSymbol in data.DefinedSymbols)
            {
                EmitDataAlias(GetSymbolName(definedSymbol), globalName, definedSymbol.Offset);
                if (_factory.GetSymbolAlternateName(definedSymbol, out _) is { IsNull: false } alternateNameUtf8 && alternateNameUtf8.ToString() is string alternateName)
                {
                    EmitDataAlias(QuoteName(alternateName), globalName, definedSymbol.Offset);
                }
            }

            // The modules section is referenced by start/stop symbols only, keep it alive.
            if (data.DefinedSymbols.Any(s => s is ModulesSectionNode))
            {
                _usedGlobals.Add(globalName);
            }
        }

        private void EmitDataAlias(string name, string globalName, int offset)
        {
            DefineName(name);
            _body.Append(name).Append(" = alias i8, ");
            _body.Append(offset == 0 ? $"ptr {globalName}" : $"getelementptr (i8, ptr {globalName}, {_intPtrType} {offset})");
            _body.Append('\n');
        }

        private static void AppendBytes(List<string> types, List<string> values, byte[] bytes, int start, int length)
        {
            if (length <= 0)
                return;

            string type = $"[{length} x i8]";
            types.Add(type);

            StringBuilder sb = new StringBuilder(type.Length + length * 2 + 4);
            sb.Append(type).Append(" c\"");
            for (int i = start; i < start + length; i++)
            {
                byte b = bytes[i];
                if (b >= 0x20 && b < 0x7F && b != '"' && b != '\\')
                {
                    sb.Append((char)b);
                }
                else
                {
                    sb.Append('\\').Append(b.ToString("X2"));
                }
            }
            sb.Append('"');
            values.Add(sb.ToString());
        }

        private string GetSectionAttribute(ObjectNodeSection section)
        {
            if (section == ObjectNodeSection.DataSection || section == ObjectNodeSection.ReadOnlyDataSection ||
                section == ObjectNodeSection.FoldableReadOnlyDataSection || section == ObjectNodeSection.BssSection ||
                section == ObjectNodeSection.TextSection)
            {
                return null; // Let LLVM choose the standard section.
            }

            string name = section.Name;
            if (_factory.Target.IsWindows || name.StartsWith('.') || name.StartsWith('_'))
            {
                return name;
            }
            return "." + name;
        }

        //
        // Code: the stubs are emitted into LLVM IR functions by "LlvmIrEmitter".
        //

        // Fat function pointers are tagged with the lowest bits of the address, so functions must not be aligned less than "MinimumFunctionAlignment".
        private int StubAlignment => Math.Max(16, _factory.Target.MinimumFunctionAlignment);

        private static string GetLlvmReturnType(LlvmFunctionType type) => LlvmAbi.GetTypeName(type.Result);

        private static List<string> GetLlvmParameterTypes(LlvmFunctionType type)
        {
            List<string> types = [];
            foreach (LlvmValueType parameterType in type.Parameters)
            {
                types.Add(LlvmAbi.GetTypeName(parameterType));
            }
            return types;
        }

        private bool TryGetFunctionType(ISymbolNode symbol, out LlvmFunctionType type)
        {
            if (LlvmAbi.TryGetFunctionType(_factory, symbol, out type))
            {
                return true;
            }

            if (symbol is IWasmFunctionNode wasmFunctionNode)
            {
                // Imports from the host environment ("ExternWasmMethodNode") are described by their WASM signature.
                type = LlvmFunctionType.FromWasm(wasmFunctionNode.GetWasmFunctionType(_factory));
                return true;
            }

            return false;
        }

        private void EmitFunction(ObjectNode node, ObjectData data)
        {
            if (node is not ILlvmIrFunctionNode function)
            {
                throw new NotSupportedException($"Unsupported code node: {node}");
            }

            ISymbolDefinitionNode primarySymbol = data.DefinedSymbols[0];
            Debug.Assert(primarySymbol.Offset == 0);
            if (!TryGetFunctionType(primarySymbol, out LlvmFunctionType type))
            {
                throw new NotSupportedException($"Unknown function signature for: {primarySymbol}");
            }

            string name = GetSymbolName(primarySymbol);
            DefineName(name);

            LlvmIrEmitter emitter = new LlvmIrEmitter(_factory, this, type, name, StubAlignment);
            function.EmitLlvmIr(_factory, ref emitter);
            _body.Append(emitter.GetFunctionText());

            foreach (ISymbolDefinitionNode definedSymbol in data.DefinedSymbols)
            {
                if (definedSymbol != primarySymbol)
                {
                    Debug.Assert(definedSymbol.Offset == 0);
                    string aliasName = GetSymbolName(definedSymbol);
                    DefineName(aliasName);
                    _body.Append($"{aliasName} = alias i8, ptr {name}\n");
                }
                if (_factory.GetSymbolAlternateName(definedSymbol, out _) is { IsNull: false } alternateNameUtf8 && alternateNameUtf8.ToString() is string alternateName)
                {
                    string aliasName = QuoteName(alternateName);
                    DefineName(aliasName);
                    _body.Append($"{aliasName} = alias i8, ptr {name}\n");
                }
            }
        }

        string ILlvmIrModule.ReferenceSymbol(ISymbolNode symbol) => ReferenceSymbol(symbol);

        string ILlvmIrModule.GetSymbolAddressExpression(ISymbolNode symbol, long addend) => SymbolAddressExpression(symbol, addend);
    }
}
