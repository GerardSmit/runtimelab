// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.InteropServices;

namespace ILCompiler.Compiler.Tests.Assets.LlvmTypes;

public struct FloatWrapper { public float Value; }
public struct IntPair { public int X, Y; }
public struct Mixed { public double X; public long Y; }
public struct FloatTriple { public float X, Y, Z; }
public struct DoubleTriple { public double X, Y, Z; }
public struct ByteTriple { public byte X, Y, Z; }
public struct ByteFive { public ByteTriple X; public byte Y, Z; }
public struct ByteSix { public ByteTriple X, Y; }
public struct ByteSeven { public ByteTriple X, Y; public byte Z; }
public struct ByteEleven { public ByteTriple X, Y, Z; public byte A, B; }
public struct ByteFourteen { public ByteEleven X; public ByteTriple Y; }

public static class NativeMethods
{
    [DllImport("Library", CallingConvention = CallingConvention.Cdecl)]
    public static extern double SumArgs(int count, __arglist);

    public static double Sum() => SumArgs(3, __arglist(3.25f, (sbyte)-2, (ushort)56789));

    [DllImport("Library", CallingConvention = CallingConvention.FastCall)]
    public static extern int Fast(byte x, int y, double z);

    [DllImport("Library", CallingConvention = CallingConvention.StdCall)]
    public static extern Mixed Std(FloatTriple x, byte y);

    [UnmanagedCallersOnly]
    public static System.Int128 Wide(int a, System.Int128 b, System.Int128 c, System.Int128 d, System.Int128 e) => default;
}
