namespace Plugins
{
    // The whole plugin of the "Small" variant of the app, which shows what the interpreter itself costs.
    public static class Basics
    {
        public static int Fib(int n) => n < 2 ? n : Fib(n - 1) + Fib(n - 2);
    }
}
