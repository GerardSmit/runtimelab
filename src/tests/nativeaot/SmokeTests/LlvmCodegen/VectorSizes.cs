// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Vector<T> has 16 bytes, but 32 with AVX2, and 64 with AVX-512 if the app asks for that. The JIT handles vectors of 16
// bytes itself and leaves the others to the managed implementations. What could go wrong: a conversion or an operation
// takes a wider Vector<T> for one of 16 bytes, and loses the upper elements or fails to compile. test-native.ps1 also
// runs this test with AVX2.

using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

internal static partial class Program
{
    private static void VectorSizes()
    {
        VectorSizesOf<byte>();
        VectorSizesOf<sbyte>();
        VectorSizesOf<short>();
        VectorSizesOf<ushort>();
        VectorSizesOf<int>();
        VectorSizesOf<uint>();
        VectorSizesOf<long>();
        VectorSizesOf<ulong>();
        VectorSizesOf<nint>();
        VectorSizesOf<nuint>();
        VectorSizesOf<float>();
        VectorSizesOf<double>();
    }

    private static class VectorConstants
    {
        public static readonly Vector<uint> Lower = Vector128.Create(1u, 2, 3, 4).AsVector();
        public static readonly Vector<uint> Ones = Vector<uint>.AllBitsSet;
        public static readonly Vector<uint> Sevens = new Vector<uint>(7);
    }

    // The JIT reads this field as a constant, because the type has no static constructor.
    private static class VectorDefault
    {
        public static readonly Vector<uint> Value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreDefaultConstant(ref Vector<uint> destination) => destination = VectorDefault.Value;

    // Only the lower half of the result was set, and the upper half was what the stack had.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector<uint> DefaultConstant() => VectorDefault.Value;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector<uint> LowerConstant() => VectorConstants.Lower;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector<uint> OnesConstant() => VectorConstants.Ones;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector<uint> SevensConstant() => VectorConstants.Sevens;

    private static class VectorConversions<T>
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector<T> From128(Vector128<T> value) => value.AsVector();

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector<T> From256(Vector256<T> value) => value.AsVector();

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector<T> From512(Vector512<T> value) => value.AsVector();

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector128<T> To128(Vector<T> value) => value.AsVector128();

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector256<T> To256(Vector<T> value) => value.AsVector256();

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector512<T> To512(Vector<T> value) => value.AsVector512();

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector128<T> RoundTrip(Vector128<T> value) => value.AsVector().AsVector128();

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector256<T> Widen(Vector128<T> value) => value.ToVector256();

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector128<T> WidenUnsafe(Vector128<T> value) => value.ToVector256Unsafe().GetLower();

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector512<T> Widen(Vector256<T> value) => value.ToVector512();

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector256<T> WidenUnsafe(Vector256<T> value) => value.ToVector512Unsafe().GetLower();

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector128<T> Lower(Vector256<T> value) => value.GetLower();

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector128<T> Upper(Vector256<T> value) => value.GetUpper();

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector256<T> Lower(Vector512<T> value) => value.GetLower();

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector256<T> Upper(Vector512<T> value) => value.GetUpper();

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector256<T> Swap(Vector256<T> value) => value.WithLower(value.GetUpper()).WithUpper(value.GetLower());

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector512<T> Swap(Vector512<T> value) => value.WithLower(value.GetUpper()).WithUpper(value.GetLower());

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector<T> Zero() => Vector<T>.Zero;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector<T> AllBitsSet() => Vector<T>.AllBitsSet;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector<T> Create(T value) => Vector.Create(value);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector<T> CreateScalar(T value) => Vector.CreateScalar(value);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector<T> Load(ref T source) => Vector.LoadUnsafe(ref source);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Store(Vector<T> value, ref T destination) => value.StoreUnsafe(ref destination);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static T Element(Vector<T> value, int index) => value.GetElement(index);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static T First(Vector<T> value) => value.ToScalar();

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector<T> WithElement(Vector<T> value, int index, T element) => value.WithElement(index, element);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static T Sum(Vector<T> value) => Vector.Sum(value);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static T Dot(Vector<T> left, Vector<T> right) => Vector.Dot(left, right);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector<T> Add(Vector<T> left, Vector<T> right) => left + right;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector<T> Maximum(Vector<T> left, Vector<T> right) => Vector.Max(left, right);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector<T> Select(Vector<T> mask, Vector<T> left, Vector<T> right) => Vector.ConditionalSelect(mask, left, right);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Vector<T> Complement(Vector<T> value) => ~value;

        // The results of the comparisons of whole vectors, see ExpectedEquality.
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int Equality(Vector<T> left, Vector<T> right) =>
            ((left == right) ? 1 : 0) | ((left != right) ? 2 : 0) |
            (Vector.EqualsAll(left, right) ? 4 : 0) | (Vector.EqualsAny(left, right) ? 8 : 0);
    }

    // Checks that a vector has the given elements, followed by zeros.
    private static void CheckVector<TVector, T>(TVector vector, ReadOnlySpan<T> expected, string what)
        where TVector : struct where T : unmanaged, INumber<T>
    {
        ReadOnlySpan<T> elements = MemoryMarshal.CreateReadOnlySpan(
            ref Unsafe.As<TVector, T>(ref vector), Unsafe.SizeOf<TVector>() / Unsafe.SizeOf<T>());

        int count = Math.Min(elements.Length, expected.Length);
        Check(elements.Slice(0, count).SequenceEqual(expected.Slice(0, count)), $"{what} of {typeof(T)}");
        Check(!elements.Slice(count).ContainsAnyExcept(T.Zero), $"zeros after {what} of {typeof(T)}");
    }

    private static void VectorSizesOf<T>() where T : unmanaged, INumber<T>
    {
        string type = typeof(T).ToString();
        int size = Unsafe.SizeOf<T>();
        int count = Vector<T>.Count;
        Check(Unsafe.SizeOf<Vector<T>>() == count * size, $"size of Vector<{type}>");

        var values = new T[64 / size];
        var others = new T[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = T.CreateTruncating(i + 1);
            others[i] = T.CreateTruncating(values.Length - i);
        }

        ReadOnlySpan<T> expected = values;
        ReadOnlySpan<T> of128 = expected.Slice(0, 16 / size);
        ReadOnlySpan<T> of256 = expected.Slice(0, 32 / size);
        Vector128<T> vector128 = Vector128.Create(expected);
        Vector256<T> vector256 = Vector256.Create(expected);
        Vector512<T> vector512 = Vector512.Create(expected);
        var vector = new Vector<T>(values);
        var other = new Vector<T>(others);
        ReadOnlySpan<T> ofVector = expected.Slice(0, count);

        CheckVector(vector, ofVector, "constructor");
        CheckVector(VectorConversions<T>.From128(vector128), of128, "Vector128.AsVector");
        CheckVector(VectorConversions<T>.From256(vector256), of256, "Vector256.AsVector");
        CheckVector(VectorConversions<T>.From512(vector512), expected, "Vector512.AsVector");
        CheckVector(VectorConversions<T>.To128(vector), ofVector, "AsVector128");
        CheckVector(VectorConversions<T>.To256(vector), ofVector, "AsVector256");
        CheckVector(VectorConversions<T>.To512(vector), ofVector, "AsVector512");
        CheckVector(VectorConversions<T>.RoundTrip(vector128), of128, "AsVector and AsVector128");

        CheckVector(VectorConversions<T>.Widen(vector128), of128, "ToVector256");
        CheckVector(VectorConversions<T>.WidenUnsafe(vector128), of128, "ToVector256Unsafe");
        CheckVector(VectorConversions<T>.Widen(vector256), of256, "ToVector512");
        CheckVector(VectorConversions<T>.WidenUnsafe(vector256), of256, "ToVector512Unsafe");
        CheckVector(VectorConversions<T>.Lower(vector256), of128, "Vector256.GetLower");
        CheckVector(VectorConversions<T>.Upper(vector256), of256.Slice(of128.Length), "Vector256.GetUpper");
        CheckVector(VectorConversions<T>.Lower(vector512), of256, "Vector512.GetLower");
        CheckVector(VectorConversions<T>.Upper(vector512), expected.Slice(of256.Length), "Vector512.GetUpper");

        T[] swapped = [.. of256.Slice(of128.Length), .. of128];
        CheckVector(VectorConversions<T>.Swap(vector256), swapped, "halves of Vector256");
        swapped = [.. expected.Slice(of256.Length), .. of256];
        CheckVector(VectorConversions<T>.Swap(vector512), swapped, "halves of Vector512");

        CheckVector(VectorConversions<T>.Zero(), ReadOnlySpan<T>.Empty, "Zero");
        CheckVector(VectorConversions<T>.CreateScalar(values[2]), [values[2]], "CreateScalar");
        CheckVector(VectorConversions<T>.Load(ref values[0]), ofVector, "LoadUnsafe");
        Check(!VectorConversions<T>.AllBitsSet().Equals(VectorConversions<T>.Zero()), $"AllBitsSet of {type}");

        // Every byte, because the elements of the floating-point types are NaN.
        Vector<T> ones = VectorConversions<T>.AllBitsSet();
        CheckVector(Unsafe.BitCast<Vector<T>, Vector<byte>>(ones), Filled<byte>(count * size, 0xFF), "AllBitsSet");
        CheckVector(Unsafe.BitCast<Vector<T>, Vector<byte>>(VectorConversions<T>.Complement(ones)), ReadOnlySpan<byte>.Empty, "complement");

        var stored = new T[count + 1];
        VectorConversions<T>.Store(vector, ref stored[0]);
        Check(stored.AsSpan(0, count).SequenceEqual(ofVector) && (stored[count] == T.Zero), $"StoreUnsafe of {type}");

        CheckVector(VectorConversions<T>.Create(values[4 % values.Length]), Filled(count, values[4 % values.Length]), "Create");

        T sum = T.Zero;
        T dot = T.Zero;
        var added = new T[count];
        var maximum = new T[count];
        for (int i = 0; i < count; i++)
        {
            sum = T.CreateTruncating(sum + values[i]);
            dot = T.CreateTruncating(dot + T.CreateTruncating(values[i] * others[i]));
            added[i] = T.CreateTruncating(values[i] + others[i]);
            maximum[i] = T.Max(values[i], others[i]);

            Check(VectorConversions<T>.Element(vector, i) == values[i], $"GetElement({i}) of {type}");
            Vector<T> changed = VectorConversions<T>.WithElement(vector, i, T.CreateTruncating(99));
            T[] changedElements = ofVector.ToArray();
            changedElements[i] = T.CreateTruncating(99);
            CheckVector(changed, changedElements, "WithElement");

            // Only one element is different, or equal.
            changed = VectorConversions<T>.WithElement(vector, i, T.Zero);
            Check(VectorConversions<T>.Equality(vector, changed) == ExpectedEquality(count, 1), $"only element {i} of {type} different");
            changed = VectorConversions<T>.WithElement(VectorConversions<T>.Zero(), i, values[i]);
            Check(VectorConversions<T>.Equality(vector, changed) == ExpectedEquality(count, count - 1), $"only element {i} of {type} equal");
        }

        Check(VectorConversions<T>.First(vector) == values[0], $"ToScalar of {type}");
        Check(VectorConversions<T>.Sum(vector) == sum, $"Sum of {type}");
        Check(VectorConversions<T>.Dot(vector, other) == dot, $"Dot of {type}");
        CheckVector(VectorConversions<T>.Add(vector, other), added, "addition");
        CheckVector(VectorConversions<T>.Maximum(vector, other), maximum, "Max");
        CheckVector(VectorConversions<T>.Select(ones, vector, other), ofVector, "ConditionalSelect");
        Check(VectorConversions<T>.Equality(vector, vector) == ExpectedEquality(count, 0), $"equal Vector<{type}>");

        if (typeof(T) == typeof(uint))
        {
            CheckVector(LowerConstant(), new uint[] { 1, 2, 3, 4 }, "constant AsVector");
            CheckVector(OnesConstant(), Filled(count, uint.MaxValue), "constant AllBitsSet");
            CheckVector(SevensConstant(), Filled(count, 7u), "constant");

            // All elements have to be overwritten.
            var overwritten = new Vector<uint>(9);
            StoreDefaultConstant(ref overwritten);
            CheckVector(overwritten, ReadOnlySpan<uint>.Empty, "stored constant zero");
            CheckVector(DefaultConstant(), ReadOnlySpan<uint>.Empty, "returned constant zero");
        }
    }

    private static ReadOnlySpan<T> Filled<T>(int count, T value)
    {
        var elements = new T[count];
        Array.Fill(elements, value);
        return elements;
    }
}
