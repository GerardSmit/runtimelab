// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace System.Net
{
    internal static partial class CertificateValidationPal
    {
        internal static SslPolicyErrors VerifyCertificateProperties(
            SafeDeleteContext _1,
            X509Chain chain,
            X509Certificate2? remoteCertificate,
            bool checkCertName,
            bool _2,
            string? hostName)
        {
            if (remoteCertificate == null)
            {
                return SslPolicyErrors.RemoteCertificateNotAvailable;
            }

            SslPolicyErrors errors = chain.Build(remoteCertificate) ? SslPolicyErrors.None : SslPolicyErrors.RemoteCertificateChainErrors;
            if (checkCertName && !MatchesHostName(remoteCertificate, hostName))
            {
                errors |= SslPolicyErrors.RemoteCertificateNameMismatch;
            }
            return errors;
        }

        private static bool MatchesHostName(X509Certificate2 certificate, string? hostName)
        {
            if (string.IsNullOrEmpty(hostName))
            {
                return false;
            }
            try
            {
                return certificate.MatchesHostname(hostName);
            }
            catch (ArgumentException)
            {
                // Not the name of a host.
                return false;
            }
        }

        private static X509Certificate2? GetRemoteCertificate(
            SafeDeleteContext? securityContext,
            bool retrieveChainCertificates,
            ref X509Chain? chain,
            X509ChainPolicy? chainPolicy)
        {
            if (securityContext is not SafeDeleteSslContext context)
            {
                return null;
            }

            X509Certificate2? certificate = context.GetPeerCertificate(0);
            if (retrieveChainCertificates)
            {
                chain ??= new X509Chain();
                if (chainPolicy != null)
                {
                    chain.ChainPolicy = chainPolicy;
                }
                for (int i = 1; context.GetPeerCertificate(i) is X509Certificate2 extra; i++)
                {
                    chain.ChainPolicy.ExtraStore.Add(extra);
                }
            }
            return certificate;
        }

        // There are no client certificates.
        internal static bool IsLocalCertificateUsed(SafeFreeCredentials? _1, SafeDeleteContext? _2) => false;

        internal static string[] GetRequestCertificateAuthorities(SafeDeleteContext _) => Array.Empty<string>();

        private static X509Store OpenStore(StoreLocation storeLocation)
        {
            X509Store store = new X509Store(StoreName.My, storeLocation);
            store.Open(OpenFlags.ReadOnly);
            return store;
        }
    }
}
