// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

// Tests Vector128<T> code compiled to Wasm SIMD ("WasmEnableSIMD"). The results are checked against scalar
// computations; most helpers are not inlined so that the operations are not constant-folded.
public static unsafe class Program
{
    private static int s_failures;

    public static int Main()
    {
        Check("Vector128.IsHardwareAccelerated", Vector128.IsHardwareAccelerated);

        TestType<sbyte>(isByte: true);
        TestType<byte>(isByte: true);
        TestType<short>();
        TestType<ushort>();
        TestType<int>();
        TestType<uint>();
        TestType<long>();
        TestType<ulong>();
        TestType<float>();
        TestType<double>();

        TestFloatingPoint();
        TestAbiAndStorage();
        TestKernels();

        Console.WriteLine(s_failures == 0 ? "WasmSimd: all tests passed" : $"WasmSimd: {s_failures} failure(s)");
        return s_failures == 0 ? 0 : 1;
    }

    private static void Check(string name, bool condition)
    {
        if (!condition)
        {
            Console.WriteLine("FAILED: " + name);
            s_failures++;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static T Opaque<T>(T value) => value;

    private static T[] Values<T>(int seed) where T : unmanaged, INumber<T>
    {
        // A mix of small, negative (wrapping for unsigned types) and large values.
        T[] values = new T[Vector128<T>.Count];
        for (int i = 0; i < values.Length; i++)
        {
            int v = (i * 37 + seed * 11) % 23 - 9;
            values[i] = T.CreateTruncating(v * (i % 3 == 0 ? 1 : 1001)) + T.CreateTruncating(seed);
        }
        return values;
    }

    private static T[] ToArray<T>(Vector128<T> vector) where T : unmanaged
    {
        T[] result = new T[Vector128<T>.Count];
        vector.StoreUnsafe(ref result[0]);
        return result;
    }

    private static bool BitEquals<T>(T left, T right) where T : unmanaged
    {
        return sizeof(T) switch
        {
            1 => Unsafe.BitCast<T, byte>(left) == Unsafe.BitCast<T, byte>(right),
            2 => Unsafe.BitCast<T, ushort>(left) == Unsafe.BitCast<T, ushort>(right),
            4 => Unsafe.BitCast<T, uint>(left) == Unsafe.BitCast<T, uint>(right),
            _ => Unsafe.BitCast<T, ulong>(left) == Unsafe.BitCast<T, ulong>(right),
        };
    }

    private static T Mask<T>(bool condition) where T : unmanaged
    {
        ulong bits = condition ? ulong.MaxValue : 0;
        return sizeof(T) switch
        {
            1 => Unsafe.BitCast<byte, T>((byte)bits),
            2 => Unsafe.BitCast<ushort, T>((ushort)bits),
            4 => Unsafe.BitCast<uint, T>((uint)bits),
            _ => Unsafe.BitCast<ulong, T>(bits),
        };
    }

    private static void CheckElements<T>(string name, Vector128<T> actual, Func<int, T> expected) where T : unmanaged
    {
        T[] values = ToArray(actual);
        for (int i = 0; i < values.Length; i++)
        {
            if (!BitEquals(values[i], expected(i)))
            {
                Check($"{name}<{typeof(T).Name}>[{i}]: expected {expected(i)}, got {values[i]}", false);
                return;
            }
        }
    }

    // The operations under test, not inlined so that their operands are not constants.
    [MethodImpl(MethodImplOptions.NoInlining)] private static Vector128<T> Add<T>(Vector128<T> a, Vector128<T> b) => a + b;
    [MethodImpl(MethodImplOptions.NoInlining)] private static Vector128<T> Sub<T>(Vector128<T> a, Vector128<T> b) => a - b;
    [MethodImpl(MethodImplOptions.NoInlining)] private static Vector128<T> Mul<T>(Vector128<T> a, Vector128<T> b) => a * b;
    [MethodImpl(MethodImplOptions.NoInlining)] private static Vector128<T> Neg<T>(Vector128<T> a) => -a;
    [MethodImpl(MethodImplOptions.NoInlining)] private static Vector128<T> And<T>(Vector128<T> a, Vector128<T> b) => a & b;
    [MethodImpl(MethodImplOptions.NoInlining)] private static Vector128<T> Or<T>(Vector128<T> a, Vector128<T> b) => a | b;
    [MethodImpl(MethodImplOptions.NoInlining)] private static Vector128<T> Xor<T>(Vector128<T> a, Vector128<T> b) => a ^ b;
    [MethodImpl(MethodImplOptions.NoInlining)] private static Vector128<T> Not<T>(Vector128<T> a) => ~a;
    [MethodImpl(MethodImplOptions.NoInlining)] private static Vector128<T> AndNot<T>(Vector128<T> a, Vector128<T> b) => Vector128.AndNot(a, b);
    [MethodImpl(MethodImplOptions.NoInlining)] private static Vector128<T> Eq<T>(Vector128<T> a, Vector128<T> b) => Vector128.Equals(a, b);
    [MethodImpl(MethodImplOptions.NoInlining)] private static Vector128<T> Lt<T>(Vector128<T> a, Vector128<T> b) => Vector128.LessThan(a, b);
    [MethodImpl(MethodImplOptions.NoInlining)] private static Vector128<T> Le<T>(Vector128<T> a, Vector128<T> b) => Vector128.LessThanOrEqual(a, b);
    [MethodImpl(MethodImplOptions.NoInlining)] private static Vector128<T> Gt<T>(Vector128<T> a, Vector128<T> b) => Vector128.GreaterThan(a, b);
    [MethodImpl(MethodImplOptions.NoInlining)] private static Vector128<T> Ge<T>(Vector128<T> a, Vector128<T> b) => Vector128.GreaterThanOrEqual(a, b);
    [MethodImpl(MethodImplOptions.NoInlining)] private static bool OpEq<T>(Vector128<T> a, Vector128<T> b) => a == b;
    [MethodImpl(MethodImplOptions.NoInlining)] private static bool OpNe<T>(Vector128<T> a, Vector128<T> b) => a != b;
    [MethodImpl(MethodImplOptions.NoInlining)] private static bool EqAny<T>(Vector128<T> a, Vector128<T> b) => Vector128.EqualsAny(a, b);
    [MethodImpl(MethodImplOptions.NoInlining)] private static bool GtAll<T>(Vector128<T> a, Vector128<T> b) => Vector128.GreaterThanAll(a, b);
    [MethodImpl(MethodImplOptions.NoInlining)] private static bool LtAny<T>(Vector128<T> a, Vector128<T> b) => Vector128.LessThanAny(a, b);
    [MethodImpl(MethodImplOptions.NoInlining)] private static Vector128<T> Select<T>(Vector128<T> m, Vector128<T> a, Vector128<T> b) => Vector128.ConditionalSelect(m, a, b);
    [MethodImpl(MethodImplOptions.NoInlining)] private static Vector128<T> Splat<T>(T value) => Vector128.Create(value);
    [MethodImpl(MethodImplOptions.NoInlining)] private static Vector128<T> Scalar<T>(T value) => Vector128.CreateScalar(value);
    [MethodImpl(MethodImplOptions.NoInlining)] private static T Get<T>(Vector128<T> a, int index) => a.GetElement(index);
    [MethodImpl(MethodImplOptions.NoInlining)] private static T Get1<T>(Vector128<T> a) => a.GetElement(1);
    [MethodImpl(MethodImplOptions.NoInlining)] private static T First<T>(Vector128<T> a) => a.ToScalar();
    [MethodImpl(MethodImplOptions.NoInlining)] private static Vector128<T> With<T>(Vector128<T> a, int index, T value) => a.WithElement(index, value);

    private static void TestType<T>(bool isByte = false) where T : unmanaged, INumber<T>, IBitwiseOperators<T, T, T>
    {
        T[] xs = Values<T>(1);
        T[] ys = Values<T>(2);
        ys[0] = xs[0]; // At least one equal element.
        Vector128<T> x = Vector128.LoadUnsafe(ref xs[0]);
        Vector128<T> y = Vector128.LoadUnsafe(ref ys[0]);
        int count = Vector128<T>.Count;

        CheckElements("Load", x, i => xs[i]);
        CheckElements("Add", Add(x, y), i => xs[i] + ys[i]);
        CheckElements("Sub", Sub(x, y), i => xs[i] - ys[i]);
        if (!isByte)
        {
            CheckElements("Mul", Mul(x, y), i => xs[i] * ys[i]);
        }
        CheckElements("Neg", Neg(x), i => -xs[i]);
        CheckElements("And", And(x, y), i => xs[i] & ys[i]);
        CheckElements("Or", Or(x, y), i => xs[i] | ys[i]);
        CheckElements("Xor", Xor(x, y), i => xs[i] ^ ys[i]);
        CheckElements("Not", Not(x), i => ~xs[i]);
        CheckElements("AndNot", AndNot(x, y), i => xs[i] & ~ys[i]);

        CheckElements("Equals", Eq(x, y), i => Mask<T>(xs[i] == ys[i]));
        CheckElements("LessThan", Lt(x, y), i => Mask<T>(xs[i] < ys[i]));
        CheckElements("LessThanOrEqual", Le(x, y), i => Mask<T>(xs[i] <= ys[i]));
        CheckElements("GreaterThan", Gt(x, y), i => Mask<T>(xs[i] > ys[i]));
        CheckElements("GreaterThanOrEqual", Ge(x, y), i => Mask<T>(xs[i] >= ys[i]));
        Check($"op_Equality<{typeof(T).Name}>", OpEq(x, x) && !OpEq(x, y));
        Check($"op_Inequality<{typeof(T).Name}>", !OpNe(x, x) && OpNe(x, y));
        Check($"EqualsAny<{typeof(T).Name}>", EqAny(x, y) && !EqAny(x, x + Vector128<T>.One));
        Check($"GreaterThanAll<{typeof(T).Name}>", !GtAll(x, x) && GtAll(x + Vector128<T>.One, x) == AllGreater(xs));
        Check($"LessThanAny<{typeof(T).Name}>", LtAny(x, y) == AnyLess(xs, ys));

        Vector128<T> mask = Eq(x, y) | Lt(x, y);
        CheckElements("ConditionalSelect", Select(mask, x, y), i => xs[i] <= ys[i] ? xs[i] : ys[i]);

        T value = Opaque(xs[count - 1]);
        CheckElements("Create(T)", Splat(value), i => value);
        CheckElements("CreateScalar", Scalar(value), i => i == 0 ? value : T.Zero);
        CheckElements("Zero", Opaque(Vector128<T>.Zero), i => T.Zero);
        CheckElements("One", Opaque(Vector128<T>.One), i => T.One);
        CheckElements("AllBitsSet", Opaque(Vector128<T>.AllBitsSet), i => Mask<T>(true));

        for (int i = 0; i < count; i++)
        {
            if (!BitEquals(Get(x, Opaque(i)), xs[i]))
            {
                Check($"GetElement<{typeof(T).Name}>[{i}]", false);
            }
        }
        Check($"GetElement(1)<{typeof(T).Name}>", BitEquals(Get1(x), xs[1]));
        Check($"ToScalar<{typeof(T).Name}>", BitEquals(First(x), xs[0]));
        CheckElements("WithElement", With(x, Opaque(count - 2), value), i => i == count - 2 ? value : xs[i]);

        bool threw = false;
        try
        {
            Get(x, Opaque(count));
        }
        catch (ArgumentOutOfRangeException)
        {
            threw = true;
        }
        Check($"GetElement out of range<{typeof(T).Name}>", threw);
    }

    private static bool AllGreater<T>(T[] xs) where T : INumber<T>
    {
        foreach (T x in xs)
        {
            if (!(x + T.One > x))
            {
                return false;
            }
        }
        return true;
    }

    private static bool AnyLess<T>(T[] xs, T[] ys) where T : INumber<T>
    {
        for (int i = 0; i < xs.Length; i++)
        {
            if (xs[i] < ys[i])
            {
                return true;
            }
        }
        return false;
    }

    private static void TestFloatingPoint()
    {
        Vector128<float> a = Vector128.Create(1.5f, -2.0f, float.NaN, 0.0f);
        Vector128<float> b = Vector128.Create(0.5f, -2.0f, float.NaN, -0.0f);
        CheckElements("Div", Opaque(a) / Opaque(b), i => a.GetElement(i) / b.GetElement(i));
        CheckElements("Equals (NaN, -0)", Eq(a, b), i => Mask<float>(a.GetElement(i) == b.GetElement(i)));
        Check("op_Equality (NaN)", !OpEq(a, a));
        Check("op_Inequality (NaN)", OpNe(a, a));

        Vector128<double> c = Vector128.Create(3.0, -1.0);
        Vector128<double> d = Vector128.Create(4.0, 0.25);
        CheckElements("Div", Opaque(c) / Opaque(d), i => c.GetElement(i) / d.GetElement(i));
        CheckElements("Create(x, y)", Vector128.Create(Opaque(3.0), Opaque(-1.0)), i => c.GetElement(i));
        CheckElements("Create(a, b, c, d)", Vector128.Create(Opaque(1.5f), Opaque(-2.0f), Opaque(float.NaN), Opaque(0.0f)), i => a.GetElement(i));
    }

    private struct Holder
    {
        public int Before;
        public Vector128<int> Vector;
        public int After;
    }

    private class Box
    {
        public byte Padding;
        public Vector128<long> Vector;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector128<int> ManyArgs(int a, Vector128<int> v1, long b, Vector128<int> v2, Holder h, double c)
    {
        return v1 * Vector128.Create(a) + v2 * Vector128.Create((int)b) + h.Vector + Vector128.Create((int)c);
    }

    private static void TestAbiAndStorage()
    {
        Vector128<int> v1 = Vector128.Create(1, 2, 3, 4);
        Vector128<int> v2 = Vector128.Create(10, 20, 30, 40);
        Holder h = new Holder { Before = 7, Vector = Vector128.Create(100), After = 8 };
        Vector128<int> result = ManyArgs(2, v1, 3, v2, h, 1000.0);
        CheckElements("ManyArgs", result, i => (i + 1) * 2 + (i + 1) * 10 * 3 + 100 + 1000);
        Check("Holder fields", h.Before == 7 && h.After == 8);

        // Unaligned heap storage (the box has a byte before the vector), arrays and spans.
        Box box = new Box { Vector = Vector128.Create(-5L, 6L) };
        box.Vector += Opaque(Vector128.Create(1L));
        CheckElements("Box", box.Vector, i => i == 0 ? -4L : 7L);

        Vector128<short>[] array = new Vector128<short>[3];
        for (int i = 0; i < array.Length; i++)
        {
            array[i] = Vector128.Create((short)i) * Vector128.Create((short)3);
        }
        CheckElements("Array", array[2] - array[1], i => (short)3);

        byte* buffer = stackalloc byte[40];
        for (int i = 0; i < 40; i++)
        {
            buffer[i] = (byte)i;
        }
        Vector128<byte> unaligned = Vector128.Load(buffer + 3);
        CheckElements("Unaligned load", unaligned, i => (byte)(i + 3));
        (unaligned + Vector128<byte>.One).Store(buffer + 17);
        Check("Unaligned store", buffer[17] == 4 && buffer[32] == 19 && buffer[16] == 16 && buffer[33] == 33);

        // A vector local live across a call and an exception handler.
        Vector128<uint> live = Vector128.Create(Opaque(5u));
        try
        {
            live += Opaque(Vector128<uint>.One);
            throw new InvalidOperationException();
        }
        catch (InvalidOperationException)
        {
            live *= Vector128.Create(2u);
        }
        CheckElements("EH", live, i => 12u);
    }

    // Small kernels to look for in the disassembly.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int DotProductKernel(int[] left, int[] right)
    {
        Vector128<int> sum = Vector128<int>.Zero;
        int i = 0;
        for (; i <= left.Length - Vector128<int>.Count; i += Vector128<int>.Count)
        {
            sum += Vector128.LoadUnsafe(ref left[i]) * Vector128.LoadUnsafe(ref right[i]);
        }

        int result = sum.GetElement(0) + sum.GetElement(1) + sum.GetElement(2) + sum.GetElement(3);
        for (; i < left.Length; i++)
        {
            result += left[i] * right[i];
        }
        return result;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CountEqualBytes(byte[] data, byte value)
    {
        Vector128<byte> target = Vector128.Create(value);
        int count = 0;
        int i = 0;
        for (; i <= data.Length - Vector128<byte>.Count; i += Vector128<byte>.Count)
        {
            Vector128<byte> matches = Vector128.Equals(Vector128.LoadUnsafe(ref data[i]), target) & Vector128<byte>.One;
            for (int j = 0; j < Vector128<byte>.Count; j++)
            {
                count += matches.GetElement(j);
            }
        }
        for (; i < data.Length; i++)
        {
            count += data[i] == value ? 1 : 0;
        }
        return count;
    }

    private static void TestKernels()
    {
        int[] left = new int[37];
        int[] right = new int[37];
        int expected = 0;
        for (int i = 0; i < left.Length; i++)
        {
            left[i] = i * 3 - 20;
            right[i] = 7 - i;
            expected += left[i] * right[i];
        }
        Check("DotProductKernel", DotProductKernel(left, right) == expected);

        byte[] data = new byte[100];
        int expectedCount = 0;
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(i * 7 % 13);
            expectedCount += data[i] == 5 ? 1 : 0;
        }
        Check("CountEqualBytes", CountEqualBytes(data, Opaque((byte)5)) == expectedCount);
    }
}
