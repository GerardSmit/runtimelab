// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Deterministic, headless top-down shooter. One simulation tick is one frame.
// Sprite coordinates wrap in a 256x256 arena. Draw commands feed a checksum.
internal static class GameLoop
{
    [DllImport("__Internal", EntryPoint = "game_config")]
    private static extern int Config(int key);

    [DllImport("__Internal", EntryPoint = "game_observe")]
    private static extern void Observe(int reset);

    [DllImport("__Internal", EntryPoint = "game_record")]
    private static extern void Record(int row, int frames, int hash, int allocated, int live, int peak,
        int gen0, int gen1, int gen2, int elapsed, int worst, int late, int gcWorst);

    private sealed class Sprite
    {
        public int X, Y, VX, VY;
    }

    private struct Body
    {
        public byte X, Y;
        public sbyte VX, VY;
    }

    private static int s_scale, s_frames;
    private static byte[] s_asset;
    private static Sprite[] s_objects;
    private static Body[] s_bodies;
    private static int[] s_draw;
    private static byte[] s_tiles;

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void LoadLevel(int level, bool reuse, bool stream)
    {
        if (!reuse || s_asset == null)
            s_asset = new byte[stream ? 4096 + 256 * s_scale : 24576 * s_scale];
        for (int i = 0; i < s_asset.Length; i++)
            s_asset[i] = (byte)(i * 13 + level);
    }

    private static void Spawn(int slot, int seed, bool packed)
    {
        byte x = (byte)(seed * 73);
        byte y = (byte)(seed * 37 + 15);
        sbyte vx = (sbyte)((seed & 7) - 3);
        sbyte vy = (sbyte)(((seed >> 3) & 7) - 3);
        if (packed)
            s_bodies[slot] = new Body { X = x, Y = y, VX = vx, VY = vy };
        else
            s_objects[slot] = new Sprite { X = x, Y = y, VX = vx, VY = vy };
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int Tick(int frame, int mode, int hash)
    {
        bool packed = mode >= 2;
        int count = 256 * s_scale;
        int enemies = count / 4;
        int shots = 8 * s_scale;
        if (frame % 120 == 0)
            LoadLevel(frame / 120, packed, mode >= 3);

        for (int i = 0; i < shots; i++)
            Spawn(enemies + (frame % 24) * shots + i, frame * 97 + i, packed);

        int[] draw = mode == 0 ? new int[count] : s_draw;
        int playerX = (byte)(frame * 3);
        int playerY = (byte)(frame * 5);
        for (int i = 0; i < count; i++)
        {
            int x, y, vx, vy;
            if (packed)
            {
                ref Body b = ref s_bodies[i];
                x = b.X; y = b.Y; vx = b.VX; vy = b.VY;
            }
            else
            {
                Sprite b = s_objects[i];
                x = b.X; y = b.Y; vx = b.VX; vy = b.VY;
            }

            if (i < enemies && ((frame + i) & 7) == 0)
            {
                vx = x < playerX ? 1 : -1;
                vy = y < playerY ? 1 : -1;
            }
            x = (byte)(x + vx);
            y = (byte)(y + vy);
            int tile = (y >> 2) * 64 + (x >> 2);
            if ((s_tiles[tile] & 15) == 0)
                vx = -vx;
            if ((uint)(x - playerX + 3) <= 6 && (uint)(y - playerY + 3) <= 6)
            {
                s_tiles[tile]++;
                hash += i;
            }
            if (packed)
            {
                ref Body b = ref s_bodies[i];
                b.X = (byte)x; b.Y = (byte)y; b.VX = (sbyte)vx; b.VY = (sbyte)vy;
            }
            else
            {
                Sprite b = s_objects[i];
                b.X = x; b.Y = y; b.VX = vx; b.VY = vy;
            }
            draw[i] = x | (y << 8) | (s_asset[tile + i] << 16);
        }
        for (int i = 0; i < count; i++)
            hash = unchecked(hash * 31 + draw[i]);

        // Force collection under churn while checking the same game state.
        if (mode == 4)
        {
            byte[] scratch = new byte[8192 * s_scale];
            scratch[^1] = (byte)hash;
            GC.KeepAlive(scratch);
        }
        return hash;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int Play(int mode)
    {
        int count = 256 * s_scale;
        s_tiles = new byte[4096];
        for (int i = 0; i < s_tiles.Length; i++)
            s_tiles[i] = (byte)(i * 29);
        if (mode < 2)
            s_objects = new Sprite[count];
        else
            s_bodies = new Body[count];
        if (mode != 0)
            s_draw = new int[count];
        for (int i = 0; i < count; i++)
            Spawn(i, i, mode >= 2);
        LoadLevel(0, true, mode >= 3);
        // Keep a pinned transfer buffer and a large terrain chunk alive under churn.
        byte[] transfer = mode == 4 ? GC.AllocateArray<byte>(16384, pinned: true) : null;
        byte[] terrain = mode == 4 ? new byte[92160] : null;
        if (mode == 4)
        {
            transfer[0] = 123;
            terrain[^1] = 45;
        }
        GC.Collect();
        int peak = (int)GC.GetTotalMemory(false);
        Observe(1);
        int c0 = GC.CollectionCount(0), c1 = GC.CollectionCount(1), c2 = GC.CollectionCount(2);
        long startBytes = GC.GetAllocatedBytesForCurrentThread();
        int hash = 17, worst = 0, late = 0, gcWorst = 0, last = c0;
        long start = Environment.TickCount64;
        for (int frame = 0; frame < s_frames; frame++)
        {
            long t = Environment.TickCount64;
            hash = Tick(frame, mode, hash);
            int dt = (int)(Environment.TickCount64 - t);
            if (dt > worst) worst = dt;
            if (dt > 16) late++;
            int collections = GC.CollectionCount(0);
            if (collections != last)
            {
                last = collections;
                if (dt > gcWorst) gcWorst = dt;
            }
            if ((frame & 15) == 0)
            {
                peak = Math.Max(peak, (int)GC.GetTotalMemory(false));
                if ((frame & 63) == 0) Observe(0);
            }
        }
        int elapsed = (int)(Environment.TickCount64 - start);
        int allocated = (int)(GC.GetAllocatedBytesForCurrentThread() - startBytes);
        c0 = GC.CollectionCount(0) - c0;
        c1 = GC.CollectionCount(1) - c1;
        c2 = GC.CollectionCount(2) - c2;
        GC.Collect();
        if (mode == 4 && (transfer[0] != 123 || terrain[^1] != 45))
            return ~hash;
        Record(mode, s_frames, hash, allocated, (int)GC.GetTotalMemory(false), peak,
            c0, c1, c2, elapsed, worst, late, gcWorst);
        GC.KeepAlive(transfer);
        GC.KeepAlive(terrain);
        s_tiles = s_asset = null;
        s_objects = null;
        s_bodies = null;
        s_draw = null;
        return hash;
    }

    [UnmanagedCallersOnly(EntryPoint = "package_smoke_run")]
    public static int Run()
    {
        s_scale = Config(0);
        s_frames = Config(1);
        int expected = 0;
        for (int i = 0; i < 5; i++)
        {
            GC.Collect();
            int hash = Play(i);
            if (i != 0 && hash != expected) return 10 + i;
            expected = hash;
        }
        GC.Collect();
        return 100;
    }
}
