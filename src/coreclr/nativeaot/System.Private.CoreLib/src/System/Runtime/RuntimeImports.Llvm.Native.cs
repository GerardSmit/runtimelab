// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace System.Runtime
{
    internal static partial class RuntimeImports
    {
        // ThunksMapping and the Apple assembly templates use the platform's F_CALL_CONV.
        // These helpers only return sizes or translate addresses within an existing mapping.
        [LibraryImport(RuntimeLibrary)]
        [SuppressGCTransition]
        internal static partial int RhpGetNumThunkBlocksPerMapping();

        [LibraryImport(RuntimeLibrary)]
        [SuppressGCTransition]
        internal static partial int RhpGetNumThunksPerBlock();

        [LibraryImport(RuntimeLibrary)]
        [SuppressGCTransition]
        internal static partial int RhpGetThunkSize();

        [LibraryImport(RuntimeLibrary)]
        [SuppressGCTransition]
#if TARGET_X86 && TARGET_WINDOWS
        [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvFastcall) })]
#endif
        internal static partial IntPtr RhpGetThunkDataBlockAddress(IntPtr thunkStubAddress);

        [LibraryImport(RuntimeLibrary)]
        [SuppressGCTransition]
#if TARGET_X86 && TARGET_WINDOWS
        [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvFastcall) })]
#endif
        internal static partial IntPtr RhpGetThunkStubsBlockAddress(IntPtr thunkDataAddress);

        [LibraryImport(RuntimeLibrary)]
        [SuppressGCTransition]
        internal static partial int RhpGetThunkBlockSize();
    }
}
