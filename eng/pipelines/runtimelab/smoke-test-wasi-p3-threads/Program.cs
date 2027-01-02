// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Managed threads as cooperative threads of the component model (WasmEnableThreads and WasiVersion=p3).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

public static class Program
{
    private static int s_finalized;
    private static int s_finalizerThread;

    [ThreadStatic]
    private static int t_value;

    public static async Task<int> Main()
    {
        TestMonitor();
        TestWaitingStacks();
        TestStackLimits();
        TestFinalizers();
        TestExceptions();
        TestSpinning();
        TestCollecting();
        TestTimeouts();
        TestThreadPool();
        TestGlobalization();

        Stopwatch watch = Stopwatch.StartNew();
        await Task.Delay(50);
        Check(watch.ElapsedMilliseconds >= 45, $"Task.Delay took {watch.ElapsedMilliseconds} ms");
        Console.WriteLine("Timers: OK");

        MeasureSwitch();
        Console.WriteLine("PASSED");
        return 100;
    }

    // Two threads that hand work to each other.
    private static void TestMonitor()
    {
        const int Count = 1000;
        object gate = new object();
        bool isFull = false;
        int item = 0;
        List<int> received = new List<int>();

        Thread consumer = new Thread(() =>
        {
            for (int i = 0; i < Count; i++)
            {
                lock (gate)
                {
                    while (!isFull)
                    {
                        Monitor.Wait(gate);
                    }
                    received.Add(item);
                    isFull = false;
                    Monitor.Pulse(gate);
                }
            }
        });
        consumer.Start();
        for (int i = 0; i < Count; i++)
        {
            lock (gate)
            {
                while (isFull)
                {
                    Monitor.Wait(gate);
                }
                item = i;
                isFull = true;
                Monitor.Pulse(gate);
            }
        }
        consumer.Join();
        Check(!consumer.IsAlive, "The thread is alive after Join");
        Check(received.SequenceEqual(Enumerable.Range(0, Count)), "The items are wrong");
        Console.WriteLine("Monitor.Wait, Monitor.Pulse and Thread.Join: OK");
    }

    // The garbage collector has to find the objects that only the stacks of waiting threads refer to.
    private static void TestWaitingStacks()
    {
        const int Count = 8;
        using CountdownEvent ready = new CountdownEvent(Count);
        using ManualResetEventSlim go = new ManualResetEventSlim();
        int good = 0;
        Thread[] threads = new Thread[Count];
        for (int t = 0; t < Count; t++)
        {
            int id = t;
            threads[t] = new Thread(() =>
            {
                string[] values = Enumerable.Range(0, 1000).Select(i => $"{id}:{i}").ToArray();
                t_value = id;
                ready.Signal();
                go.Wait();
                if (t_value == id && Enumerable.Range(0, 1000).All(i => values[i] == $"{id}:{i}"))
                {
                    Interlocked.Increment(ref good);
                }
            });
            threads[t].Start();
        }
        ready.Wait();
        for (int i = 0; i < 20; i++)
        {
            GC.KeepAlive(new byte[100_000]);
            GC.Collect(i % 3);
        }
        go.Set();
        foreach (Thread thread in threads)
        {
            thread.Join();
        }
        Check(good == Count, $"Only {good} threads found their values");
        Console.WriteLine("Objects and thread statics of waiting threads: OK");
    }

    // Each thread has its own stack limit, also when a thread that started later has its stack at a lower address.
    private static void TestStackLimits()
    {
        using AutoResetEvent firstEnds = new AutoResetEvent(false);
        using AutoResetEvent secondContinues = new AutoResetEvent(false);
        using AutoResetEvent thirdEnds = new AutoResetEvent(false);
        int depth = 0;
        Thread first = new Thread(() => firstEnds.WaitOne());
        Thread second = new Thread(() =>
        {
            secondContinues.WaitOne();
            depth = Recurse(1000, "a", "b").Length;
        });
        first.Start();
        second.Start();
        firstEnds.Set();
        first.Join();

        // Takes the memory of the first one.
        Thread third = new Thread(() =>
        {
            thirdEnds.WaitOne();
            Recurse(1000, "c", "d");
        });
        third.Start();
        Thread.Sleep(1);
        secondContinues.Set();
        second.Join();
        thirdEnds.Set();
        third.Join();
        Check(depth == 1001, $"The recursion gave {depth}");
        Console.WriteLine("Stack limits: OK");

        [MethodImpl(MethodImplOptions.NoInlining)]
        static string Recurse(int count, string left, string right)
        {
            if (count == 0)
            {
                return left;
            }
            string result = Recurse(count - 1, right, left);
            GC.KeepAlive(left);
            GC.KeepAlive(right);
            return result + "x";
        }
    }

    private static void TestFinalizers()
    {
        Create();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Check(s_finalized > 0, "No finalizer ran");
        Check(s_finalizerThread != Environment.CurrentManagedThreadId, "The finalizers ran on this thread");
        Console.WriteLine("Finalizers: OK");

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Create()
        {
            for (int i = 0; i < 10; i++)
            {
                new Finalizable();
            }
        }
    }

    private static void TestExceptions()
    {
        string? message = null;
        Thread thread = new Thread(() =>
        {
            try
            {
                Thread.Sleep(1);
                throw new InvalidOperationException("thrown");
            }
            catch (InvalidOperationException exception)
            {
                message = exception.Message;
            }
        });
        thread.Start();
        thread.Join();
        Check(message == "thrown", "The exception got lost");
        Console.WriteLine("Exceptions: OK");
    }

    // No other thread runs during a loop, unless it yields.
    private static void TestSpinning()
    {
        bool isSet = false;
        Thread thread = new Thread(() => Volatile.Write(ref isSet, true));
        thread.Start();
        SpinWait.SpinUntil(() => Volatile.Read(ref isSet));
        thread.Join();

        // Nor does one run during a wait without a time-out, except that this yields when it fails.
        thread = new Thread(() => Thread.Sleep(1));
        thread.Start();
        while (!thread.Join(0))
        {
        }
        Console.WriteLine("SpinWait and polling: OK");
    }

    // A thread that collects in a loop lets the others run.
    private static void TestCollecting()
    {
        bool isSet = false;
        Thread thread = new Thread(() =>
        {
            for (int i = 0; i < 10; i++)
            {
                Thread.Yield();
            }
            Volatile.Write(ref isSet, true);
        });
        thread.Start();
        Stopwatch watch = Stopwatch.StartNew();
        int collections = 0;
        while (!Volatile.Read(ref isSet))
        {
            GC.Collect();
            collections++;
            Check(watch.ElapsedMilliseconds < 10000, $"The other thread did not run during {collections} collections");
        }
        thread.Join();
        Console.WriteLine($"Collecting in a loop: OK ({collections} collections in {watch.ElapsedMilliseconds} ms)");
    }

    private static void TestTimeouts()
    {
        Stopwatch watch = Stopwatch.StartNew();
        using SemaphoreSlim semaphore = new SemaphoreSlim(0);
        Check(!semaphore.Wait(30) && watch.ElapsedMilliseconds >= 25, $"SemaphoreSlim.Wait ended after {watch.ElapsedMilliseconds} ms");
        watch.Restart();
        using AutoResetEvent autoResetEvent = new AutoResetEvent(false);
        Check(!autoResetEvent.WaitOne(30) && watch.ElapsedMilliseconds >= 25, $"WaitOne ended after {watch.ElapsedMilliseconds} ms");
        Console.WriteLine("Time-outs: OK");
    }

    private static void TestThreadPool()
    {
        Task<int>[] tasks = Enumerable.Range(1, 100).Select(i => Task.Run(() =>
        {
            Thread.Sleep(i % 3);
            return i;
        })).ToArray();
        Check(tasks.Sum(task => task.Result) == 5050, "The results of the tasks are wrong");
        Console.WriteLine("Blocking work items of the thread pool: OK");

        // The timer has to fire while the thread pool always has a work item.
        using CancellationTokenSource source = new CancellationTokenSource(50);
        Task busy = Task.Run(async () =>
        {
            while (!source.IsCancellationRequested)
            {
                await Task.Yield();
            }
        });
        Check(busy.Wait(10000), "The timer did not fire");
        Console.WriteLine("Timers of a busy thread pool: OK");
    }

    // ICU, whose libraries are built for this mode. The threads use its caches at the same time.
    private static void TestGlobalization()
    {
        string? error = null;
        Thread[] threads = Enumerable.Range(0, 4).Select(id => new Thread(() =>
        {
            CultureInfo german = CultureInfo.GetCultureInfo("de-DE");
            CultureInfo.CurrentCulture = id % 2 == 0 ? german : CultureInfo.GetCultureInfo("fr-FR");
            for (int i = 0; i < 20; i++)
            {
                string expected = id % 2 == 0 ? "1.234,5 Donnerstag" : "1\u202F234,5 jeudi";
                string text = $"{1234.5:N1} {new DateTime(2026, 1, 1):dddd}";
                Thread.Sleep(0);
                if (text != expected)
                {
                    error = text;
                }
                if (string.Compare("\u00E4", "b", german, CompareOptions.None) >= 0 || "STRASSE".ToLower(german) != "strasse" ||
                    german.CompareInfo.IndexOf("Gr\u00FC\u00DFe", "gru", CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreCase) != 0)
                {
                    error = "The comparison is wrong";
                }
            }
        })).ToArray();
        Array.ForEach(threads, thread => thread.Start());
        Array.ForEach(threads, thread => thread.Join());
        Check(error is null, $"Globalization: {error}");
        Check("u\u0308".Normalize() == "\u00FC", "The normalization is wrong");
        Console.WriteLine("Cultures: OK");
    }

    private static void MeasureSwitch()
    {
        const int Count = 20000;
        using AutoResetEvent ping = new AutoResetEvent(false);
        using AutoResetEvent pong = new AutoResetEvent(false);
        Thread thread = new Thread(() =>
        {
            for (int i = 0; i < Count; i++)
            {
                ping.WaitOne();
                pong.Set();
            }
        });
        thread.Start();
        Stopwatch watch = Stopwatch.StartNew();
        for (int i = 0; i < Count; i++)
        {
            ping.Set();
            pong.WaitOne();
        }
        thread.Join();
        Console.WriteLine($"Switch to another thread and back: {watch.Elapsed.TotalMicroseconds / Count:F2} us");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    private sealed class Finalizable
    {
        ~Finalizable()
        {
            s_finalizerThread = Environment.CurrentManagedThreadId;
            s_finalized++;
        }
    }
}
