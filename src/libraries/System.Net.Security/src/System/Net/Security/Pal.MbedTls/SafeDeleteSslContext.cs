// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

internal static partial class Interop
{
    // src/native/libs/System.Native/embedded/pal_tls.c
    internal static partial class MbedTls
    {
        internal const int Ok = 0;
        internal const int NeedData = 1;
        internal const int Closed = 2;

        internal const int Tls12 = 1;
        internal const int Tls13 = 2;

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_TlsCreate", StringMarshalling = StringMarshalling.Utf8)]
        internal static unsafe partial int Create(string? serverName, int versions, byte* protocols, int protocolsLength, out IntPtr session);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_TlsDestroy")]
        internal static partial void Destroy(IntPtr session);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_TlsHandshake")]
        internal static unsafe partial int Handshake(SafeDeleteSslContext session, byte* input, int inputLength, out int consumed);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_TlsRead")]
        internal static unsafe partial int Read(SafeDeleteSslContext session, byte* input, int inputLength, out int consumed, byte* buffer, int bufferLength, out int written);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_TlsWrite")]
        internal static unsafe partial int Write(SafeDeleteSslContext session, byte* buffer, int length);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_TlsShutdown")]
        internal static partial int Shutdown(SafeDeleteSslContext session);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_TlsSendAlert")]
        internal static partial int SendAlert(SafeDeleteSslContext session, int alert);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_TlsTakeOutput")]
        internal static unsafe partial int TakeOutput(SafeDeleteSslContext session, byte* buffer, int length);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_TlsGetPeerCertificate")]
        internal static unsafe partial byte* GetPeerCertificate(SafeDeleteSslContext session, int index, out int length);

        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_TlsGetInfo")]
        internal static unsafe partial void GetInfo(SafeDeleteSslContext session, out int version, out int cipherSuite, out byte* protocol);

        internal static Exception CreateException(int error) => new IOException(error switch
        {
            // PSA_ERROR_INSUFFICIENT_ENTROPY
            -148 => "TLS (https) needs a secure random source, and this device has none.",
            // PSA_ERROR_INSUFFICIENT_MEMORY
            -141 => "There is not enough memory for a TLS connection.",
            // MBEDTLS_ERR_SSL_FATAL_ALERT_MESSAGE
            -0x7780 => "The server refused the TLS connection.",
            // MBEDTLS_ERR_SSL_BAD_PROTOCOL_VERSION
            -0x6E80 => "The server has no version of TLS that this platform has: 1.2 and 1.3.",
            _ => $"The TLS connection failed with the error -0x{-error:X4} of Mbed TLS.",
        });
    }
}

namespace System.Net
{
    /// <summary>A TLS client of Mbed TLS.</summary>
    internal sealed class SafeDeleteSslContext : SafeDeleteContext
    {
        private static readonly SslProtocols[] s_orderedSslProtocols = { SslProtocols.Tls12, SslProtocols.Tls13 };

        internal unsafe SafeDeleteSslContext(SslAuthenticationOptions options)
            : base(IntPtr.Zero)
        {
            if (options.IsServer || options.CertificateContext != null)
            {
                throw new PlatformNotSupportedException("This platform has no TLS servers and no client certificates.");
            }
#pragma warning disable SYSLIB0040 // NoEncryption and AllowNoEncryption are obsolete
            if (options.EncryptionPolicy == EncryptionPolicy.NoEncryption)
#pragma warning restore SYSLIB0040
            {
                throw new PlatformNotSupportedException(SR.Format(SR.net_encryptionpolicy_notsupported, options.EncryptionPolicy));
            }

            int versions = Interop.MbedTls.Tls12 | Interop.MbedTls.Tls13;
            if (options.EnabledSslProtocols != SslProtocols.None)
            {
                (int min, int max) = options.EnabledSslProtocols.ValidateContiguous(s_orderedSslProtocols);
                versions = (min == 0 ? Interop.MbedTls.Tls12 : 0) | (max == 1 ? Interop.MbedTls.Tls13 : 0);
            }

            string? serverName = options.TargetHost;
            if (string.IsNullOrEmpty(serverName) || IPAddress.IsValid(serverName))
            {
                serverName = null;
            }
            else if (!Ascii.IsValid(serverName))
            {
                serverName = new IdnMapping().GetAscii(serverName);
            }

            List<byte> protocols = new List<byte>();
            if (options.ApplicationProtocols != null)
            {
                foreach (SslApplicationProtocol protocol in options.ApplicationProtocols)
                {
                    protocols.AddRange(protocol.Protocol.Span);
                    protocols.Add(0);
                }
            }

            int error;
            IntPtr session;
            fixed (byte* protocolsPointer = CollectionsMarshal.AsSpan(protocols))
            {
                error = Interop.MbedTls.Create(serverName, versions, protocolsPointer, protocols.Count, out session);
            }
            if (error != Interop.MbedTls.Ok)
            {
                throw Interop.MbedTls.CreateException(error);
            }
            SetHandle(session);
        }

        protected override bool ReleaseHandle()
        {
            Interop.MbedTls.Destroy(handle);
            return true;
        }

        internal unsafe void TakeOutput(ref ProtocolToken token)
        {
            int length = Interop.MbedTls.TakeOutput(this, null, 0);
            if (length > 0)
            {
                token.EnsureAvailableSpace(length);
                fixed (byte* buffer = token.AvailableSpan)
                {
                    Interop.MbedTls.TakeOutput(this, buffer, length);
                }
                token.Size += length;
            }
        }

        internal unsafe X509Certificate2? GetPeerCertificate(int index)
        {
            bool added = false;
            try
            {
                DangerousAddRef(ref added);
                byte* certificate = Interop.MbedTls.GetPeerCertificate(this, index, out int length);
                return certificate == null ? null : X509CertificateLoader.LoadCertificate(new ReadOnlySpan<byte>(certificate, length));
            }
            finally
            {
                if (added)
                {
                    DangerousRelease();
                }
            }
        }
    }
}
