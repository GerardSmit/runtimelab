// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

[assembly: SupportedOSPlatform("browser")]

namespace SmokeTest.Library;

public static partial class LibraryExports
{
    // Also called from the application: NativeAOT only compiles the assemblies that the application uses.
    [JSExport]
    public static string Describe(int value) => $"library {value}";
}
