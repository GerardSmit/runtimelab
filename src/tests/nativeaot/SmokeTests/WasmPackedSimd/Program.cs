// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Wasm;

// Tests the PackedSimd APIs, the Vector128 APIs implemented with them and CoreLib code that uses them, compiled
// to Wasm SIMD ("WasmEnableSIMD"). Every result is checked against a scalar reference.
//
// Each PackedSimd operation is invoked in two ways: through a lambda, where the call is expanded by the compiler
// at the call site, and through a delegate to the PackedSimd method itself, which runs the method's own body (a
// call to itself that the compiler must expand as well). Non-constant immediates also take the latter path.
public static unsafe partial class Program
{
    private const int SeedCount = 16;

    private static int s_failures;
    private static int s_checks;

    public static int Main()
    {
        Check("PackedSimd.IsSupported", PackedSimd.IsSupported);
        Check("Vector128.IsHardwareAccelerated", Vector128.IsHardwareAccelerated);

        TestPackedSimd();
        TestVectorApis();
        TestCoreLib();
        TestExtended();
        TestNumerics();

        Console.WriteLine(s_failures == 0
            ? $"WasmPackedSimd: all {s_checks} checks passed"
            : $"WasmPackedSimd: {s_failures} of {s_checks} checks failed");
        return s_failures == 0 ? 0 : 1;
    }

    private static void Check(string name, bool condition)
    {
        s_checks++;
        if (!condition)
        {
            s_failures++;
            if (s_failures <= 200)
            {
                Console.WriteLine("FAILED: " + name);
            }
        }
    }

    // Progress output, so that a hang or crash can be attributed to a group of tests.
    private static void Section(string name) => Console.WriteLine($"[{s_checks} checks] {name}");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static T Opaque<T>(T value) => value;

    // ------------------------------------------------------------------------------------------------------------
    // Inputs and comparisons
    // ------------------------------------------------------------------------------------------------------------

    private static bool IsFloating<T>() => typeof(T) == typeof(float) || typeof(T) == typeof(double);

    private static T[] Pool<T>() where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
    {
        if (typeof(T) == typeof(float))
        {
            float[] values = [0f, -0f, 1f, -1f, 0.5f, 1.5f, 2.5f, -2.5f, -0.5f, 3.75f, -7.25f, 100.1f, float.NaN, float.PositiveInfinity,
                              float.NegativeInfinity, float.MaxValue, float.MinValue, float.Epsilon, 1e10f, -3e9f, 4294967296f, 2147483520f,
                              16777217f, 0.1f, 42f];
            return (T[])(object)values;
        }
        if (typeof(T) == typeof(double))
        {
            double[] values = [0d, -0d, 1d, -1d, 0.5d, 1.5d, 2.5d, -2.5d, -0.5d, 3.75d, -7.25d, 100.1d, double.NaN, double.PositiveInfinity,
                               double.NegativeInfinity, double.MaxValue, double.MinValue, double.Epsilon, 1e10d, -3e9d, 4294967296d,
                               2147483647.5d, -2147483648.75d, 1e300d, 0.1d, 42d];
            return (T[])(object)values;
        }

        long[] integers = [0, 1, -1, 2, -2, 3, 7, -8, 100, -100, 127, 128, 255, 256, -129, 0x5555, 32767, 32768, -32768, 65535,
                           0x12345678, int.MaxValue, int.MinValue, uint.MaxValue, 0x123456789ABCDEF, long.MaxValue, long.MinValue];
        T[] result = new T[integers.Length + 4];
        for (int i = 0; i < integers.Length; i++)
        {
            result[i] = T.CreateTruncating(integers[i]);
        }
        result[integers.Length] = T.MinValue;
        result[integers.Length + 1] = T.MaxValue;
        result[integers.Length + 2] = T.MinValue + T.One;
        result[integers.Length + 3] = T.MaxValue - T.One;
        return result;
    }

    private static T[] Inputs<T>(int seed) where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
    {
        T[] pool = Pool<T>();
        T[] values = new T[Vector128<T>.Count];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = pool[(seed * 7 + i * (seed + 3) + i * i) % pool.Length];
        }
        return values;
    }

    private static Vector128<T> ToVector<T>(T[] values) where T : unmanaged => Vector128.Create<T>(values);

    private static T[] ToArray<T>(Vector128<T> vector) where T : unmanaged
    {
        T[] result = new T[Vector128<T>.Count];
        vector.CopyTo(result);
        return result;
    }

    private static ulong Bits<T>(T value) where T : unmanaged
    {
        return sizeof(T) switch
        {
            1 => Unsafe.BitCast<T, byte>(value),
            2 => Unsafe.BitCast<T, ushort>(value),
            4 => Unsafe.BitCast<T, uint>(value),
            _ => Unsafe.BitCast<T, ulong>(value),
        };
    }

    private static T FromBits<T>(ulong bits) where T : unmanaged
    {
        return sizeof(T) switch
        {
            1 => Unsafe.BitCast<byte, T>((byte)bits),
            2 => Unsafe.BitCast<ushort, T>((ushort)bits),
            4 => Unsafe.BitCast<uint, T>((uint)bits),
            _ => Unsafe.BitCast<ulong, T>(bits),
        };
    }

    // The bits of an element, sign-extended.
    private static long SignedBits<T>(T value) where T : unmanaged
    {
        int shift = 64 - sizeof(T) * 8;
        return (long)(Bits(value) << shift) >> shift;
    }

    private static T Mask<T>(bool condition) where T : unmanaged => FromBits<T>(condition ? ulong.MaxValue : 0);

    // Bitwise equality, except that all NaNs are equal (Wasm does not specify NaN payloads).
    private static bool Same<T>(T left, T right) where T : unmanaged
    {
        if (typeof(T) == typeof(float) && float.IsNaN((float)(object)left) && float.IsNaN((float)(object)right))
        {
            return true;
        }
        if (typeof(T) == typeof(double) && double.IsNaN((double)(object)left) && double.IsNaN((double)(object)right))
        {
            return true;
        }
        return Bits(left) == Bits(right);
    }

    private static string Format<T>(T[] values) => "<" + string.Join(", ", values) + ">";

    private static void CheckVector<T>(string name, Vector128<T> actual, Func<int, T> expected, string inputs) where T : unmanaged
    {
        T[] values = ToArray(actual);
        for (int i = 0; i < values.Length; i++)
        {
            if (!Same(values[i], expected(i)))
            {
                T[] expectedValues = new T[values.Length];
                for (int j = 0; j < values.Length; j++)
                {
                    expectedValues[j] = expected(j);
                }
                Check($"{name}<{typeof(T).Name}>({inputs}): expected {Format(expectedValues)}, got {Format(values)}", false);
                return;
            }
        }
        Check(name, true);
    }

    private static void CheckScalar<T>(string name, T actual, T expected, string inputs) where T : unmanaged
    {
        Check($"{name}({inputs}): expected {expected}, got {actual}", Same(actual, expected));
    }

    // ------------------------------------------------------------------------------------------------------------
    // Drivers: run an operation (in both of its forms) over the inputs and compare with a scalar reference.
    // ------------------------------------------------------------------------------------------------------------

    private static void Unary<T, R>(string name, Func<Vector128<T>, Vector128<R>> body, Func<Vector128<T>, Vector128<R>> inline,
                                    Func<T[], int, R> reference)
        where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
        where R : unmanaged
    {
        for (int seed = 0; seed < SeedCount; seed++)
        {
            T[] a = Inputs<T>(seed);
            string inputs = Format(a);
            CheckVector(name, body(ToVector(a)), i => reference(a, i), inputs);
            CheckVector(name, inline(ToVector(a)), i => reference(a, i), inputs);
        }
    }

    private static void Unary<T>(string name, Func<Vector128<T>, Vector128<T>> body, Func<Vector128<T>, Vector128<T>> inline,
                                 Func<T, T> reference)
        where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
    {
        Unary<T, T>(name, body, inline, (a, i) => reference(a[i]));
    }

    private static void Binary<T, R>(string name, Func<Vector128<T>, Vector128<T>, Vector128<R>> body,
                                     Func<Vector128<T>, Vector128<T>, Vector128<R>> inline, Func<T[], T[], int, R> reference)
        where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
        where R : unmanaged
    {
        for (int seed = 0; seed < SeedCount; seed++)
        {
            T[] a = Inputs<T>(seed);
            T[] b = Inputs<T>(seed * 3 + 5);
            string inputs = Format(a) + ", " + Format(b);
            CheckVector(name, body(ToVector(a), ToVector(b)), i => reference(a, b, i), inputs);
            CheckVector(name, inline(ToVector(a), ToVector(b)), i => reference(a, b, i), inputs);
        }
    }

    private static void Binary<T>(string name, Func<Vector128<T>, Vector128<T>, Vector128<T>> body,
                                  Func<Vector128<T>, Vector128<T>, Vector128<T>> inline, Func<T, T, T> reference)
        where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
    {
        Binary<T, T>(name, body, inline, (a, b, i) => reference(a[i], b[i]));
    }

    private static void Ternary<T>(string name, Func<Vector128<T>, Vector128<T>, Vector128<T>, Vector128<T>> body,
                                   Func<Vector128<T>, Vector128<T>, Vector128<T>, Vector128<T>> inline, Func<T, T, T, T> reference)
        where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
    {
        for (int seed = 0; seed < SeedCount; seed++)
        {
            T[] a = Inputs<T>(seed);
            T[] b = Inputs<T>(seed + 11);
            T[] c = Inputs<T>(seed * 5 + 1);
            string inputs = Format(a) + ", " + Format(b) + ", " + Format(c);
            CheckVector(name, body(ToVector(a), ToVector(b), ToVector(c)), i => reference(a[i], b[i], c[i]), inputs);
            CheckVector(name, inline(ToVector(a), ToVector(b), ToVector(c)), i => reference(a[i], b[i], c[i]), inputs);
        }
    }

    private static void Reduce<T, R>(string name, Func<Vector128<T>, R> body, Func<Vector128<T>, R> inline, Func<T[], R> reference)
        where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
        where R : unmanaged
    {
        for (int seed = 0; seed < SeedCount; seed++)
        {
            T[] a = Inputs<T>(seed);
            // Also cover all-zero and all-ones vectors.
            if (seed == 0)
            {
                Array.Fill(a, default);
            }
            else if (seed == 1)
            {
                Array.Fill(a, FromBits<T>(ulong.MaxValue));
            }
            string inputs = Format(a);
            CheckScalar($"{name}<{typeof(T).Name}>", body(ToVector(a)), reference(a), inputs);
            CheckScalar($"{name}<{typeof(T).Name}>", inline(ToVector(a)), reference(a), inputs);
        }
    }

    private static readonly int[] s_shiftCounts = [0, 1, 3, 7, 8, 9, 15, 16, 17, 31, 32, 33, 63, 64, 65, -1, -8];

    private static void Shift<T>(string name, Func<Vector128<T>, int, Vector128<T>> body, Func<Vector128<T>, int, Vector128<T>> inline,
                                 Func<T, int, T> reference)
        where T : unmanaged, INumberBase<T>, IMinMaxValue<T>
    {
        for (int seed = 0; seed < SeedCount / 2; seed++)
        {
            T[] a = Inputs<T>(seed);
            foreach (int count in s_shiftCounts)
            {
                string inputs = Format(a) + ", " + count;
                CheckVector(name, body(ToVector(a), count), i => reference(a[i], count), inputs);
                CheckVector(name, inline(ToVector(a), Opaque(count)), i => reference(a[i], count), inputs);
            }
        }
    }
}
