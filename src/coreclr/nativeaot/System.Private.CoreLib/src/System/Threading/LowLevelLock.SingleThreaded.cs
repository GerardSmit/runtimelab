// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;

namespace System.Threading
{
    // Without a finalizer thread, finalizers interrupt the code that allocates. One that needs a lock which that code holds
    // can't wait for it, since there is no other thread to release it. So finalizers stay pending while a lock is held.
    // TODO-LLVM: finalizers wait until no runtime lock is held; remove once NativeAOT supports single-threaded finalization natively. See issue #417.
    internal sealed partial class LowLevelLock
    {
        private static int s_heldCount;

        // Whether the only thread holds a lock of this type.
        internal static bool IsAnyHeld => s_heldCount != 0;

        static partial void OnAcquired() => s_heldCount++;

        static partial void OnReleased()
        {
            Debug.Assert(s_heldCount > 0);
            s_heldCount--;
        }
    }
}
