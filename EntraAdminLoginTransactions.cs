using System;
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace SHSC.DiscoEntraDeviceSync
{
    // In-memory by design: an IIS recycle invalidates every pending request rather
    // than allowing a stale authorisation to survive. The client simply starts a
    // new four-digit request after a recycle or expiry.
    internal static class EntraAdminLoginTransactions
    {
        private static readonly ConcurrentDictionary<string, PendingLogin> Pending = new ConcurrentDictionary<string, PendingLogin>(StringComparer.OrdinalIgnoreCase);
        internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

        public static PendingLogin CheckIn(string serialNumber, string deviceName, string pin, string certificateThumbprint = null)
        {
            if (string.IsNullOrWhiteSpace(serialNumber) || string.IsNullOrWhiteSpace(deviceName)) throw new ArgumentException("A serial number and device name are required.");
            PendingLogin current;
            if (!Pending.TryGetValue(serialNumber, out current) || current.ExpiresUtc <= DateTime.UtcNow || !string.Equals(current.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase))
            {
                current = new PendingLogin { SerialNumber = serialNumber, DeviceName = deviceName, Pin = CreatePin(), CreatedUtc = DateTime.UtcNow, ExpiresUtc = DateTime.UtcNow.Add(Lifetime) };
                Pending[serialNumber] = current;
            }
            if (!string.IsNullOrWhiteSpace(pin) && !string.Equals(current.Pin, pin, StringComparison.Ordinal)) throw new InvalidOperationException("The supplied PIN does not match this device request.");
            if (!string.IsNullOrWhiteSpace(certificateThumbprint))
            {
                if (!string.IsNullOrWhiteSpace(current.CertificateThumbprint) && !string.Equals(current.CertificateThumbprint, certificateThumbprint, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("This administrator-login request is bound to a different device certificate.");
                current.CertificateThumbprint = certificateThumbprint;
            }
            return current.Copy();
        }

        public static PendingLogin Approve(string serialNumber, string pin)
        {
            PendingLogin current;
            if (!Pending.TryGetValue(serialNumber, out current) || current.ExpiresUtc <= DateTime.UtcNow) { Pending.TryRemove(serialNumber, out current); throw new InvalidOperationException("No active login request exists for this device."); }
            if (!string.Equals(current.Pin, pin, StringComparison.Ordinal)) throw new InvalidOperationException("The PIN is incorrect.");
            current.ApprovedUtc = DateTime.UtcNow;
            return current.Copy();
        }

        public static bool TryConsume(string serialNumber, string certificateThumbprint, out PendingLogin login)
        {
            login = null;
            PendingLogin current;
            if (!Pending.TryGetValue(serialNumber, out current) || current.ExpiresUtc <= DateTime.UtcNow || current.ApprovedUtc == DateTime.MinValue || !string.Equals(current.CertificateThumbprint, certificateThumbprint, StringComparison.OrdinalIgnoreCase)) return false;
            return Pending.TryRemove(serialNumber, out login);
        }

        public static void Remove(string serialNumber) { PendingLogin ignored; Pending.TryRemove(serialNumber, out ignored); }

        private static string CreatePin()
        {
            byte[] bytes = new byte[4]; using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            uint value = BitConverter.ToUInt32(bytes, 0) % 10000; return value.ToString("D4");
        }
    }

    internal sealed class PendingLogin
    {
        public string SerialNumber; public string DeviceName; public string Pin; public string CertificateThumbprint; public DateTime CreatedUtc; public DateTime ExpiresUtc; public DateTime ApprovedUtc;
        public PendingLogin Copy() { return (PendingLogin)MemberwiseClone(); }
    }
}
