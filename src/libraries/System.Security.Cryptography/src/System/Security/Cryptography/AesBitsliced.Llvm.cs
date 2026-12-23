// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers.Binary;
using System.Diagnostics;

namespace System.Security.Cryptography
{
    // The AES block cipher (FIPS 197) for targets without a cryptographic library of the platform.
    //
    // This is a port of "aes_ct64" of BearSSL by Thomas Pornin (MIT license, see THIRD-PARTY-NOTICES.TXT). It is bitsliced:
    // each of eight 64-bit words has one bit of each byte of four blocks, and the S-box is the logic circuit of Boyar and
    // Peralta (https://eprint.iacr.org/2009/191.pdf). It has no table lookups, and no branches or addresses that depend on
    // the key or the data, so its time does not depend on them either. Keep it that way: only lengths may decide anything.
    internal static class AesBitsliced
    {
        internal const int BlockSize = 16;
        internal const int ParallelBlocks = 4;
        internal const int ParallelSize = BlockSize * ParallelBlocks;

        private const int WordsPerRoundKey = 8;
        private const int MaxRounds = 14;
        internal const int MaxScheduleLength = (MaxRounds + 1) * WordsPerRoundKey;

        // The bits of the bytes of four blocks: the lowest bits are in Q0.
        private struct State
        {
            public ulong Q0, Q1, Q2, Q3, Q4, Q5, Q6, Q7;
        }

        // The number of 64-bit words of the expanded key.
        internal static int GetScheduleLength(int keyLength) => (GetRounds(keyLength) + 1) * WordsPerRoundKey;

        private static int GetRounds(int keyLength)
        {
            Debug.Assert(keyLength is 16 or 24 or 32);
            return keyLength / 4 + 6;
        }

        internal static void ExpandKey(ReadOnlySpan<byte> key, Span<ulong> schedule)
        {
            Debug.Assert(schedule.Length == GetScheduleLength(key.Length));

            ReadOnlySpan<byte> roundConstants = [0x01, 0x02, 0x04, 0x08, 0x10, 0x20, 0x40, 0x80, 0x1B, 0x36];
            int keyWords = key.Length / 4;
            Span<uint> words = stackalloc uint[(MaxRounds + 1) * 4];
            words = words.Slice(0, schedule.Length / WordsPerRoundKey * 4);
            for (int i = 0; i < keyWords; i++)
            {
                words[i] = BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(i * 4));
            }
            for (int i = keyWords; i < words.Length; i++)
            {
                uint word = words[i - 1];
                if (i % keyWords == 0)
                {
                    word = SubstituteWord(uint.RotateRight(word, 8)) ^ roundConstants[i / keyWords - 1];
                }
                else if (keyWords > 6 && i % keyWords == 4)
                {
                    word = SubstituteWord(word);
                }
                words[i] = words[i - keyWords] ^ word;
            }

            // Each round key is the same for the four blocks.
            for (int i = 0; i < words.Length; i += 4)
            {
                State q = default;
                Interleave(words.Slice(i, 4), out q.Q0, out q.Q4);
                q.Q1 = q.Q2 = q.Q3 = q.Q0;
                q.Q5 = q.Q6 = q.Q7 = q.Q4;
                Transpose(ref q);
                Store(in q, schedule.Slice(i * 2, WordsPerRoundKey));
            }
            CryptographicOperations.ZeroMemory(System.Runtime.InteropServices.MemoryMarshal.AsBytes(words));
        }

        // Encrypts one to four blocks. The input and the output can be the same.
        internal static void Encrypt(ReadOnlySpan<ulong> schedule, ReadOnlySpan<byte> input, Span<byte> output)
        {
            LoadBlocks(input, out State q);
            AddRoundKey(ref q, schedule);
            for (int i = WordsPerRoundKey; i < schedule.Length - WordsPerRoundKey; i += WordsPerRoundKey)
            {
                SubstituteBytes(ref q);
                ShiftRows(ref q);
                MixColumns(ref q);
                AddRoundKey(ref q, schedule.Slice(i));
            }
            SubstituteBytes(ref q);
            ShiftRows(ref q);
            AddRoundKey(ref q, schedule.Slice(schedule.Length - WordsPerRoundKey));
            StoreBlocks(ref q, output.Slice(0, input.Length));
        }

        // Decrypts one to four blocks. The input and the output can be the same.
        internal static void Decrypt(ReadOnlySpan<ulong> schedule, ReadOnlySpan<byte> input, Span<byte> output)
        {
            LoadBlocks(input, out State q);
            AddRoundKey(ref q, schedule.Slice(schedule.Length - WordsPerRoundKey));
            for (int i = schedule.Length - 2 * WordsPerRoundKey; i > 0; i -= WordsPerRoundKey)
            {
                InverseShiftRows(ref q);
                InverseSubstituteBytes(ref q);
                AddRoundKey(ref q, schedule.Slice(i));
                InverseMixColumns(ref q);
            }
            InverseShiftRows(ref q);
            InverseSubstituteBytes(ref q);
            AddRoundKey(ref q, schedule);
            StoreBlocks(ref q, output.Slice(0, input.Length));
        }

        private static void LoadBlocks(ReadOnlySpan<byte> input, out State q)
        {
            Debug.Assert(input.Length is > 0 and <= ParallelSize && input.Length % BlockSize == 0);

            q = default;
            LoadBlock(input, 0, ref q.Q0, ref q.Q4);
            LoadBlock(input, 1, ref q.Q1, ref q.Q5);
            LoadBlock(input, 2, ref q.Q2, ref q.Q6);
            LoadBlock(input, 3, ref q.Q3, ref q.Q7);
            Transpose(ref q);
        }

        private static void LoadBlock(ReadOnlySpan<byte> input, int index, ref ulong low, ref ulong high)
        {
            if (index * BlockSize < input.Length)
            {
                ReadOnlySpan<byte> block = input.Slice(index * BlockSize, BlockSize);
                Interleave([
                    BinaryPrimitives.ReadUInt32LittleEndian(block),
                    BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(8)),
                    BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(12))], out low, out high);
            }
        }

        private static void StoreBlocks(ref State q, Span<byte> output)
        {
            Transpose(ref q);
            StoreBlock(output, 0, q.Q0, q.Q4);
            StoreBlock(output, 1, q.Q1, q.Q5);
            StoreBlock(output, 2, q.Q2, q.Q6);
            StoreBlock(output, 3, q.Q3, q.Q7);
        }

        private static void StoreBlock(Span<byte> output, int index, ulong low, ulong high)
        {
            if (index * BlockSize < output.Length)
            {
                Span<byte> block = output.Slice(index * BlockSize, BlockSize);
                BinaryPrimitives.WriteUInt32LittleEndian(block, Compact(low));
                BinaryPrimitives.WriteUInt32LittleEndian(block.Slice(4), Compact(high));
                BinaryPrimitives.WriteUInt32LittleEndian(block.Slice(8), Compact(low >> 8));
                BinaryPrimitives.WriteUInt32LittleEndian(block.Slice(12), Compact(high >> 8));
            }
        }

        // Spreads the bytes of the four words of a block over two 64-bit words.
        private static void Interleave(ReadOnlySpan<uint> block, out ulong low, out ulong high)
        {
            low = Spread(block[0]) | (Spread(block[2]) << 8);
            high = Spread(block[1]) | (Spread(block[3]) << 8);
        }

        private static ulong Spread(uint value)
        {
            ulong x = value;
            x = (x | (x << 16)) & 0x0000FFFF0000FFFF;
            return (x | (x << 8)) & 0x00FF00FF00FF00FF;
        }

        private static uint Compact(ulong value)
        {
            ulong x = value & 0x00FF00FF00FF00FF;
            x = (x | (x >> 8)) & 0x0000FFFF0000FFFF;
            return (uint)x | (uint)(x >> 16);
        }

        // Swaps the bits of the words between "bits next to each other" and "one bit of each byte in a word". It is its own
        // inverse.
        private static void Transpose(ref State q)
        {
            Swap(ref q.Q0, ref q.Q1, 0x5555555555555555, 1);
            Swap(ref q.Q2, ref q.Q3, 0x5555555555555555, 1);
            Swap(ref q.Q4, ref q.Q5, 0x5555555555555555, 1);
            Swap(ref q.Q6, ref q.Q7, 0x5555555555555555, 1);

            Swap(ref q.Q0, ref q.Q2, 0x3333333333333333, 2);
            Swap(ref q.Q1, ref q.Q3, 0x3333333333333333, 2);
            Swap(ref q.Q4, ref q.Q6, 0x3333333333333333, 2);
            Swap(ref q.Q5, ref q.Q7, 0x3333333333333333, 2);

            Swap(ref q.Q0, ref q.Q4, 0x0F0F0F0F0F0F0F0F, 4);
            Swap(ref q.Q1, ref q.Q5, 0x0F0F0F0F0F0F0F0F, 4);
            Swap(ref q.Q2, ref q.Q6, 0x0F0F0F0F0F0F0F0F, 4);
            Swap(ref q.Q3, ref q.Q7, 0x0F0F0F0F0F0F0F0F, 4);
        }

        private static void Swap(ref ulong x, ref ulong y, ulong mask, int shift)
        {
            ulong a = x;
            ulong b = y;
            x = (a & mask) | ((b & mask) << shift);
            y = ((a & ~mask) >> shift) | (b & ~mask);
        }

        private static void Store(in State q, Span<ulong> target)
        {
            target[7] = q.Q7;
            target[0] = q.Q0;
            target[1] = q.Q1;
            target[2] = q.Q2;
            target[3] = q.Q3;
            target[4] = q.Q4;
            target[5] = q.Q5;
            target[6] = q.Q6;
        }

        private static void AddRoundKey(ref State q, ReadOnlySpan<ulong> roundKey)
        {
            // One range check for all.
            q.Q7 ^= roundKey[7];
            q.Q0 ^= roundKey[0];
            q.Q1 ^= roundKey[1];
            q.Q2 ^= roundKey[2];
            q.Q3 ^= roundKey[3];
            q.Q4 ^= roundKey[4];
            q.Q5 ^= roundKey[5];
            q.Q6 ^= roundKey[6];
        }

        private static uint SubstituteWord(uint word)
        {
            State q = default;
            q.Q0 = word;
            Transpose(ref q);
            SubstituteBytes(ref q);
            Transpose(ref q);
            return (uint)q.Q0;
        }

        private static void SubstituteBytes(ref State q)
        {
            // The circuit numbers the bits from the highest one.
            ulong x0 = q.Q7, x1 = q.Q6, x2 = q.Q5, x3 = q.Q4, x4 = q.Q3, x5 = q.Q2, x6 = q.Q1, x7 = q.Q0;

            // Top linear transformation.
            ulong y14 = x3 ^ x5;
            ulong y13 = x0 ^ x6;
            ulong y9 = x0 ^ x3;
            ulong y8 = x0 ^ x5;
            ulong t0 = x1 ^ x2;
            ulong y1 = t0 ^ x7;
            ulong y4 = y1 ^ x3;
            ulong y12 = y13 ^ y14;
            ulong y2 = y1 ^ x0;
            ulong y5 = y1 ^ x6;
            ulong y3 = y5 ^ y8;
            ulong t1 = x4 ^ y12;
            ulong y15 = t1 ^ x5;
            ulong y20 = t1 ^ x1;
            ulong y6 = y15 ^ x7;
            ulong y10 = y15 ^ t0;
            ulong y11 = y20 ^ y9;
            ulong y7 = x7 ^ y11;
            ulong y17 = y10 ^ y11;
            ulong y19 = y10 ^ y8;
            ulong y16 = t0 ^ y11;
            ulong y21 = y13 ^ y16;
            ulong y18 = x0 ^ y16;

            // Non-linear section.
            ulong t2 = y12 & y15;
            ulong t3 = y3 & y6;
            ulong t4 = t3 ^ t2;
            ulong t5 = y4 & x7;
            ulong t6 = t5 ^ t2;
            ulong t7 = y13 & y16;
            ulong t8 = y5 & y1;
            ulong t9 = t8 ^ t7;
            ulong t10 = y2 & y7;
            ulong t11 = t10 ^ t7;
            ulong t12 = y9 & y11;
            ulong t13 = y14 & y17;
            ulong t14 = t13 ^ t12;
            ulong t15 = y8 & y10;
            ulong t16 = t15 ^ t12;
            ulong t17 = t4 ^ t14;
            ulong t18 = t6 ^ t16;
            ulong t19 = t9 ^ t14;
            ulong t20 = t11 ^ t16;
            ulong t21 = t17 ^ y20;
            ulong t22 = t18 ^ y19;
            ulong t23 = t19 ^ y21;
            ulong t24 = t20 ^ y18;

            ulong t25 = t21 ^ t22;
            ulong t26 = t21 & t23;
            ulong t27 = t24 ^ t26;
            ulong t28 = t25 & t27;
            ulong t29 = t28 ^ t22;
            ulong t30 = t23 ^ t24;
            ulong t31 = t22 ^ t26;
            ulong t32 = t31 & t30;
            ulong t33 = t32 ^ t24;
            ulong t34 = t23 ^ t33;
            ulong t35 = t27 ^ t33;
            ulong t36 = t24 & t35;
            ulong t37 = t36 ^ t34;
            ulong t38 = t27 ^ t36;
            ulong t39 = t29 & t38;
            ulong t40 = t25 ^ t39;

            ulong t41 = t40 ^ t37;
            ulong t42 = t29 ^ t33;
            ulong t43 = t29 ^ t40;
            ulong t44 = t33 ^ t37;
            ulong t45 = t42 ^ t41;
            ulong z0 = t44 & y15;
            ulong z1 = t37 & y6;
            ulong z2 = t33 & x7;
            ulong z3 = t43 & y16;
            ulong z4 = t40 & y1;
            ulong z5 = t29 & y7;
            ulong z6 = t42 & y11;
            ulong z7 = t45 & y17;
            ulong z8 = t41 & y10;
            ulong z9 = t44 & y12;
            ulong z10 = t37 & y3;
            ulong z11 = t33 & y4;
            ulong z12 = t43 & y13;
            ulong z13 = t40 & y5;
            ulong z14 = t29 & y2;
            ulong z15 = t42 & y9;
            ulong z16 = t45 & y14;
            ulong z17 = t41 & y8;

            // Bottom linear transformation.
            ulong t46 = z15 ^ z16;
            ulong t47 = z10 ^ z11;
            ulong t48 = z5 ^ z13;
            ulong t49 = z9 ^ z10;
            ulong t50 = z2 ^ z12;
            ulong t51 = z2 ^ z5;
            ulong t52 = z7 ^ z8;
            ulong t53 = z0 ^ z3;
            ulong t54 = z6 ^ z7;
            ulong t55 = z16 ^ z17;
            ulong t56 = z12 ^ t48;
            ulong t57 = t50 ^ t53;
            ulong t58 = z4 ^ t46;
            ulong t59 = z3 ^ t54;
            ulong t60 = t46 ^ t57;
            ulong t61 = z14 ^ t57;
            ulong t62 = t52 ^ t58;
            ulong t63 = t49 ^ t58;
            ulong t64 = z4 ^ t59;
            ulong t65 = t61 ^ t62;
            ulong t66 = z1 ^ t63;
            ulong t67 = t64 ^ t65;
            ulong s3 = t53 ^ t66;

            q.Q7 = t59 ^ t63;
            q.Q6 = t64 ^ ~s3;
            q.Q5 = t55 ^ ~t67;
            q.Q4 = s3;
            q.Q3 = t51 ^ t66;
            q.Q2 = t47 ^ t65;
            q.Q1 = t56 ^ ~t62;
            q.Q0 = t48 ^ ~t60;
        }

        // The inverse S-box is the S-box between two inverses of its affine transformation.
        private static void InverseSubstituteBytes(ref State q)
        {
            InverseAffineTransform(ref q);
            SubstituteBytes(ref q);
            InverseAffineTransform(ref q);
        }

        private static void InverseAffineTransform(ref State q)
        {
            ulong q0 = ~q.Q0, q1 = ~q.Q1, q2 = q.Q2, q3 = q.Q3, q4 = q.Q4, q5 = ~q.Q5, q6 = ~q.Q6, q7 = q.Q7;
            q.Q7 = q1 ^ q4 ^ q6;
            q.Q6 = q0 ^ q3 ^ q5;
            q.Q5 = q7 ^ q2 ^ q4;
            q.Q4 = q6 ^ q1 ^ q3;
            q.Q3 = q5 ^ q0 ^ q2;
            q.Q2 = q4 ^ q7 ^ q1;
            q.Q1 = q3 ^ q6 ^ q0;
            q.Q0 = q2 ^ q5 ^ q7;
        }

        private static void ShiftRows(ref State q)
        {
            q.Q0 = ShiftRows(q.Q0);
            q.Q1 = ShiftRows(q.Q1);
            q.Q2 = ShiftRows(q.Q2);
            q.Q3 = ShiftRows(q.Q3);
            q.Q4 = ShiftRows(q.Q4);
            q.Q5 = ShiftRows(q.Q5);
            q.Q6 = ShiftRows(q.Q6);
            q.Q7 = ShiftRows(q.Q7);
        }

        private static ulong ShiftRows(ulong x) =>
            (x & 0x000000000000FFFF)
            | ((x & 0x00000000FFF00000) >> 4)
            | ((x & 0x00000000000F0000) << 12)
            | ((x & 0x0000FF0000000000) >> 8)
            | ((x & 0x000000FF00000000) << 8)
            | ((x & 0xF000000000000000) >> 12)
            | ((x & 0x0FFF000000000000) << 4);

        private static void InverseShiftRows(ref State q)
        {
            q.Q0 = InverseShiftRows(q.Q0);
            q.Q1 = InverseShiftRows(q.Q1);
            q.Q2 = InverseShiftRows(q.Q2);
            q.Q3 = InverseShiftRows(q.Q3);
            q.Q4 = InverseShiftRows(q.Q4);
            q.Q5 = InverseShiftRows(q.Q5);
            q.Q6 = InverseShiftRows(q.Q6);
            q.Q7 = InverseShiftRows(q.Q7);
        }

        private static ulong InverseShiftRows(ulong x) =>
            (x & 0x000000000000FFFF)
            | ((x & 0x000000000FFF0000) << 4)
            | ((x & 0x00000000F0000000) >> 12)
            | ((x & 0x000000FF00000000) << 8)
            | ((x & 0x0000FF0000000000) >> 8)
            | ((x & 0x000F000000000000) << 12)
            | ((x & 0xFFF0000000000000) >> 4);

        private static ulong Rotate16(ulong x) => ulong.RotateRight(x, 16);
        private static ulong Rotate32(ulong x) => ulong.RotateRight(x, 32);

        private static void MixColumns(ref State q)
        {
            ulong q0 = q.Q0, q1 = q.Q1, q2 = q.Q2, q3 = q.Q3, q4 = q.Q4, q5 = q.Q5, q6 = q.Q6, q7 = q.Q7;
            ulong r0 = Rotate16(q0), r1 = Rotate16(q1), r2 = Rotate16(q2), r3 = Rotate16(q3);
            ulong r4 = Rotate16(q4), r5 = Rotate16(q5), r6 = Rotate16(q6), r7 = Rotate16(q7);

            q.Q0 = q7 ^ r7 ^ r0 ^ Rotate32(q0 ^ r0);
            q.Q1 = q0 ^ r0 ^ q7 ^ r7 ^ r1 ^ Rotate32(q1 ^ r1);
            q.Q2 = q1 ^ r1 ^ r2 ^ Rotate32(q2 ^ r2);
            q.Q3 = q2 ^ r2 ^ q7 ^ r7 ^ r3 ^ Rotate32(q3 ^ r3);
            q.Q4 = q3 ^ r3 ^ q7 ^ r7 ^ r4 ^ Rotate32(q4 ^ r4);
            q.Q5 = q4 ^ r4 ^ r5 ^ Rotate32(q5 ^ r5);
            q.Q6 = q5 ^ r5 ^ r6 ^ Rotate32(q6 ^ r6);
            q.Q7 = q6 ^ r6 ^ r7 ^ Rotate32(q7 ^ r7);
        }

        private static void InverseMixColumns(ref State q)
        {
            ulong q0 = q.Q0, q1 = q.Q1, q2 = q.Q2, q3 = q.Q3, q4 = q.Q4, q5 = q.Q5, q6 = q.Q6, q7 = q.Q7;
            ulong r0 = Rotate16(q0), r1 = Rotate16(q1), r2 = Rotate16(q2), r3 = Rotate16(q3);
            ulong r4 = Rotate16(q4), r5 = Rotate16(q5), r6 = Rotate16(q6), r7 = Rotate16(q7);

            q.Q0 = q5 ^ q6 ^ q7 ^ r0 ^ r5 ^ r7 ^ Rotate32(q0 ^ q5 ^ q6 ^ r0 ^ r5);
            q.Q1 = q0 ^ q5 ^ r0 ^ r1 ^ r5 ^ r6 ^ r7 ^ Rotate32(q1 ^ q5 ^ q7 ^ r1 ^ r5 ^ r6);
            q.Q2 = q0 ^ q1 ^ q6 ^ r1 ^ r2 ^ r6 ^ r7 ^ Rotate32(q0 ^ q2 ^ q6 ^ r2 ^ r6 ^ r7);
            q.Q3 = q0 ^ q1 ^ q2 ^ q5 ^ q6 ^ r0 ^ r2 ^ r3 ^ r5 ^ Rotate32(q0 ^ q1 ^ q3 ^ q5 ^ q6 ^ q7 ^ r0 ^ r3 ^ r5 ^ r7);
            q.Q4 = q1 ^ q2 ^ q3 ^ q5 ^ r1 ^ r3 ^ r4 ^ r5 ^ r6 ^ r7 ^ Rotate32(q1 ^ q2 ^ q4 ^ q5 ^ q7 ^ r1 ^ r4 ^ r5 ^ r6);
            q.Q5 = q2 ^ q3 ^ q4 ^ q6 ^ r2 ^ r4 ^ r5 ^ r6 ^ r7 ^ Rotate32(q2 ^ q3 ^ q5 ^ q6 ^ r2 ^ r5 ^ r6 ^ r7);
            q.Q6 = q3 ^ q4 ^ q5 ^ q7 ^ r3 ^ r5 ^ r6 ^ r7 ^ Rotate32(q3 ^ q4 ^ q6 ^ q7 ^ r3 ^ r6 ^ r7);
            q.Q7 = q4 ^ q5 ^ q6 ^ r4 ^ r6 ^ r7 ^ Rotate32(q4 ^ q5 ^ q7 ^ r4 ^ r7);
        }
    }
}
