using System; using System.Diagnostics; using System.Globalization; using System.Runtime.CompilerServices; using System.Threading.Tasks;
static class P
{
    const MethodImplOptions NI = MethodImplOptions.NoInlining; static int s_x; static long s_sink; static readonly Exception s_shared = new InvalidOperationException("shared");
    static void Main(string[] args)
    {
        Run("Throw.Here", n => { for (int i = 0; i < n; i++) try { Throw(i); } catch (InvalidOperationException) { s_x++; } }, args);
        Run("Throw.Depth10", n => { for (int i = 0; i < n; i++) try { Deep(10, i); } catch (InvalidOperationException) { s_x++; } }, args);
        Run("Throw.Depth50", n => { for (int i = 0; i < n; i++) try { Deep(50, i); } catch (InvalidOperationException) { s_x++; } }, args);
        Run("Throw.Finally10", n => { for (int i = 0; i < n; i++) try { DeepFinally(10, i); } catch (InvalidOperationException) { s_x++; } }, args);
        Run("Throw.Filter", n => { for (int i = 0; i < n; i++) try { Throw(i); } catch (InvalidOperationException e) when (e.Message.Length > 0) { s_x++; } }, args);
        Run("Throw.Rethrow5", n => { for (int i = 0; i < n; i++) try { Rethrow(5, i); } catch (InvalidOperationException) { s_x++; } }, args);
        Run("Throw.Async3", n => { for (int i = 0; i < n; i++) try { A(3, i).GetAwaiter().GetResult(); } catch (InvalidOperationException) { s_x++; } }, args);
        Run("Throw.ParseInt", n => { for (int i = 0; i < n; i++) try { s_x += int.Parse("12x4"); } catch (FormatException) { s_x++; } }, args);
        Run("Call.TryCatch", n => { int t = 0; for (int i = 0; i < n; i++) t += Guarded(i); s_x += t; }, args);
        Run("Call.TryFinally", n => { int t = 0; for (int i = 0; i < n; i++) t += Finally(i); s_x += t; }, args);
        Run("Call.Depth10", n => { int t = 0; for (int i = 0; i < n; i++) t += Plain(10, i); s_x += t; }, args);
        Run("Call.Using", n => { int t = 0; for (int i = 0; i < n; i++) t += Using(i); s_x += t; }, args);
        Console.WriteLine(s_x == 0 ? "" : "DONE");
    }
    static void Run(string name, Action<int> f, string[] args)
    {
        if (args.Length > 0 && !name.Contains(args[0])) return;
        int n = 1; while (true) { long t = Stopwatch.GetTimestamp(); f(n); if (Stopwatch.GetElapsedTime(t).TotalMilliseconds > 20) break; n *= 2; }
        double best = 1e99; for (int i = 0; i < 12; i++) { long t = Stopwatch.GetTimestamp(); f(n); best = Math.Min(best, Stopwatch.GetElapsedTime(t).TotalNanoseconds / n); }
        Console.WriteLine($"{name} {best.ToString("F2", CultureInfo.InvariantCulture)}");
    }
    [MethodImpl(NI)] static void Throw(int i) { if (i >= 0) throw new InvalidOperationException("x"); }
    [MethodImpl(NI)] static int Deep(int d, int i) { if (d == 0) Throw(i); return Deep(d - 1, i) + 1; }
    [MethodImpl(NI)] static int DeepFinally(int d, int i) { try { if (d == 0) Throw(i); return DeepFinally(d - 1, i) + 1; } finally { s_x++; } }
    [MethodImpl(NI)] static void Rethrow(int d, int i) { try { if (d == 0) Throw(i); else Rethrow(d - 1, i); } catch (InvalidOperationException) { s_x++; throw; } }
    static async Task<int> A(int d, int i) { if (d == 0) Throw(i); return await A(d - 1, i) + 1; }
    [MethodImpl(NI)] static int Leaf(int i) => i & 3;
    [MethodImpl(NI)] static int MayThrow(int i) { if (i < 0) throw new InvalidOperationException(); return i & 3; }
    [MethodImpl(NI)] static int Guarded(int i) { try { return MayThrow(i) + 1; } catch (InvalidOperationException) { return 0; } }
    [MethodImpl(NI)] static int Finally(int i) { try { return MayThrow(i) + 1; } finally { s_x++; } }
    [MethodImpl(NI)] static int Plain(int d, int i) => d == 0 ? MayThrow(i) : Plain(d - 1, i) + MayThrow(i);
    sealed class D : IDisposable { public void Dispose() => s_x++; }
    static readonly D s_d = new();
    [MethodImpl(NI)] static int Using(int i) { using (s_d) return MayThrow(i) + MayThrow(i + 1); }
}
