// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace System.Runtime.InteropServices.Wasi
{
    /// <summary>The functions of the component model for a <c>stream</c> or <c>future</c> type.</summary>
    /// <remarks>For generated code, which has a class for each such type.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
#if WASI_LIBRARY
    public
#endif
    abstract class WitChannel
    {
        /// <summary>Creates both ends: the readable one is in the low half of the result.</summary>
        public abstract long Create();

        /// <summary>Starts to read into a buffer.</summary>
        public abstract int Read(int handle, nint buffer, int count);

        /// <summary>Starts to write from a buffer.</summary>
        public abstract int Write(int handle, nint buffer, int count);

        /// <summary>Cancels a read.</summary>
        public abstract int CancelRead(int handle);

        /// <summary>Cancels a write.</summary>
        public abstract int CancelWrite(int handle);

        /// <summary>Drops the readable end.</summary>
        public abstract void DropReadable(int handle);

        /// <summary>Drops the writable end.</summary>
        public abstract void DropWritable(int handle);

        /// <summary>Returns the received end of a <c>stream&lt;u8&gt;</c>.</summary>
        public Stream ReceiveBytes(int handle) => WasiAsync.OpenRead(handle, Read, CancelRead, DropReadable);

        // The event loop in CoreLib. Only the bindings of async functions use it, which need WASI preview 3.
#pragma warning disable CA1823 // Unused field: the attributes of the accessors below use it.
        private const string EventLoop = "System.Threading.WasiAsyncEventLoop, System.Private.CoreLib";
#pragma warning restore CA1823

        internal static Task AwaitSubtask(int status, CancellationToken cancellationToken, Action notStarted)
        {
            return AwaitSubtask(null, status, cancellationToken, notStarted);

            [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "AwaitSubtask")]
            static extern Task AwaitSubtask([UnsafeAccessorType(EventLoop)] object? type, int status, CancellationToken cancellationToken, Action? notStarted);
        }

        internal static Task<int> AwaitCopy(int status, int handle, Func<int, int> cancel, CancellationToken cancellationToken)
        {
            return AwaitCopy(null, status, handle, cancel, cancellationToken);

            [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "AwaitCopy")]
            static extern Task<int> AwaitCopy([UnsafeAccessorType(EventLoop)] object? type, int status, int handle, Func<int, int> cancel, CancellationToken cancellationToken);
        }

        internal static Task<int> AwaitRead(int handle, Func<int> read, Func<int, int> cancel, CancellationToken cancellationToken)
        {
            return AwaitRead(null, handle, read, cancel, cancellationToken);

            [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "AwaitRead")]
            static extern Task<int> AwaitRead([UnsafeAccessorType(EventLoop)] object? type, int handle, Func<int> read, Func<int, int> cancel, CancellationToken cancellationToken);
        }

        internal static void CancelCopy(int handle)
        {
            CancelCopy(null, handle);

            [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "CancelCopy")]
            static extern void CancelCopy([UnsafeAccessorType(EventLoop)] object? type, int handle);
        }

        internal static void ReportException(string message, Exception exception)
        {
            ReportException(null, message, exception);

            [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ReportException")]
            static extern void ReportException([UnsafeAccessorType(EventLoop)] object? type, string message, Exception exception);
        }

        // The state in the result of a copy. The number of elements is in the bits above the low 4.
        internal static bool IsDropped(int result) => (result & 0xF) == 1;
        internal static bool IsCancelled(int result) => (result & 0xF) == 2;
        internal static int GetCount(int result) => result >>> 4;
    }

    /// <summary>The functions of the component model for a <c>stream</c> or <c>future</c> type, and the layout of its element.</summary>
    /// <remarks>For generated code.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
#if WASI_LIBRARY
    public
#endif
    abstract class WitChannel<T> : WitChannel
    {
        /// <summary>The size of an element in the canonical ABI.</summary>
        public abstract int Size { get; }

        // TODO-LLVM: only reads of other streams are started again when their export ends; remove once wasmtime 48 is out
        // of use, since 51.0.0 does not need that for any. See issue #681.
        /// <summary>Whether it is a stream of plain numbers, which the host copies as they are.</summary>
        public virtual bool HasNumbers => false;

        /// <summary>Reads an element, and frees its memory. Throws the error of a <c>future&lt;result&lt;_, E&gt;&gt;</c>.</summary>
        public abstract T Lift(nint source);

        /// <summary>Writes an element.</summary>
        public abstract void Lower(T value, nint target, ref WitScope scope);

        /// <summary>Writes the exception of a task as the error of a <c>future&lt;result&lt;_, E&gt;&gt;</c>, if it is one.</summary>
        public virtual bool TryLowerError(Exception exception, nint target, ref WitScope scope) => false;

        /// <summary>Returns the received end of a <c>stream</c>.</summary>
        public IAsyncEnumerable<T> ReceiveItems(int handle) => new WitItems<T>(this, handle);

        /// <summary>Returns the received end of a <c>future</c>.</summary>
        public Task<T> ReceiveValue(int handle) =>
            WasiAsync.ReadFuture(handle, Math.Max(Size, 1), Lift, (handle, buffer) => Read(handle, buffer, 1), CancelRead, DropReadable);
    }

    // The elements of a stream that the component received. Dropping the end does not need the enumeration: the finalizer
    // does that for a stream that nobody enumerates.
    internal sealed class WitItems<T> : IAsyncEnumerable<T>, IAsyncEnumerator<T>
    {
        // How much a read or write takes at most, unless a single element is larger.
        private const int BufferSize = 1024;

        private readonly WitChannel<T> _channel;
        private readonly int _handle;
        private readonly int _capacity;
        private nint _buffer;
        private CancellationToken _cancellationToken;
        // The elements of the last read. They are converted at once, so that none of them has memory left to free.
        private T[] _items = Array.Empty<T>();
        private int _next;
        private T _current = default!;
        private bool _isStarted;
        private bool _isReading;
        private bool _isDisposed;
        private bool _isDropped;

        internal WitItems(WitChannel<T> channel, int handle)
        {
            _channel = channel;
            _handle = handle;
            _capacity = GetCapacity(channel);
        }

        // The number of elements in a read or write.
        internal static int GetCapacity(WitChannel<T> channel) => Math.Max(1, BufferSize / Math.Max(channel.Size, 1));

        // During a read, the event loop refers to the object.
        ~WitItems()
        {
            if (!_isDropped)
            {
                // Finalizers run in the middle of other code, so the event loop does this.
                ThreadPool.UnsafeQueueUserWorkItem(static items => ((WitItems<T>)items!).Drop(), this);
            }
        }

        public T Current => _current;

        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            if (_isStarted)
            {
                throw new InvalidOperationException("The elements of the stream can only be enumerated once.");
            }
            _isStarted = true;
            _cancellationToken = cancellationToken;
            return this;
        }

        public async ValueTask<bool> MoveNextAsync()
        {
            while (_next == _items.Length)
            {
                if (_isDropped || _isDisposed)
                {
                    return false;
                }
                _cancellationToken.ThrowIfCancellationRequested();

                if (_buffer == 0)
                {
                    _buffer = Marshal.AllocHGlobal(_capacity * Math.Max(_channel.Size, 1));
                }
                _isReading = true;
                int result;
                try
                {
                    Task<int> read = _channel.HasNumbers
                        ? WitChannel.AwaitCopy(_channel.Read(_handle, _buffer, _capacity), _handle, _channel.CancelRead, _cancellationToken)
                        : WitChannel.AwaitRead(_handle, () => _channel.Read(_handle, _buffer, _capacity), _channel.CancelRead, _cancellationToken);
                    result = await read.ConfigureAwait(false);
                }
                finally
                {
                    _isReading = false;
                }

                // Elements that arrived together with the end or a cancellation are not lost.
                int count = WitChannel.GetCount(result);
                T[] items = count == 0 ? Array.Empty<T>() : new T[count];
                for (int i = 0; i < count; i++)
                {
                    items[i] = _channel.Lift(_buffer + i * _channel.Size);
                }
                _items = items;
                _next = 0;
                if (WitChannel.IsDropped(result) || _isDisposed)
                {
                    Drop();
                }
                if (_isDisposed)
                {
                    DisposeItems();
                    return false;
                }
            }

            _current = _items[_next];
            _items[_next++] = default!;
            return true;
        }

        public ValueTask DisposeAsync()
        {
            if (!_isDisposed)
            {
                _isDisposed = true;
                if (_isReading)
                {
                    // MoveNextAsync does the rest when the read is done.
                    WitChannel.CancelCopy(_handle);
                }
                else
                {
                    Drop();
                    DisposeItems();
                }
            }
            return default;
        }

        private void DisposeItems()
        {
            while (_next < _items.Length)
            {
                (_items[_next++] as IDisposable)?.Dispose();
            }
        }

        private void Drop()
        {
            if (!_isDropped)
            {
                _isDropped = true;
                GC.SuppressFinalize(this);
                _channel.DropReadable(_handle);
                Marshal.FreeHGlobal(_buffer);
                _buffer = 0;
            }
        }
    }

    // A stream or future that the application passes on: it is copied from its source to the writable end, until the source
    // ends or the reader has enough. Disposes the source.
    internal abstract class WitCopy
    {
        protected const string FailureMessage = "Unhandled exception of a stream that was passed to another component, which only sees the end of it:";

        private readonly WitChannel _channel;

        protected WitCopy(WitChannel channel)
        {
            _channel = channel;
            long ends = channel.Create();
            Readable = (int)ends;
            Writable = (int)(ends >> 32);
        }

        internal int Readable { get; }
        protected int Writable { get; }

        // For an end that did not go to the other side.
        internal void DropReadable() => _channel.DropReadable(Readable);

        // Never fails. The token stops the copy.
        internal abstract Task RunAsync(CancellationToken cancellationToken);

        protected static async Task DisposeAsync(IAsyncDisposable source)
        {
            try
            {
                await source.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                WitChannel.ReportException(FailureMessage, exception);
            }
        }
    }

    internal sealed class WitByteCopy(WitChannel channel, Stream source) : WitCopy(channel)
    {
        private readonly WitChannel _channel = channel;

        internal override async Task RunAsync(CancellationToken cancellationToken)
        {
            Stream target = WasiAsync.OpenWrite(Writable, _channel.Write, _channel.CancelWrite, _channel.DropWritable);
            try
            {
                // The source does not have to support the token.
                await source.CopyToAsync(target, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // The target cannot be written to anymore when its reader is gone.
                if (!cancellationToken.IsCancellationRequested && target.CanWrite)
                {
                    WitChannel.ReportException(FailureMessage, exception);
                }
            }
            target.Dispose();
            await DisposeAsync(source).ConfigureAwait(false);
        }
    }

    internal sealed class WitItemCopy<T>(WitChannel<T> channel, IAsyncEnumerable<T> source) : WitCopy(channel)
    {
        internal override async Task RunAsync(CancellationToken cancellationToken)
        {
            IAsyncEnumerator<T>? enumerator = null;
            Task<bool>? next = null;
            int capacity = WitItems<T>.GetCapacity(channel);
            nint buffer = Marshal.AllocHGlobal(capacity * Math.Max(channel.Size, 1));
            try
            {
                enumerator = source.GetAsyncEnumerator(cancellationToken);
                bool isOpen = true;
                while (isOpen)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    next ??= MoveNext(enumerator);
                    if (!await next.WaitAsync(cancellationToken).ConfigureAwait(false))
                    {
                        break;
                    }

                    WitScope scope = default;
                    Exception? failure = null;
                    int count = 0;
                    int written = 0;
                    try
                    {
                        // One write has all elements that the source has ready.
                        do
                        {
                            next = null;
                            try
                            {
                                channel.Lower(enumerator.Current, buffer + count * channel.Size, ref scope);
                            }
                            catch (Exception exception) when (count != 0)
                            {
                                // After the elements before it.
                                failure = exception;
                                break;
                            }
                            count++;
                            if (count == capacity || !scope.CanTakeMore)
                            {
                                break;
                            }
                            next = MoveNext(enumerator);
                        }
                        while (next.IsCompletedSuccessfully && next.Result);

                        do
                        {
                            int result = await WitChannel.AwaitCopy(channel.Write(Writable, buffer + written * channel.Size, count - written), Writable, channel.CancelWrite, cancellationToken).ConfigureAwait(false);
                            written += WitChannel.GetCount(result);
                            isOpen = !WitChannel.IsDropped(result) && !WitChannel.IsCancelled(result);
                        }
                        while (isOpen && written < count);

                        // Only the last element has handles, see CanTakeMore.
                        if (written < count || failure is not null)
                        {
                            scope.TakeBack();
                        }
                        // The element can have streams itself. They are written while this goes on.
                        _ = scope.RunCopies(cancellationToken);
                    }
                    finally
                    {
                        scope.Free();
                    }
                    if (isOpen && failure is not null)
                    {
                        ExceptionDispatchInfo.Throw(failure);
                    }
                }
            }
            catch (Exception exception)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    WitChannel.ReportException(FailureMessage, exception);
                }
            }
            channel.DropWritable(Writable);
            Marshal.FreeHGlobal(buffer);
            if (enumerator is not null)
            {
                await DisposeEnumeratorAsync(enumerator, next).ConfigureAwait(false);
            }
        }

        // An exception goes into the task, so that the elements before it are still written.
        private static Task<bool> MoveNext(IAsyncEnumerator<T> enumerator)
        {
            try
            {
                return enumerator.MoveNextAsync().AsTask();
            }
            catch (Exception exception)
            {
                return Task.FromException<bool>(exception);
            }
        }

        private static async Task DisposeEnumeratorAsync(IAsyncEnumerator<T> enumerator, Task<bool>? next)
        {
            if (next is not null && !next.IsCompleted)
            {
                // An enumerator cannot be disposed while it looks for its next element.
                _ = next.ContinueWith(_ => DisposeAsync(enumerator), TaskScheduler.Default);
                return;
            }
            await DisposeAsync(enumerator).ConfigureAwait(false);
        }
    }

    internal sealed class WitValueCopy<T>(WitChannel<T> channel, Task<T> source) : WitCopy(channel)
    {
        internal override async Task RunAsync(CancellationToken cancellationToken)
        {
            // The component model traps when the writable end of a future is dropped without a value, so there is no way to
            // stop. A write to a reader that is gone ends at once, whatever the value is.
            nint buffer = Marshal.AllocHGlobal(Math.Max(channel.Size, 1));
            WitScope scope = default;
            try
            {
                try
                {
                    T value = await source.ConfigureAwait(false);
                    channel.Lower(value, buffer, ref scope);
                }
                catch (Exception exception)
                {
                    if (!channel.TryLowerError(exception, buffer, ref scope))
                    {
                        const string Message = "Unhandled exception of a task that was passed to another component, which cannot get it as an error:";
                        if (!cancellationToken.IsCancellationRequested)
                        {
                            Environment.FailFast(Message, exception);
                        }
                        // Nobody waits for the value of a call that was cancelled. The end stays until the component ends.
                        WitChannel.ReportException(Message, exception);
                        return;
                    }
                }

                int result = await WitChannel.AwaitCopy(channel.Write(Writable, buffer, 1), Writable, channel.CancelWrite, CancellationToken.None).ConfigureAwait(false);
                channel.DropWritable(Writable);
                if (WitChannel.IsDropped(result))
                {
                    scope.TakeBack();
                }
                await (scope.RunCopies(cancellationToken) ?? Task.CompletedTask).ConfigureAwait(false);
            }
            finally
            {
                scope.Free();
                Marshal.FreeHGlobal(buffer);
            }
        }
    }
}
