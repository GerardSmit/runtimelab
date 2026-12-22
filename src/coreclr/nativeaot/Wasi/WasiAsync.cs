// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The async functions of the component model, for WebAssembly imports that the application or its generated bindings
// declare. The implementation is WasiAsyncEventLoop in CoreLib. System.Net.Http and System.Console, which can't reference
// this package, compile this file too, with an internal class. WASI_LIBRARY makes it public here.

#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace System.Runtime.InteropServices.Wasi
{
    /// <summary>Connects the async functions of the WebAssembly component model to tasks.</summary>
    /// <remarks>
    /// The application needs <c>WasiVersion=p3</c>. Elsewhere the methods throw <see cref="PlatformNotSupportedException"/>.
    /// </remarks>
#if WASI_LIBRARY
    public static class WasiAsync
#else
    internal static class WasiAsync
#endif
    {
#pragma warning disable CA1823 // Unused field: the attributes of the accessors below use it.
        private const string EventLoop = "System.Threading.WasiAsyncEventLoop, System.Private.CoreLib";
#pragma warning restore CA1823

        // The switch of the event loop in CoreLib. Each method tests it itself: the compiler only removes code behind the
        // switch in the same method, and applications for other WASI versions must not get the imports of the event loop.
        [FeatureSwitchDefinition("System.Threading.WasiAsyncEventLoop.IsSupported")]
        private static bool IsSupported => AppContext.TryGetSwitch("System.Threading.WasiAsyncEventLoop.IsSupported", out bool isSupported) && isSupported;

        private static PlatformNotSupportedException NotSupported() => new("WasiAsync needs WASI preview 3 (WasiVersion=p3).");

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
            if (!IsSupported)
            {
                throw NotSupported();
            }

            return AwaitSubtask(null, status, cancellationToken);

            [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "AwaitSubtask")]
            static extern Task AwaitSubtask([UnsafeAccessorType(EventLoop)] object? type, int status, CancellationToken cancellationToken);
        }

        /// <summary>Runs a method as an async export. Return the result from the "[async-lift]" export.</summary>
        /// <param name="start">Starts the method. The token is cancelled when the caller cancels the call.</param>
        /// <param name="returnResult">The "[task-return]" function of the export, which hands the result to the caller.</param>
        /// <param name="afterReturn">What the export still has to do after it returned the result, such as writing a stream in it.</param>
        /// <remarks>
        /// The "[callback][async-lift]" export of the function has to return <see cref="ExportCallback"/>. An exception that the
        /// method does not handle ends the component; map the ones that the caller should see to an error of the WIT result.
        /// </remarks>
        public static int Export<T>(Func<CancellationToken, Task<T>> start, Action<T> returnResult, Func<T, Task>? afterReturn = null)
        {
            if (!IsSupported)
            {
                throw NotSupported();
            }

            return StartExport(null, start, returnResult, afterReturn);

            [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "StartExport")]
            static extern int StartExport([UnsafeAccessorType(EventLoop)] object? type, Func<CancellationToken, Task<T>> start, Action<T> returnResult, Func<T, Task>? afterReturn);
        }

        /// <summary>Runs a method without a result as an async export, see <see cref="Export{T}" />.</summary>
        public static int Export(Func<CancellationToken, Task> start, Action returnResult)
        {
            if (!IsSupported)
            {
                throw NotSupported();
            }

            return StartExport(null, start, returnResult);

            [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "StartExport")]
            static extern int StartExport([UnsafeAccessorType(EventLoop)] object? type, Func<CancellationToken, Task> start, Action returnResult);
        }

        /// <summary>Goes on with an async export after an event. The "[callback][async-lift]" export passes its arguments and returns the result.</summary>
        public static int ExportCallback(int code, int waitable, int payload)
        {
            if (!IsSupported)
            {
                throw NotSupported();
            }

            return ContinueExport(null, code, waitable, payload);

            [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ContinueExport")]
            static extern int ContinueExport([UnsafeAccessorType(EventLoop)] object? type, int code, int waitable, int payload);
        }

        /// <summary>Returns a stream that reads from the readable end of a <c>stream&lt;u8&gt;</c>, and owns it.</summary>
        /// <param name="handle">The readable end.</param>
        /// <param name="read">The "[async-lower][stream-read-N]" function: the end, the buffer and its size.</param>
        /// <param name="cancelRead">The "[stream-cancel-read-N]" function.</param>
        /// <param name="dropReadable">The "[stream-drop-readable-N]" function.</param>
        public static Stream OpenRead(int handle, Func<int, nint, int, int> read, Func<int, int> cancelRead, Action<int> dropReadable)
        {
            if (!IsSupported)
            {
                throw NotSupported();
            }

            return OpenReadStream(null, handle, read, cancelRead, dropReadable);

            [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "OpenReadStream")]
            static extern Stream OpenReadStream([UnsafeAccessorType(EventLoop)] object? type, int handle, Func<int, nint, int, int> read, Func<int, int> cancelRead, Action<int> dropReadable);
        }

        /// <summary>Returns a stream that writes to the writable end of a <c>stream&lt;u8&gt;</c>, and owns it. Disposing it ends the stream.</summary>
        /// <param name="handle">The writable end.</param>
        /// <param name="write">The "[async-lower][stream-write-N]" function: the end, the buffer and its size.</param>
        /// <param name="cancelWrite">The "[stream-cancel-write-N]" function.</param>
        /// <param name="dropWritable">The "[stream-drop-writable-N]" function.</param>
        public static Stream OpenWrite(int handle, Func<int, nint, int, int> write, Func<int, int> cancelWrite, Action<int> dropWritable)
        {
            if (!IsSupported)
            {
                throw NotSupported();
            }

            return OpenWriteStream(null, handle, write, cancelWrite, dropWritable);

            [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "OpenWriteStream")]
            static extern Stream OpenWriteStream([UnsafeAccessorType(EventLoop)] object? type, int handle, Func<int, nint, int, int> write, Func<int, int> cancelWrite, Action<int> dropWritable);
        }

        /// <summary>Reads the value of a <c>future&lt;T&gt;</c>, and drops its readable end.</summary>
        /// <param name="handle">The readable end.</param>
        /// <param name="size">The size of the value in the canonical ABI.</param>
        /// <param name="lift">Reads the value from memory.</param>
        /// <param name="read">The "[async-lower][future-read-N]" function: the end and the buffer.</param>
        /// <param name="cancelRead">The "[future-cancel-read-N]" function.</param>
        /// <param name="dropReadable">The "[future-drop-readable-N]" function.</param>
        /// <param name="cancellationToken">Stops waiting for the value.</param>
        public static Task<T> ReadFuture<T>(int handle, int size, Func<nint, T> lift, Func<int, nint, int> read, Func<int, int> cancelRead, Action<int> dropReadable, CancellationToken cancellationToken = default)
        {
            if (!IsSupported)
            {
                throw NotSupported();
            }

            return ReadFuture(null, handle, size, lift, read, cancelRead, dropReadable, cancellationToken);

            [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ReadFuture")]
            static extern Task<T> ReadFuture([UnsafeAccessorType(EventLoop)] object? type, int handle, int size, Func<nint, T> lift, Func<int, nint, int> read, Func<int, int> cancelRead, Action<int> dropReadable, CancellationToken cancellationToken);
        }

        /// <summary>Completes a <c>future&lt;T&gt;</c> with a value, and drops its writable end.</summary>
        /// <param name="handle">The writable end.</param>
        /// <param name="size">The size of the value in the canonical ABI.</param>
        /// <param name="lower">Writes the value to memory.</param>
        /// <param name="write">The "[async-lower][future-write-N]" function: the end and the buffer.</param>
        /// <param name="cancelWrite">The "[future-cancel-write-N]" function.</param>
        /// <param name="dropWritable">The "[future-drop-writable-N]" function.</param>
        /// <returns>Whether the other side took the value: it can drop its end instead.</returns>
        /// <remarks>This can't be cancelled: the component model traps when a future ends without a value.</remarks>
        public static Task<bool> WriteFuture(int handle, int size, Action<nint> lower, Func<int, nint, int> write, Func<int, int> cancelWrite, Action<int> dropWritable)
        {
            if (!IsSupported)
            {
                throw NotSupported();
            }

            return WriteFuture(null, handle, size, lower, write, cancelWrite, dropWritable);

            [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "WriteFuture")]
            static extern Task<bool> WriteFuture([UnsafeAccessorType(EventLoop)] object? type, int handle, int size, Action<nint> lower, Func<int, nint, int> write, Func<int, int> cancelWrite, Action<int> dropWritable);
        }
    }
}
