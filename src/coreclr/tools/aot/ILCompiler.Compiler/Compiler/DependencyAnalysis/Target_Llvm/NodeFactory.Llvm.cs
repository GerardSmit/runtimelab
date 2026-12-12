// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;

using ILCompiler.DependencyAnalysis.Wasm;

using Internal.Runtime;

namespace ILCompiler.DependencyAnalysis
{
    public abstract partial class NodeFactory
    {
        // TODO-LLVM: factor out into the CompilerTypeSystemContext like the virtual unwind mode.
        public virtual bool TargetsEmulatedEH() => throw new NotSupportedException();

        // The signatures of the extern function symbols, which only carry a name.
        public ExternFunctionSignatures ExternFunctionSignatures { get; } = new ExternFunctionSignatures();

        // The list of the thunk pools for the runtime (see "WasmThunkPoolNode" in ILCompiler.LLVM). Not used by the scanner.
        protected virtual WasmThunkPoolDirectoryNodeBase CreateWasmThunkPoolDirectoryNode() => null;

        private void AddWasmSpecificSections(ReadyToRunHeaderNode header)
        {
            if (!_context.Target.IsLlvmCodegen)
                return;

            if (_context.WasmMethodLevelVirtualUnwindModel == WasmMethodLevelVirtualUnwindModel.Precise)
            {
                WasmPreciseVirtualUnwindInfoNode node = new WasmPreciseVirtualUnwindInfoNode();
                header.Add(MetadataManager.BlobIdToReadyToRunSection(ReflectionMapBlob.BlobIdWasmPreciseVirtualUnwindInfo), node);

                WasmStackTraceCallSitesNode callSitesNode = new WasmStackTraceCallSitesNode();
                header.Add(MetadataManager.BlobIdToReadyToRunSection(ReflectionMapBlob.BlobIdWasmStackTraceCallSites), callSitesNode);
            }

            if (CreateWasmThunkPoolDirectoryNode() is WasmThunkPoolDirectoryNodeBase thunkPoolDirectory)
            {
                header.Add(MetadataManager.BlobIdToReadyToRunSection(ReflectionMapBlob.BlobIdWasmThunkPools), thunkPoolDirectory);
            }
        }
    }

    public abstract class WasmThunkPoolDirectoryNodeBase : ObjectNode, ISymbolDefinitionNode
    {
        public int Offset => 0;
        public abstract void AppendMangledName(NameMangler nameMangler, Internal.Text.Utf8StringBuilder sb);
    }
}
