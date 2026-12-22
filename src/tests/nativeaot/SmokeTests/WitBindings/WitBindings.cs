// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.Wasi;
using System.Text;
using Test.WitBindings;

// The implementation of the exports of wit/world.wit. The generator writes the rest (WasmWitBindings), and
// WitBindingsDriver.mjs implements the imports, calls the exports and counts the drops.

[WitExport]
internal class Smoke : ISmoke
{
    private static HostCounters.Counter s_kept;

    public static void DropByDispose()
    {
        HostCounters.Counter counter = new HostCounters.Counter("disposed", 1);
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
    private static void CreateGarbage() => new HostCounters.Counter("finalized", 1).Increment(1);

    // All are garbage at the same time, and finalizers have no order.
    public static void DropInOrder()
    {
        CreateFamilies();
        Collect();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CreateFamilies()
    {
        for (int i = 0; i < 10; i++)
        {
            HostCounters.Counter parent = new HostCounters.Counter($"parent {i}", 0);
            HostCounters.Counter child = parent.Child($"child {i}");
            child.Child($"grandchild {i}");
            parent.Child($"second child {i}");
        }
    }

    // The host drops a counter that it takes.
    public static uint PassOwnership()
    {
        using HostCounters.Counter counter = new HostCounters.Counter("taken", 7);
        uint value = HostCounters.Take(counter);
        Check(counter.IsDisposed, "a handle that was passed on is still there");
        return value;
    }

    public static uint PassBorrowed()
    {
        using HostCounters.Counter a = new HostCounters.Counter("borrowed a", 3);
        using HostCounters.Counter b = new HostCounters.Counter("borrowed b", 4);
        uint sum = HostCounters.Sum([a, b]);
        Check(a.Increment(1) == 4, "a counter that was lent is gone");
        return sum;
    }

    // A borrowed handle is only valid for the call.
    public static uint KeepBorrowed(HostCounters.Counter counter)
    {
        s_kept = counter;
        return counter.Increment(1);
    }

    public static bool HasKeptHandle()
    {
        Collect();
        return !s_kept.IsDisposed;
    }

    public static uint Fail(string message)
        => message.Length == 0 ? 1u : throw new WitException<string>(message + "!");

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

[WitExport]
internal class CountersImplementation : ICounters
{
    private static uint s_live;

    private sealed class Counter : ICounters.Counter
    {
        public readonly string Text;
        public uint Value;

        public Counter(string name, uint start)
        {
            Text = name;
            Value = start;
            s_live++;
        }

        public override uint Increment(uint by) => Value += by;

        public override string Name() => Text;

        // Runs once, when the last handle is dropped.
        protected override void Dispose(bool disposing) => s_live--;
    }

    public static ICounters.Counter CreateCounter(string name, uint start) => new Counter(name, start);

    public static ICounters.Counter CounterMerge(ICounters.Counter a, ICounters.Counter b)
    {
        // The call passes on both counters, so this drops them.
        using Counter first = (Counter)a;
        using Counter second = (Counter)b;
        return new Counter(first.Text + second.Text, first.Value + second.Value);
    }

    public static ICounters.Summary Summarize(ICounters.Counter[] counters) => new ICounters.Summary(
        counters.Select(counter => counter.Name()).ToArray(),
        counters.Length == 0 ? null : (uint)counters.Sum(counter => ((Counter)counter).Value));

    public static uint Live() => s_live;
}

// Converts each value from the host to C#, back for the call of the import, and both again for the result.
[WitExport]
internal class EchoImplementation : IEcho
{
    public static (sbyte, byte, short, ushort, int, uint, long, ulong) Numbers(sbyte a, byte b, short c, ushort d, int e, uint f, long g, ulong h)
        => Echo.Numbers(a, b, c, d, e, f, g, h);

    public static (float, double, Rune, bool, IEcho.Color, IEcho.Access) Others(float a, double b, Rune c, bool d, IEcho.Color e, IEcho.Access f)
    {
        var (a2, b2, c2, d2, e2, f2) = Echo.Others(a, b, c, d, (Echo.Color)e, (Echo.Access)f);
        return (a2, b2, c2, d2, (IEcho.Color)e2, (IEcho.Access)f2);
    }

    public static (byte[], ulong[], Rune[], string[][]) Lists(byte[] bytes, ulong[] longs, Rune[] chars, string[][] names)
        => Echo.Lists(bytes, longs, chars, names);

    public static (float, uint, string, long, ushort[], byte) Mixed(float a, uint b, string c, long d, ushort[] e, byte f)
        => Echo.Mixed(a, b, c, d, e, f);

    public static (IEcho.Shape, IEcho.Shape[]) Shapes(IEcho.Shape a, IEcho.Shape[] b)
    {
        (Echo.Shape a2, Echo.Shape[] b2) = Echo.Shapes(Convert(a), b.Select(Convert).ToArray());
        return (Convert(a2), b2.Select(Convert).ToArray());
    }

    public static (uint?, string, WitOption<byte?>) Options(uint? a, string b, WitOption<byte?> c)
        => Echo.Options(a, b, c);

    public static (WitResult<uint, string>, WitResult<ValueTuple, IEcho.Color>[]) Results(WitResult<uint, string> a, WitResult<ValueTuple, IEcho.Color>[] b)
    {
        (WitResult<uint, string> a2, WitResult<ValueTuple, Echo.Color>[] b2) = Echo.Results(a,
            b.Select(item => item.IsOk ? WitResult<ValueTuple, Echo.Color>.Ok(default) : WitResult<ValueTuple, Echo.Color>.Err((Echo.Color)item.Error)).ToArray());
        return (a2, b2.Select(item => item.IsOk ? WitResult<ValueTuple, IEcho.Color>.Ok(default) : WitResult<ValueTuple, IEcho.Color>.Err((IEcho.Color)item.Error)).ToArray());
    }

    public static string Many(string a, string b, string c, string d, string e, string f, string g, string h, IEcho.Point i)
        => Echo.Many(a, b, c, d, e, f, g, h, new Echo.Point { X = i.X, Y = i.Y });

    public static IEcho.Color Check(uint value)
    {
        try
        {
            return (IEcho.Color)Echo.Check(value);
        }
        catch (WitException<Echo.Shape> exception)
        {
            throw new WitException<IEcho.Shape>(Convert(exception.Error));
        }
    }

    private static Echo.Shape Convert(IEcho.Shape shape) => shape.Tag switch
    {
        IEcho.Shape.Case.Empty => Echo.Shape.Empty,
        IEcho.Shape.Case.Dot => Echo.Shape.Dot(new Echo.Point(shape.AsDot.X, shape.AsDot.Y)),
        IEcho.Shape.Case.Size => Echo.Shape.Size(shape.AsSize),
        IEcho.Shape.Case.Count => Echo.Shape.Count(shape.AsCount),
        IEcho.Shape.Case.Label => Echo.Shape.Label(shape.AsLabel),
        _ => Echo.Shape.Path(shape.AsPath.Select(point => new Echo.Point(point.X, point.Y)).ToArray()),
    };

    private static IEcho.Shape Convert(Echo.Shape shape) => shape.Tag switch
    {
        Echo.Shape.Case.Empty => IEcho.Shape.Empty,
        Echo.Shape.Case.Dot => IEcho.Shape.Dot(new IEcho.Point(shape.AsDot.X, shape.AsDot.Y)),
        Echo.Shape.Case.Size => IEcho.Shape.Size(shape.AsSize),
        Echo.Shape.Case.Count => IEcho.Shape.Count(shape.AsCount),
        Echo.Shape.Case.Label => IEcho.Shape.Label(shape.AsLabel),
        _ => IEcho.Shape.Path(shape.AsPath.Select(point => new IEcho.Point(point.X, point.Y)).ToArray()),
    };
}
