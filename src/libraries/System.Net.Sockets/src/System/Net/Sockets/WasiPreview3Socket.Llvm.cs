// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Wasi;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace System.Net.Sockets
{
    // A TCP or UDP socket of WASI preview 3 (WasiVersion=p3), on wasi:sockets@0.3.0, behind the functions that SocketPal calls (see
    // Interop.Sys.Wasi.Llvm.cs). The C library only has the sockets of preview 2, whose pollables the event loop of preview 3
    // cannot await, so it would look at them on a timer.
    //
    // The functions behave like the ones of a non-blocking socket of Unix. One that would block starts the operation and
    // returns EAGAIN (connect: EINPROGRESS), and the completion tells the SocketAsyncContext through the engine. Data is
    // copied: a read fills a buffer of the socket, and a send takes a copy that it writes on its own. What only UDP does is in
    // WasiPreview3Socket.Udp.Llvm.cs.
    //
    // An option that wasi:sockets does not have, such as a raw one, moves a socket that is not yet connected or listening to
    // the C library, where it is a socket of preview 2 from then on.
    internal sealed unsafe partial class WasiPreview3Socket
    {
        // Far above the descriptors of the C library, which are small.
        private const int FirstDescriptor = 0x40000000;

        private const int MinBufferSize = 4 * 1024;
        private const int MaxBufferSize = 64 * 1024;

        // How long an application that ends waits for the data of its sockets to go out.
        private const int ExitTimeoutMilliseconds = 10_000;

        // result<_, error-code> and result<own<tcp-socket>, error-code>: the discriminant, and at offset 4 the value or the
        // error-code, which is its own discriminant and, for "other", an optional string at offset 4 of the error-code.
        private const int ResultSize = 20;
        // result<ip-socket-address, error-code>
        private const int AddressResultSize = 36;
        // The parameters of "connect": the socket, and at offset 4 the ip-socket-address.
        private const int ConnectParametersSize = 36;

        private enum State
        {
            Created,
            Bound,
            Listening,
            Connecting,
            Connected,
            ConnectFailed,
            Disconnected,
        }

        private static Dictionary<int, WasiPreview3Socket>? s_sockets;
        // The sockets whose transmission has not ended, closed ones too.
        private static Dictionary<int, WasiPreview3Socket>? s_sending;
        // Counts the sockets ever made: a descriptor is not used again, so a closed one can't name a later socket. An
        // application would have to make a billion sockets to run out.
        private static int s_count;

        private readonly int _descriptor;
        private int _handle;
        private State _state;
        private bool _closed;
        private SocketAsyncContext? _context;

        // The address of a successful bind, as SocketAddressPal writes it.
        private byte[]? _boundAddress;

        // The connections of a listening socket: a "stream<tcp-socket>", of which one element is read at a time. The host
        // writes it into the buffer, which stays in place.
        private Stream? _connections;
        private int[]? _connectionBuffer;
        // The connection that was read and not accepted yet, 0 for none.
        private int _connection;

        private CancellationTokenSource? _connect;
        // The error of SO_ERROR.
        private Interop.Error _socketError;

        private Stream? _input;
        private Task<Interop.Error>? _inputResult;
        private Task? _read;
        private byte[]? _inputBuffer;
        private int _inputStart;
        private int _inputCount;
        private bool _inputEnded;
        private Interop.Error _inputError;

        private Stream? _output;
        private Task<Interop.Error>? _outputResult;
        private Task? _write;
        private byte[]? _outputBuffer;
        private Interop.Error _outputError;

        private bool _shutdownReceive;
        private bool _shutdownSend;

        // Options which wasi:sockets does not have. As on preview 2, they are only remembered.
        private bool _noDelay;
        private bool _reuseAddress;
        // The options that were set, to set them again in another socket. Not a tuple: its equality would link the type
        // loader into the application.
        private List<Option>? _options;

        private sealed class Option(SocketOptionLevel level, SocketOptionName name, byte[] value)
        {
            internal readonly SocketOptionLevel Level = level;
            internal readonly SocketOptionName Name = name;
            internal readonly byte[] Value = value;
        }

        // The switch of the event loop in CoreLib, which the build integration always passes.
        [FeatureSwitchDefinition("System.Threading.WasiAsyncEventLoop.IsSupported")]
        internal static bool IsSupported => AppContext.TryGetSwitch("System.Threading.WasiAsyncEventLoop.IsSupported", out bool isSupported) && isSupported;

        internal AddressFamily AddressFamily { get; }

        // Stream is a TCP socket, Dgram a UDP one.
        internal SocketType SocketType { get; }

        private WasiPreview3Socket(int descriptor, int handle, AddressFamily addressFamily, SocketType socketType)
        {
            _descriptor = descriptor;
            _handle = handle;
            AddressFamily = addressFamily;
            SocketType = socketType;
        }

        internal static bool Handles(int addressFamily, int socketType, int protocolType) =>
            (AddressFamily)addressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6 &&
            (SocketType)socketType switch
            {
                SocketType.Stream => (ProtocolType)protocolType is ProtocolType.Tcp or ProtocolType.Unspecified,
                SocketType.Dgram => (ProtocolType)protocolType is ProtocolType.Udp or ProtocolType.Unspecified,
                _ => false,
            };

        private static void CreateHandle(AddressFamily addressFamily, SocketType socketType, byte* result)
        {
            int family = addressFamily == AddressFamily.InterNetwork ? 0 : 1;
            if (socketType == SocketType.Dgram)
            {
                Imports.UdpCreate(family, (nint)result);
            }
            else
            {
                Imports.Create(family, (nint)result);
            }
        }

        private void DropHandle()
        {
            if (_handle != 0)
            {
                if (IsDatagram)
                {
                    Imports.UdpDrop(_handle);
                }
                else
                {
                    // The streams go on to work without the socket.
                    Imports.Drop(_handle);
                }
                _handle = 0;
            }
        }

        internal static Interop.Error Create(AddressFamily addressFamily, SocketType socketType, IntPtr* descriptor)
        {
            byte* result = stackalloc byte[ResultSize];
            CreateHandle(addressFamily, socketType, result);
            if (result[0] != 0)
            {
                *descriptor = -1;
                return ReadError(result + 4);
            }

            var socket = new WasiPreview3Socket(FirstDescriptor + s_count++, *(int*)(result + 4), addressFamily, socketType);
            (s_sockets ??= new()).Add(socket._descriptor, socket);
            *descriptor = socket._descriptor;
            return Interop.Error.SUCCESS;
        }

        internal static bool TryGet(IntPtr descriptor, [NotNullWhen(true)] out WasiPreview3Socket? socket)
        {
            socket = null;
            return s_sockets is not null && s_sockets.TryGetValue(checked((int)descriptor), out socket);
        }

        internal static bool TryGet(SafeHandle handle, [NotNullWhen(true)] out WasiPreview3Socket? socket)
        {
            // Throws ObjectDisposedException for a closed socket, as the marshalling of the native functions does.
            bool addedRef = false;
            try
            {
                handle.DangerousAddRef(ref addedRef);
                return TryGet(handle.DangerousGetHandle(), out socket);
            }
            finally
            {
                if (addedRef)
                {
                    handle.DangerousRelease();
                }
            }
        }

        // Whether the socket can still move to the C library. A UDP socket that has sent from a port of the host cannot: the
        // other socket would have another port.
#if FEATURE_WASM_COOPERATIVE_THREADS
        // The C library has sockets of preview 3 too then, without pollables.
#pragma warning disable CA1822 // Not static
        internal bool CanMoveToCLibrary => false;
#pragma warning restore CA1822
#else
        internal bool CanMoveToCLibrary => _state == State.Bound || _state == State.Created && !_hasLocalAddress;
#endif

        // TODO-LLVM: for the options that the preview 3 path lacks; remove once it has them. See issue #774.
        // The socket becomes one of the C library, with the options and the address that it has. The handle of the
        // application gets the new descriptor.
        internal Interop.Error MoveToCLibrary(SafeHandle handle)
        {
            byte[]? address = null;
            if (_state == State.Bound)
            {
                // With the port that the host chose, when the application asked for any.
                address = new byte[SocketAddressPal.MaxAddressSize];
                int length = address.Length;
                fixed (byte* pointer = address)
                {
                    GetSockName(pointer, &length);
                }
                Array.Resize(ref address, length);
            }

            // Frees the address for the other socket.
            Close();

            IntPtr descriptor;
            ProtocolType protocol = IsDatagram ? ProtocolType.Udp : ProtocolType.Tcp;
            Interop.Error error = Interop.Sys.NativeSocket((int)AddressFamily, (int)SocketType, (int)protocol, &descriptor);
            if (error != Interop.Error.SUCCESS)
            {
                return error;
            }
            Marshal.InitHandle(handle, descriptor);

            if (_options is not null)
            {
                foreach (Option option in _options)
                {
                    fixed (byte* pointer = option.Value)
                    {
                        // It was accepted before.
                        Interop.Sys.NativeSetSockOpt(descriptor, option.Level, option.Name, pointer, option.Value.Length);
                    }
                }
            }

            return address is null ? Interop.Error.SUCCESS : Interop.Sys.NativeBind(handle, protocol, address, address.Length);
        }

        // Writes an "ip-socket-address" as it is in memory: the case, at offset 4 the port, and the address.
        private Interop.Error LowerAddress(ReadOnlySpan<byte> socketAddress, byte* variant)
        {
            if (SocketAddressPal.GetAddressFamily(socketAddress) != AddressFamily)
            {
                return Interop.Error.EAFNOSUPPORT;
            }

            *(ushort*)(variant + 4) = SocketAddressPal.GetPort(socketAddress);
            if (AddressFamily == AddressFamily.InterNetwork)
            {
                // The four bytes are in the order of the network in both.
                BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(variant + 6, 4), SocketAddressPal.GetIPv4Address(socketAddress));
            }
            else
            {
                variant[0] = 1;
                Span<byte> address = stackalloc byte[16];
                SocketAddressPal.GetIPv6Address(socketAddress, address, out uint scope);
                for (int group = 0; group < 8; group++)
                {
                    ((ushort*)(variant + 12))[group] = BinaryPrimitives.ReadUInt16BigEndian(address.Slice(2 * group));
                }
                *(uint*)(variant + 28) = scope;
            }
            return Interop.Error.SUCCESS;
        }

        internal Interop.Error Bind(ReadOnlySpan<byte> socketAddress)
        {
            if (_state != State.Created)
            {
                return Interop.Error.EINVAL;
            }

            byte* variant = stackalloc byte[32];
            new Span<byte>(variant, 32).Clear();
            Interop.Error error = LowerAddress(socketAddress, variant);
            if (error != Interop.Error.SUCCESS)
            {
                return error;
            }

            int* flat = stackalloc int[11];
            FlattenAddress(variant, flat);
            byte* result = stackalloc byte[ResultSize];
            if (IsDatagram)
            {
                Imports.UdpBind(_handle, variant[0], flat[0], flat[1], flat[2], flat[3], flat[4], flat[5], flat[6], flat[7], flat[8], flat[9], flat[10], (nint)result);
            }
            else
            {
                Imports.Bind(_handle, variant[0], flat[0], flat[1], flat[2], flat[3], flat[4], flat[5], flat[6], flat[7], flat[8], flat[9], flat[10], (nint)result);
            }
            error = ReadResult((nint)result);
            if (error == Interop.Error.SUCCESS)
            {
                _state = State.Bound;
                _hasLocalAddress = true;
                _boundAddress = socketAddress.ToArray();
            }
            return error;
        }

        // The flattened "ip-socket-address" without its case: the port, and then the fields of the case.
        private static void FlattenAddress(byte* variant, int* flat)
        {
            new Span<int>(flat, 11).Clear();
            flat[0] = *(ushort*)(variant + 4);
            if (variant[0] == 0)
            {
                for (int i = 0; i < 4; i++)
                {
                    flat[1 + i] = variant[6 + i];
                }
            }
            else
            {
                for (int group = 0; group < 8; group++)
                {
                    flat[2 + group] = ((ushort*)(variant + 12))[group];
                }
                flat[10] = *(int*)(variant + 28);
            }
        }

        internal Interop.Error Listen(int backlog)
        {
            if (IsDatagram)
            {
                return Interop.Error.EOPNOTSUPP;
            }

            switch (_state)
            {
                case State.Created:
                case State.Bound:
                case State.Listening:
                    break;
                case State.Connected:
                    return Interop.Error.EISCONN;
                default:
                    return Interop.Error.EINVAL;
            }

            byte* result = stackalloc byte[ResultSize];
            // Only a hint, which a host may not support.
            Imports.SetListenBacklogSize(_handle, Math.Max(backlog, 1), (nint)result);
            ReadResult((nint)result);
            if (_state == State.Listening)
            {
                return Interop.Error.SUCCESS;
            }

            // result<stream<tcp-socket>, error-code>
            Imports.Listen(_handle, (nint)result);
            if (result[0] != 0)
            {
                return ReadError(result + 4);
            }

            int[] buffer = _connectionBuffer = GC.AllocateArray<int>(1, pinned: true);
            // A read of the stream is a read of one socket, into the buffer above and not into the bytes that it is given.
            _connections = WasiAsync.OpenRead(*(int*)(result + 4),
                (stream, _, _) => Imports.ListenRead(stream, (nint)Unsafe.AsPointer(ref buffer[0]), 1),
                Imports.ListenCancelRead, Imports.ListenDropReadable);
            _state = State.Listening;
            return Interop.Error.SUCCESS;
        }

        // Starts to read the next connection, if none is waiting to be accepted. It may be there when this returns.
        private void StartAccept()
        {
            if (_read is not null || _connection != 0 || _inputEnded)
            {
                return;
            }

            Task read = ReadConnectionAsync();
            if (!read.IsCompleted)
            {
                _read = read;
            }
        }

        private async Task ReadConnectionAsync()
        {
            try
            {
                if (await _connections!.ReadAsync(new byte[1]).ConfigureAwait(false) == 0)
                {
                    _inputEnded = true;
                }
                else
                {
                    _connection = _connectionBuffer![0];
                    if (_closed || _state != State.Listening)
                    {
                        DropConnection();
                    }
                }
            }
            catch (ObjectDisposedException)
            {
                // Close stopped the read.
                return;
            }

            if (_read is not null)
            {
                _read = null;
                Signal(Interop.Sys.SocketEvents.Read);
            }
        }

        private void DropConnection()
        {
            if (_connection != 0)
            {
                Imports.Drop(_connection);
                _connection = 0;
            }
        }

        internal Interop.Error Accept(byte* socketAddress, int* socketAddressLen, IntPtr* acceptedDescriptor)
        {
            *acceptedDescriptor = -1;
            if (IsDatagram)
            {
                return Interop.Error.EOPNOTSUPP;
            }
            if (_state != State.Listening)
            {
                return Interop.Error.EINVAL;
            }

            StartAccept();
            if (_connection == 0)
            {
                return _inputEnded ? Interop.Error.ECONNABORTED : Interop.Error.EAGAIN;
            }

            // The options of the listening socket are inherited by the host.
            var accepted = new WasiPreview3Socket(FirstDescriptor + s_count++, _connection, AddressFamily, SocketType)
            {
                _state = State.Connected,
                _noDelay = _noDelay,
                _reuseAddress = _reuseAddress,
            };
            _connection = 0;
            s_sockets!.Add(accepted._descriptor, accepted);
            accepted.GetAddress(peer: true, socketAddress, socketAddressLen);
            *acceptedDescriptor = accepted._descriptor;
            return Interop.Error.SUCCESS;
        }

        internal void Register(SocketAsyncContext context)
        {
            _context = context;
            // Something may have completed before there was a context to tell.
            SocketAsyncEngine.QueueEvents(context, Interop.Sys.SocketEvents.Read | Interop.Sys.SocketEvents.Write);
        }

        private void Signal(Interop.Sys.SocketEvents events)
        {
#if FEATURE_WASM_COOPERATIVE_THREADS
            if (s_pollers != 0)
            {
                lock (s_pollLock)
                {
                    Monitor.PulseAll(s_pollLock);
                }
            }
#endif
            if (_context is not null && !_closed)
            {
                SocketAsyncEngine.QueueEvents(_context, events);
            }
        }

        internal Interop.Error Connect(ReadOnlySpan<byte> socketAddress)
        {
            if (IsDatagram)
            {
                return ConnectDatagram(socketAddress);
            }

            switch (_state)
            {
                case State.Connecting:
                    return Interop.Error.EALREADY;
                case State.Connected:
                    return Interop.Error.EISCONN;
                case State.Listening:
                    return Interop.Error.EINVAL;
                case State.ConnectFailed:
                case State.Disconnected:
                    return Interop.Error.ECONNABORTED;
            }

            // The host reads the parameters and writes the result until the call completes.
            byte* parameters = (byte*)NativeMemory.AllocZeroed(ConnectParametersSize + ResultSize);
            byte* result = parameters + ConnectParametersSize;
            *(int*)parameters = _handle;
            Interop.Error lowered = LowerAddress(socketAddress, parameters + 4);
            if (lowered != Interop.Error.SUCCESS)
            {
                NativeMemory.Free(parameters);
                return lowered;
            }

            _state = State.Connecting;
            _connect = new CancellationTokenSource();
            Task call = WasiAsync.FromSubtask(Imports.Connect((nint)parameters, (nint)result), _connect.Token);
            if (call.IsCompleted)
            {
                OnConnected(call, (nint)parameters);
                Interop.Error error = _socketError;
                _socketError = Interop.Error.SUCCESS;
                return error;
            }

            _ = AwaitConnectAsync(call, (nint)parameters);
            return Interop.Error.EINPROGRESS;
        }

        private async Task AwaitConnectAsync(Task call, nint parameters)
        {
            await call.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            OnConnected(call, parameters);
            Signal(Interop.Sys.SocketEvents.Write);
        }

        private void OnConnected(Task call, nint parameters)
        {
            byte* result = (byte*)parameters + ConnectParametersSize;
            // Not successful when Close or Disconnect cancelled it.
            if (call.IsCompletedSuccessfully)
            {
                _socketError = result[0] == 0 ? Interop.Error.SUCCESS : ReadError(result + 4);
                if (_state == State.Connecting)
                {
                    _state = _socketError == Interop.Error.SUCCESS ? State.Connected : State.ConnectFailed;
                    if (_state == State.ConnectFailed)
                    {
                        ReplaceFailedSocket();
                    }
                }
            }
            NativeMemory.Free((void*)parameters);
        }

        // wasi:sockets closes a socket whose connect failed. A socket of Unix still takes options then, so a new one takes
        // its place, with the same options.
        private void ReplaceFailedSocket()
        {
            byte* result = stackalloc byte[ResultSize];
            Imports.Drop(_handle);
            CreateHandle(AddressFamily, SocketType, result);
            if (result[0] != 0)
            {
                ReadError(result + 4);
                _handle = 0;
                return;
            }

            _handle = *(int*)(result + 4);
            List<Option>? options = _options;
            _options = null;
            if (options is not null)
            {
                foreach (Option option in options)
                {
                    fixed (byte* pointer = option.Value)
                    {
                        SetSockOpt(option.Level, option.Name, pointer, option.Value.Length);
                    }
                }
            }

            if (_boundAddress is not null)
            {
                State state = _state;
                _state = State.Created;
                Bind(_boundAddress);
                _state = state;
            }
        }

        internal Interop.Error GetSocketError(out Interop.Error socketError)
        {
            socketError = _socketError;
            _socketError = Interop.Error.SUCCESS;
            return Interop.Error.SUCCESS;
        }

        // "send" takes the readable end of a stream, and returns a future with the result of the whole transmission.
        [MemberNotNull(nameof(_outputResult))]
        private void StartSending()
        {
            if (_outputResult is not null)
            {
                return;
            }

            long ends = Imports.SendStreamNew();
            int future = Imports.Send(_handle, (int)ends);
            _output = WasiAsync.OpenWrite((int)(ends >> 32), Imports.SendWrite, Imports.SendCancelWrite, Imports.SendDropWritable);
            _outputResult = WasiAsync.ReadFuture(future, ResultSize, ReadResult,
                Imports.SendFutureRead, Imports.SendFutureCancelRead, Imports.SendFutureDropReadable);
            KeepUntilSent(_outputResult);
        }

        // A closed socket is kept, with its buffers, until its data has gone out.
        [MemberNotNull(nameof(_outputResult))]
        private void KeepUntilSent(Task<Interop.Error> transmission)
        {
            _outputResult = transmission;
            if (s_sending is null)
            {
                s_sending = new();
                SetBeforeExit(null, FinishSending);
            }
            s_sending[_descriptor] = this;
            _ = ForgetWhenSentAsync(transmission);

            [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "SetBeforeExit")]
            static extern void SetBeforeExit([UnsafeAccessorType("System.Threading.WasiAsyncEventLoop, System.Private.CoreLib")] object? type, Action action);
        }

        private async Task ForgetWhenSentAsync(Task<Interop.Error> transmission)
        {
            await ((Task)transmission).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            // A UDP socket may have sent again since.
            if (_outputResult == transmission)
            {
                s_sending!.Remove(_descriptor);
            }
        }

        // A send of Unix returns when the system has the data, which then goes out also after the application has ended. Here
        // the data is in the memory of the application and of the host, which drops it when the application ends. So the end
        // of the application ends the streams, and waits for the transmissions, for a limited time: a peer may never read.
        private static void FinishSending()
        {
            // A copy: the transmissions that end while this waits leave the dictionary.
            var sockets = new WasiPreview3Socket[s_sending!.Count];
            s_sending.Values.CopyTo(sockets, 0);
            foreach (WasiPreview3Socket socket in sockets)
            {
                // An aborted connection has nothing left to send.
                if (socket._state != State.Disconnected && !socket._shutdownSend)
                {
                    socket._shutdownSend = true;
                    // A write on its way ends the stream when it is done.
                    if (socket._write is null)
                    {
                        socket._output?.Dispose();
                    }
                }
            }

            long deadline = Environment.TickCount64 + ExitTimeoutMilliseconds;
            foreach (WasiPreview3Socket socket in sockets)
            {
                long remaining = deadline - Environment.TickCount64;
                if (socket._state != State.Disconnected && remaining > 0)
                {
                    socket._outputResult!.Wait((int)remaining);
                }
            }
        }

        private void StartReceiving()
        {
            if (_inputResult is not null)
            {
                return;
            }

            int* ends = stackalloc int[2];
            Imports.Receive(_handle, (nint)ends);
            _input = WasiAsync.OpenRead(ends[0], Imports.ReceiveRead, Imports.ReceiveCancelRead, Imports.ReceiveDropReadable);
            _inputResult = WasiAsync.ReadFuture(ends[1], ResultSize, ReadResult,
                Imports.ReceiveFutureRead, Imports.ReceiveFutureCancelRead, Imports.ReceiveFutureDropReadable);
        }

        private static Interop.Error ReadResult(nint pointer)
        {
            byte* result = (byte*)pointer;
            return result[0] == 0 ? Interop.Error.SUCCESS : ReadError(result + 4);
        }

        // Starts to fill the empty input buffer, if no read is on its way. It may be full when this returns.
        private void StartRead(int size)
        {
            if (_read is not null || _inputCount != 0 || _inputEnded || _shutdownReceive)
            {
                return;
            }

            StartReceiving();
            size = Math.Clamp(size, MinBufferSize, MaxBufferSize);
            if (_inputBuffer is null || _inputBuffer.Length < size)
            {
                _inputBuffer = new byte[size];
            }

            Task read = ReadAsync();
            if (!read.IsCompleted)
            {
                _read = read;
            }
        }

        private async Task ReadAsync()
        {
            try
            {
                int count = await _input!.ReadAsync(_inputBuffer).ConfigureAwait(false);
                if (count != 0)
                {
                    _inputStart = 0;
                    _inputCount = count;
                }
                else
                {
                    // The stream ended. The future tells whether the peer closed the connection or it broke.
                    _inputError = await _inputResult!.ConfigureAwait(false);
                    _inputEnded = true;
                }
            }
            catch (ObjectDisposedException)
            {
                // Shutdown or Close stopped the read.
                return;
            }

            if (_read is not null)
            {
                _read = null;
                Signal(Interop.Sys.SocketEvents.Read);
            }
        }

        // Copies from the input buffer. Returns false when there is nothing to return yet.
        private bool TryReceive(Span<byte> destination, SocketFlags flags, out int received, out Interop.Error error)
        {
            received = 0;
            error = Interop.Error.SUCCESS;
            if (_state != State.Connected)
            {
                error = Interop.Error.ENOTCONN;
                return true;
            }
            if ((flags & ~(SocketFlags.Peek | SocketFlags.Partial)) != 0)
            {
                error = Interop.Error.EOPNOTSUPP;
                return true;
            }
            if (_shutdownReceive)
            {
                return true;
            }

            StartRead(destination.Length);
            if (_inputCount != 0)
            {
                received = Math.Min(destination.Length, _inputCount);
                _inputBuffer.AsSpan(_inputStart, received).CopyTo(destination);
                if ((flags & SocketFlags.Peek) == 0)
                {
                    _inputStart += received;
                    _inputCount -= received;
                }
                return true;
            }

            if (_inputEnded)
            {
                // Reported once, later receives return the end of the stream.
                error = _inputError;
                _inputError = Interop.Error.SUCCESS;
                return true;
            }

            return false;
        }

        internal Interop.Error Receive(Span<byte> destination, SocketFlags flags, out int received)
        {
            if (IsDatagram)
            {
                return ReceiveOneDatagram(destination, flags, out received);
            }

            return TryReceive(destination, flags, out received, out Interop.Error error) ? error : Interop.Error.EAGAIN;
        }

        internal Interop.Error ReceiveMessage(Interop.Sys.MessageHeader* messageHeader, SocketFlags flags, long* received)
        {
            if (IsDatagram)
            {
                return ReceiveDatagramMessage(messageHeader, flags, received);
            }

            // A TCP socket has no address or control data for a message.
            messageHeader->SocketAddressLen = 0;
            messageHeader->ControlBufferLen = 0;
            messageHeader->Flags = SocketFlags.None;
            *received = 0;

            for (int i = 0; i < messageHeader->IOVectorCount; i++)
            {
                Interop.Sys.IOVector vector = messageHeader->IOVectors[i];
                if (vector.Count == 0 && i + 1 < messageHeader->IOVectorCount)
                {
                    continue;
                }

                // Only the first buffer may wait or fail. The following ones take what is already there.
                if (*received != 0 && _inputCount == 0)
                {
                    break;
                }

                if (!TryReceive(new Span<byte>(vector.Base, (int)vector.Count), flags, out int count, out Interop.Error error))
                {
                    return Interop.Error.EAGAIN;
                }
                if (error != Interop.Error.SUCCESS)
                {
                    return error;
                }

                *received += count;
                if (count < (int)vector.Count || (flags & SocketFlags.Peek) != 0)
                {
                    break;
                }
            }

            return Interop.Error.SUCCESS;
        }

        private Interop.Error CheckSend(SocketFlags flags)
        {
            if (_state != State.Connected)
            {
                return _state == State.Connecting ? Interop.Error.EAGAIN : Interop.Error.EPIPE;
            }
            if ((flags & ~SocketFlags.Partial) != 0)
            {
                return Interop.Error.EOPNOTSUPP;
            }
            if (_shutdownSend)
            {
                return Interop.Error.EPIPE;
            }
            if (_outputError == Interop.Error.SUCCESS && _write is null && _outputResult is { IsCompletedSuccessfully: true })
            {
                // The transmission ended on its own.
                _outputError = _outputResult.Result == Interop.Error.SUCCESS ? Interop.Error.EPIPE : _outputResult.Result;
            }
            if (_outputError != Interop.Error.SUCCESS)
            {
                return _outputError;
            }

            return _write is null ? Interop.Error.SUCCESS : Interop.Error.EAGAIN;
        }

        private byte[] GetOutputBuffer(long size)
        {
            int wanted = (int)Math.Clamp(size, MinBufferSize, MaxBufferSize);
            if (_outputBuffer is null || _outputBuffer.Length < wanted)
            {
                _outputBuffer = new byte[wanted];
            }
            return _outputBuffer;
        }

        // Writes the first bytes of the output buffer, and returns the error if that failed at once.
        private Interop.Error StartWrite(int count)
        {
            StartSending();
            Task write = WriteAsync(count);
            if (!write.IsCompleted)
            {
                _write = write;
                return Interop.Error.SUCCESS;
            }

            return _outputError;
        }

        private async Task WriteAsync(int count)
        {
            try
            {
                await _output!.WriteAsync(_outputBuffer.AsMemory(0, count)).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // The host closed its end of the stream, the future tells why.
                Interop.Error error = await _outputResult!.ConfigureAwait(false);
                _outputError = error == Interop.Error.SUCCESS ? Interop.Error.EPIPE : error;
            }
            catch (ObjectDisposedException)
            {
                // Disconnect stopped the write.
                return;
            }

            if (_write is not null)
            {
                _write = null;
                if (_shutdownSend || _closed)
                {
                    // Ends the stream after the last data.
                    _output!.Dispose();
                }
                Signal(Interop.Sys.SocketEvents.Write);
            }
        }

        internal Interop.Error Send(ReadOnlySpan<byte> data, SocketFlags flags, out int sent)
        {
            sent = 0;
            Interop.Error error;
            if (IsDatagram)
            {
                error = CheckSendDatagram(flags);
                if (error == Interop.Error.SUCCESS)
                {
                    error = SendDatagram(data, default);
                    sent = error == Interop.Error.SUCCESS ? data.Length : 0;
                }
                return error;
            }

            error = CheckSend(flags);
            if (error != Interop.Error.SUCCESS || data.IsEmpty)
            {
                return error;
            }

            byte[] buffer = GetOutputBuffer(data.Length);
            int count = Math.Min(data.Length, buffer.Length);
            data.Slice(0, count).CopyTo(buffer);
            error = StartWrite(count);
            if (error == Interop.Error.SUCCESS)
            {
                sent = count;
            }
            return error;
        }

        internal Interop.Error SendMessage(Interop.Sys.MessageHeader* messageHeader, SocketFlags flags, long* sent)
        {
            *sent = 0;
            if (IsDatagram)
            {
                return SendDatagramMessage(messageHeader, flags, sent);
            }

            Interop.Error error = CheckSend(flags);
            if (error != Interop.Error.SUCCESS)
            {
                return error;
            }

            long total = 0;
            for (int i = 0; i < messageHeader->IOVectorCount; i++)
            {
                total += (long)messageHeader->IOVectors[i].Count;
            }
            if (total == 0)
            {
                return Interop.Error.SUCCESS;
            }

            byte[] buffer = GetOutputBuffer(total);
            int count = 0;
            for (int i = 0; i < messageHeader->IOVectorCount && count < buffer.Length; i++)
            {
                Interop.Sys.IOVector vector = messageHeader->IOVectors[i];
                int length = Math.Min((int)vector.Count, buffer.Length - count);
                new ReadOnlySpan<byte>(vector.Base, length).CopyTo(buffer.AsSpan(count));
                count += length;
            }

            error = StartWrite(count);
            if (error == Interop.Error.SUCCESS)
            {
                *sent = count;
            }
            return error;
        }

        internal Interop.Error SendFile(SafeHandle file, long offset, long count, out long sent)
        {
            sent = 0;
            if (IsDatagram)
            {
                return Interop.Error.EOPNOTSUPP;
            }

            Interop.Error error = CheckSend(SocketFlags.None);
            if (error != Interop.Error.SUCCESS || count == 0)
            {
                return error;
            }

            byte[] buffer = GetOutputBuffer(count);
            int length = RandomAccess.Read((SafeFileHandle)file, buffer.AsSpan(0, (int)Math.Min(count, buffer.Length)), offset);
            if (length == 0)
            {
                return Interop.Error.SUCCESS;
            }

            error = StartWrite(length);
            if (error == Interop.Error.SUCCESS)
            {
                sent = length;
            }
            return error;
        }

        internal Interop.Error GetBytesAvailable(out int available)
        {
            if (IsDatagram)
            {
                // The length of the next datagram.
                if (_hasLocalAddress)
                {
                    StartReceiveDatagram();
                }
                available = _datagram?.Length ?? 0;
                return Interop.Error.SUCCESS;
            }

            if (_state == State.Connected)
            {
                StartRead(MaxBufferSize);
            }
            available = _inputCount;
            return Interop.Error.SUCCESS;
        }

        internal Interop.Error Shutdown(SocketShutdown how)
        {
            if (_state != State.Connected)
            {
                return Interop.Error.ENOTCONN;
            }
            if (IsDatagram)
            {
                return ShutdownDatagram(how);
            }

            Interop.Sys.SocketEvents events = Interop.Sys.SocketEvents.None;
            if (how != SocketShutdown.Send && !_shutdownReceive)
            {
                StartReceiving();
                _shutdownReceive = true;
                _read = null;
                _input!.Dispose();
                _inputCount = 0;
                events |= Interop.Sys.SocketEvents.Read;
            }
            if (how != SocketShutdown.Receive && !_shutdownSend)
            {
                StartSending();
                _shutdownSend = true;
                // A write on its way ends the stream when it is done.
                if (_write is null)
                {
                    _output!.Dispose();
                }
                events |= Interop.Sys.SocketEvents.Write;
            }

            Signal(events);
            return Interop.Error.SUCCESS;
        }

        // Stops everything and drops the socket. What is still to be written goes out before the stream ends, unless the
        // connection is aborted.
        private void Release(bool abort)
        {
            _connect?.Cancel();
            if (IsDatagram)
            {
                StopReceiving();
                _datagram = null;
                // The host does not drop a socket that a send has on its way: AfterSendAsync does it then.
                if (_write is null)
                {
                    DropHandle();
                }
                return;
            }

            _read = null;
            _input?.Dispose();
            _inputCount = 0;
            _connections?.Dispose();
            DropConnection();

            if (abort)
            {
                _write = null;
            }
            if (_write is null)
            {
                _output?.Dispose();
            }

            DropHandle();
        }

        internal Interop.Error Disconnect()
        {
            if (_state != State.Disconnected)
            {
                Release(abort: true);
                _state = State.Disconnected;
                _shutdownReceive = _shutdownSend = true;
                Signal(Interop.Sys.SocketEvents.Read | Interop.Sys.SocketEvents.Write);
            }
            return Interop.Error.SUCCESS;
        }

        internal int Close()
        {
            _closed = true;
            s_sockets!.Remove(_descriptor);
            _context = null;
            Release(abort: false);
            Signal(Interop.Sys.SocketEvents.None);
            return 0;
        }

        internal static bool Any(Interop.PollEvent* events, uint count)
        {
            for (uint i = 0; i < count; i++)
            {
                if (events[i].FileDescriptor >= FirstDescriptor)
                {
                    return true;
                }
            }
            return false;
        }

        private Interop.PollEvents GetPollEvents(Interop.PollEvents wanted)
        {
            if (IsDatagram)
            {
                return GetDatagramPollEvents(wanted);
            }

            Interop.PollEvents events = Interop.PollEvents.POLLNONE;
            switch (_state)
            {
                case State.Connecting:
                    return events;
                case State.ConnectFailed:
                    return (wanted & (Interop.PollEvents.POLLIN | Interop.PollEvents.POLLOUT)) | Interop.PollEvents.POLLERR | Interop.PollEvents.POLLHUP;
                case State.Listening:
                    if ((wanted & Interop.PollEvents.POLLIN) != 0)
                    {
                        StartAccept();
                        if (_connection != 0 || _inputEnded)
                        {
                            events |= Interop.PollEvents.POLLIN;
                        }
                    }
                    return events;
                case State.Created:
                case State.Bound:
                case State.Disconnected:
                    return (wanted & Interop.PollEvents.POLLOUT) | Interop.PollEvents.POLLHUP;
            }

            if ((wanted & Interop.PollEvents.POLLIN) != 0)
            {
                StartRead(MinBufferSize);
                if (_inputCount != 0 || _inputEnded || _shutdownReceive)
                {
                    events |= Interop.PollEvents.POLLIN;
                }
                if (_inputError != Interop.Error.SUCCESS)
                {
                    events |= Interop.PollEvents.POLLERR;
                }
            }
            if ((wanted & Interop.PollEvents.POLLOUT) != 0 && (_write is null || _shutdownSend))
            {
                events |= Interop.PollEvents.POLLOUT;
            }
            if (_shutdownReceive && _shutdownSend)
            {
                events |= Interop.PollEvents.POLLHUP;
            }
            return events;
        }

#if FEATURE_WASM_COOPERATIVE_THREADS
        // The threads that wait in Poll. Each change of a socket wakes them all.
        private static int s_pollers;
        private static readonly object s_pollLock = new();

        internal static Interop.Error Poll(Interop.PollEvent* events, uint count, int timeout, uint* triggered)
        {
            Interop.Error error = PollOnce(events, count, triggered);
            if (timeout == 0 || *triggered != 0 || error != Interop.Error.SUCCESS)
            {
                return error;
            }

            long deadline = Environment.TickCount64 + timeout;
            lock (s_pollLock)
            {
                s_pollers++;
                try
                {
                    while (true)
                    {
                        error = PollOnce(events, count, triggered);
                        if (*triggered != 0 || error != Interop.Error.SUCCESS)
                        {
                            return error;
                        }

                        long remaining = timeout < 0 ? Timeout.Infinite : deadline - Environment.TickCount64;
                        if (timeout > 0 && remaining <= 0)
                        {
                            return error;
                        }
                        Monitor.Wait(s_pollLock, (int)remaining);
                    }
                }
                finally
                {
                    s_pollers--;
                }
            }
        }
        private static Interop.Error PollOnce(Interop.PollEvent* events, uint count, uint* triggered)
        {
            *triggered = 0;
#else
        // poll() over descriptors of both kinds. Socket and SocketPal only ask what is ready now: a wait would need another
        // thread, so Socket.Poll and Socket.Select take no timeout on single-threaded WASI.
        internal static Interop.Error Poll(Interop.PollEvent* events, uint count, int timeout, uint* triggered)
        {
            *triggered = 0;
            if (timeout != 0)
            {
                return Interop.Error.ENOTSUP;
            }
#endif

            for (uint i = 0; i < count; i++)
            {
                Interop.PollEvent* entry = events + i;
                entry->TriggeredEvents = Interop.PollEvents.POLLNONE;
                if (entry->FileDescriptor < FirstDescriptor)
                {
                    uint unused;
                    Interop.Error error = Interop.Sys.NativePoll(entry, 1, 0, &unused);
                    if (error != Interop.Error.SUCCESS)
                    {
                        return error;
                    }
                }
                else if (!TryGet(entry->FileDescriptor, out WasiPreview3Socket? socket))
                {
                    entry->TriggeredEvents = Interop.PollEvents.POLLNVAL;
                }
                else if (!socket.IsDatagram && socket._state is State.Created or State.Bound && count == 1)
                {
                    // As on preview 2: a TCP socket which never connected can't be polled.
                    return Interop.Error.ENOTCONN;
                }
                else
                {
                    entry->TriggeredEvents = socket.GetPollEvents(entry->Events);
                }

                if (entry->TriggeredEvents != Interop.PollEvents.POLLNONE)
                {
                    (*triggered)++;
                }
            }

            return Interop.Error.SUCCESS;
        }

        internal Interop.Error GetSockName(byte* socketAddress, int* socketAddressLen) =>
            GetAddress(peer: false, socketAddress, socketAddressLen);

        internal Interop.Error GetPeerName(byte* socketAddress, int* socketAddressLen) =>
            _state == State.Connected ? GetAddress(peer: true, socketAddress, socketAddressLen) : Interop.Error.ENOTCONN;

        private Interop.Error GetAddress(bool peer, byte* socketAddress, int* socketAddressLen)
        {
            int size = AddressFamily == AddressFamily.InterNetwork ? SocketAddressPal.IPv4AddressSize : SocketAddressPal.IPv6AddressSize;
            Span<byte> address = stackalloc byte[size];
            address.Clear();
            SocketAddressPal.SetAddressFamily(address, AddressFamily);

            // A socket that is not bound has the address and port zero.
            if (peer || _hasLocalAddress || _state is State.Bound or State.Listening or State.Connecting or State.Connected)
            {
                byte* result = stackalloc byte[AddressResultSize];
                switch (peer, IsDatagram)
                {
                    case (true, false):
                        Imports.GetRemoteAddress(_handle, (nint)result);
                        break;
                    case (false, false):
                        Imports.GetLocalAddress(_handle, (nint)result);
                        break;
                    case (true, true):
                        Imports.UdpGetRemoteAddress(_handle, (nint)result);
                        break;
                    case (false, true):
                        Imports.UdpGetLocalAddress(_handle, (nint)result);
                        break;
                }
                if (result[0] != 0)
                {
                    Interop.Error error = ReadError(result + 4);
                    if (peer)
                    {
                        return error;
                    }
                }
                else
                {
                    LiftAddress(result + 4, address);
                }
            }

            int length = Math.Min(size, *socketAddressLen);
            address.Slice(0, length).CopyTo(new Span<byte>(socketAddress, length));
            *socketAddressLen = length;
            return Interop.Error.SUCCESS;
        }

        // Reads an "ip-socket-address" as it is in memory into an address of the same family.
        private static void LiftAddress(byte* variant, Span<byte> address)
        {
            SocketAddressPal.SetPort(address, *(ushort*)(variant + 4));
            if (variant[0] == 0)
            {
                SocketAddressPal.SetIPv4Address(address, BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(variant + 6, 4)));
            }
            else
            {
                Span<byte> bytes = stackalloc byte[16];
                for (int group = 0; group < 8; group++)
                {
                    BinaryPrimitives.WriteUInt16BigEndian(bytes.Slice(2 * group), ((ushort*)(variant + 12))[group]);
                }
                SocketAddressPal.SetIPv6Address(address, bytes, *(uint*)(variant + 28));
            }
        }

        internal Interop.Error GetSockOpt(SocketOptionLevel level, SocketOptionName name, byte* value, int* length)
        {
            if (value is null || *length < sizeof(int))
            {
                return Interop.Error.EFAULT;
            }
            if (_handle == 0)
            {
                // Disconnected: there is no socket to ask.
                return Interop.Error.EINVAL;
            }

            ulong result = 0;
            Interop.Error error = Interop.Error.SUCCESS;
            switch (level, name)
            {
                case (SocketOptionLevel.Socket, SocketOptionName.Type):
                    result = (ulong)SocketType;
                    break;
                case (SocketOptionLevel.Socket, SocketOptionName.AcceptConnection):
                    result = _state == State.Listening ? 1UL : 0;
                    break;
                case (SocketOptionLevel.Socket, SocketOptionName.ReuseAddress):
                    result = _reuseAddress ? 1UL : 0;
                    break;
                case (SocketOptionLevel.Socket, SocketOptionName.ExclusiveAddressUse):
                    // The inverse of ReuseAddress, as in the native functions.
                    result = _reuseAddress ? 0UL : 1;
                    break;
                case (SocketOptionLevel.Tcp, SocketOptionName.NoDelay) when !IsDatagram:
                    result = _noDelay ? 1UL : 0;
                    break;
                case (SocketOptionLevel.IPv6, SocketOptionName.IPv6Only):
                    result = 1;
                    break;
                case (SocketOptionLevel.Socket, SocketOptionName.KeepAlive) when !IsDatagram:
                    error = Get(Imports.GetKeepAliveEnabled, 4, sizeof(byte), out result);
                    break;
                case (SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime) when !IsDatagram:
                    error = Get(Imports.GetKeepAliveIdleTime, 8, sizeof(ulong), out result);
                    result /= TimeSpan.NanosecondsPerTick * (ulong)TimeSpan.TicksPerSecond;
                    break;
                case (SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval) when !IsDatagram:
                    error = Get(Imports.GetKeepAliveInterval, 8, sizeof(ulong), out result);
                    result /= TimeSpan.NanosecondsPerTick * (ulong)TimeSpan.TicksPerSecond;
                    break;
                case (SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount) when !IsDatagram:
                    error = Get(Imports.GetKeepAliveCount, 4, sizeof(uint), out result);
                    break;
                case (SocketOptionLevel.IP, SocketOptionName.IpTimeToLive) when AddressFamily == AddressFamily.InterNetwork:
                case (SocketOptionLevel.IPv6, SocketOptionName.IpTimeToLive) when AddressFamily == AddressFamily.InterNetworkV6:
                    error = Get(IsDatagram ? Imports.UdpGetHopLimit : Imports.GetHopLimit, 4, sizeof(byte), out result);
                    break;
                case (SocketOptionLevel.Socket, SocketOptionName.ReceiveBuffer):
                    error = Get(IsDatagram ? Imports.UdpGetReceiveBufferSize : Imports.GetReceiveBufferSize, 8, sizeof(ulong), out result);
                    break;
                case (SocketOptionLevel.Socket, SocketOptionName.SendBuffer):
                    error = Get(IsDatagram ? Imports.UdpGetSendBufferSize : Imports.GetSendBufferSize, 8, sizeof(ulong), out result);
                    break;
                default:
                    return Interop.Error.ENOTSUP;
            }

            if (error == Interop.Error.SUCCESS)
            {
                *(int*)value = (int)Math.Min(result, int.MaxValue);
                *length = sizeof(int);
            }
            return error;
        }

        private Interop.Error Get(Action<int, nint> get, int offset, int size, out ulong value)
        {
            long* result = stackalloc long[3];
            get(_handle, (nint)result);
            byte* bytes = (byte*)result;
            value = 0;
            if (bytes[0] != 0)
            {
                return ReadError(bytes + offset);
            }

            value = size switch
            {
                sizeof(byte) => bytes[offset],
                sizeof(uint) => *(uint*)(bytes + offset),
                _ => *(ulong*)(bytes + offset),
            };
            return Interop.Error.SUCCESS;
        }

        internal Interop.Error SetSockOpt(SocketOptionLevel level, SocketOptionName name, byte* value, int length)
        {
            if (value is null || length < sizeof(int) || _handle == 0)
            {
                return Interop.Error.EINVAL;
            }

            int number = *(int*)value;
            Interop.Error error = Interop.Error.SUCCESS;
            switch (level, name)
            {
                case (SocketOptionLevel.Socket, SocketOptionName.ReuseAddress):
                    _reuseAddress = number != 0;
                    break;
                case (SocketOptionLevel.Socket, SocketOptionName.ExclusiveAddressUse):
                    _reuseAddress = number == 0;
                    break;
                case (SocketOptionLevel.Tcp, SocketOptionName.NoDelay) when !IsDatagram:
                    _noDelay = number != 0;
                    break;
                case (SocketOptionLevel.IPv6, SocketOptionName.IPv6Only):
                    // Always the case on WASI.
                    break;
                case (SocketOptionLevel.Socket, SocketOptionName.KeepAlive) when !IsDatagram:
                    error = Set(Imports.SetKeepAliveEnabled, number != 0 ? 1 : 0);
                    break;
                case (SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime) when !IsDatagram:
                    error = Set(Imports.SetKeepAliveIdleTime, number * TimeSpan.NanosecondsPerTick * TimeSpan.TicksPerSecond);
                    break;
                case (SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval) when !IsDatagram:
                    error = Set(Imports.SetKeepAliveInterval, number * TimeSpan.NanosecondsPerTick * TimeSpan.TicksPerSecond);
                    break;
                case (SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount) when !IsDatagram:
                    error = Set(Imports.SetKeepAliveCount, number);
                    break;
                case (SocketOptionLevel.IP, SocketOptionName.IpTimeToLive) when AddressFamily == AddressFamily.InterNetwork:
                case (SocketOptionLevel.IPv6, SocketOptionName.IpTimeToLive) when AddressFamily == AddressFamily.InterNetworkV6:
                    error = number is < 0 or > byte.MaxValue ? Interop.Error.EINVAL : Set(IsDatagram ? Imports.UdpSetHopLimit : Imports.SetHopLimit, number);
                    break;
                case (SocketOptionLevel.Socket, SocketOptionName.ReceiveBuffer):
                    error = Set(IsDatagram ? Imports.UdpSetReceiveBufferSize : Imports.SetReceiveBufferSize, (long)number);
                    break;
                case (SocketOptionLevel.Socket, SocketOptionName.SendBuffer):
                    error = Set(IsDatagram ? Imports.UdpSetSendBufferSize : Imports.SetSendBufferSize, (long)number);
                    break;
                default:
                    return Interop.Error.ENOTSUP;
            }

            if (error == Interop.Error.SUCCESS)
            {
                (_options ??= new()).Add(new Option(level, name, new ReadOnlySpan<byte>(value, length).ToArray()));
            }
            return error;
        }

        private Interop.Error Set(Action<int, int, nint> set, int value)
        {
            byte* result = stackalloc byte[ResultSize];
            set(_handle, value, (nint)result);
            return ReadResult((nint)result);
        }

        private Interop.Error Set(Action<int, long, nint> set, long value)
        {
            byte* result = stackalloc byte[ResultSize];
            set(_handle, value, (nint)result);
            return ReadResult((nint)result);
        }

        // wasi:sockets has no SO_LINGER: Socket only lets an application disable it on WASI.
        internal Interop.Error SetLingerOption(Interop.Sys.LingerOption* option) =>
            option->OnOff == 0 ? Interop.Error.SUCCESS : Interop.Error.ENOTSUP;

        internal Interop.Error GetLingerOption(Interop.Sys.LingerOption* option)
        {
            *option = default;
            return Interop.Error.SUCCESS;
        }

        internal bool IsListening => _state == State.Listening;

        // variant error-code, in the order of its cases.
        private static Interop.Error ReadError(byte* error)
        {
            // "other" has an optional message, which the host allocated with "cabi_realloc", realloc of the C library.
            if (error[0] == 14 && error[4] != 0 && *(int*)(error + 12) != 0)
            {
                NativeMemory.Free((void*)*(nint*)(error + 8));
            }

            return error[0] switch
            {
                0 => Interop.Error.EACCES,
                1 => Interop.Error.EOPNOTSUPP,
                2 => Interop.Error.EINVAL,
                3 => Interop.Error.ENOMEM,
                4 => Interop.Error.ETIMEDOUT,
                5 => Interop.Error.EINVAL,
                6 => Interop.Error.EADDRNOTAVAIL,
                7 => Interop.Error.EADDRINUSE,
                8 => Interop.Error.EHOSTUNREACH,
                9 => Interop.Error.ECONNREFUSED,
                10 => Interop.Error.EPIPE,
                11 => Interop.Error.ECONNRESET,
                12 => Interop.Error.ECONNABORTED,
                13 => Interop.Error.EMSGSIZE,
                _ => Interop.Error.EIO,
            };
        }
    }
}
