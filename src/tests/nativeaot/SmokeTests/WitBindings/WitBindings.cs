// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HostCounter = SmokeWorld.wit.Imports.test.witBindings.IHostCountersImports.Counter;
using HostCounters = SmokeWorld.wit.Imports.test.witBindings.IHostCountersImports;

// The implementation of the exports of wit/world.wit. The build generates the rest from it (WasmWitBindings), and
// WitBindingsDriver.mjs implements the imports, calls the exports and counts the drops.

namespace SmokeWorld
{
    internal class SmokeWorldExportsImpl : ISmokeWorldExports
    {
        private static HostCounter s_kept;

        public static void DropByDispose()
        {
            HostCounter counter = new HostCounter("disposed", 1);
            Check(counter.Increment(2) == 3 && counter.Name() == "disposed", "the imported counter does not count");
            counter.Dispose();
            counter.Dispose();
            Collect();
        }

        public static void DropByFinalizer()
        {
            CreateGarbage();
            Collect();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CreateGarbage() => new HostCounter("finalized", 1).Increment(1);

        // The host drops a counter that it takes.
        public static uint PassOwnership()
        {
            using HostCounter counter = new HostCounter("taken", 7);
            uint value = HostCounters.Take(counter);
            Check(counter.Handle == 0, "a handle that was passed on is still there");
            return value;
        }

        public static uint PassBorrowed()
        {
            using HostCounter a = new HostCounter("borrowed a", 3);
            using HostCounter b = new HostCounter("borrowed b", 4);
            uint sum = HostCounters.Sum(new List<HostCounter> { a, b });
            Check(a.Increment(1) == 4, "a counter that was lent is gone");
            return sum;
        }

        // A borrowed handle is only valid for the call.
        public static uint KeepBorrowed(HostCounter counter)
        {
            s_kept = counter;
            return counter.Increment(1);
        }

        public static bool HasKeptHandle()
        {
            Collect();
            return s_kept.Handle != 0;
        }

        public static uint Fail(string message)
            => message.Length == 0 ? 1u : throw new WitException<string>(message + "!", 0);

        private static void Collect()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        private static void Check(bool condition, string message)
        {
            if (!condition)
            {
                throw new Exception(message);
            }
        }
    }
}

namespace SmokeWorld.wit.Exports.test.witBindings
{
    internal class CountersExportsImpl : ICountersExports
    {
        private static uint s_live;

        public class Counter : ICountersExports.Counter, ICountersExports.ICounter
        {
            private readonly string _name;
            private uint _value;
            private bool _dropped;

            public Counter(string name, uint start)
            {
                _name = name;
                _value = start;
                s_live++;
            }

            public uint Increment(uint by) => _value += by;

            public string Name() => _name;

            public static ICountersExports.Counter Merge(ICountersExports.Counter a, ICountersExports.Counter b)
            {
                // The call passes on both counters, so this drops them.
                using Counter first = (Counter)a;
                using Counter second = (Counter)b;
                return new Counter(first._name + second._name, first._value + second._value);
            }

            // Runs when the last handle is dropped, and before that when managed code disposes a counter it owns.
            protected override void Dispose(bool disposing)
            {
                base.Dispose(disposing);
                if (!_dropped)
                {
                    _dropped = true;
                    s_live--;
                }
            }
        }

        public static ICountersExports.Summary Summarize(List<ICountersExports.Counter> counters)
        {
            List<string> names = new List<string>();
            uint total = 0;
            foreach (Counter counter in counters)
            {
                names.Add(counter.Name());
                total += counter.Increment(0);
            }
            return new ICountersExports.Summary(names, counters.Count == 0 ? null : total);
        }

        public static uint Live() => s_live;
    }
}
