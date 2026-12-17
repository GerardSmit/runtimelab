// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;

namespace System.Threading
{
    // ILC detects this type in the input CoreLib. Require the matching offsets
    // at compile time, before any managed code can run against the wrong heap.
    internal static class CompactObjectHeaders
    {
        internal const bool Enabled = AsmOffsets.CompactObjectHeaders;
    }

    internal static class ObjectHeader
    {
        internal const int MASK_HASHCODE_INDEX = (1 << 26) - 1;

        private static unsafe int GetIndex(object obj)
        {
            int index = SyncTable.FindEntry(obj);
            return index != 0 ? index : SyncTable.AssignEntry(obj, null);
        }

        public static int GetHashCode(object o)
        {
            int index = GetIndex(o);
            int hash = SyncTable.GetHashCode(index);
            if (hash == 0)
            {
                hash = RuntimeHelpers.GetNewHashCode() & MASK_HASHCODE_INDEX;
                hash = SyncTable.SetHashCode(index, hash == 0 ? 1 : hash);
            }
            GC.KeepAlive(o);
            return hash;
        }

        public static int TryGetHashCode(object o)
        {
            int index = SyncTable.FindEntry(o);
            int hash = index == 0 ? 0 : SyncTable.GetHashCode(index);
            GC.KeepAlive(o);
            return hash;
        }

        public static Lock GetLockObject(object o)
        {
            Lock result = SyncTable.GetLockObject(GetIndex(o));
            GC.KeepAlive(o);
            return result;
        }

        public static bool TryAcquireThinLock(object obj, int millisecondsTimeout = 0) =>
            GetLockObject(obj).TryEnter_Outlined(millisecondsTimeout);

        public static void AcquireThinLock(object obj) => TryAcquireThinLock(obj, Timeout.Infinite);

        public static void Release(object obj)
        {
            int index = SyncTable.FindEntry(obj);
            if (index == 0)
                throw new SynchronizationLockException();
            SyncTable.GetLockObject(index).Exit();
            GC.KeepAlive(obj);
        }

        public static bool IsAcquired(object obj)
        {
            int index = SyncTable.FindEntry(obj);
            bool held = index != 0 && SyncTable.GetLockObject(index).IsHeldByCurrentThread;
            GC.KeepAlive(obj);
            return held;
        }
    }
}
