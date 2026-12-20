// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// NAOT-LLVM: types and signatures whose WebAssembly ABI is pinned by LlvmWasmAbiTests.

using System.Runtime.InteropServices;

namespace ILCompiler.Compiler.Tests.Assets.LlvmWasmAbi
{
    using System;
    using System.Runtime.Intrinsics;

    public enum ByteEnum : byte { }
    public enum LongEnum : long { }

    public struct BoolWrapper { public bool Value; }
    public struct ByteWrapper { public byte Value; }
    public struct ShortWrapper { public short Value; }
    public struct CharWrapper { public char Value; }
    public struct IntWrapper { public int Value; }
    public struct LongWrapper { public long Value; }
    public struct FloatWrapper { public float Value; }
    public struct DoubleWrapper { public double Value; }
    public struct PointerWrapper { public IntPtr Value; }
    public struct ObjectWrapper { public object Value; }
    public struct EnumWrapper { public LongEnum Value; }
    public struct NestedFloat { public FloatWrapper Value; }
    public struct DeepNestedLong { public NestedLong Value; }
    public struct NestedLong { public LongWrapper Value; }
    public struct Empty { }
    public struct IntPair { public int X, Y; }
    public struct ByteTriple { public byte X, Y, Z; }
    public struct FloatPair { public float X, Y; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct PackedInt { public int Value; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct PackedByteInt { public byte X; public int Y; }

    [StructLayout(LayoutKind.Sequential, Size = 8)]
    public struct PaddedInt { public int Value; }

    public class Methods
    {
        public static void Void() { }
        public static int Primitives(bool a, sbyte b, byte c, short d, ushort e, char f, int g, uint h) => 0;
        public static long Wide(long a, ulong b, float c, double d, IntPtr e, UIntPtr f) => 0;
        public static object References(object a, object[] b, int[] c, ref int d) => null;
        public static ByteEnum Enums(ByteEnum a, LongEnum b) => default;

        public static IntWrapper Wrappers(BoolWrapper a, ByteWrapper b, ShortWrapper c, CharWrapper d,
            LongWrapper e, FloatWrapper f, DoubleWrapper g, PointerWrapper h, ObjectWrapper i, EnumWrapper j) => default;
        public static NestedFloat Nested(NestedFloat a, DeepNestedLong b) => default;
        public static IntPair Pair(IntPair a, ByteTriple b, FloatPair c, Empty d) => default;
        public static PackedInt Packed(PackedInt a, PackedByteInt b, PaddedInt c) => default;
        public static Int128 Wide128(Int128 a, Vector128<float> b) => default;
        public static Vector64<float> Vector(Vector64<float> a) => default;

        public int Instance(int a) => a;
        public FloatWrapper InstanceWrapper(FloatWrapper a) => a;
        public Int128 InstanceByRefReturn() => default;

        [DllImport("Library")]
        public static extern IntPair NativePair(IntPair a, ByteTriple b, FloatWrapper c);

        [DllImport("Library")]
        public static extern Int128 NativeWide(Int128 a, Vector128<float> b, double c);

        [UnmanagedCallersOnly]
        public static long Exported(IntWrapper a, Int128 b, IntPtr c) => 0;
    }

    public class Generic<T>
    {
        public static T Shared(T a) => a;
    }
}
