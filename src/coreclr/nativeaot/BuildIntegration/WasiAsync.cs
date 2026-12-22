// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// TODO-LLVM: source code that the build adds to the application; remove once it is public API of the WASI library package
// (Microsoft.DotNet.ILCompiler.LLVM.Wasi). See issue #613.
// NAOT-LLVM: compiled into applications with WasiVersion=p3. The async functions of the component model, for WebAssembly
// imports that the application or its generated bindings declare. The implementation is WasiAsyncEventLoop in CoreLib.

#nullable enable

using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace System.Runtime.InteropServices.Wasi
{
    /// <summary>Connects the async functions of the WebAssembly component model to tasks.</summary>
    internal static class WasiAsync
    {
        private const string EventLoop = "System.Threading.WasiAsyncEventLoop, System.Private.CoreLib";

        /// <summary>Returns a task for a call to an async import.</summary>
        /// <param name="status">What the "[async-lower]" function of the import returned.</param>
        /// <param name="cancellationToken">Cancels the call. The function can still return when it does not support that.</param>
        /// <remarks>
        /// The memory that the call got for its parameters and its result has to stay valid and in place until the task
        /// completes: allocate it with <see cref="NativeMemory"/>, not on the stack. The result is there once the task completes
        /// successfully.
        /// </remarks>
        public static Task FromSubtask(int status, CancellationToken cancellationToken = default)
        {
            return AwaitSubtask(null, status, cancellationToken);

            [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "AwaitSubtask")]
            static extern Task AwaitSubtask([UnsafeAccessorType(EventLoop)] object? type, int status, CancellationToken cancellationToken);
        }
    }
}
