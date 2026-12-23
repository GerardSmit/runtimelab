// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Runtime.InteropServices;
using Internal.Cryptography;

namespace System.Security.Cryptography
{
    // AES for browser-wasm and wasi-wasm, which have no cryptographic library of the platform.
    internal sealed partial class AesImplementation
    {
        private static UniversalCryptoTransform CreateTransformCore(
            CipherMode cipherMode,
            PaddingMode paddingMode,
            ReadOnlySpan<byte> key,
            byte[]? iv,
            int blockSize,
            int paddingSize,
            int feedbackSizeInBytes,
            bool encrypting)
        {
            BasicSymmetricCipher cipher = new ManagedAesCipher(cipherMode, key, iv, blockSize, paddingSize, feedbackSizeInBytes, encrypting);
            return UniversalCryptoTransform.Create(paddingMode, cipher, encrypting);
        }

        private static ManagedAesCipherLite CreateLiteCipher(
            CipherMode cipherMode,
            ReadOnlySpan<byte> key,
            ReadOnlySpan<byte> iv,
            int blockSize,
            int paddingSize,
            int feedbackSizeInBytes,
            bool encrypting)
        {
            Debug.Assert(blockSize == AesBitsliced.BlockSize);
            return new ManagedAesCipherLite(cipherMode, key, iv, paddingSize, feedbackSizeInBytes, encrypting);
        }

        // The cipher of a transform, which starts again with its IV after the final block.
        private sealed class ManagedAesCipher : BasicSymmetricCipher
        {
            private readonly ManagedAesCipherLite _cipher;

            internal ManagedAesCipher(CipherMode cipherMode, ReadOnlySpan<byte> key, byte[]? iv, int blockSize, int paddingSize, int feedbackSizeInBytes, bool encrypting)
                : base(cipherMode.GetCipherIv(iv), blockSize, paddingSize)
            {
                _cipher = new ManagedAesCipherLite(cipherMode, key, IV, PaddingSizeInBytes, feedbackSizeInBytes, encrypting);
            }

            public override int Transform(ReadOnlySpan<byte> input, Span<byte> output) => _cipher.Transform(input, output);

            public override int TransformFinal(ReadOnlySpan<byte> input, Span<byte> output)
            {
                int written = _cipher.TransformFinal(input, output);
                _cipher.Reset(IV);
                return written;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _cipher.Dispose();
                }
                base.Dispose(disposing);
            }
        }

        // The modes. The callers take care of the padding, so the input always consists of whole blocks.
        private sealed class ManagedAesCipherLite : ILiteSymmetricCipher
        {
            private const int BlockSize = AesBitsliced.BlockSize;

            private readonly CipherMode _mode;
            private readonly int _feedbackSize;
            private readonly bool _encrypting;
            // The expanded key, in native memory that is cleared at the end.
            private readonly FixedMemoryKeyBox _schedule;
            // The IV, and then what the mode mixes into the next block.
            private readonly byte[] _chain = new byte[BlockSize];

            internal ManagedAesCipherLite(CipherMode mode, ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, int paddingSize, int feedbackSize, bool encrypting)
            {
                if (mode is not (CipherMode.CBC or CipherMode.ECB or CipherMode.CFB))
                {
                    throw new NotSupportedException();
                }

                _mode = mode;
                _feedbackSize = feedbackSize;
                _encrypting = encrypting;
                PaddingSizeInBytes = paddingSize;

                Span<ulong> schedule = stackalloc ulong[AesBitsliced.MaxScheduleLength];
                schedule = schedule.Slice(0, AesBitsliced.GetScheduleLength(key.Length));
                AesBitsliced.ExpandKey(key, schedule);
                Span<byte> bytes = MemoryMarshal.AsBytes(schedule);
                _schedule = new FixedMemoryKeyBox(bytes);
                CryptographicOperations.ZeroMemory(bytes);

                Reset(iv);
            }

            public int BlockSizeInBytes => BlockSize;
            public int PaddingSizeInBytes { get; }

            public void Dispose()
            {
                _schedule.Dispose();
                CryptographicOperations.ZeroMemory(_chain);
            }

            public void Reset(ReadOnlySpan<byte> iv)
            {
                if (_mode != CipherMode.ECB)
                {
                    Debug.Assert(iv.Length == BlockSize);
                    iv.CopyTo(_chain);
                }
            }

            public int TransformFinal(ReadOnlySpan<byte> input, Span<byte> output) => Transform(input, output);

            public int Transform(ReadOnlySpan<byte> input, Span<byte> output)
            {
                Debug.Assert(input.Length % PaddingSizeInBytes == 0);
                Debug.Assert(input.Length <= output.Length);

                if (input.IsEmpty)
                {
                    return 0;
                }

                // In place is fine, but not when the output overwrites input that is still to come.
                if (input.Overlaps(output, out int offset) && offset != 0)
                {
                    byte[] rented = CryptoPool.Rent(input.Length);
                    try
                    {
                        TransformBlocks(input, rented);
                        rented.AsSpan(0, input.Length).CopyTo(output);
                    }
                    finally
                    {
                        CryptoPool.Return(rented, clearSize: input.Length);
                    }
                }
                else
                {
                    TransformBlocks(input, output);
                }
                return input.Length;
            }

            private void TransformBlocks(ReadOnlySpan<byte> input, Span<byte> output)
            {
                bool addedRef = false;
                try
                {
                    _schedule.DangerousAddRef(ref addedRef);
                    ReadOnlySpan<ulong> schedule = MemoryMarshal.Cast<byte, ulong>(_schedule.DangerousKeySpan);
                    output = output.Slice(0, input.Length);
                    switch (_mode)
                    {
                        case CipherMode.ECB:
                            TransformEcb(schedule, input, output);
                            break;
                        case CipherMode.CBC when _encrypting:
                            EncryptCbc(schedule, input, output);
                            break;
                        case CipherMode.CBC:
                            DecryptCbc(schedule, input, output);
                            break;
                        case CipherMode.CFB when _feedbackSize == 1:
                            TransformCfb8(schedule, input, output);
                            break;
                        default:
                            TransformCfb128(schedule, input, output);
                            break;
                    }
                }
                finally
                {
                    if (addedRef)
                    {
                        _schedule.DangerousRelease();
                    }
                }
            }

            private void TransformEcb(ReadOnlySpan<ulong> schedule, ReadOnlySpan<byte> input, Span<byte> output)
            {
                while (!input.IsEmpty)
                {
                    int count = Math.Min(input.Length, AesBitsliced.ParallelSize);
                    if (_encrypting)
                    {
                        AesBitsliced.Encrypt(schedule, input.Slice(0, count), output);
                    }
                    else
                    {
                        AesBitsliced.Decrypt(schedule, input.Slice(0, count), output);
                    }
                    input = input.Slice(count);
                    output = output.Slice(count);
                }
            }

            // Each block needs the one before it.
            private void EncryptCbc(ReadOnlySpan<ulong> schedule, ReadOnlySpan<byte> input, Span<byte> output)
            {
                Span<byte> chain = _chain;
                for (int i = 0; i < input.Length; i += BlockSize)
                {
                    Xor(chain, input.Slice(i, BlockSize), chain);
                    AesBitsliced.Encrypt(schedule, chain, chain);
                    chain.CopyTo(output.Slice(i));
                }
            }

            private void DecryptCbc(ReadOnlySpan<ulong> schedule, ReadOnlySpan<byte> input, Span<byte> output)
            {
                Span<byte> chain = _chain;
                Span<byte> buffer = stackalloc byte[AesBitsliced.ParallelSize];
                while (!input.IsEmpty)
                {
                    ReadOnlySpan<byte> blocks = input.Slice(0, Math.Min(input.Length, AesBitsliced.ParallelSize));
                    AesBitsliced.Decrypt(schedule, blocks, buffer);
                    Xor(buffer, chain, buffer.Slice(0, BlockSize));
                    Xor(buffer.Slice(BlockSize), blocks.Slice(0, blocks.Length - BlockSize), buffer.Slice(BlockSize));
                    // Before the output overwrites it.
                    blocks.Slice(blocks.Length - BlockSize).CopyTo(chain);
                    buffer.Slice(0, blocks.Length).CopyTo(output);
                    input = input.Slice(blocks.Length);
                    output = output.Slice(blocks.Length);
                }
                CryptographicOperations.ZeroMemory(buffer);
            }

            private void TransformCfb128(ReadOnlySpan<ulong> schedule, ReadOnlySpan<byte> input, Span<byte> output)
            {
                Span<byte> chain = _chain;
                Span<byte> buffer = stackalloc byte[AesBitsliced.ParallelSize];
                while (!input.IsEmpty)
                {
                    // The ciphertext goes into the next block: only decryption has it for several blocks.
                    ReadOnlySpan<byte> blocks = input.Slice(0, Math.Min(input.Length, _encrypting ? BlockSize : AesBitsliced.ParallelSize));
                    chain.CopyTo(buffer);
                    blocks.Slice(0, blocks.Length - BlockSize).CopyTo(buffer.Slice(BlockSize));
                    if (!_encrypting)
                    {
                        blocks.Slice(blocks.Length - BlockSize).CopyTo(chain);
                    }
                    Span<byte> keyStream = buffer.Slice(0, blocks.Length);
                    AesBitsliced.Encrypt(schedule, keyStream, keyStream);
                    Xor(keyStream, blocks, output);
                    if (_encrypting)
                    {
                        output.Slice(0, BlockSize).CopyTo(chain);
                    }
                    input = input.Slice(blocks.Length);
                    output = output.Slice(blocks.Length);
                }
                CryptographicOperations.ZeroMemory(buffer);
            }

            private void TransformCfb8(ReadOnlySpan<ulong> schedule, ReadOnlySpan<byte> input, Span<byte> output)
            {
                Span<byte> chain = _chain;
                Span<byte> keyStream = stackalloc byte[BlockSize];
                for (int i = 0; i < input.Length; i++)
                {
                    AesBitsliced.Encrypt(schedule, chain, keyStream);
                    byte source = input[i];
                    byte result = (byte)(source ^ keyStream[0]);
                    output[i] = result;
                    chain.Slice(1).CopyTo(chain);
                    chain[BlockSize - 1] = _encrypting ? result : source;
                }
                CryptographicOperations.ZeroMemory(keyStream);
            }

            // The length is the one of the second operand.
            private static void Xor(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right, Span<byte> output)
            {
                ReadOnlySpan<ulong> leftWords = MemoryMarshal.Cast<byte, ulong>(left.Slice(0, right.Length));
                ReadOnlySpan<ulong> rightWords = MemoryMarshal.Cast<byte, ulong>(right);
                Span<ulong> outputWords = MemoryMarshal.Cast<byte, ulong>(output.Slice(0, right.Length));
                for (int i = 0; i < rightWords.Length; i++)
                {
                    outputWords[i] = leftWords[i] ^ rightWords[i];
                }
            }
        }
    }
}
