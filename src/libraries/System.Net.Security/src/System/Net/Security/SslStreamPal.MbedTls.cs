// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Authentication.ExtendedProtection;
using System.Security.Cryptography.X509Certificates;

#pragma warning disable IDE0060

namespace System.Net.Security
{
    internal static class SslStreamPal
    {
        internal const bool StartMutualAuthAsAnonymous = false;
        internal const bool CertValidationInCallback = false;
        internal const bool CanEncryptEmptyMessage = false;
        internal const bool CanGenerateCustomAlerts = true;

        internal static bool CanGenerateCustomAlertsForContext(SafeDeleteContext? _) => CanGenerateCustomAlerts;

        public static Exception GetException(SecurityStatusPal status) => status.Exception ?? new Win32Exception((int)status.ErrorCode);

        public static void VerifyPackageInfo()
        {
        }

        // A device with an empty battery often starts with a wrong date, and then all certificates fail.
        internal static Exception? GetClockException(SslPolicyErrors errors, X509ChainStatusFlags chainStatus) =>
            errors == SslPolicyErrors.RemoteCertificateChainErrors && chainStatus == X509ChainStatusFlags.NotTimeValid
                ? new AuthenticationException($"The certificate of the server is not valid at {DateTime.Now:u}, the time of this device. Check its clock.")
                : null;

        public static SecurityStatusPal SelectApplicationProtocol(
            SafeFreeCredentials? credentialsHandle,
            SafeDeleteSslContext? context,
            SslAuthenticationOptions sslAuthenticationOptions,
            ReadOnlySpan<byte> clientProtocols) => throw new PlatformNotSupportedException();

        public static ProtocolToken AcceptSecurityContext(
            ref SafeFreeCredentials credential,
            ref SafeDeleteSslContext? context,
            ReadOnlySpan<byte> inputBuffer,
            out int consumed,
            SslAuthenticationOptions sslAuthenticationOptions) =>
            Handshake(ref context, inputBuffer, out consumed, sslAuthenticationOptions);

        public static ProtocolToken InitializeSecurityContext(
            ref SafeFreeCredentials credential,
            ref SafeDeleteSslContext? context,
            string? targetName,
            ReadOnlySpan<byte> inputBuffer,
            out int consumed,
            SslAuthenticationOptions sslAuthenticationOptions) =>
            Handshake(ref context, inputBuffer, out consumed, sslAuthenticationOptions);

        public static ProtocolToken Renegotiate(
            ref SafeFreeCredentials? credentialsHandle,
            ref SafeDeleteSslContext? context,
            SslAuthenticationOptions sslAuthenticationOptions) => throw new PlatformNotSupportedException();

        public static SafeFreeCredentials? AcquireCredentialsHandle(SslAuthenticationOptions _1, bool _2) => null;

        private static unsafe ProtocolToken Handshake(
            ref SafeDeleteSslContext? context,
            ReadOnlySpan<byte> input,
            out int consumed,
            SslAuthenticationOptions options)
        {
            ProtocolToken token = default;
            consumed = 0;
            try
            {
                context ??= new SafeDeleteSslContext(options);
                int result;
                fixed (byte* inputPointer = input)
                {
                    result = Interop.MbedTls.Handshake(context, inputPointer, input.Length, out consumed);
                }
                token.Status = result switch
                {
                    Interop.MbedTls.Ok => new SecurityStatusPal(SecurityStatusPalErrorCode.OK),
                    Interop.MbedTls.NeedData => new SecurityStatusPal(SecurityStatusPalErrorCode.ContinueNeeded),
                    _ => Error(result),
                };
                context.TakeOutput(ref token);
            }
            catch (Exception e)
            {
                token.Status = new SecurityStatusPal(SecurityStatusPalErrorCode.InternalError, e);
            }
            return token;
        }

        public static unsafe ProtocolToken EncryptMessage(SafeDeleteSslContext securityContext, ReadOnlyMemory<byte> input, int headerSize, int trailerSize)
        {
            ProtocolToken token = default;
            token.RentBuffer = true;
            int result;
            fixed (byte* inputPointer = input.Span)
            {
                result = Interop.MbedTls.Write(securityContext, inputPointer, input.Length);
            }
            token.Status = result == Interop.MbedTls.Ok ? new SecurityStatusPal(SecurityStatusPalErrorCode.OK) : Error(result);
            securityContext.TakeOutput(ref token);
            return token;
        }

        public static unsafe SecurityStatusPal DecryptMessage(
            SafeDeleteSslContext securityContext,
            Span<byte> encrypted,
            Span<byte> destination,
            out int bytesWritten,
            out int leftoverOffset,
            out int leftoverLength)
        {
            bytesWritten = 0;
            leftoverOffset = 0;
            leftoverLength = 0;
            fixed (byte* encryptedPointer = encrypted)
            fixed (byte* destinationPointer = destination)
            {
                int consumed = 0;
                if (!destination.IsEmpty)
                {
                    int result = Interop.MbedTls.Read(
                        securityContext, encryptedPointer, encrypted.Length, out consumed, destinationPointer, destination.Length, out bytesWritten);
                    if (result != Interop.MbedTls.Ok)
                    {
                        return GetStatus(result);
                    }
                }

                // The rest of the data goes to the start of the encrypted bytes, where SslStream expects it.
                return GetStatus(Interop.MbedTls.Read(
                    securityContext, encryptedPointer + consumed, encrypted.Length - consumed, out _, encryptedPointer, encrypted.Length, out leftoverLength));
            }

            static SecurityStatusPal GetStatus(int result) => result switch
            {
                Interop.MbedTls.Ok or Interop.MbedTls.NeedData => new SecurityStatusPal(SecurityStatusPalErrorCode.OK),
                Interop.MbedTls.Closed => new SecurityStatusPal(SecurityStatusPalErrorCode.ContextExpired),
                _ => Error(result),
            };
        }

        public static ChannelBinding? QueryContextChannelBinding(SafeDeleteContext securityContext, ChannelBindingKind attribute) =>
            attribute == ChannelBindingKind.Endpoint ? EndpointChannelBindingToken.Build(securityContext) : null;

        public static void QueryContextStreamSizes(SafeDeleteContext? securityContext, out StreamSizes streamSizes) =>
            streamSizes = StreamSizes.Default;

        public static void QueryContextConnectionInfo(SafeDeleteSslContext securityContext, ref SslConnectionInfo connectionInfo) =>
            connectionInfo.Update(securityContext);

        public static bool TryUpdateClintCertificate(SafeFreeCredentials? _1, SafeDeleteSslContext? _2, SslAuthenticationOptions _3) => false;

        // SslStream asks for the bytes of the alert with a call of InitializeSecurityContext.
        public static SecurityStatusPal ApplyAlertToken(SafeDeleteContext? securityContext, TlsAlertType alertType, TlsAlertMessage alertMessage)
        {
            if (securityContext is SafeDeleteSslContext context && alertType == TlsAlertType.Fatal)
            {
                Interop.MbedTls.SendAlert(context, (int)alertMessage);
            }
            return new SecurityStatusPal(SecurityStatusPalErrorCode.OK);
        }

        public static SecurityStatusPal ApplyShutdownToken(SafeDeleteSslContext securityContext)
        {
            int result = Interop.MbedTls.Shutdown(securityContext);
            return result == Interop.MbedTls.Ok ? new SecurityStatusPal(SecurityStatusPalErrorCode.OK) : Error(result);
        }

        private static SecurityStatusPal Error(int error) =>
            new SecurityStatusPal(SecurityStatusPalErrorCode.InternalError, Interop.MbedTls.CreateException(error));
    }

    internal partial struct SslConnectionInfo
    {
        internal unsafe void Update(SafeDeleteSslContext context)
        {
            bool added = false;
            try
            {
                context.DangerousAddRef(ref added);
                Interop.MbedTls.GetInfo(context, out int version, out int cipherSuite, out byte* protocol);
                Protocol = (int)(version == Interop.MbedTls.Tls13 ? SslProtocols.Tls13 : SslProtocols.Tls12);
                ApplicationProtocol = protocol == null ? null : MemoryMarshal.CreateReadOnlySpanFromNullTerminated(protocol).ToArray();
                MapCipherSuite((TlsCipherSuite)cipherSuite);
            }
            finally
            {
                if (added)
                {
                    context.DangerousRelease();
                }
            }
        }
    }
}
