// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if SCENES
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

internal static partial class Concurrency
{
    private struct Entity
    {
        public int X, Y, Speed;
    }

    private static int Plan(int seed)
    {
        for (int i = 0; i < 256; i++)
            seed = unchecked(seed * 1664525 + 1013904223);
        return seed;
    }

    private static async Task<byte[]> Load(int scene)
    {
        await Task.Yield();
        var asset = new byte[16384];
        asset[0] = (byte)(scene + 1);
        return asset;
    }

    private static int Scenes()
    {
        const int Frames = 1200;
        var actors = new Entity[1000];
        var particles = new Entity[128];
        var inventory = new Dictionary<int, int>(64);
        var times = new int[Frames];
        int expected = 0;
        for (int mode = 0; mode < 2; mode++)
        {
            Stage(20 + mode);
            Array.Clear(actors);
            Array.Clear(particles);
            inventory.Clear();
            for (int i = 0; i < actors.Length; i++) actors[i].Speed = i % 11 + 1;
            var pooled = new byte[2048];
            byte[] asset = Array.Empty<byte>();
            GC.Collect();
            int gen0 = GC.CollectionCount(0);
            long allocated = GC.GetTotalAllocatedBytes(true);
            long pause = GC.GetTotalPauseDuration().Ticks;
            int start = Environment.TickCount;
            int hash = 17, peak = 0;
            for (int i = 0; i < Frames; i++)
            {
                int frame = Environment.TickCount;
                if (i % 60 == 0)
                {
                    int scene = i / 60;
                    var load = Load(scene);
                    var path = Task.Run(() => Plan(scene));
                    asset = load.GetAwaiter().GetResult();
                    if (asset[0] != scene + 1 || path.GetAwaiter().GetResult() != Plan(scene)) return 20;
                    inventory[scene] = path.Result;
                }
                for (int j = 0; j < actors.Length; j++)
                {
                    ref Entity e = ref actors[j];
                    e.X = (e.X + e.Speed) & 255;
                    e.Y = (e.Y + e.X + asset[0]) % 192;
                }
                particles[i & 127] = actors[i % actors.Length];
                var scratch = mode == 0 ? new byte[2048] : pooled;
                scratch[0] = (byte)particles[(i + 123) & 127].Y;
                hash = unchecked(hash * 31 + scratch[0] + inventory[i / 60]);
                GC.KeepAlive(scratch);
                times[i] = unchecked(Environment.TickCount - frame);
                if ((i & 15) == 0) peak = Math.Max(peak, (int)GC.GetTotalMemory(false));
            }
            int elapsed = unchecked(Environment.TickCount - start);
            int bytes = (int)(GC.GetTotalAllocatedBytes(true) - allocated);
            int collections = GC.CollectionCount(0) - gen0;
            int pauseUs = (int)((GC.GetTotalPauseDuration().Ticks - pause) / 10);
            Array.Sort(times);
            Row(mode, Frames, hash, elapsed, bytes, collections, pauseUs, peak);
            Row(mode + 2, Frames, hash, times[Frames * 99 / 100 - 1], times[Frames - 1], 0, 0, 0);
            if (mode == 0) expected = hash;
            else if (hash != expected) return 21;
        }
        return 100;
    }
}
#endif
