// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Formats.Asn1;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using Internal.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace System.Security.Cryptography.X509Certificates
{
    internal static partial class CertificatePal
    {
#pragma warning disable IDE0060
        internal static partial ICertificatePal FromHandle(IntPtr handle) =>
            throw new PlatformNotSupportedException(SR.SystemSecurityCryptographyX509Certificates_PlatformNotSupported);

        internal static partial ICertificatePal FromOtherCert(X509Certificate copyFrom) =>
            new ManagedCertificatePal(copyFrom.Pal!.RawData);

        internal static partial ICertificatePal FromBlob(ReadOnlySpan<byte> rawData, SafePasswordHandle password, X509KeyStorageFlags keyStorageFlags) =>
            ManagedCertificatePal.Load(rawData);

        internal static partial ICertificatePal FromFile(string fileName, SafePasswordHandle password, X509KeyStorageFlags keyStorageFlags) =>
            ManagedCertificatePal.Load(File.ReadAllBytes(fileName));
#pragma warning restore IDE0060
    }

    public static partial class X509CertificateLoader
    {
        private static partial ICertificatePal LoadCertificatePal(ReadOnlySpan<byte> data) => ManagedCertificatePal.Load(data);

        private static partial ICertificatePal LoadCertificatePalFromFile(string path) => ManagedCertificatePal.Load(File.ReadAllBytes(path));

        private static partial Pkcs12Return LoadPkcs12(ref BagState bagState, ReadOnlySpan<char> password, X509KeyStorageFlags keyStorageFlags) =>
            throw new PlatformNotSupportedException(SR.SystemSecurityCryptographyX509Certificates_PlatformNotSupported);

        private static partial X509Certificate2Collection LoadPkcs12Collection(ref BagState bagState, ReadOnlySpan<char> password, X509KeyStorageFlags keyStorageFlags) =>
            throw new PlatformNotSupportedException(SR.SystemSecurityCryptographyX509Certificates_PlatformNotSupported);
    }

    internal static partial class X509Pal
    {
        private static partial IX509Pal BuildSingleton() => new ManagedX509Pal();

        private sealed class ManagedX509Pal : IX509Pal
        {
            public AsymmetricAlgorithm DecodePublicKey(Oid oid, byte[] encodedKeyValue, byte[]? encodedParameters, ICertificatePal? certificatePal) =>
                throw new PlatformNotSupportedException(SR.SystemSecurityCryptographyX509Certificates_PlatformNotSupported);

            public ECDsa DecodeECDsaPublicKey(ICertificatePal? certificatePal) =>
                throw new PlatformNotSupportedException(SR.SystemSecurityCryptographyX509Certificates_PlatformNotSupported);

            public ECDiffieHellman DecodeECDiffieHellmanPublicKey(ICertificatePal? certificatePal) =>
                throw new PlatformNotSupportedException(SR.SystemSecurityCryptographyX509Certificates_PlatformNotSupported);

            public string X500DistinguishedNameDecode(byte[] encodedDistinguishedName, X500DistinguishedNameFlags flag) =>
                X500NameEncoder.X500DistinguishedNameDecode(encodedDistinguishedName, true, flag);

            public byte[] X500DistinguishedNameEncode(string distinguishedName, X500DistinguishedNameFlags flag) =>
                X500NameEncoder.X500DistinguishedNameEncode(distinguishedName, flag);

            public string X500DistinguishedNameFormat(byte[] encodedDistinguishedName, bool multiLine) =>
                X500NameEncoder.X500DistinguishedNameDecode(
                    encodedDistinguishedName,
                    true,
                    multiLine ? X500DistinguishedNameFlags.UseNewLines : X500DistinguishedNameFlags.None,
                    multiLine);

            public X509ContentType GetCertContentType(ReadOnlySpan<byte> rawData)
            {
                ManagedCertificatePal.Load(rawData).Dispose();
                return X509ContentType.Cert;
            }

            public X509ContentType GetCertContentType(string fileName) => GetCertContentType(File.ReadAllBytes(fileName));
        }
    }

    /// <summary>A certificate without a private key, which needs no native code.</summary>
    internal sealed class ManagedCertificatePal : ICertificatePal
    {
        private CertificateData _data;

        internal ManagedCertificatePal(byte[] rawData)
        {
            _data = new CertificateData(rawData);
        }

        // DER or PEM.
        internal static ManagedCertificatePal Load(ReadOnlySpan<byte> data)
        {
            try
            {
                if (!data.IsEmpty && data[0] != 0x30)
                {
                    string text = Encoding.UTF8.GetString(data);
                    ReadOnlySpan<char> rest = text;
                    while (PemEncoding.TryFind(rest, out PemFields fields))
                    {
                        if (rest[fields.Label].SequenceEqual(PemLabels.X509Certificate))
                        {
                            return new ManagedCertificatePal(Convert.FromBase64String(rest[fields.Base64Data].ToString()));
                        }
                        rest = rest[fields.Location.End..];
                    }
                }
                return new ManagedCertificatePal(data.ToArray());
            }
            catch (AsnContentException e)
            {
                throw new CryptographicException(SR.Cryptography_Der_Invalid_Encoding, e);
            }
        }

        public void Dispose()
        {
        }

        public bool HasPrivateKey => false;

        // There is no native certificate, but X509Chain takes zero for a certificate that was disposed.
        public IntPtr Handle => 1;

        public string Issuer => _data.IssuerName;
        public string Subject => _data.SubjectName;
        public string LegacyIssuer => IssuerName.Decode(X500DistinguishedNameFlags.None);
        public string LegacySubject => SubjectName.Decode(X500DistinguishedNameFlags.None);

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Security", "CA5350", Justification = "SHA1 is required for Compat")]
        public byte[] Thumbprint => SHA1.HashData(_data.RawData);

        public string KeyAlgorithm => _data.PublicKeyAlgorithm.AlgorithmId!;
        public byte[]? KeyAlgorithmParameters => _data.PublicKeyAlgorithm.Parameters;
        public byte[] PublicKeyValue => _data.PublicKey;
        public byte[] SerialNumber => _data.SerialNumber;
        public string SignatureAlgorithm => _data.SignatureAlgorithm.AlgorithmId!;
        public DateTime NotAfter => _data.NotAfter.ToLocalTime();
        public DateTime NotBefore => _data.NotBefore.ToLocalTime();
        public byte[] RawData => _data.RawData;
        public int Version => _data.Version + 1;
        public X500DistinguishedName SubjectName => _data.Subject;
        public X500DistinguishedName IssuerName => _data.Issuer;
        public IEnumerable<X509Extension> Extensions => _data.Extensions;

        public bool Archived
        {
            get => false;
            set => throw new PlatformNotSupportedException(SR.Format(SR.Cryptography_Unix_X509_PropertyNotSettable, nameof(Archived)));
        }

        public string FriendlyName
        {
            get => "";
            set => throw new PlatformNotSupportedException(SR.Format(SR.Cryptography_Unix_X509_PropertyNotSettable, nameof(FriendlyName)));
        }

        public string GetNameInfo(X509NameType nameType, bool forIssuer) => _data.GetNameInfo(nameType, forIssuer);

        public void AppendPrivateKeyInfo(StringBuilder sb)
        {
        }

        public PolicyData GetPolicyData()
        {
            PolicyData policyData = default;
            foreach (X509Extension extension in _data.Extensions)
            {
                switch (extension.Oid!.Value)
                {
                    case Oids.ApplicationCertPolicies:
                        policyData.ApplicationCertPolicies = extension.RawData;
                        break;
                    case Oids.CertPolicies:
                        policyData.CertPolicies = extension.RawData;
                        break;
                    case Oids.CertPolicyMappings:
                        policyData.CertPolicyMappings = extension.RawData;
                        break;
                    case Oids.CertPolicyConstraints:
                        policyData.CertPolicyConstraints = extension.RawData;
                        break;
                    case Oids.EnhancedKeyUsage:
                        policyData.EnhancedKeyUsage = extension.RawData;
                        break;
                    case Oids.InhibitAnyPolicyExtension:
                        policyData.InhibitAnyPolicyExtension = extension.RawData;
                        break;
                }
            }
            return policyData;
        }

        public byte[] Export(X509ContentType contentType, SafePasswordHandle password) =>
            contentType == X509ContentType.Cert ? (byte[])_data.RawData.Clone() : throw NoPrivateKeys();

        public byte[] ExportPkcs12(Pkcs12ExportPbeParameters exportParameters, SafePasswordHandle password) => throw NoPrivateKeys();
        public byte[] ExportPkcs12(PbeParameters exportParameters, SafePasswordHandle password) => throw NoPrivateKeys();

        public RSA? GetRSAPrivateKey() => null;
        public DSA? GetDSAPrivateKey() => null;
        public ECDsa? GetECDsaPrivateKey() => null;
        public ECDiffieHellman? GetECDiffieHellmanPrivateKey() => null;
        public MLDsa? GetMLDsaPrivateKey() => null;
        public MLKem? GetMLKemPrivateKey() => null;
        public SlhDsa? GetSlhDsaPrivateKey() => null;
        public ICertificatePal CopyWithPrivateKey(DSA privateKey) => throw NoPrivateKeys();
        public ICertificatePal CopyWithPrivateKey(ECDsa privateKey) => throw NoPrivateKeys();
        public ICertificatePal CopyWithPrivateKey(RSA privateKey) => throw NoPrivateKeys();
        public ICertificatePal CopyWithPrivateKey(ECDiffieHellman privateKey) => throw NoPrivateKeys();
        public ICertificatePal CopyWithPrivateKey(MLDsa privateKey) => throw NoPrivateKeys();
        public ICertificatePal CopyWithPrivateKey(MLKem privateKey) => throw NoPrivateKeys();
        public ICertificatePal CopyWithPrivateKey(SlhDsa privateKey) => throw NoPrivateKeys();

        private static PlatformNotSupportedException NoPrivateKeys() =>
            new PlatformNotSupportedException(SR.SystemSecurityCryptographyX509Certificates_PlatformNotSupported);
    }
}
