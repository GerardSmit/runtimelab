// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;

using ILCompiler.DependencyAnalysis;
using ILCompiler.DependencyAnalysis.Llvm;
using ILCompiler.DependencyAnalysisFramework;

using Internal.JitInterface;
using Internal.TypeSystem;

namespace ILCompiler
{
    public sealed class LLVMCodegenCompilationBuilder : RyuJitCompilationBuilder
    {
        private readonly LLVMCodegenConfigProvider _config;

        public LLVMCodegenCompilationBuilder(CompilerTypeSystemContext context, CompilationModuleGroup group)
            : base(context, group, new LLVMNameMangler(new LLVMNodeMangler()))
        {
            _config = new LLVMCodegenConfigProvider(context.Target);
        }

        public override CompilationBuilder UseBackendOptions(IEnumerable<string> options)
        {
            base.UseBackendOptions(options);

            _config.SetOptions(GetBackendOptions());

            return this;
        }

        public LLVMCodegenCompilationBuilder UseNativeDebugInfo(bool emit)
        {
            _config.EmitNativeDebugInfo = emit;
            return this;
        }

        protected override RyuJitCompilation CreateCompilation(RyuJitCompilationOptions options, CorJitFlag[] jitFlags)
        {
            ObjectDataInterner interner = _metadataManager.CreateObjectInternerForAddressExposureTracking() ?? ObjectDataInterner.Null;

            var factory = new LLVMCodegenNodeFactory(_config, _context, _compilationGroup, _metadataManager, _interopStubManager, _nameMangler, _vtableSliceProvider, _dictionaryLayoutProvider, _inlinedThreadStatics, GetPreinitializationManager(), _devirtualizationManager, interner, _typeMapManager);
            // Native LLVM threads suspend cooperatively. Both standalone ILC and MSBuild
            // need the same loop polls and memory ordering, even with no codegen options.
            if (!_context.Target.IsWasm)
            {
                _ryujitOptions = [.. _ryujitOptions, new("JitGcPollLoops", "1"), new("JitOrderedVolatile", "1")];
            }
            _ryujitOptions = [.. _ryujitOptions, new("JitFatPointerMask", (_context.Target.Architecture == TargetArchitecture.Wasm32 ? 1 << 31 : 2).ToString("X"))];
            JitConfigProvider.Initialize(_context.Target, jitFlags, _ryujitOptions, _jitPath);
            _config.ValidateTarget(_context.Target);
            DependencyAnalyzerBase<NodeFactory> graph = CreateDependencyGraph(factory, new ObjectNode.ObjectNodeComparer(new CompilerComparer()));

            return new LLVMCodegenCompilation(graph, factory, [.._compilationRoots, _typeMapManager], GetILProvider(), _debugInformationProvider, _logger, _config, _inliningPolicy, _instructionSetSupport, _profileDataManager, _methodImportationErrorProvider, _readOnlyFieldPolicy, _methodLayoutAlgorithm, _fileLayoutAlgorithm, options, _parallelism, _orderFile);
        }
    }

    internal sealed class LLVMCodegenConfigProvider
    {
        private readonly string _defaultTriple;

        internal LLVMCodegenConfigProvider(TargetDetails target)
        {
            string arch = target.Architecture switch
            {
                TargetArchitecture.X86 => "i686",
                TargetArchitecture.X64 => "x86_64",
                TargetArchitecture.ARM => target.IsWindows ? "thumbv7" : "armv7",
                TargetArchitecture.ARM64 => target.IsApplePlatform ? "arm64" : "aarch64",
                TargetArchitecture.RiscV64 => "riscv64",
                TargetArchitecture.LoongArch64 => "loongarch64",
                TargetArchitecture.Wasm32 => "wasm32",
                TargetArchitecture.Wasm64 => "wasm64",
                _ => throw new PlatformNotSupportedException($"Unsupported LLVM architecture {target.Architecture}.")
            };
            string platform = target.OperatingSystem switch
            {
                TargetOS.Windows => "pc-windows-msvc",
                TargetOS.Linux when target.Abi == TargetAbi.NativeAotArmel => "unknown-linux-gnueabi",
                TargetOS.Linux when target.Architecture == TargetArchitecture.ARM => "unknown-linux-gnueabihf",
                TargetOS.Linux => "unknown-linux-gnu",
                TargetOS.OSX => "apple-macosx",
                TargetOS.MacCatalyst => "apple-ios-macabi",
                TargetOS.iOS => "apple-ios",
                TargetOS.iOSSimulator => "apple-ios-simulator",
                TargetOS.tvOS => "apple-tvos",
                TargetOS.tvOSSimulator => "apple-tvos-simulator",
                TargetOS.FreeBSD => "unknown-freebsd",
                TargetOS.NetBSD => "unknown-netbsd",
                TargetOS.OpenBSD => "unknown-openbsd",
                TargetOS.SunOS => "sun-solaris",
                TargetOS.Browser => "unknown-emscripten",
                TargetOS.Wasi => "unknown-wasip2",
                _ => throw new PlatformNotSupportedException($"Unsupported LLVM operating system {target.OperatingSystem}.")
            };
            if (target.IsWasm != (target.OperatingSystem is TargetOS.Browser or TargetOS.Wasi))
                throw new ArgumentException($"Incompatible LLVM architecture and OS: {arch}-{platform}.");

            // NAOT-LLVM: WASM keeps its historical defaults (the build integration passes the actual target).
            Target = _defaultTriple = target.IsWasm ? WasmDefaultTarget : $"{arch}-{platform}";
            ExceptionHandlingModel = target.IsWasm
                ? CorInfoLlvmEHModel.CORINFO_LLVM_EH_WASM
                : CorInfoLlvmEHModel.CORINFO_LLVM_EH_EMULATED;
        }

        // https://llvm.org/docs/LangRef.html#langref-datalayout
        // e litte endian, mangled names
        // m:e ELF mangling
        // p:32:32 pointer size 32, abi 32
        // i64:64 64 ints aligned 64
        // n:32:64 native widths
        // S128 natural alignment of stack
        private const string WasmDefaultDataLayout = "e-m:e-p:32:32-i64:64-n32:64-S128";
        private const string WasmDefaultTarget = "wasm32-unknown-emscripten";

        internal void ValidateTarget(TargetDetails target)
        {
            if (!target.IsWasm && (UseLlvmIrObjectWriter == false || ExceptionHandlingModel is not
                (CorInfoLlvmEHModel.CORINFO_LLVM_EH_EMULATED or CorInfoLlvmEHModel.CORINFO_LLVM_EH_NATIVE)))
                throw new ArgumentException("Native LLVM targets require ObjectWriter=bitcode and LlvmExceptionHandlingModel=emulated or native.");
            if (ExceptionHandlingModel == CorInfoLlvmEHModel.CORINFO_LLVM_EH_NATIVE &&
                (target.IsWasm || (target.IsWindows && target.Architecture is not (TargetArchitecture.X64 or TargetArchitecture.ARM64))))
                throw new ArgumentException("Native LLVM exception handling requires an Itanium ABI target or Windows x64/arm64.");
            if (Target.Length == 0 || !Target.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
                throw new ArgumentException($"Invalid LLVM target '{Target}'.");

            if (target.IsWasm)
            {
                DataLayout ??= WasmDefaultDataLayout;
                return;
            }

            string layout = CorInfoImpl.JitGetDataLayout(Target, _defaultTriple);
            if (DataLayout != null && DataLayout != layout)
                throw new ArgumentException($"Incompatible DataLayout for LLVM target '{Target}'. Expected '{layout}'.");
            DataLayout = layout;
        }

        internal void SetOptions(IEnumerable<KeyValuePair<string, string>> options)
        {
            bool useMusl = false;
            foreach ((string name, string value) in options)
            {
                switch (name)
                {
                    case "Target":
                        Target = value;
                        break;
                    case "Libc":
                        useMusl = value == "musl";
                        break;
                    case "DataLayout":
                        DataLayout = value;
                        break;
                    case "LlvmExceptionHandlingModel":
                        ExceptionHandlingModel = value switch
                        {
                            "cpp" => CorInfoLlvmEHModel.CORINFO_LLVM_EH_CPP,
                            "wasm" => CorInfoLlvmEHModel.CORINFO_LLVM_EH_WASM,
                            "emulated" => CorInfoLlvmEHModel.CORINFO_LLVM_EH_EMULATED,
                            "native" => CorInfoLlvmEHModel.CORINFO_LLVM_EH_NATIVE,
                            _ => throw new ArgumentException("Invalid LlvmExceptionHandlingModel value")
                        };
                        break;
                    case "MaxLlvmModuleCount":
                        MaxLlvmModuleCount = int.Parse(value);
                        if (MaxLlvmModuleCount < 1)
                        {
                            throw new ArgumentException("LLVM module count must be positive");
                        }
                        break;
                    case "ObjectWriter":
                        UseLlvmIrObjectWriter = value switch
                        {
                            "bitcode" => true,
                            "wasm" => false,
                            _ => throw new ArgumentException("Invalid ObjectWriter value")
                        };
                        break;
                    default:
                        break;
                }
            }
            if (useMusl && Target == _defaultTriple)
                Target = Target.Replace("-linux-gnu", "-linux-musl");
        }

        public string DataLayout { get; private set; }
        public string Target { get; private set; }
        public CorInfoLlvmEHModel ExceptionHandlingModel { get; private set; }

        // The number of modules (more precisely, the number of groups of types that the methods are split into). Many
        // small modules let the native build recompile only the ones that an edit changed. Zero means that the compilation
        // picks the number from the size of the app.
        public int MaxLlvmModuleCount { get; private set; }

        // Whether to emit the compiler's data and stubs as (target-independent) LLVM bitcode instead of a WASM object file.
        // Always used for non-WASM targets; "null" means "the target's default".
        public bool? UseLlvmIrObjectWriter { get; private set; }

        public bool EmitNativeDebugInfo { get; set; } = true;
    }
}
