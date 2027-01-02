using System.Diagnostics;
using Game;
#if !HELLO
using NativeAot.Interpreter;
#endif

#if HELLO
// For the size: an app without the interpreter.
Console.WriteLine("Hello, World!");
#else
byte[] image;
using (Stream stream = typeof(Program).Assembly.GetManifestResourceStream("plugin")!)
{
    image = new byte[stream.Length];
    stream.ReadExactly(image);
}
#if !SMALL
// Generic types for the structs of the plugin.
using (Stream stream = typeof(Program).Assembly.GetManifestResourceStream("library")!)
{
    byte[] library = new byte[stream.Length];
    stream.ReadExactly(library);
    LoadedAssembly.Load(library);
}
#endif
#if SMALL
// For the size: the same with one call of interpreted code.
Console.WriteLine("Hello, World! " + LoadedAssembly.Load(image).CreateDelegate<Func<int, int>>("Plugins.Basics", "Fib")(10));
#else
return App.Run(image, args);
#endif
#endif

#if !HELLO && !SMALL

/// <summary>The only implementation that the compiler knows about.</summary>
internal sealed class BuiltInPlugin : IPlugin
{
    public string Name => "built-in";
    public int Update(int frame) => -1;
    public void Start(IHost host) { }
    public float Scale(float value) => value;
}

internal sealed class App : IHost
{
    private readonly List<string> _log = new();
    public event Action<int>? Tick;
    public void Log(string message) => _log.Add(message);

    private static int s_failures;

    // Leaves values on the stack that are not zero, where the next call has its frames.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void FillStack(int value)
    {
        object[] values = [value, value, value];
        Garbage garbage = default;
        for (int i = 0; i < 1024; i++)
            garbage[i] = values[i % 3];
        GC.KeepAlive(garbage[value]);
    }

    [System.Runtime.CompilerServices.InlineArray(1024)]
    private struct Garbage { private object _first; }

    private static string? s_filter;

    private static void Check(string name, Func<object?> run, object? expected)
    {
        if (s_filter != null && !name.Contains(s_filter))
            return;
        object? actual;
        try
        {
            actual = run();
        }
        catch (Exception e)
        {
            actual = e.ToString();
        }
        bool ok = Equals(actual, expected);
        if (!ok)
            s_failures++;
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}: {actual}" + (ok ? "" : $" (expected {expected})"));
    }

    private static int Loop(int count)
    {
        int sum = 0;
        for (int i = 0; i < count; i++)
            sum += (i * 3) ^ (sum >> 1);
        return sum;
    }

    private static int Primes(int limit)
    {
        bool[] composite = new bool[limit];
        int count = 0;
        for (int i = 2; i < limit; i++)
        {
            if (composite[i])
                continue;
            count++;
            for (int j = i * 2; j < limit; j += i)
                composite[j] = true;
        }
        return count;
    }

    private static int Fib(int n) => n < 2 ? n : Fib(n - 1) + Fib(n - 2);

    private static double Mandel(int size)
    {
        double total = 0;
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                double cr = 2.0 * x / size - 1.5, ci = 2.0 * y / size - 1, zr = 0, zi = 0;
                int i = 0;
                while (i < 50 && zr * zr + zi * zi < 4)
                {
                    double t = zr * zr - zi * zi + cr;
                    zi = 2 * zr * zi + ci;
                    zr = t;
                    i++;
                }
                total += i;
            }
        return total;
    }

    private static readonly int s_rounds = int.Parse(Environment.GetEnvironmentVariable("ROUNDS") ?? "12");
    private static void Time<T>(string name, Func<int, T> compiled, Func<int, T> interpreted, int n)
    {
        double Best(Func<int, T> f, int size, out T result)
        {
            double best = double.MaxValue;
            result = default!;
            for (int i = 0; i < 5; i++)
            {
                long start = Stopwatch.GetTimestamp();
                result = f(size);
                best = Math.Min(best, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            return best;
        }
        double c = Best(compiled, n, out T a), i = Best(interpreted, n, out T b);
        Console.WriteLine($"{name,-8} compiled {c,8:F2} ms, interpreted {i,9:F2} ms, {i / c,6:F1}x {(Equals(a, b) ? "" : "DIFFERENT RESULTS")}");
    }

    /// <summary>What the first use of a plugin costs. Each round is a new copy of it, so all but the first have warm caches of the app.</summary>
    private static void Startup(byte[] image)
    {
        double load = double.MaxValue, first = double.MaxValue, total = double.MaxValue, resolve = double.MaxValue;
        for (int round = 0; round < 12; round++)
        {
            (double Total, double Resolve, long Methods) before = LoadedAssembly.TranslatorStatistics;
            long start = Stopwatch.GetTimestamp();
            LoadedAssembly plugin = LoadedAssembly.Load(image);
            double loadTime = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            start = Stopwatch.GetTimestamp();
            Func<int, int, int, long> run = plugin.CreateDelegate<Func<int, int, int, long>>("Plugins.RandomFunctions", "Run");
            long hash = 0;
            for (int i = 0; i < 150; i++)
                hash = hash * 31 + run(i, 1, 2);
            double firstTime = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            start = Stopwatch.GetTimestamp();
            for (int i = 0; i < 150; i++)
                run(i, 1, 2);
            firstTime -= Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            (double Total, double Resolve, long Methods) after = LoadedAssembly.TranslatorStatistics;
            if (round == 0)
                Console.WriteLine($"cold: load {loadTime:F2} ms, first calls {firstTime:F2} ms, of those translator {after.Total - before.Total:F2} ms (looking for types and members {after.Resolve - before.Resolve:F2} ms), {after.Methods - before.Methods} methods, hash {hash}");
            load = Math.Min(load, loadTime);
            first = Math.Min(first, firstTime);
            total = Math.Min(total, after.Total - before.Total);
            resolve = Math.Min(resolve, after.Resolve - before.Resolve);
        }
        Console.WriteLine($"warm: load {load:F2} ms, first calls {first:F2} ms, of those translator {total:F2} ms (looking for types and members {resolve:F2} ms)");
    }

    public static int Run(byte[] image, string[] args)
    {
        if (args.Length != 0 && args[0] == "startup")
        {
            Startup(image);
            return 0;
        }
        LoadedAssembly plugin = LoadedAssembly.Load(image);
        if (args.Length != 0 && args[0].StartsWith("loop="))
        {
            LoadedAssembly.SetLoop(int.Parse(args[0].AsSpan(5)));
            args = args[1..];
        }
#if THREADS
        if (args.Length == 1 && args[0] == "gcstress")
        {
            Func<int, int> Get(string type, string name) => plugin.CreateDelegate<Func<int, int>>("Plugins." + type, name);
            Func<int, int> loop = Get("Basics", "Loop"), sort = Get("Bench", "Sort"), objects = Get("Bench", "Objects"), virt = Get("Bench", "Virtual"), fib = Get("Basics", "Fib");
            Func<byte[], byte[], int, int> arguments = plugin.CreateDelegate<Func<byte[], byte[], int, int>>("Plugins.Bench", "Arguments");
            static byte[] Filled(int value) { byte[] array = new byte[24]; array.AsSpan().Fill((byte)value); return array; }
            bool PassArguments()
            {
                for (int i = 0; i < 100_000; i++)
                    if (arguments(Filled(i), Filled(i + 1), i) != 48)
                        return false;
                return true;
            }
            (int, int, int, int, int) right = (loop(2_000_000), sort(20_000), objects(20_000), virt(50_000), fib(20));
            for (int mode = 1; mode < 3; mode++)
            {
                LoadedAssembly.SetLoop(mode);
                bool stop = false, ok = true;
                int rounds = 0;
                Thread worker = new Thread(() =>
                {
                    while (!Volatile.Read(ref stop))
                    {
                        ok &= (loop(2_000_000), sort(20_000), objects(20_000), virt(50_000), fib(20)) == right;
                        ok &= PassArguments();
                        rounds++;
                    }
                });
                worker.Start();
                double longest = 0;
                int collections = 0;
                for (Stopwatch time = Stopwatch.StartNew(); time.ElapsedMilliseconds < 3000; collections++)
                {
                    long start = Stopwatch.GetTimestamp();
                    GC.Collect(collections % 3);
                    longest = Math.Max(longest, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    Thread.Sleep(1);
                }
                Volatile.Write(ref stop, true);
                worker.Join();
                Console.WriteLine($"mode {mode}: {(ok ? "ok" : "WRONG RESULTS")}, {rounds} rounds, {collections} collections, the longest took {longest:F2} ms");
            }
            return 0;
        }
#endif
        if (args.Length == 2 && args[0] == "random")
        {
            // The results of a file made with gen-random.py, to compare with those of another runtime.
            LoadedAssembly other = LoadedAssembly.Load(System.IO.File.ReadAllBytes(args[1]));
            var run = other.CreateDelegate<Func<int, int, int, long>>("Plugins.RandomFunctions", "Run");
            System.Text.StringBuilder text = new();
            for (int n = 0; ; n++)
                foreach ((int a, int b) in new[] { (0, 0), (1, 2), (-7, 300), (123456, -98765), (int.MinValue, -1) })
                {
                    string result;
                    try { result = run(n, a, b).ToString(); }
                    catch (Exception e) { result = e.GetType().Name; }
                    if (result == "-123456789")
                    {
                        Console.Write(text.ToString());
                        return 0;
                    }
                    text.Append($"F{n}({a}, {b}) {result}\n");
                }
        }
        if (args.Length == 1 && args[0] == "random")
        {
            var run = plugin.CreateDelegate<Func<int, int, int, long>>("Plugins.RandomFunctions", "Run");
            int wrong = 0, runs = 0;
            (int, int)[] inputs = { (0, 0), (1, 2), (-7, 300), (123456, -98765), (int.MinValue, -1) };
            for (int mode = 1; mode < 3; mode++)
            {
                LoadedAssembly.SetLoop(mode);
                for (int n = 0; n < Plugins.RandomFunctions.Count; n++)
                    foreach ((int a, int b) in inputs)
                    {
                        string Result(Func<int, int, int, long> f)
                        {
                            try { return f(n, a, b).ToString(); }
                            catch (Exception e) { return e.GetType().Name; }
                        }
                        string wanted = Result(Plugins.RandomFunctions.Run), actual = Result(run);
                        runs++;
                        if (wanted != actual && ++wrong <= 12)
                            Console.WriteLine($"mode {mode}: F{n}({a}, {b}) gives {actual} instead of {wanted}");
                    }
            }
            Console.WriteLine($"random: {runs} runs, {wrong} wrong");
            return wrong == 0 ? 0 : 1;
        }
        if (args.Length != 0 && args[0] == "compare")
        {
            string[] names = { "C switch", "C goto" };
            Func<int, int> Get(string type, string name) => plugin.CreateDelegate<Func<int, int>>("Plugins." + type, name);
            Func<int, double> mandel = plugin.CreateDelegate<Func<int, double>>("Plugins.Basics", "Mandel");
            Func<int, int, int> add = plugin.CreateDelegate<Func<int, int, int>>("Plugins.Basics", "Add");
            (string, int, Func<int, int>)[] tests =
            {
                ("loop", 2_000_000, Get("Basics", "Loop")), ("primes", 500_000, Get("Basics", "Primes")), ("fib", 24, Get("Basics", "Fib")), ("mandel", 100, n => (int)mandel(n)),
                ("sort", 50_000, Get("Bench", "Sort")), ("objects", 200_000, Get("Bench", "Objects")), ("virtual", 500_000, Get("Bench", "Virtual")), ("delegate", 500_000, Get("Bench", "Delegate")), ("structs", 200_000, Get("Bench", "Structs")), ("host", 200_000, Get("Bench", "Host")),
                ("calls in", 300_000, n => { int sum = 0; for (int i = 0; i < n; i++) sum = add(sum, i); return sum; }),
            };
            Console.WriteLine("ms       " + string.Concat(names.Select(n => $"{n,13}")));
            // "compare <test> <mode> <rounds>": only that one, for a profiler.
            int onlyMode = args.Length > 2 ? int.Parse(args[2]) - 1 : -1, rounds = args.Length > 3 ? int.Parse(args[3]) : s_rounds;
            foreach ((string name, int n, Func<int, int> f) in tests)
            {
                if (args.Length > 1 && args[1] != name.Replace(" ", ""))
                    continue;
                // The variants take turns, so that a busy moment of the computer does not count against one of them.
                double[] best = new double[names.Length];
                int[] results = new int[names.Length];
                Array.Fill(best, double.MaxValue);
                for (int round = 0; round < rounds; round++)
                    for (int mode = 0; mode < names.Length; mode++)
                    {
                        if (onlyMode >= 0 && mode != onlyMode)
                            continue;
                        LoadedAssembly.SetLoop(mode + 1);
                        long start = Stopwatch.GetTimestamp();
                        results[mode] = f(n);
                        best[mode] = Math.Min(best[mode], Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    }
                Console.WriteLine($"{name,-9}" + string.Concat(best.Select(b => $"{b,13:F2}")) + (onlyMode >= 0 || results.All(r => r == results[0]) ? "" : " DIFFERENT RESULTS"));
            }
            return 0;
        }
        if (args.Length == 1 && args[0] == "bench")
        {
            Func<int, int> Get(string name) => plugin.CreateDelegate<Func<int, int>>("Plugins.Basics", name);
            Time("loop", Loop, Get("Loop"), 5_000_000);
            Time("primes", Primes, Get("Primes"), 1_000_000);
            Time("fib", Fib, Get("Fib"), 27);
            Time("mandel", Mandel, plugin.CreateDelegate<Func<int, double>>("Plugins.Basics", "Mandel"), 200);
            Func<int, int, int> add = plugin.CreateDelegate<Func<int, int, int>>("Plugins.Basics", "Add");
            Time("calls in", n => { int sum = 0; for (int i = 0; i < n; i++) sum = add(sum, i); return sum; },
                n => { int sum = 0; for (int i = 0; i < n; i++) sum = add(sum, i); return sum; }, 1_000_000);
            return 0;
        }
        if (args.Length == 1 && args[0] == "wide")
        {
            // What else C# compiles to. Not all of it works yet.
            foreach ((string name, string output) in new[]
            {
                ("PluginList", "3,2,1"), ("LinqOnPluginTypes", "1,2,3"), ("LinqToArray", "3"), ("Iterator", "0,1,4,9"), ("Interpolated", "n=5 f=1.5 s=x"),
                ("StringSwitch", "two"), ("Record", "Point { X = 1, Y = 2, Sum = 3 } True 3"), ("RecordStruct", "True"), ("Async", "7"), ("DictionaryOfPlugin", "b2"),
                ("DictionaryLoop", "a=1,b=2,"), ("PluginDelegate", "9"), ("Multicast", "2"), ("StructList", "5"), ("StructLoop", "570 True 4"), ("StructKeys", "bFalse1a3b"), ("StructGC", "0"), ("StructNullable", "False 8"), ("StructTuple", "12"), ("StructDelegate", "11"), ("EnumToString", "Fast"), ("GenericConstraint", "4"),
                ("DefaultInterface", "hi x"), ("TypeName", "Node"), ("SpanSum", "6"), ("Lock", "1"), ("DecimalMath", "3.5"), ("ExceptionText", "True"),
                ("Tuples", "1b"), ("StringBuilder", "a1"), ("Ranges", "bc"), ("Goto", "10"), ("Nullable", "5 True"), ("Arrays2D", "7"), ("Cast", "65 A -1 255"),
            })
                Check(name, () => plugin.Invoke("Plugins.Wide", name), output);
            Console.WriteLine($"{s_failures} do not work.");
            return 0;
        }
        s_filter = args.Length == 1 ? args[0] : null;

        // 1. Static methods.
        Check("throwing calls", () => plugin.Invoke("Plugins.Bench", "Throwing", 9), 3333333);
        Check("no allocations", () =>
        {
            Func<int, int> steady = plugin.CreateDelegate<Func<int, int>>("Plugins.Bench", "Steady");
            Func<int, int, int> add = plugin.CreateDelegate<Func<int, int, int>>("Plugins.Basics", "Add");
            long Allocated(int n)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                steady(n);
                for (int i = 0; i < n; i++)
                    add(i, n);
                return GC.GetAllocatedBytesForCurrentThread() - before;
            }
            Allocated(10);
            Allocated(10);
            long few = Allocated(10), many = Allocated(2010), fewer = Allocated(10);
            Console.WriteLine($"allocated: {few} {many} {fewer}");
            return many - few;
        }, 0L);
        Check("static delegate", () => plugin.Invoke("Plugins.CallKinds", "StaticDelegate"), "5 subtract");
        Check("struct delegate", () => plugin.Invoke("Plugins.CallKinds", "StructDelegate"), "6 counter");
        Check("struct results", () => plugin.Invoke("Plugins.CallKinds", "StructResult"), "n1 2 n2 3 label label");
        Check("deep recursion", () => plugin.Invoke("Plugins.CallKinds", "Recursion"), "5000 3000 deep bottom");
        Check("pointers", () => plugin.Invoke("Plugins.CallKinds", "Pointers"), "42 42 9900");
        Check("plugin delegates", () => plugin.Invoke("Plugins.CallKinds", "PluginDelegates"), "5 6 8 t1 t2 11 12");
        Check("plugin multicast", () => plugin.Invoke("Plugins.CallKinds", "Multicast"), "9 121 fail 121");
        Check("constrained calls", () => plugin.Invoke("Plugins.CallKinds", "Constrained"), "t1 named 1 t2 named 2 2 2 True");
        Check("boxed shared code", () => plugin.Invoke("Plugins.CallKinds", "Boxed"), "v:1 v:2 2");
        Check("conversions", () => plugin.Invoke("Plugins.CallKinds", "Conversions"), "2 Green 7 True True 7 False 3");
        Check("nullables", () => plugin.Invoke("Plugins.CallKinds", "Nullables"), "True 5 5 5 False 0 9 200 5 [] empty 0TrueFalseTrue");
        Check("store of a wrong element", () => plugin.Invoke("Plugins.CallKinds", "Store"), "kept mismatch");
        Check("calls from the app", () =>
        {
            string Thrown(Action action)
            {
                try { action(); return "nothing"; }
                catch (InvalidOperationException e) { return e.Message; }
            }
            var subtract = (Func<int, int, int>)plugin.Invoke("Plugins.CallKinds", "GetStatic");
            var add = (Func<int, int>)plugin.Invoke("Plugins.CallKinds", "GetStruct");
            var make = (Func<int, Game.Labeled>)plugin.Invoke("Plugins.CallKinds", "GetMake");
            var labels = (Game.ILabels)plugin.Invoke("Plugins.CallKinds", "GetLabels");
            var deep = (Func<int, int>)plugin.Invoke("Plugins.CallKinds", "GetDeep");
            return string.Join(" ", subtract(7, 2), add(3), make(1), labels.Label(2), deep(5000),
                Thrown(() => subtract(-1, 0)), Thrown(() => add(-1)), Thrown(() => make(-1)), Thrown(() => labels.Label(-1)), Thrown(() => deep(-1)));
        }, "5 6 n1 2 n2 3 5000 subtract counter label label deep");
        Check("add", () => plugin.Invoke("Plugins.Basics", "Add", 2, 3), 5);
        Check("loop", () => plugin.Invoke("Plugins.Basics", "Loop", 1000), Loop(1000));
        Check("primes", () => plugin.Invoke("Plugins.Basics", "Primes", 1000), 168);
        Check("fib", () => plugin.Invoke("Plugins.Basics", "Fib", 15), 610);
        Check("mixed", () => plugin.Invoke("Plugins.Basics", "Mixed", 10L, 3f, (byte)250, 'x'), "39 150 4xy");

        // 2. Calls in both directions.
        Check("hello", () => plugin.Invoke("Plugins.Calls", "Hello", "app"), null);
        Check("delegate", () => plugin.CreateDelegate<Func<int, int, int>>("Plugins.Basics", "Add")(20, 22), 42);
        Check("callback", () => plugin.Invoke("Plugins.Calls", "Twice", (Func<int, int>)(x => x * 3), 5), 45);
        Check("closure", () => ((Func<int, int>)plugin.Invoke("Plugins.Calls", "MakeAdder", 10)!)(5), 15);
        Check("linq", () => new[] { 1, 2, 3 }.Select((Func<int, int>)plugin.Invoke("Plugins.Calls", "MakeAdder", 10)!).Sum(), 36);
        Check("collections", () => plugin.Invoke("Plugins.Calls", "Collections"), "item4,item3,item2,item1,item0,2two1");
        Check("sum", () => plugin.Invoke("Plugins.Calls", "SumOf", new int[] { 1, 2, 3 }), 6);
        Check("table", () => plugin.Invoke("Plugins.Calls", "Table", 4), 16);

        Check("ref and out", () => plugin.Invoke("Plugins.Calls", "References"), "12 True 43");

        // 3. Types of the plugin.
        App app = new();
        Check("interface", () =>
        {
            IPlugin instance = (IPlugin)plugin.CreateInstance("Plugins.MyPlugin");
            instance.Start(app);
            app.Tick!(5);
            ((IDisposable)instance).Dispose();
            return $"{instance.Name} {instance.Update(10)} {instance.Scale(0.5f)} {string.Join(",", app._log)}";
        }, "my-plugin#1 25 3.5 started circle 1,tick 5,disposed");
        Check("object", () =>
        {
            object instance = plugin.CreateInstance("Plugins.MyPlugin");
            return $"{instance} {instance.GetHashCode()} {instance.Equals(instance)} {instance is IPlugin} {instance is IHost} {instance.GetType() == plugin.GetType("Plugins.MyPlugin")}";
        }, "MyPlugin!z4 1234 True True False True");
        Check("subclass", () => ((Entity)plugin.CreateInstance("Plugins.Monster")).Report(), "entity 42 monster 107 damage 80");

        Check("same interface as a compiled type", () =>
        {
            IPlugin[] plugins = [new BuiltInPlugin(), (IPlugin)plugin.CreateInstance("Plugins.MyPlugin")];
            string all = "";
            foreach (IPlugin p in plugins)
                all += p.Name.Split('#')[0] + " " + p.Update(1) + ",";
            return all;
        }, "built-in -1,my-plugin 2,");

        // 4. Exceptions and GC.
        Check("throw", () =>
        {
            try
            {
                plugin.CreateDelegate<Action<int>>("Plugins.Errors", "Throw")(7);
                return "nothing";
            }
            catch (Exception e)
            {
                return e.Message;
            }
        }, "plugin error 7");
        Check("throw host type", () =>
        {
            // Again and again, as the first call takes another way in. The stack has the values of earlier calls.
            Action throwHost = plugin.CreateDelegate<Action>("Plugins.Errors", "ThrowHost");
            for (int i = 0; i < 20; i++)
            {
                FillStack(i);
                string trace = null;
                try { throwHost(); } catch (Exception e) { trace = e.ToString(); }
                if (string.IsNullOrEmpty(trace))
                    throw new Exception("An exception got lost.");
            }
            try
            {
                plugin.CreateDelegate<Action>("Plugins.Errors", "ThrowHost")();
                return "nothing";
            }
            catch (InvalidOperationException e)
            {
                return e.Message;
            }
        }, "from the plugin");
        Check("catch", () => plugin.Invoke("Plugins.Errors", "CatchHost", (Action)(() => throw new InvalidOperationException("from the app"))), "caught from the app");
        Check("filters 1", () => plugin.Invoke("Plugins.Errors", "Filters", 1), "one,inner,,f1,f2,f1,");
        Check("filters 2", () => plugin.Invoke("Plugins.Errors", "Filters", 2), "filter,two,inner,outer2,f1,f2,f1,f1,");
        Check("filters 3", () => plugin.Invoke("Plugins.Errors", "Filters", 3), "filter,inner,outer3,f1,f2,f1,f1,f1,");
        Check("runtime errors", () => plugin.Invoke("Plugins.Errors", "Runtime"), "range,null,zero,cast,overflow");
        int expected = 0;
        for (int i = 0; i < 2000; i++)
            expected += i + i.ToString().Length;
        Check("gc", () => plugin.Invoke("Plugins.Memory", "Collect", 2000), expected);
        Check("gc keeps objects of the plugin", () =>
        {
            Entity[] all = new Entity[100];
            for (int i = 0; i < all.Length; i++)
                all[i] = (Entity)plugin.CreateInstance("Plugins.Monster");
            GC.Collect();
            byte[][] garbage = new byte[100][];
            for (int i = 0; i < 1000; i++)
                garbage[i % 100] = new byte[1000];
            return all.All(e => e.Report() == "entity 42 monster 107 damage 80");
        }, true);

#if THREADS
        Check("threads", () =>
        {
            Func<int, int> work = plugin.CreateDelegate<Func<int, int>>("Plugins.Threads", "Work");
            int[] results = new int[4];
            Thread[] threads = new Thread[results.Length];
            for (int i = 0; i < threads.Length; i++)
            {
                int index = i;
                threads[i] = new Thread(() => results[index] = work(100_000));
                threads[i].Start();
            }
            for (int i = 0; i < 20; i++)
                GC.Collect();
            foreach (Thread thread in threads)
                thread.Join();
            return string.Join(",", results) + " " + plugin.Invoke("Plugins.Threads", "get_Count");
        }, "150000,150000,150000,150000 400000");
#endif

        Console.WriteLine(s_failures == 0 ? "All passed." : $"{s_failures} failed.");
        return s_failures;
    }
}
#endif
