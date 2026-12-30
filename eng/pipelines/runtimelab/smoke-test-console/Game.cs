// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.InteropServices;

internal static class Game
{
    [UnmanagedCallersOnly(EntryPoint = "game_run")]
    public static int Run() => 42;
}
