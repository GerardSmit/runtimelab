// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.Threading;

namespace EmbeddedSmoke
{
    // Stress test for the process-wide memory barrier of embedded platforms that run managed code on several cores (the
    // PS Vita). Publisher threads store references to freshly initialized objects with plain stores, reader threads
    // read them back, and the main thread collects the GC heap in a loop. The GC suspends the threads and moves the
    // objects, and the barrier must order the stores of every thread first. A reader that sees an object whose
    // fields do not match, or one that went back in time, has seen an unordered store or a stale reference.
    //
    // This cannot run in CI. It takes a console or an emulator with several cores to mean anything.
    internal static class Barrier
    {
        private const int Publishers = 2;
        private const int Readers = 2;
        private const int Seconds = 10;
        private const int PayloadLength = 24;

        private sealed class Node
        {
            public readonly long Sequence;
            public readonly object[] Payload;

            public Node(long sequence)
            {
                Sequence = sequence;
                Payload = new object[PayloadLength];
                for (int i = 0; i < Payload.Length; i++)
                {
                    Payload[i] = new long[] { sequence, i };
                }
            }

            public string? Check()
            {
                for (int i = 0; i < Payload.Length; i++)
                {
                    if (!(Payload[i] is long[] values) || values.Length != 2 || values[0] != Sequence || values[1] != i)
                    {
                        return $"node {Sequence} slot {i} has {(Payload[i] == null ? "null" : Payload[i].GetType().Name)}";
                    }
                }
                return null;
            }
        }

        // Plain fields, one per publisher: no volatile access orders them, only the barrier of the GC does.
        private static readonly Node?[] s_slots = new Node?[Publishers];
        private static volatile bool s_stop;
        private static string? s_failure;

        private static void Fail(string message)
        {
            Interlocked.CompareExchange(ref s_failure, message, null);
            s_stop = true;
        }

        public static string? Run()
        {
            s_stop = false;
            s_failure = null;
            var threads = new Thread[Publishers + Readers];
            long published = 0;
            long read = 0;

            for (int i = 0; i < Publishers; i++)
            {
                int slot = i;
                threads[i] = new Thread(() =>
                {
                    for (long sequence = 1; !s_stop; sequence++)
                    {
                        s_slots[slot] = new Node(sequence);
                        Interlocked.Increment(ref published);
                    }
                });
            }

            for (int i = 0; i < Readers; i++)
            {
                threads[Publishers + i] = new Thread(() =>
                {
                    var last = new long[Publishers];
                    while (!s_stop)
                    {
                        for (int slot = 0; slot < Publishers; slot++)
                        {
                            Node? node = s_slots[slot];
                            if (node == null)
                            {
                                continue;
                            }

                            string? problem = node.Check();
                            if (problem != null)
                            {
                                Fail("stale or unordered object: " + problem);
                                return;
                            }
                            if (node.Sequence < last[slot])
                            {
                                Fail($"slot {slot} went back from {last[slot]} to {node.Sequence}");
                                return;
                            }
                            last[slot] = node.Sequence;
                            Interlocked.Increment(ref read);
                        }
                    }
                });
            }

            foreach (Thread thread in threads)
            {
                thread.Start();
            }

            long end = Environment.TickCount64 + Seconds * 1000;
            int collections = 0;
            while (Environment.TickCount64 < end && !s_stop)
            {
                // Allocate between the collections so that the GC has objects to move.
                for (int i = 0; i < 100; i++)
                {
                    _ = new byte[256];
                }
                GC.Collect();
                collections++;
            }

            s_stop = true;
            foreach (Thread thread in threads)
            {
                if (!thread.Join(10_000))
                {
                    return "a thread did not stop";
                }
            }

            if (s_failure != null)
            {
                return s_failure;
            }

            // A run without collections or without work proves nothing.
            if (collections < 10 || Interlocked.Read(ref published) == 0 || Interlocked.Read(ref read) == 0)
            {
                return $"too little work: {collections} collections, {published} published, {read} read";
            }

            Console.WriteLine($"Barrier: {collections} collections, {published} objects published, {read} reads");
            return null;
        }
    }
}
