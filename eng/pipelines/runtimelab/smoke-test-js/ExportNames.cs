// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.InteropServices.JavaScript;

// The JS runtime finds the [JSExport] methods of the application by the names of their WASM exports, which it computes
// in the same way as the generator: here with a hyphen in the assembly name ("JsSmoke-Test"), non-ASCII names, and two
// names which only differ in "." and "_". C# has no identifiers in the supplementary planes.

namespace SmokeTest.Names
{
    public static partial class Ünïcode
    {
        [JSExport]
        internal static string Ĥéllo() => "accent";

        [JSExport]
        internal static string Привет() => "cyrillic";

        [JSExport]
        internal static string 你好() => "cjk";
    }
}

namespace SmokeTest.Collide
{
    public static partial class B_C
    {
        [JSExport]
        internal static int Value() => 1;
    }
}

namespace SmokeTest.Collide.B
{
    public static partial class C
    {
        [JSExport]
        internal static int Value() => 2;
    }
}
