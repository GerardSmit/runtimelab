// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Microbenchmarks of hot paths, to compare NativeAOT-LLVM with NativeAOT (RyuJIT) on the same machine.
// No BenchmarkDotNet: a plain timer, so that the program compiles with NativeAOT as it is.
// Each benchmark is a method that runs one operation N times and returns a value that depends on all of the
// work, so that the compiler cannot remove it. The time per operation is the best of several rounds.
// Arguments: [filter] [--rounds N] [--ms N]. Output: "<name> <ns per operation>" per benchmark.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;

public static unsafe partial class Bench
{
    private static long s_sink;

    private static readonly List<(string Name, Func<int, long> Run)> s_benchmarks = new();

    private static void Add(string name, Func<int, long> run) => s_benchmarks.Add((name, run));

    public static int Main(string[] args)
    {
        string filter = null;
        int rounds = 7;
        int targetMs = 100;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--rounds") rounds = int.Parse(args[++i]);
            else if (args[i] == "--ms") targetMs = int.Parse(args[++i]);
            else filter = args[i];
        }

        Setup();
        Register();
        foreach ((string name, Func<int, long> run) in s_benchmarks)
        {
            if (filter != null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;

            // Find an operation count that takes about targetMs.
            int n = 1;
            while (true)
            {
                long start = Stopwatch.GetTimestamp();
                s_sink += run(n);
                double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (ms >= targetMs / 4.0 || n >= (1 << 30))
                {
                    n = (int)Math.Clamp(n * (targetMs / Math.Max(ms, 0.001)), 1, int.MaxValue);
                    break;
                }
                n *= 4;
            }

            double best = double.MaxValue;
            for (int r = 0; r < rounds; r++)
            {
                long start = Stopwatch.GetTimestamp();
                s_sink += run(n);
                double ns = Stopwatch.GetElapsedTime(start).TotalNanoseconds / n;
                best = Math.Min(best, ns);
            }
            Console.WriteLine($"{name} {best:F3}");
        }
        return s_sink == 42 ? 1 : 100;
    }

    // ----- Data -----

    private static int[] s_ints;
    private static int[] s_ints2;
    private static int[] s_sortSource;
    private static byte[] s_bytes;
    private static byte[] s_bytes2;
    private static double[] s_doubles;
    private static float[] s_floats;
    private static string s_text;
    private static string[] s_words;
    private static Dictionary<int, int> s_intDict;
    private static Dictionary<string, int> s_stringDict;
    private static List<int> s_list;
    private static object[] s_objects;
    private static Shape[] s_shapes;
    private static IShape[] s_ishapes;
    private static Point3[] s_points;
    private static int[,] s_matrixA, s_matrixB, s_matrixC;

    private static void Setup()
    {
        var random = new Random(12345);
        s_ints = new int[1024];
        s_ints2 = new int[1024];
        for (int i = 0; i < s_ints.Length; i++) { s_ints[i] = random.Next(1000); s_ints2[i] = s_ints[i]; }
        s_sortSource = new int[1000];
        for (int i = 0; i < s_sortSource.Length; i++) s_sortSource[i] = random.Next();
        s_bytes = new byte[4096];
        random.NextBytes(s_bytes);
        s_bytes2 = (byte[])s_bytes.Clone();
        s_doubles = new double[1024];
        s_floats = new float[1024];
        for (int i = 0; i < s_doubles.Length; i++) { s_doubles[i] = random.NextDouble(); s_floats[i] = (float)s_doubles[i]; }
        var sb = new StringBuilder();
        for (int i = 0; i < 200; i++) sb.Append("lorem ipsum dolor sit amet ");
        sb.Append("needle");
        s_text = sb.ToString();
        s_words = new string[512];
        for (int i = 0; i < s_words.Length; i++) s_words[i] = "key" + i.ToString();
        s_intDict = new Dictionary<int, int>();
        for (int i = 0; i < 1000; i++) s_intDict[i * 7] = i;
        s_stringDict = new Dictionary<string, int>();
        for (int i = 0; i < s_words.Length; i++) s_stringDict[s_words[i]] = i;
        s_list = new List<int>(s_ints);
        s_objects = new object[256];
        for (int i = 0; i < s_objects.Length; i++)
            s_objects[i] = (i % 3) switch { 0 => new Circle(i), 1 => new Square(i), _ => (object)"string" };
        s_shapes = new Shape[256];
        s_ishapes = new IShape[256];
        for (int i = 0; i < s_shapes.Length; i++)
        {
            Shape shape = (i % 3) switch { 0 => new Circle(i), 1 => new Square(i), _ => new Triangle(i) };
            s_shapes[i] = shape;
            s_ishapes[i] = shape;
        }
        s_points = new Point3[1024];
        for (int i = 0; i < s_points.Length; i++) s_points[i] = new Point3(i, i * 2, i * 3);
        s_matrixA = new int[32, 32]; s_matrixB = new int[32, 32]; s_matrixC = new int[32, 32];
        for (int i = 0; i < 32; i++) for (int j = 0; j < 32; j++) { s_matrixA[i, j] = i + j; s_matrixB[i, j] = i - j; }
    }

    private static void Register()
    {
        Add("Span.SumInt", SpanSum);
        Add("Span.IndexOfByte", SpanIndexOf);
        Add("Span.SequenceEqual", SpanSequenceEqual);
        Add("Span.CopyTo", SpanCopyTo);
        Add("Span.Reverse", SpanReverse);
        Add("String.IndexOf", StringIndexOf);
        Add("String.Concat", StringConcat);
        Add("String.Equals", StringEquals);
        Add("String.GetHashCode", StringHashCode);
        Add("StringBuilder.Append", StringBuilderAppend);
        Add("Int32.ToString", IntToString);
        Add("Int32.Parse", IntParse);
        Add("Double.ToString", DoubleToString);
        Add("Dictionary.IntLookup", DictionaryIntLookup);
        Add("Dictionary.StringLookup", DictionaryStringLookup);
        Add("Dictionary.AddRemove", DictionaryAddRemove);
        Add("List.AddClear", ListAdd);
        Add("List.Foreach", ListForeach);
        Add("HashSet.Contains", HashSetContains);
        Add("Linq.WhereSelectSum", LinqWhereSelectSum);
        Add("Linq.OrderByFirst", LinqOrderBy);
        Add("Linq.ToList", LinqToList);
        Add("Array.SortInt", ArraySortInt);
        Add("Array.SortComparison", ArraySortComparison);
        Add("Math.SqrtSin", MathLoop);
        Add("Math.FloatDot", FloatDot);
        Add("Vector128.Add", Vector128Add);
        Add("VectorT.Sum", VectorTSum);
        Add("Struct.PassReturn", StructPassReturn);
        Add("Struct.ArrayUpdate", StructArrayUpdate);
        Add("Call.Virtual", VirtualCalls);
        Add("Call.Interface", InterfaceCalls);
        Add("Call.GenericVirtual", GenericVirtualCalls);
        Add("Call.Delegate", DelegateCalls);
        Add("Call.Recursive", RecursiveFib);
        Add("Call.SharedGeneric", SharedGenericCalls);
        Add("Cast.IsClass", CastIsClass);
        Add("Cast.AsInterface", CastAsInterface);
        Add("Cast.Unbox", CastUnbox);
        Add("Alloc.SmallObject", AllocSmall);
        Add("Alloc.Array", AllocArray);
        Add("GC.WriteBarrier", WriteBarrier);
        Add("EH.TryFinally", TryFinallyLoop);
        Add("EH.ThrowCatch", ThrowCatch);
        Add("EH.Using", UsingLoop);
#if !BENCH_NO_PINVOKE
        Add("PInvoke.GetCurrentThreadId", PInvokeCall);
#endif
        Add("Static.ClassWithCctor", StaticAccess);
        Add("Static.GenericStatic", GenericStaticAccess);
        Add("Static.ThreadStatic", ThreadStaticAccess);
        Add("Bounds.MatrixMultiply", MatrixMultiply);
        Add("Bounds.IndexedLoop", BoundsLoop);
        Add("Bounds.JaggedSum", JaggedSum);
        Add("Checked.Arithmetic", CheckedArithmetic);
        Add("Lock.Uncontended", LockLoop);
        Add("Interlocked.Increment", InterlockedLoop);
        RegisterStructLoops();
    }

    // ----- Span and strings -----

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long SpanSum(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++)
        {
            ReadOnlySpan<int> span = s_ints;
            int sum = 0;
            for (int i = 0; i < span.Length; i++) sum += span[i];
            total += sum;
        }
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long SpanIndexOf(int n)
    {
        long total = 0;
        byte[] bytes = s_bytes;
        for (int k = 0; k < n; k++) total += bytes.AsSpan().IndexOf((byte)(bytes[4095] ^ 0x5A ^ 0x5A));
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long SpanSequenceEqual(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++) total += s_bytes.AsSpan().SequenceEqual(s_bytes2) ? 1 : 0;
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long SpanCopyTo(int n)
    {
        for (int k = 0; k < n; k++) s_bytes.AsSpan(0, 1024).CopyTo(s_bytes2.AsSpan(k & 1023));
        return s_bytes2[100];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long SpanReverse(int n)
    {
        for (int k = 0; k < n; k++) s_ints2.AsSpan().Reverse();
        return s_ints2[0];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long StringIndexOf(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++) total += s_text.IndexOf("needle", StringComparison.Ordinal);
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long StringConcat(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++) total += string.Concat(s_words[k & 511], "-", s_words[(k + 1) & 511]).Length;
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long StringEquals(int n)
    {
        long total = 0;
        string a = s_text, b = new string(s_text.AsSpan());
        for (int k = 0; k < n; k++) total += string.Equals(a, b) ? 1 : 0;
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long StringHashCode(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++) total += s_words[k & 511].GetHashCode();
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long StringBuilderAppend(int n)
    {
        var sb = new StringBuilder();
        long total = 0;
        for (int k = 0; k < n; k++)
        {
            sb.Append("abc").Append(k).Append(',');
            if (sb.Length > 4000) { total += sb.Length; sb.Clear(); }
        }
        return total + sb.Length;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long IntToString(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++) total += (k * 7919).ToString().Length;
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long IntParse(int n)
    {
        long total = 0;
        string[] values = { "12345", "-987654", "42", "2147483647" };
        for (int k = 0; k < n; k++) total += int.Parse(values[k & 3]);
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long DoubleToString(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++) total += s_doubles[k & 1023].ToString().Length;
        return total;
    }

    // ----- Collections and LINQ -----

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long DictionaryIntLookup(int n)
    {
        long total = 0;
        Dictionary<int, int> dict = s_intDict;
        for (int k = 0; k < n; k++) if (dict.TryGetValue((k & 1023) * 7, out int v)) total += v;
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long DictionaryStringLookup(int n)
    {
        long total = 0;
        Dictionary<string, int> dict = s_stringDict;
        string[] words = s_words;
        for (int k = 0; k < n; k++) total += dict[words[k & 511]];
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long DictionaryAddRemove(int n)
    {
        var dict = new Dictionary<int, int>();
        long total = 0;
        for (int k = 0; k < n; k++)
        {
            dict[k & 255] = k;
            if ((k & 255) == 255) { total += dict.Count; dict.Clear(); }
        }
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ListAdd(int n)
    {
        var list = new List<int>();
        long total = 0;
        for (int k = 0; k < n; k++)
        {
            list.Add(k);
            if (list.Count == 1024) { total += list[512]; list.Clear(); }
        }
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ListForeach(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++)
        {
            int sum = 0;
            foreach (int v in s_list) sum += v;
            total += sum;
        }
        return total;
    }

    private static HashSet<string> s_hashSet;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long HashSetContains(int n)
    {
        s_hashSet ??= new HashSet<string>(s_words.Where((w, i) => i % 2 == 0));
        long total = 0;
        for (int k = 0; k < n; k++) total += s_hashSet.Contains(s_words[k & 511]) ? 1 : 0;
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long LinqWhereSelectSum(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++) total += s_ints.Where(x => x > 500).Select(x => x * 2).Sum();
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long LinqOrderBy(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++) total += s_sortSource.Take(100).OrderBy(x => x).First();
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long LinqToList(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++) total += s_ints.Select(x => x + 1).ToList().Count;
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ArraySortInt(int n)
    {
        int[] work = new int[s_sortSource.Length];
        long total = 0;
        for (int k = 0; k < n; k++)
        {
            s_sortSource.CopyTo(work, 0);
            Array.Sort(work);
            total += work[k % work.Length];
        }
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ArraySortComparison(int n)
    {
        int[] work = new int[200];
        long total = 0;
        for (int k = 0; k < n; k++)
        {
            Array.Copy(s_sortSource, work, work.Length);
            Array.Sort(work, (a, b) => b.CompareTo(a));
            total += work[k % work.Length];
        }
        return total;
    }

    // ----- Math and vectors -----

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long MathLoop(int n)
    {
        double total = 0;
        double[] values = s_doubles;
        for (int k = 0; k < n; k++)
        {
            double v = values[k & 1023];
            total += Math.Sqrt(v) * Math.Sin(v) + Math.Abs(v - 0.5);
        }
        return (long)total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long FloatDot(int n)
    {
        float total = 0;
        float[] a = s_floats;
        for (int k = 0; k < n; k++)
        {
            float dot = 0;
            for (int i = 0; i < a.Length; i++) dot += a[i] * a[a.Length - 1 - i];
            total += dot;
        }
        return (long)total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Vector128Add(int n)
    {
        long total = 0;
        int[] a = s_ints;
        for (int k = 0; k < n; k++)
        {
            Vector128<int> acc = Vector128<int>.Zero;
            for (int i = 0; i <= a.Length - 4; i += 4) acc += Vector128.Create(a[i], a[i + 1], a[i + 2], a[i + 3]);
            total += Vector128.Sum(acc);
        }
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long VectorTSum(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++)
        {
            ReadOnlySpan<int> span = s_ints;
            Vector<int> acc = Vector<int>.Zero;
            int i = 0;
            for (; i <= span.Length - Vector<int>.Count; i += Vector<int>.Count) acc += new Vector<int>(span.Slice(i));
            total += Vector.Sum(acc);
        }
        return total;
    }

    // ----- Structs -----

    private readonly struct Point3
    {
        public readonly long X, Y, Z;
        public Point3(long x, long y, long z) { X = x; Y = y; Z = z; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Point3 AddPoints(Point3 a, Point3 b) => new Point3(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long StructPassReturn(int n)
    {
        Point3 acc = default;
        Point3[] points = s_points;
        for (int k = 0; k < n; k++) acc = AddPoints(acc, points[k & 1023]);
        return acc.X + acc.Y + acc.Z;
    }

    private struct Particle
    {
        public float X, Y, VX, VY;
    }

    private static readonly Particle[] s_particles = new Particle[1024];

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long StructArrayUpdate(int n)
    {
        Particle[] particles = s_particles;
        for (int k = 0; k < n; k++)
        {
            ref Particle p = ref particles[k & 1023];
            p.VX += 0.5f; p.VY -= 0.25f;
            p.X += p.VX; p.Y += p.VY;
        }
        return (long)particles[7].X;
    }

    // ----- Calls -----

    private interface IShape { int Area(); }

    private abstract class Shape : IShape
    {
        protected readonly int Size;
        protected Shape(int size) => Size = size;
        public abstract int Area();
        public virtual T Visit<T>(T value) where T : INumber<T> => value + T.One;
    }

    private sealed class Circle : Shape { public Circle(int s) : base(s) { } public override int Area() => 3 * Size * Size; public override T Visit<T>(T value) => value * T.One; }
    private sealed class Square : Shape { public Square(int s) : base(s) { } public override int Area() => Size * Size; }
    private sealed class Triangle : Shape { public Triangle(int s) : base(s) { } public override int Area() => Size * Size / 2; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long VirtualCalls(int n)
    {
        long total = 0;
        Shape[] shapes = s_shapes;
        for (int k = 0; k < n; k++) total += shapes[k & 255].Area();
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long InterfaceCalls(int n)
    {
        long total = 0;
        IShape[] shapes = s_ishapes;
        for (int k = 0; k < n; k++) total += shapes[k & 255].Area();
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long GenericVirtualCalls(int n)
    {
        long total = 0;
        Shape[] shapes = s_shapes;
        for (int k = 0; k < n; k++) total += shapes[k & 255].Visit<long>(k);
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long DelegateCalls(int n)
    {
        Func<int, int> f = s_ints[0] > -1 ? (x => x + 1) : (x => x - 1);
        long total = 0;
        for (int k = 0; k < n; k++) total += f(k);
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Fib(int x) => x < 2 ? x : Fib(x - 1) + Fib(x - 2);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long RecursiveFib(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++) total += Fib(15);
        return total;
    }

    private sealed class Box<T> { public T Value; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CountNonNull<T>(T[] items) where T : class
    {
        int count = 0;
        foreach (T item in items) if (item != null && item.GetHashCode() != 0) count++;
        return count;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long SharedGenericCalls(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++) total += CountNonNull(s_words);
        return total;
    }

    // ----- Casts -----

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long CastIsClass(int n)
    {
        long total = 0;
        object[] objects = s_objects;
        for (int k = 0; k < n; k++) if (objects[k & 255] is Circle) total++;
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long CastAsInterface(int n)
    {
        long total = 0;
        object[] objects = s_objects;
        for (int k = 0; k < n; k++) if (objects[k & 255] is IShape s) total += s.GetHashCode() & 1;
        return total;
    }

    private static readonly object[] s_boxes = Enumerable.Range(0, 256).Select(i => (object)i).ToArray();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long CastUnbox(int n)
    {
        long total = 0;
        object[] boxes = s_boxes;
        for (int k = 0; k < n; k++) total += (int)boxes[k & 255];
        return total;
    }

    // ----- Allocation and GC -----

    private sealed class Node { public Node Next; public int Value; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long AllocSmall(int n)
    {
        Node head = null;
        for (int k = 0; k < n; k++)
        {
            head = new Node { Next = (k & 63) == 0 ? null : head, Value = k };
        }
        return head.Value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long AllocArray(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++) total += new int[16 + (k & 15)].Length;
        return total;
    }

    private static readonly Node[] s_nodes = new Node[1024];
    private static readonly Node s_node = new Node();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long WriteBarrier(int n)
    {
        Node[] nodes = s_nodes;
        Node node = s_node;
        for (int k = 0; k < n; k++) nodes[k & 1023] = node;
        return nodes[5] == null ? 0 : 1;
    }

    // ----- Exception handling -----

    private static int s_finallyCount;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int WithFinally(int x)
    {
        try
        {
            return x * 2;
        }
        finally
        {
            s_finallyCount++;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long TryFinallyLoop(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++) total += WithFinally(k);
        return total + s_finallyCount;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Thrower(int x)
    {
        if (x >= 0) throw new InvalidOperationException();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ThrowCatch(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++)
        {
            try { Thrower(k); }
            catch (InvalidOperationException) { total++; }
        }
        return total;
    }

    private struct Disposable : IDisposable
    {
        public static int Count;
        public void Dispose() => Count++;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long UsingLoop(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++)
        {
            using (var d = new Disposable()) { total += k; }
        }
        return total + Disposable.Count;
    }

    // ----- Interop -----

#if !BENCH_NO_PINVOKE
    [DllImport("kernel32.dll")]
    [SuppressGCTransition]
    private static extern uint GetCurrentProcessorNumber();

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long PInvokeCall(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++) total += GetCurrentThreadId();
        return total;
    }
#endif

    // ----- Statics -----

    private static class WithCctor
    {
        public static int Value;
        static WithCctor() { Value = Environment.ProcessorCount > 0 ? 3 : 4; }
    }

    private static class GenericHolder<T> { public static int Value = typeof(T).Name.Length; }

    [ThreadStatic] private static int t_value;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long StaticAccess(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++) { total += WithCctor.Value; WithCctor.Value = k & 7; }
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long GenericStatic<T>(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++) { total += GenericHolder<T>.Value; GenericHolder<T>.Value = k & 7; }
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long GenericStaticAccess(int n) => GenericStatic<string>(n);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ThreadStaticAccess(int n)
    {
        long total = 0;
        for (int k = 0; k < n; k++) { total += t_value; t_value = k & 7; }
        return total;
    }

    // ----- Bounds checks -----

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long MatrixMultiply(int n)
    {
        int[,] a = s_matrixA, b = s_matrixB, c = s_matrixC;
        for (int k = 0; k < n; k++)
        {
            int i = k & 31;
            for (int j = 0; j < 32; j++)
            {
                int sum = 0;
                for (int x = 0; x < 32; x++) sum += a[i, x] * b[x, j];
                c[i, j] = sum;
            }
        }
        return c[3, 4];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long BoundsLoop(int n)
    {
        long total = 0;
        int[] a = s_ints;
        for (int k = 0; k < n; k++)
        {
            int sum = 0;
            for (int i = 1; i < a.Length - 1; i++) sum += a[i - 1] - a[i + 1] + a[a[i] & 1023];
            total += sum;
        }
        return total;
    }

    private static readonly int[][] s_jagged = Enumerable.Range(0, 32).Select(i => Enumerable.Range(0, 32).ToArray()).ToArray();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long JaggedSum(int n)
    {
        long total = 0;
        int[][] jagged = s_jagged;
        for (int k = 0; k < n; k++)
        {
            int sum = 0;
            for (int i = 0; i < jagged.Length; i++)
            {
                int[] row = jagged[i];
                for (int j = 0; j < row.Length; j++) sum += row[j];
            }
            total += sum;
        }
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long CheckedArithmetic(int n)
    {
        long total = 0;
        int[] a = s_ints;
        for (int k = 0; k < n; k++)
        {
            int v = a[k & 1023];
            total = checked(total + v * 3 - (long)v);
        }
        return total;
    }

    // ----- Threading primitives -----

    private static readonly object s_lock = new object();
    private static int s_locked;
    private static int s_interlocked;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long LockLoop(int n)
    {
        for (int k = 0; k < n; k++) lock (s_lock) { s_locked++; }
        return s_locked;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long InterlockedLoop(int n)
    {
        for (int k = 0; k < n; k++) System.Threading.Interlocked.Increment(ref s_interlocked);
        return s_interlocked;
    }
}
