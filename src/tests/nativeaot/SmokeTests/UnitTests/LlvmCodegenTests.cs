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
        TestCrc32(0x3837363534333231);
        TestVectorIntrinsics();
        TestVector128(Vector128.Create(-1, 2, -3, 4), Vector128.Create((byte)15, 0, 1, 2, 16, 255, 7, 8, 3, 4, 5, 6, 9, 10, 11, 12));
        TestStructAccess();
        TestBlockAccess();
        TestSerialize();
        TestNativeLibcalls(-0x123456789ABCDE, 0xF123456789ABCDEF, 0x100000005, -1099511627776.0, 9223372036854775808.0f);
        return 100;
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
            if (Popcnt.IsSupported != popcnt || Lzcnt.IsSupported != lzcnt)
                throw new Exception("x86 features disagree with CPUID");

#pragma warning disable SYSLIB5004 // X86Base.DivRem is experimental.
            if (X86Base.DivRem((uint)value, 1u, 3u) != (1431655781u, 1u) ||
                X86Base.DivRem((uint)value, -1, 3) != (-1431655749, -1))
                throw new Exception("Incorrect x86 division");
            if (X86Base.X64.IsSupported)
            {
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
