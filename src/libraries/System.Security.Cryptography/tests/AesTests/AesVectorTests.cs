// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.IO;
using Test.Cryptography;
using Xunit;

namespace System.Security.Cryptography.Tests
{
    // The example vectors of FIPS 197 and NIST SP 800-38A, one-shot and in pieces, and what the implementation has to handle
    // apart from the algorithm: several blocks at a time, buffers that overlap, and padding.
    public static class AesVectorTests
    {
        private const string Key128 = "2b7e151628aed2a6abf7158809cf4f3c";
        private const string Key192 = "8e73b0f7da0e6452c810f32b809079e562f8ead2522c6b7b";
        private const string Key256 = "603deb1015ca71be2b73aef0857d77811f352c073b6108d72d9810a30914dff4";
        private const string Iv = "000102030405060708090a0b0c0d0e0f";
        private const string Plaintext =
            "6bc1bee22e409f96e93d7e117393172aae2d8a571e03ac9c9eb76fac45af8e51" +
            "30c81c46a35ce411e5fbc1191a0a52eff69f2445df4f9b17ad2b417be66c3710";

        // SP 800-38A, F.1, F.2 and F.3.
        public static IEnumerable<object[]> ModeVectors()
        {
            yield return [CipherMode.ECB, 0, Key128, Plaintext, "3ad77bb40d7a3660a89ecaf32466ef97f5d3d58503b9699de785895a96fdbaaf43b1cd7f598ece23881b00e3ed0306887b0c785e27e8ad3f8223207104725dd4"];
            yield return [CipherMode.ECB, 0, Key192, Plaintext, "bd334f1d6e45f25ff712a214571fa5cc974104846d0ad3ad7734ecb3ecee4eefef7afd2270e2e60adce0ba2face6444e9a4b41ba738d6c72fb16691603c18e0e"];
            yield return [CipherMode.ECB, 0, Key256, Plaintext, "f3eed1bdb5d2a03c064b5a7e3db181f8591ccb10d410ed26dc5ba74a31362870b6ed21b99ca6f4f9f153e7b1beafed1d23304b7a39f9f3ff067d8d8f9e24ecc7"];
            yield return [CipherMode.CBC, 0, Key128, Plaintext, "7649abac8119b246cee98e9b12e9197d5086cb9b507219ee95db113a917678b273bed6b8e3c1743b7116e69e222295163ff1caa1681fac09120eca307586e1a7"];
            yield return [CipherMode.CBC, 0, Key192, Plaintext, "4f021db243bc633d7178183a9fa071e8b4d9ada9ad7dedf4e5e738763f69145a571b242012fb7ae07fa9baac3df102e008b0e27988598881d920a9e64f5615cd"];
            yield return [CipherMode.CBC, 0, Key256, Plaintext, "f58c4c04d6e5f1ba779eabfb5f7bfbd69cfc4e967edb808d679f777bc6702c7d39f23369a9d9bacfa530e26304231461b2eb05e2c39be9fcda6c19078c6a9d1b"];
            yield return [CipherMode.CFB, 8, Key128, Plaintext.Substring(0, 36), "3b79424c9c0dd436bace9e0ed4586a4f32b9"];
            yield return [CipherMode.CFB, 8, Key192, Plaintext.Substring(0, 36), "cda2521ef0a905ca44cd057cbf0d47a0678a"];
            yield return [CipherMode.CFB, 8, Key256, Plaintext.Substring(0, 36), "dc1f1a8520a64db55fcc8ac554844e889700"];
            yield return [CipherMode.CFB, 128, Key128, Plaintext, "3b3fd92eb72dad20333449f8e83cfb4ac8a64537a0b3a93fcde3cdad9f1ce58b26751f67a3cbb140b1808cf187a4f4dfc04b05357c5d1c0eeac4c66f9ff7f2e6"];
            yield return [CipherMode.CFB, 128, Key192, Plaintext, "cdc80d6fddf18cab34c25909c99a417467ce7f7f81173621961a2b70171d3d7a2e1e8a1dd59b88b1c8e60fed1efac4c9c05f9f9ca9834fa042ae8fba584b09ff"];
            yield return [CipherMode.CFB, 128, Key256, Plaintext, "dc7e84bfda79164b7ecd8486985d386039ffed143b28b1c832113c6331e5407bdf10132415e54b92a13ed0a8267ae2f975a385741ab9cef82031623d55b1e471"];
        }

        [Theory]
        // FIPS 197, appendix C.
        [InlineData("000102030405060708090a0b0c0d0e0f", "69c4e0d86a7b0430d8cdb78070b4c55a")]
        [InlineData("000102030405060708090a0b0c0d0e0f1011121314151617", "dda97ca4864cdfe06eaf70a0ec0d7191")]
        [InlineData("000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f", "8ea2b7ca516745bfeafc49904b496089")]
        public static void Fips197(string key, string expected)
        {
            byte[] plaintext = "00112233445566778899aabbccddeeff".HexToByteArray();
            using Aes aes = Aes.Create();
            aes.Key = key.HexToByteArray();
            Assert.Equal(expected.HexToByteArray(), aes.EncryptEcb(plaintext, PaddingMode.None));
            Assert.Equal(plaintext, aes.DecryptEcb(expected.HexToByteArray(), PaddingMode.None));
        }

        [Theory]
        [MemberData(nameof(ModeVectors))]
        public static void OneShot(CipherMode mode, int feedbackSize, string key, string plaintext, string ciphertext)
        {
            using Aes aes = Create(mode, feedbackSize, key);
            byte[] plain = plaintext.HexToByteArray();
            byte[] cipher = ciphertext.HexToByteArray();
            Assert.Equal(cipher, Transform(aes, plain, encrypting: true));
            Assert.Equal(plain, Transform(aes, cipher, encrypting: false));
            // Again, with the ciphers that the object keeps.
            Assert.Equal(cipher, Transform(aes, plain, encrypting: true));
            Assert.Equal(plain, Transform(aes, cipher, encrypting: false));
        }

        [Theory]
        [MemberData(nameof(ModeVectors))]
        public static void Streaming(CipherMode mode, int feedbackSize, string key, string plaintext, string ciphertext)
        {
            using Aes aes = Create(mode, feedbackSize, key);
            byte[] plain = plaintext.HexToByteArray();
            byte[] cipher = ciphertext.HexToByteArray();
            foreach (int pieceLength in new[] { 1, 7, 16, 17, 48, 64, 100 })
            {
                using ICryptoTransform encryptor = aes.CreateEncryptor();
                using ICryptoTransform decryptor = aes.CreateDecryptor();
                // A transform starts again after its last block.
                for (int i = 0; i < 2; i++)
                {
                    Assert.Equal(cipher, TransformPieces(encryptor, plain, pieceLength));
                    Assert.Equal(plain, TransformPieces(decryptor, cipher, pieceLength));
                }
            }
        }

        [Fact]
        public static void BuffersThatOverlap()
        {
            using Aes aes = Create(CipherMode.CBC, 0, Key256);
            byte[] iv = Iv.HexToByteArray();
            byte[] plain = new byte[1000];
            for (int i = 0; i < plain.Length; i++)
            {
                plain[i] = (byte)(i * 7);
            }
            byte[] cipher = aes.EncryptCbc(plain, iv);

            foreach (int shift in new[] { 0, 1, 15, 16, 17, 64, 100 })
            {
                byte[] buffer = new byte[cipher.Length + shift];
                cipher.CopyTo(buffer, 0);
                int written = aes.DecryptCbc(buffer.AsSpan(0, cipher.Length), iv, buffer.AsSpan(shift));
                Assert.Equal(plain, buffer.AsSpan(shift, written).ToArray());

                cipher.CopyTo(buffer, shift);
                written = aes.DecryptCbc(buffer.AsSpan(shift), iv, buffer);
                Assert.Equal(plain, buffer.AsSpan(0, written).ToArray());
            }
        }

        [Theory]
        [InlineData("00000000000000000000000000000000")] // No padding has the length 0.
        [InlineData("00000000000000000000000000000011")] // Longer than a block.
        [InlineData("00000000000000000000000000030203")]
        [InlineData("0f101010101010101010101010101010")]
        public static void InvalidPadding(string lastBlock)
        {
            using Aes aes = Create(CipherMode.CBC, 0, Key256);
            byte[] iv = Iv.HexToByteArray();
            byte[] cipher = aes.EncryptCbc((Plaintext + lastBlock).HexToByteArray(), iv, PaddingMode.None);

            Assert.Throws<CryptographicException>(() => aes.DecryptCbc(cipher, iv, PaddingMode.PKCS7));
            byte[] destination = new byte[cipher.Length];
            Assert.Throws<CryptographicException>(() => aes.DecryptCbc(cipher, iv, destination, PaddingMode.PKCS7));
            // The plaintext does not stay behind.
            Assert.Equal(new byte[cipher.Length], destination);

            aes.Padding = PaddingMode.PKCS7;
            using ICryptoTransform decryptor = aes.CreateDecryptor();
            Assert.Throws<CryptographicException>(() => decryptor.TransformFinalBlock(cipher, 0, cipher.Length));
            Assert.Throws<CryptographicException>(() => aes.DecryptCbc(cipher.AsSpan(1), iv, PaddingMode.PKCS7));
        }

        // From .NET on Windows (CNG).
        [Theory]
        [InlineData(PaddingMode.PKCS7, "993F48C817946D0CCBA1D7C53813CF8441E613D2CB47645DC1825884ADD9B9C9973BF274D80FF5B8D3F57DB6FC1F54183910F3EBC71E00D9B27CF786A7AF250AB85E63ED27DE6E066F7C3CC17E44F367")]
        [InlineData(PaddingMode.ANSIX923, "993F48C817946D0CCBA1D7C53813CF8441E613D2CB47645DC1825884ADD9B9C9973BF274D80FF5B8D3F57DB6FC1F54183910F3EBC71E00D9B27CF786A7AF250AE9FC02042995F78187E65091E27D433A")]
        public static void DecryptsDataOfWindows(PaddingMode padding, string ciphertext)
        {
            using Aes aes = Create(CipherMode.CBC, 0, Key256);
            byte[] plain = "The quick brown fox jumps over the lazy dog, and again, and again: \u00e9\u20ac"u8.ToArray();
            byte[] iv = Iv.HexToByteArray();
            Assert.Equal(plain, aes.DecryptCbc(ciphertext.HexToByteArray(), iv, padding));
            Assert.Equal(ciphertext, aes.EncryptCbc(plain, iv, padding).ByteArrayToHex(), ignoreCase: true);
        }

        [Fact]
        public static void NewKeysDiffer()
        {
            using Aes first = Aes.Create();
            using Aes second = Aes.Create();
            Assert.Equal(32, first.Key.Length);
            Assert.NotEqual(first.Key, second.Key);
            Assert.NotEqual(first.IV, second.IV);
            byte[] key = first.Key;
            first.GenerateKey();
            Assert.NotEqual(key, first.Key);
        }

        private static Aes Create(CipherMode mode, int feedbackSize, string key)
        {
            Aes aes = Aes.Create();
            aes.Mode = mode;
            aes.Padding = PaddingMode.None;
            if (feedbackSize != 0)
            {
                aes.FeedbackSize = feedbackSize;
            }
            aes.Key = key.HexToByteArray();
            aes.IV = Iv.HexToByteArray();
            return aes;
        }

        private static byte[] Transform(Aes aes, byte[] input, bool encrypting) => (aes.Mode, encrypting) switch
        {
            (CipherMode.ECB, true) => aes.EncryptEcb(input, PaddingMode.None),
            (CipherMode.ECB, false) => aes.DecryptEcb(input, PaddingMode.None),
            (CipherMode.CBC, true) => aes.EncryptCbc(input, aes.IV, PaddingMode.None),
            (CipherMode.CBC, false) => aes.DecryptCbc(input, aes.IV, PaddingMode.None),
            (_, true) => aes.EncryptCfb(input, aes.IV, PaddingMode.None, aes.FeedbackSize),
            (_, false) => aes.DecryptCfb(input, aes.IV, PaddingMode.None, aes.FeedbackSize),
        };

        private static byte[] TransformPieces(ICryptoTransform transform, byte[] input, int pieceLength)
        {
            using MemoryStream output = new MemoryStream();
            using (CryptoStream stream = new CryptoStream(output, transform, CryptoStreamMode.Write, leaveOpen: true))
            {
                for (int i = 0; i < input.Length; i += pieceLength)
                {
                    stream.Write(input, i, Math.Min(pieceLength, input.Length - i));
                }
            }
            return output.ToArray();
        }
    }
}
