// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Wasi;
using System.Threading;
using System.Threading.Tasks;

namespace System
{
    // NAOT-LLVM: standard input on WASI preview 3 (WasiVersion=p3), where it is a stream of the component model. Reads
    // wait in the event loop, instead of blocking the application in the read function of the C library.
    internal static unsafe class StdinPreview3
    {
        // The switch of the event loop in CoreLib, which the build integration always passes.
        [FeatureSwitchDefinition("System.Threading.WasiAsyncEventLoop.IsSupported")]
        internal static bool IsSupported => AppContext.TryGetSwitch("System.Threading.WasiAsyncEventLoop.IsSupported", out bool isSupported) && isSupported;

        // The host gives each caller a stream of its own, and does not say how they share the input. So there is only one.
        private static Stream? s_input;
        private static int s_result;

        internal static Stream Open()
        {
            if (s_input is null)
            {
                // tuple<stream<u8>, future<result<_, error-code>>>
                int* result = stackalloc int[2];
                Imports.ReadViaStream(result);
                s_result = result[1];
                s_input = WasiAsync.OpenRead(result[0], Imports.StreamRead, Imports.StreamCancelRead, Imports.StreamDropReadable);
            }
            return new StdinStream();
        }

        private static async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            int count = await s_input!.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (count == 0 && !buffer.IsEmpty && s_result != 0)
            {
                // The input ended. The future tells whether that is because of an error.
                int result = s_result;
                s_result = 0;
                byte failed = await WasiAsync.ReadFuture(result, size: 2, Marshal.ReadByte, Imports.FutureRead, Imports.FutureCancelRead, Imports.FutureDropReadable, cancellationToken).ConfigureAwait(false);
                if (failed != 0)
                {
                    throw new IOException("Reading standard input failed.");
                }
            }
            return count;
        }

        // Closing it leaves the input open for the next one, like the streams over the file descriptor.
        private sealed class StdinStream : ConsoleStream
        {
            internal StdinStream()
                : base(FileAccess.Read)
            {
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                ObjectDisposedException.ThrowIf(!CanRead, this);
                return StdinPreview3.ReadAsync(buffer, cancellationToken);
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                ValidateRead(buffer, offset, count);
                return StdinPreview3.ReadAsync(new Memory<byte>(buffer, offset, count), cancellationToken).AsTask();
            }

            // A blocking wait, which runs the event loop until there is input.
            public override int Read(Span<byte> buffer)
            {
                byte[] array = ArrayPool<byte>.Shared.Rent(buffer.Length);
                int count = StdinPreview3.ReadAsync(array.AsMemory(0, buffer.Length), CancellationToken.None).AsTask().GetAwaiter().GetResult();
                array.AsSpan(0, count).CopyTo(buffer);
                ArrayPool<byte>.Shared.Return(array);
                return count;
            }
        }

#pragma warning disable SYSLIB1054 // LibraryImport does not pass WasmImportLinkage on to the import that it generates.
        private static class Imports
        {
            private const string Stdin = "wasi:cli/stdin@0.3.0";

            [DllImport(Stdin, EntryPoint = "read-via-stream"), WasmImportLinkage]
            internal static extern void ReadViaStream(int* result);

            [DllImport(Stdin, EntryPoint = "[async-lower][stream-read-0]read-via-stream"), WasmImportLinkage]
            internal static extern int StreamRead(int stream, nint buffer, int count);
            [DllImport(Stdin, EntryPoint = "[stream-cancel-read-0]read-via-stream"), WasmImportLinkage]
            internal static extern int StreamCancelRead(int stream);
            [DllImport(Stdin, EntryPoint = "[stream-drop-readable-0]read-via-stream"), WasmImportLinkage]
            internal static extern void StreamDropReadable(int stream);

            [DllImport(Stdin, EntryPoint = "[async-lower][future-read-1]read-via-stream"), WasmImportLinkage]
            internal static extern int FutureRead(int future, nint buffer);
            [DllImport(Stdin, EntryPoint = "[future-cancel-read-1]read-via-stream"), WasmImportLinkage]
            internal static extern int FutureCancelRead(int future);
            [DllImport(Stdin, EntryPoint = "[future-drop-readable-1]read-via-stream"), WasmImportLinkage]
            internal static extern void FutureDropReadable(int future);
        }
#pragma warning restore SYSLIB1054
    }
}
