// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Wasi;
using System.Threading;
using System.Threading.Tasks;

namespace System.Net.Sockets
{
    // The UDP side of a WasiPreview3Socket. "send" and "receive" of a "udp-socket" are calls of one datagram each. One call of
    // each kind is on its way at a time: a send takes a copy of the data, and a received datagram waits in the socket until
    // the application takes it.
    internal sealed unsafe partial class WasiPreview3Socket
    {
        // The parameters of "send": the socket, the data as a pointer and a length, and at offset 12 the
        // option<ip-socket-address>.
        private const int SendParametersSize = 48;
        // result<tuple<list<u8>, ip-socket-address>, error-code>
        private const int DatagramResultSize = 44;

        // Whether the host gave the socket a local address, through "bind", "connect" or a send.
        private bool _hasLocalAddress;

        private CancellationTokenSource? _receive;
        // The datagram that the application has not taken yet, and the address that it came from.
        private byte[]? _datagram;
        private byte[]? _datagramSource;

        internal bool IsDatagram => SocketType == SocketType.Dgram;

        private Interop.Error ConnectDatagram(ReadOnlySpan<byte> socketAddress)
        {
            byte* variant = stackalloc byte[32];
            new Span<byte>(variant, 32).Clear();
            Interop.Error error = LowerAddress(socketAddress, variant);
            if (error != Interop.Error.SUCCESS)
            {
                return error;
            }

            // A receive on its way must not deliver a datagram of another peer after this.
            bool receiving = StopReceiving();

            int* flat = stackalloc int[11];
            FlattenAddress(variant, flat);
            byte* result = stackalloc byte[ResultSize];
            Imports.UdpConnect(_handle, variant[0], flat[0], flat[1], flat[2], flat[3], flat[4], flat[5], flat[6], flat[7], flat[8], flat[9], flat[10], (nint)result);
            error = ReadResult((nint)result);
            if (error == Interop.Error.SUCCESS)
            {
                _state = State.Connected;
                _hasLocalAddress = true;
            }

            if (receiving)
            {
                // The operation that waits for a datagram starts another receive.
                Signal(Interop.Sys.SocketEvents.Read);
            }
            return error;
        }

        // Cancels the receive on its way, if there is one. A datagram that it had already received stays in the socket.
        // The token cancels with the synchronous "subtask.cancel", which returns only when the call has ended and with it
        // its borrow of the socket, so the socket can be connected or dropped right after.
        private bool StopReceiving()
        {
            if (_read is null)
            {
                return false;
            }

            _read = null;
            _receive!.Cancel();
            return true;
        }

        // Starts to receive the next datagram, if none is waiting and no receive is on its way. It may be there when this
        // returns.
        private void StartReceiveDatagram()
        {
            if (_read is not null || _datagram is not null || _inputError != Interop.Error.SUCCESS || _shutdownReceive)
            {
                return;
            }

            // The host writes the result until the call completes.
            byte* result = (byte*)NativeMemory.AllocZeroed(DatagramResultSize);
            _receive = new CancellationTokenSource();
            Task call = WasiAsync.FromSubtask(Imports.UdpReceive(_handle, (nint)result), _receive.Token);
            if (call.IsCompleted)
            {
                OnDatagram(call, (nint)result);
            }
            else
            {
                _read = ReceiveDatagramAsync(call, (nint)result);
            }
        }

        private async Task ReceiveDatagramAsync(Task call, nint result)
        {
#if FEATURE_WASM_COOPERATIVE_THREADS
            CancellationTokenSource? receive = _receive;
#endif
            await call.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            OnDatagram(call, result);
            // StopReceiving clears the field before it cancels.
            if (_read is not null && call.IsCompletedSuccessfully
#if FEATURE_WASM_COOPERATIVE_THREADS
                // Another receive may have started since.
                && _receive == receive
#endif
                )
            {
                _read = null;
                Signal(Interop.Sys.SocketEvents.Read);
            }
        }

        private void OnDatagram(Task call, nint pointer)
        {
            byte* result = (byte*)pointer;
            // Not successful when the receive was cancelled.
            if (call.IsCompletedSuccessfully)
            {
                if (result[0] != 0)
                {
                    _inputError = ReadError(result + 4);
                }
                else
                {
                    byte* data = (byte*)*(nint*)(result + 4);
                    int length = *(int*)(result + 8);
                    _datagram = new ReadOnlySpan<byte>(data, length).ToArray();
                    // The host allocated the data with "cabi_realloc", which allocates nothing for an empty list.
                    if (length != 0)
                    {
                        NativeMemory.Free(data);
                    }

                    _datagramSource = new byte[AddressFamily == AddressFamily.InterNetwork ? SocketAddressPal.IPv4AddressSize : SocketAddressPal.IPv6AddressSize];
                    SocketAddressPal.SetAddressFamily(_datagramSource, AddressFamily);
                    LiftAddress(result + 12, _datagramSource);
                }
            }
            NativeMemory.Free(result);
        }

        // Returns false when there is nothing to return yet.
        private bool TryReceiveDatagram(SocketFlags flags, out byte[] datagram, out Interop.Error error)
        {
            datagram = [];
            error = Interop.Error.SUCCESS;
            if ((flags & ~(SocketFlags.Peek | SocketFlags.Truncated)) != 0)
            {
                error = Interop.Error.EOPNOTSUPP;
                return true;
            }
            if (_shutdownReceive)
            {
                _datagramSource = null;
                return true;
            }

            StartReceiveDatagram();
            if (_datagram is not null)
            {
                datagram = _datagram;
                if ((flags & SocketFlags.Peek) == 0)
                {
                    _datagram = null;
                }
                return true;
            }

            if (_inputError != Interop.Error.SUCCESS)
            {
                // Reported once.
                error = _inputError;
                _inputError = Interop.Error.SUCCESS;
                return true;
            }

            return false;
        }

        private Interop.Error ReceiveOneDatagram(Span<byte> destination, SocketFlags flags, out int received)
        {
            received = 0;
            if (!TryReceiveDatagram(flags, out byte[] datagram, out Interop.Error error))
            {
                return Interop.Error.EAGAIN;
            }

            // What does not fit is lost.
            received = Math.Min(destination.Length, datagram.Length);
            datagram.AsSpan(0, received).CopyTo(destination);
            return error;
        }

        private Interop.Error ReceiveDatagramMessage(Interop.Sys.MessageHeader* messageHeader, SocketFlags flags, long* received)
        {
            *received = 0;
            messageHeader->ControlBufferLen = 0;
            messageHeader->Flags = SocketFlags.None;
            if (!TryReceiveDatagram(flags, out byte[] datagram, out Interop.Error error))
            {
                return Interop.Error.EAGAIN;
            }

            int copied = 0;
            for (int i = 0; i < messageHeader->IOVectorCount && copied < datagram.Length; i++)
            {
                Interop.Sys.IOVector vector = messageHeader->IOVectors[i];
                int length = Math.Min((int)vector.Count, datagram.Length - copied);
                datagram.AsSpan(copied, length).CopyTo(new Span<byte>(vector.Base, length));
                copied += length;
            }
            *received = copied;
            if (copied < datagram.Length)
            {
                messageHeader->Flags = SocketFlags.Truncated;
            }

            int addressLength = 0;
            if (error == Interop.Error.SUCCESS && _datagramSource is not null && messageHeader->SocketAddress is not null)
            {
                addressLength = Math.Min(_datagramSource.Length, messageHeader->SocketAddressLen);
                _datagramSource.AsSpan(0, addressLength).CopyTo(new Span<byte>(messageHeader->SocketAddress, addressLength));
            }
            messageHeader->SocketAddressLen = addressLength;
            return error;
        }

        // Whether a datagram can be sent now, and if not, why.
        private Interop.Error CheckSendDatagram(SocketFlags flags)
        {
            if (flags != SocketFlags.None)
            {
                return Interop.Error.EOPNOTSUPP;
            }
            if (_shutdownSend)
            {
                return Interop.Error.EPIPE;
            }
            if (_outputError != Interop.Error.SUCCESS)
            {
                // The error of a send that did not complete at once, reported once.
                Interop.Error error = _outputError;
                _outputError = Interop.Error.SUCCESS;
                return error;
            }
            return _write is null ? Interop.Error.SUCCESS : Interop.Error.EAGAIN;
        }

        // Sends to the given address, or with an empty one to the peer of a connected socket.
        private Interop.Error SendDatagram(ReadOnlySpan<byte> data, ReadOnlySpan<byte> socketAddress)
        {
            if (socketAddress.IsEmpty && _state != State.Connected)
            {
                return Interop.Error.EDESTADDRREQ;
            }
            // The largest datagram is less than this.
            if (data.Length > ushort.MaxValue)
            {
                return Interop.Error.EMSGSIZE;
            }

            // The host reads the parameters and the data, and writes the result, until the call completes.
            byte* parameters = (byte*)NativeMemory.AllocZeroed((nuint)(SendParametersSize + ResultSize + data.Length));
            byte* result = parameters + SendParametersSize;
            byte* copy = result + ResultSize;
            data.CopyTo(new Span<byte>(copy, data.Length));
            *(int*)parameters = _handle;
            *(nint*)(parameters + 4) = (nint)copy;
            *(int*)(parameters + 8) = data.Length;
            if (!socketAddress.IsEmpty)
            {
                parameters[12] = 1;
                Interop.Error error = LowerAddress(socketAddress, parameters + 16);
                if (error != Interop.Error.SUCCESS)
                {
                    NativeMemory.Free(parameters);
                    return error;
                }
            }

            Task<Interop.Error> call = SendDatagramAsync(
                WasiAsync.FromSubtask(Imports.UdpSend((nint)parameters, (nint)result), CancellationToken.None), (nint)parameters);
            _hasLocalAddress = true;
            if (call.IsCompleted)
            {
                return call.Result;
            }

            // The datagram is taken. An error comes with the next send.
            _write = call;
            KeepUntilSent(call);
            _ = AfterSendAsync(call);
            return Interop.Error.SUCCESS;
        }

        private static async Task<Interop.Error> SendDatagramAsync(Task call, nint parameters)
        {
            await call.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            Interop.Error error = ReadResult(parameters + SendParametersSize);
            NativeMemory.Free((void*)parameters);
            return error;
        }

        private async Task AfterSendAsync(Task<Interop.Error> call)
        {
            _outputError = await call.ConfigureAwait(false);
            _write = null;
            if (_closed)
            {
                DropHandle();
            }
            else
            {
                Signal(Interop.Sys.SocketEvents.Write);
            }
        }

        private Interop.Error SendDatagramMessage(Interop.Sys.MessageHeader* messageHeader, SocketFlags flags, long* sent)
        {
            Interop.Error error = CheckSendDatagram(flags);
            if (error != Interop.Error.SUCCESS)
            {
                return error;
            }

            long total = 0;
            for (int i = 0; i < messageHeader->IOVectorCount; i++)
            {
                total += (long)messageHeader->IOVectors[i].Count;
            }
            // Before the copy: the sum of the buffers can be large.
            if (total > ushort.MaxValue)
            {
                return Interop.Error.EMSGSIZE;
            }

            byte[] data = new byte[total];
            int count = 0;
            for (int i = 0; i < messageHeader->IOVectorCount; i++)
            {
                Interop.Sys.IOVector vector = messageHeader->IOVectors[i];
                new ReadOnlySpan<byte>(vector.Base, (int)vector.Count).CopyTo(data.AsSpan(count));
                count += (int)vector.Count;
            }

            error = SendDatagram(data, new ReadOnlySpan<byte>(messageHeader->SocketAddress, messageHeader->SocketAddressLen));
            if (error == Interop.Error.SUCCESS)
            {
                *sent = count;
            }
            return error;
        }

        private Interop.Error ShutdownDatagram(SocketShutdown how)
        {
            Interop.Sys.SocketEvents events = Interop.Sys.SocketEvents.None;
            if (how != SocketShutdown.Send)
            {
                StopReceiving();
                _shutdownReceive = true;
                _datagram = null;
                events |= Interop.Sys.SocketEvents.Read;
            }
            if (how != SocketShutdown.Receive)
            {
                _shutdownSend = true;
                events |= Interop.Sys.SocketEvents.Write;
            }

            Signal(events);
            return Interop.Error.SUCCESS;
        }

        private Interop.PollEvents GetDatagramPollEvents(Interop.PollEvents wanted)
        {
            Interop.PollEvents events = Interop.PollEvents.POLLNONE;
            if ((wanted & Interop.PollEvents.POLLIN) != 0)
            {
                if (_hasLocalAddress)
                {
                    StartReceiveDatagram();
                }
                if (_datagram is not null || _inputError != Interop.Error.SUCCESS || _shutdownReceive)
                {
                    events |= Interop.PollEvents.POLLIN;
                }
            }
            if ((wanted & Interop.PollEvents.POLLOUT) != 0 && (_write is null || _shutdownSend))
            {
                events |= Interop.PollEvents.POLLOUT;
            }
            if (_outputError != Interop.Error.SUCCESS || _inputError != Interop.Error.SUCCESS)
            {
                events |= Interop.PollEvents.POLLERR;
            }
            return events;
        }
    }
}
