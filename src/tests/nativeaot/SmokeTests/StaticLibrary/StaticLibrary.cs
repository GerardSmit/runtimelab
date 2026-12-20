// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

[assembly: DisableRuntimeMarshalling]

namespace StaticLibrary
{
    public static class Exports
    {
        // The statics and the collection exercise the runtime that starts on the first call from the native host.
        private static readonly string s_greeting = "static" + "library";

        [UnmanagedCallersOnly(EntryPoint = "StaticLibraryAdd")]
        public static int Add(int left, int right) => left + right;

        [UnmanagedCallersOnly(EntryPoint = "StaticLibraryGreetingLength")]
        public static int GreetingLength()
        {
            GC.Collect();
            return s_greeting.Length;
        }

        [UnmanagedCallersOnly(EntryPoint = "StaticLibraryCatch")]
        public static int Catch()
        {
            try
            {
                throw new InvalidOperationException();
            }
            catch (InvalidOperationException)
            {
                return 7;
            }
        }
    }
}
