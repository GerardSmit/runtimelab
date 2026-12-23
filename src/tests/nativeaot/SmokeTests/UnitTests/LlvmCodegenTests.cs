// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using LlvmBlockAccess;
using X86Aes = System.Runtime.Intrinsics.X86.Aes;

internal static class LlvmCodegenTests
{
    internal static int Run()
    {
        TestScalarIntrinsics(0x0123456789ABCDEF, 1.0 / (1 << 27), 1.0f / (1 << 13));
        TestBitOperations(0x0010000000000030, 3, 11, 4);
        TestBitOperations(0, 0, 64, 64);
        TestLog2((1UL << 40) | 3, 33, 0x1234);
        TestRoundToEven(0.5, 0.5f);
        TestPlatformIntrinsics(0x0010000000000030);
        TestUnsupportedIntrinsics();
        TestSse(3);
        TestVectorWidths(7, 11);
        TestAdvSimd(3, 2);
#pragma warning disable SYSLIB5003 // Exercise the experimental SVE APIs when targeted.
        if (Sve.IsSupported)
        {
            Sve.SetFfr(Vector<byte>.Indices);
            Vector<byte> mask = Sve.GetFfrByte();
            if (mask[0] != 0 || mask[15] != byte.MaxValue ||
                Sve.Add(Vector<int>.Indices, new Vector<int>(3))[3] != 6)
                throw new Exception("Incorrect SVE arithmetic or first-fault state");
        }
#pragma warning restore SYSLIB5003
        TestAvx(3);
        TestAvx2(3);
        TestAvx512(3);
        if (Avx512Bmm.IsSupported)
        {
            Vector512<ushort> x = Vector512.Create((ushort)1);
            Vector512<ushort> y = Vector512.Create(Vector256.Create((ushort)0x1011), Vector256.Create((ushort)0x1000));
            Vector512<ushort> product = Avx512Bmm.BitMultiplyMatrix16x16WithXorReduction(x, x, y);
            if (product.GetElement(0) != 0x1010 || product.GetElement(31) != 0x1001 ||
                Avx512Bmm.ReverseBits(Vector128.Create((byte)1)).ToScalar() != 128)
                throw new Exception("Incorrect AVX-512 BMM result");
        }
        TestFma(1.0f / 8192);
        TestBmi1(0xB0);
        TestBmi2(0xB0);
        TestCrc32(0x3837363534333231);
        TestVectorIntrinsics();
        TestVector128(Vector128.Create(-1, 2, -3, 4), Vector128.Create((byte)15, 0, 1, 2, 16, 255, 7, 8, 3, 4, 5, 6, 9, 10, 11, 12));
        TestFloatToInteger();
        TestStructAccess();
        TestTableNullChecks();
        TestOutOfLineIntrinsics();
        TestAtomics64(0x1_0000_0001);
        TestGenericVirtualMethods();
        TestBlockAccess();
        TestSerialize();
        TestNativeLibcalls(-0x123456789ABCDE, 0xF123456789ABCDEF, 0x100000005, -1099511627776.0, 9223372036854775808.0f);
        return 100;
    }

    // The null check of a table entry goes away only when the table itself was accessed before.
    private static unsafe void TestTableNullChecks()
    {
        int* table = stackalloc int[] { 2, 10, 20, 30 };
        if (ReadTableEntry(table, 1) != 10 || ReadEntryAfterCount(table, 1) != 20 || SumEntries(table, 2) != 30)
            throw new Exception("Incorrect table entry");

        ExpectNullReference(() => ReadTableEntry(null, 0));
        ExpectNullReference(() => ReadTableEntry(null, 100));
        ExpectNullReference(() => ReadEntryAfterCount(null, 0));
        ExpectNullReference(() => SumEntries(null, 2));

        static void ExpectNullReference(Func<int> read)
        {
            try
            {
                read();
            }
            catch (NullReferenceException)
            {
                return;
            }
            throw new Exception("Expected a null reference exception");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe int ReadTableEntry(int* table, byte index) => table[index];

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe int ReadEntryAfterCount(int* table, ushort index) => table[0] > index ? table[index + 1] : -1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe int SumEntries(int* table, ushort count)
    {
        int sum = 0;
        for (int* entry = table + count; entry != table; entry--)
            sum += *entry;
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TestBitOperations(ulong value, int bits, int leading, int trailing)
    {
        if (BitOperations.PopCount(value) != bits || BitOperations.LeadingZeroCount(value) != leading ||
            BitOperations.TrailingZeroCount(value) != trailing ||
            BitOperations.Log2(value) != (value == 0 ? 0 : 63 - leading))
            throw new Exception("Incorrect population or zero count");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void TestBmi1(uint value)
    {
        if (Bmi1.X64.IsSupported != (Bmi1.IsSupported && Environment.Is64BitProcess))
            throw new Exception("Inconsistent BMI1 flags");

        if (Bmi1.IsSupported)
        {
            delegate*<uint, uint> reset = &Bmi1.ResetLowestSetBit;
            if (Bmi1.AndNot(value, 255) != 0x4F || Bmi1.BitFieldExtract(value, 4, 3) != 3 ||
                Bmi1.BitFieldExtract(value, 0xFF04) != 11 || Bmi1.BitFieldExtract(value, 32, 1) != 0 ||
                Bmi1.ExtractLowestSetBit(value) != 16 || Bmi1.GetMaskUpToLowestSetBit(value) != 31 ||
                reset(value) != 0xA0 || Bmi1.TrailingZeroCount(value) != 4 || Bmi1.TrailingZeroCount(0) != 32)
                throw new Exception("Incorrect BMI1 result");
        }

        if (Bmi1.X64.IsSupported)
        {
            ulong wide = (ulong)value << 32;
            if (Bmi1.X64.AndNot(wide, 0xFF00000000) != 0x4F00000000 || Bmi1.X64.BitFieldExtract(wide, 36, 3) != 3 ||
                Bmi1.X64.BitFieldExtract(wide, 0xFF24) != 11 || Bmi1.X64.ExtractLowestSetBit(wide) != 1UL << 36 ||
                Bmi1.X64.GetMaskUpToLowestSetBit(wide) != (1UL << 37) - 1 ||
                Bmi1.X64.ResetLowestSetBit(wide) != 0xA000000000 || Bmi1.X64.TrailingZeroCount(wide) != 36)
                throw new Exception("Incorrect 64-bit BMI1 result");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void TestBmi2(uint value)
    {
        if (Bmi2.X64.IsSupported != (Bmi2.IsSupported && Environment.Is64BitProcess))
            throw new Exception("Inconsistent BMI2 flags");

        if (Bmi2.IsSupported)
        {
            uint low;
            uint bits = Bmi2.ParallelBitExtract(value, 0xF0);
            if (bits != 11 || Bmi2.ParallelBitDeposit(bits, 0xF0) != value ||
                Bmi2.ZeroHighBits(value, 6) != 0x30 || Bmi2.ZeroHighBits(value, 256) != 0 ||
                Bmi2.MultiplyNoFlags(value, uint.MaxValue) != value - 1 ||
                Bmi2.MultiplyNoFlags(value, uint.MaxValue, &low) != value - 1 || low != 0U - value)
                throw new Exception("Incorrect BMI2 result");
        }

        if (Bmi2.X64.IsSupported)
        {
            ulong low;
            ulong wide = (ulong)value << 32;
            ulong bits = Bmi2.X64.ParallelBitExtract(wide, 0xF000000000);
            if (bits != 11 || Bmi2.X64.ParallelBitDeposit(bits, 0xF000000000) != wide ||
                Bmi2.X64.ZeroHighBits(wide, 38) != 0x3000000000 ||
                Bmi2.X64.MultiplyNoFlags(wide, ulong.MaxValue) != wide - 1 ||
                Bmi2.X64.MultiplyNoFlags(wide, ulong.MaxValue, &low) != wide - 1 || low != 0UL - wide)
                throw new Exception("Incorrect 64-bit BMI2 result");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void TestSse(byte count)
    {
        if (Sse.IsSupported != X86Base.IsSupported || Sse2.IsSupported != X86Base.IsSupported ||
            Sse3.IsSupported != X86Base.IsSupported || Ssse3.IsSupported != X86Base.IsSupported ||
            Sse41.IsSupported != X86Base.IsSupported || Sse42.IsSupported != X86Base.IsSupported ||
            Sse2.X64.IsSupported != X86Base.X64.IsSupported || Sse41.X64.IsSupported != X86Base.X64.IsSupported)
            throw new Exception("Inconsistent SSE baseline");

        if (Sse2.IsSupported)
        {
            Vector128<byte> bytes = Vector128<byte>.Indices;
            delegate*<Vector128<byte>, byte, Vector128<byte>> shift = &Sse2.ShiftRightLogical128BitLane;
            Vector128<byte> moved = shift(bytes, count);
            if (Sse3.HorizontalAdd(Vector128.Create(2f), Vector128.Create(3f)).GetElement(2) != 6f ||
                Ssse3.AlignRight(bytes, bytes, count).GetElement(15) != 2 ||
                Sse41.Extract(Sse41.Insert(bytes, (byte)42, count), count) != 42)
                throw new Exception("Incorrect SSE3, SSSE3 or SSE4.1 result");
            if (moved.GetElement(0) != 3 || moved.GetElement(12) != 15 || moved.GetElement(13) != 0 ||
                shift(bytes, 16) != Vector128<byte>.Zero ||
                Sse2.ShiftLeftLogical128BitLane(bytes, 8).GetElement(15) != 7 ||
                Sse2.AddSaturate(bytes, Vector128.Create((byte)250)).GetElement(9) != 255 ||
                Sse2.MoveMask(Vector128.Create((byte)128)) != 65535 ||
                Sse2.MultiplyAddAdjacent(Vector128.Create((short)2), Vector128.Create((short)3)).GetElement(0) != 12)
                throw new Exception("Incorrect SSE2 result");
        }
    }

    private static void TestFloatToInteger()
    {
        // NaN converts to zero, and a value out of range to the nearest integer. "2147483520" and "4294967040" are the
        // largest floats below 2^31 and 2^32.
        TestFloatToInteger(Vector128.Create(float.NaN, float.PositiveInfinity, float.NegativeInfinity, -0.0f),
            Vector128.Create(0, int.MaxValue, int.MinValue, 0), Vector128.Create(0u, uint.MaxValue, 0, 0));
        TestFloatToInteger(Vector128.Create(2147483520f, 2147483648f, -2147483648f, -2147483904f),
            Vector128.Create(2147483520, int.MaxValue, int.MinValue, int.MinValue), Vector128.Create(2147483520u, 2147483648, 0, 0));
        TestFloatToInteger(Vector128.Create(4294967040f, 4294967296f, 3000000000f, 1e30f),
            Vector128.Create(int.MaxValue), Vector128.Create(4294967040u, uint.MaxValue, 3000000000, uint.MaxValue));
        TestFloatToInteger(Vector128.Create(1.99f, -1.99f, 0.5f, -7f), Vector128.Create(1, -1, 0, -7), Vector128.Create(1u, 0, 0, 0));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TestFloatToInteger(Vector128<float> value, Vector128<int> signed, Vector128<uint> unsigned)
    {
        if (Vector128.ConvertToInt32(value) != signed)
            throw new Exception($"Incorrect conversion of {value} to int: {Vector128.ConvertToInt32(value)}");
        if (Vector128.ConvertToUInt32(value) != unsigned)
            throw new Exception($"Incorrect conversion of {value} to uint: {Vector128.ConvertToUInt32(value)}");
        for (int i = 0; i < Vector128<float>.Count; i++)
        {
            if ((int)value[i] != signed[i] || (uint)value[i] != unsigned[i])
                throw new Exception($"The conversion of {value[i]} differs from the scalar one");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TestVectorWidths(int left, int right)
    {
        if (Vector64.IsHardwareAccelerated != AdvSimd.IsSupported ||
            (Vector256.IsHardwareAccelerated && !Avx2.IsSupported) ||
            (Vector512.IsHardwareAccelerated && !Vector256.IsHardwareAccelerated))
            throw new Exception("Inconsistent vector width flags");

        // Exercise the same operators on processors with and without wide registers.
        var native = System.Numerics.Vector<int>.Indices + new System.Numerics.Vector<int>(left);
        int last = System.Numerics.Vector<int>.Count - 1;
        if (native[last] != left + last || Unsafe.SizeOf<System.Numerics.Vector<int>>() != (last + 1) * sizeof(int))
            throw new Exception("Incorrect native vector width");

        Vector64<int> small = Vector64.Create(left, right) + Vector64.Create(right, left);
        Vector256<int> medium = (Vector256.Create(left) * Vector256.Create(right)) - Vector256.Create(left);
        Vector512<int> wide = (Vector512.Create(medium, Vector256.Create(left)) + Vector512.Create(right)) ^ Vector512.Create(1);
        if (small.GetElement(1) != 18 || medium.GetElement(7) != 70 ||
            wide.GetElement(0) != 80 || wide.GetElement(15) != 19)
            throw new Exception("Incorrect vector arithmetic");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void TestAdvSimd(int value, byte index)
    {
        if (AdvSimd.IsSupported)
        {
            Vector128<int> input = Vector128.Create(value);
            int* data = stackalloc int[4];
            AdvSimd.Store(data, AdvSimd.Add(input, input));
            if (AdvSimd.Extract(AdvSimd.LoadVector128(data), index) != 6 ||
                !AdvSimd.Arm64.IsSupported || AdvSimd.Arm64.AddAcross(input).ToScalar() != 12)
                throw new Exception("Incorrect AdvSimd result");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TestAvx(int value)
    {
        if (Avx.IsSupported)
        {
            Vector256<float> input = Vector256.Create((float)value);
            if (!Sse42.IsSupported || Avx.Add(input, input).GetElement(7) != 6 ||
                Avx.MoveMask(Avx.Compare(input, input, FloatComparisonMode.OrderedEqualNonSignaling)) != 255)
                throw new Exception("Incorrect AVX result");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TestAvx512(int value)
    {
        if (Avx512F.IsSupported)
        {
            Vector512<int> x = Vector512.Create(value);
            if (!Avx512F.VL.IsSupported || !Avx512BW.IsSupported || !Avx512DQ.IsSupported || !Avx512CD.IsSupported ||
                Avx512F.Add(x, x).GetElement(15) != 6 ||
                Avx512DQ.MultiplyLow(Vector512.Create((long)value), Vector512.Create(4L)).GetElement(7) != 12 ||
                Avx512CD.LeadingZeroCount(x).GetElement(2) != 30 ||
                Avx512BW.AddSaturate(Vector512.Create((byte)value), Vector512.Create((byte)254)).GetElement(63) != 255)
                throw new Exception("Incorrect AVX-512 result");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TestFma(float epsilon)
    {
        if (Fma.IsSupported)
        {
            // The product alone rounds to 1. Only a fused operation preserves the difference.
            Vector128<float> a = Vector128.Create(1 + epsilon, 2, 3, 4);
            Vector128<float> b = Vector128.Create(1 - epsilon);
            Vector128<float> result = Fma.MultiplyAddScalar(a, b, Vector128.Create(-1f));
            if (result.ToScalar() != -epsilon * epsilon || result.GetElement(3) != 4)
                throw new Exception("Incorrect FMA result");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void TestAvx2(int value)
    {
        if (Avx2.IsSupported)
        {
            int* data = stackalloc int[2] { value, value + 1 };
            Vector256<int> gathered = Avx2.GatherVector256(data, Vector256.Create(1), 4);
            if (!Avx.IsSupported || Avx2.Add(gathered, gathered).GetElement(7) != 8)
                throw new Exception("Incorrect AVX2 result");
        }
    }

    private static unsafe void TestUnsupportedIntrinsics()
    {
        if (Avx2.IsSupported)
        {
            try
            {
                _ = Avx2.GatherVector128((int*)null, Vector128<int>.Zero, 3);
                throw new Exception("Expected a gather scale exception");
            }
            catch (ArgumentOutOfRangeException) { }
        }
        if (Avx10v1.V512.X64.IsSupported && (!Environment.Is64BitProcess || !Avx10v1.V512.IsSupported))
            throw new Exception("Inconsistent nested AVX10 support");

        // Exercise both a direct call and an address-taken intrinsic with no implementation.
        if (!Avx.IsSupported)
        {
            try
            {
                _ = Avx.Add(Vector256<float>.Zero, Vector256<float>.Zero);
                throw new Exception("Unsupported AVX operation returned");
            }
            catch (PlatformNotSupportedException) { }
        }

        if (!AdvSimd.IsSupported)
        {
            delegate*<Vector128<int>, Vector128<int>, Vector128<int>> add = &AdvSimd.Add;
            try
            {
                _ = add(default, default);
                throw new Exception("Unsupported AdvSimd operation returned");
            }
            catch (PlatformNotSupportedException) { }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TestPlatformIntrinsics(ulong value)
    {
        if (X86Base.IsSupported != (RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.X86) ||
            X86Base.X64.IsSupported != (Environment.Is64BitProcess && X86Base.IsSupported) ||
            Lzcnt.X64.IsSupported != (Environment.Is64BitProcess && Lzcnt.IsSupported) ||
            Popcnt.X64.IsSupported != (Environment.Is64BitProcess && Popcnt.IsSupported) ||
            ArmBase.Arm64.IsSupported != (RuntimeInformation.ProcessArchitecture == Architecture.Arm64))
            throw new Exception("Inconsistent native instruction sets");

        if (X86Base.IsSupported)
        {
            X86Base.Pause();
            bool popcnt = (X86Base.CpuId(1, 0).Ecx & (1 << 23)) != 0;
            bool lzcnt = (uint)X86Base.CpuId(unchecked((int)0x80000000), 0).Eax >= 0x80000001 &&
                (X86Base.CpuId(unchecked((int)0x80000001), 0).Ecx & (1 << 5)) != 0;
            // POPCNT is in NativeAOT's x86-64-v2 baseline. LZCNT requires a higher
            // instruction set, even when the host CPU reports it.
            if (Popcnt.IsSupported != popcnt || (Lzcnt.IsSupported && !lzcnt))
                throw new Exception("Enabled x86 features disagree with CPUID");

#pragma warning disable SYSLIB5004 // X86Base.DivRem is experimental.
            if (X86Base.DivRem((uint)value, 1u, 3u) != (1431655781u, 1u) ||
                X86Base.DivRem((uint)value, -1, 3) != (-1431655749, -1))
                throw new Exception("Incorrect x86 division");
            try
            {
                _ = X86Base.DivRem((uint)value, 0u, 0u);
                throw new Exception("Missing x86 divide-by-zero exception");
            }
            catch (DivideByZeroException) { }
            try
            {
                _ = X86Base.DivRem((uint)value, 3u, 3u);
                throw new Exception("Missing x86 quotient overflow");
            }
            catch (OverflowException) { }
            if (X86Base.X64.IsSupported)
            {
                if (X86Base.X64.DivRem(1ul << 63, -1L, 1L) != (long.MinValue, 0L))
                    throw new Exception("Incorrect minimum signed quotient");
                try
                {
                    _ = X86Base.X64.DivRem(1ul << 63, -1L, -1L);
                    throw new Exception("Missing signed quotient overflow");
                }
                catch (OverflowException) { }
                if (X86Base.X64.DivRem(2ul, 1ul, 3ul) != (6148914691236517206ul, 0ul) ||
                    X86Base.X64.DivRem(1ul, -1L, 2L) != (-long.MaxValue, -1L) ||
                    Math.BigMul(value, ulong.MaxValue, out ulong low) != value - 1 || low != 0 - value ||
                    Math.BigMul(-(long)value, 2L, out long signedLow) != -1 || signedLow != -2 * (long)value)
                    throw new Exception("Incorrect x64 division or multiplication");
            }
#pragma warning restore SYSLIB5004
        }

        if ((Popcnt.IsSupported && Popcnt.PopCount((uint)value) != 2) ||
            (Popcnt.X64.IsSupported && Popcnt.X64.PopCount(value) != 3) ||
            (Lzcnt.IsSupported && Lzcnt.LeadingZeroCount((uint)value) != 26) ||
            (Lzcnt.X64.IsSupported && Lzcnt.X64.LeadingZeroCount(value) != 11))
            throw new Exception("Incorrect x86 bit counts");

        if (ArmBase.Arm64.IsSupported)
        {
            ArmBase.Yield();
            if (ArmBase.LeadingZeroCount((uint)value) != 26 || ArmBase.Arm64.LeadingSignCount(~(long)value) != 10 ||
                ArmBase.ReverseElementBits((uint)value) != 0x0C000000 ||
                ArmBase.Arm64.ReverseElementBits(value) != 0x0C00000000000800 ||
                ArmBase.Arm64.MultiplyHigh(value, ulong.MaxValue) != value - 1 ||
                ArmBase.Arm64.MultiplyHigh(-(long)value, 2) != -1)
                throw new Exception("Incorrect ArmBase operation");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TestCrc32(ulong data)
    {
        // Standard check values for ASCII "123456789", accumulated in little-endian order.
        const uint Castagnoli = 0xE3069283;
        const uint IEEE = 0xCBF43926;
        const byte Last = (byte)'9';
        uint crc = BitOperations.Crc32C(uint.MaxValue, data);
        if (~BitOperations.Crc32C(crc, Last) != Castagnoli)
            throw new Exception("Incorrect BitOperations CRC32C");

        if (Sse42.IsSupported != X86Base.IsSupported || Sse42.X64.IsSupported != X86Base.X64.IsSupported)
            throw new Exception("Incorrect SSE4.2 feature flags");
        if (Sse42.IsSupported)
        {
            uint x86 = Sse42.Crc32(uint.MaxValue, (uint)data);
            x86 = Sse42.Crc32(x86, (ushort)(data >> 32));
            x86 = Sse42.Crc32(x86, (ushort)(data >> 48));
            if (~Sse42.Crc32(x86, Last) != Castagnoli || (Sse42.X64.IsSupported && Sse42.X64.Crc32(ulong.MaxValue, data) != crc))
                throw new Exception("Incorrect SSE4.2 CRC32C");
            if (Sse42.CompareGreaterThan(Vector128.Create((long)data, long.MinValue), Vector128<long>.Zero) != Vector128.Create(-1L, 0L))
                throw new Exception("Incorrect SSE4.2 comparison");
        }

        if (Crc32.IsSupported)
        {
            uint arm = Crc32.ComputeCrc32(uint.MaxValue, (uint)data);
            arm = Crc32.ComputeCrc32(arm, (ushort)(data >> 32));
            arm = Crc32.ComputeCrc32(arm, (ushort)(data >> 48));
            uint armC = Crc32.ComputeCrc32C(uint.MaxValue, (uint)data);
            armC = Crc32.ComputeCrc32C(armC, (ushort)(data >> 32));
            armC = Crc32.ComputeCrc32C(armC, (ushort)(data >> 48));
            if (~Crc32.ComputeCrc32(arm, Last) != IEEE || ~Crc32.ComputeCrc32C(armC, Last) != Castagnoli ||
                !Crc32.Arm64.IsSupported || Crc32.Arm64.ComputeCrc32(uint.MaxValue, data) != arm ||
                Crc32.Arm64.ComputeCrc32C(uint.MaxValue, data) != crc ||
                Crc32.ComputeCrc32(uint.MaxValue, (nuint)data) != arm || Crc32.ComputeCrc32C(uint.MaxValue, (nuint)data) != crc)
                throw new Exception("Incorrect ARM CRC32 or CRC32C");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TestVectorIntrinsics()
    {
        if (X86Base.IsSupported)
        {
            int features = X86Base.CpuId(1, 0).Ecx;
            if (X86Aes.IsSupported != ((features & (1 << 25)) != 0) ||
                Pclmulqdq.IsSupported != ((features & (1 << 1)) != 0))
                throw new Exception("x86 SIMD features disagree with CPUID");
        }

        if (X86Aes.IsSupported)
        {
            Vector128<byte> zero = Vector128<byte>.Zero;
            Vector128<byte> substituted = Vector128.Create((byte)0x63);
            if (X86Aes.Encrypt(zero, zero) != substituted || X86Aes.Decrypt(substituted, zero) != zero ||
                X86Aes.EncryptLast(zero, zero) != substituted || X86Aes.DecryptLast(substituted, zero) != zero ||
                X86Aes.InverseMixColumns(substituted) != substituted ||
                X86Aes.KeygenAssist(zero, 1).AsUInt32() != Vector128.Create(0x63636363u, 0x63636362u, 0x63636363u, 0x63636362u))
                throw new Exception("Incorrect AES round");
        }

        if (Pclmulqdq.IsSupported)
        {
            Vector128<ulong> a = Vector128.Create(1ul, 7ul);
            Vector128<ulong> b = Vector128.Create(3ul, 5ul);
            if (Pclmulqdq.CarrylessMultiply(a, b, 0x01) != Vector128.Create(9ul, 0ul) ||
                Pclmulqdq.CarrylessMultiply(a.AsInt64(), b.AsInt64(), 0x10) != Vector128.Create(5L, 0L))
                throw new Exception("Incorrect carryless multiplication");
        }

        if (Sha256.IsSupported)
        {
            Vector128<uint> zero = Vector128<uint>.Zero;
            if (Sha256.HashUpdate1(zero, zero, zero) != zero || Sha256.HashUpdate2(zero, zero, zero) != zero ||
                Sha256.ScheduleUpdate1(zero, zero, zero) != zero ||
                Sha256.ScheduleUpdate0(Vector128.Create(1u), zero) != Vector128.Create(0x02004001u, 0x02004001u, 0x02004001u, 1u))
                throw new Exception("Incorrect ARM SHA256 operation");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TestVector128(Vector128<int> values, Vector128<byte> indices)
    {
        if (RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.X86 or Architecture.Arm64 &&
            (!Vector128.IsHardwareAccelerated || System.Runtime.Intrinsics.Wasm.PackedSimd.IsSupported))
            throw new Exception("Incorrect native SIMD feature flags");

        if ((values * Vector128.Create(3) + Vector128.Create(1)).ExtractMostSignificantBits() != 5 ||
            Vector128.Sum(values) != 2 || Vector128.Dot(values, values) != 30)
            throw new Exception("Incorrect vector arithmetic");

        Vector128<byte> shuffled = Vector128.Shuffle(Vector128<byte>.Indices, indices);
        if (shuffled[0] != 15 || shuffled[4] != 0 || shuffled[5] != 0 || shuffled[15] != 12 ||
            indices.ExtractMostSignificantBits() != 0x20)
            throw new Exception("Incorrect vector shuffle");

        Vector128<short> narrowed = Vector128.NarrowWithSaturation(values * 20000, values);
        if (narrowed[1] != short.MaxValue || narrowed[2] != short.MinValue || Vector128.WidenUpper(narrowed) != values)
            throw new Exception("Incorrect vector conversion");
    }

    private static void TestSerialize()
    {
        if (X86Serialize.X64.IsSupported != (Environment.Is64BitProcess && X86Serialize.IsSupported))
            throw new Exception("Inconsistent SERIALIZE support");
        try
        {
            X86Serialize.Serialize();
            if (!X86Serialize.IsSupported)
                throw new Exception("SERIALIZE should throw on unsupported processors");
        }
        catch (PlatformNotSupportedException) when (!X86Serialize.IsSupported)
        {
        }
    }

    // NAOT-LLVM: Keep inputs variable so the backend must lower each intrinsic.
    // On 32-bit targets these operations can become compiler-rt, libgcc or MSVC CRT calls.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TestNativeLibcalls(long signed, ulong unsigned, long divisor, double negative, float positive)
    {
        const long Signed = -0x123456789ABCDE;
        const ulong Unsigned = 0xF123456789ABCDEF;
        const long Divisor = 0x100000005;
        if (signed / divisor != Signed / Divisor || signed % divisor != Signed % Divisor ||
            unsigned / (ulong)divisor != Unsigned / (ulong)Divisor || unsigned % (ulong)divisor != Unsigned % (ulong)Divisor)
            throw new Exception("Incorrect 64-bit division or remainder");
        if ((double)signed != (double)Signed || (float)unsigned != (float)Unsigned ||
            (long)negative != -(1L << 40) || (ulong)positive != 1UL << 63)
            throw new Exception("Incorrect 64-bit floating-point conversion");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TestScalarIntrinsics(ulong value, double d, float f)
    {
        if (BinaryPrimitives.ReverseEndianness((short)value) != unchecked((short)0xEFCD) ||
            BinaryPrimitives.ReverseEndianness((ushort)value) != 0xEFCD ||
            BinaryPrimitives.ReverseEndianness((uint)value) != 0xEFCDAB89 ||
            BinaryPrimitives.ReverseEndianness(value) != 0xEFCDAB8967452301)
            throw new Exception("Incorrect byte swap");

        // The intermediate product rounds to one unless the operations are fused.
        if (Math.FusedMultiplyAdd(1 + d, 1 - d, -1) != -(d * d) ||
            MathF.FusedMultiplyAdd(1 + f, 1 - f, -1) != -(f * f))
            throw new Exception("Fused multiply-add rounded twice");
    }

    // NAOT-LLVM: Exercise both a misaligned volatile field and an address-taken struct
    // whose 64-bit atomic fields need natural alignment even on 32-bit targets.
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct Packed
    {
        public byte Tag;
        public volatile int Value;
    }

    private struct Counters
    {
        public long First;
        public long Second;
    }

    private static void TestStructAccess()
    {
        Packed packed = new Packed { Tag = 1 };
        UpdatePacked(ref packed);
        if (packed.Tag != 1 || packed.Value != 42)
            throw new Exception("Incorrect packed field access");

        Counters counters = new Counters { First = 1, Second = 2 };
        UpdateCounters(ref counters);
        if (counters.First != 2 || counters.Second != 3)
            throw new Exception("Incorrect atomic field access");
    }

    // Taking the address also tests the body ILC supplies when the caller cannot expand the intrinsic.
    private static unsafe void TestOutOfLineIntrinsics()
    {
        delegate*<ref byte, byte, byte> exchangeByte = &Interlocked.Exchange;
        delegate*<ref byte, byte, byte, byte> compareByte = &Interlocked.CompareExchange;
        delegate*<ref ushort, ushort, ushort> exchangeShort = &Interlocked.Exchange;
        delegate*<ref ushort, ushort, ushort, ushort> compareShort = &Interlocked.CompareExchange;
        delegate*<ref int, int, int> exchangeInt = &Interlocked.Exchange;
        delegate*<ref int, int, int, int> compareInt = &Interlocked.CompareExchange;
        delegate*<ref long, long, long> exchangeLong = &Interlocked.Exchange;
        delegate*<ref long, long, long, long> compareLong = &Interlocked.CompareExchange;

        byte b = 0xFF;
        ushort s = 0xFFFF;
        int i = -1;
        long l = 1L << 40;
        if (exchangeByte(ref b, 0x80) != 0xFF || compareByte(ref b, 1, 0x80) != 0x80 || b != 1 ||
            exchangeShort(ref s, 0x8000) != 0xFFFF || compareShort(ref s, 2, 0x8000) != 0x8000 || s != 2 ||
            exchangeInt(ref i, 4) != -1 || compareInt(ref i, 3, 5) != 4 || i != 4 ||
            exchangeLong(ref l, -1) != 1L << 40 || compareLong(ref l, 4, -1) != -1 || l != 4)
            throw new Exception("Incorrect out-of-line interlocked operation");

        if (Popcnt.IsSupported)
        {
            delegate*<uint, uint> count = &Popcnt.PopCount;
            if (count(0x80000001) != 2)
                throw new Exception("Incorrect out-of-line population count");
        }

        if (ArmBase.Arm64.IsSupported)
        {
            delegate*<long, int> count = &ArmBase.Arm64.LeadingSignCount;
            if (count(-1) != 63 || count(long.MinValue) != 0)
                throw new Exception("Incorrect out-of-line leading sign count");
        }
    }

    // NAOT-LLVM: 64-bit atomics on 32-bit targets must not tear between the two halves of the value, also
    // under contention, and must work on the 4-byte aligned fields of x86 heap objects.
    private sealed class LongHolder
    {
        public int Padding;
        public long Value;
    }

    private static long s_atomic64;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void TestAtomics64(long step)
    {
        LongHolder holder = new LongHolder();
        long local = 0;
        long[] array = new long[3];
        CheckAtomics64(ref s_atomic64, step);
        CheckAtomics64(ref holder.Value, step);
        CheckAtomics64(ref local, step);
        CheckAtomics64(ref array[1], step);

        // x86 aligns heap objects only to 4 bytes, so 8-byte fields may be misaligned. Its atomics accept
        // any address, like the RyuJIT-compiled code does.
        if (RuntimeInformation.ProcessArchitecture == Architecture.X86)
        {
            byte* buffer = stackalloc byte[32];
            long* misaligned = (long*)((((nint)buffer + 7) & ~7) + 4);
            CheckAtomics64(ref *misaligned, step);
            int* misalignedInt = (int*)((nint)buffer + 18);
            *misalignedInt = 1;
            if (Interlocked.CompareExchange(ref *misalignedInt, 2, 1) != 1 || Interlocked.Add(ref *misalignedInt, 3) != 5)
                throw new Exception("Incorrect misaligned 32-bit atomic operation");
        }

#if !CODEGEN_WASM || WASM_THREADS
        // Each thread adds a value with both halves set. A torn update shows as unequal halves.
        s_atomic64 = 0;
        holder.Value = 0;
        const int ThreadCount = 4, Iterations = 20000;
        Thread[] threads = new Thread[ThreadCount];
        for (int i = 0; i < ThreadCount; i++)
        {
            threads[i] = new Thread(() =>
            {
                for (int j = 0; j < Iterations; j++)
                {
                    Interlocked.Add(ref s_atomic64, step);
                    long expected;
                    do
                    {
                        expected = Volatile.Read(ref holder.Value);
                    }
                    while (Interlocked.CompareExchange(ref holder.Value, expected + step, expected) != expected);
                    long observed = Interlocked.Read(ref s_atomic64);
                    if ((int)observed != (int)(observed >> 32))
                        throw new Exception("Torn 64-bit atomic read");
                }
            });
            threads[i].Start();
        }
        foreach (Thread thread in threads)
            thread.Join();

        if (s_atomic64 != step * ThreadCount * Iterations || holder.Value != step * ThreadCount * Iterations)
            throw new Exception("Lost 64-bit atomic update");
#endif
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CheckAtomics64(ref long location, long step)
    {
        location = -1;
        if (Interlocked.Increment(ref location) != 0 || Interlocked.Add(ref location, step) != step ||
            Interlocked.Decrement(ref location) != step - 1 || Interlocked.Exchange(ref location, step << 20) != step - 1 ||
            Interlocked.CompareExchange(ref location, 5, step) != step << 20 ||
            Interlocked.CompareExchange(ref location, -step, step << 20) != step << 20 || Interlocked.Read(ref location) != -step ||
            Interlocked.And(ref location, 0x7FFF_FFFF_0000_FFFF) != -step || Interlocked.Or(ref location, 1L << 40) != (-step & 0x7FFF_FFFF_0000_FFFF) ||
            Volatile.Read(ref location) != ((-step & 0x7FFF_FFFF_0000_FFFF) | (1L << 40)))
            throw new Exception("Incorrect 64-bit atomic operation");

        Volatile.Write(ref location, long.MinValue + step);
        ulong unsigned = Interlocked.Exchange(ref Unsafe.As<long, ulong>(ref location), ulong.MaxValue);
        if (unsigned != (ulong)(long.MinValue + step) || Interlocked.Increment(ref location) != 0)
            throw new Exception("Incorrect unsigned 64-bit atomic operation");
    }

    // NAOT-LLVM: Shared generic code is called through fat function pointers, tagged with a low bit
    // on native targets. Generic virtual methods resolve to such pointers at run time.
    private abstract class GenericVirtualBase
    {
        public abstract string Describe<T>(T value);
    }

    private sealed class GenericVirtualDerived : GenericVirtualBase
    {
        public override string Describe<T>(T value) => Kind<T>() + ":" + value;
    }

    private interface IGenericVirtual
    {
        int Count<T>(T[] values);
    }

    private sealed class GenericVirtualImpl : IGenericVirtual
    {
        public int Count<T>(T[] values) => values.Length;
    }

    private static string Kind<T>() => typeof(T) == typeof(string) ? "S" : typeof(T) == typeof(long) ? "L" : "O";

    private static string DescribeShared<T>(T value) => Kind<T>() + "=" + value;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void TestGenericVirtualMethods()
    {
        GenericVirtualBase described = new GenericVirtualDerived();
        IGenericVirtual counter = new GenericVirtualImpl();
        if (described.Describe("a") != "S:a" || described.Describe(42L) != "L:42" || described.Describe<object>("o") != "O:o" ||
            counter.Count(new string[3]) != 3 || counter.Count(new object[] { 1, 2 }) != 2 || counter.Count(new int[1]) != 1)
            throw new Exception("Incorrect generic virtual method call");

        // A fat function pointer constant carries its tag in the reference to the symbol.
        Func<string, string> virtualDelegate = described.Describe<string>;
        Func<object, string> sharedDelegate = DescribeShared<object>;
        delegate*<string, string> sharedPointer = &DescribeShared<string>;
        if (virtualDelegate("b") != "S:b" || sharedDelegate("c") != "O=c" || sharedPointer("d") != "S=d")
            throw new Exception("Incorrect call through a fat function pointer");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void UpdatePacked(ref Packed packed) => packed.Value = packed.Value + 42;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void UpdateCounters(ref Counters counters)
    {
        if (Interlocked.Exchange(ref counters.First, 2) != 1 ||
            Interlocked.CompareExchange(ref counters.Second, 3, 2) != 2)
            throw new Exception("Incorrect atomic return value");
    }

    // NAOT-LLVM: Log2(ulong) returns an int, also on 32-bit targets, where the count is computed in 64 bits.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TestLog2(ulong large, uint small, nuint native)
    {
        int sum = BitOperations.Log2(large) + BitOperations.Log2(small) + BitOperations.Log2(native);
        if (BitOperations.Log2(large) != 40 || BitOperations.Log2(small) != 5 || BitOperations.Log2(native) != 12 ||
            sum != 57 || (1L << BitOperations.Log2(large)) != 1L << 40 || BitOperations.Log2(large >> 40) != 0)
            throw new Exception("Incorrect Log2");
    }

    // NAOT-LLVM: Math.Round rounds halfway cases to even (llvm.roundeven), not away from zero.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TestRoundToEven(double half, float halfF)
    {
        if (Math.Round(2 + half) != 2 || Math.Round(3 + half) != 4 || Math.Round(-2 - half) != -2 ||
            !double.IsNegative(Math.Round(-half)) || Math.Round(half - 1.0 / (1L << 54)) != 0 ||
            Math.Round(4503599627370497.0 * (2 * half)) != 4503599627370497.0 ||
            MathF.Round(2 + halfF) != 2 || MathF.Round(3 + halfF) != 4 || MathF.Round(-halfF) != 0 ||
            !float.IsNegative(MathF.Round(-halfF)))
            throw new Exception("Incorrect rounding of halfway cases");
    }

    // NAOT-LLVM: Struct loads and stores at a misaligned address, and volatile ones.
    private static unsafe void TestBlockAccess()
    {
        byte* buffer = stackalloc byte[64];
        nint aligned = ((nint)buffer + 15) & ~15;
        Pair pair = new Pair { First = 0x0102030405060708, Second = -2 };

        Blocks.WriteUnaligned(aligned + 1, pair);
        Pair read = Blocks.ReadUnaligned(aligned + 1);
        if (read.First != pair.First || read.Second != pair.Second || *(byte*)(aligned + 1) != 8)
            throw new Exception("Incorrect unaligned struct access");

        Blocks.WriteVolatile(aligned + 32, pair);
        read = Blocks.ReadVolatile(aligned + 32);
        if (read.First != pair.First || read.Second != pair.Second)
            throw new Exception("Incorrect volatile struct access");

        Blocks.CopyUnalignedVolatile(aligned + 19, aligned + 1);
        read = Blocks.ReadUnaligned(aligned + 19);
        if (read.First != pair.First || read.Second != pair.Second)
            throw new Exception("Incorrect unaligned volatile block copy");
    }
}
