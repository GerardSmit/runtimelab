// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

// A small test of the basic runtime features on a console: console output, exceptions, the GC, generics, interface
// dispatch, strings, 64-bit integer math and P/Invoke. The package smoke host calls Run and expects 100. Each check
// prints PASS or FAIL with System.Console, which writes to the standard output of the C library; the host passes it on
// and the emulator tests read it from the emulator's debug output.
internal static unsafe class Hello
{
    private const int Pass = 100;

    [DllImport("__Internal", EntryPoint = "strlen")]
    private static extern nuint StrLen(byte* text);

    [DllImport("__Internal", EntryPoint = "abs")]
    private static extern int Abs(int value);

    [UnmanagedCallersOnly(EntryPoint = "package_smoke_run")]
    public static int Run()
    {
        Console.WriteLine("Hello from NativeAOT-LLVM");
        (string Name, Func<string?> Check)[] checks =
        {
            ("exceptions", Exceptions),
            ("GC", Collection),
            ("generics", Generics),
            ("interface dispatch", InterfaceDispatch),
            ("strings", Strings),
            ("Int64 math", Int64Math),
            ("P/Invoke", PInvoke),
        };

        int failures = 0;
        foreach ((string name, Func<string?> check) in checks)
        {
            string? failure;
            try
            {
                failure = check();
            }
            catch (Exception e)
            {
                failure = "unexpected " + e.GetType().Name + ": " + e.Message;
            }

            Console.WriteLine(failure == null ? "PASS " + name : "FAIL " + name + ": " + failure);
            if (failure != null)
                failures++;
        }

        return failures == 0 ? Pass : failures;
    }

    private sealed class TestException(int code) : Exception("test " + code)
    {
        public int Code { get; } = code;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Throw(int code) => throw new TestException(code);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Divide(int dividend, int divisor) => dividend / divisor;

    private static string? Exceptions()
    {
        int finallyRuns = 0;
        try
        {
            try
            {
                Throw(1);
            }
            finally
            {
                finallyRuns++;
            }
        }
        catch (TestException e) when (e.Code == 2)
        {
            return "the filter matched the wrong code";
        }
        catch (TestException e) when (e.Code == 1)
        {
            if (e.Message != "test 1")
                return "message " + e.Message;
        }

        if (finallyRuns != 1)
            return "finally ran " + finallyRuns + " times";

        try
        {
            try
            {
                Throw(3);
            }
            catch (TestException)
            {
                throw;
            }
        }
        catch (TestException e) when (e.Code == 3)
        {
        }

        int[] array = new int[2];
        int index = array.Length;
        try
        {
            array[index] = 1;
            return "no IndexOutOfRangeException";
        }
        catch (IndexOutOfRangeException)
        {
        }

        try
        {
            Divide(1, index - 2);
            return "no DivideByZeroException";
        }
        catch (DivideByZeroException)
        {
        }

        object boxed = "text";
        try
        {
            _ = (Version)boxed;
            return "no InvalidCastException";
        }
        catch (InvalidCastException)
        {
        }

        return null;
    }

    private sealed class Node
    {
        public Node? Next;
        public int Value;
        public byte[]? Payload;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference MakeGarbage()
    {
        var garbage = new Node { Payload = new byte[1000] };
        return new WeakReference(garbage);
    }

    private static string? Collection()
    {
        int collections = GC.CollectionCount(0);
        WeakReference weak = MakeGarbage();

        Node? head = null;
        for (int i = 0; i < 2000; i++)
            head = new Node { Next = head, Value = i, Payload = (i % 16) == 0 ? new byte[64] : null };

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        if (weak.IsAlive)
            return "a weak reference to garbage survived";
        if (GC.CollectionCount(0) <= collections)
            return "no collection was counted";

        // Large objects are allocated and collected too.
        byte[] large = new byte[100_000];
        large[large.Length - 1] = 7;
        GC.Collect();

        for (int i = 1999; i >= 0; i--)
        {
            if (head == null || head.Value != i)
                return "the list is broken at " + i;
            if ((i % 16) == 0 && head.Payload?.Length != 64)
                return "a payload is missing at " + i;
            head = head.Next;
        }

        return large[large.Length - 1] == 7 && head == null ? null : "the large array changed";
    }

    private static T Max<T>(T first, T second) where T : IComparable<T> => first.CompareTo(second) >= 0 ? first : second;

    private abstract class Visitor
    {
        public abstract string Visit<T>(T value);
    }

    private sealed class NameVisitor : Visitor
    {
        public override string Visit<T>(T value) => typeof(T).Name + "=" + value;
    }

    private struct Pair<TFirst, TSecond>(TFirst first, TSecond second)
    {
        public TFirst First = first;
        public TSecond Second = second;
    }

    private static string? Generics()
    {
        if (Max(3, 7) != 7 || Max("a", "b") != "b" || Max(5L, -5L) != 5L)
            return "Max";

        Visitor visitor = new NameVisitor();
        if (visitor.Visit(42) != "Int32=42" || visitor.Visit("x") != "String=x")
            return "generic virtual method";

        var pairs = new List<Pair<string, long>>();
        for (int i = 0; i < 10; i++)
            pairs.Add(new Pair<string, long>("k" + i, (long)i << 33));

        var dictionary = new Dictionary<string, Pair<string, long>>();
        foreach (Pair<string, long> pair in pairs)
            dictionary[pair.First] = pair;
        if (dictionary.Count != 10 || dictionary["k9"].Second != 9L << 33 || dictionary.ContainsKey("k10"))
            return "Dictionary";

        IEnumerable<object> covariant = new List<string> { "a", "b" };
        int count = 0;
        foreach (object item in covariant)
            count += ((string)item).Length;
        return count == 2 ? null : "covariance";
    }

    private interface IShape
    {
        int Area();
        string Describe() => GetType().Name + " " + Area();
    }

    private interface IScaled
    {
        int Scale { get; }
    }

    private sealed class Square(int side) : IShape, IScaled
    {
        public int Area() => side * side;
        public int Scale => side;
    }

    private sealed class Rectangle(int width, int height) : IShape
    {
        public int Area() => width * height;
        public string Describe() => "rectangle " + width + "x" + height;
    }

    private struct Circle(int radius) : IShape
    {
        public int Area() => 3 * radius * radius;
    }

    private static string? InterfaceDispatch()
    {
        IShape[] shapes = { new Square(3), new Rectangle(2, 5), new Circle(2), new Square(4) };
        int total = 0;
        var descriptions = new StringBuilder();
        foreach (IShape shape in shapes)
        {
            total += shape.Area();
            descriptions.Append(shape.Describe()).Append(';');
            if (shape is IScaled scaled)
                total += scaled.Scale;
        }

        if (total != 9 + 10 + 12 + 16 + 3 + 4)
            return "areas " + total;
        string expected = "Square 9;rectangle 2x5;Circle 12;Square 16;";
        return descriptions.ToString() == expected ? null : descriptions.ToString();
    }

    private static string? Strings()
    {
        string name = "DS";
        int value = 255;
        string text = $"{name}:{value}:{value:X4}:{-value}:{1.5:F2}";
        if (text != "DS:255:00FF:-255:1.50")
            return text;
        if (string.Join(",", "a b  c".Split(' ', StringSplitOptions.RemoveEmptyEntries)) != "a,b,c")
            return "Split";
        if ("Mixed Case".ToUpperInvariant() != "MIXED CASE" || "ABC".ToLowerInvariant() != "abc")
            return "case";
        if (int.Parse("-12345") != -12345 || !long.TryParse("9000000000", out long parsed) || parsed != 9_000_000_000)
            return "Parse";
        if ("needle in a haystack".IndexOf("hay", StringComparison.Ordinal) != 12 || !"abc".StartsWith("ab"))
            return "search";
        var builder = new StringBuilder();
        for (int i = 0; i < 100; i++)
            builder.Append((char)('a' + (i % 26)));
        string built = builder.ToString();
        if (built.Length != 100 || built[27] != 'b' || string.Concat(built.AsSpan(0, 3), "!") != "abc!")
            return "StringBuilder";
        return string.Equals("Straße", "STRASSE", StringComparison.OrdinalIgnoreCase) ? "ordinal ignore case" : null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Opaque(long value) => value;

    private static string? Int64Math()
    {
        long a = Opaque(0x1_2345_6789);
        long b = Opaque(-0x9876);
        if (a * b != -190_728_617_005_350)
            return "multiply " + (a * b);
        if (a / 1000 != 4886718 || a % 1000 != 345 || -a / 7 != -698102620 || -a % 7 != -5)
            return "divide " + (a / 1000) + " " + (a % 1000);
        ulong u = (ulong)Opaque(-1);
        if (u / 3 != 0x5555_5555_5555_5555 || u % 10 != 5)
            return "unsigned divide";
        if (a << 20 != 0x1234_5678_9000_00 || b >> 4 != -0x988 || (long)((ulong)b >> 60) != 0xF)
            return "shift";
        if (long.MaxValue + Opaque(1) != long.MinValue)
            return "wraparound";
        try
        {
            _ = checked(long.MaxValue + Opaque(1));
            return "no OverflowException";
        }
        catch (OverflowException)
        {
        }

        long sum = 0;
        for (long i = 1; i <= 100_000; i++)
            sum += i * i;
        return sum == 333_338_333_350_000 ? null : "sum " + sum;
    }

    private static string? PInvoke()
    {
        byte* text = stackalloc byte[] { (byte)'n', (byte)'d', (byte)'s', 0 };
        if (StrLen(text) != 3)
            return "strlen";
        return Abs(-42) == 42 ? null : "abs";
    }
}
