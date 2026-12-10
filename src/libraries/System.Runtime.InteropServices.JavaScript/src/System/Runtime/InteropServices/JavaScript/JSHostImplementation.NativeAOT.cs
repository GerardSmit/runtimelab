// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading.Tasks;

namespace System.Runtime.InteropServices.JavaScript
{
    internal static partial class JSHostImplementation
    {
        // The [JSExport] wrappers and the registration method of each assembly are WASM exports
        // which the JS side finds by name. See "interop/nativeaot.ts" in the JS runtime.
        public static Task BindAssemblyExports(string? assemblyName)
        {
            throw new PlatformNotSupportedException();
        }

        public static unsafe JSFunctionBinding BindManagedFunction(string fullyQualifiedName, int signatureHash, ReadOnlySpan<JSMarshalerType> signatures)
        {
            var (assemblyName, nameSpace, shortClassName, methodName) = ParseFQN(fullyQualifiedName);

            var signature = GetMethodSignature(signatures, null, null);

            // There is no method handle, the JS side uses the WASM export of the wrapper instead.
            JavaScriptImports.BindCSFunction(IntPtr.Zero, assemblyName, nameSpace, shortClassName, methodName, signatureHash, (IntPtr)signature.Header);

            FreeMethodSignatureBuffer(signature);

            return signature;
        }
    }
}
