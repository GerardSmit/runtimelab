// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics;

using ILCompiler.DependencyAnalysis.Wasm;

namespace ILCompiler.DependencyAnalysis
{
    public partial class TentativeMethodNode
    {
#if READYTORUN
        protected override void EmitCode(NodeFactory factory, ref WasmEmitter encoder, bool relocsOnly)
        {
            throw new NotImplementedException();
        }
#else
        protected override void EmitCode(NodeFactory factory, ref LlvmWasmEmitter encoder, bool relocsOnly) =>
            EmitStubCode(factory, ref encoder, relocsOnly);

        protected override void EmitCode(NodeFactory factory, ref LlvmIrEmitter encoder, bool relocsOnly) =>
            EmitStubCode(factory, ref encoder, relocsOnly);

        private void EmitStubCode<TEmitter>(NodeFactory factory, ref TEmitter encoder, bool relocsOnly) where TEmitter : IStubEmitter
        {
            IMethodNode target = GetTarget(factory);
            if (relocsOnly)
            {
                encoder.EmitPointerReloc(target);
                return;
            }

            encoder.DefineNaturalLocals(0);
            encoder.EmitLocalGet(0);
            encoder.EmitCall(GetTarget(factory));

            WasmValueType callerReturnType = WasmAbi.GetWasmReturnType(Method, out _);
            WasmValueType calleeReturnType = WasmValueType.Invalid;
            Debug.Assert(calleeReturnType == WasmAbi.GetWasmReturnType(target.Method, out _));
            encoder.EmitReturnAfterAlwaysThrowCall(callerReturnType, calleeReturnType, isEnd: true);
        }
#endif
    }
}
