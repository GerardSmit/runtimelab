// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Buffers;
using System.Buffers.Text;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Text;

// CoreLib has code of its own for the instructions of x86 and ARM64 in the methods below. These tests compare the results
// with simple loops, for lengths around the vector sizes.
internal static partial class Program
{
    private static void PlatformPaths()
    {
        switch (RuntimeInformation.ProcessArchitecture)
        {
            case Architecture.Arm64:
                Check(ArmBase.Arm64.IsSupported && AdvSimd.IsSupported && AdvSimd.Arm64.IsSupported, "AdvSimd.IsSupported");
                break;
            case Architecture.X64 or Architecture.X86:
                Check(Sse42.IsSupported && Popcnt.IsSupported, "Sse42.IsSupported");
                break;
        }

        var random = new Random(318);
        for (int length = 0; length <= 140; length++)
        {
            byte[] bytes = new byte[length];
            random.NextBytes(bytes);
            Base64Paths(bytes);
            HexPaths(bytes);
            TextPaths(random, length);
            SearchPaths(random, length);
            BitPaths(bytes);
        }
        NumberPaths(random);
    }

    private static void Base64Paths(byte[] bytes)
    {
        const string Digits = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        var expected = new StringBuilder();
        for (int i = 0; i < bytes.Length; i += 3)
        {
            int left = bytes.Length - i;
            int bits = (bytes[i] << 16) | (left > 1 ? bytes[i + 1] << 8 : 0) | (left > 2 ? bytes[i + 2] : 0);
            expected.Append(Digits[bits >> 18]).Append(Digits[(bits >> 12) & 63]);
            expected.Append(left > 1 ? Digits[(bits >> 6) & 63] : '=').Append(left > 2 ? Digits[bits & 63] : '=');
        }

        string text = expected.ToString();
        Check(Convert.ToBase64String(bytes) == text, $"Convert.ToBase64String, {bytes.Length} bytes");
        Check(Convert.FromBase64String(text).AsSpan().SequenceEqual(bytes), $"Convert.FromBase64String, {bytes.Length} bytes");
        byte[] utf8 = new byte[text.Length];
        Check(Base64.EncodeToUtf8(bytes, utf8, out _, out int written) == OperationStatus.Done && written == text.Length &&
            Encoding.ASCII.GetString(utf8) == text, $"Base64.EncodeToUtf8, {bytes.Length} bytes");
        Check(Base64.DecodeFromUtf8InPlace(utf8, out written) == OperationStatus.Done && utf8.AsSpan(0, written).SequenceEqual(bytes),
            $"Base64.DecodeFromUtf8InPlace, {bytes.Length} bytes");

        // A character that is not a digit, at each place.
        for (int i = 0; i < text.Length; i += 7)
        {
            char[] invalid = text.ToCharArray();
            invalid[i] = '\u0141'; // The low byte is a digit.
            Check(!Convert.TryFromBase64Chars(invalid, new byte[bytes.Length], out _), $"Convert.TryFromBase64Chars, {bytes.Length} bytes");
        }
    }

    private static void HexPaths(byte[] bytes)
    {
        string text = string.Concat(bytes.Select(b => $"{"0123456789ABCDEF"[b >> 4]}{"0123456789ABCDEF"[b & 15]}"));
        Check(Convert.ToHexString(bytes) == text, $"Convert.ToHexString, {bytes.Length} bytes");
        Check(Convert.FromHexString(text).AsSpan().SequenceEqual(bytes), $"Convert.FromHexString, {bytes.Length} bytes");
        Check(Convert.FromHexString(text.ToLowerInvariant()).AsSpan().SequenceEqual(bytes), $"Convert.FromHexString of lower case, {bytes.Length} bytes");
        if (bytes.Length >= 16)
        {
            var guid = new Guid(bytes.AsSpan(0, 16), bigEndian: true);
            string digits = text[..32].ToLowerInvariant();
            string formatted = $"{digits[..8]}-{digits[8..12]}-{digits[12..16]}-{digits[16..20]}-{digits[20..]}";
            Check(guid.ToString() == formatted && Guid.Parse(formatted) == guid, $"Guid {formatted}");
        }
    }

    private static void TextPaths(Random random, int length)
    {
        // ASCII only, and with other characters from some place on.
        for (int other = 0; other <= length; other += Math.Max(1, length / 5))
        {
            char[] chars = new char[length];
            for (int i = 0; i < length; i++)
                chars[i] = i < other ? (char)random.Next(1, 128) : "aZ\u00E9\u07FF\u0800\uFFFD"[random.Next(6)];
            var utf8 = new System.Collections.Generic.List<byte>();
            foreach (char c in chars)
            {
                if (c < 0x80)
                    utf8.Add((byte)c);
                else if (c < 0x800)
                    utf8.AddRange([(byte)(0xC0 | c >> 6), (byte)(0x80 | c & 63)]);
                else
                    utf8.AddRange([(byte)(0xE0 | c >> 12), (byte)(0x80 | c >> 6 & 63), (byte)(0x80 | c & 63)]);
            }

            string text = new string(chars), what = $"{length} characters, ASCII up to {other}";
            byte[] bytes = utf8.ToArray();
            Check(Encoding.UTF8.GetByteCount(text) == bytes.Length, $"UTF8.GetByteCount, {what}");
            Check(Encoding.UTF8.GetBytes(text).AsSpan().SequenceEqual(bytes), $"UTF8.GetBytes, {what}");
            Check(Encoding.UTF8.GetCharCount(bytes) == length && Encoding.UTF8.GetString(bytes) == text, $"UTF8.GetString, {what}");
            Check(System.Text.Unicode.Utf8.IsValid(bytes), $"Utf8.IsValid, {what}");
            Check(Ascii.IsValid(text) == chars.All(c => c < 0x80), $"Ascii.IsValid, {what}");
            Check(Ascii.IsValid(bytes) == bytes.All(b => b < 0x80), $"Ascii.IsValid of bytes, {what}");

            string upper = new string(Array.ConvertAll(chars, c => c is >= 'a' and <= 'z' ? (char)(c - 32) : c));
            Check(string.Equals(text, upper, StringComparison.OrdinalIgnoreCase), $"OrdinalIgnoreCase, {what}");
            bool ascii = chars.All(c => c < 0x80);
            Check(Ascii.EqualsIgnoreCase(text, upper) == ascii, $"Ascii.EqualsIgnoreCase, {what}");
            Check(Ascii.Equals(bytes, text) == ascii, $"Ascii.Equals, {what}");
            if (bytes.Length != 0)
            {
                bytes[random.Next(bytes.Length)] = 0xFF;
                Check(!System.Text.Unicode.Utf8.IsValid(bytes), $"Utf8.IsValid of an invalid byte, {what}");
            }
        }
    }

    private static readonly SearchValues<char> s_asciiSet = SearchValues.Create("x#7Z ");
    private static readonly SearchValues<char> s_otherSet = SearchValues.Create("x\u00E9\u0431\u4E00z\uFFFD09QW");
    private static readonly SearchValues<byte> s_byteSet = SearchValues.Create([0, 9, 77, 130, 200, 255, 17, 18, 45]);
    private static readonly SearchValues<string> s_oneString = SearchValues.Create(["needle"], StringComparison.Ordinal);
    private static readonly SearchValues<string> s_strings = SearchValues.Create(["needle", "NEST", "pin"], StringComparison.OrdinalIgnoreCase);

    private static void SearchPaths(Random random, int length)
    {
        char[] chars = new char[length];
        byte[] bytes = new byte[length];
        Array.Fill(chars, 'm');
        Array.Fill(bytes, (byte)100);
        string what = $"{length} elements";
        Check(chars.AsSpan().IndexOfAny(s_asciiSet) < 0 && chars.AsSpan().IndexOfAny(s_otherSet) < 0 && bytes.AsSpan().IndexOfAny(s_byteSet) < 0,
            $"IndexOfAny without a match, {what}");
        if (length == 0)
            return;

        int first = random.Next(length), last = random.Next(first, length);
        chars[first] = chars[last] = '#';
        bytes[first] = bytes[last] = 200;
        Check(chars.AsSpan().IndexOfAny(s_asciiSet) == first && chars.AsSpan().LastIndexOfAny(s_asciiSet) == last, $"IndexOfAny of ASCII, {what}");
        Check(bytes.AsSpan().IndexOfAny(s_byteSet) == first && bytes.AsSpan().LastIndexOfAny(s_byteSet) == last, $"IndexOfAny of bytes, {what}");
        chars[first] = chars[last] = '\u4E00';
        Check(chars.AsSpan().IndexOfAny(s_otherSet) == first && chars.AsSpan().LastIndexOfAny(s_otherSet) == last, $"IndexOfAny of other characters, {what}");
        Check(chars.AsSpan().IndexOfAnyExcept('m') == first, $"IndexOfAnyExcept, {what}");

        string text = new string('m', first) + "needle" + new string('n', length - first);
        Check(text.AsSpan().IndexOfAny(s_oneString) == first && text.IndexOf("needle", StringComparison.Ordinal) == first, $"search of a string, {what}");
        Check(text.ToUpperInvariant().AsSpan().IndexOfAny(s_strings) == first, $"search of several strings, {what}");
    }

    private static void BitPaths(byte[] bytes)
    {
        uint crc = 0, expected = 0;
        int bits = 0;
        foreach (byte b in bytes)
        {
            crc = BitOperations.Crc32C(crc, b);
            expected ^= b;
            for (int i = 0; i < 8; i++)
            {
                expected = (expected >> 1) ^ ((expected & 1) != 0 ? 0x82F63B78 : 0);
                bits += b >> i & 1;
            }
        }
        Check(crc == expected, $"BitOperations.Crc32C, {bytes.Length} bytes");

        int counted = 0;
        for (int i = 0; i + 8 <= bytes.Length; i += 8)
        {
            ulong value = BitConverter.ToUInt64(bytes, i);
            counted += BitOperations.PopCount(value);
            int leading = 0, trailing = 0;
            while (leading < 64 && (value >> (63 - leading) & 1) == 0)
                leading++;
            while (trailing < 64 && (value >> trailing & 1) == 0)
                trailing++;
            Check(BitOperations.LeadingZeroCount(value) == leading && BitOperations.TrailingZeroCount(value) == trailing, $"zero counts of {value}");
            Check(BitOperations.Crc32C(0u, value) == bytes.AsSpan(i, 8).ToArray().Aggregate(0u, BitOperations.Crc32C), $"BitOperations.Crc32C of {value}");
        }
        for (int i = bytes.Length & ~7; i < bytes.Length; i++)
            counted += BitOperations.PopCount((uint)bytes[i]);
        Check(counted == bits, $"BitOperations.PopCount, {bytes.Length} bytes");
    }

    private static void NumberPaths(Random random)
    {
        for (int i = 0; i < 1000; i++)
        {
            ulong a = (ulong)random.NextInt64(long.MinValue, long.MaxValue), b = (ulong)random.NextInt64(long.MinValue, long.MaxValue);
            ulong high = Math.BigMul(a, b, out ulong low);
            BigInteger product = (BigInteger)a * b;
            Check(high == (ulong)(product >> 64) && low == (ulong)(product & ulong.MaxValue), $"Math.BigMul({a}, {b})");

            double x = BitConverter.UInt64BitsToDouble(a & 0x800FFFFFFFFFFFFF | 0x3FF0000000000000);
            double y = BitConverter.UInt64BitsToDouble(b & 0x800FFFFFFFFFFFFF | 0x4000000000000000);
            Check(Math.Max(x, y) == (x > y ? x : y) && Math.Min(x, y) == (x < y ? x : y), $"Math.Max({x}, {y})");
            Check(Math.Round(x * 100) == Math.Floor(x * 100 + 0.5) || Math.Abs(x * 100 % 1) == 0.5, $"Math.Round({x * 100})");
            Check(Math.CopySign(x, y) == (b >> 63 != 0 ? -Math.Abs(x) : Math.Abs(x)), $"Math.CopySign({x}, {y})");
        }
        Check(double.IsNaN(Math.Max(Opaque(double.NaN), 1)) && double.IsNaN(Math.Min(1, Opaque(double.NaN))), "Math.Max of NaN");
        Check(double.IsNegative(Math.Min(Opaque(0.0), -0.0)) && !double.IsNegative(Math.Max(Opaque(-0.0), 0.0)), "Math.Min of zeros");

        for (int i = 0; i <= ushort.MaxValue; i += 3)
        {
            Half half = BitConverter.UInt16BitsToHalf((ushort)i);
            if (!Half.IsNaN(half))
                Check((Half)(float)half == half && (Half)(double)half == half, $"conversions of Half {i}");
        }

        Matrix4x4 matrix = Matrix4x4.CreateFromYawPitchRoll(Opaque(0.5f), 0.25f, 0.125f) * Matrix4x4.CreateTranslation(1, 2, 3);
        Matrix4x4 transposed = Matrix4x4.Transpose(matrix);
        for (int row = 0; row < 4; row++)
            for (int column = 0; column < 4; column++)
                Check(matrix[row, column] == transposed[column, row], "Matrix4x4.Transpose");
        Check(Matrix4x4.Invert(matrix, out Matrix4x4 inverse), "Matrix4x4.Invert");
        Matrix4x4 identity = matrix * inverse - Matrix4x4.Identity;
        for (int row = 0; row < 4; row++)
            for (int column = 0; column < 4; column++)
                Check(MathF.Abs(identity[row, column]) < 1e-5f, "Matrix4x4.Invert, product");
    }
}
