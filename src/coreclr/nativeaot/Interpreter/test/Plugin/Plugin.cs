using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Game;

namespace Plugins
{
    // Calls of each kind, from interpreted and from compiled code, with exceptions through them.
    public static partial class CallKinds
    {
        private struct Counter
        {
            public int First, Second;
            public int Add(int n) => n < 0 ? throw new InvalidOperationException("counter") : First + Second + n;
        }

        private sealed class Labels : ILabels
        {
            public Labeled Label(int n) => Make(n);
        }

        private static int Subtract(int a, int b) => a < 0 ? throw new InvalidOperationException("subtract") : a - b;

        public static Labeled Make(int n) => n < 0 ? throw new InvalidOperationException("label") : new Labeled { Name = "n" + n, Numbers = new[] { n, 1 } };

        private static int Deep(int n) => n == 0 ? 0 : n == -1000 ? throw new InvalidOperationException("deep") : 1 + Deep(n - 1);

        private static string Thrown(Action action)
        {
            try { action(); return "nothing"; }
            catch (InvalidOperationException e) { return e.Message; }
        }

        public static string StaticDelegate()
        {
            Func<int, int, int> f = Subtract;
            return f(7, 2) + " " + Thrown(() => f(-1, 0));
        }

        public static string StructDelegate()
        {
            Func<int, int> f = new Counter { First = 1, Second = 2 }.Add;
            return f(3) + " " + Thrown(() => f(-1));
        }

        public static string StructResult()
        {
            Func<int, Labeled> f = Make;
            ILabels labels = new Labels();
            Labeled first = f(1), second = labels.Label(2);
            for (int i = 0; i < 2000; i++)
                if (f(i).ToString() != "n" + i + " " + (i + 1))
                    return "wrong at " + i;
            GC.Collect();
            return first + " " + second + " " + Thrown(() => f(-1)) + " " + Thrown(() => labels.Label(-1));
        }

        public static string Recursion()
        {
            Func<int, int> f = Deep;
            return Deep(5000) + " " + f(3000) + " " + Thrown(() => Deep(-1)) + " " + Thrown(() => ThrowAt(2000));
        }

        private static int ThrowAt(int n) => n == 0 ? throw new InvalidOperationException("bottom") : ThrowAt(n - 1) + 1;

        public static Func<int, int, int> GetStatic() => Subtract;
        public static Func<int, int> GetStruct() => new Counter { First = 1, Second = 2 }.Add;
        public static Func<int, Labeled> GetMake() => Make;
        public static ILabels GetLabels() => new Labels();
        public static Func<int, int> GetDeep() => Deep;
    }

    // Calls and conversions that the loop does itself. Each result is what .NET gives.
    public static unsafe partial class CallKinds
    {
        private delegate int Binary(int a, int b);
        private delegate int Step(int x);
        private delegate string Text();

        private struct Plain
        {
            public int Count;
        }

        private struct Named
        {
            public int Count;
            public override string ToString() => "named " + ++Count;
        }

        private sealed class Log
        {
            public string Entries = "";

            public int One(int x) { Entries += "1"; GC.Collect(); return x + 1; }
            public int Two(int x) { Entries += "2"; return x * 2; }
            public int Fail(int x) => throw new InvalidOperationException("fail " + Entries);
        }

        private static int Twice(int x) => x * 2;

        public static string Pointers()
        {
            delegate*<int, int> interpreted = &Twice;
            delegate*<int, int, int> compiled = &Game.Ops.Add;
            int sum = 0;
            for (int i = 0; i < 100; i++)
                sum = compiled(sum, interpreted(i));
            GC.Collect();
            return interpreted(21) + " " + compiled(40, 2) + " " + sum;
        }

        public static string PluginDelegates()
        {
            Binary add = Game.Ops.Add;
            Step total = new Game.Accumulator { Total = 5 }.Add;
            Text text = new Game.Tally { Name = "t" }.ToString;
            Step tally = new Game.Tally { Count = 10 }.Add;
            string first = text();
            GC.Collect();
            return add(2, 3) + " " + total(1) + " " + total(2) + " " + first + " " + text() + " " + tally(1) + " " + tally(1);
        }

        public static string Multicast()
        {
            Log log = new Log();
            Step steps = log.One;
            steps += log.Two;
            steps += Twice;
            steps += Game.Ops.Square;
            int result = steps(3);
            Step failing = log.One;
            failing += log.Fail;
            failing += log.Two;
            string thrown = "nothing";
            try { failing(1); }
            catch (InvalidOperationException e) { thrown = e.Message; }
            return result + " " + log.Entries + " " + thrown;
        }

        private static string Show<T>(ref T value) => value.ToString();

        public static string Constrained()
        {
            Game.Tally tally = new Game.Tally { Name = "t" };
            Named named = new Named();
            Plain plain = new Plain();
            string first = Show(ref tally) + " " + Show(ref named);
            GC.Collect();
            string second = Show(ref tally) + " " + Show(ref named);
            return first + " " + second + " " + tally.Count + " " + named.Count + " " + Show(ref plain).EndsWith("Plain");
        }

        public static string Boxed()
        {
            Game.Holder<string> holder = new Game.Holder<string> { Value = "v" };
            string first = holder.Next();
            GC.Collect();
            return first + " " + holder.Next() + " " + holder.Count;
        }

        public static string Conversions()
        {
            object hue = Game.Hue.Blue, number = 1;
            int? some = 7, none = null;
            object boxedSome = some, boxedNone = none;
            GC.Collect();
            int? back = (int?)boxedSome, empty = (int?)boxedNone, fromHue = 3;
            return (int)hue + " " + (Game.Hue)number + " " + boxedSome + " " + (boxedNone == null) + " " + back.HasValue + " " + back + " " + empty.HasValue + " " + fromHue;
        }

        public static string Nullables()
        {
            int? some = new int?(5), none = new int?();
            byte? small = 200;
            string thrown = "nothing";
            try { thrown = none.Value.ToString(); }
            catch (InvalidOperationException) { thrown = "empty"; }
            return some.HasValue + " " + some.Value + " " + some.GetValueOrDefault() + " " + some.GetValueOrDefault(9) + " " + none.HasValue + " " +
                none.GetValueOrDefault() + " " + none.GetValueOrDefault(9) + " " + small.Value + " " + some.ToString() + " [" + none.ToString() + "] " + thrown + " " + none.GetHashCode() + none.Equals(null) + none.Equals(5) + some.Equals(5);
        }

        public static string Store()
        {
            object[] strings = new string[2];
            strings[0] = "kept";
            strings[1] = null;
            GC.Collect();
            try
            {
                strings[1] = new object();
                return "stored";
            }
            catch (ArrayTypeMismatchException)
            {
                return strings[0] + " mismatch";
            }
        }
    }

    public static class Basics
    {
        public static int Add(int a, int b) => a + b;

        public static int Loop(int count)
        {
            int sum = 0;
            for (int i = 0; i < count; i++)
                sum += (i * 3) ^ (sum >> 1);
            return sum;
        }

        public static int Primes(int limit)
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

        public static int Fib(int n) => n < 2 ? n : Fib(n - 1) + Fib(n - 2);

        public static double Mandel(int size)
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

        public static string Mixed(long big, float f, byte small, char c)
        {
            long l = big * 3 - 1;
            double d = f / 2.0;
            byte wrapped = (byte)(small + 10);
            switch (small % 3)
            {
                case 0: l++; break;
                case 1: l += 10; break;
                case 2: l += 100; break;
            }
            return l.ToString() + " " + ((int)(d * 100)).ToString() + " " + wrapped.ToString() + c.ToString() + (big > 5 ? "y" : "n");
        }
    }

    public class BenchShape { public int Side; public virtual int Area() => 0; }
    public class BenchSquare : BenchShape
    {
        public int Next(int n) => n + Side;
        public override int Area() => Side * Side;
    }
    public class BenchHalf : BenchShape { public override int Area() => Side * Side / 2; }

    public static class Bench
    {
        // The app passes arrays that nothing else refers to.
        public static int Arguments(byte[] a, byte[] b, int value)
        {
            for (int i = 0; i < a.Length; i++)
                if (a[i] != (byte)value || b[i] != (byte)(value + 1))
                    return -1;
            return a.Length + b.Length;
        }

        public static int Sort(int count)
        {
            int[] data = new int[count];
            uint seed = 1;
            for (int i = 0; i < count; i++)
                data[i] = (int)((seed = seed * 1664525 + 1013904223) >> 8);
            Quick(data, 0, count - 1);
            return data[count / 2];
        }

        private static void Quick(int[] a, int low, int high)
        {
            while (low < high)
            {
                int i = low, j = high, pivot = a[(low + high) / 2];
                while (i <= j)
                {
                    while (a[i] < pivot) i++;
                    while (a[j] > pivot) j--;
                    if (i <= j)
                    {
                        int t = a[i]; a[i] = a[j]; a[j] = t;
                        i++; j--;
                    }
                }
                Quick(a, low, j);
                low = i;
            }
        }

        // Allocations and stores of references.
        public static int Objects(int count)
        {
            int sum = 0;
            for (int round = 0; round < count / 100; round++)
            {
                Node head = null;
                for (int i = 0; i < 100; i++)
                    head = new Node { Next = head };
                for (Node n = head; n != null; n = n.Next)
                    sum++;
            }
            return sum;
        }

        private struct Vector { public float X, Y, Z, W; }
        private struct Body { public Vector Position, Speed; public int Id; }

        private static Vector Plus(Vector a, Vector b) { a.X += b.X; a.Y += b.Y; a.Z += b.Z; a.W += b.W; return a; }

        public static int Structs(int count)
        {
            Body[] bodies = new Body[16];
            for (int i = 0; i < bodies.Length; i++)
                bodies[i] = new Body { Id = i, Speed = new Vector { X = 1, Y = 2, Z = i } };
            for (int i = 0; i < count; i++)
            {
                Body body = bodies[i & 15];
                body.Position = Plus(body.Position, body.Speed);
                bodies[i & 15] = body;
            }
            return (int)(bodies[3].Position.X + bodies[3].Position.Z) + bodies[5].Id;
        }

        public static int Delegate(int count)
        {
            Func<int, int> next = new BenchSquare { Side = 1 }.Next;
            int sum = 0;
            for (int i = 0; i < count; i++)
                sum = next(sum);
            return sum;
        }

        public static int Virtual(int count)
        {
            BenchShape[] shapes = { new BenchSquare { Side = 3 }, new BenchHalf { Side = 4 } };
            int sum = 0;
            for (int i = 0; i < count; i++)
                sum += shapes[i & 1].Area();
            return sum;
        }

        // Calls from the loop to compiled code that throws, for each way to call it.
        private static int Thrown<TException>(System.Action action) where TException : System.Exception
        {
            try { action(); return 0; } catch (TException) { return 1; }
        }

        public static int Throwing(int n)
        {
            List<int> list = new List<int> { 1 };
            IList<int> items = list;
            string text = null;
            int length = -n, sum = 0;
            for (int i = 0; i < 3; i++)
            {
                try { sum += list[n]; } catch (System.ArgumentOutOfRangeException) { sum += 1; }
                try { sum += items[n]; } catch (System.ArgumentOutOfRangeException) { sum += 10; }
                try { sum += new int[length].Length; } catch (System.OverflowException) { sum += 100; }
                try { sum += text.Trim().Length; } catch (System.NullReferenceException) { sum += 1000; }
                sum += 10000 * Thrown<System.ArgumentOutOfRangeException>(() => list.RemoveAt(n));
                try { sum += list[n]; } catch (System.ArgumentOutOfRangeException) when (i > 5) { sum += 7; } catch (System.Exception) { sum += 100000; } finally { sum += 1000000; }
            }
            return sum;
        }

        private static bool Same<T>(T a, T b) where T : System.IEquatable<T> => a.Equals(b);

        // Nothing in the loop may allocate.
        public static int Steady(int count)
        {
            List<int> list = new List<int> { 1, 2, 3, 4 };
            IList<int> items = list;
            BenchShape shape = new BenchSquare { Side = 2 };
            int sum = 0;
            for (int i = 0; i < count; i++)
            {
                sum += list[i & 3] + items[1] + shape.Area() + items.Count;
                if (Same(sum, i)) sum++;
                if (shape is BenchSquare square) sum += square.Side;
            }
            return sum;
        }

        // Calls of compiled code.
        public static int Host(int count)
        {
            List<int> list = new List<int>();
            for (int i = 0; i < count; i++)
                list.Add(i);
            int sum = 0;
            for (int i = 0; i < list.Count; i++)
                sum ^= list[i];
            return sum;
        }
    }

    public static class Calls
    {
        public static void Hello(string name) => Console.WriteLine("Hello from interpreted code, " + name + "!");
        public static int Twice(Func<int, int> f, int x) => f(f(x));
        public static Func<int, int> MakeAdder(int n) => x => x + n;
        public static string Collections()
        {
            List<string> list = new List<string>();
            for (int i = 0; i < 5; i++)
                list.Add("item" + i.ToString());
            list.Reverse();
            string all = "";
            foreach (string s in list)
                all += s + ",";
            Dictionary<string, object> map = new Dictionary<string, object>();
            map["a"] = 1;
            map["b"] = "two";
            return all + map.Count.ToString() + map["b"] + (int)map["a"];
        }
        public static string References()
        {
            int value = 5;
            System.Threading.Interlocked.Add(ref value, 7);
            bool parsed = int.TryParse("43", out int result);
            return value.ToString() + " " + parsed.ToString() + " " + result.ToString();
        }
        public static int SumOf(int[] values)
        {
            int sum = 0;
            foreach (int v in values) sum += v;
            return sum;
        }
        public static int Table(int i)
        {
            int[] table = { 1, 2, 4, 8, 16, 32 };
            return table[i];
        }
    }

    public class Node { public Node Next; public string Value; public int[] Payload; }

    public static class Memory
    {
        // The only references to the nodes are in the frame of this method, while the GC runs.
        public static int Collect(int count)
        {
            Node head = null;
            for (int i = 0; i < count; i++)
            {
                Node node = new Node { Next = head, Value = i.ToString(), Payload = new int[16] };
                node.Payload[3] = i;
                head = node;
                if (i % 100 == 0)
                    GC.Collect();
            }
            GC.Collect();
            GC.WaitForPendingFinalizers();
            int sum = 0;
            for (Node n = head; n != null; n = n.Next)
                sum += n.Payload[3] + n.Value.Length;
            return sum;
        }
    }

    public class PluginException : Exception
    {
        public int Code;
        public PluginException(int code) : base("plugin error " + code.ToString()) => Code = code;
    }

    public static class Errors
    {
        public static string Log = "";
        public static void Throw(int code) { try { throw new PluginException(code); } finally { Log += "f1,"; } }
        public static void ThrowHost() => throw new InvalidOperationException("from the plugin");
        public static string CatchHost(Action bad)
        {
            try { bad(); return "none"; }
            catch (ArgumentException e) { return "arg " + e.Message; }
            catch (InvalidOperationException e) { return "caught " + e.Message; }
            finally { Log += "f2,"; }
        }
        public static string Filters(int x)
        {
            string log = "";
            try
            {
                try { Throw(x); }
                catch (PluginException e) when (e.Code == 1) { log += "one,"; }
                catch (PluginException e) when (Check(e, ref log)) { log += "two,"; throw; }
                finally { log += "inner,"; }
            }
            catch (PluginException e) { log += "outer" + e.Code.ToString(); }
            return log + "," + Log;
        }
        private static bool Check(PluginException e, ref string log) { log += "filter,"; return e.Code == 2; }
        public static string Runtime()
        {
            string log = "";
            try { int[] a = new int[2]; a[int.Parse("5")] = 1; } catch (IndexOutOfRangeException) { log += "range,"; }
            try { string s = null; log += s.Length.ToString(); } catch (NullReferenceException) { log += "null,"; }
            try { int zero = int.Parse("0"); log += (5 / zero).ToString(); } catch (DivideByZeroException) { log += "zero,"; }
            try { object o = "s"; log += ((int[])o).Length.ToString(); } catch (InvalidCastException) { log += "cast,"; }
            try { int big = int.MaxValue; checked { big += log.Length; } } catch (OverflowException) { log += "overflow"; }
            return log;
        }
    }

    public interface IShape { float Area(); }
    public struct Square : IShape { public float Side; public float Area() => Side * Side; }
    public class Circle : IShape { public float R; public float Area() => R * R * 3; public override string ToString() => "circle " + ((int)R).ToString(); }
    public class Pair<A, B> { public A First; public B Second; public Pair(A a, B b) { First = a; Second = b; } public C Pick<C>(Func<A, B, C> f) => f(First, Second); }
    public enum Mode { Off, Slow = 5, Fast = 10 }

    public class MyPlugin : IPlugin, IComparable<MyPlugin>, IDisposable
    {
        private static int s_instances;
        private static readonly string s_prefix = "my";
        private IHost _host;
        private int _ticks;
        private readonly List<IShape> _shapes = new List<IShape>();
        public int Order = 3;

        public MyPlugin() { s_instances++; _shapes.Add(new Square { Side = 2 }); _shapes.Add(new Circle { R = 1 }); }
        public string Name => s_prefix + "-plugin#" + s_instances.ToString();
        public int Update(int frame) => frame * 2 + _ticks;
        public float Scale(float value)
        {
            float total = 0;
            foreach (IShape shape in _shapes) total += shape.Area();
            return total * value;
        }
        public void Start(IHost host) { _host = host; host.Tick += OnTick; host.Log("started " + _shapes[1].ToString()); }
        private void OnTick(int n) { _ticks += n; _host.Log("tick " + n.ToString()); }
        public int CompareTo(MyPlugin other) => Order - other.Order;
        public void Dispose() => _host.Log("disposed");
        public override string ToString() => "MyPlugin!" + new Pair<int, string>(4, "z").Pick((a, b) => b + a.ToString());
        public override int GetHashCode() => 1234;
    }

    public class Monster : Entity
    {
        private int _health = 100;
        private object _tag = new int[] { 7 };
        private Mode _mode = Mode.Fast;
        public Monster() : base(42) { Position = new Vector2(3, 4) + new Vector2(3, 4); }
        public override int Damage(int amount) { _health -= amount * (int)_mode / 5; return _health; }
        public override string Describe() => base.Describe() + " monster " + ((int)Position.Length()).ToString() + ((int[])_tag)[0].ToString();
    }

    public static class Threads
    {
        public static int Counter;
        public static int Count => Counter;
        public static int Work(int n)
        {
            int sum = 0;
            for (int i = 0; i < n; i++)
            {
                object[] garbage = new object[8];
                garbage[1] = i;
                sum += (int)garbage[1] & 3;
                System.Threading.Interlocked.Increment(ref Counter);
            }
            return sum;
        }
    }

    public record Point(int X, int Y) { public int Sum => X + Y; }
    public record struct Size(int W, int H);
    public delegate int Transform(int x);
    public interface IGreeter { string Who { get; } string Greet() => "hi " + Who; }
    public class Greeter : IGreeter { public string Who => "x"; }

    /// <summary>More of C#, each in its own method.</summary>
    public static class Wide
    {
        private static List<Node> Nodes() => new List<Node> { new Node { Value = "3" }, new Node { Value = "2" }, new Node { Value = "1" } };
        public static string PluginList() { string all = ""; foreach (Node n in Nodes()) all += (all == "" ? "" : ",") + n.Value; return all; }
        public static string LinqOnPluginTypes() => string.Join(",", Nodes().OrderBy(n => n.Value).Select(n => n.Value));
        public static string LinqToArray() { Node[] nodes = Nodes().Where(n => n.Value != "").ToArray(); return nodes.Length.ToString(); }
        private static IEnumerable<int> Squares(int n) { for (int i = 0; i < n; i++) yield return i * i; }
        public static string Iterator() { string all = ""; foreach (int i in Squares(4)) all += (all == "" ? "" : ",") + i.ToString(); return all; }
        public static string Interpolated() { int n = 5; double f = 1.5; string s = "x"; return $"n={n} f={f} s={s}"; }
        public static string StringSwitch() { switch ("b" + "") { case "a": return "one"; case "b": return "two"; default: return "other"; } }
        public static string Record() { Point p = new Point(1, 2); return p.ToString() + " " + (p == new Point(1, 2)).ToString() + " " + (p with { Y = 1, X = 2 }).Sum.ToString(); }
        public static string RecordStruct() => (new Size(1, 2) == new Size(1, 2)).ToString();
        private static async Task<int> Work() { await Task.Yield(); return 7; }
        private static async Task<int> Completed() { int x = await Task.FromResult(3); return x + 4; }
        public static string Async() => Completed().Result.ToString();
        public static string DictionaryOfPlugin() { Dictionary<string, Node> d = new Dictionary<string, Node>(); d["b"] = new Node { Value = "b2" }; return d["b"].Value; }
        public static string DictionaryLoop() { Dictionary<string, object> d = new Dictionary<string, object> { ["a"] = 1, ["b"] = 2 }; string all = ""; foreach (KeyValuePair<string, object> p in d) all += p.Key + "=" + p.Value + ","; return all; }
        public static string PluginDelegate() { Transform t = x => x * x; return t(3).ToString(); }
        public static string Multicast() { int n = 0; Action a = () => n++; a += () => n++; a(); return n.ToString(); }
        public static string StructList() { List<Size> sizes = new List<Size>(); sizes.Add(new Size(5, 6)); return sizes[0].W.ToString(); }
        public static string StructLoop()
        {
            List<Size> sizes = new List<Size>();
            for (int i = 0; i < 20; i++) sizes.Add(new Size(i, 2 * i));
            int sum = 0;
            foreach (Size size in sizes) sum += size.H;
            IEnumerable<Size> all = sizes.ToArray();
            foreach (Size size in all) sum += size.W;
            return sum + " " + sizes.Contains(new Size(3, 6)) + " " + sizes.IndexOf(new Size(4, 8));
        }
        public static string StructKeys()
        {
            Dictionary<Size, string> names = new Dictionary<Size, string> { [new Size(1, 2)] = "a", [new Size(3, 4)] = "b" };
            string text = names[new Size(3, 4)] + names.ContainsKey(new Size(5, 6));
            foreach (KeyValuePair<Size, string> pair in names) text += pair.Key.W + pair.Value;
            return text;
        }
        private struct Mixed { public int A; public string B; public long C; public object D, E; public int F; }
        public static string StructGC()
        {
            // The only references to these strings are in the structs of an array and of a list.
            Mixed[] array = new Mixed[500];
            List<Mixed> list = new List<Mixed>();
            for (int i = 0; i < array.Length; i++)
            {
                Mixed mixed = new Mixed { A = i, B = "b" + i, C = 1L << 40, D = "d" + i, E = new int[] { i }, F = -i };
                array[i] = mixed;
                list.Add(mixed);
            }
            for (int i = 0; i < 20; i++) { object garbage = new object[2000]; GC.Collect(); garbage = new string('x', 5000); }
            int wrong = 0;
            for (int i = 0; i < array.Length; i++)
            {
                Mixed mixed = list[i];
                if (array[i].B != "b" + i || (string)array[i].D != "d" + i || ((int[])array[i].E)[0] != i || array[i].F != -i || array[i].C != 1L << 40) wrong++;
                if (mixed.B != "b" + i || (string)mixed.D != "d" + i || ((int[])mixed.E)[0] != i || mixed.A != i) wrong++;
            }
            return wrong.ToString();
        }
        public static string StructNullable() { Size? none = null, some = new Size(7, 8); return none.HasValue + " " + some.Value.H; }
        public static string StructTuple() { (Size, int) pair = (new Size(1, 9), 3); return (pair.Item1.H + pair.Item2).ToString(); }
        public static string StructDelegate() { Func<Size, int> width = s => s.W; return width(new Size(11, 0)).ToString(); }
        public static string EnumToString() => Mode.Fast.ToString();
        private static float AreaOf<T>(T shape) where T : IShape => shape.Area();
        public static string GenericConstraint() => ((int)AreaOf(new Square { Side = 2 })).ToString();
        public static string DefaultInterface() => ((IGreeter)new Greeter()).Greet();
        public static string TypeName() => new Node().GetType().Name;
        public static string SpanSum() { ReadOnlySpan<int> span = new int[] { 1, 2, 3 }; int sum = 0; foreach (int i in span) sum += i; return sum.ToString(); }
        private static readonly object s_lock = new object();
        public static string Lock() { int n = 0; lock (s_lock) n++; return n.ToString(); }
        public static string DecimalMath() => (1.5m + 2.0m).ToString();
        public static string ExceptionText() { try { throw new PluginException(1); } catch (Exception e) { return e.ToString().Contains("plugin error 1").ToString(); } }
        public static string Tuples() { (int, string) t = (1, "b"); return t.Item1.ToString() + t.Item2; }
        public static string StringBuilder() => new StringBuilder().Append('a').Append(1).ToString();
        public static string Ranges() => "abcd"[1..3];
        public static string Goto() { int i = 0; again: i++; if (i < 10) goto again; return i.ToString(); }
        public static string Nullable() { int? x = 5; int? y = null; return x.Value.ToString() + " " + (y == null).ToString(); }
        public static string Arrays2D() { int[,] grid = new int[3, 3]; grid[1, 2] = 7; return grid[1, 2].ToString(); }
        public static string Cast() { int i = 65; char c = (char)i; sbyte s = unchecked((sbyte)255); byte b = unchecked((byte)s); return i.ToString() + " " + c.ToString() + " " + s.ToString() + " " + b.ToString(); }
    }
}
