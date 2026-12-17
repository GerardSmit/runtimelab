// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Internal.IL;
using Internal.IL.Stubs;
using Internal.TypeSystem;

namespace ILCompiler
{
    public sealed class LlvmIntrinsicILProvider(ILProvider nestedProvider) : ILProvider
    {
        public override MethodIL GetMethodIL(MethodDesc method)
        {
            if (method.OwningType is MetadataType type && type.Module == method.Context.SystemModule && method.Signature.IsStatic)
            {
                if (type.Name == "Interlocked"u8 && type.Namespace == "System.Threading"u8 &&
                    method.IsIntrinsic && !method.HasInstantiation && IsAtomic(method))
                {
                    // A self-call forces expansion even when the method is compiled out of line.
                    // Keep the object header overload as an unmanaged pointer throughout.
                    return EmitCall(method, method);
                }
            }

            return nestedProvider.GetMethodIL(method);
        }

        private static bool IsAtomic(MethodDesc method)
        {
            MethodSignature sig = method.Signature;
            if (!(method.Name == "Exchange"u8 && sig.Length == 2 ||
                  method.Name == "CompareExchange"u8 && sig.Length == 3))
                return false;

            TypeDesc value = sig.ReturnType;
            return value.Category is TypeFlags.Byte or TypeFlags.UInt16 or TypeFlags.Int32 or TypeFlags.Int64 &&
                (sig[0] == value.MakeByRefType() || (value.Category == TypeFlags.Int32 && sig[0] == value.MakePointerType())) &&
                sig[1] == value && (sig.Length == 2 || sig[2] == value);
        }

        private static MethodIL EmitCall(MethodDesc method, MethodDesc target)
        {
            var emitter = new ILEmitter();
            ILCodeStream code = emitter.NewCodeStream();
            for (int i = 0; i < method.Signature.Length; i++)
                code.EmitLdArg(i);
            code.Emit(ILOpcode.call, emitter.NewToken(target));
            code.Emit(ILOpcode.ret);
            return emitter.Link(method);
        }
    }
}
