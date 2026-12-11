// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Buffers;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using System.Text.Unicode;

// Tests CoreLib code paths that use PackedSimd (searching, Base64, UTF-8, hex, GUIDs, Matrix4x4) against scalar
// reference implementations.
public static unsafe partial class Program
{
    private static void TestCoreLib()
    {
        Section("SearchValuesChar");
        TestSearchValuesChar();
        Section("SearchValuesByte");
        TestSearchValuesByte();
        Section("SearchValuesString");
        TestSearchValuesString();
        Section("SpanSearch");
        TestSpanSearch();
        Section("Base64");
        TestBase64();
        Section("Utf8");
        TestUtf8();
        Section("Ascii");
        TestAscii();
        Section("Hex");
        TestHex();
        Section("Guid");
        TestGuid();
        Section("Matrix4x4");
        TestMatrix4x4();
    }

    private static readonly char[] s_charAlphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789 \t\r\n<>&\"'.,;:!?-_=+*/\\()[]{}éüßñ€中文😀\u0080ÿĀ翿￿".ToCharArray();

    private static string RandomString(Random random, int length, string? alphabet = null)
    {
        char[] chars = new char[length];
        for (int i = 0; i < length; i++)
        {
            chars[i] = alphabet != null ? alphabet[random.Next(alphabet.Length)] : s_charAlphabet[random.Next(s_charAlphabet.Length)];
        }
        return new string(chars);
    }

    private static byte[] RandomBytes(Random random, int length)
    {
        byte[] bytes = new byte[length];
        random.NextBytes(bytes);
        return bytes;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Searching
    // ------------------------------------------------------------------------------------------------------------

    private static int RIndexOfAny<T>(ReadOnlySpan<T> span, ReadOnlySpan<T> values) where T : IEquatable<T>
    {
        for (int i = 0; i < span.Length; i++)
        {
            foreach (T value in values)
            {
                if (span[i].Equals(value))
                {
                    return i;
                }
            }
        }
        return -1;
    }

    private static int RLastIndexOfAny<T>(ReadOnlySpan<T> span, ReadOnlySpan<T> values) where T : IEquatable<T>
    {
        for (int i = span.Length - 1; i >= 0; i--)
        {
            if (values.Contains(span[i]))
            {
                return i;
            }
        }
        return -1;
    }

    private static int RIndexOfAnyExcept<T>(ReadOnlySpan<T> span, ReadOnlySpan<T> values) where T : IEquatable<T>
    {
        for (int i = 0; i < span.Length; i++)
        {
            if (!values.Contains(span[i]))
            {
                return i;
            }
        }
        return -1;
    }

    private static readonly string[] s_charSets =
    [
        "a", "aeiou", "xyz123", " \t\r\n", "<>&\"'", "0123456789", "éü", "€中", "a€", "AZaz09", ".-_",
        "abcdefghijklmnopqrstuvwxyz", "!\"#$%&'()*+,-./:;<=>?@[\\]^_`{|}~", "\u0000\u007F", "￿", "😀",
        "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789éüßñ€",
    ];

    private static void TestSearchValuesChar()
    {
        Random random = new Random(1234);
        foreach (string set in s_charSets)
        {
            SearchValues<char> values = SearchValues.Create(set);
            for (int iteration = 0; iteration < 60; iteration++)
            {
                int length = iteration < 40 ? iteration : random.Next(40, 300);
                string haystack = RandomString(random, length);
                if (iteration % 3 == 0)
                {
                    // Mostly characters that do not match.
                    haystack = RandomString(random, length, "qwrtpsdfghjklmnbvcQWRTPSDFGHJKLMNBVC") + (iteration % 2 == 0 ? set[0].ToString() : "");
                }
                ReadOnlySpan<char> span = haystack;
                string name = $"SearchValues<char>(\"{set}\") in \"{haystack}\"";
                Check(name + ".IndexOfAny", span.IndexOfAny(values) == RIndexOfAny(span, set));
                Check(name + ".LastIndexOfAny", span.LastIndexOfAny(values) == RLastIndexOfAny(span, set));
                Check(name + ".IndexOfAnyExcept", span.IndexOfAnyExcept(values) == RIndexOfAnyExcept(span, set));
                Check(name + ".ContainsAny", span.ContainsAny(values) == (RIndexOfAny(span, set) >= 0));
                Check(name + ".Contains", values.Contains(haystack.Length > 0 ? haystack[0] : 'x') == set.Contains(haystack.Length > 0 ? haystack[0] : 'x'));
                Check(name + " string.IndexOfAny", haystack.IndexOfAny(set.ToCharArray()) == RIndexOfAny(span, set));
                if (set.Length >= 3)
                {
                    Check(name + ".IndexOfAny(3)", span.IndexOfAny(set[0], set[1], set[2]) == RIndexOfAny(span, set.AsSpan(0, 3)));
                }
            }
        }
    }

    private static void TestSearchValuesByte()
    {
        Random random = new Random(42);
        byte[][] sets =
        [
            [0], [1, 2, 3], [(byte)'a', (byte)'e', (byte)'i', (byte)'o', (byte)'u'], [0x80, 0xFF], [0x7F, 0x80], [10, 13, 32, 9],
            [0, 10, 20, 30, 40, 50, 60, 70, 80, 90, 100, 110, 120, 130, 140, 150, 160, 170, 180, 190, 200],
        ];
        foreach (byte[] set in sets)
        {
            SearchValues<byte> values = SearchValues.Create(set);
            for (int iteration = 0; iteration < 60; iteration++)
            {
                int length = iteration < 40 ? iteration : random.Next(40, 300);
                byte[] haystack = RandomBytes(random, length);
                if (iteration % 2 == 0)
                {
                    for (int i = 0; i < haystack.Length; i++)
                    {
                        while (Array.IndexOf(set, haystack[i]) >= 0 && i != length - 1)
                        {
                            haystack[i]++;
                        }
                    }
                }
                ReadOnlySpan<byte> span = haystack;
                string name = $"SearchValues<byte>({Format(set)}) in {Format(haystack)}";
                Check(name + ".IndexOfAny", span.IndexOfAny(values) == RIndexOfAny(span, set));
                Check(name + ".LastIndexOfAny", span.LastIndexOfAny(values) == RLastIndexOfAny(span, set));
                Check(name + ".IndexOfAnyExcept", span.IndexOfAnyExcept(values) == RIndexOfAnyExcept(span, set));
            }
        }
    }

    private static int RIndexOfAnyString(string haystack, string[] needles, StringComparison comparison)
    {
        int best = -1;
        foreach (string needle in needles)
        {
            int index = haystack.IndexOf(needle, comparison);
            if (index >= 0 && (best < 0 || index < best))
            {
                best = index;
            }
        }
        return best;
    }

    private static int RIndexOfAnyStringScalar(string haystack, string[] needles, bool ignoreCase)
    {
        for (int i = 0; i < haystack.Length; i++)
        {
            foreach (string needle in needles)
            {
                if (i + needle.Length <= haystack.Length)
                {
                    bool match = true;
                    for (int j = 0; j < needle.Length && match; j++)
                    {
                        char a = haystack[i + j], b = needle[j];
                        match = a == b || (ignoreCase && char.ToUpperInvariant(a) == char.ToUpperInvariant(b));
                    }
                    if (match)
                    {
                        return i;
                    }
                }
            }
        }
        return -1;
    }

    private static void TestSearchValuesString()
    {
        Random random = new Random(7);
        string[][] needleSets =
        [
            ["foo", "bar"], ["hello", "world", "wasm"], ["abc", "abd", "abe", "xyz", "q"], ["needle"], ["Teddy", "SIMD", "vector", "packed", "lanes", "Shuffle"],
        ];
        foreach (string[] needles in needleSets)
        {
            foreach (bool ignoreCase in new[] { false, true })
            {
                StringComparison comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                SearchValues<string> values = SearchValues.Create(needles, comparison);
                for (int iteration = 0; iteration < 40; iteration++)
                {
                    string haystack = RandomString(random, random.Next(0, 120), "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ ");
                    if (iteration % 2 == 0 && haystack.Length > 10)
                    {
                        string needle = needles[random.Next(needles.Length)];
                        if (ignoreCase)
                        {
                            needle = needle.ToUpperInvariant();
                        }
                        int at = random.Next(haystack.Length - 5);
                        haystack = haystack.Substring(0, at) + needle + haystack.Substring(at);
                    }
                    int expected = RIndexOfAnyStringScalar(haystack, needles, ignoreCase);
                    Check($"SearchValues<string>([{string.Join(",", needles)}], {comparison}) in \"{haystack}\"", haystack.AsSpan().IndexOfAny(values) == expected);
                    Check($"string.IndexOf in \"{haystack}\"", RIndexOfAnyString(haystack, needles, comparison) == expected);
                }
            }
        }
    }

    private static void TestSpanSearch()
    {
        Random random = new Random(99);
        for (int length = 0; length < 100; length++)
        {
            byte[] bytes = RandomBytes(random, length);
            char[] chars = RandomString(random, length).ToCharArray();
            for (int position = -1; position < length; position += Math.Max(1, length / 7))
            {
                byte[] b = (byte[])bytes.Clone();
                char[] c = (char[])chars.Clone();
                for (int i = 0; i < length; i++)
                {
                    if (b[i] == 0xAB) b[i] = 0;
                    if (c[i] == 'Q') c[i] = 'q';
                }
                if (position >= 0)
                {
                    b[position] = 0xAB;
                    c[position] = 'Q';
                }
                Check($"Span<byte>.IndexOf({length}, {position})", b.AsSpan().IndexOf((byte)0xAB) == position);
                Check($"Span<char>.IndexOf({length}, {position})", c.AsSpan().IndexOf('Q') == position);
                Check($"Span<byte>.Count({length}, {position})", b.AsSpan().Count((byte)0xAB) == (position >= 0 ? 1 : 0));
                Check($"Span<char>.SequenceEqual({length})", c.AsSpan().SequenceEqual((char[])c.Clone()));
                Check($"string.Equals(OrdinalIgnoreCase)({length})",
                      string.Equals(new string(c), new string(c).ToUpperInvariant(), StringComparison.OrdinalIgnoreCase) == RIgnoreCaseEquals(new string(c), new string(c).ToUpperInvariant()));
            }
        }
    }

    private static bool RIgnoreCaseEquals(string a, string b)
    {
        if (a.Length != b.Length)
        {
            return false;
        }
        for (int i = 0; i < a.Length; i++)
        {
            if (char.ToUpperInvariant(a[i]) != char.ToUpperInvariant(b[i]))
            {
                return false;
            }
        }
        return true;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Base64
    // ------------------------------------------------------------------------------------------------------------

    private const string Base64Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

    private static string RBase64(byte[] data)
    {
        StringBuilder builder = new StringBuilder();
        for (int i = 0; i < data.Length; i += 3)
        {
            int remaining = Math.Min(3, data.Length - i);
            int chunk = data[i] << 16 | (remaining > 1 ? data[i + 1] << 8 : 0) | (remaining > 2 ? data[i + 2] : 0);
            builder.Append(Base64Alphabet[(chunk >> 18) & 63]);
            builder.Append(Base64Alphabet[(chunk >> 12) & 63]);
            builder.Append(remaining > 1 ? Base64Alphabet[(chunk >> 6) & 63] : '=');
            builder.Append(remaining > 2 ? Base64Alphabet[chunk & 63] : '=');
        }
        return builder.ToString();
    }

    private static void TestBase64()
    {
        Random random = new Random(64);
        for (int length = 0; length < 400; length += (length < 100 ? 1 : 13))
        {
            byte[] data = RandomBytes(random, length);
            string expected = RBase64(data);
            string name = $"Base64({length})";

            string encoded = Convert.ToBase64String(data);
            Check(name + " Convert.ToBase64String", encoded == expected);
            Check(name + " Convert.FromBase64String", Convert.FromBase64String(expected).AsSpan().SequenceEqual(data));

            byte[] utf8 = new byte[Base64.GetMaxEncodedToUtf8Length(length)];
            OperationStatus status = Base64.EncodeToUtf8(data, utf8, out int consumed, out int written);
            Check(name + " Base64.EncodeToUtf8", status == OperationStatus.Done && consumed == length && Encoding.ASCII.GetString(utf8, 0, written) == expected);

            byte[] decoded = new byte[Base64.GetMaxDecodedFromUtf8Length(written)];
            status = Base64.DecodeFromUtf8(utf8.AsSpan(0, written), decoded, out consumed, out int decodedLength);
            Check(name + " Base64.DecodeFromUtf8", status == OperationStatus.Done && decoded.AsSpan(0, decodedLength).SequenceEqual(data));

            string url = Base64Url.EncodeToString(data);
            Check(name + " Base64Url.EncodeToString", url == expected.TrimEnd('=').Replace('+', '-').Replace('/', '_'));
            Check(name + " Base64Url.DecodeFromChars", Base64Url.DecodeFromChars(url).AsSpan().SequenceEqual(data));

            if (length > 0)
            {
                // Corrupt one character.
                char[] corrupted = expected.ToCharArray();
                int at = random.Next(corrupted.Length);
                corrupted[at] = "!*~é\u0000"[random.Next(5)];
                Check(name + " invalid", !Convert.TryFromBase64Chars(corrupted, new byte[length + 3], out _));
            }
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // UTF-8
    // ------------------------------------------------------------------------------------------------------------

    private static byte[] RUtf8Encode(string text)
    {
        List<byte> bytes = new List<byte>();
        for (int i = 0; i < text.Length; i++)
        {
            int c = text[i];
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                c = char.ConvertToUtf32(text[i], text[i + 1]);
                i++;
            }
            else if (char.IsSurrogate(text[i]))
            {
                c = 0xFFFD;
            }

            if (c < 0x80)
            {
                bytes.Add((byte)c);
            }
            else if (c < 0x800)
            {
                bytes.Add((byte)(0xC0 | (c >> 6)));
                bytes.Add((byte)(0x80 | (c & 0x3F)));
            }
            else if (c < 0x10000)
            {
                bytes.Add((byte)(0xE0 | (c >> 12)));
                bytes.Add((byte)(0x80 | ((c >> 6) & 0x3F)));
                bytes.Add((byte)(0x80 | (c & 0x3F)));
            }
            else
            {
                bytes.Add((byte)(0xF0 | (c >> 18)));
                bytes.Add((byte)(0x80 | ((c >> 12) & 0x3F)));
                bytes.Add((byte)(0x80 | ((c >> 6) & 0x3F)));
                bytes.Add((byte)(0x80 | (c & 0x3F)));
            }
        }
        return bytes.ToArray();
    }

    // Returns the decoded text, or null for invalid UTF-8.
    private static string? RUtf8Decode(byte[] bytes)
    {
        StringBuilder builder = new StringBuilder();
        int i = 0;
        while (i < bytes.Length)
        {
            int b = bytes[i];
            int length = b < 0x80 ? 1 : (b & 0xE0) == 0xC0 ? 2 : (b & 0xF0) == 0xE0 ? 3 : (b & 0xF8) == 0xF0 ? 4 : 0;
            if (length == 0 || i + length > bytes.Length)
            {
                return null;
            }
            int c = length == 1 ? b : b & (0x7F >> length);
            for (int j = 1; j < length; j++)
            {
                if ((bytes[i + j] & 0xC0) != 0x80)
                {
                    return null;
                }
                c = (c << 6) | (bytes[i + j] & 0x3F);
            }
            int minimum = length switch { 1 => 0, 2 => 0x80, 3 => 0x800, _ => 0x10000 };
            if (c < minimum || c > 0x10FFFF || (c >= 0xD800 && c <= 0xDFFF))
            {
                return null;
            }
            builder.Append(char.ConvertFromUtf32(c));
            i += length;
        }
        return builder.ToString();
    }

    private static void TestUtf8()
    {
        Random random = new Random(8);
        string[] pieces = ["a", "Hello, World! ", "0123456789abcdef", "é", "ü", "ß", "€", "中文", "😀", "\u0000", "\u007F", "\u0080", "߿", "ࠀ", "￿", "\uD800", "\uDFFF"];
        for (int iteration = 0; iteration < 300; iteration++)
        {
            StringBuilder builder = new StringBuilder();
            int count = random.Next(0, 40);
            for (int i = 0; i < count; i++)
            {
                // Long ASCII runs take the vectorized paths.
                builder.Append(i % 4 == 0 ? new string('x', random.Next(0, 70)) : pieces[random.Next(pieces.Length)]);
            }
            string text = builder.ToString();
            byte[] expected = RUtf8Encode(text);
            string name = $"UTF-8 \"{text}\"";

            byte[] encoded = Encoding.UTF8.GetBytes(text);
            Check(name + " GetBytes", encoded.AsSpan().SequenceEqual(expected));
            Check(name + " GetByteCount", Encoding.UTF8.GetByteCount(text) == expected.Length);

            string? decoded = RUtf8Decode(expected);
            Check(name + " valid", decoded != null && Utf8.IsValid(expected));
            Check(name + " GetString", decoded != null && Encoding.UTF8.GetString(expected) == decoded);
            Check(name + " GetCharCount", decoded != null && Encoding.UTF8.GetCharCount(expected) == decoded.Length);

            char[] chars = new char[expected.Length + 1];
            OperationStatus status = Utf8.ToUtf16(expected, chars, out int read, out int written);
            Check(name + " Utf8.ToUtf16", status == OperationStatus.Done && read == expected.Length && decoded == new string(chars, 0, written));

            // Corrupt the bytes and compare validation.
            if (expected.Length > 0)
            {
                byte[] corrupted = (byte[])expected.Clone();
                corrupted[random.Next(corrupted.Length)] = (byte)random.Next(0x80, 0x100);
                bool valid = RUtf8Decode(corrupted) != null;
                Check(name + " corrupted IsValid", Utf8.IsValid(corrupted) == valid);
                if (valid)
                {
                    Check(name + " corrupted GetString", Encoding.UTF8.GetString(corrupted) == RUtf8Decode(corrupted));
                }
            }
        }

        // Random bytes.
        for (int iteration = 0; iteration < 200; iteration++)
        {
            byte[] bytes = RandomBytes(random, random.Next(0, 100));
            if (iteration % 2 == 0)
            {
                for (int i = 0; i < bytes.Length; i++)
                {
                    bytes[i] &= 0x7F;
                }
                if (bytes.Length > 0 && iteration % 4 == 0)
                {
                    bytes[random.Next(bytes.Length)] |= 0x80;
                }
            }
            string? decoded = RUtf8Decode(bytes);
            Check($"Utf8.IsValid({Format(bytes)})", Utf8.IsValid(bytes) == (decoded != null));
            if (decoded != null)
            {
                Check($"UTF8.GetString({Format(bytes)})", Encoding.UTF8.GetString(bytes) == decoded);
            }
        }
    }

    private static void TestAscii()
    {
        Random random = new Random(5);
        for (int iteration = 0; iteration < 200; iteration++)
        {
            string text = RandomString(random, random.Next(0, 120), iteration % 2 == 0 ? "abcXYZ019 !~" : null);
            bool isAscii = true;
            foreach (char c in text)
            {
                isAscii &= c < 0x80;
            }
            Check($"Ascii.IsValid(\"{text}\")", Ascii.IsValid(text) == isAscii);
            byte[] latin = Encoding.Latin1.GetBytes(text);
            Check($"Ascii.IsValid(bytes \"{text}\")", Ascii.IsValid(latin) == Array.TrueForAll(latin, b => b < 0x80));
            if (isAscii)
            {
                string upper = text.ToUpperInvariant();
                Check($"Ascii.EqualsIgnoreCase(\"{text}\")", Ascii.EqualsIgnoreCase(text, upper));
                Check($"Ascii.Equals(\"{text}\")", Ascii.Equals(text, Encoding.ASCII.GetBytes(text)));
                char[] destination = new char[text.Length];
                Ascii.ToUpper(text, destination, out int written);
                Check($"Ascii.ToUpper(\"{text}\")", new string(destination, 0, written) == upper);
                Check($"Encoding.ASCII.GetString(\"{text}\")", Encoding.ASCII.GetString(Encoding.ASCII.GetBytes(text)) == text);
            }
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Hex, GUIDs and Matrix4x4
    // ------------------------------------------------------------------------------------------------------------

    private static string RHex(byte[] data, bool lower)
    {
        string digits = lower ? "0123456789abcdef" : "0123456789ABCDEF";
        StringBuilder builder = new StringBuilder();
        foreach (byte b in data)
        {
            builder.Append(digits[b >> 4]).Append(digits[b & 15]);
        }
        return builder.ToString();
    }

    private static void TestHex()
    {
        Random random = new Random(16);
        for (int length = 0; length < 200; length += (length < 64 ? 1 : 9))
        {
            byte[] data = RandomBytes(random, length);
            Check($"Convert.ToHexString({length})", Convert.ToHexString(data) == RHex(data, false));
            Check($"Convert.ToHexStringLower({length})", Convert.ToHexStringLower(data) == RHex(data, true));
            Check($"Convert.FromHexString({length})", Convert.FromHexString(RHex(data, true)).AsSpan().SequenceEqual(data));
        }
    }

    private static void TestGuid()
    {
        Random random = new Random(128);
        for (int iteration = 0; iteration < 100; iteration++)
        {
            byte[] bytes = RandomBytes(random, 16);
            Guid guid = new Guid(bytes);
            int a = BitConverter.ToInt32(bytes, 0);
            short b = BitConverter.ToInt16(bytes, 4), c = BitConverter.ToInt16(bytes, 6);
            string expected = $"{a:x8}-{b:x4}-{c:x4}-{RHex(bytes[8..10], true)}-{RHex(bytes[10..16], true)}";
            Check($"Guid.ToString({expected})", guid.ToString() == expected);
            Check($"Guid.ToString(N)({expected})", guid.ToString("N") == expected.Replace("-", ""));
            Check($"Guid.Parse({expected})", Guid.Parse(expected) == guid && Guid.Parse(expected.ToUpperInvariant()) == guid);
            Check($"Guid.Equals({expected})", guid.Equals(new Guid(bytes)) && !guid.Equals(Guid.Empty) == (guid != Guid.Empty));
        }
    }

    private static void TestMatrix4x4()
    {
        Random random = new Random(44);
        for (int iteration = 0; iteration < 50; iteration++)
        {
            float[] m = new float[16];
            for (int i = 0; i < 16; i++)
            {
                m[i] = (float)(random.NextDouble() * 4 - 2) + (i % 5 == 0 ? 8 : 0); // Diagonally dominant, so invertible.
            }
            Matrix4x4 matrix = new Matrix4x4(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15]);
            bool inverted = Matrix4x4.Invert(matrix, out Matrix4x4 inverse);
            Matrix4x4 product = matrix * inverse;
            bool ok = inverted;
            for (int row = 0; row < 4; row++)
            {
                for (int column = 0; column < 4; column++)
                {
                    ok &= Math.Abs(product[row, column] - (row == column ? 1f : 0f)) < 1e-4f;
                }
            }
            Check($"Matrix4x4.Invert({matrix})", ok);

            Matrix4x4 transposed = Matrix4x4.Transpose(matrix);
            bool transposeOk = true;
            for (int row = 0; row < 4; row++)
            {
                for (int column = 0; column < 4; column++)
                {
                    transposeOk &= transposed[row, column] == matrix[column, row];
                }
            }
            Check($"Matrix4x4.Transpose({matrix})", transposeOk);
        }
    }
}
