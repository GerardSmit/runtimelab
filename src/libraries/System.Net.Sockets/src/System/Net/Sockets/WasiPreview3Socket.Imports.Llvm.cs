// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.InteropServices;

namespace System.Net.Sockets
{
    internal sealed partial class WasiPreview3Socket
    {
        // The functions of wasi:sockets/types@0.3.0 in the canonical ABI, for the types in WasiPreview3Sockets.wit of the
        // build integration. The stream and future built-ins are the ones of the function that has the type: in "send" the
        // stream is number 0 and the future number 1, and so in "receive".
#pragma warning disable SYSLIB1054 // LibraryImport does not pass WasmImportLinkage on to the import that it generates.
        private static class Imports
        {
            private const string Types = "wasi:sockets/types@0.3.0";
            private const string SendName = "[method]tcp-socket.send";
            private const string ReceiveName = "[method]tcp-socket.receive";
            private const string ListenName = "[method]tcp-socket.listen";

            [DllImport(Types, EntryPoint = "[method]tcp-socket.bind"), WasmImportLinkage]
            internal static extern void Bind(int socket, int addressCase, int p1, int p2, int p3, int p4, int p5, int p6, int p7, int p8, int p9, int p10, int p11, nint result);

            [DllImport(Types, EntryPoint = "[method]tcp-socket.set-listen-backlog-size"), WasmImportLinkage]
            internal static extern void SetListenBacklogSize(int socket, long value, nint result);

            [DllImport(Types, EntryPoint = ListenName), WasmImportLinkage]
            internal static extern void Listen(int socket, nint result);

            // The stream of "listen" has sockets, whose handles take four bytes each.
            [DllImport(Types, EntryPoint = "[async-lower][stream-read-0]" + ListenName), WasmImportLinkage]
            internal static extern int ListenRead(int stream, nint buffer, int count);

            [DllImport(Types, EntryPoint = "[stream-cancel-read-0]" + ListenName), WasmImportLinkage]
            internal static extern int ListenCancelRead(int stream);

            [DllImport(Types, EntryPoint = "[stream-drop-readable-0]" + ListenName), WasmImportLinkage]
            internal static extern void ListenDropReadable(int stream);

            [DllImport(Types, EntryPoint = "[static]tcp-socket.create"), WasmImportLinkage]
            internal static extern void Create(int addressFamily, nint result);

            [DllImport(Types, EntryPoint = "[resource-drop]tcp-socket"), WasmImportLinkage]
            internal static extern void Drop(int socket);

            // The parameters are more than an async call takes, so they are in memory.
            [DllImport(Types, EntryPoint = "[async-lower][method]tcp-socket.connect"), WasmImportLinkage]
            internal static extern int Connect(nint parameters, nint result);

            [DllImport(Types, EntryPoint = "[method]tcp-socket.get-local-address"), WasmImportLinkage]
            internal static extern void GetLocalAddress(int socket, nint result);

            [DllImport(Types, EntryPoint = "[method]tcp-socket.get-remote-address"), WasmImportLinkage]
            internal static extern void GetRemoteAddress(int socket, nint result);

            [DllImport(Types, EntryPoint = SendName), WasmImportLinkage]
            internal static extern int Send(int socket, int stream);

            [DllImport(Types, EntryPoint = "[stream-new-0]" + SendName), WasmImportLinkage]
            internal static extern long SendStreamNew();

            [DllImport(Types, EntryPoint = "[async-lower][stream-write-0]" + SendName), WasmImportLinkage]
            internal static extern int SendWrite(int stream, nint buffer, int length);

            [DllImport(Types, EntryPoint = "[stream-cancel-write-0]" + SendName), WasmImportLinkage]
            internal static extern int SendCancelWrite(int stream);

            [DllImport(Types, EntryPoint = "[stream-drop-writable-0]" + SendName), WasmImportLinkage]
            internal static extern void SendDropWritable(int stream);

            [DllImport(Types, EntryPoint = "[async-lower][future-read-1]" + SendName), WasmImportLinkage]
            internal static extern int SendFutureRead(int future, nint buffer);

            [DllImport(Types, EntryPoint = "[future-cancel-read-1]" + SendName), WasmImportLinkage]
            internal static extern int SendFutureCancelRead(int future);

            [DllImport(Types, EntryPoint = "[future-drop-readable-1]" + SendName), WasmImportLinkage]
            internal static extern void SendFutureDropReadable(int future);

            [DllImport(Types, EntryPoint = ReceiveName), WasmImportLinkage]
            internal static extern void Receive(int socket, nint result);

            [DllImport(Types, EntryPoint = "[async-lower][stream-read-0]" + ReceiveName), WasmImportLinkage]
            internal static extern int ReceiveRead(int stream, nint buffer, int length);

            [DllImport(Types, EntryPoint = "[stream-cancel-read-0]" + ReceiveName), WasmImportLinkage]
            internal static extern int ReceiveCancelRead(int stream);

            [DllImport(Types, EntryPoint = "[stream-drop-readable-0]" + ReceiveName), WasmImportLinkage]
            internal static extern void ReceiveDropReadable(int stream);

            [DllImport(Types, EntryPoint = "[async-lower][future-read-1]" + ReceiveName), WasmImportLinkage]
            internal static extern int ReceiveFutureRead(int future, nint buffer);

            [DllImport(Types, EntryPoint = "[future-cancel-read-1]" + ReceiveName), WasmImportLinkage]
            internal static extern int ReceiveFutureCancelRead(int future);

            [DllImport(Types, EntryPoint = "[future-drop-readable-1]" + ReceiveName), WasmImportLinkage]
            internal static extern void ReceiveFutureDropReadable(int future);

            [DllImport(Types, EntryPoint = "[method]tcp-socket.get-keep-alive-enabled"), WasmImportLinkage]
            internal static extern void GetKeepAliveEnabled(int socket, nint result);

            [DllImport(Types, EntryPoint = "[method]tcp-socket.set-keep-alive-enabled"), WasmImportLinkage]
            internal static extern void SetKeepAliveEnabled(int socket, int value, nint result);

            [DllImport(Types, EntryPoint = "[method]tcp-socket.get-keep-alive-idle-time"), WasmImportLinkage]
            internal static extern void GetKeepAliveIdleTime(int socket, nint result);

            [DllImport(Types, EntryPoint = "[method]tcp-socket.set-keep-alive-idle-time"), WasmImportLinkage]
            internal static extern void SetKeepAliveIdleTime(int socket, long value, nint result);

            [DllImport(Types, EntryPoint = "[method]tcp-socket.get-keep-alive-interval"), WasmImportLinkage]
            internal static extern void GetKeepAliveInterval(int socket, nint result);

            [DllImport(Types, EntryPoint = "[method]tcp-socket.set-keep-alive-interval"), WasmImportLinkage]
            internal static extern void SetKeepAliveInterval(int socket, long value, nint result);

            [DllImport(Types, EntryPoint = "[method]tcp-socket.get-keep-alive-count"), WasmImportLinkage]
            internal static extern void GetKeepAliveCount(int socket, nint result);

            [DllImport(Types, EntryPoint = "[method]tcp-socket.set-keep-alive-count"), WasmImportLinkage]
            internal static extern void SetKeepAliveCount(int socket, int value, nint result);

            [DllImport(Types, EntryPoint = "[method]tcp-socket.get-hop-limit"), WasmImportLinkage]
            internal static extern void GetHopLimit(int socket, nint result);

            [DllImport(Types, EntryPoint = "[method]tcp-socket.set-hop-limit"), WasmImportLinkage]
            internal static extern void SetHopLimit(int socket, int value, nint result);

            [DllImport(Types, EntryPoint = "[method]tcp-socket.get-receive-buffer-size"), WasmImportLinkage]
            internal static extern void GetReceiveBufferSize(int socket, nint result);

            [DllImport(Types, EntryPoint = "[method]tcp-socket.set-receive-buffer-size"), WasmImportLinkage]
            internal static extern void SetReceiveBufferSize(int socket, long value, nint result);

            [DllImport(Types, EntryPoint = "[method]tcp-socket.get-send-buffer-size"), WasmImportLinkage]
            internal static extern void GetSendBufferSize(int socket, nint result);

            [DllImport(Types, EntryPoint = "[method]tcp-socket.set-send-buffer-size"), WasmImportLinkage]
            internal static extern void SetSendBufferSize(int socket, long value, nint result);

            private const string UdpSendName = "[async-lower][method]udp-socket.send";

            [DllImport(Types, EntryPoint = "[static]udp-socket.create"), WasmImportLinkage]
            internal static extern void UdpCreate(int addressFamily, nint result);

            [DllImport(Types, EntryPoint = "[resource-drop]udp-socket"), WasmImportLinkage]
            internal static extern void UdpDrop(int socket);

            [DllImport(Types, EntryPoint = "[method]udp-socket.bind"), WasmImportLinkage]
            internal static extern void UdpBind(int socket, int addressCase, int p1, int p2, int p3, int p4, int p5, int p6, int p7, int p8, int p9, int p10, int p11, nint result);

            [DllImport(Types, EntryPoint = "[method]udp-socket.connect"), WasmImportLinkage]
            internal static extern void UdpConnect(int socket, int addressCase, int p1, int p2, int p3, int p4, int p5, int p6, int p7, int p8, int p9, int p10, int p11, nint result);

            // The parameters are more than an async call takes, so they are in memory.
            [DllImport(Types, EntryPoint = UdpSendName), WasmImportLinkage]
            internal static extern int UdpSend(nint parameters, nint result);

            [DllImport(Types, EntryPoint = "[async-lower][method]udp-socket.receive"), WasmImportLinkage]
            internal static extern int UdpReceive(int socket, nint result);

            [DllImport(Types, EntryPoint = "[method]udp-socket.get-local-address"), WasmImportLinkage]
            internal static extern void UdpGetLocalAddress(int socket, nint result);

            [DllImport(Types, EntryPoint = "[method]udp-socket.get-remote-address"), WasmImportLinkage]
            internal static extern void UdpGetRemoteAddress(int socket, nint result);

            [DllImport(Types, EntryPoint = "[method]udp-socket.get-unicast-hop-limit"), WasmImportLinkage]
            internal static extern void UdpGetHopLimit(int socket, nint result);

            [DllImport(Types, EntryPoint = "[method]udp-socket.set-unicast-hop-limit"), WasmImportLinkage]
            internal static extern void UdpSetHopLimit(int socket, int value, nint result);

            [DllImport(Types, EntryPoint = "[method]udp-socket.get-receive-buffer-size"), WasmImportLinkage]
            internal static extern void UdpGetReceiveBufferSize(int socket, nint result);

            [DllImport(Types, EntryPoint = "[method]udp-socket.set-receive-buffer-size"), WasmImportLinkage]
            internal static extern void UdpSetReceiveBufferSize(int socket, long value, nint result);

            [DllImport(Types, EntryPoint = "[method]udp-socket.get-send-buffer-size"), WasmImportLinkage]
            internal static extern void UdpGetSendBufferSize(int socket, nint result);

            [DllImport(Types, EntryPoint = "[method]udp-socket.set-send-buffer-size"), WasmImportLinkage]
            internal static extern void UdpSetSendBufferSize(int socket, long value, nint result);
        }
#pragma warning restore SYSLIB1054
    }
}
