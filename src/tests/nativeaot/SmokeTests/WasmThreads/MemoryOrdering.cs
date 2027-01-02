// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using WasmThreads;

// Memory ordering on a threaded WebAssembly build: transitions to cooperative mode, first-use races in
// the runtime, and volatile accesses the compiler has to order.
public static unsafe partial class Program
{
    private interface IValueSource<T>
    {
        T Get();
    }

    private struct IntSource : IValueSource<int>
    {
        public int Value;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public int Get() => Value;
    }

    private struct GenericSource<T> : IValueSource<T>
    {
        public T Value;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public T Get() => Value;
    }

    private static string DelegateMethodName(Delegate d) => DiagnosticMethodInfo.Create(d)?.Name ?? "<null>";

    // A delegate to a method of a boxed struct points at an unboxing stub, or, for shared generic code, at an
    // unboxing and instantiating stub. Finding the method behind the stub builds a lookup table on first use.
    // This must be the first test to look up a stub: two threads do their first lookups at the same time.
    private static bool UnboxingStubLookupsOnFirstUse()
    {
        Func<int> intGet = new IntSource { Value = 1 }.Get;
        Func<string> genericGet = new GenericSource<string> { Value = "a" }.Get;

        var names = new string[4];
        using var barrier = new Barrier(2);
        JoinAll(StartThreads(2, index =>
        {
            barrier.SignalAndWait();
            names[index * 2] = DelegateMethodName(intGet);
            names[index * 2 + 1] = DelegateMethodName(genericGet);
        }));

        string warmInt = DelegateMethodName(intGet);
        string warmGeneric = DelegateMethodName(genericGet);
        Console.WriteLine($"  Methods behind the stubs: {warmInt}, {warmGeneric}");
        return warmInt == "Get" && warmGeneric == "Get" &&
            names[0] == warmInt && names[2] == warmInt && names[1] == warmGeneric && names[3] == warmGeneric;
    }

    [DllImport("libc")]
    private static extern int pthread_create(nint* thread, void* attr, delegate* unmanaged<void*, void*> start, void* arg);

    [DllImport("libc")]
    private static extern int pthread_join(nint thread, void** result);

    private static int s_nativeThreadFailures;

    // Runs on a thread the runtime has not seen: the call attaches it.
    [UnmanagedCallersOnly]
    private static void* NativeThreadBody(void* arg)
    {
        if (!AllocateAndCheckWhileQueryingTheGC((int)arg))
        {
            Interlocked.Increment(ref s_nativeThreadFailures);
        }
        return null;
    }

    // "GC.GetTotalMemory" enters cooperative mode from preemptive mode, like the other GC helpers.
    private static bool AllocateAndCheckWhileQueryingTheGC(int seed)
    {
        Node head = null;
        for (int i = 0; i < 100; i++)
        {
            head = new Node { Next = head, Value = seed + i, Payload = new byte[8 + (i % 16)] };
            if ((i % 10) == 0)
            {
                GC.GetTotalMemory(false);
            }
        }

        int expected = 99;
        for (Node node = head; node != null; node = node.Next, expected--)
        {
            if (node.Value != seed + expected || node.Payload.Length != 8 + (expected % 16))
            {
                return false;
            }
        }
        return expected == -1;
    }

    // Threads enter cooperative mode while another thread compacts the heap. A thread that ran managed code while
    // the GC believed it stopped would see objects moved under it, or its references left stale.
    private static bool EnterCooperativeModeWhileCompacting()
    {
        bool stop = false;
        int failures = 0;
        var collector = new Thread(() =>
        {
            Node kept = null;
            for (int i = 0; i < 1000; i++)
            {
                kept = new Node { Next = kept, Value = i };
                // Garbage between the kept nodes gives the compaction something to do.
                _ = new byte[32];
            }

            for (int collections = 1; !Volatile.Read(ref stop); collections++)
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

                // The GC holds the lock of the thread list and its own lock for nearly all of this loop. These locks are
                // not fair, so a thread that needs one to start, end or query the GC can miss the short gaps between the
                // collections for seconds. The pause lets the waiting threads continue.
                if ((collections % 100) == 0)
                {
                    Thread.Sleep(1);
                }

                int expected = 999;
                for (Node node = kept; node != null; node = node.Next, expected--)
                {
                    if (node.Value != expected)
                    {
                        Interlocked.Increment(ref failures);
                        break;
                    }
                }
            }
        });
        collector.Start();

        // On the browser, a thread which ended only gives its worker back once the main thread returns to its
        // event loop, so it cannot start many threads.
        int rounds = OperatingSystem.IsBrowser() ? 1 : 200;
        for (int round = 0; round < rounds; round++)
        {
            JoinAll(StartThreads(2, index =>
            {
                if (!AllocateAndCheckWhileQueryingTheGC(round * 10 + index))
                {
                    Interlocked.Increment(ref failures);
                }
            }));

            if (OperatingSystem.IsWasi())
            {
                nint thread1, thread2;
                if (pthread_create(&thread1, null, &NativeThreadBody, (void*)(round * 10 + 5)) != 0 ||
                    pthread_create(&thread2, null, &NativeThreadBody, (void*)(round * 10 + 6)) != 0)
                {
                    Console.WriteLine("  pthread_create failed");
                    failures++;
                    break;
                }
                pthread_join(thread1, null);
                pthread_join(thread2, null);
            }
        }

        Volatile.Write(ref stop, true);
        collector.Join();
        return failures == 0 && s_nativeThreadFailures == 0;
    }

    // Two threads each write their own value, execute a barrier and read the value of the other one. At least one of them
    // must see what the other one wrote. Without the barrier, x64 can execute the load before the store as well, so
    // unlike the other tests of ordering, this one also fails there when an optimizer removes the fences of the module.
    private static bool MemoryBarrierOrdersStoreAndLoad()
    {
        // TODO-LLVM: "test-native.ps1 -Arch armv6" runs this in QEMU, which does nothing for the memory barrier of ARMv6 (a
        // CP15 write), so the host reorders the accesses; remove once QEMU emulates it. See issue #900.
        if (Environment.GetEnvironmentVariable("NAOT_LLVM_TEST_QEMU_ARMV6") == "1")
        {
            Console.WriteLine("  Skipped in QEMU, which has no ARMv6 memory barrier");
            return true;
        }

        const int MaxRounds = 300_000;
        const int MaxMilliseconds = 1000; // Rounds are slow when there are more threads than processors.
        const int Stride = 64; // Each value has a cache line of its own.
        int[] values = new int[4 * Stride];
        int[] seen = new int[4 * Stride];
        int[] arrived = new int[4 * Stride];
        int[] finished = new int[4 * Stride];
        int failures = 0;
        int rounds = 0;
        bool stop = false;
        long start = Stopwatch.GetTimestamp();

        void Body(int mine, int other)
        {
            for (int i = 1; !Volatile.Read(ref stop); i++)
            {
                Volatile.Write(ref arrived[mine], i);
                while (Volatile.Read(ref arrived[other]) < i)
                {
                }
                // Vary the time between the two threads.
                for (int delay = (mine == Stride) ? (i & 63) : 32; delay > 0; delay--)
                {
                    Volatile.Read(ref arrived[mine]);
                }

                values[mine] = i;
                Interlocked.MemoryBarrier();
                seen[mine] = values[other];

                if (mine != Stride)
                {
                    // The other thread checks the round, and decides whether there is a next one.
                    Volatile.Write(ref finished[mine], i);
                    while (Volatile.Read(ref finished[other]) < i)
                    {
                    }
                    continue;
                }

                while (Volatile.Read(ref finished[other]) < i)
                {
                }
                if (seen[mine] < i && seen[other] < i)
                {
                    failures++;
                }
                rounds = i;
                if (i == MaxRounds || Stopwatch.GetElapsedTime(start).TotalMilliseconds > MaxMilliseconds)
                {
                    Volatile.Write(ref stop, true);
                }
                Volatile.Write(ref finished[mine], i);
            }
        }

        var thread = new Thread(() => Body(2 * Stride, Stride));
        thread.Start();
        Body(Stride, 2 * Stride);
        thread.Join();
        if (failures != 0)
        {
            Console.WriteLine($"  {failures} of {rounds} rounds: neither thread saw the store of the other one");
        }
        return failures == 0;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct PackedVolatile
    {
        public volatile int Value;
        public long Wide;
        public byte Pad;
    }

    private static PackedVolatile[] s_packed = new PackedVolatile[16];
    private static long s_packedPayload;

    // The elements of a "Pack=1" array are 13 bytes apart, so most of them are misaligned. Volatile accesses
    // there cannot be atomic (WASM atomics trap on misaligned addresses) but must still be ordered.
    private static bool VolatileFieldsOfPackedStructs()
    {
        PackedVolatile[] array = s_packed;
        for (int i = 0; i < array.Length; i++)
        {
            array[i].Value = i * 3 + 1;
            VolatileWide.Store(ref array[i].Wide, i * 5L + 2);
        }
        for (int i = 0; i < array.Length; i++)
        {
            ref PackedVolatile element = ref array[i];
            if (element.Value != i * 3 + 1 || VolatileWide.Load(ref element.Wide) != i * 5L + 2)
            {
                return false;
            }
        }

        // A constant index gives a misaligned constant offset instead of an address of unknown alignment.
        array[1].Value = 11;
        if (array[1].Value != 11 || VolatileWide.Load(ref array[3].Wide) != 17)
        {
            return false;
        }

        // Publish a payload through the volatile field of a misaligned element.
        const int Rounds = 10_000;
        int index = 1;
        bool ok = true;
        array[index].Value = 0;
        var producer = new Thread(() =>
        {
            for (int i = 1; i <= Rounds; i++)
            {
                while (array[index].Value != 0)
                {
                }
                s_packedPayload = i;
                array[index].Value = i;
            }
        });
        producer.Start();
        for (int i = 1; i <= Rounds; i++)
        {
            while (array[index].Value != i)
            {
            }
            if (s_packedPayload != i)
            {
                ok = false;
            }
            array[index].Value = 0;
        }
        producer.Join();
        return ok;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct PackedLocal
    {
        public byte Tag;
        public volatile int Value;
    }

    // The volatile field of a "Pack=1" local is at a misaligned offset from the address of the local. The offset
    // is part of the local's address node, so it must still make the accesses plain and fenced instead of atomic.
    private static bool VolatileFieldOfPackedLocal()
    {
        PackedLocal local = new PackedLocal { Tag = 1 };
        local.Value = 5;
        AddToPackedLocal(ref local);
        return local.Tag == 1 && local.Value == 47;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AddToPackedLocal(ref PackedLocal local) => local.Value += 42;

    private static bool CheckBytes(byte* bytes, int start, int end, Func<int, byte> expected)
    {
        for (int i = start; i < end; i++)
        {
            if (bytes[i] != expected(i))
            {
                return false;
            }
        }
        return true;
    }

    // Volatile block copies and initializations, of a constant and a dynamic size.
    private static bool VolatileBlockOperations()
    {
        const int Size = 24;
        byte* src = stackalloc byte[Size + 8];
        byte* dst = stackalloc byte[Size + 8];
        for (int i = 0; i < Size + 8; i++)
        {
            src[i] = (byte)(i + 1);
        }

        new Span<byte>(dst, Size + 8).Fill(0xEE);
        VolatileBlocks.CopyConstant(dst, src);
        if (!CheckBytes(dst, 0, Size, i => (byte)(i + 1)) || !CheckBytes(dst, Size, Size + 8, _ => 0xEE))
        {
            return false;
        }

        VolatileBlocks.InitConstant(dst, 0x5A);
        if (!CheckBytes(dst, 0, Size, _ => 0x5A) || !CheckBytes(dst, Size, Size + 8, _ => 0xEE))
        {
            return false;
        }

        new Span<byte>(dst, Size + 8).Fill(0xEE);
        VolatileBlocks.CopyDynamic(dst, src, Size);
        if (!CheckBytes(dst, 0, Size, i => (byte)(i + 1)) || !CheckBytes(dst, Size, Size + 8, _ => 0xEE))
        {
            return false;
        }

        VolatileBlocks.InitDynamic(dst, 0x5A, Size);
        if (!CheckBytes(dst, 0, Size, _ => 0x5A) || !CheckBytes(dst, Size, Size + 8, _ => 0xEE))
        {
            return false;
        }

        var blocks = new Block24[2];
        blocks[1] = new Block24 { A = 1, B = 2, C = 3 };
        VolatileBlocks.CopyObject(ref blocks[0], ref blocks[1]);
        if (blocks[0].A != 1 || blocks[0].B != 2 || blocks[0].C != 3)
        {
            return false;
        }

        var refBlocks = new RefBlock24[2];
        refBlocks[1] = new RefBlock24 { A = "a", B = 2, C = "c", D = 4 };
        VolatileBlocks.CopyRefObject(ref refBlocks[0], ref refBlocks[1]);
        GC.Collect();
        return (string)refBlocks[0].A == "a" && refBlocks[0].B == 2 && (string)refBlocks[0].C == "c" &&
            refBlocks[0].D == 4;
    }
}
