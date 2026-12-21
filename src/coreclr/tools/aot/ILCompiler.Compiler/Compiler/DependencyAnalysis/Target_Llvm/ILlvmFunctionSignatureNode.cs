// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace ILCompiler.DependencyAnalysis.Llvm
{
    public interface ILlvmFunctionSignatureNode
    {
        public LlvmFunctionSignature GetFunctionSignature(NodeFactory factory);
    }
}
