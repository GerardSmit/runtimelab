// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Threading.Tasks;

namespace System.Runtime.InteropServices.JavaScript
{
    internal static partial class JSHostImplementation
    {
        // The [JSExport] wrappers and the registration method of each assembly are WASM exports
        // which the JS side finds by name. See "interop/nativeaot.ts" in the JS runtime.
        //
        // Assemblies built with the JSExport generator of dotnet/runtime have no such exports. For those,
        // and only those, we get here and use reflection, like "JSHostImplementation.CoreCLR.cs" does.
        [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "It's kept from trimming by ModuleInitializerAttribute in the generated code.")]
        [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "It's kept from trimming by ModuleInitializerAttribute in the generated code.")]
        public static Task BindAssemblyExports(string? assemblyName)
        {
            ArgumentException.ThrowIfNullOrEmpty(assemblyName);

            Type initializerType = Assembly.Load(new AssemblyName(assemblyName))
                .GetType("System.Runtime.InteropServices.JavaScript.__GeneratedInitializer", throwOnError: true)!;
            MethodInfo registerMethod = initializerType.GetMethod("__Register_", BindingFlags.NonPublic | BindingFlags.Static, Type.EmptyTypes)
                ?? throw new MissingMethodException(initializerType.FullName, "__Register_");
            registerMethod.Invoke(null, null);
            return Task.CompletedTask;
        }

        public static unsafe JSFunctionBinding BindManagedFunction(string fullyQualifiedName, int signatureHash, ReadOnlySpan<JSMarshalerType> signatures)
        {
            var (assemblyName, nameSpace, shortClassName, methodName) = ParseFQN(fullyQualifiedName);

            var signature = GetMethodSignature(signatures, null, null);

            // The JS side uses the WASM export of the wrapper if there is one, and the method handle otherwise.
            int methodHandle = RegisterWrapperForReflectionInvoke(assemblyName, nameSpace, shortClassName, $"__Wrapper_{methodName}_{signatureHash}");
            JavaScriptImports.BindCSFunction(methodHandle, assemblyName, nameSpace, shortClassName, methodName, signatureHash, (IntPtr)signature.Header);

            FreeMethodSignatureBuffer(signature);

            return signature;
        }

        // Returns zero when the wrapper is not available to reflection.
        [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "It's kept from trimming by DynamicDependencyAttribute in the generated code.")]
        [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "It's kept from trimming by DynamicDependencyAttribute in the generated code.")]
        private static unsafe int RegisterWrapperForReflectionInvoke(string assemblyName, string nameSpace, string shortClassName, string wrapperName)
        {
            shortClassName = shortClassName.Replace('/', '+');
            string typeName = string.IsNullOrEmpty(nameSpace) ? shortClassName : $"{nameSpace}.{shortClassName}";
            MethodInfo? wrapper = Assembly.Load(new AssemblyName(assemblyName))
                .GetType(typeName)?.GetMethod(wrapperName, BindingFlags.Static | BindingFlags.NonPublic);
            if (wrapper is null)
            {
                return 0;
            }

            var ctx = JSProxyContext.CurrentThreadContext;
            int methodHandle = ctx.NextJSExportHandle++;
            ctx.JSExportByHandle[methodHandle] = (IntPtr args) =>
                wrapper.Invoke(null, new object?[] { Pointer.Box((void*)args, typeof(JSMarshalerArgument*)) });
            return methodHandle;
        }
    }
}
