// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

internal static partial class Interop
{
    internal static partial class MbedTls
    {
        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_TlsVerifyChain")]
        internal static unsafe partial int VerifyChain(
            byte* certificates, int* lengths, int count, int trustedCount, long unixTime, int* path, uint* flags);
    }
}

namespace System.Security.Cryptography.X509Certificates
{
    internal static partial class ChainPal
    {
#pragma warning disable IDE0060
        internal static partial IChainPal FromHandle(IntPtr chainContext) =>
            throw new PlatformNotSupportedException(SR.SystemSecurityCryptographyX509Certificates_PlatformNotSupported);

        internal static partial bool ReleaseSafeX509ChainHandle(IntPtr handle) => true;

        internal static partial IChainPal? BuildChain(
            bool useMachineContext,
            ICertificatePal cert,
            X509Certificate2Collection? extraStore,
            OidCollection? applicationPolicy,
            OidCollection? certificatePolicy,
            X509RevocationMode revocationMode,
            X509RevocationFlag revocationFlag,
            X509Certificate2Collection? customTrustStore,
            X509ChainTrustMode trustMode,
            DateTime verificationTime,
            TimeSpan timeout,
            bool disableAia)
        {
            // The platforms with this PAL have no list of trusted certificates. An application brings its own.
            List<byte[]> trusted = new List<byte[]>();
            List<byte[]> certificates = new List<byte[]> { cert.RawData };
            if (extraStore != null)
            {
                foreach (X509Certificate2 extra in extraStore)
                {
                    certificates.Add(extra.Pal.RawData);
                }
            }
            if (trustMode == X509ChainTrustMode.CustomRootTrust && customTrustStore != null)
            {
                foreach (X509Certificate2 custom in customTrustStore)
                {
                    // As on the other platforms, a certificate that is not a root only helps to find one.
                    (IsSelfIssued(custom) ? trusted : certificates).Add(custom.Pal.RawData);
                }
            }
            certificates.AddRange(trusted);
            return new ManagedChainPal(
                certificates, trusted.Count, applicationPolicy, certificatePolicy, revocationMode, revocationFlag, verificationTime.ToUniversalTime());
        }
#pragma warning restore IDE0060

        private static bool IsSelfIssued(X509Certificate2 certificate) =>
            certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData);

        private sealed class ManagedChainPal : IChainPal
        {
            // The limit of Mbed TLS: eight intermediate certificates.
            private const int MaxPath = 10;

            // MBEDTLS_X509_BADCERT_*
            private const uint Expired = 0x01;
            private const uint NotTrusted = 0x08;
            private const uint Other = 0x0100;
            private const uint Future = 0x0200;
            private const uint BadHash = 0x4000;
            private const uint BadKeyAlgorithm = 0x8000;
            private const uint BadKey = 0x010000;

            public X509ChainElement[]? ChainElements { get; }
            public X509ChainStatus[]? ChainStatus { get; }
            public SafeX509ChainHandle? SafeHandle => null;

            internal unsafe ManagedChainPal(
                List<byte[]> certificates,
                int trustedCount,
                OidCollection? applicationPolicy,
                OidCollection? certificatePolicy,
                X509RevocationMode revocationMode,
                X509RevocationFlag revocationFlag,
                DateTime verificationTime)
            {
                int[] lengths = new int[certificates.Count];
                int total = 0;
                for (int i = 0; i < lengths.Length; i++)
                {
                    lengths[i] = certificates[i].Length;
                    total = checked(total + lengths[i]);
                }
                byte[] all = new byte[total];
                int offset = 0;
                foreach (byte[] certificate in certificates)
                {
                    certificate.CopyTo(all, offset);
                    offset += certificate.Length;
                }

                int* path = stackalloc int[MaxPath];
                uint* flags = stackalloc uint[MaxPath];
                int length;
                fixed (byte* allPointer = all)
                fixed (int* lengthsPointer = lengths)
                {
                    long unixTime = (long)(verificationTime - DateTime.UnixEpoch).TotalSeconds;
                    length = Interop.MbedTls.VerifyChain(allPointer, lengthsPointer, lengths.Length, trustedCount, unixTime, path, flags);
                }
                if (length <= 0)
                {
                    // Mbed TLS cannot use the certificate, or the chain is too long.
                    path[0] = 0;
                    flags[0] = NotTrusted | Other;
                    length = 1;
                }

                X509Certificate2[] chain = new X509Certificate2[length];
                List<X509ChainStatus>[] statuses = new List<X509ChainStatus>[length];
                bool isPartialChain = false;
                for (int i = 0; i < length; i++)
                {
                    chain[i] = new X509Certificate2(new ManagedCertificatePal(certificates[path[i]]));
                    statuses[i] = new List<X509ChainStatus>();
                    uint remaining = flags[i];
                    if ((remaining & (Expired | Future)) != 0)
                    {
                        Add(statuses[i], X509ChainStatusFlags.NotTimeValid,
                            $"The certificate is valid from {chain[i].NotBefore:u} to {chain[i].NotAfter:u}. The time of the check is {verificationTime.ToLocalTime():u}.");
                        remaining &= ~(Expired | Future);
                    }
                    if ((remaining & NotTrusted) != 0)
                    {
                        isPartialChain = !IsSelfIssued(chain[i]);
                        Add(statuses[i], isPartialChain ? X509ChainStatusFlags.PartialChain : X509ChainStatusFlags.UntrustedRoot, SR.Chain_PartialChain);
                        remaining &= ~NotTrusted;
                    }
                    if ((remaining & (BadHash | BadKeyAlgorithm | BadKey)) != 0)
                    {
                        Add(statuses[i], X509ChainStatusFlags.HasWeakSignature, "The certificate has a weak key or a weak signature.");
                        remaining &= ~(BadHash | BadKeyAlgorithm | BadKey);
                    }
                    if (remaining != 0)
                    {
                        Add(statuses[i], X509ChainStatusFlags.NotSignatureValid, $"Mbed TLS refuses the certificate: 0x{remaining:x}.");
                    }
                }

                if (revocationMode != X509RevocationMode.NoCheck)
                {
                    int checkedCount = revocationFlag switch
                    {
                        X509RevocationFlag.EndCertificateOnly => 1,
                        X509RevocationFlag.ExcludeRoot => Math.Max(1, length - 1),
                        _ => length,
                    };
                    for (int i = 0; i < checkedCount; i++)
                    {
                        Add(statuses[i], X509ChainStatusFlags.RevocationStatusUnknown, SR.Chain_RevocationStatusUnknown);
                    }
                }

                CheckPolicies(chain, isPartialChain, applicationPolicy, certificatePolicy, statuses);

                List<X509ChainStatus> overall = new List<X509ChainStatus>();
                ChainElements = new X509ChainElement[length];
                for (int i = 0; i < length; i++)
                {
                    foreach (X509ChainStatus status in statuses[i])
                    {
                        if (!overall.Exists(s => s.Status == status.Status))
                        {
                            overall.Add(status);
                        }
                    }
                    ChainElements[i] = new X509ChainElement(chain[i], statuses[i].ToArray(), string.Empty);
                }
                ChainStatus = overall.ToArray();
            }

            public void Dispose()
            {
            }

            public bool? Verify(X509VerificationFlags flags, out Exception? exception)
            {
                exception = null;
                return UnixChainVerifier.Verify(ChainElements!, flags);
            }

            private static void Add(List<X509ChainStatus> statuses, X509ChainStatusFlags status, string information) =>
                statuses.Add(new X509ChainStatus { Status = status, StatusInformation = information });

            private static void CheckPolicies(
                X509Certificate2[] chain,
                bool isPartialChain,
                OidCollection? applicationPolicy,
                OidCollection? certificatePolicy,
                List<X509ChainStatus>[] statuses)
            {
                CertificatePolicyChain.ErrorVector encodingErrors = default;
                CertificatePolicyChain.ErrorVector usageErrors = default;
                if (applicationPolicy is { Count: > 0 } || certificatePolicy is { Count: > 0 })
                {
                    CertificatePolicyChain policyChain = CertificatePolicyChain.Build(chain, chain.Length, isPartialChain, ref encodingErrors);
                    if (certificatePolicy is not null)
                    {
                        policyChain.MatchCertificatePolicies(certificatePolicy, ref usageErrors);
                    }
                    if (applicationPolicy is not null)
                    {
                        policyChain.MatchApplicationPolicies(applicationPolicy, ref usageErrors);
                    }
                }
                else
                {
                    encodingErrors = CertificatePolicyChain.CheckEncodingOnly(chain, chain.Length);
                }

                for (int i = 0; i < chain.Length; i++)
                {
                    if (encodingErrors[i])
                    {
                        Add(statuses[i], X509ChainStatusFlags.InvalidPolicyConstraints, SR.Chain_NoPolicyMatch);
                        Add(statuses[i], X509ChainStatusFlags.InvalidExtension, SR.Cryptography_Der_Invalid_Encoding);
                    }
                    if (usageErrors[i])
                    {
                        Add(statuses[i], X509ChainStatusFlags.NotValidForUsage, SR.Chain_NoPolicyMatch);
                    }
                }
            }
        }
    }
}
