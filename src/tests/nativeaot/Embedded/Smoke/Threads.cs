// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.Threading;

namespace EmbeddedSmoke
{
    // Threads that start, run and return while the GC runs. The embedded platforms detach a thread when it returns, so
    // the GC must never read a thread that has gone.
    internal static class Threads
    {
        private const int Rounds = 50;
        private const int ThreadsPerRound = 6;

        public static string? Run()
        {
            int total = 0;
            for (int round = 0; round < Rounds; round++)
            {
                var threads = new Thread[ThreadsPerRound];
                for (int i = 0; i < threads.Length; i++)
                {
                    threads[i] = new Thread(() =>
                    {
                        // Keep references on the stack of the thread while it allocates.
                        object[] live = new object[64];
                        for (int j = 0; j < live.Length; j++)
                        {
                            live[j] = new int[16];
                        }
                        Interlocked.Add(ref total, live.Length);
                    });
                    threads[i].Start();
                }

                // Collect while the threads run and while they return.
                GC.Collect();
                foreach (Thread thread in threads)
                {
                    thread.Join();
                }
                GC.Collect();
            }

            int expected = Rounds * ThreadsPerRound * 64;
            return total == expected ? null : $"{total} of {expected} thread bodies ran";
        }
    }
}
