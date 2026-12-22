// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers;
using System.IO;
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

        internal static async Task<T> ReadFuture<T>(int handle, int size, Func<nint, T> lift, Func<int, nint, int> read, Func<int, int> cancelRead, Action<int> dropReadable, CancellationToken cancellationToken)
        {
            nint buffer = Marshal.AllocHGlobal(size);
            try
            {
                int result = await AwaitCopy(read(handle, buffer), handle, cancelRead, cancellationToken).ConfigureAwait(false);
                if ((CopyState)(result & 0xF) == CopyState.Cancelled)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
                // The writable end of a future cannot be dropped without a value, so there is one.
                return lift(buffer);
            }
            finally
            {
                dropReadable(handle);
                Marshal.FreeHGlobal(buffer);
            }
        }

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
