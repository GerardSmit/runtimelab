// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;

using ILCompiler.DependencyAnalysis.Llvm;

using Internal.Runtime;

namespace ILCompiler.DependencyAnalysis
{
    public abstract partial class NodeFactory
    {
        // TODO-LLVM: factor out into the CompilerTypeSystemContext like the virtual unwind mode.
        public virtual bool TargetsEmulatedEH() => throw new NotSupportedException();

        // The signatures of the extern function symbols, which only carry a name.
        public ExternFunctionSignatures ExternFunctionSignatures { get; } = new ExternFunctionSignatures();

        // The list of the thunk pools for the runtime (see "LlvmThunkPoolNode" in ILCompiler.LLVM). Not used by the scanner.
        protected virtual LlvmThunkPoolDirectoryNodeBase CreateLlvmThunkPoolDirectoryNode() => null;

        private void AddLlvmSpecificSections(ReadyToRunHeaderNode header)
        {
            if (!_context.Target.IsLlvmCodegen)
                return;

            if (_context.LlvmMethodLevelVirtualUnwindModel == LlvmMethodLevelVirtualUnwindModel.Precise)
            {
                LlvmPreciseVirtualUnwindInfoNode node = new LlvmPreciseVirtualUnwindInfoNode();
                header.Add(MetadataManager.BlobIdToReadyToRunSection(ReflectionMapBlob.BlobIdLlvmPreciseVirtualUnwindInfo), node);

                LlvmStackTraceCallSitesNode callSitesNode = new LlvmStackTraceCallSitesNode();
                header.Add(MetadataManager.BlobIdToReadyToRunSection(ReflectionMapBlob.BlobIdLlvmStackTraceCallSites), callSitesNode);
            }

            if (CreateLlvmThunkPoolDirectoryNode() is LlvmThunkPoolDirectoryNodeBase thunkPoolDirectory)
            {
                header.Add(MetadataManager.BlobIdToReadyToRunSection(ReflectionMapBlob.BlobIdLlvmThunkPools), thunkPoolDirectory);
            }
        }
    }

    public abstract class LlvmThunkPoolDirectoryNodeBase : ObjectNode, ISymbolDefinitionNode
    {
        public int Offset => 0;
        public abstract void AppendMangledName(NameMangler nameMangler, Internal.Text.Utf8StringBuilder sb);
    }
}
