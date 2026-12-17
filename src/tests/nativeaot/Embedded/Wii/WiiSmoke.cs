// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace WiiSmoke
{
    // Smoke tests of what the Wii port gets wrong when it is wrong: the byte order of the managed code, the data that
    // ILC swaps for a big-endian target, formatting, threads that start and return while the GC runs, the stack
    // bounds of threads, thread-locals, the 64-bit atomics that mask interrupts, and a resource. A host calls
    // wii_smoke_run once its runtime is initialized and gets the number of tests that failed. See
    // docs/workflow/building/coreclr/nativeaot-llvm-wii.md and the README next to this file.
    public static class Program
    {
        private static readonly (string Name, Func<string?> Test)[] s_tests =
        {
            ("IsBigEndian", IsBigEndian),
            ("ByteOrder", ByteOrder),
            ("StaticData", StaticData),
            ("Formatting", Formatting),
            ("Resource", Resource),
            ("ThreadsThenGC", ThreadsThenGC),
            ("StackBounds", StackBounds),
            ("ThreadLocals", ThreadLocals),
            ("Interlocked64", Interlocked64),
        };

        [UnmanagedCallersOnly(EntryPoint = "wii_smoke_run")]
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

        // The tests below that depend on the byte order expect the one of the machine they run on, so that the file
        // also builds and runs as a regular .NET program on a development machine. Only IsBigEndian insists on the
        // Wii's: it passes where the process is ARM, as reported by the shared ARM32 CoreLib build.
        private static bool s_big = !BitConverter.IsLittleEndian;

        private static string? Check<T>(T actual, T expected, string what) =>
            EqualityComparer<T>.Default.Equals(actual, expected) ? null : $"{what}: expected '{expected}', got '{actual}'";

        private static string? CheckBytes(byte[] actual, byte[] expected, string what) =>
            actual.AsSpan().SequenceEqual(expected) ? null : $"{what}: expected {Convert.ToHexString(expected)}, got {Convert.ToHexString(actual)}";

        private static string? IsBigEndian()
        {
            if (RuntimeInformation.ProcessArchitecture != Architecture.Arm)
            {
                return null;
            }

            return BitConverter.IsLittleEndian ? "BitConverter.IsLittleEndian is true: the managed libraries are little-endian" : null;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct Overlay
        {
            [FieldOffset(0)] public uint Value;
            [FieldOffset(0)] public byte First;
            [FieldOffset(3)] public byte Last;
        }

        // Reading and writing integers, floating point numbers and characters as bytes, through the APIs that
        // differ by byte order.
        private static string? ByteOrder()
        {
            byte[] bytes = { 1, 2, 3, 4, 5, 6, 7, 8 };
            string? failure =
                Check(BinaryPrimitives.ReadInt32BigEndian(bytes), 0x01020304, "ReadInt32BigEndian") ??
                Check(BinaryPrimitives.ReadInt32LittleEndian(bytes), 0x04030201, "ReadInt32LittleEndian") ??
                Check(BinaryPrimitives.ReadUInt16BigEndian(bytes), (ushort)0x0102, "ReadUInt16BigEndian") ??
                Check(BinaryPrimitives.ReadInt64BigEndian(bytes), 0x0102030405060708L, "ReadInt64BigEndian") ??
                Check(BinaryPrimitives.ReadInt64LittleEndian(bytes), 0x0807060504030201L, "ReadInt64LittleEndian") ??
                Check(BinaryPrimitives.ReverseEndianness(0x01020304), 0x04030201, "ReverseEndianness") ??
                Check(MemoryMarshal.Read<int>(bytes), s_big ? 0x01020304 : 0x04030201, "MemoryMarshal.Read<int>") ??
                Check(Unsafe.ReadUnaligned<ushort>(ref bytes[1]), (ushort)(s_big ? 0x0203 : 0x0302), "ReadUnaligned<ushort>") ??
                Check(BitConverter.ToInt32(bytes, 4), s_big ? 0x05060708 : 0x08070605, "BitConverter.ToInt32") ??
                Check(MemoryMarshal.Cast<byte, uint>(bytes)[1], s_big ? 0x05060708u : 0x08070605u, "MemoryMarshal.Cast");
            if (failure != null)
            {
                return failure;
            }

            byte[] written = new byte[8];
            BinaryPrimitives.WriteInt32BigEndian(written, 0x01020304);
            BinaryPrimitives.WriteInt32LittleEndian(written.AsSpan(4), 0x01020304);
            failure = CheckBytes(written, new byte[] { 1, 2, 3, 4, 4, 3, 2, 1 }, "BinaryPrimitives.Write");
            if (failure != null)
            {
                return failure;
            }

            byte[] one = BitConverter.GetBytes(1.0);
            byte[] oneFloat = BitConverter.GetBytes(1.0f);
            byte[] int32 = BitConverter.GetBytes(0x01020304);
            failure =
                CheckBytes(one, s_big ? new byte[] { 0x3F, 0xF0, 0, 0, 0, 0, 0, 0 } : new byte[] { 0, 0, 0, 0, 0, 0, 0xF0, 0x3F }, "GetBytes(1.0)") ??
                CheckBytes(oneFloat, s_big ? new byte[] { 0x3F, 0x80, 0, 0 } : new byte[] { 0, 0, 0x80, 0x3F }, "GetBytes(1.0f)") ??
                CheckBytes(int32, s_big ? new byte[] { 1, 2, 3, 4 } : new byte[] { 4, 3, 2, 1 }, "GetBytes(int)") ??
                Check(BitConverter.DoubleToInt64Bits(1.0), 0x3FF0000000000000L, "DoubleToInt64Bits") ??
                Check(BitConverter.SingleToInt32Bits(-2.0f), unchecked((int)0xC0000000), "SingleToInt32Bits") ??
                Check(BitConverter.ToDouble(one, 0), 1.0, "ToDouble") ??
                Check(BitConverter.HalfToUInt16Bits((Half)1.0f), (ushort)0x3C00, "HalfToUInt16Bits");
            if (failure != null)
            {
                return failure;
            }

            Overlay overlay = new Overlay { Value = 0x01020304 };
            failure = Check(overlay.First, (byte)(s_big ? 1 : 4), "overlay first byte") ??
                Check(overlay.Last, (byte)(s_big ? 4 : 1), "overlay last byte");
            if (failure != null)
            {
                return failure;
            }

            // The characters of a string are UTF-16 in native order; the encodings fix their own.
            failure =
                CheckBytes(MemoryMarshal.AsBytes("A".AsSpan()).ToArray(), s_big ? new byte[] { 0, 0x41 } : new byte[] { 0x41, 0 }, "AsBytes(string)") ??
                CheckBytes(Encoding.Unicode.GetBytes("A"), new byte[] { 0x41, 0 }, "Encoding.Unicode") ??
                CheckBytes(Encoding.BigEndianUnicode.GetBytes("A"), new byte[] { 0, 0x41 }, "Encoding.BigEndianUnicode") ??
                CheckBytes(Encoding.UTF8.GetBytes("é€"), new byte[] { 0xC3, 0xA9, 0xE2, 0x82, 0xAC }, "Encoding.UTF8") ??
                CheckBytes(Encoding.UTF32.GetBytes("\U0001F600"), new byte[] { 0x00, 0xF6, 0x01, 0x00 }, "Encoding.UTF32") ??
                Check(Encoding.UTF8.GetString(new byte[] { 0xC3, 0xA9, 0xE2, 0x82, 0xAC }), "é€", "UTF8.GetString") ??
                Check(Convert.ToBase64String(new byte[] { 1, 2, 3, 4, 5 }), "AQIDBAU=", "Base64") ??
                Check(Convert.ToHexString(BitConverter.GetBytes((ushort)0xABCD)), s_big ? "ABCD" : "CDAB", "GetBytes(ushort)");
            if (failure != null)
            {
                return failure;
            }

            // The fields of a Guid are stored little-endian in its byte array whatever the machine is.
            Guid guid = new Guid("00112233-4455-6677-8899-aabbccddeeff");
            failure = CheckBytes(guid.ToByteArray(), new byte[] { 0x33, 0x22, 0x11, 0x00, 0x55, 0x44, 0x77, 0x66, 0x88, 0x99, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF }, "Guid.ToByteArray") ??
                Check(new Guid(guid.ToByteArray()).ToString(), "00112233-4455-6677-8899-aabbccddeeff", "Guid round trip");
            if (failure != null)
            {
                return failure;
            }

            return Check(BitOperations.PopCount(0xF0F0F0F0u), 16, "PopCount") ??
                Check(BitOperations.LeadingZeroCount(0x00010000u), 15, "LeadingZeroCount") ??
                Check(BitOperations.RotateLeft(0x80000001u, 4), 0x00000018u, "RotateLeft");
        }

        private static readonly int[] s_ints = { 0x01020304, -2, int.MinValue, 0x7FFFFFFF };
        private static readonly ulong[] s_ulongs = { 0x0102030405060708UL, 1UL, ulong.MaxValue };
        private static readonly double[] s_doubles = { 1.0, -2.5, double.MaxValue, 1e-300 };
        private static readonly float[] s_floats = { 1.0f, -0.5f, 3.4028235E+38f };
        private static readonly ushort[] s_ushorts = { 0x0102, 0xFFFE };
        private static readonly char[] s_chars = { 'A', 'é', '€' };

        private static ReadOnlySpan<byte> Utf8Literal => "é€"u8;
        private static ReadOnlySpan<int> IntSpan => new int[] { 1, 0x01020304, -1 };
        private static ReadOnlySpan<long> LongSpan => new long[] { 0x0102030405060708L, -2 };
        private static ReadOnlySpan<double> DoubleSpan => new double[] { 1.5, -0.25 };

        // The array initializers and spans over constant data live in the image as data. A big-endian target has ILC
        // store it in the byte order of the machine, with a swapped copy per element size.
        private static string? StaticData()
        {
            string? failure =
                Check(s_ints[0], 0x01020304, "int[0]") ?? Check(s_ints[1], -2, "int[1]") ??
                Check(s_ints[2], int.MinValue, "int[2]") ?? Check(s_ints[3], 0x7FFFFFFF, "int[3]") ??
                Check(s_ulongs[0], 0x0102030405060708UL, "ulong[0]") ?? Check(s_ulongs[2], ulong.MaxValue, "ulong[2]") ??
                Check(s_doubles[1], -2.5, "double[1]") ?? Check(s_doubles[2], double.MaxValue, "double[2]") ??
                Check(s_doubles[3], 1e-300, "double[3]") ??
                Check(s_floats[1], -0.5f, "float[1]") ?? Check(s_floats[2], float.MaxValue, "float[2]") ??
                Check(s_ushorts[0], (ushort)0x0102, "ushort[0]") ?? Check(s_ushorts[1], (ushort)0xFFFE, "ushort[1]") ??
                Check(new string(s_chars), "Aé€", "char[]") ??
                Check(Encoding.UTF8.GetString(Utf8Literal), "é€", "u8 literal") ??
                Check(Utf8Literal.Length, 5, "u8 literal length") ??
                Check(IntSpan[1], 0x01020304, "int span") ?? Check(IntSpan[2], -1, "int span -1") ??
                Check(LongSpan[0], 0x0102030405060708L, "long span") ?? Check(LongSpan[1], -2L, "long span -2") ??
                Check(DoubleSpan[0], 1.5, "double span") ?? Check(DoubleSpan[1], -0.25, "double span -0.25") ??
                Check(MemoryMarshal.AsBytes(s_ints.AsSpan())[0], (byte)(s_big ? 1 : 4), "int[] as bytes") ??
                Check(MemoryMarshal.AsBytes(IntSpan)[7], (byte)(s_big ? 4 : 1), "int span as bytes");
            if (failure != null)
            {
                return failure;
            }

            // Bytes need no swap, and are the same everywhere.
            byte[] raw = { 0xDE, 0xAD, 0xBE, 0xEF };
            return Check(BinaryPrimitives.ReadUInt32BigEndian(raw), 0xDEADBEEFu, "byte[]");
        }

        private static string? Formatting()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            (string Actual, string Expected, string What)[] cases =
            {
                (1.5f.ToString(c), "1.5", "float 1.5"),
                (0.1f.ToString(c), "0.1", "float 0.1"),
                (3.14159274f.ToString(c), "3.1415927", "float pi"),
                (float.MaxValue.ToString(c), "3.4028235E+38", "float.MaxValue"),
                (1.5.ToString(c), "1.5", "double 1.5"),
                ((0.1 + 0.2).ToString(c), "0.30000000000000004", "double 0.1 + 0.2"),
                (double.MaxValue.ToString(c), "1.7976931348623157E+308", "double.MaxValue"),
                (Math.PI.ToString(c), "3.141592653589793", "Math.PI"),
                (Math.Sqrt(2).ToString("R", c), "1.4142135623730951", "Math.Sqrt(2)"),
                (1e21.ToString(c), "1E+21", "double 1e21"),
                (123456789.0.ToString(c), "123456789", "double 123456789"),
                (((Half)1.5f).ToString(c), "1.5", "Half 1.5"),
                (1.25m.ToString(c), "1.25", "decimal 1.25"),
                (1.10m.ToString(c), "1.10", "decimal 1.10"),
                (decimal.MaxValue.ToString(c), "79228162514264337593543950335", "decimal.MaxValue"),
                ((1234.5678m / 7m).ToString(c), "176.36682857142857142857142857", "decimal division"),
                (1234567.891.ToString("N2", c), "1,234,567.89", "double N2"),
                (123456.789.ToString("E3", c), "1.235E+005", "double E3"),
                ((-42).ToString("D5", c), "-00042", "int D5"),
                (255.ToString("X8", c), "000000FF", "int X8"),
                (0xDEADBEEFu.ToString("x", c), "deadbeef", "uint x"),
                (long.MinValue.ToString(c), "-9223372036854775808", "long.MinValue"),
                (ulong.MaxValue.ToString(c), "18446744073709551615", "ulong.MaxValue"),
                (new DateTime(2024, 2, 29, 13, 4, 5, DateTimeKind.Utc).ToString("O", c), "2024-02-29T13:04:05.0000000Z", "DateTime"),
                (new TimeSpan(1, 2, 3, 4, 5).ToString(), "1.02:03:04.0050000", "TimeSpan"),
                (string.Format(c, "{0,8:F2}|{1,-6}|", 3.14159, "ab"), "    3.14|ab    |", "composite format"),
                (BigInteger.Pow(10, 40).ToString(c), "1" + new string('0', 40), "BigInteger.Pow"),
                ((BigInteger.Parse("123456789012345678901234567890", c) * 3).ToString(c), "370370367037037036703703703670", "BigInteger multiply"),
                (new Int128(1, 2).ToString(c), "18446744073709551618", "Int128"),
            };

            foreach ((string actual, string expected, string what) in cases)
            {
                string? failure = Check(actual, expected, what);
                if (failure != null)
                {
                    return failure;
                }
            }

            if (float.Parse("2.5", c) != 2.5f || double.Parse("0.1", c) != 0.1 || decimal.Parse("1.25", c) != 1.25m ||
                int.Parse("-12345", c) != -12345 || long.Parse("9223372036854775807", c) != long.MaxValue ||
                double.Parse("1e-5", c) != 1e-5 || DateTime.Parse("2024-02-29T13:04:05Z", c, DateTimeStyles.AdjustToUniversal).Day != 29)
            {
                return "parsing";
            }

            return null;
        }

        // The application's own resource, compiled in with csc's -resource:WiiSmoke.txt (see the README).
        private static string? Resource()
        {
            using Stream? stream = typeof(Program).Assembly.GetManifestResourceStream("WiiSmoke.txt");
            if (stream == null)
            {
                return "the resource WiiSmoke.txt is not in the assembly: compile with -resource:WiiSmoke.txt,WiiSmoke.txt";
            }

            using StreamReader reader = new StreamReader(stream, Encoding.UTF8);
            return Check(reader.ReadToEnd().TrimEnd(), "Hello from the Wii é€", "resource text");
        }

        // Threads that start and return, then collections: a thread that returns must be detached, or the GC reads a
        // thread that is gone. libogc runs no thread-exit hooks, so the runtime detaches the threads it creates when
        // their start routine returns.
        private static string? ThreadsThenGC()
        {
            for (int round = 0; round < 3; round++)
            {
                int completed = 0;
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

                        Interlocked.Increment(ref completed);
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
                if (completed != threads.Length)
                {
                    return $"round {round}: {completed} of {threads.Length} threads completed";
                }
            }

            return null;
        }

        // The runtime knows the stack of the threads it creates from the size they asked for, and infers it for the
        // main thread: both must leave room for what managed code asks for.
        private static string? StackBounds()
        {
            string? failure = null;
            if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
            {
                return "the main thread has no sufficient stack";
            }

            foreach (int size in new[] { 0, 256 * 1024, 512 * 1024, 1000001 })
            {
                Thread thread = new Thread(() =>
                {
                    try
                    {
                        RuntimeHelpers.EnsureSufficientExecutionStack();
                        if (Recurse(200) != 200)
                        {
                            failure = "recursion";
                        }
                    }
                    catch (Exception e)
                    {
                        failure = e.ToString();
                    }
                }, size);
                thread.Start();
                thread.Join();
                if (failure != null)
                {
                    return $"stack size {size}: {failure}";
                }
            }

            return null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Recurse(int depth) => depth == 0 ? 0 : 1 + Recurse(depth - 1);

        [ThreadStatic]
        private static int t_value;

        [ThreadStatic]
        private static string? t_text;

        // Thread-locals are emulated on the Wii. Each thread has its own, and a new thread starts with the default.
        private static string? ThreadLocals()
        {
            t_value = 42;
            t_text = "main";
            string? failure = null;
            Thread[] threads = new Thread[4];
            for (int i = 0; i < threads.Length; i++)
            {
                int id = i;
                threads[i] = new Thread(() =>
                {
                    if (t_value != 0 || t_text != null)
                    {
                        failure = $"thread {id} did not start with the default";
                    }

                    t_value = id + 1;
                    t_text = "thread " + id;
                    Thread.Sleep(10);
                    if (t_value != id + 1 || t_text != "thread " + id)
                    {
                        failure = $"thread {id} lost its value";
                    }
                });
                threads[i].Start();
            }

            foreach (Thread thread in threads)
            {
                thread.Join();
            }

            return failure ?? Check(t_value, 42, "main thread-local") ?? Check(t_text, "main", "main thread-local text");
        }

        private static long s_counter;

        // Broadway has no 64-bit atomics, so the runtime masks interrupts. A second thread that runs in between would
        // show as a lost update.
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
                Interlocked.Read(ref value) != 7L ||
                Interlocked.And(ref value, 5L) != 7L ||
                Interlocked.Or(ref value, 0x10L) != 5L ||
                Interlocked.Read(ref value) != 0x15L)
            {
                return "Add, Exchange, CompareExchange, Read, And or Or";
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
    }
}
