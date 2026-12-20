// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable 649

namespace ILCompiler.Compiler.Tests.Assets
{
    // RVA data of arrays with 2, 4 and 8 byte elements. The lengths differ so that each array gets its own RVA field.
    public static class BigEndianData
    {
        public static readonly short[] Shorts = new short[] { 0x0102, 0x0304, 0x0506, 0x0708, 0x090A };
        public static readonly int[] Ints = new int[] { 0x01020304, 0x05060708, 0x090A0B0C, 0x0D0E0F10, 0x11121314, 0x15161718 };
        public static readonly long[] Longs = new long[]
        {
            0x0102030405060708, 0x1112131415161718, 0x2122232425262728, 0x3132333435363738,
            0x4142434445464748, 0x5152535455565758, 0x6162636465666768
        };
    }

    // Preinitialized by the static constructor interpreter.
    public static class BigEndianPreinitArray
    {
        public static readonly int[] Ints = new int[] { 0x01020304, 0x05060708, 0x090A0B0C, 0x0D0E0F10, 0x11121314, 0x15161718 };
        public static readonly int FirstInt = Ints[0];
        public static readonly int SecondIntPlusOne = Ints[1] + 1;
    }

    public static class BigEndianPreinitScalars
    {
        public static readonly long Long = 0x0102030405060708;
        public static readonly int Int = (int)Long + 1;
    }

    public static class BigEndianPreinitString
    {
        public static readonly string Text = "AB";
        public static readonly int TextLength = Text.Length;
    }
}
