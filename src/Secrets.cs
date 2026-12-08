// DPAPI helpers for the secrets kept in the settings table (Telegram token, HomeKit keys, NUT password).
// Standalone (portable) mode encrypts for the current Windows user. When the app runs as a Windows
// service, the service (LocalSystem) and the tray app (the signed-in user) must both read them, so
// secrets are encrypted for the machine instead. Decryption tries both scopes, so older values still load.
using System;
using System.Security.Cryptography;
using System.Text;

namespace UpsMonitor
{
    internal static class Secrets
    {
        /// <summary>Set by the service/client modes; standalone keeps the per-user scope.</summary>
        public static bool MachineScope { get; set; }

        /// <summary>Every encrypted setting: key, DPAPI entropy.</summary>
        public static readonly string[][] Keys =
        {
            new[] { "tg_token", "UpsMonitor.Telegram" },
            new[] { "hk_seed", "UpsMonitor.HomeKit" },
            new[] { "hk_code", "UpsMonitor.HomeKit" },
            new[] { "nut_pass", "UpsMonitor.NUT" },
        };

        public static string Protect(byte[] plain, string entropy)
        {
            if (plain == null || plain.Length == 0) return "";
            return Convert.ToBase64String(ProtectedData.Protect(plain, Encoding.UTF8.GetBytes(entropy),
                MachineScope ? DataProtectionScope.LocalMachine : DataProtectionScope.CurrentUser));
        }

        public static byte[] Unprotect(string stored, string entropy)
        {
            if (string.IsNullOrEmpty(stored)) return null;
            byte[] blob;
            try { blob = Convert.FromBase64String(stored); }
            catch (FormatException) { return null; }
            byte[] e = Encoding.UTF8.GetBytes(entropy);
            foreach (DataProtectionScope scope in new[] { DataProtectionScope.LocalMachine, DataProtectionScope.CurrentUser })
            {
                try { return ProtectedData.Unprotect(blob, e, scope); }
                catch (CryptographicException) { }
            }
            return null;
        }

        public static string ProtectText(string plain, string entropy)
        {
            return string.IsNullOrEmpty(plain) ? "" : Protect(Encoding.UTF8.GetBytes(plain), entropy);
        }

        public static string UnprotectText(string stored, string entropy)
        {
            byte[] b = Unprotect(stored, entropy);
            return b == null ? "" : Encoding.UTF8.GetString(b);
        }

        /// <summary>
        /// Re-encrypts every secret in the database for the machine scope, so the service can read it.
        /// Must run as the user who saved the secrets. Returns how many were converted.
        /// </summary>
        public static int MigrateToMachine(HistoryStore db, Action<string> log)
        {
            bool old = MachineScope;
            MachineScope = true;
            int n = 0;
            try
            {
                foreach (string[] k in Keys)
                {
                    string stored = db.GetSetting(k[0], "");
                    if (stored.Length == 0) continue;
                    byte[] plain = Unprotect(stored, k[1]);
                    if (plain == null) { if (log != null) log("could not decrypt " + k[0] + " (saved by another Windows user?)"); continue; }
                    db.SetSetting(k[0], Protect(plain, k[1]));
                    n++;
                }
            }
            finally { MachineScope = old; }
            return n;
        }
    }
}
