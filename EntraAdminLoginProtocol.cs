using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace SHSC.DiscoEntraDeviceSync
{
    // Shared by the Disco plug-in and the Intune-deployed client. No LAPS
    // credential is accepted from, or persisted by, the client.
    internal sealed class EntraAdminLoginProof
    {
        public string DeviceName { get; set; }
        public string SerialNumber { get; set; }
        public string Nonce { get; set; }
        public DateTime TimestampUtc { get; set; }
        public string CertificateBase64 { get; set; }
        public List<string> ChainBase64 { get; set; }
        public string SignatureBase64 { get; set; }

        public byte[] CanonicalBytes()
        {
            if (TimestampUtc.Kind != DateTimeKind.Utc) throw new ArgumentException("Timestamp must be UTC.");
            return Encoding.UTF8.GetBytes(string.Join("\n", new[] { "SHSC-EntraAdminLogin/1", TimestampUtc.ToString("O"), DeviceName ?? string.Empty, SerialNumber ?? string.Empty, Nonce ?? string.Empty }));
        }
    }

    internal sealed class EntraAdminLoginClientRequest
    {
        public string Operation { get; set; }
        public EntraAdminLoginProof Proof { get; set; }
    }

    internal sealed class EntraAdminLoginClientResponse
    {
        public string Status { get; set; }
        public string Pin { get; set; }
        public string AccountName { get; set; }
        public string EncryptedPasswordBase64 { get; set; }
        public string Error { get; set; }
    }

    internal sealed class EntraAdminLoginCertificatePolicy
    {
        internal const string ClientAuthenticationOid = "1.3.6.1.5.5.7.3.2";
        internal const string CertificateTemplateOid = "1.3.6.1.4.1.311.20.2";
        public string TrustedRootThumbprint { get; set; }
        public string ExpectedCommonNameSuffix { get; set; }
        public string ExpectedTemplateName { get; set; }

        public X509Certificate2 Validate(EntraAdminLoginProof proof, TimeSpan maximumProofAge)
        {
            if (proof == null) throw new ArgumentNullException("proof");
            if (string.IsNullOrWhiteSpace(proof.DeviceName) || string.IsNullOrWhiteSpace(proof.SerialNumber) || string.IsNullOrWhiteSpace(proof.Nonce)) throw new InvalidOperationException("A device name, serial number and nonce are required.");
            if (Math.Abs((DateTime.UtcNow - proof.TimestampUtc).TotalMinutes) > maximumProofAge.TotalMinutes) throw new InvalidOperationException("The device proof has expired.");
            if (string.IsNullOrWhiteSpace(proof.CertificateBase64) || string.IsNullOrWhiteSpace(proof.SignatureBase64)) throw new InvalidOperationException("The device certificate and signature are required.");
            X509Certificate2 leaf = new X509Certificate2(Convert.FromBase64String(proof.CertificateBase64));
            if (DateTime.UtcNow < leaf.NotBefore.ToUniversalTime() || DateTime.UtcNow > leaf.NotAfter.ToUniversalTime()) throw new InvalidOperationException("The device certificate is not currently valid.");
            EnsureClientAuthentication(leaf); EnsureTemplate(leaf); EnsureDeviceName(leaf, proof.DeviceName); EnsureChain(leaf, proof.ChainBase64 ?? new List<string>()); VerifySignature(leaf, proof.CanonicalBytes(), Convert.FromBase64String(proof.SignatureBase64));
            return leaf;
        }

        private void EnsureClientAuthentication(X509Certificate2 certificate)
        {
            X509EnhancedKeyUsageExtension eku = certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
            if (eku == null || !eku.EnhancedKeyUsages.Cast<Oid>().Any(oid => string.Equals(oid.Value, ClientAuthenticationOid, StringComparison.Ordinal))) throw new InvalidOperationException("The device certificate is not authorised for client authentication.");
        }
        private void EnsureTemplate(X509Certificate2 certificate)
        {
            if (string.IsNullOrWhiteSpace(ExpectedTemplateName)) return;
            X509Extension extension = certificate.Extensions.Cast<X509Extension>().FirstOrDefault(e => string.Equals(e.Oid.Value, CertificateTemplateOid, StringComparison.Ordinal));
            if (extension == null || extension.Format(false).IndexOf(ExpectedTemplateName, StringComparison.OrdinalIgnoreCase) < 0) throw new InvalidOperationException("The device certificate does not use the required template.");
        }
        private void EnsureDeviceName(X509Certificate2 certificate, string deviceName)
        {
            string expected = "CN=" + deviceName.Trim() + (ExpectedCommonNameSuffix ?? string.Empty);
            if (!certificate.Subject.Split(',').Select(s => s.Trim()).Any(s => string.Equals(s, expected, StringComparison.OrdinalIgnoreCase))) throw new InvalidOperationException("The certificate identity does not match the registered device name.");
        }
        private void EnsureChain(X509Certificate2 leaf, IEnumerable<string> encodedChain)
        {
            if (string.IsNullOrWhiteSpace(TrustedRootThumbprint)) throw new InvalidOperationException("No trusted device certificate root is configured.");
            using (X509Chain chain = new X509Chain())
            {
                chain.ChainPolicy.RevocationMode = X509RevocationMode.Online; chain.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot; chain.ChainPolicy.UrlRetrievalTimeout = TimeSpan.FromSeconds(10);
                foreach (string encoded in encodedChain.Where(s => !string.IsNullOrWhiteSpace(s))) chain.ChainPolicy.ExtraStore.Add(new X509Certificate2(Convert.FromBase64String(encoded)));
                if (!chain.Build(leaf)) throw new InvalidOperationException("The device certificate chain could not be validated.");
                X509Certificate2 root = chain.ChainElements[chain.ChainElements.Count - 1].Certificate;
                if (!string.Equals(NormalizeThumbprint(root.Thumbprint), NormalizeThumbprint(TrustedRootThumbprint), StringComparison.Ordinal)) throw new InvalidOperationException("The device certificate was not issued by the configured root CA.");
            }
        }
        private static void VerifySignature(X509Certificate2 certificate, byte[] data, byte[] signature)
        {
            using (RSA rsa = certificate.GetRSAPublicKey()) if (rsa == null || !rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) throw new InvalidOperationException("The device could not prove possession of its certificate private key.");
        }
        private static string NormalizeThumbprint(string value) { return new string((value ?? string.Empty).Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant(); }
    }
}
