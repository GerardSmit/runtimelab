// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Linq;
using Internal.IL;
using Internal.IL.Stubs;
using Internal.JitInterface;
using Internal.TypeSystem;

namespace ILCompiler
{
    public sealed partial class LlvmIntrinsicILProvider(ILProvider nestedProvider, InstructionSetSupport instructionSets) : ILProvider
    {
        private readonly Dictionary<string, InstructionSet> _instructionSetMap =
            InstructionSetFlags.ArchitectureToValidInstructionSets(instructionSets.Architecture)
                .Where(info => info.ManagedName != "")
                .ToDictionary(info => info.ManagedName, info => info.InstructionSet);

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

                TargetArchitecture arch = method.Context.Target.Architecture;
                if (method.Context.Target.MaximumSimdVectorLength > SimdVectorLength.Vector128Bit &&
                    type.Namespace == "System.Numerics"u8 && (type.Name == "Vector"u8 || type.Name == "Vector`1"u8))
                {
                    if (method.Name == "get_IsHardwareAccelerated"u8)
                        return EmitBoolean(method, true);
                    if (type.HasInstantiation && IsVectorOperator(method, type))
                        return EmitIntrinsic(method, null);
                }

                if (arch is TargetArchitecture.X86 or TargetArchitecture.X64 or TargetArchitecture.ARM64 &&
                    type.Namespace == "System.Runtime.Intrinsics"u8)
                {
                    bool accelerated;
                    if (type.Name == "Vector64"u8 || type.Name == "Vector64`1"u8)
                        accelerated = arch == TargetArchitecture.ARM64;
                    else if (type.Name == "Vector256"u8 || type.Name == "Vector256`1"u8)
                        accelerated = arch != TargetArchitecture.ARM64 && instructionSets.IsInstructionSetSupported(InstructionSet.X64_AVX2);
                    else if (type.Name == "Vector512"u8 || type.Name == "Vector512`1"u8)
                        accelerated = arch != TargetArchitecture.ARM64 && instructionSets.IsInstructionSetSupported(InstructionSet.X64_AVX512);
                    else
                        return nestedProvider.GetMethodIL(method);

                    if (method.Name == "get_IsHardwareAccelerated"u8)
                        return EmitBoolean(method, accelerated);
                    if (accelerated && type.HasInstantiation && IsVectorOperator(method, type))
                        return EmitIntrinsic(method, null);
                }

                if (type.IsIntrinsic && !method.Context.Target.IsWasm)
                {
                    // ISA subsets can be nested more than once, for example Avx10v1.V512.X64.
                    MetadataType family = type;
                    while (family.ContainingType is MetadataType parent)
                        family = parent;

                    if ((arch is TargetArchitecture.X86 or TargetArchitecture.X64 && family.Namespace == "System.Runtime.Intrinsics.X86"u8) ||
                        (arch == TargetArchitecture.ARM64 && family.Namespace == "System.Runtime.Intrinsics.Arm"u8))
                    {
                        return TryEmitHardwareIntrinsic(method, type, family) ?? EmitUnsupported(method);
                    }
                }
            }

            return nestedProvider.GetMethodIL(method);
        }

        private static bool IsVectorOperator(MethodDesc method, MetadataType type)
        {
            MethodSignature sig = method.Signature;
            if (sig.Length != 2 || sig[0] != type || sig[1] != type || sig.ReturnType != type)
                return false;

            TypeFlags lane = type.Instantiation[0].Category;
            if (lane is not (TypeFlags.Byte or TypeFlags.SByte or TypeFlags.Int16 or TypeFlags.UInt16 or
                             TypeFlags.Int32 or TypeFlags.UInt32 or TypeFlags.Int64 or TypeFlags.UInt64 or
                             TypeFlags.IntPtr or TypeFlags.UIntPtr or TypeFlags.Single or TypeFlags.Double))
                return false;

            // Integer division needs the managed overflow and divide-by-zero checks.
            return method.GetName() switch
            {
                "op_Addition" or "op_Subtraction" or "op_Multiply" or
                "op_BitwiseAnd" or "op_BitwiseOr" or "op_ExclusiveOr" => true,
                "op_Division" => lane is TypeFlags.Single or TypeFlags.Double,
                _ => false
            };
        }

        private static ILStubMethodIL EmitBoolean(MethodDesc method, bool value) =>
            new ILStubMethodIL(method, [(byte)(value ? ILOpcode.ldc_i4_1 : ILOpcode.ldc_i4_0), (byte)ILOpcode.ret], [], null);

        private static MethodIL EmitUnsupported(MethodDesc method)
        {
            // The upstream ISA bodies call themselves. Never fall back to them on unsupported targets.
            if (method.Name == "get_IsSupported"u8)
                return EmitBoolean(method, false);

            var emitter = new ILEmitter();
            EmitPlatformNotSupported(emitter, emitter.NewCodeStream(), method.Context);
            return emitter.Link(method);
        }

        private static void EmitPlatformNotSupported(ILEmitter emitter, ILCodeStream code, TypeSystemContext context)
        {
            code.EmitCallThrowHelper(emitter, context.GetHelperEntryPoint("ThrowHelpers"u8, "ThrowPlatformNotSupportedException"u8));
        }

        private MethodIL TryEmitHardwareIntrinsic(MethodDesc method, MetadataType type, MetadataType family)
        {
            bool avx512 = family.Name == "Avx512F"u8 || family.Name == "Avx512BW"u8 || family.Name == "Avx512CD"u8 ||
                family.Name == "Avx512DQ"u8 || family.Name == "Avx512Vbmi"u8 || family.Name == "Avx512Vbmi2"u8;
            string id = InstructionSetSupport.GetHardwareIntrinsicId(method.Context.Target.Architecture, type);
            if (!_instructionSetMap.TryGetValue(id, out InstructionSet isa))
                return null;

            bool required = instructionSets.IsInstructionSetSupported(isa);
            if (!required && !instructionSets.IsInstructionSetOptimisticallySupported(isa))
                return null;

            bool direct = family.Name == "Sve"u8 || family.Name == "Sve2"u8 ||
                family.Name == "SveSha3"u8 || family.Name == "SveSm4"u8 || family.Name == "Sm4"u8 ||
                family.Name == "Sha3"u8 ||
                family.Name == "Sha256"u8 ||
                family.Name == "Sha1"u8 ||
                family.Name == "Rdm"u8 ||
                family.Name == "Dp"u8 ||
                family.Name == "Crc32"u8 ||
                family.Name == "Avx10v1"u8 || family.Name == "Avx10v2"u8 ||
                family.Name == "AvxVnni"u8 || family.Name == "AvxVnniInt8"u8 || family.Name == "AvxVnniInt16"u8 ||
                family.Name == "Gfni"u8 ||
                family.Name == "Pclmulqdq"u8 || family.Name == "Aes"u8 ||
                avx512 || family.Name == "Avx512Bmm"u8 || family.Name == "Fma"u8 || family.Name == "Avx"u8 || family.Name == "Avx2"u8 || family.Name == "AdvSimd"u8 ||
                family.Name == "Sse"u8 || family.Name == "Sse2"u8 || family.Name == "Sse3"u8 || family.Name == "Ssse3"u8 ||
                family.Name == "Sse41"u8 || family.Name == "Sse42"u8 || family.Name == "X86Serialize"u8 || family.Name == "Bmi1"u8 || family.Name == "Bmi2"u8;
            bool popcnt = family.Name == "Popcnt"u8;
            MetadataType helper = family.Module.GetType("System.Runtime.Intrinsics.Llvm"u8, family.Name, false);
            if (!direct && !popcnt && family.Name != "Lzcnt"u8 && family.Name != "ArmBase"u8 && helper == null)
                return null;

            if (HardwareIntrinsicHelpers.IsIsSupportedMethod(method))
                return nestedProvider.GetMethodIL(method);

            MethodDesc probe = required ? null : type.GetKnownMethod("get_IsSupported"u8, null);
            if (direct)
                return EmitIntrinsic(method, probe);

            if (popcnt && method.Name == "PopCount"u8 ||
                family.Name == "X86Base"u8 && (method.Name == "BitScanForward"u8 || method.Name == "BitScanReverse"u8) ||
                family.Name == "Lzcnt"u8 && method.Name == "LeadingZeroCount"u8 ||
                family.Name == "ArmBase"u8 && (method.Name == "LeadingZeroCount"u8 || method.Name == "LeadingSignCount"u8))
                return EmitBitCount(method, probe);

            if (family.Name == "ArmBase"u8)
                return EmitIntrinsic(method, probe);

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
                EmitPlatformNotSupported(emitter, code, probe.Context);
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
