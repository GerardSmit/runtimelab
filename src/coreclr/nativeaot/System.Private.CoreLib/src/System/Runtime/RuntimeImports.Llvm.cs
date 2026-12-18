// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

#pragma warning disable SA1121 // Use built-in type alias
using JSPointerType = System.Double;

namespace System.Runtime
{
    internal static partial class RuntimeImports
    {
        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeLibrary, "RhpHasSufficientShadowStack")]
        internal static extern bool RhpHasSufficientShadowStack();

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeLibrary, "RhpBrowserThreadStackTrace")]
        internal static extern unsafe int RhpBrowserThreadStackTrace(int operation, int handle, JSPointerType pBuffer, int allFramesAsJS);

        [MethodImpl(MethodImplOptions.InternalCall)]
        [RuntimeImport(RuntimeLibrary, "RhpGetStackTraceIpCanary")]
        internal static extern unsafe int RhpGetStackTraceIpCanary();

        [LibraryImport(RuntimeLibrary, EntryPoint = "RhpGetBiasedWasmFunctionIndexForFunctionPointer")]
        internal static unsafe partial int RhpGetBiasedWasmFunctionIndexForFunctionPointer(JSPointerType functionPointer);

        [LibraryImport(RuntimeLibrary, EntryPoint = "RhpInitializeStackTraceIpMap")]
        internal static unsafe partial void RhpInitializeStackTraceIpMap(JSPointerType pEntries, int count);
    }
}
