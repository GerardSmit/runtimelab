// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace System
{
    internal static partial class ConsolePal
    {
        [LibraryImport(Interop.Libraries.SystemNative, EntryPoint = "SystemNative_SubscribeStdin")]
        private static partial int SubscribeStdin();

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "RegisterWasiPollableHandle")]
        private static extern Task RegisterWasiPollableHandle(Thread? thread, int handle, bool ownsPollable, CancellationToken cancellationToken);

        // Asynchronous reads of stdin wait for data in the WASI event loop instead of blocking it in read.
        private sealed partial class UnixConsoleStream
        {
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                ValidateBufferArguments(buffer, offset, count);
                return ReadAsync(new Memory<byte>(buffer, offset, count), cancellationToken).AsTask();
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return ValueTask.FromCanceled<int>(cancellationToken);
                }

                // There is no pollable for preview 1, where only threaded applications remain.
                int pollable = CanRead && !buffer.IsEmpty ? SubscribeStdin() : -1;
                return pollable < 0 ?
                    base.ReadAsync(buffer, cancellationToken) :
                    ReadWhenReadyAsync(pollable, buffer, cancellationToken);
            }

            private async ValueTask<int> ReadWhenReadyAsync(int pollable, Memory<byte> buffer, CancellationToken cancellationToken)
            {
                await RegisterWasiPollableHandle(null, pollable, ownsPollable: true, cancellationToken).ConfigureAwait(false);
                return Read(buffer.Span);
            }
        }
    }
}
