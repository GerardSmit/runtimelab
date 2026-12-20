// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.Diagnostics;
using System.Threading;

namespace EmbeddedSmoke
{
    // Timed waits. The embedded platforms take the deadline of a wait on the clock of their pthreads, and a wrong clock
    // makes it return at once or never.
    internal static class Waits
    {
        public static string? Run()
        {
            object monitor = new object();
            long elapsed;
            lock (monitor)
            {
                long start = Stopwatch.GetTimestamp();
                bool pulsed = Monitor.Wait(monitor, 100);
                elapsed = (Stopwatch.GetTimestamp() - start) * 1000 / Stopwatch.Frequency;
                if (pulsed)
                {
                    return "Monitor.Wait(100) reported a pulse that nobody sent";
                }
            }

            // About 100 ms, with room for the scheduler: 1 ms yields, and a thread that does not get a core.
            if (elapsed < 90 || elapsed > 500)
            {
                return $"Monitor.Wait(100) took {elapsed} ms";
            }

            // A pulse ends a wait before its timeout.
            bool signalled = false;
            var waiter = new Thread(() =>
            {
                lock (monitor)
                {
                    signalled = Monitor.Wait(monitor, 10_000);
                }
            });
            waiter.Start();
            Thread.Sleep(100);
            lock (monitor)
            {
                Monitor.PulseAll(monitor);
            }
            if (!waiter.Join(5_000))
            {
                return "A pulse did not end Monitor.Wait(10000)";
            }

            return signalled ? null : "Monitor.Wait returned false after a pulse";
        }
    }
}
