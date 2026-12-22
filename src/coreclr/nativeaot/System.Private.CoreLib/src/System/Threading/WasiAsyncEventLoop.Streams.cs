// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace System.Threading
{
    // The streams and futures of the component model as Stream and Task.
    //
    // The functions that work on a stream or future are imports of the function that has it in its type, such as
    // "[async-lower][stream-read-0]read-via-stream" of "wasi:cli/stdin", so the callers pass them as delegates.
    internal static unsafe partial class WasiAsyncEventLoop
    {
        internal static Stream OpenReadStream(int handle, Func<int, nint, int, int> read, Func<int, int> cancelRead, Action<int> dropReadable) =>
            new ComponentReadStream(handle, read, cancelRead, dropReadable);

        internal static Stream OpenWriteStream(int handle, Func<int, nint, int, int> write, Func<int, int> cancelWrite, Action<int> dropWritable) =>
            new ComponentWriteStream(handle, write, cancelWrite, dropWritable);

        internal static Task<T> ReadFuture<T>(int handle, int size, Func<nint, T> lift, Func<int, nint, int> read, Func<int, int> cancelRead, Action<int> dropReadable, CancellationToken cancellationToken) =>
            new FutureReader<T>(handle, lift, cancelRead, dropReadable, cancellationToken).Read(size, read);

        // Reads the value of a future. The read starts at once, but does not keep the task alive on its own: when nothing
        // refers to the task anymore and nothing awaits it, the read is cancelled and the readable end is dropped.
        private sealed class FutureReader<T>
        {
            private readonly int _handle;
            private readonly Func<nint, T> _lift;
            private readonly Func<int, int> _cancelRead;
            private readonly Action<int> _dropReadable;
            private readonly CancellationToken _cancellationToken;
            private nint _buffer;
            // The task, for which the owner is the state object, so that both are garbage at the same time. The weak handle
            // stays valid until the finalizer of the owner has decided.
            private WeakReference<TaskCompletionSource<T>>? _weakCompletion;
            private TaskCompletionSource<T>? _completion;

            internal FutureReader(int handle, Func<nint, T> lift, Func<int, int> cancelRead, Action<int> dropReadable, CancellationToken cancellationToken)
            {
                _handle = handle;
                _lift = lift;
                _cancelRead = cancelRead;
                _dropReadable = dropReadable;
                _cancellationToken = cancellationToken;
            }

            internal Task<T> Read(int size, Func<int, nint, int> read)
            {
                _buffer = Marshal.AllocHGlobal(size);
                Task<int> copy = AwaitRead(_handle, () => read(_handle, _buffer), _cancelRead, _cancellationToken);
                var owner = new Owner(this);
                var completion = new TaskCompletionSource<T>(owner);
                owner.Completion = completion;
                _weakCompletion = new WeakReference<TaskCompletionSource<T>>(completion, trackResurrection: true);
                if (copy.IsCompleted)
                {
                    OnCopied(copy.Result);
                }
                else
                {
                    copy.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() => OnCopied(copy.Result));
                }
                return completion.Task;
            }

            private void OnCopied(int result)
            {
                _weakCompletion!.TryGetTarget(out TaskCompletionSource<T>? completion);
                try
                {
                    if ((CopyState)(result & 0xF) == CopyState.Cancelled)
                    {
                        completion?.TrySetCanceled(_cancellationToken);
                        return;
                    }
                    // The writable end of a future cannot be dropped without a value, so there is one. It is read also when
                    // nobody wants it, since that frees its memory.
                    T value = _lift(_buffer);
                    completion?.TrySetResult(value);
                }
                catch (Exception exception)
                {
                    completion?.TrySetException(exception);
                }
                finally
                {
                    _dropReadable(_handle);
                    Marshal.FreeHGlobal(_buffer);
                    _buffer = 0;
                    _completion = null;
                }
            }

            private sealed class Owner(FutureReader<T> reader)
            {
                internal TaskCompletionSource<T>? Completion { get; set; }

                ~Owner()
                {
                    if (reader._buffer != 0)
                    {
                        // Finalizers run in the middle of other code, so the event loop does this.
                        ThreadPool.UnsafeQueueUserWorkItem(static owner => ((Owner)owner!).OnUnreachable(), this);
                    }
                }

                private void OnUnreachable()
                {
                    if (reader._buffer == 0)
                    {
                        return;
                    }
                    if (GetContinuation(Completion!.Task) is not null)
                    {
                        // Only the task refers to the code that awaits it, so this has to keep both alive.
                        reader._completion = Completion;
                        return;
                    }
                    // Completes the read, which cleans up.
                    CancelCopy(reader._handle);
                }

                [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_continuationObject")]
                private static extern ref object? GetContinuation(Task task);
            }
        }

        // Reports an exception that nothing can catch: the one of a stream or future that the application passed on, while
        // it was copied. The component model has no way to tell the other side.
        internal static void ReportException(string message, Exception exception) => Internal.Console.Error.Write($"{message} {exception}\n");

        internal static async Task<bool> WriteFuture(int handle, int size, Action<nint> lower, Func<int, nint, int> write, Func<int, int> cancelWrite, Action<int> dropWritable)
        {
            nint buffer = Marshal.AllocHGlobal(size);
            try
            {
                lower(buffer);
                int result = await AwaitCopy(write(handle, buffer), handle, cancelWrite, CancellationToken.None).ConfigureAwait(false);
                dropWritable(handle);
                return (CopyState)(result & 0xF) == CopyState.Completed;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        // An end of a "stream<u8>". An end can only do one operation at a time, and only be dropped when it does none.
        private abstract class ComponentStream : Stream
        {
            private readonly int _handle;
            private readonly Func<int, nint, int, int> _copy;
            private readonly Func<int, int> _cancel;
            private readonly Action<int> _drop;
            private bool _busy;
            private bool _disposed;

            protected ComponentStream(int handle, Func<int, nint, int, int> copy, Func<int, int> cancel, Action<int> drop)
            {
                _handle = handle;
                _copy = copy;
                _cancel = cancel;
                _drop = drop;
            }

            // An end that the application forgets to dispose. During an operation, the event loop refers to the stream.
            ~ComponentStream()
            {
                if (!_disposed)
                {
                    // Finalizers run in the middle of other code, so the event loop does this.
                    ThreadPool.UnsafeQueueUserWorkItem(static stream => ((ComponentStream)stream!).Dispose(), this);
                }
            }

            protected bool IsDisposed => _disposed;

            // Whether the other side dropped its end.
            protected bool IsEnded { get; private set; }

            // Copies from or to the buffer once. Returns the number of bytes, which is 0 when the stream ended or the
            // operation was cancelled.
            protected async ValueTask<int> CopyAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_busy)
                {
                    // Not resource strings: they are specific to this runtime.
                    throw new InvalidOperationException("The stream does not support concurrent operations.");
                }
                cancellationToken.ThrowIfCancellationRequested();

                _busy = true;
                MemoryHandle pin = buffer.Pin();
                int result;
                try
                {
                    result = await AwaitCopy(Copy(pin, buffer.Length), _handle, _cancel, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    pin.Dispose();
                    _busy = false;
                    if (_disposed)
                    {
                        _drop(_handle);
                    }
                }

                if ((CopyState)(result & 0xF) == CopyState.Dropped)
                {
                    IsEnded = true;
                }
                return result >>> 4;
            }

            private int Copy(MemoryHandle pin, int length) => _copy(_handle, (nint)pin.Pointer, length);

            protected override void Dispose(bool disposing)
            {
                if (disposing && !_disposed)
                {
                    _disposed = true;
                    if (_busy)
                    {
                        // The operation drops the end when it is done.
                        CancelCopy(_handle);
                    }
                    else
                    {
                        _drop(_handle);
                    }
                }
                base.Dispose(disposing);
            }

            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException(SR.NotSupported_UnseekableStream);
            public override long Position
            {
                get => throw new NotSupportedException(SR.NotSupported_UnseekableStream);
                set => throw new NotSupportedException(SR.NotSupported_UnseekableStream);
            }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException(SR.NotSupported_UnseekableStream);
            public override void SetLength(long value) => throw new NotSupportedException(SR.NotSupported_UnseekableStream);
            public override void Flush() { }
            public override Task FlushAsync(CancellationToken cancellationToken) =>
                cancellationToken.IsCancellationRequested ? Task.FromCanceled(cancellationToken) : Task.CompletedTask;
        }

        private sealed class ComponentReadStream : ComponentStream
        {
            internal ComponentReadStream(int handle, Func<int, nint, int, int> read, Func<int, int> cancelRead, Action<int> dropReadable)
                : base(handle, read, cancelRead, dropReadable)
            {
            }

            public override bool CanRead => !IsDisposed;
            public override bool CanWrite => false;

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                while (true)
                {
                    if (buffer.IsEmpty || (IsEnded && !IsDisposed))
                    {
                        return 0;
                    }

                    int count = await CopyAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (count != 0)
                    {
                        // Data that arrived together with a cancellation or the end is not lost.
                        return count;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    // Reading goes on after a write of 0 bytes, which only tells that the other side has data.
                }
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                ValidateBufferArguments(buffer, offset, count);
                return ReadAsync(new Memory<byte>(buffer, offset, count), cancellationToken).AsTask();
            }

            // Blocks where the event loop allows it, see WasiAsyncEventLoop.CanWait.
            public override int Read(byte[] buffer, int offset, int count) =>
                ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException(SR.NotSupported_UnwritableStream);
        }

        private sealed class ComponentWriteStream : ComponentStream
        {
            internal ComponentWriteStream(int handle, Func<int, nint, int, int> write, Func<int, int> cancelWrite, Action<int> dropWritable)
                : base(handle, write, cancelWrite, dropWritable)
            {
            }

            public override bool CanRead => false;
            // Not after the reader has closed the stream: a write then fails.
            public override bool CanWrite => !IsDisposed && !IsEnded;

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                while (!buffer.IsEmpty)
                {
                    if (IsEnded && !IsDisposed)
                    {
                        throw new IOException("The reader of the stream has closed it.");
                    }

                    int count = await CopyAsync(buffer, cancellationToken).ConfigureAwait(false);
                    buffer = buffer.Slice(count);
                    if (!buffer.IsEmpty)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                }
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                ValidateBufferArguments(buffer, offset, count);
                return WriteAsync(new ReadOnlyMemory<byte>(buffer, offset, count), cancellationToken).AsTask();
            }

            public override void Write(byte[] buffer, int offset, int count) =>
                WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException(SR.NotSupported_UnreadableStream);
        }
    }
}
