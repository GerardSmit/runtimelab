#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Generate a deterministic game loop. Redirect stdout to Entities.cs."""

import argparse
import random

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--wide', action='store_true', help='Exercise the second Thumb gate group')
wide = parser.parse_args().wide
count = 600 if wide else 100
start = count - 10 if wide else 0
rng = random.Random(42)
print("""using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

internal static class Entities
{
    private interface IEntity { uint Update(uint x); }
    private static volatile int start = %d;
""" % start)
expected = 0
for i in range(count):
    print(f"""    private sealed class Actor{i:02} : IEntity
    {{
        [MethodImpl(MethodImplOptions.NoInlining)]
        public uint Update(uint x)
        {{""")
    for _ in range(32):
        k = rng.randrange(1, 256)
        print(f"            x = unchecked((x ^ (x >> 7)) * 33u + {k}u);")
        if start <= i < start + 10:
            expected = ((expected ^ (expected >> 7)) * 33 + k) & 0xffffffff
    print("""            return x;
        }
    }""")
print("""
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IEntity Create(int index) => index switch
    {""")
for i in range(count-1):
    print(f"        {i} => new Actor{i:02}(),")
print("""        _ => new Actor%d()
    };

    private sealed class Group
    {
        private readonly IEntity[] _items = new IEntity[10];

        public Group(int offset)
        {
            for (int i = 0; i < _items.Length; i++)
                _items[i] = Create((offset + i) %% %d);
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
        for (int i = 0; i < 64; i++)""" % (count-1, count))
print(f"            if (group.Visit() != {expected}u) return -1;")
print("""        return 100;
    }
}""")
