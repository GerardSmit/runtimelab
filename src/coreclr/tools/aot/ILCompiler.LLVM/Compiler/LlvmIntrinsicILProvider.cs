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

                MetadataType family = type.ContainingType as MetadataType ?? type;
                TargetArchitecture arch = method.Context.Target.Architecture;
                if ((arch is TargetArchitecture.X86 or TargetArchitecture.X64 && family.Namespace == "System.Runtime.Intrinsics.X86"u8) ||
                    (arch == TargetArchitecture.ARM64 && family.Namespace == "System.Runtime.Intrinsics.Arm"u8))
                {
                    MethodIL body = TryEmitHardwareIntrinsic(method, type, family);
                    if (body != null)
                        return body;
                }
            }

            return nestedProvider.GetMethodIL(method);
        }

        private static MethodIL TryEmitHardwareIntrinsic(MethodDesc method, MetadataType type, MetadataType family)
        {
            // Leave unsupported methods with their upstream PlatformNotSupported bodies.
            if (type != family && (method.Context.Target.PointerSize != 8 ||
                (type.Name != "X64"u8 && type.Name != "Arm64"u8)))
                return null;

            // The native x86 runtime requires POPCNT and SSE4.2 at startup.
            bool popcnt = family.Name == "Popcnt"u8;
            MetadataType helper = family.Module.GetType("System.Runtime.Intrinsics.Llvm"u8, family.Name, false);
            if (helper == null && !popcnt)
                return null;

            // Optional instruction sets use the same cached CPU probe for both widths.
            bool baseline = popcnt || family.Name == "X86Base"u8 || family.Name == "Sse42"u8 || family.Name == "ArmBase"u8;
            MethodDesc probe = baseline ? null : helper.GetKnownMethod("get_IsSupported"u8, null);
            if (method.Name == "get_IsSupported"u8)
            {
                return baseline
                    ? new ILStubMethodIL(method, [(byte)ILOpcode.ldc_i4_1, (byte)ILOpcode.ret], [], null)
                    : EmitCall(method, probe);
            }

            if (popcnt && method.Name == "PopCount"u8 ||
                family.Name == "X86Base"u8 && (method.Name == "BitScanForward"u8 || method.Name == "BitScanReverse"u8) ||
                family.Name == "Lzcnt"u8 && method.Name == "LeadingZeroCount"u8 ||
                family.Name == "ArmBase"u8 && (method.Name == "LeadingZeroCount"u8 || method.Name == "LeadingSignCount"u8))
                return EmitBitCount(method, probe);

            // Complex operations and native calling conventions live in internal runtime helpers.
            if (type != family)
                helper = helper?.GetNestedType(type.Name);
            MethodDesc target = helper?.GetMethod(method.Name, method.Signature);
            return target == null ? null : EmitCall(method, target, probe);
        }

        private static ILCodeStream StartBody(ILEmitter emitter, MethodDesc probe)
        {
            ILCodeStream code = emitter.NewCodeStream();
            if (probe != null)
            {
                // Direct calls must throw on unsupported processors even without a caller-side check.
                ILCodeLabel supported = emitter.NewCodeLabel();
                code.Emit(ILOpcode.call, emitter.NewToken(probe));
                code.Emit(ILOpcode.brtrue, supported);
                MetadataType helpers = probe.Context.SystemModule.GetKnownType("Internal.Runtime.CompilerHelpers"u8, "ThrowHelpers"u8);
                code.Emit(ILOpcode.call, emitter.NewToken(helpers.GetKnownMethod("ThrowPlatformNotSupportedException"u8, null)));
                code.EmitLabel(supported);
            }
            return code;
        }

        private static MethodIL EmitBitCount(MethodDesc method, MethodDesc probe)
        {
            var emitter = new ILEmitter();
            ILCodeStream code = StartBody(emitter, probe);

            TypeSystemContext context = method.Context;
            bool wide = method.Signature[0].Category is TypeFlags.UInt64 or TypeFlags.Int64 or TypeFlags.IntPtr or TypeFlags.UIntPtr;
            bool sign = method.Name == "LeadingSignCount"u8;
            code.EmitLdArg(0);
            if (method.Signature[0].Category is TypeFlags.IntPtr or TypeFlags.UIntPtr)
                code.Emit(ILOpcode.conv_u8);
            if (sign)
            {
                // Invert negative values so the leading sign bits become zeroes.
                code.Emit(ILOpcode.dup);
                code.EmitLdc(wide ? 63 : 31);
                code.Emit(ILOpcode.shr);
                code.Emit(ILOpcode.xor);
            }

            var signature = new MethodSignature(MethodSignatureFlags.Static, 0,
                context.GetWellKnownType(WellKnownType.Int32),
                [context.GetWellKnownType(wide ? WellKnownType.UInt64 : WellKnownType.UInt32)]);
            MetadataType bits = context.SystemModule.GetKnownType("System.Numerics"u8, "BitOperations"u8);
            MethodDesc operation = bits.GetKnownMethod(method.Name == "PopCount"u8 ? "PopCount"u8 :
                method.Name == "BitScanForward"u8 ? "TrailingZeroCount"u8 : "LeadingZeroCount"u8, signature);
            code.Emit(ILOpcode.call, emitter.NewToken(operation));
            if (sign)
            {
                code.EmitLdc(1);
                code.Emit(ILOpcode.sub);
            }
            else if (method.Name == "BitScanReverse"u8)
            {
                code.EmitLdc(wide ? 63 : 31);
                code.Emit(ILOpcode.xor);
            }
            if (method.Signature.ReturnType.Category == TypeFlags.UInt64)
                code.Emit(ILOpcode.conv_u8);
            code.Emit(ILOpcode.ret);
            return emitter.Link(method);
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

        private static MethodIL EmitCall(MethodDesc method, MethodDesc target, MethodDesc probe = null)
        {
            var emitter = new ILEmitter();
            ILCodeStream code = StartBody(emitter, probe);
            for (int i = 0; i < method.Signature.Length; i++)
                code.EmitLdArg(i);
            code.Emit(ILOpcode.call, emitter.NewToken(target));
            code.Emit(ILOpcode.ret);
            return emitter.Link(method);
        }
    }
}
