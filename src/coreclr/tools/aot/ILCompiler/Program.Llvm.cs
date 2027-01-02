// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.CommandLine;

using ILCompiler.DependencyAnalysis;
using ILCompiler.DependencyAnalysis.Llvm;

using Internal.IL;
using Internal.JitInterface;
using Internal.TypeSystem;

namespace ILCompiler
{
    internal partial class Program
    {
        private void InitializeLlvmCompilationOptions(CompilerTypeSystemContext context)
        {
            if (!context.Target.IsLlvmCodegen)
                return;

            LlvmMethodLevelVirtualUnwindModel? virtualUnwindModel = Get(_command.LlvmMethodLevelVirtualUnwindModel);
            bool stackTracesEnabled = Get(_command.StackTraceData) switch
            {
                null or "none" => false,
                "frames" => true,
                "lines" => true,
                _ => throw new CommandLineException($"Unknown stack trace data: {Get(_command.StackTraceData)}"),
            };

            // NAOT-LLVM: WASI has no native virtual unwind API, so the native model would produce empty stack traces.
            if (context.Target.OperatingSystem == TargetOS.Wasi && stackTracesEnabled &&
                virtualUnwindModel == LlvmMethodLevelVirtualUnwindModel.Native)
            {
                throw new CommandLineException(
                    "The 'native' method-level virtual unwind model is not supported on WASI with stack traces enabled: " +
                    "WASI has no native virtual unwind API. Use 'precise' (the default) or disable stack trace data.");
            }

            context.InitializeLlvmCompilationOptions(
                virtualUnwindModel,
                stackTracesEnabled,
                Get(_command.StackTraceData) == "lines",
                Get(_command.WasmGlobalBase));
            // TODO-LLVM: pass Int128 by value by default once the whole test matrix passes with it.
            bool int128ByValue = false;
            bool console = false, hardwareIntrinsics = true;
            foreach (string option in Get(_command.CodegenOptions))
            {
                if (option.Equals("LlvmInt128ByValue=1", System.StringComparison.OrdinalIgnoreCase))
                    int128ByValue = true;
                if (option.Equals("LlvmConsole=horizon", System.StringComparison.OrdinalIgnoreCase))
                    context.LlvmAlignUnwindPointers = context.Target.Architecture == TargetArchitecture.ARM &&
                        context.LlvmMethodLevelVirtualUnwindModel == LlvmMethodLevelVirtualUnwindModel.Precise;
                if (option.StartsWith("LlvmConsole=", System.StringComparison.OrdinalIgnoreCase))
                    console = true;
                if (option.Equals("EnableHWIntrinsic=0", System.StringComparison.OrdinalIgnoreCase))
                    hardwareIntrinsics = false;
            }
            context.LlvmInt128ByValue = int128ByValue;
            context.LlvmPairedSingles = context.Target.Architecture == TargetArchitecture.PowerPC && console && hardwareIntrinsics;
            context.LlvmStructClassifier = LlvmStructClassifiers.Create(context.Target, int128ByValue);
        }

        // A closed-world embedded image without the type loader ("Internal.Runtime.EmbeddedStaticTypes") omits the
        // lookup tables that only the type loader reads. On a console whose type data is writable,
        // "Internal.Runtime.EmbeddedInlineTypeCache" also keeps the RuntimeType cache in the MethodTable itself.
        private MetadataManagerOptions GetLlvmMetadataOptions(CompilerTypeSystemContext context, Dictionary<string, bool> switches)
        {
            if (!switches.TryGetValue("Internal.Runtime.EmbeddedStaticTypes", out bool enabled) || !enabled)
                return default;

            string[] codegenOptions = Get(_command.CodegenOptions);
            if (!context.Target.IsLlvmCodegen || !System.Array.Exists(codegenOptions, o => o.StartsWith("LlvmConsole=", System.StringComparison.Ordinal)) ||
                Get(_command.ReflectionData) != "none" || Get(_command.ScanReflection))
                throw new CommandLineException("EmbeddedStaticTypes requires an LLVM console backend and --reflectiondata:none without --scanreflection.");

            foreach (string assembly in new[] { "System.Private.TypeLoader", "System.Private.Reflection.Execution" })
            {
                if (context.InputFilePaths.ContainsKey(assembly) || context.ReferenceFilePaths.ContainsKey(assembly) ||
                    System.Array.Exists(Get(_command.InitAssemblies), a => assembly.Equals(a, System.StringComparison.OrdinalIgnoreCase)))
                    throw new CommandLineException($"EmbeddedStaticTypes cannot include {assembly}.");
            }

            if (switches.GetValueOrDefault("Internal.Runtime.EmbeddedInlineTypeCache"))
            {
                // Only the DS keeps its MethodTables in writable memory.
                if (!System.Array.Exists(codegenOptions, o => o == "LlvmConsole=nds"))
                    throw new CommandLineException("EmbeddedInlineTypeCache requires a console whose type data is writable (nds).");
                context.InlineTypeCache = true;
            }
            return MetadataManagerOptions.OmitTypeLoaderLookups;
        }

        private PluginRootProvider _pluginRoots;

        // For assemblies that are loaded at run time. They run in the interpreter, which needs a GC that scans the
        // stack conservatively.
        private void AddPluginRoots(CompilerTypeSystemContext context, List<ICompilationRootProvider> compilationRoots)
        {
            string[] plugins = Get(_command.Plugins), api = Get(_command.PluginApi);
            if (plugins.Length == 0 && api.Length == 0)
                return;
            if (!context.Target.IsLlvmCodegen)
                throw new CommandLineException("--plugin and --pluginapi need the LLVM code generator.");

            _pluginRoots = new PluginRootProvider(context, plugins, api, context.InputFilePaths.Values);
            compilationRoots.Add(_pluginRoots);
        }

        private DevirtualizationManager AllowPlugins(DevirtualizationManager manager) => _pluginRoots?.Extend(manager) ?? manager;

        private static void AddInternalLlvmFeatureSwitches(CompilerTypeSystemContext context, Dictionary<string, bool> featureSwitches)
        {
            if (!context.Target.IsLlvmCodegen)
                return;

            featureSwitches["Internal.Runtime.PreciseVirtualUnwind"] =
                context.LlvmMethodLevelVirtualUnwindModel == LlvmMethodLevelVirtualUnwindModel.Precise;

            // Only the build of a WASI preview 3 application turns this switch on. Without a value, the code for preview 3
            // would stay, and hosts of other versions reject its imports.
            featureSwitches.TryAdd("System.Threading.WasiAsyncEventLoop.IsSupported", false);

            // Only the build of an application with an ASP.NET Core server for WebAssembly turns this switch on.
            featureSwitches.TryAdd("System.Threading.HostBlockingWait.IsSupported", false);
        }

        private static void AddInternalLlvmSubstitutions(CompilerTypeSystemContext context, ref BodyAndFieldSubstitutions substitutions)
        {
            if (!context.Target.IsLlvmCodegen)
                return;

            TypeDesc targetType = context.SystemModule.GetType("System.Runtime"u8, "PreciseVirtualUnwindInfo"u8);
            MethodDesc target = targetType.GetKnownMethod("GetUnwindInfoViaAbsoluteValueLimit"u8, null);
            uint value = LlvmMethodPreciseVirtualUnwindInfoNode.GetUnwindInfoViaAbsoluteValueLimit(context);
            BodySubstitution substitution = BodySubstitution.Create((int)value);

            Dictionary<MethodDesc, BodySubstitution> addedSubstitutions = new() { [target] = substitution };
            substitutions.AppendFrom(new BodyAndFieldSubstitutions(addedSubstitutions, []));
        }
    }

    internal partial class ILCompilerRootCommand
    {
        public Option<LlvmMethodLevelVirtualUnwindModel?> LlvmMethodLevelVirtualUnwindModel { get; } =
            new("--llvm-method-level-virtual-unwind-model", "--wasm-method-level-virtual-unwind-model") { Description = "LLVM method-level virtual unwind model override" };
        public Option<uint> WasmGlobalBase { get; } =
            new("--wasm-global-base") { Description = "WASM global base value" };

        public Option<string[]> Plugins { get; } =
            new("--plugin") { DefaultValueFactory = _ => System.Array.Empty<string>(), Description = "Assembly that the app loads at run time: keep what it uses" };
        public Option<string[]> PluginApi { get; } =
            new("--pluginapi") { DefaultValueFactory = _ => System.Array.Empty<string>(), Description = "Name of an assembly of the app whose public API assemblies loaded at run time can use" };

        private void InitializeLlvmOptions()
        {
            Options.Add(Plugins);
            Options.Add(PluginApi);
            Options.Add(LlvmMethodLevelVirtualUnwindModel);
            Options.Add(WasmGlobalBase);
        }
    }
}
