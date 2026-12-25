// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Net.Sockets;
using System.Runtime.InteropServices;

// The socket functions of "Interop.Sys" for WASI, in place of the files in Common, with the same names and signatures.
// On preview 2 they call the native functions. On preview 3 (WasiVersion=p3) a TCP or UDP socket is a descriptor that
// WasiPreview3Socket implements over wasi:sockets 0.3, and only the other descriptors are the ones of the C library. The
// compiler removes the preview 3 calls elsewhere, through the feature switch of WasiPreview3Socket.IsSupported.
internal static partial class Interop
{
    internal static unsafe partial class Sys
    {
        internal struct LingerOption
        {
            public int OnOff;   // Non-zero to enable linger
            public int Seconds; // Number of seconds to linger for
        }

        internal struct MessageHeader
        {
            public byte* SocketAddress;
            public IOVector* IOVectors;
            public byte* ControlBuffer;
            public int SocketAddressLen;
            public int IOVectorCount;
            public int ControlBufferLen;
            public SocketFlags Flags;
        }

        internal static Error Socket(int addressFamily, int socketType, int protocolType, IntPtr* socket) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.Handles(addressFamily, socketType, protocolType) ?
                WasiPreview3Socket.Create((AddressFamily)addressFamily, (SocketType)socketType, socket) :
                NativeSocket(addressFamily, socketType, protocolType, socket);

        internal static int Close(IntPtr fd) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(fd, out WasiPreview3Socket? socket) ? socket.Close() : NativeClose(fd);

        internal static Error Disconnect(IntPtr socket) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3) ? p3.Disconnect() : NativeDisconnect(socket);

        internal static Error Accept(SafeHandle socket, byte* socketAddress, int* socketAddressLen, IntPtr* acceptedFd) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3) ?
                p3.Accept(socketAddress, socketAddressLen, acceptedFd) :
                NativeAccept(socket, socketAddress, socketAddressLen, acceptedFd);

        internal static Error Bind(SafeHandle socket, ProtocolType socketProtocolType, ReadOnlySpan<byte> socketAddress) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3) ?
                p3.Bind(socketAddress) :
                NativeBind(socket, socketProtocolType, socketAddress, socketAddress.Length);

        internal static Error Listen(SafeHandle socket, int backlog) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3) ?
                p3.Listen(backlog) :
                NativeListen(socket, backlog);

        internal static Error Connect(SafeHandle socket, byte* socketAddress, int socketAddressLen) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3) ?
                p3.Connect(new ReadOnlySpan<byte>(socketAddress, socketAddressLen)) :
                NativeConnect(socket, socketAddress, socketAddressLen);

        internal static Error Connectx(SafeHandle socket, byte* socketAddress, int socketAddressLen, Span<byte> buffer, int bufferLen, int enableTfo, int* sent)
        {
            if (WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3))
            {
                // The caller sends the data once the socket is connected.
                *sent = 0;
                return p3.Connect(new ReadOnlySpan<byte>(socketAddress, socketAddressLen));
            }

            return NativeConnectx(socket, socketAddress, socketAddressLen, buffer, bufferLen, enableTfo, sent);
        }

        internal static Error Shutdown(SafeHandle socket, SocketShutdown how) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3) ? p3.Shutdown(how) : NativeShutdown(socket, how);

        internal static Error Shutdown(IntPtr socket, SocketShutdown how) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3) ? p3.Shutdown(how) : NativeShutdown(socket, how);

        internal static Error Receive(SafeHandle socket, byte* buffer, int bufferLen, SocketFlags flags, int* received) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3) ?
                p3.Receive(new Span<byte>(buffer, bufferLen), flags, out *received) :
                NativeReceive(socket, buffer, bufferLen, flags, received);

        internal static Error ReceiveMessage(SafeHandle socket, MessageHeader* messageHeader, SocketFlags flags, long* received) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3) ?
                p3.ReceiveMessage(messageHeader, flags, received) :
                NativeReceiveMessage(socket, messageHeader, flags, received);

        internal static Error Send(SafeHandle socket, byte* buffer, int bufferLen, SocketFlags flags, int* sent) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3) ?
                p3.Send(new ReadOnlySpan<byte>(buffer, bufferLen), flags, out *sent) :
                NativeSend(socket, buffer, bufferLen, flags, sent);

        internal static Error SendMessage(SafeHandle socket, MessageHeader* messageHeader, SocketFlags flags, long* sent) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3) ?
                p3.SendMessage(messageHeader, flags, sent) :
                NativeSendMessage(socket, messageHeader, flags, sent);

        internal static Error SendFile(SafeHandle out_fd, SafeHandle in_fd, long offset, long count, out long sent) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(out_fd, out WasiPreview3Socket? p3) ?
                p3.SendFile(in_fd, offset, count, out sent) :
                NativeSendFile(out_fd, in_fd, offset, count, out sent);

        internal static Error GetBytesAvailable(SafeHandle socket, int* available) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3) ?
                p3.GetBytesAvailable(out *available) :
                NativeGetBytesAvailable(socket, available);

        internal static Error GetAtOutOfBandMark(SafeHandle socket, int* atMark) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out _) ? Error.ENOTSUP : NativeGetAtOutOfBandMark(socket, atMark);

        internal static Error GetSockName(SafeHandle socket, byte* socketAddress, int* socketAddressLen) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3) ?
                p3.GetSockName(socketAddress, socketAddressLen) :
                NativeGetSockName(socket, socketAddress, socketAddressLen);

        internal static Error GetPeerName(SafeHandle socket, byte* socketAddress, int* socketAddressLen) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3) ?
                p3.GetPeerName(socketAddress, socketAddressLen) :
                NativeGetPeerName(socket, socketAddress, socketAddressLen);

        internal static Error GetSocketErrorOption(SafeHandle socket, Error* socketError) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3) ?
                p3.GetSocketError(out *socketError) :
                NativeGetSocketErrorOption(socket, socketError);

        internal static Error GetSocketType(SafeSocketHandle socket, out AddressFamily addressFamily, out SocketType socketType, out ProtocolType protocolType, out bool isListening)
        {
            if (WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3))
            {
                addressFamily = p3.AddressFamily;
                socketType = p3.SocketType;
                protocolType = p3.IsDatagram ? ProtocolType.Udp : ProtocolType.Tcp;
                isListening = p3.IsListening;
                return Error.SUCCESS;
            }

            return NativeGetSocketType(socket, out addressFamily, out socketType, out protocolType, out isListening);
        }

        // An option that a preview 3 socket does not have moves it to the C library, while that is possible.
        internal static Error GetSockOpt(SafeHandle socket, SocketOptionLevel optionLevel, SocketOptionName optionName, byte* optionValue, int* optionLen)
        {
            if (WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3))
            {
                Error error = p3.GetSockOpt(optionLevel, optionName, optionValue, optionLen);
                if (error != Error.ENOTSUP || !p3.CanMoveToCLibrary || (error = p3.MoveToCLibrary(socket)) != Error.SUCCESS)
                {
                    return error;
                }
            }

            return NativeGetSockOpt(socket, optionLevel, optionName, optionValue, optionLen);
        }

        internal static Error GetSockOpt(IntPtr socket, SocketOptionLevel optionLevel, SocketOptionName optionName, byte* optionValue, int* optionLen) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3) ?
                p3.GetSockOpt(optionLevel, optionName, optionValue, optionLen) :
                NativeGetSockOpt(socket, optionLevel, optionName, optionValue, optionLen);

        internal static Error GetRawSockOpt(SafeHandle socket, int optionLevel, int optionName, byte* optionValue, int* optionLen)
        {
            if (WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3))
            {
                Error error = p3.CanMoveToCLibrary ? p3.MoveToCLibrary(socket) : Error.ENOTSUP;
                if (error != Error.SUCCESS)
                {
                    return error;
                }
            }

            return NativeGetRawSockOpt(socket, optionLevel, optionName, optionValue, optionLen);
        }

        internal static Error SetSockOpt(SafeHandle socket, SocketOptionLevel optionLevel, SocketOptionName optionName, byte* optionValue, int optionLen)
        {
            if (WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3))
            {
                Error error = p3.SetSockOpt(optionLevel, optionName, optionValue, optionLen);
                if (error != Error.ENOTSUP || !p3.CanMoveToCLibrary || (error = p3.MoveToCLibrary(socket)) != Error.SUCCESS)
                {
                    return error;
                }
            }

            return NativeSetSockOpt(socket, optionLevel, optionName, optionValue, optionLen);
        }

        internal static Error SetSockOpt(IntPtr socket, SocketOptionLevel optionLevel, SocketOptionName optionName, byte* optionValue, int optionLen) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3) ?
                p3.SetSockOpt(optionLevel, optionName, optionValue, optionLen) :
                NativeSetSockOpt(socket, optionLevel, optionName, optionValue, optionLen);

        internal static Error SetRawSockOpt(SafeHandle socket, int optionLevel, int optionName, byte* optionValue, int optionLen)
        {
            if (WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3))
            {
                Error error = p3.CanMoveToCLibrary ? p3.MoveToCLibrary(socket) : Error.ENOTSUP;
                if (error != Error.SUCCESS)
                {
                    return error;
                }
            }

            return NativeSetRawSockOpt(socket, optionLevel, optionName, optionValue, optionLen);
        }

        internal static Error GetLingerOption(SafeHandle socket, LingerOption* option) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3) ?
                p3.GetLingerOption(option) :
                NativeGetLingerOption(socket, option);

        internal static Error SetLingerOption(SafeHandle socket, LingerOption* option) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3) ?
                p3.SetLingerOption(option) :
                NativeSetLingerOption(socket, option);

        internal static Error SetLingerOption(IntPtr socket, LingerOption* option) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out WasiPreview3Socket? p3) ?
                p3.SetLingerOption(option) :
                NativeSetLingerOption(socket, option);

        // Timeouts are for synchronous operations, which Socket does not have on single-threaded WASI.
        internal static Error SetSendTimeout(SafeHandle socket, int millisecondsTimeout) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out _) ? Error.SUCCESS : NativeSetSendTimeout(socket, millisecondsTimeout);

        internal static Error SetReceiveTimeout(SafeHandle socket, int millisecondsTimeout) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.TryGet(socket, out _) ? Error.SUCCESS : NativeSetReceiveTimeout(socket, millisecondsTimeout);

        internal static Error Poll(PollEvent* pollEvents, uint eventCount, int timeout, uint* triggered) =>
            WasiPreview3Socket.IsSupported && WasiPreview3Socket.Any(pollEvents, eventCount) ?
                WasiPreview3Socket.Poll(pollEvents, eventCount, timeout, triggered) :
                NativePoll(pollEvents, eventCount, timeout, triggered);

        internal static Error Poll(SafeHandle fd, PollEvents events, int timeout, out PollEvents triggered)
        {
            bool gotRef = false;
            try
            {
                fd.DangerousAddRef(ref gotRef);

                var pollEvent = new PollEvent
                {
                    FileDescriptor = fd.DangerousGetHandle().ToInt32(),
                    Events = events,
                };

                uint unused;
                Error err = Poll(&pollEvent, 1, timeout, &unused);
                triggered = pollEvent.TriggeredEvents;
                return err;
            }
            finally
            {
                if (gotRef)
                {
                    fd.DangerousRelease();
                }
            }
        }

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_Socket")]
        internal static partial Error NativeSocket(int addressFamily, int socketType, int protocolType, IntPtr* socket);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_Close", SetLastError = true)]
        private static partial int NativeClose(IntPtr fd);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_Disconnect")]
        private static partial Error NativeDisconnect(IntPtr socket);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_Accept")]
        private static partial Error NativeAccept(SafeHandle socket, byte* socketAddress, int* socketAddressLen, IntPtr* acceptedFd);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_Bind")]
        internal static partial Error NativeBind(SafeHandle socket, ProtocolType socketProtocolType, ReadOnlySpan<byte> socketAddress, int socketAddressLen);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_Listen")]
        private static partial Error NativeListen(SafeHandle socket, int backlog);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_Connect")]
        private static partial Error NativeConnect(SafeHandle socket, byte* socketAddress, int socketAddressLen);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_Connectx")]
        private static partial Error NativeConnectx(SafeHandle socket, byte* socketAddress, int socketAddressLen, Span<byte> buffer, int bufferLen, int enableTfo, int* sent);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_Shutdown")]
        private static partial Error NativeShutdown(SafeHandle socket, SocketShutdown how);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_Shutdown")]
        private static partial Error NativeShutdown(IntPtr socket, SocketShutdown how);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_Receive")]
        private static partial Error NativeReceive(SafeHandle socket, byte* buffer, int bufferLen, SocketFlags flags, int* received);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_ReceiveMessage")]
        private static partial Error NativeReceiveMessage(SafeHandle socket, MessageHeader* messageHeader, SocketFlags flags, long* received);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_Send")]
        private static partial Error NativeSend(SafeHandle socket, byte* buffer, int bufferLen, SocketFlags flags, int* sent);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_SendMessage")]
        private static partial Error NativeSendMessage(SafeHandle socket, MessageHeader* messageHeader, SocketFlags flags, long* sent);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_SendFile", SetLastError = true)]
        private static partial Error NativeSendFile(SafeHandle out_fd, SafeHandle in_fd, long offset, long count, out long sent);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_GetBytesAvailable")]
        private static partial Error NativeGetBytesAvailable(SafeHandle socket, int* available);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_GetAtOutOfBandMark")]
        private static partial Error NativeGetAtOutOfBandMark(SafeHandle socket, int* atMark);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_GetSockName")]
        private static partial Error NativeGetSockName(SafeHandle socket, byte* socketAddress, int* socketAddressLen);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_GetPeerName")]
        private static partial Error NativeGetPeerName(SafeHandle socket, byte* socketAddress, int* socketAddressLen);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_GetSocketErrorOption")]
        private static partial Error NativeGetSocketErrorOption(SafeHandle socket, Error* socketError);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_GetSocketType")]
        private static partial Error NativeGetSocketType(SafeSocketHandle socket, out AddressFamily addressFamily, out SocketType socketType, out ProtocolType protocolType, [MarshalAs(UnmanagedType.Bool)] out bool isListening);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_GetSockOpt")]
        private static partial Error NativeGetSockOpt(SafeHandle socket, SocketOptionLevel optionLevel, SocketOptionName optionName, byte* optionValue, int* optionLen);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_GetSockOpt")]
        private static partial Error NativeGetSockOpt(IntPtr socket, SocketOptionLevel optionLevel, SocketOptionName optionName, byte* optionValue, int* optionLen);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_GetRawSockOpt")]
        private static partial Error NativeGetRawSockOpt(SafeHandle socket, int optionLevel, int optionName, byte* optionValue, int* optionLen);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_SetSockOpt")]
        private static partial Error NativeSetSockOpt(SafeHandle socket, SocketOptionLevel optionLevel, SocketOptionName optionName, byte* optionValue, int optionLen);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_SetSockOpt")]
        internal static partial Error NativeSetSockOpt(IntPtr socket, SocketOptionLevel optionLevel, SocketOptionName optionName, byte* optionValue, int optionLen);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_SetRawSockOpt")]
        private static partial Error NativeSetRawSockOpt(SafeHandle socket, int optionLevel, int optionName, byte* optionValue, int optionLen);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_GetLingerOption")]
        private static partial Error NativeGetLingerOption(SafeHandle socket, LingerOption* option);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_SetLingerOption")]
        private static partial Error NativeSetLingerOption(SafeHandle socket, LingerOption* option);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_SetLingerOption")]
        private static partial Error NativeSetLingerOption(IntPtr socket, LingerOption* option);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_SetSendTimeout")]
        private static partial Error NativeSetSendTimeout(SafeHandle socket, int millisecondsTimeout);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_SetReceiveTimeout")]
        private static partial Error NativeSetReceiveTimeout(SafeHandle socket, int millisecondsTimeout);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_Poll")]
        internal static partial Error NativePoll(PollEvent* pollEvents, uint eventCount, int timeout, uint* triggered);
    }
}
