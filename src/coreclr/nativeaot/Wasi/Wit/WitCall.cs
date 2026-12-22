// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;

namespace System.Runtime.InteropServices.Wasi
{
    /// <summary>Reads the result of a call from memory.</summary>
    /// <remarks>For generated code.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
#if WASI_LIBRARY
    public
#endif
    delegate T WitLift<T>(nint source, ref WitScope scope);

    /// <summary>A call of an async function through generated bindings, in either direction.</summary>
    /// <remarks>For generated code.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
#if WASI_LIBRARY
    public
#endif
    sealed class WitCall
    {
        // The export that the code belongs to.
        private static readonly AsyncLocal<WitCall?> s_currentExport = new AsyncLocal<WitCall?>();
        private List<Task>? _copies;

        /// <summary>What the call holds until it ends.</summary>
        public WitScope Scope;

        /// <summary>Waits for an import that has no result.</summary>
        /// <param name="status">What the import returned.</param>
        /// <param name="cancellationToken">Cancels the call.</param>
        public async Task CompleteAsync(int status, CancellationToken cancellationToken)
        {
            try
            {
                await WaitAsync(status, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Scope.Free();
            }
        }

        /// <summary>Waits for an import, and returns its result.</summary>
        /// <param name="status">What the import returned.</param>
        /// <param name="result">The memory for the result.</param>
        /// <param name="lift">Reads the result.</param>
        /// <param name="cancellationToken">Cancels the call.</param>
        public async Task<T> CompleteAsync<T>(int status, nint result, WitLift<T> lift, CancellationToken cancellationToken)
        {
            try
            {
                await WaitAsync(status, cancellationToken).ConfigureAwait(false);
                return lift(result, ref Scope);
            }
            finally
            {
                Scope.Free();
            }
        }

        private async Task WaitAsync(int status, CancellationToken cancellationToken)
        {
            Task call = WitChannel.AwaitSubtask(status, cancellationToken, TakeBack);
            if (!Scope.HasCopies)
            {
                await call.ConfigureAwait(false);
                return;
            }

            // The copies go on after the call returned: the other side can still read then. They only end with a call that
            // was cancelled.
            CancellationTokenSource copies = new CancellationTokenSource();
            if (call.IsCanceled)
            {
                copies.Cancel();
            }
            _ = Scope.RunCopies(copies.Token);
            try
            {
                await call.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                copies.Cancel();
                throw;
            }
        }

        private void TakeBack() => Scope.TakeBack();

        /// <summary>Runs the implementation of an export.</summary>
        public async Task<T> RunAsync<T>(Func<Task<T>> start)
        {
            s_currentExport.Value = this;
            try
            {
                return await start().ConfigureAwait(false);
            }
            finally
            {
                // Before the call returns or confirms its cancellation.
                Scope.EndBorrows();
            }
        }

        /// <summary>Runs the implementation of an export without a result.</summary>
        public Task<ValueTuple> RunVoidAsync(Func<Task> start) => RunAsync(() => ToValue(start));

        /// <summary>Runs the implementation of an export that returns a <c>result&lt;T, E&gt;</c>.</summary>
        public async Task<WitResult<T, TError>> RunResultAsync<T, TError>(Func<Task<T>> start)
        {
            try
            {
                return WitResult<T, TError>.Ok(await RunAsync(start).ConfigureAwait(false));
            }
            catch (WitException<TError> exception)
            {
                return WitResult<T, TError>.Err(exception.Error);
            }
        }

        /// <summary>Runs the implementation of an export that returns a <c>result&lt;_, E&gt;</c>.</summary>
        public Task<WitResult<ValueTuple, TError>> RunVoidResultAsync<TError>(Func<Task> start) => RunResultAsync<ValueTuple, TError>(() => ToValue(start));

        /// <summary>Runs the implementation of an export that returns a <c>result&lt;T&gt;</c>.</summary>
        public async Task<WitResult<T, ValueTuple>> RunUnitResultAsync<T>(Func<Task<T>> start)
        {
            try
            {
                return WitResult<T, ValueTuple>.Ok(await RunAsync(start).ConfigureAwait(false));
            }
            catch (WitException)
            {
                return WitResult<T, ValueTuple>.Err(default);
            }
        }

        /// <summary>Runs the implementation of an export that returns a <c>result</c>.</summary>
        public Task<WitResult<ValueTuple, ValueTuple>> RunVoidUnitResultAsync(Func<Task> start) => RunUnitResultAsync(() => ToValue(start));

        // Streams and futures that an export passes on are written while it runs, also after it returned: the host does not
        // call the component without a reason. They can be in the result, or in a resource, such as the body of a response.
        internal static void OnCopiesStarted(Task copies) => s_currentExport.Value?.Add(copies);

        private void Add(Task copies)
        {
            if (!copies.IsCompleted)
            {
                (_copies ??= new List<Task>()).Add(copies);
            }
        }

        /// <summary>Writes the streams and futures in the result of an export, and returns when all that it passed on is written.</summary>
        public Task? Finish()
        {
            if (Scope.RunCopies() is Task copies)
            {
                Add(copies);
            }
            return _copies is null ? null : FinishAsync();
        }

        private async Task FinishAsync()
        {
            // The copies never fail. One can start others.
            while (_copies is List<Task> copies)
            {
                _copies = null;
                await Task.WhenAll(copies).ConfigureAwait(false);
            }
        }

        private static async Task<ValueTuple> ToValue(Func<Task> start)
        {
            await start().ConfigureAwait(false);
            return default;
        }
    }
}
