// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;

namespace System.Threading
{
    // Lets a library that runs the entry point of a single-threaded WebAssembly application inside a call of its host end
    // the blocking waits of Main. Such a call cannot wait for ever, as "app.Run()" of ASP.NET Core does: the browser and
    // WASI preview 2 have no blocking waits, and on preview 3 the host does not call into the instance again before the
    // wait is over. The servers of Microsoft.DotNet.ILCompiler.LLVM.AspNetCore set the hook.
    internal static class HostBlockingWait
    {
        // Only the build of an application with such a library turns this on. ILC takes a missing value as off.
        [FeatureSwitchDefinition("System.Threading.HostBlockingWait.IsSupported")]
        internal static bool IsSupported => AppContext.TryGetSwitch("System.Threading.HostBlockingWait.IsSupported", out bool isSupported) && isSupported;

        // Called with the task before a wait without a timeout. It can throw to end the wait, and return a method that
        // can do so later, which is called in each turn of the event loop that the wait runs.
        private static Func<Task, Action?>? s_hook;

        internal static Action? OnWait(Task task, int millisecondsTimeout) =>
            s_hook is not null && millisecondsTimeout == Timeout.Infinite ? s_hook(task) : null;
    }
}
