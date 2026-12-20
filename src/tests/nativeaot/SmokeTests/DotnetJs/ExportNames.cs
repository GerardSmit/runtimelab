// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.InteropServices.JavaScript;

// NAOT-LLVM: the names of the exports are encoded in the names of WASM exports, which the JS host has to compute
// in the same way: non-ASCII names, and names which only differ in the characters that used to share an encoding.
namespace DotnetJs.App.Names
{
    public static partial class Ünïcode
    {
        [JSExport]
        public static string Ĥéllo() => "accent";

        [JSExport]
        public static string Привет() => "cyrillic";

        [JSExport]
        public static string 你好() => "cjk";
    }
}

namespace DotnetJs.App.Collide
{
    // "Collide.B_C:Value" and "Collide.B.C:Value" shared the symbol "Collide_B_C_Value".
    public static partial class B_C
    {
        [JSExport]
        public static int Value() => 1;
    }
}

namespace DotnetJs.App.Collide.B
{
    public static partial class C
    {
        [JSExport]
        public static int Value() => 2;
    }
}
