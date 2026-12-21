// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.DotNet.XHarness.TestRunners.Common;
using Microsoft.DotNet.XHarness.TestRunners.Xunit;

public class WasmTestRunner : WasmApplicationEntryPoint
{
    protected int MaxParallelThreadsFromArg { get; set; }
    protected override int? MaxParallelThreads => RunInParallel ? MaxParallelThreadsFromArg : base.MaxParallelThreads;

#if TARGET_WASI
    public static int Main(string[] args)
    {
#if SINGLE_FILE_TEST_RUNNER
        // NAOT-LLVM: write the result XML to a file instead of to stdout.
        WasiTestResultsFile.Install();
#endif
        // SAFETY: To be audited
        unsafe
        {
            return PollWasiEventLoopUntilResolved((Thread)null!, MainAsync(args));
        }

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "PollWasiEventLoopUntilResolved")]
        static unsafe extern T PollWasiEventLoopUntilResolved<T>(Thread t, Task<T> mainTask);
    }


#else
    public static Task<int> Main(string[] args)
    {
        return MainAsync(args);
    }
#endif

#if !SINGLE_FILE_TEST_RUNNER
    // WASM-TODO: workaround for https://github.com/dotnet/runtime/issues/122972
    protected override IEnumerable<TestAssemblyInfo> GetTestAssemblies()
    {
        AssemblyName an = new AssemblyName(Path.GetFileNameWithoutExtension(TestAssembly));
        Assembly assembly = Assembly.Load(an);
        return new[] { new TestAssemblyInfo(assembly, TestAssembly) };
    }
#endif

    public static async Task<int> MainAsync(string[] args)
    {
        int index = 0;

        var runner = new WasmTestRunner();
#if SINGLE_FILE_TEST_RUNNER
        // TODO-LLVM: the Mono-targeted runner is reused for NativeAOT through SINGLE_FILE_TEST_RUNNER branches; remove once the runner supports single-file tests natively. See issue #412.
        // This runner is also used for NativeAOT testing, which defines SINGLE_FILE_TEST_RUNNER.
        // NAOT-LLVM: xunit takes this for a file name and loads the assembly named by the file name
        // without its extension, so "System.Runtime.Tests" would load "System.Runtime".
        runner.TestAssembly = typeof(WasmTestRunner).Assembly.GetName().Name + ".dll";
#else
        if (args.Length == 0)
        {
            Console.WriteLine($"No args given");
            return -1;
        }

        runner.TestAssembly = args[index++];
#endif

        var excludedTraits = new List<string>();
        var includedTraits = new List<string>();
        var includedNamespaces = new List<string>();
        var includedClasses = new List<string>();
        var includedMethods = new List<string>();
        var untilFailed = false;

        for (int i = index; i < args.Length; i++)
        {
            var option = args[i];
            switch (option)
            {
                case "-notrait":
                    excludedTraits.Add(args[i + 1]);
                    i++;
                    break;
                case "-trait":
                    includedTraits.Add(args[i + 1]);
                    i++;
                    break;
                case "-namespace":
                    includedNamespaces.Add(args[i + 1]);
                    i++;
                    break;
                case "-class":
                    includedClasses.Add(args[i + 1]);
                    i++;
                    break;
                case "-method":
                    includedMethods.Add(args[i + 1]);
                    i++;
                    break;
                case "-untilFailed":
                    untilFailed = true;
                    break;
                case "-threads":
                    runner.IsThreadless = false;
                    break;
                case "-parallelThreads":
                    runner.MaxParallelThreadsFromArg = Math.Max(1, int.Parse(args[i + 1]));
                    runner.RunInParallel = runner.MaxParallelThreadsFromArg > 1;
                    i++;
                    break;
                case "-verbosity":
                    runner.MinimumLogLevel = Enum.Parse<MinimumLogLevel>(args[i + 1]);
                    i++;
                    break;
                default:
                    throw new ArgumentException($"Invalid argument '{option}'.");
            }
        }

        runner.ExcludedTraits = excludedTraits;
        runner.IncludedTraits = includedTraits;
        runner.IncludedNamespaces = includedNamespaces;
        runner.IncludedClasses = includedClasses;
        runner.IncludedMethods = includedMethods;

#if !SINGLE_FILE_TEST_RUNNER
        if (OperatingSystem.IsBrowser())
        {
            await Task.Yield();
        }
#endif

        var res = 0;
        do
        {
            res = await runner.Run();
        }
        while(res == 0 && untilFailed);

        return res;
    }

#if SINGLE_FILE_TEST_RUNNER
    protected override IEnumerable<TestAssemblyInfo> GetTestAssemblies()
        => new[] { new TestAssemblyInfo(typeof(WasmTestRunner).Assembly, TestAssembly) };
#endif

    public override Task RunAsync()
    {
        if (RunInParallel)
            Console.WriteLine($"Running in parallel with {MaxParallelThreads} threads.");

        return base.RunAsync();
    }
}
