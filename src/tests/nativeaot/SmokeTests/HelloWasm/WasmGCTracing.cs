// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

internal static class WasmGCTracing
{
    private const int Count = 257;
    private const int Width = 8192;

    private sealed class Node
    {
        public readonly int Value;
        public Node Next;

        public Node(int value)
        {
            Value = value;
            Next = this;
        }
    }

    // Both references in every element must be traced, across a non-reference field.
    private struct Entry
    {
        public Node Head;
        public int Stamp;
        public byte[] Bytes;
    }

    private static int CycleLength(int index) => index == 0 ? 4096 : 2 + index % 7;
    private static int BufferLength(int id) => 17 + (id * 7919) % 8192;
    private static byte Pattern(int id) => (byte)(1 + id % 251);

    private static byte[] NewBuffer(int id)
    {
        var buffer = new byte[BufferLength(id)];
        if (buffer.AsSpan().IndexOfAnyExcept((byte)0) >= 0)
            throw new Exception($"Buffer {id} contained stale data.");
        buffer.AsSpan().Fill(Pattern(id));
        return buffer;
    }

    // Return before collecting so that only the handle needs to root the graph.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static GCHandle CreateRoot() => GCHandle.Alloc(new Entry[Count]);

    // The dependent handle is the only path to this array. Its live key must
    // keep the entire graph alive across multiple blocks of tracing work.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ConditionalWeakTable<object, Node[]> CreateTable(object key)
    {
        var table = new ConditionalWeakTable<object, Node[]>();
        var nodes = new Node[Width];
        for (int i = 0; i < nodes.Length; i++)
            nodes[i] = new Node(i) { Next = new Node(~i) };
        table.Add(key, nodes);
        return table;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void VerifyTable(ConditionalWeakTable<object, Node[]> table, object key)
    {
        if (!table.TryGetValue(key, out var nodes) || nodes.Length != Width)
            throw new Exception("Lost the dependent value of a live key.");
        for (int i = 0; i < nodes.Length; i++)
        {
            if (nodes[i].Value != i || nodes[i].Next.Value != ~i)
                throw new Exception($"Lost a descendant at index {i} of the dependent array.");
        }
    }

    // Even slots get new cycles and buffers. Odd slots retain the originals.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Update(GCHandle handle, int round)
    {
        var entries = (Entry[])handle.Target!;
        for (int i = 0; i < Count; i += round == 0 ? 1 : 2)
        {
            int id = round * Count + i;
            var head = new Node(id);
            Node tail = head;
            for (int j = 1; j < CycleLength(i); j++)
            {
                tail.Next = new Node(id + j);
                tail = tail.Next;
            }
            tail.Next = head;
            entries[i] = new Entry { Head = head, Stamp = id, Bytes = NewBuffer(id) };
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Verify(GCHandle handle, int round)
    {
        var entries = (Entry[])handle.Target!;
        for (int i = 0; i < Count; i++)
        {
            int id = (i % 2 == 0 ? round : 0) * Count + i;
            Entry entry = entries[i];
            if (entry.Stamp != id || entry.Bytes.Length != BufferLength(id) ||
                entry.Bytes.AsSpan().IndexOfAnyExcept(Pattern(id)) >= 0)
                throw new Exception($"Entry {i} was corrupted in round {round}.");

            Node node = entry.Head;
            for (int j = 0; j < CycleLength(i); j++)
            {
                if (node.Value != id + j)
                    throw new Exception($"Unexpected node {j} in cycle {i} in round {round}.");
                node = node.Next;
            }
            if (node != entry.Head)
                throw new Exception($"Cycle {i} did not close in round {round}.");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Span<byte> CreateInteriorRoot()
    {
        // Keep only an interior byref into a pinned object, well beyond its first page.
        Span<byte> interior = GC.AllocateArray<byte>(128 * 1024, pinned: true).AsSpan(98317, 257);
        interior.Fill(0xAB);
        return interior;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ref byte CreateTailRoot(int length, out WeakReference<byte[]> probe)
    {
        var buffer = GC.AllocateArray<byte>(length, pinned: true);
        buffer[^1] = 0x7B;
        probe = new WeakReference<byte[]>(buffer);
        return ref buffer[^1];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TestTailRoots()
    {
        // A dedicated block's last byte can share a directory interval
        // with the next allocation. Keep only the interior byref live.
        for (int i = 0; i < 8; ++i)
        {
            ref byte tail = ref CreateTailRoot(65536 + i * 4093, out var probe);
            var neighbor = new byte[65536];
            GC.Collect();
            if (!probe.TryGetTarget(out var owner) || !Unsafe.AreSame(ref owner[^1], ref tail) || tail != 0x7B)
                throw new Exception($"Lost a tail root in round {i}.");
            GC.KeepAlive(neighbor);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreYoungObjects(Node[] scalar, Node[] bulk, Entry[] structs)
    {
        scalar[0] = new Node(101);
        Array.Copy(new[] { new Node(202), new Node(303) }, 0, bulk, 4096, 2);
        structs[7919] = new Entry { Head = new Node(404), Bytes = new byte[] { 99 } };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TestRememberedReferences(int length, bool automatic)
    {
        // Separate blocks ensure a scalar write cannot mask a missing bulk barrier.
        var scalar = new Node[length];
        var bulk = new Node[length];
        var structs = new Entry[9000];
        GC.Collect();
        GC.Collect();
        StoreYoungObjects(scalar, bulk, structs);
        if (automatic)
        {
            // Write the references only once. The old cards must remain dirty
            // while their targets survive repeated nursery collections.
            int before = GC.CollectionCount(0) - GC.CollectionCount(1);
            for (int i = 0; i < 24576; ++i)
            {
                var bytes = new byte[4096];
                if (bytes.AsSpan().IndexOfAnyExcept((byte)0) >= 0)
                    throw new Exception($"Stale bytes after allocation context refill {i}.");
                bytes.AsSpan().Fill(0x5A);
            }
            // A configured Workstation budget may exceed the entire loop.
            if (GC.GetConfigurationVariables().TryGetValue("WasmMarkSweep", out var enabled) &&
                enabled is true && GC.CollectionCount(0) - GC.CollectionCount(1) - before < 2)
                throw new Exception("Expected repeated automatic nursery collections.");
        }
        else
        {
            GC.Collect(0);
        }
        // Encourage reuse of any incorrectly reclaimed space before verification.
        for (int i = 0; i < 8192; ++i)
            GC.KeepAlive(new Node(-1));
        GC.Collect(1);
        GC.Collect(0);
        if (scalar[0].Value != 101 || bulk[4096].Value != 202 || bulk[4097].Value != 303)
            throw new Exception("Lost an old-to-young reference after a scalar or bulk write.");
        if (structs[7919].Head.Value != 404 || structs[7919].Bytes[0] != 99)
            throw new Exception("Lost a reference on a dirty card inside a struct array.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TestDenseBlocks()
    {
        // Keep several packed blocks unchanged through promotion and repeated Gen2 sweeps.
        const int Length = 32768;
        var head = new Node(0);
        Node node = head;
        for (int i = 1; i < Length; i++)
        {
            node.Next = new Node(i);
            node = node.Next;
        }
        node.Next = head;
        for (int i = 0; i < 4; i++)
            GC.Collect();

        // Remove alternate nodes, then release a contiguous run large enough for refills.
        node = head;
        for (int i = 0; i < Length; i += 2)
        {
            if (node.Value != i || node.Next.Value != i + 1)
                throw new Exception($"Corrupt dense cycle at {i}.");
            node.Next = node.Next.Next;
            node = node.Next;
        }
        if (node != head)
            throw new Exception("Dense cycle did not close.");
        GC.Collect();
        for (int i = 2; i < Length / 2; i += 2)
            node = node.Next;
        node.Next = head;
        GC.Collect();

        // Refill with distinct objects, keeping the surviving links in order.
        node = head;
        for (int i = 0; i < Length / 2; i += 2)
        {
            node.Next = new Node(~i) { Next = node.Next };
            node = node.Next.Next;
        }
        GC.Collect();
        node = head;
        for (int i = 0; i < Length / 2; i += 2)
        {
            if (node.Value != i || node.Next.Value != ~i)
                throw new Exception($"Corrupt reused cycle at {i}.");
            node = node.Next.Next;
        }
        if (node != head)
            throw new Exception("Reused cycle did not close.");
    }

    private sealed class Link
    {
        public Link Next = null!;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TestExactFits(bool selected, int payload, bool pinned)
    {
        // Fill a MiB with equal-sized objects. After removing every other
        // one, a replacement fits exactly, with no trailing free header.
        int count = 1024 * 1024 / (payload + 12);
        var roots = new byte[count][];
        var hashes = new int[count / 2];
        for (int i = 0; i < count; ++i)
        {
            byte[] data = pinned ? GC.AllocateArray<byte>(payload, pinned: true) : new byte[payload];
            data.AsSpan().Fill(Pattern(i));
            roots[i] = data;
            if ((i & 1) == 0)
                hashes[i / 2] = RuntimeHelpers.GetHashCode(data);
        }
        GC.Collect();
        GC.Collect();
        long before = GC.GetGCMemoryInfo().TotalCommittedBytes;
        for (int i = 1; i < count; i += 2)
            roots[i] = null!;
        GC.Collect();
        long total = GC.GetTotalAllocatedBytes(precise: true);
        long thread = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 1; i < count; i += 2)
        {
            byte[] data = pinned ? GC.AllocateArray<byte>(payload, pinned: true) : new byte[payload];
            if (data.AsSpan().IndexOfAnyExcept((byte)0) >= 0)
                throw new Exception($"Stale bytes in slot {i}.");
            data.AsSpan().Fill(Pattern(i));
            roots[i] = data;
        }
        // Ordinary wasm32 arrays have a 12-byte header and need no extra
        // alignment padding. Reusing an entire free slot charges it once.
        if (selected && !pinned)
        {
            long expected = (count / 2) * (payload + 12);
            if (GC.GetAllocatedBytesForCurrentThread() - thread != expected ||
                GC.GetTotalAllocatedBytes(precise: true) - total != expected)
                throw new Exception($"Incorrect allocation count after reusing {payload}-byte slots.");
        }
        GC.Collect(0);
        GC.Collect();
        // Allow two blocks for alignment, runtime allocations and conservative roots.
        if (selected && GC.GetGCMemoryInfo().TotalCommittedBytes > before + 2 * 65536)
            throw new Exception($"Failed to reuse {payload}-byte slots.");
        for (int i = 0; i < count; ++i)
        {
            if (roots[i].Length != payload || roots[i].AsSpan().IndexOfAnyExcept(Pattern(i)) >= 0 ||
                ((i & 1) == 0 && RuntimeHelpers.GetHashCode(roots[i]) != hashes[i / 2]))
                throw new Exception($"Corrupt neighbor after slot reuse at {i}.");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TestNearFits()
    {
        // A 128-byte request shares a bin with 132- and 136-byte slots,
        // but neither leaves room for a free header. Keep both neighbors live.
        var roots = new byte[8192][];
        for (int i = 0; i < roots.Length; i++)
        {
            roots[i] = new byte[120 + (i & 2) * 2];
            roots[i].AsSpan().Fill(Pattern(i));
        }
        GC.Collect();
        for (int i = 1; i < roots.Length; i += 2)
            roots[i] = null!;
        GC.Collect();
        for (int i = 1; i < roots.Length; i += 2)
            roots[i] = new byte[116];
        GC.Collect(0);
        GC.Collect();
        for (int i = 0; i < roots.Length; i++)
        {
            bool kept = (i & 1) == 0;
            if (roots[i].Length != (kept ? 120 + (i & 2) * 2 : 116) ||
                roots[i].AsSpan().IndexOfAnyExcept(kept ? Pattern(i) : (byte)0) >= 0)
                throw new Exception($"Invalid neighboring allocation at {i}.");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Node[][] CreateBranches() =>
        new[] { new[] { new Node(1), new Node(2) }, new[] { new Node(3), new Node(4) } };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TestPendingBits()
    {
        // Popping the last pending array can enqueue the same block again.
        Node[][] branches = CreateBranches();
        GC.Collect();
        for (int i = 0; i < 4; i++)
        {
            Node node = branches[i / 2][i % 2];
            if (node.Value != i + 1 || node.Next != node)
                throw new Exception($"Lost a branch at {i}.");
        }

        // A minimum-size object takes three words on wasm32. A fan-out
        // with a nine-word stride puts pending marks at every bit offset,
        // including pairs that cross a word or a summary boundary.
        var roots = new Link[8192];
        for (int i = 0; i < roots.Length; i++)
        {
            var link = new Link();
            link.Next = new Link { Next = new Link { Next = link } };
            roots[i] = link;
        }
        for (int round = 0; round < 4; round++)
        {
            GC.Collect();
            for (int i = 0; i < roots.Length; i++)
                GC.KeepAlive(new Link());
            for (int i = 0; i < roots.Length; i++)
            {
                Link link = roots[i];
                if (link.Next == link || link.Next.Next.Next != link)
                    throw new Exception($"Lost a pending link at {i} in round {round}.");
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<Node>[] FillRuns(Node[] row)
    {
        Array.Fill(row, new Node(-1));
        // Stagger distinct references across all lanes, including the end
        // of a series. A mismatch in any lane must stop the run there.
        for (int i = 0; i < row.Length; i += 257)
            row[i] = new Node(i);
        row[^1] = new Node(row.Length - 1);
        var probes = new WeakReference<Node>[(row.Length - 1) / 257 + 3];
        for (int i = 0; i < row.Length; i += 257)
            probes[i / 257] = new WeakReference<Node>(row[i]);
        probes[^2] = new WeakReference<Node>(row[1]);
        probes[^1] = new WeakReference<Node>(row[^1]);
        return probes;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<Node>[] FillRunEnds(Node[] row)
    {
        var probes = new WeakReference<Node>[32];
        int slot = 0;
        for (int lane = 0; lane < 16; ++lane)
        {
            // After the inline pair and a full group, the first non-null
            // slot can be in any lane. A second mismatch must not hide it.
            slot += 2 + 16 + lane;
            for (int j = 0; j < 2; ++j)
            {
                int id = lane * 2 + j;
                row[slot] = new Node(id);
                probes[id] = new WeakReference<Node>(row[slot++]);
            }
        }
        return probes;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TestReferenceRuns()
    {
        var runs = new Node[512];
        var ends = FillRunEnds(runs);
        GC.Collect();
        for (int i = 0; i < ends.Length; ++i)
        {
            if (!ends[i].TryGetTarget(out var node) || node.Value != i || node.Next != node)
                throw new Exception($"Lost a run end at probe {i}.");
        }
        GC.KeepAlive(runs);

        for (int tail = 0; tail < 4; ++tail)
        {
            var row = new Node[32768 + tail];
            GC.Collect();
            GC.Collect();
            var probes = FillRuns(row);
            GC.Collect(0);
            GC.Collect();
            // Reclaimed objects can still look valid until their bytes are reused.
            for (int i = 0; i < probes.Length; i++)
            {
                if (!probes[i].TryGetTarget(out _))
                    throw new Exception($"Lost reference probe {i} for length {row.Length}.");
            }
            for (int i = 0; i < row.Length; i++)
            {
                int expected = i % 257 == 0 || i == row.Length - 1 ? i : -1;
                if (row[i].Value != expected || row[i].Next != row[i])
                    throw new Exception($"Lost a reference at {i} of {row.Length}.");
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TestScatteredReferences()
    {
        // An odd stride permutes this power-of-two array. Adjacent slots
        // alternate between blocks, including frozen and dedicated targets.
        const int Length = 65536;
        const string Literal = "frozen";
        static int Slot(int i) => (i * 7919) & (Length - 1);
        var roots = new object?[Length];
        var probes = new WeakReference<Node>[Length / 256];
        GC.Collect();
        GC.Collect();
        for (int i = 0; i < roots.Length; i++)
        {
            roots[Slot(i)] = (i & 1023) switch
            {
                0 => new byte[32769 + (i >> 10)],
                1 => Literal,
                2 => null,
                _ => new Node(i)
            };
            if ((i & 255) == 255)
                probes[i / 256] = new WeakReference<Node>((Node)roots[Slot(i)]!);
        }
        GC.Collect(0);
        GC.Collect();
        for (int i = 0; i < probes.Length; i++)
        {
            if (!probes[i].TryGetTarget(out var node) || node != roots[Slot(i * 256 + 255)])
                throw new Exception($"Lost a scattered target at probe {i}.");
        }
        for (int i = 0; i < roots.Length; i++)
        {
            object? target = roots[Slot(i)];
            bool valid = (i & 1023) switch
            {
                0 => target is byte[] data && data.Length == 32769 + (i >> 10),
                1 => ReferenceEquals(target, Literal),
                2 => target is null,
                _ => target is Node node && node.Value == i && node.Next == node
            };
            if (!valid)
                throw new Exception($"Corrupt scattered reference at {Slot(i)}.");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TestArrayLengths()
    {
        // Cross the allocation helper's fast-path length limit for both
        // ordinary and aligned arrays. The slow path must use the same layout.
        for (int length = 65535; length <= 65537; length++)
        {
            var bytes = new byte[length];
            var values = new long[length];
            bytes[length - 1] = 123;
            values[length - 1] = long.MaxValue;
            GC.Collect();
            if (bytes.Length != length || values.Length != length || bytes[^1] != 123 || values[^1] != long.MaxValue)
                throw new Exception($"Lost an array near the fast-path limit at {length}.");
        }

        // Exercise both shared and dedicated blocks on either side of the
        // large object threshold, including each array's last slot.
        foreach (int kib in new[] { 30, 32, 85 })
        {
            int length = kib * 1024 / IntPtr.Size + 1;
            var nodes = new Node[length];
            for (int i = 0; i < nodes.Length; i++)
                nodes[i] = new Node(i);
            for (int round = 0; round < 4; round++)
            {
                GC.Collect();
                if (nodes.Length != length)
                    throw new Exception($"Incorrect array length for {kib} KiB.");
                for (int i = 0; i < length; i++)
                {
                    if (nodes[i].Value != i || nodes[i].Next != nodes[i])
                        throw new Exception($"Lost child {i} in {kib} KiB array.");
                }
            }
        }

        // Alternate variable-sized strings with 64-bit arrays across many refills.
        var strings = new string[512];
        var arrays = new long[strings.Length][];
        for (int i = 0; i < strings.Length; i++)
        {
            strings[i] = new string((char)(i + 1), i);
            arrays[i] = new long[i + 1];
            arrays[i][i] = long.MaxValue - i;
        }
        GCHandle pin = GCHandle.Alloc(arrays[271], GCHandleType.Pinned);
        try
        {
            IntPtr address = pin.AddrOfPinnedObject();
            if ((address.ToInt64() & 7) != 0)
                throw new Exception("Int64 array data was not aligned to 8 bytes.");
            GC.Collect();
            if (pin.AddrOfPinnedObject() != address)
                throw new Exception("Pinned array moved during collection.");
        }
        finally
        {
            pin.Free();
        }
        GC.Collect();
        for (int i = 0; i < strings.Length; i++)
        {
            if (strings[i].Length != i || strings[i].AsSpan().IndexOfAnyExcept((char)(i + 1)) >= 0 ||
                arrays[i].Length != i + 1 || arrays[i][i] != long.MaxValue - i)
                throw new Exception($"Corrupt string or aligned array at {i}.");
        }
    }

    private static int Main()
    {
        // A threaded runtime has to decline the opt-in and still trace the same graph.
        bool selected = GC.GetConfigurationVariables().TryGetValue("WasmMarkSweep", out var enabled) && enabled is true;
#if WASM_THREADS
        if (selected)
            throw new Exception("The single-threaded collector was selected on a threaded runtime.");
#else
        bool expectMarkSweep = Environment.GetEnvironmentVariable("DOTNET_GCWasmMarkSweep") != "0";
        foreach (string setting in Environment.GetEnvironmentVariables().Keys)
        {
            if (setting is "DOTNET_GCSegmentSize" or "DOTNET_GCgen0size" or "DOTNET_GCGen0MaxBudget" or "DOTNET_GCStress" ||
                setting.StartsWith("DOTNET_GCHeapHardLimit", StringComparison.Ordinal))
                expectMarkSweep = false;
        }
        if (selected != expectMarkSweep)
            throw new Exception($"Unexpected Wasm mark-sweep selection: {selected}.");
#endif

        TestExactFits(selected, 4, pinned: false);
        TestExactFits(selected, 116, pinned: false);
        TestExactFits(selected, 1012, pinned: true);
        TestNearFits();

        // Cover explicit collections on a small heap and then on a mature
        // heap large enough to use the scalar and bulk card barriers.
        TestRememberedReferences(8192, automatic: false);
        TestRememberedReferences(32768, automatic: false);
        TestRememberedReferences(32768, automatic: true);
        TestDenseBlocks();
        TestPendingBits();
        TestReferenceRuns();
        TestScatteredReferences();
        TestTailRoots();
        TestArrayLengths();
        var key = new object();
        var table = CreateTable(key);
        Span<byte> interior = CreateInteriorRoot();
        GCHandle handle = CreateRoot();
        try
        {
            for (int round = 0; round < 8; round++)
            {
                Update(handle, round);
                GC.Collect();

                // Give the allocator a chance to reuse dead buffers before checking live ones.
                for (int i = 0; i < Count * 2; i++)
                    GC.KeepAlive(NewBuffer((round + 8) * Count + i));

                Verify(handle, round);
                VerifyTable(table, key);
                if (interior.IndexOfAnyExcept((byte)0xAB) >= 0)
                    throw new Exception($"Interior root lost in round {round}.");
            }
        }
        finally
        {
            handle.Free();
        }
        return 100;
    }
}
