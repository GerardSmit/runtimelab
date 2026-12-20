// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace PspSmoke
{
    // Smoke tests of what the PSP port gets wrong when it is wrong: the 64-bit shifts of the Allegrex, the 64-bit
    // atomics that mask interrupts, threads that return while the GC runs, and the small GC window. A host calls
    // psp_smoke_run once its runtime is initialized and gets the number of tests that failed. See
    // docs/workflow/building/coreclr/nativeaot-llvm-psp.md.
    public static class Program
    {
        private static readonly (string Name, Func<string?> Test)[] s_tests =
        {
            ("FloatFormatting", FloatFormatting),
            ("Shifts", Shifts),
            ("Interlocked64", Interlocked64),
            ("ThreadsThenGC", ThreadsThenGC),
            ("GCInWindow", GCInWindow),
        };

        [UnmanagedCallersOnly(EntryPoint = "psp_smoke_run")]
        public static int Run() => RunAll();

        public static int RunAll()
        {
            int failures = 0;
            foreach ((string name, Func<string?> test) in s_tests)
            {
                string? failure;
                try
                {
                    failure = test();
                }
                catch (Exception e)
                {
                    failure = e.ToString();
                }

                Console.WriteLine(failure == null ? $"PASS {name}" : $"FAIL {name}: {failure}");
                if (failure != null)
                {
                    failures++;
                }
            }

            return failures;
        }

        public static int Main() => RunAll();

        private static string? Check(string actual, string expected, string what) =>
            actual == expected ? null : $"{what}: expected '{expected}', got '{actual}'";

        // The shortest round-trippable formatting of floating point numbers normalizes the mantissa with
        // x << LeadingZeroCount(x), a 64-bit shift that LLVM's MIPS backend folds to zero without the
        // ExpandI64Shifts plugin: 1.5f then prints as "0. ".
        private static string? FloatFormatting()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            (string Actual, string Expected, string What)[] cases =
            {
                (1.5f.ToString(c), "1.5", "float 1.5"),
                (0.1f.ToString(c), "0.1", "float 0.1"),
                (3.14159274f.ToString(c), "3.1415927", "float pi"),
                (float.MaxValue.ToString(c), "3.4028235E+38", "float.MaxValue"),
                (float.Epsilon.ToString(c), "1E-45", "float.Epsilon"),
                (1.5.ToString(c), "1.5", "double 1.5"),
                ((0.1 + 0.2).ToString(c), "0.30000000000000004", "double 0.1 + 0.2"),
                (double.MaxValue.ToString(c), "1.7976931348623157E+308", "double.MaxValue"),
                (((Half)1.5f).ToString(c), "1.5", "Half 1.5"),
                (((Half)0.1f).ToString(c), "0.1", "Half 0.1"),
                (1.25m.ToString(c), "1.25", "decimal 1.25"),
                (decimal.MaxValue.ToString(c), "79228162514264337593543950335", "decimal.MaxValue"),
                ((1234.5678m / 7m).ToString(c), "176.36682857142857142857142857", "decimal division"),
                (1.5f.ToString("F3", c), "1.500", "float F3"),
                (123456.789.ToString("E3", c), "1.235E+005", "double E3"),
            };

            foreach ((string actual, string expected, string what) in cases)
            {
                string? failure = Check(actual, expected, what);
                if (failure != null)
                {
                    return failure;
                }
            }

            if (float.Parse("2.5", c) != 2.5f || double.Parse("0.1", c) != 0.1 || decimal.Parse("1.25", c) != 1.25m)
            {
                return "parsing";
            }

            return null;
        }

        // 64-bit shifts and counts by an amount that is only known at run time, in both directions.
        private static string? Shifts()
        {
            ulong value = 0x0123456789ABCDEFUL;
            long negative = unchecked((long)0xF123456789ABCDEFUL);
            int[] amounts = { 0, 1, 31, 32, 33, 63, 64, 65 };

            foreach (int amount in amounts)
            {
                int masked = amount & 63;
                ulong expectedLeft = masked >= 32 ? (value & 0xFFFFFFFFUL) << 32 << (masked - 32) : value << masked;
                if (value << amount != expectedLeft)
                {
                    return $"{value:X} << {amount} gave {value << amount:X}";
                }

                ulong expectedRight = masked >= 32 ? (value >> 32) >> (masked - 32) : value >> masked;
                if (value >> amount != expectedRight)
                {
                    return $"{value:X} >> {amount} gave {value >> amount:X}";
                }

                long expectedArithmetic = masked >= 32 ? (negative >> 32) >> (masked - 32) : negative >> masked;
                if (negative >> amount != expectedArithmetic)
                {
                    return $"{negative:X} >> {amount} gave {negative >> amount:X}";
                }
            }

            // x << LeadingZeroCount(x) puts the highest set bit at bit 63, also when the upper half is zero.
            foreach (ulong x in new ulong[] { 1UL, 0x80UL, 0xFFFFUL, 0x80000000UL, 0xFFFFFFFFUL, 0x100000000UL, ulong.MaxValue })
            {
                ulong normalized = x << BitOperations.LeadingZeroCount(x);
                if (normalized >> 63 != 1)
                {
                    return $"{x:X} << LeadingZeroCount gave {normalized:X}";
                }
            }

            if (BitOperations.LeadingZeroCount(0UL) != 64 || BitOperations.TrailingZeroCount(0x100000000UL) != 32 ||
                BitOperations.PopCount(0xF0F0F0F0F0F0F0F0UL) != 32)
            {
                return "bit counts";
            }

            return null;
        }

        private static long s_counter;

        // The Allegrex has no 64-bit atomics, so the sysroot's libatomic masks interrupts. A second thread that
        // runs in between would show as a lost update.
        private static string? Interlocked64()
        {
            long value = 0x1_0000_0000L - 2;
            if (Interlocked.Increment(ref value) != 0x1_0000_0000L - 1 ||
                Interlocked.Increment(ref value) != 0x1_0000_0000L ||
                Interlocked.Decrement(ref value) != 0x1_0000_0000L - 1)
            {
                return "Increment or Decrement across 2^32";
            }

            if (Interlocked.Add(ref value, 0x2_0000_0001L) != 0x3_0000_0000L ||
                Interlocked.Exchange(ref value, -5L) != 0x3_0000_0000L ||
                Interlocked.CompareExchange(ref value, 7L, -5L) != -5L ||
                Interlocked.CompareExchange(ref value, 9L, -5L) != 7L ||
                Interlocked.Read(ref value) != 7L)
            {
                return "Add, Exchange, CompareExchange or Read";
            }

            const int Threads = 4;
            const int Iterations = 50_000;
            s_counter = 0;
            Thread[] threads = new Thread[Threads];
            for (int i = 0; i < Threads; i++)
            {
                threads[i] = new Thread(() =>
                {
                    for (int n = 0; n < Iterations; n++)
                    {
                        Interlocked.Add(ref s_counter, 0x1_0000_0001L);
                    }
                });
                threads[i].Start();
            }

            foreach (Thread thread in threads)
            {
                thread.Join();
            }

            long expected = (long)Threads * Iterations * 0x1_0000_0001L;
            return s_counter == expected ? null : $"lost updates: expected {expected}, got {s_counter}";
        }

        // The runtime is not told when a thread of the PSP exits, so it detaches the thread when its start routine
        // returns. If it did not, the GC would read the freed thread.
        private static string? ThreadsThenGC()
        {
            for (int round = 0; round < 3; round++)
            {
                Thread[] threads = new Thread[8];
                for (int i = 0; i < threads.Length; i++)
                {
                    threads[i] = new Thread(() =>
                    {
                        object[] garbage = new object[256];
                        for (int n = 0; n < garbage.Length; n++)
                        {
                            garbage[n] = new byte[128];
                        }
                    });
                    threads[i].Start();
                }

                foreach (Thread thread in threads)
                {
                    thread.Join();
                }

                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }

            return null;
        }

        // The GC heap is a window of 8 MB unless the host sizes it. Fill it more than once with garbage while a
        // smaller set stays alive, with a large object among it, then ask for more than the window has.
        private static string? GCInWindow()
        {
            int before = GC.CollectionCount(0);
            List<byte[]> live = new List<byte[]>();
            for (int i = 0; i < 16; i++)
            {
                live.Add(new byte[64 * 1024]);
            }

            byte[] large = new byte[1536 * 1024];
            large[0] = 1;
            large[^1] = 2;

            long allocated = 0;
            for (int i = 0; i < 2048; i++)
            {
                byte[] garbage = new byte[32 * 1024];
                garbage[0] = (byte)i;
                allocated += garbage.Length;
                live[i % live.Count] = garbage;
            }

            GC.Collect();
            if (GC.CollectionCount(0) - before < 2)
            {
                return $"{allocated} bytes of garbage caused only {GC.CollectionCount(0) - before} collections";
            }

            if (large[0] != 1 || large[^1] != 2)
            {
                return "a large object lost its content";
            }

            // On a development machine, which has more memory than that, the allocation may succeed.
            if (GC.GetGCMemoryInfo().TotalAvailableMemoryBytes < 256L * 1024 * 1024)
            {
                try
                {
                    byte[] tooBig = new byte[256 * 1024 * 1024];
                    GC.KeepAlive(tooBig);
                    return "an allocation of 256 MB succeeded";
                }
                catch (OutOfMemoryException)
                {
                }
            }

            // The heap still works after the failed allocation.
            byte[] after = new byte[1024];
            after[1023] = 3;
            GC.KeepAlive(live);
            return after[1023] == 3 ? null : "the heap broke after an OutOfMemoryException";
        }
    }
}
