// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.Wasm;
using System.Runtime.Intrinsics.X86;

// ILC evaluates simple static constructors at compile time. Each static readonly field here gets its value from a
// function, and the test calls the same function at run time, with inputs that the compiler can't know. Both values must
// be the same: ILC runs on another machine than the program, and evaluates the managed body of methods that the code
// generator replaces.
public static unsafe class StaticFieldValues
{
    private static int s_failures;
    private static volatile int s_zero;

    // The index is volatile, so the compiler doesn't know the result.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static T Input<T>(T value)
    {
        T[] values = [value, value];
        return values[s_zero];
    }

    // "field" reads the memory of the field, "used" is its value in code, where the compiler can have folded it.
    // "evaluated" says whether ILC must have evaluated the static constructor of the class.
    private static void Check<T>(Type type, string name, in T field, T used, T expected, bool evaluated = true)
    {
        string fieldText = Text(field), usedText = Text(used), expectedText = Text(expected);
        if (fieldText != expectedText || usedText != expectedText)
        {
            Console.WriteLine($"{type.Name}.{name}: the field is {fieldText}, in code it is {usedText}, expected {expectedText}");
            s_failures++;
        }
        // The class keeps its static constructor only when ILC could not evaluate it (see "IlcTrimMetadata" in the project).
        if (evaluated && HasStaticConstructor(type))
        {
            Console.WriteLine($"{type.Name}: not evaluated at compile time");
            s_failures++;
        }
    }

    [UnconditionalSuppressMessage("ReflectionAnalysis", "IL2070", Justification = "The static constructor must not be kept for the test")]
    private static bool HasStaticConstructor(Type type) =>
        type.GetConstructor(BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null) != null;

    // The bits show the sign of zero. Those of NaN can differ between processors.
    private static string Text<T>(T value) => value switch
    {
        null => "null",
        float.NaN or double.NaN => "NaN",
        float f => $"{f:R} ({BitConverter.SingleToUInt32Bits(f):x8})",
        double d => $"{d:R} ({BitConverter.DoubleToUInt64Bits(d):x16})",
        DateTime t => $"{t.Ticks} {t.Kind}",
        Array a => string.Join(",", Elements(a)),
        _ => value.ToString()
    };

    private static IEnumerable<string> Elements(Array array)
    {
        foreach (object element in array)
        {
            yield return Text(element);
        }
    }

    // The conversions of one value to all primitive types. Those of unsigned integers to floating point are in
    // "UnsignedToDouble", because ILC doesn't evaluate them.
    public struct All
    {
        public long L; public ulong UL; public double D; public nint N; public nuint UN; public int I; public uint UI;
        public float F; public short S; public ushort US; public char C; public sbyte SB; public byte B;

        public override string ToString() =>
            $"long {L}, ulong {UL}, double {Text(D)}, nint {N}, nuint {UN}, int {I}, uint {UI}, float {Text(F)}, short {S}, ushort {US}, char {(int)C}, sbyte {SB}, byte {B}";

        [MethodImpl(MethodImplOptions.NoInlining)] public static All From(int x) => unchecked(new All { L = x, UL = (ulong)x, D = x, N = x, UN = (nuint)x, I = x, UI = (uint)x, F = x, S = (short)x, US = (ushort)x, C = (char)x, SB = (sbyte)x, B = (byte)x });
        [MethodImpl(MethodImplOptions.NoInlining)] public static All From(uint x) => unchecked(new All { L = x, UL = x, N = (nint)x, UN = x, I = (int)x, UI = x, S = (short)x, US = (ushort)x, C = (char)x, SB = (sbyte)x, B = (byte)x });
        [MethodImpl(MethodImplOptions.NoInlining)] public static All From(long x) => unchecked(new All { L = x, UL = (ulong)x, D = x, N = (nint)x, UN = (nuint)x, I = (int)x, UI = (uint)x, F = x, S = (short)x, US = (ushort)x, C = (char)x, SB = (sbyte)x, B = (byte)x });
        [MethodImpl(MethodImplOptions.NoInlining)] public static All From(ulong x) => unchecked(new All { L = (long)x, UL = x, N = (nint)x, UN = (nuint)x, I = (int)x, UI = (uint)x, S = (short)x, US = (ushort)x, C = (char)x, SB = (sbyte)x, B = (byte)x });
        [MethodImpl(MethodImplOptions.NoInlining)] public static All From(nint x) => unchecked(new All { L = x, UL = (ulong)x, D = x, N = x, UN = (nuint)x, I = (int)x, UI = (uint)x, F = x, S = (short)x, US = (ushort)x, C = (char)x, SB = (sbyte)x, B = (byte)x });
        [MethodImpl(MethodImplOptions.NoInlining)] public static All From(nuint x) => unchecked(new All { L = (long)x, UL = x, N = (nint)x, UN = x, I = (int)x, UI = (uint)x, S = (short)x, US = (ushort)x, C = (char)x, SB = (sbyte)x, B = (byte)x });
        [MethodImpl(MethodImplOptions.NoInlining)] public static All From(short x) => unchecked(new All { L = x, UL = (ulong)x, D = x, N = x, UN = (nuint)x, I = x, UI = (uint)x, F = x, S = x, US = (ushort)x, C = (char)x, SB = (sbyte)x, B = (byte)x });
        [MethodImpl(MethodImplOptions.NoInlining)] public static All From(ushort x) => unchecked(new All { L = x, UL = x, D = x, N = x, UN = x, I = x, UI = x, F = x, S = (short)x, US = x, C = (char)x, SB = (sbyte)x, B = (byte)x });
        [MethodImpl(MethodImplOptions.NoInlining)] public static All From(sbyte x) => unchecked(new All { L = x, UL = (ulong)x, D = x, N = x, UN = (nuint)x, I = x, UI = (uint)x, F = x, S = x, US = (ushort)x, C = (char)x, SB = x, B = (byte)x });
        [MethodImpl(MethodImplOptions.NoInlining)] public static All From(byte x) => unchecked(new All { L = x, UL = x, D = x, N = x, UN = x, I = x, UI = x, F = x, S = x, US = x, C = (char)x, SB = (sbyte)x, B = x });
        [MethodImpl(MethodImplOptions.NoInlining)] public static All From(float x) => unchecked(new All { L = (long)x, UL = (ulong)x, D = x, N = (nint)x, UN = (nuint)x, I = (int)x, UI = (uint)x, F = x, S = (short)x, US = (ushort)x, C = (char)x, SB = (sbyte)x, B = (byte)x });
        [MethodImpl(MethodImplOptions.NoInlining)] public static All From(double x) => unchecked(new All { L = (long)x, UL = (ulong)x, D = x, N = (nint)x, UN = (nuint)x, I = (int)x, UI = (uint)x, F = (float)x, S = (short)x, US = (ushort)x, C = (char)x, SB = (sbyte)x, B = (byte)x });
    }

    private static class FromInt { public static readonly All Min = All.From(int.MinValue), MinusOne = All.From(-1), Max = All.From(int.MaxValue), Other = All.From(0x1234_F6E5); }
    private static class FromUInt { public static readonly All Zero = All.From(0u), Top = All.From(0x8000_0000u), Max = All.From(uint.MaxValue); }
    private static class FromLong { public static readonly All Min = All.From(long.MinValue), MinusOne = All.From(-1L), Max = All.From(long.MaxValue), Other = All.From(0x1234_5678_9ABC_DEF0L), Int = All.From(0x8000_0000L); }
    private static class FromULong { public static readonly All Top = All.From(0x8000_0000_0000_0000UL), Max = All.From(ulong.MaxValue), Other = All.From(0x89AB_CDEF_0123_4567UL); }
    private static class FromNInt { public static readonly All Min = All.From(nint.MinValue), MinusOne = All.From((nint)(-1)), Max = All.From(nint.MaxValue), Cut = All.From(unchecked((nint)0x1234_5678_9ABC_DEF0L)); }
    private static class FromNUInt { public static readonly All Top = All.From((nuint)0x8000_0000u), Max = All.From(nuint.MaxValue), Cut = All.From(unchecked((nuint)0xF234_5678_9ABC_DEF0UL)); }
    private static class FromSmall { public static readonly All Short = All.From(short.MinValue), UShort = All.From(ushort.MaxValue), SByte = All.From(sbyte.MinValue), Byte = All.From(byte.MaxValue); }
    private static class FromFloat { public static readonly All NaN = All.From(float.NaN), Infinity = All.From(float.PositiveInfinity), Large = All.From(-1e20f), Fraction = All.From(-1.5f), Zero = All.From(-0f), Byte = All.From(255.9f); }
    private static class FromDouble { public static readonly All NaN = All.From(double.NaN), Infinity = All.From(double.NegativeInfinity), Long = All.From(9.3e18), ULong = All.From(1.9e19), UInt = All.From(4294967296.0), Fraction = All.From(2.5), Small = All.From(double.Epsilon), Tenth = All.From(0.1); }

    private static void Conversions()
    {
        Type type = typeof(FromInt);
        Check(type, "Min", in FromInt.Min, FromInt.Min, All.From(Input(int.MinValue)));
        Check(type, "MinusOne", in FromInt.MinusOne, FromInt.MinusOne, All.From(Input(-1)));
        Check(type, "Max", in FromInt.Max, FromInt.Max, All.From(Input(int.MaxValue)));
        Check(type, "Other", in FromInt.Other, FromInt.Other, All.From(Input(0x1234_F6E5)));
        type = typeof(FromUInt);
        Check(type, "Zero", in FromUInt.Zero, FromUInt.Zero, All.From(Input(0u)));
        Check(type, "Top", in FromUInt.Top, FromUInt.Top, All.From(Input(0x8000_0000u)));
        Check(type, "Max", in FromUInt.Max, FromUInt.Max, All.From(Input(uint.MaxValue)));
        type = typeof(FromLong);
        Check(type, "Min", in FromLong.Min, FromLong.Min, All.From(Input(long.MinValue)));
        Check(type, "MinusOne", in FromLong.MinusOne, FromLong.MinusOne, All.From(Input(-1L)));
        Check(type, "Max", in FromLong.Max, FromLong.Max, All.From(Input(long.MaxValue)));
        Check(type, "Other", in FromLong.Other, FromLong.Other, All.From(Input(0x1234_5678_9ABC_DEF0L)));
        Check(type, "Int", in FromLong.Int, FromLong.Int, All.From(Input(0x8000_0000L)));
        type = typeof(FromULong);
        Check(type, "Top", in FromULong.Top, FromULong.Top, All.From(Input(0x8000_0000_0000_0000UL)));
        Check(type, "Max", in FromULong.Max, FromULong.Max, All.From(Input(ulong.MaxValue)));
        Check(type, "Other", in FromULong.Other, FromULong.Other, All.From(Input(0x89AB_CDEF_0123_4567UL)));
        type = typeof(FromNInt);
        Check(type, "Min", in FromNInt.Min, FromNInt.Min, All.From(Input(nint.MinValue)));
        Check(type, "MinusOne", in FromNInt.MinusOne, FromNInt.MinusOne, All.From(Input((nint)(-1))));
        Check(type, "Max", in FromNInt.Max, FromNInt.Max, All.From(Input(nint.MaxValue)));
        Check(type, "Cut", in FromNInt.Cut, FromNInt.Cut, All.From(unchecked((nint)Input(0x1234_5678_9ABC_DEF0L))));
        type = typeof(FromNUInt);
        Check(type, "Top", in FromNUInt.Top, FromNUInt.Top, All.From(Input((nuint)0x8000_0000u)));
        Check(type, "Max", in FromNUInt.Max, FromNUInt.Max, All.From(Input(nuint.MaxValue)));
        Check(type, "Cut", in FromNUInt.Cut, FromNUInt.Cut, All.From(unchecked((nuint)Input(0xF234_5678_9ABC_DEF0UL))));
        type = typeof(FromSmall);
        Check(type, "Short", in FromSmall.Short, FromSmall.Short, All.From(Input(short.MinValue)));
        Check(type, "UShort", in FromSmall.UShort, FromSmall.UShort, All.From(Input(ushort.MaxValue)));
        Check(type, "SByte", in FromSmall.SByte, FromSmall.SByte, All.From(Input(sbyte.MinValue)));
        Check(type, "Byte", in FromSmall.Byte, FromSmall.Byte, All.From(Input(byte.MaxValue)));
        type = typeof(FromFloat);
        Check(type, "NaN", in FromFloat.NaN, FromFloat.NaN, All.From(Input(float.NaN)));
        Check(type, "Infinity", in FromFloat.Infinity, FromFloat.Infinity, All.From(Input(float.PositiveInfinity)));
        Check(type, "Large", in FromFloat.Large, FromFloat.Large, All.From(Input(-1e20f)));
        Check(type, "Fraction", in FromFloat.Fraction, FromFloat.Fraction, All.From(Input(-1.5f)));
        Check(type, "Zero", in FromFloat.Zero, FromFloat.Zero, All.From(Input(-0f)));
        Check(type, "Byte", in FromFloat.Byte, FromFloat.Byte, All.From(Input(255.9f)));
        type = typeof(FromDouble);
        Check(type, "NaN", in FromDouble.NaN, FromDouble.NaN, All.From(Input(double.NaN)));
        Check(type, "Infinity", in FromDouble.Infinity, FromDouble.Infinity, All.From(Input(double.NegativeInfinity)));
        Check(type, "Long", in FromDouble.Long, FromDouble.Long, All.From(Input(9.3e18)));
        Check(type, "ULong", in FromDouble.ULong, FromDouble.ULong, All.From(Input(1.9e19)));
        Check(type, "UInt", in FromDouble.UInt, FromDouble.UInt, All.From(Input(4294967296.0)));
        Check(type, "Fraction", in FromDouble.Fraction, FromDouble.Fraction, All.From(Input(2.5)));
        Check(type, "Small", in FromDouble.Small, FromDouble.Small, All.From(Input(double.Epsilon)));
        Check(type, "Tenth", in FromDouble.Tenth, FromDouble.Tenth, All.From(Input(0.1)));
    }

    // The operators that ILC evaluates, for two values.
    public struct Ops<T>
    {
        public T Add, Sub, Mul, Div, Rem, And, Or, Shl;
        public bool Lt, Le, Gt, Ge, Eq, Ne;

        public override string ToString() =>
            $"+ {Text(Add)}, - {Text(Sub)}, * {Text(Mul)}, / {Text(Div)}, % {Text(Rem)}, & {Text(And)}, | {Text(Or)}, << {Text(Shl)}, < {Lt}, <= {Le}, > {Gt}, >= {Ge}, == {Eq}, != {Ne}";
    }

    private static class Of
    {
        [MethodImpl(MethodImplOptions.NoInlining)] public static Ops<int> Ops(int x, int y) => new() { Add = x + y, Sub = x - y, Mul = x * y, Div = x / y, Rem = x % y, And = x & y, Or = x | y, Shl = x << y, Lt = x < y, Le = x <= y, Gt = x > y, Ge = x >= y, Eq = x == y, Ne = x != y };
        [MethodImpl(MethodImplOptions.NoInlining)] public static Ops<uint> Ops(uint x, uint y) => new() { Add = x + y, Sub = x - y, Mul = x * y, Div = x / y, Rem = x % y, And = x & y, Or = x | y, Shl = x << (int)y, Lt = x < y, Le = x <= y, Gt = x > y, Ge = x >= y, Eq = x == y, Ne = x != y };
        [MethodImpl(MethodImplOptions.NoInlining)] public static Ops<long> Ops(long x, long y) => new() { Add = x + y, Sub = x - y, Mul = x * y, Div = x / y, Rem = x % y, And = x & y, Or = x | y, Shl = x << (int)y, Lt = x < y, Le = x <= y, Gt = x > y, Ge = x >= y, Eq = x == y, Ne = x != y };
        [MethodImpl(MethodImplOptions.NoInlining)] public static Ops<ulong> Ops(ulong x, ulong y) => new() { Add = x + y, Sub = x - y, Mul = x * y, Div = x / y, Rem = x % y, And = x & y, Or = x | y, Shl = x << (int)y, Lt = x < y, Le = x <= y, Gt = x > y, Ge = x >= y, Eq = x == y, Ne = x != y };
        // A shift of a native integer is not evaluated on 64-bit targets.
        [MethodImpl(MethodImplOptions.NoInlining)] public static Ops<nint> Ops(nint x, nint y) => new() { Add = x + y, Sub = x - y, Mul = x * y, Div = x / y, Rem = x % y, And = x & y, Or = x | y, Lt = x < y, Le = x <= y, Gt = x > y, Ge = x >= y, Eq = x == y, Ne = x != y };
        [MethodImpl(MethodImplOptions.NoInlining)] public static Ops<nuint> Ops(nuint x, nuint y) => new() { Add = x + y, Sub = x - y, Mul = x * y, Div = x / y, Rem = x % y, And = x & y, Or = x | y, Lt = x < y, Le = x <= y, Gt = x > y, Ge = x >= y, Eq = x == y, Ne = x != y };
        [MethodImpl(MethodImplOptions.NoInlining)] public static Ops<double> Ops(double x, double y) => new() { Add = x + y, Sub = x - y, Mul = x * y, Lt = x < y, Le = x <= y, Gt = x > y, Ge = x >= y, Eq = x == y, Ne = x != y };
        [MethodImpl(MethodImplOptions.NoInlining)] public static Ops<float> Ops(float x, float y) => new() { Add = x + y, Sub = x - y, Mul = x * y, Lt = x < y, Le = x <= y, Gt = x > y, Ge = x >= y, Eq = x == y, Ne = x != y };
    }

    private static class IntOps { public static readonly Ops<int> A = Of.Ops(int.MinValue, 33), B = Of.Ops(-7, 3), C = Of.Ops(int.MaxValue, -2); }
    private static class UIntOps { public static readonly Ops<uint> A = Of.Ops(uint.MaxValue, 33), B = Of.Ops(0x8000_0000u, 7), C = Of.Ops(5, uint.MaxValue); }
    private static class LongOps { public static readonly Ops<long> A = Of.Ops(long.MinValue, 65), B = Of.Ops(-7, 0x1_0000_0003), C = Of.Ops(long.MaxValue, -2); }
    private static class ULongOps { public static readonly Ops<ulong> A = Of.Ops(ulong.MaxValue, 65), B = Of.Ops(0x8000_0000_0000_0000, 7), C = Of.Ops(5, ulong.MaxValue); }
    private static class NIntOps { public static readonly Ops<nint> A = Of.Ops(nint.MinValue, (nint)33), B = Of.Ops((nint)(-7), (nint)3), C = Of.Ops(nint.MaxValue, (nint)(-2)); }
    private static class NUIntOps { public static readonly Ops<nuint> A = Of.Ops(nuint.MaxValue, (nuint)33), B = Of.Ops((nuint)0x8000_0000u, (nuint)7), C = Of.Ops((nuint)5, nuint.MaxValue); }
    private static class DoubleOps { public static readonly Ops<double> A = Of.Ops(double.NaN, 1.5), B = Of.Ops(-0.0, 0.0), C = Of.Ops(0.1, 0.3), D = Of.Ops(double.PositiveInfinity, 0.0); }
    private static class FloatOps { public static readonly Ops<float> A = Of.Ops(float.NaN, 1.5f), B = Of.Ops(-0f, 0f), C = Of.Ops(0.1f, 0.3f), D = Of.Ops(float.PositiveInfinity, 0f); }

    private static void Operators()
    {
        Check(typeof(IntOps), "A", in IntOps.A, IntOps.A, Of.Ops(Input(int.MinValue), Input(33)));
        Check(typeof(IntOps), "B", in IntOps.B, IntOps.B, Of.Ops(Input(-7), Input(3)));
        Check(typeof(IntOps), "C", in IntOps.C, IntOps.C, Of.Ops(Input(int.MaxValue), Input(-2)));
        Check(typeof(UIntOps), "A", in UIntOps.A, UIntOps.A, Of.Ops(Input(uint.MaxValue), Input(33u)));
        Check(typeof(UIntOps), "B", in UIntOps.B, UIntOps.B, Of.Ops(Input(0x8000_0000u), Input(7u)));
        Check(typeof(UIntOps), "C", in UIntOps.C, UIntOps.C, Of.Ops(Input(5u), Input(uint.MaxValue)));
        Check(typeof(LongOps), "A", in LongOps.A, LongOps.A, Of.Ops(Input(long.MinValue), Input(65L)));
        Check(typeof(LongOps), "B", in LongOps.B, LongOps.B, Of.Ops(Input(-7L), Input(0x1_0000_0003L)));
        Check(typeof(LongOps), "C", in LongOps.C, LongOps.C, Of.Ops(Input(long.MaxValue), Input(-2L)));
        Check(typeof(ULongOps), "A", in ULongOps.A, ULongOps.A, Of.Ops(Input(ulong.MaxValue), Input(65UL)));
        Check(typeof(ULongOps), "B", in ULongOps.B, ULongOps.B, Of.Ops(Input(0x8000_0000_0000_0000UL), Input(7UL)));
        Check(typeof(ULongOps), "C", in ULongOps.C, ULongOps.C, Of.Ops(Input(5UL), Input(ulong.MaxValue)));
        Check(typeof(NIntOps), "A", in NIntOps.A, NIntOps.A, Of.Ops(Input(nint.MinValue), Input((nint)33)));
        Check(typeof(NIntOps), "B", in NIntOps.B, NIntOps.B, Of.Ops(Input((nint)(-7)), Input((nint)3)));
        Check(typeof(NIntOps), "C", in NIntOps.C, NIntOps.C, Of.Ops(Input(nint.MaxValue), Input((nint)(-2))));
        Check(typeof(NUIntOps), "A", in NUIntOps.A, NUIntOps.A, Of.Ops(Input(nuint.MaxValue), Input((nuint)33)));
        Check(typeof(NUIntOps), "B", in NUIntOps.B, NUIntOps.B, Of.Ops(Input((nuint)0x8000_0000u), Input((nuint)7)));
        Check(typeof(NUIntOps), "C", in NUIntOps.C, NUIntOps.C, Of.Ops(Input((nuint)5), Input(nuint.MaxValue)));
        Check(typeof(DoubleOps), "A", in DoubleOps.A, DoubleOps.A, Of.Ops(Input(double.NaN), Input(1.5)));
        Check(typeof(DoubleOps), "B", in DoubleOps.B, DoubleOps.B, Of.Ops(Input(-0.0), Input(0.0)));
        Check(typeof(DoubleOps), "C", in DoubleOps.C, DoubleOps.C, Of.Ops(Input(0.1), Input(0.3)));
        Check(typeof(DoubleOps), "D", in DoubleOps.D, DoubleOps.D, Of.Ops(Input(double.PositiveInfinity), Input(0.0)));
        Check(typeof(FloatOps), "A", in FloatOps.A, FloatOps.A, Of.Ops(Input(float.NaN), Input(1.5f)));
        Check(typeof(FloatOps), "B", in FloatOps.B, FloatOps.B, Of.Ops(Input(-0f), Input(0f)));
        Check(typeof(FloatOps), "C", in FloatOps.C, FloatOps.C, Of.Ops(Input(0.1f), Input(0.3f)));
        Check(typeof(FloatOps), "D", in FloatOps.D, FloatOps.D, Of.Ops(Input(float.PositiveInfinity), Input(0f)));
    }

    private struct ByteLong { public byte A; public long B; public override string ToString() => $"{A} {B}"; }
    private struct Nested { public byte A; public ByteLong B; public nint C; public short D; public override string ToString() => $"{A} ({B}) {C} {D}"; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct Packed { public byte A; public long B; public short C; public override string ToString() => $"{A} {B} {C}"; }
    private enum Large : long { Value = 0x1234_5678_90AB_CDEF }

    // Sizes and layouts are those of the target, not of the machine that ILC runs on.
    [MethodImpl(MethodImplOptions.NoInlining)] private static string Sizes() => $"{Unsafe.SizeOf<nint>()} {sizeof(nuint)} {IntPtr.Size} {Unsafe.SizeOf<ByteLong>()} {Unsafe.SizeOf<Nested>()} {Unsafe.SizeOf<Packed>()} {Unsafe.SizeOf<object>()} {Unsafe.SizeOf<DateTimeOffset>()} {Unsafe.SizeOf<long?>()} {Unsafe.SizeOf<KeyValuePair<nint, byte>>()} {nint.MaxValue} {nuint.MaxValue}";
    private static class Size { public static readonly int NInt = Unsafe.SizeOf<nint>(), Pointer = sizeof(void*), IntPtrSize = IntPtr.Size, ByteLong = Unsafe.SizeOf<ByteLong>(), Nested = Unsafe.SizeOf<Nested>(), Packed = Unsafe.SizeOf<Packed>(), Reference = Unsafe.SizeOf<object>(), Offset = Unsafe.SizeOf<DateTimeOffset>(), Nullable = Unsafe.SizeOf<long?>(), Pair = Unsafe.SizeOf<KeyValuePair<nint, byte>>(); public static readonly nint Max = nint.MaxValue; public static readonly nuint UMax = nuint.MaxValue; }

    [MethodImpl(MethodImplOptions.NoInlining)] private static ByteLong MakeByteLong(byte a, long b) => new() { A = a, B = b };
    [MethodImpl(MethodImplOptions.NoInlining)] private static Nested MakeNested(byte a, long b) => new() { A = a, B = MakeByteLong(a, b), C = (nint)b, D = (short)b };
    [MethodImpl(MethodImplOptions.NoInlining)] private static Packed MakePacked(byte a, long b) => new() { A = a, B = b, C = (short)b };
    private static class Structs { public static readonly ByteLong ByteLong = MakeByteLong(200, long.MinValue + 1); public static readonly Nested Nested = MakeNested(3, -9); public static readonly Packed Packed = MakePacked(5, 0x0102_0304_0506_0708); }

    [MethodImpl(MethodImplOptions.NoInlining)] private static long DoubleBits(double x) => BitConverter.DoubleToInt64Bits(x);
    [MethodImpl(MethodImplOptions.NoInlining)] private static float FloatFromBits(int x) => BitConverter.Int32BitsToSingle(x);
    private static class Bits { public static readonly long Double = DoubleBits(-1.5); public static readonly float Float = FloatFromBits(0x7FC0_0001); public static readonly bool LittleEndian = BitConverter.IsLittleEndian; }

    private static ReadOnlySpan<byte> Bytes => [1, 2, 3, 4, 5, 6, 7, 0xf8];
    private static ReadOnlySpan<long> Longs => [1L << 40, -5];
    private static class Spans { public static readonly long Element = Longs[1]; public static readonly byte Byte = Bytes[7]; public static readonly int Length = "h\u00e9"u8.Length; }
    private static class SpanRead { public static readonly long Long = MemoryMarshal.Read<long>(Bytes); }

    [MethodImpl(MethodImplOptions.NoInlining)] private static TimeSpan Seconds(long x) => new TimeSpan(x * TimeSpan.TicksPerSecond);
    private static class Library { public static readonly TimeSpan Span = Seconds(-3); public static readonly DateTime Ticks = new DateTime(638_000_000_000_000_000, DateTimeKind.Utc), Last = DateTime.MaxValue; public static readonly Half Half = Half.MaxValue; public static readonly decimal Decimal = decimal.MinusOne; public static readonly UInt128 Wide = new UInt128(1, ulong.MaxValue); public static readonly Large Enum = Large.Value; }

    private static readonly byte s_before = 1;
    private static class References { public static readonly int[] Ints = [1, -2, int.MinValue]; public static readonly string String = "h\u00e9llo \u20ac"; public static readonly object Boxed = 42; public static readonly Type Type = typeof(List<int>); }
    private static class Delegates { public static readonly Func<long, TimeSpan> Delegate = Seconds; }
    private static class Functions { public static readonly delegate*<long, TimeSpan> Function = &Seconds; }

    // Fields that change must have memory of their own, with the alignment of their type.
    private static class Mutable { public static byte Byte = 0xfe; public static long Long = 1L << 33; public static byte Byte2 = 3; public static double Double = 1.25; public static nint NInt = -2; public static DateTime Date = new DateTime(5); }

    private static void Layouts()
    {
        Type type = typeof(Size);
        string sizes = $"{Size.NInt} {Size.Pointer} {Size.IntPtrSize} {Size.ByteLong} {Size.Nested} {Size.Packed} {Size.Reference} {Size.Offset} {Size.Nullable} {Size.Pair} {Size.Max} {Size.UMax}";
        Check(type, "all", in sizes, sizes, Sizes());
        type = typeof(Structs);
        Check(type, "ByteLong", in Structs.ByteLong, Structs.ByteLong, MakeByteLong(Input((byte)200), Input(long.MinValue + 1)));
        Check(type, "Nested", in Structs.Nested, Structs.Nested, MakeNested(Input((byte)3), Input(-9L)));
        Check(type, "Packed", in Structs.Packed, Structs.Packed, MakePacked(Input((byte)5), Input(0x0102_0304_0506_0708)));
        type = typeof(Bits);
        Check(type, "Double", in Bits.Double, Bits.Double, DoubleBits(Input(-1.5)));
        Check(type, "Float", in Bits.Float, Bits.Float, FloatFromBits(Input(0x7FC0_0001)));
        int one = Input(1);
        Check(type, "LittleEndian", in Bits.LittleEndian, Bits.LittleEndian, *(byte*)&one == 1);
        type = typeof(Spans);
        byte[] bytes = Input<byte[]>([1, 2, 3, 4, 5, 6, 7, 0xf8]);
        Check(typeof(SpanRead), "Long", in SpanRead.Long, SpanRead.Long, MemoryMarshal.Read<long>(bytes), evaluated: false);
        Check(type, "Byte", in Spans.Byte, Spans.Byte, Input((byte)0xf8));
        Check(type, "Element", in Spans.Element, Spans.Element, -5L);
        Check(type, "Length", in Spans.Length, Spans.Length, 3);
        type = typeof(Library);
        Check(type, "Span", in Library.Span, Library.Span, Seconds(Input(-3L)));
        Check(type, "Ticks", in Library.Ticks, Library.Ticks, new DateTime(Input(638_000_000_000_000_000), DateTimeKind.Utc));
        Check(type, "Last", in Library.Last, Library.Last, new DateTime(Input(3_155_378_975_999_999_999)));
        Check(type, "Half", in Library.Half, Library.Half, BitConverter.UInt16BitsToHalf(Input((ushort)0x7BFF)));
        Check(type, "Decimal", in Library.Decimal, Library.Decimal, new decimal(Input(-1)));
        Check(type, "Wide", in Library.Wide, Library.Wide, new UInt128(Input(1UL), Input(ulong.MaxValue)));
        Check(type, "Enum", in Library.Enum, Library.Enum, (Large)Input(0x1234_5678_90AB_CDEF));
        type = typeof(References);
        Check(type, "Ints", in References.Ints, References.Ints, new[] { Input(1), Input(-2), Input(int.MinValue) });
        Check(type, "String", in References.String, References.String, new string(['h', '\u00e9', 'l', 'l', 'o', ' ', '\u20ac']));
        Check(type, "Boxed", in References.Boxed, References.Boxed, Input(42));
        Check(type, "Type", in References.Type, References.Type, Input(new List<int>()).GetType());
        Check(typeof(Delegates), "Delegate", Delegates.Delegate(Input(7L)), Delegates.Delegate(Input(7L)), Seconds(Input(7L)));
        Check(typeof(Functions), "Function", Functions.Function(Input(7L)), Functions.Function(Input(7L)), Seconds(Input(7L)), evaluated: false);

        type = typeof(Mutable);
        string before = $"{Mutable.Byte} {Mutable.Long} {Mutable.Byte2} {Text(Mutable.Double)} {Mutable.NInt} {Mutable.Date.Ticks}";
        Check(type, "before", in before, before, $"254 {1L << 33} 3 {Text(1.25)} -2 5");
        Mutable.Byte++; Mutable.Long -= s_before; Mutable.Byte2++; Mutable.Double *= 2; Mutable.NInt--; Mutable.Date = Mutable.Date.AddTicks(1L << 40);
        string after = $"{Mutable.Byte} {Mutable.Long} {Mutable.Byte2} {Text(Mutable.Double)} {Mutable.NInt} {Mutable.Date.Ticks}";
        Check(type, "after", in after, after, $"255 {(1L << 33) - 1} 4 {Text(2.5)} -3 {(1L << 40) + 5}");
    }

    // ILC evaluates the managed body of these, and the code generator has operations for them. Which of them ILC can
    // evaluate depends on the target.
    [MethodImpl(MethodImplOptions.NoInlining)] private static Vector128<int> Int128Ops(int x, int y) => Vector128.Create(x) + Vector128.Create(y, x, y, 7);
    [MethodImpl(MethodImplOptions.NoInlining)] private static Vector<double> VectorOps(double x, double y) => new Vector<double>(x) * new Vector<double>(y);
    [MethodImpl(MethodImplOptions.NoInlining)] private static double VectorSum(double x, double y) => Vector.Sum(new Vector<double>(x) * new Vector<double>(y));
    [MethodImpl(MethodImplOptions.NoInlining)] private static double VectorDot(double x, double y) => Vector.Dot(new Vector<double>(x), new Vector<double>(y));
    [MethodImpl(MethodImplOptions.NoInlining)] private static T VectorSum<T>(T x) => Vector.Sum(new Vector<T>(x));
    [MethodImpl(MethodImplOptions.NoInlining)] private static float Vector128Sum(float x, float y) => Vector128.Sum(Vector128.Create(x, y, y, x));
    [MethodImpl(MethodImplOptions.NoInlining)] private static Vector4 Vector4Ops(float x, float y) => new Vector4(x) * y + new Vector4(1, 2, 3, x);
    [MethodImpl(MethodImplOptions.NoInlining)] private static int Counts(uint x) => BitOperations.PopCount(x) * 1000 + BitOperations.LeadingZeroCount(x) * 100 + BitOperations.TrailingZeroCount(x);
    [MethodImpl(MethodImplOptions.NoInlining)] private static double MaxMin(double x, double y) => Math.Max(x, y) - Math.Min(y, x);
    // Platform intrinsics. Their operands are integers, so nothing else can keep ILC from evaluating the constructor.
    [MethodImpl(MethodImplOptions.NoInlining)] private static uint Crc32(uint x, uint y) => Sse42.IsSupported ? Sse42.Crc32(x, y) : 0;
    [MethodImpl(MethodImplOptions.NoInlining)] private static uint BitsSet(uint x) => Popcnt.IsSupported ? Popcnt.PopCount(x) : 0;
    [MethodImpl(MethodImplOptions.NoInlining)] private static uint ReverseBits(uint x) => ArmBase.IsSupported ? ArmBase.ReverseElementBits(x) : 0;
    [MethodImpl(MethodImplOptions.NoInlining)] private static Vector128<int> Splat(int x) => PackedSimd.IsSupported ? PackedSimd.Splat(x) : default;
    [MethodImpl(MethodImplOptions.NoInlining)] private static Vector128<int> SseAdd(Vector128<int> x) => Sse2.IsSupported ? Sse2.Add(x, x) : default;
    private static class X86Crc32 { public static readonly uint A = Crc32(0, 5); }
    private static class X86PopCount { public static readonly uint A = BitsSet(0xF0F1); }
    private static class X86Add { public static readonly Vector128<int> A = SseAdd(Vector128.Create(5, -6, 7, int.MaxValue)); }
    private static class ArmReverse { public static readonly uint A = ReverseBits(5); }
    private static class WasmSplat { public static readonly Vector128<int> A = Splat(-7); }
    private static class Int128Vector { public static readonly Vector128<int> A = Int128Ops(-5, int.MaxValue); }
    private static class DoubleVector { public static readonly Vector<double> A = VectorOps(-1.5, 0.1); }
    private static class DoubleSum { public static readonly double A = VectorSum(1.5, -2), NegativeZero = VectorSum(-0.0, 1); }
    private static class DoubleDot { public static readonly double NegativeZero = VectorDot(-0.0, 1); }
    private static class FloatSum { public static readonly float NegativeZero = VectorSum(-0f), Rounded = VectorSum(0.1f); }
    private static class FloatSum128 { public static readonly float NegativeZero = Vector128Sum(-0f, -0f), Rounded = Vector128Sum(1e8f, 3); }
    private static class IntSum { public static readonly int A = VectorSum(int.MaxValue); }
    private static class FloatVector4 { public static readonly Vector4 A = Vector4Ops(1.5f, -2); }
    private static class BitCounts { public static readonly int A = Counts(0x00F0_F000); }
    private static class MaxMinValues { public static readonly double A = MaxMin(double.NaN, 1), B = MaxMin(-0.0, 0.0); }

    private static void Intrinsics()
    {
        Check(typeof(Int128Vector), "A", in Int128Vector.A, Int128Vector.A, Int128Ops(Input(-5), Input(int.MaxValue)), evaluated: false);
        Check(typeof(DoubleVector), "A", in DoubleVector.A, DoubleVector.A, VectorOps(Input(-1.5), Input(0.1)), evaluated: false);
        Check(typeof(DoubleSum), "A", in DoubleSum.A, DoubleSum.A, VectorSum(Input(1.5), Input(-2.0)), evaluated: false);
        Check(typeof(DoubleSum), "NegativeZero", in DoubleSum.NegativeZero, DoubleSum.NegativeZero, VectorSum(Input(-0.0), Input(1.0)), evaluated: false);
        Check(typeof(DoubleDot), "NegativeZero", in DoubleDot.NegativeZero, DoubleDot.NegativeZero, VectorDot(Input(-0.0), Input(1.0)), evaluated: false);
        Check(typeof(FloatSum), "NegativeZero", in FloatSum.NegativeZero, FloatSum.NegativeZero, VectorSum(Input(-0f)), evaluated: false);
        Check(typeof(FloatSum), "Rounded", in FloatSum.Rounded, FloatSum.Rounded, VectorSum(Input(0.1f)), evaluated: false);
        Check(typeof(FloatSum128), "NegativeZero", in FloatSum128.NegativeZero, FloatSum128.NegativeZero, Vector128Sum(Input(-0f), Input(-0f)), evaluated: false);
        Check(typeof(FloatSum128), "Rounded", in FloatSum128.Rounded, FloatSum128.Rounded, Vector128Sum(Input(1e8f), Input(3f)), evaluated: false);
        Check(typeof(IntSum), "A", in IntSum.A, IntSum.A, VectorSum(Input(int.MaxValue)), evaluated: false);
        Check(typeof(FloatVector4), "A", in FloatVector4.A, FloatVector4.A, Vector4Ops(Input(1.5f), Input(-2f)), evaluated: false);
        Check(typeof(BitCounts), "A", in BitCounts.A, BitCounts.A, Counts(Input(0x00F0_F000u)), evaluated: false);
        Check(typeof(X86Crc32), "A", in X86Crc32.A, X86Crc32.A, Crc32(Input(0u), Input(5u)), evaluated: false);
        Check(typeof(X86PopCount), "A", in X86PopCount.A, X86PopCount.A, BitsSet(Input(0xF0F1u)), evaluated: false);
        Check(typeof(X86Add), "A", in X86Add.A, X86Add.A, SseAdd(Input(Vector128.Create(5, -6, 7, int.MaxValue))), evaluated: false);
        Check(typeof(ArmReverse), "A", in ArmReverse.A, ArmReverse.A, ReverseBits(Input(5u)), evaluated: false);
        Check(typeof(WasmSplat), "A", in WasmSplat.A, WasmSplat.A, Splat(Input(-7)), evaluated: false);
        Check(typeof(MaxMinValues), "A", in MaxMinValues.A, MaxMinValues.A, MaxMin(Input(double.NaN), Input(1.0)), evaluated: false);
        Check(typeof(MaxMinValues), "B", in MaxMinValues.B, MaxMinValues.B, MaxMin(Input(-0.0), Input(0.0)), evaluated: false);
    }

    public static int Main()
    {
        Conversions();
        Operators();
        Layouts();
        Intrinsics();
        if (s_failures != 0)
        {
            Console.WriteLine($"{s_failures} checks failed");
            return 1;
        }
        return 100;
    }
}
