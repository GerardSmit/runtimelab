#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Generate a deterministic 100-type game loop. Redirect stdout to Entities.cs."""

import random

rng = random.Random(42)
print("""using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

internal static class Entities
{
    private interface IEntity { uint Update(uint x); }
    private static volatile int start = 0;
""")
expected = 0
for i in range(100):
    print(f"""    private sealed class Actor{i:02} : IEntity
    {{
        [MethodImpl(MethodImplOptions.NoInlining)]
        public uint Update(uint x)
        {{""")
    for _ in range(32):
        k = rng.randrange(1, 256)
        print(f"            x = unchecked((x ^ (x >> 7)) * 33u + {k}u);")
        if i < 10:
            expected = ((expected ^ (expected >> 7)) * 33 + k) & 0xffffffff
    print("""            return x;
        }
    }""")
print("""
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IEntity Create(int index) => index switch
    {""")
for i in range(99):
    print(f"        {i} => new Actor{i:02}(),")
print("""        _ => new Actor99()
    };

    private sealed class Group
    {
        private readonly IEntity[] _items = new IEntity[10];

        public Group(int offset)
        {
            for (int i = 0; i < _items.Length; i++)
                _items[i] = Create((offset + i) % 100);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public uint Visit()
        {
            uint result = 0;
            foreach (IEntity entity in _items)
                result = entity.Update(result);
            return result;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "package_smoke_run")]
    public static int Run()
    {
        Group group = new Group(start);
        for (int i = 0; i < 64; i++)""")
print(f"            if (group.Visit() != {expected}u) return -1;")
print("""        return 100;
    }
}""")
