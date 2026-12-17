// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace EmbeddedSmoke
{
    internal static class ObjectHeaders
    {
        private sealed class Item
        {
            public int Value;
        }

        internal static string? Run()
        {
            // Keep identity and lock state alive across several collections and
            // force the synchronization table to grow while a lock is held.
            var items = new Item[256];
            var hashes = new int[items.Length];
            object gate = new object();
            lock (gate)
            {
                for (int i = 0; i < items.Length; i++)
                {
                    items[i] = new Item { Value = i };
                    hashes[i] = RuntimeHelpers.GetHashCode(items[i]);
                }

                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                if (!Monitor.IsEntered(gate) || !Monitor.TryEnter(gate))
                    return "Monitor ownership lost after collection";
                Monitor.Exit(gate);
                if (!Monitor.IsEntered(gate))
                    return "Incorrect monitor recursion";
            }

            for (int i = 0; i < items.Length; i++)
            {
                if (items[i].Value != i || RuntimeHelpers.GetHashCode(items[i]) != hashes[i])
                    return "Incorrect object identity or payload";
            }

            return Monitor.IsEntered(gate) ? "Monitor still held" : null;
        }
    }
}
