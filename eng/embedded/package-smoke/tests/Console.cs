// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The Linux ConsolePal expects a Unix terminal. Forward only test diagnostics
// to the console host and leave the test entry point and assertions intact.
using System.Runtime.InteropServices;

internal static class Console
{
#if EMBEDDED_LLVM
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void ConfigureThreadPool()
    {
        // Reserve native thread slots for the work launched by the thread pool.
        System.Threading.ThreadPool.GetMaxThreads(out _, out int ioThreads);
        System.Threading.ThreadPool.SetMaxThreads(2, ioThreads);
    }
#endif
#if SMOKE_UNHANDLED
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void RecordUnhandledException()
    {
        System.AppDomain.CurrentDomain.UnhandledException += (_, args) => WriteLine(args.ExceptionObject);
    }
#endif

    [DllImport("__Internal", EntryPoint = "smoke_write")]
    private static extern unsafe void Print(char* text, int length);

    public static unsafe void Write(string text)
    {
        if (text == null) return;
        fixed (char* data = text) Print(data, text.Length);
    }

    public static void Write(object value) => Write(value?.ToString());
    public static void Write(string format, params object[] args) => Write(string.Format(format, args));
    public static void WriteLine() => Write("\n");
    public static void WriteLine(object value) { Write(value); WriteLine(); }
    public static void WriteLine(string text) { Write(text); WriteLine(); }
    public static void WriteLine(string format, params object[] args) { Write(format, args); WriteLine(); }
}
