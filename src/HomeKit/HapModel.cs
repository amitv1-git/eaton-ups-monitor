// HomeKit Accessory Protocol building blocks: TLV8 encoding, the accessory
// database (services / characteristics -> JSON), and persistent pairing state.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace UpsMonitor.HomeKit
{
    internal static class TlvType
    {
        public const byte Method = 0, Identifier = 1, Salt = 2, PublicKey = 3, Proof = 4, EncryptedData = 5,
                          State = 6, Error = 7, RetryDelay = 8, Certificate = 9, Signature = 10, Permissions = 11,
                          FragmentData = 12, FragmentLast = 13, Flags = 19, Separator = 255;
    }

    internal static class TlvError
    {
        public const byte Unknown = 1, Authentication = 2, Backoff = 3, MaxPeers = 4, MaxTries = 5, Unavailable = 6, Busy = 7;
    }

    /// <summary>TLV8: type byte, length byte, value; values over 255 bytes are split into consecutive items.</summary>
    internal sealed class Tlv
    {
        private readonly List<KeyValuePair<byte, byte[]>> _items = new List<KeyValuePair<byte, byte[]>>();

        public static Tlv Parse(byte[] data)
        {
            var t = new Tlv();
            if (data == null) return t;
            int i = 0, lastType = -1;
            bool lastFull = false;
            while (i + 2 <= data.Length)
            {
                byte type = data[i];
                int len = data[i + 1];
                i += 2;
                if (i + len > data.Length) break;
                byte[] v = Bytes.Slice(data, i, len);
                i += len;
                if (type == lastType && lastFull)
                {
                    var last = t._items[t._items.Count - 1];
                    t._items[t._items.Count - 1] = new KeyValuePair<byte, byte[]>(type, Bytes.Concat(last.Value, v));
                }
                else t._items.Add(new KeyValuePair<byte, byte[]>(type, v));
                lastType = type;
                lastFull = len == 255;
            }
            return t;
        }

        public byte[] Get(byte type)
        {
            foreach (var kv in _items) if (kv.Key == type) return kv.Value;
            return null;
        }

        public int GetByte(byte type, int fallback)
        {
            byte[] v = Get(type);
            return v != null && v.Length > 0 ? v[0] : fallback;
        }

        public Tlv Add(byte type, byte[] value) { _items.Add(new KeyValuePair<byte, byte[]>(type, value ?? new byte[0])); return this; }
        public Tlv Add(byte type, byte value) { return Add(type, new[] { value }); }

        public byte[] Encode()
        {
            var ms = new List<byte>();
            foreach (var kv in _items)
            {
                byte[] v = kv.Value;
                if (v.Length == 0) { ms.Add(kv.Key); ms.Add(0); continue; }
                for (int o = 0; o < v.Length; o += 255)
                {
                    int n = Math.Min(255, v.Length - o);
                    ms.Add(kv.Key);
                    ms.Add((byte)n);
                    for (int j = 0; j < n; j++) ms.Add(v[o + j]);
                }
            }
            return ms.ToArray();
        }
    }

    // ================================================================== accessory database

    internal sealed class HapChar
    {
        public int Iid;
        public string Type, Format, Unit;
        public string[] Perms;
        public object Value;
        public double? Min, Max, Step;
        /// <summary>Called for writes from a controller; returns a HAP status (0 = success).</summary>
        public Func<object, int> OnWrite;

        public bool Can(string perm) { return Array.IndexOf(Perms, perm) >= 0; }

        /// <summary>Converts a JSON value to this characteristic's format; null if it doesn't fit.</summary>
        public object Coerce(object v)
        {
            try
            {
                switch (Format)
                {
                    case "bool":
                        if (v is bool) return v;
                        return Convert.ToInt32(v, CultureInfo.InvariantCulture) != 0;
                    case "uint8": case "uint16": case "uint32": case "int":
                    {
                        long n = Convert.ToInt64(v is bool ? ((bool)v ? 1 : 0) : v, CultureInfo.InvariantCulture);
                        if (Min.HasValue && n < Min.Value) return null;
                        if (Max.HasValue && n > Max.Value) return null;
                        return (int)n;
                    }
                    case "float":
                        return Convert.ToDouble(v, CultureInfo.InvariantCulture);
                    case "string":
                        return Convert.ToString(v, CultureInfo.InvariantCulture);
                    default:
                        return v;
                }
            }
            catch (FormatException) { return null; }
            catch (InvalidCastException) { return null; }
            catch (OverflowException) { return null; }
        }
    }

    internal sealed class HapService
    {
        public int Iid;
        public string Type;
        public bool Primary;
        public readonly List<HapChar> Chars = new List<HapChar>();
    }

    internal sealed class HapAccessory
    {
        public const int Aid = 1;
        public readonly List<HapService> Services = new List<HapService>();
        private readonly Dictionary<int, HapChar> _byIid = new Dictionary<int, HapChar>();
        public readonly object Sync = new object();

        public HapService AddService(int iid, string type, bool primary)
        {
            var s = new HapService { Iid = iid, Type = type, Primary = primary };
            Services.Add(s);
            return s;
        }

        public HapChar AddChar(HapService s, int iid, string type, string format, string perms, object value)
        {
            var c = new HapChar { Iid = iid, Type = type, Format = format, Perms = perms.Split(','), Value = value };
            s.Chars.Add(c);
            _byIid.Add(iid, c);
            return c;
        }

        public HapChar Get(int iid)
        {
            HapChar c;
            return _byIid.TryGetValue(iid, out c) ? c : null;
        }

        /// <summary>Sets a value; returns true if it changed.</summary>
        public bool Set(HapChar c, object value)
        {
            lock (Sync)
            {
                if (Equals(c.Value, value)) return false;
                c.Value = value;
                return true;
            }
        }

        public object GetValue(HapChar c) { lock (Sync) return c.Value; }

        public string ToJson()
        {
            var sb = new StringBuilder("{\"accessories\":[{\"aid\":1,\"services\":[");
            lock (Sync)
            {
                for (int i = 0; i < Services.Count; i++)
                {
                    HapService s = Services[i];
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"iid\":").Append(s.Iid).Append(",\"type\":\"").Append(s.Type).Append('"');
                    if (s.Primary) sb.Append(",\"primary\":true");
                    sb.Append(",\"characteristics\":[");
                    for (int j = 0; j < s.Chars.Count; j++)
                    {
                        if (j > 0) sb.Append(',');
                        AppendChar(sb, s.Chars[j], true, true, true, false, false);
                    }
                    sb.Append("]}");
                }
            }
            sb.Append("]}]}");
            return sb.ToString();
        }

        /// <summary>Shape of the database without values: when it changes, the config number must go up.</summary>
        public string StructureKey()
        {
            var sb = new StringBuilder();
            foreach (HapService s in Services)
            {
                sb.Append(s.Iid).Append(':').Append(s.Type).Append('[');
                foreach (HapChar c in s.Chars)
                    sb.Append(c.Iid).Append(':').Append(c.Type).Append(':').Append(c.Format).Append(':')
                      .Append(string.Join("|", c.Perms)).Append(';');
                sb.Append(']');
            }
            return sb.ToString();
        }

        public void AppendChar(StringBuilder sb, HapChar c, bool meta, bool perms, bool type, bool withEv, bool ev)
        {
            sb.Append("{\"aid\":1,\"iid\":").Append(c.Iid);
            if (type) sb.Append(",\"type\":\"").Append(c.Type).Append('"');
            if (perms)
            {
                sb.Append(",\"perms\":[");
                for (int i = 0; i < c.Perms.Length; i++) sb.Append(i > 0 ? "," : "").Append('"').Append(c.Perms[i]).Append('"');
                sb.Append(']');
            }
            if (meta)
            {
                sb.Append(",\"format\":\"").Append(c.Format).Append('"');
                if (c.Unit != null) sb.Append(",\"unit\":\"").Append(c.Unit).Append('"');
                if (c.Min.HasValue) sb.Append(",\"minValue\":").Append(Json.Num(c.Min.Value));
                if (c.Max.HasValue) sb.Append(",\"maxValue\":").Append(Json.Num(c.Max.Value));
                if (c.Step.HasValue) sb.Append(",\"minStep\":").Append(Json.Num(c.Step.Value));
            }
            if (c.Can("pr")) sb.Append(",\"value\":").Append(Json.Value(c.Value));
            if (withEv) sb.Append(",\"ev\":").Append(ev ? "true" : "false");
            sb.Append('}');
        }
    }

    internal static class Json
    {
        public static string Num(double d)
        {
            if (double.IsNaN(d) || double.IsInfinity(d)) return "0";
            return d.ToString("R", CultureInfo.InvariantCulture);
        }

        public static string Str(string s)
        {
            var sb = new StringBuilder("\"");
            foreach (char ch in s ?? "")
            {
                switch (ch)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (ch < 0x20) sb.Append("\\u").Append(((int)ch).ToString("x4"));
                        else sb.Append(ch);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }

        public static string Value(object v)
        {
            if (v == null) return "null";
            if (v is bool) return (bool)v ? "true" : "false";
            if (v is string) return Str((string)v);
            if (v is double) return Num((double)v);
            if (v is float) return Num((float)v);
            return Convert.ToString(v, CultureInfo.InvariantCulture);
        }
    }

    // ================================================================== persistent state

    internal sealed class HapPairing
    {
        public string Id;
        public byte[] PublicKey;
        public bool Admin;
    }

    /// <summary>
    /// Accessory identity, setup code and paired controllers, kept in the app's settings table.
    /// The long-term secret key and setup code are encrypted with DPAPI (current Windows user).
    /// </summary>
    internal sealed class HapStore
    {
        private readonly HistoryStore _db;
        private readonly object _sync = new object();
        private readonly Dictionary<string, HapPairing> _pairings = new Dictionary<string, HapPairing>();

        public string DeviceId { get; private set; }
        public byte[] Seed { get; private set; }
        public byte[] PublicKey { get; private set; }
        public string SetupCode { get; private set; }
        /// <summary>4-character ID in the setup QR code; its hash is advertised so iOS can match the scan.</summary>
        public string SetupId { get; private set; }
        public int Port { get; private set; }
        public int ConfigNumber { get; private set; }

        public HapStore(HistoryStore db)
        {
            _db = db;
            DeviceId = db.GetSetting("hk_id", "");
            Seed = Unprotect(db.GetSetting("hk_seed", ""));
            SetupCode = Encoding.UTF8.GetString(Unprotect(db.GetSetting("hk_code", "")) ?? new byte[0]);
            int port, cfg;
            Port = int.TryParse(db.GetSetting("hk_port", ""), out port) && port > 0 ? port : 51826;
            ConfigNumber = int.TryParse(db.GetSetting("hk_config", ""), out cfg) && cfg > 0 ? cfg : 1;
            if (DeviceId.Length == 0 || Seed == null || Seed.Length != 32 || SetupCode.Length != 10)
                NewIdentity();
            else
            {
                PublicKey = Ed25519.PublicKey(Seed);
                foreach (string line in db.GetSetting("hk_pairings", "").Split('\n'))
                {
                    string[] f = line.Split('\t');
                    if (f.Length != 3) continue;
                    try
                    {
                        _pairings[f[0]] = new HapPairing { Id = f[0], PublicKey = Convert.FromBase64String(f[1]), Admin = f[2] == "1" };
                    }
                    catch (FormatException) { }
                }
            }
            db.SetSetting("hk_port", Port.ToString(CultureInfo.InvariantCulture));
            SetupId = db.GetSetting("hk_setupid", "");
            if (SetupId.Length != 4)
            {
                SetupId = NewSetupId();
                db.SetSetting("hk_setupid", SetupId);
            }
        }

        private static string NewSetupId()
        {
            const string chars = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
            byte[] r = Bytes.Random(4);
            var c = new char[4];
            for (int i = 0; i < 4; i++) c[i] = chars[r[i] % 36];
            return new string(c);
        }

        /// <summary>TXT "sh": base64 of the first 4 bytes of SHA-512(setupID + deviceID).</summary>
        public string SetupHash
        {
            get { return Convert.ToBase64String(Bytes.Slice(Bytes.Sha512(Encoding.UTF8.GetBytes(SetupId + DeviceId)), 0, 4)); }
        }

        /// <summary>The HomeKit setup payload encoded in the QR code: X-HM:// + 9 base-36 chars + setup ID.</summary>
        public string SetupUri(int category)
        {
            long code = long.Parse(SetupCode.Replace("-", ""), CultureInfo.InvariantCulture);
            long payload = ((long)category << 31) | (1L << 28) | code;   // bit 28: supports IP
            const string digits = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
            var sb = new StringBuilder();
            for (long v = payload; v > 0; v /= 36) sb.Insert(0, digits[(int)(v % 36)]);
            while (sb.Length < 9) sb.Insert(0, '0');
            return "X-HM://" + sb + SetupId;
        }

        /// <summary>New device ID, keys and setup code; forgets all pairings (Home sees a brand-new accessory).</summary>
        public void NewIdentity()
        {
            lock (_sync)
            {
                byte[] id = Bytes.Random(6);
                var parts = new string[6];
                for (int i = 0; i < 6; i++) parts[i] = id[i].ToString("X2");
                DeviceId = string.Join(":", parts);
                Seed = Bytes.Random(32);
                PublicKey = Ed25519.PublicKey(Seed);
                SetupCode = NewSetupCode();
                SetupId = NewSetupId();
                _db.SetSetting("hk_setupid", SetupId);
                _pairings.Clear();
                _db.SetSetting("hk_id", DeviceId);
                _db.SetSetting("hk_seed", Protect(Seed));
                _db.SetSetting("hk_code", Protect(Encoding.UTF8.GetBytes(SetupCode)));
                SavePairings();
            }
        }

        private static string NewSetupCode()
        {
            string[] banned = { "12345678", "87654321" };
            while (true)
            {
                byte[] r = Bytes.Random(8);
                var d = new char[8];
                for (int i = 0; i < 8; i++) d[i] = (char)('0' + r[i] % 10);
                string s = new string(d);
                bool allSame = s.Replace(s[0].ToString(), "").Length == 0;
                if (allSame || Array.IndexOf(banned, s) >= 0) continue;
                return s.Substring(0, 3) + "-" + s.Substring(3, 2) + "-" + s.Substring(5, 3);
            }
        }

        /// <summary>Bumps the config number (c#) when the accessory database shape changed.</summary>
        public void CheckStructure(string key)
        {
            string hash = Bytes.ToHex(Bytes.Sha512(Encoding.UTF8.GetBytes(key))).Substring(0, 16);
            if (_db.GetSetting("hk_structure", "") == hash) return;
            ConfigNumber = ConfigNumber >= 65535 ? 1 : ConfigNumber + 1;
            _db.SetSetting("hk_config", ConfigNumber.ToString(CultureInfo.InvariantCulture));
            _db.SetSetting("hk_structure", hash);
        }

        public bool IsPaired { get { lock (_sync) return _pairings.Count > 0; } }
        public int PairingCount { get { lock (_sync) return _pairings.Count; } }

        public HapPairing Get(string id)
        {
            lock (_sync)
            {
                HapPairing p;
                return id != null && _pairings.TryGetValue(id, out p) ? p : null;
            }
        }

        public List<HapPairing> All() { lock (_sync) return new List<HapPairing>(_pairings.Values); }

        public void Add(string id, byte[] publicKey, bool admin)
        {
            lock (_sync)
            {
                _pairings[id] = new HapPairing { Id = id, PublicKey = publicKey, Admin = admin };
                SavePairings();
            }
        }

        /// <summary>Removes a pairing; if no admin is left, removes them all. Returns the removed IDs.</summary>
        public List<string> Remove(string id)
        {
            lock (_sync)
            {
                var removed = new List<string>();
                if (_pairings.Remove(id)) removed.Add(id);
                bool anyAdmin = false;
                foreach (HapPairing p in _pairings.Values) anyAdmin |= p.Admin;
                if (!anyAdmin)
                {
                    removed.AddRange(_pairings.Keys);
                    _pairings.Clear();
                }
                SavePairings();
                return removed;
            }
        }

        private void SavePairings()
        {
            var sb = new StringBuilder();
            foreach (HapPairing p in _pairings.Values)
                sb.Append(p.Id).Append('\t').Append(Convert.ToBase64String(p.PublicKey)).Append('\t').Append(p.Admin ? "1" : "0").Append('\n');
            _db.SetSetting("hk_pairings", sb.ToString());
        }

        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("UpsMonitor.HomeKit");

        private static string Protect(byte[] plain)
        {
            return Convert.ToBase64String(ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser));
        }

        private static byte[] Unprotect(string stored)
        {
            if (string.IsNullOrEmpty(stored)) return null;
            try { return ProtectedData.Unprotect(Convert.FromBase64String(stored), Entropy, DataProtectionScope.CurrentUser); }
            catch (Exception) { return null; }
        }
    }
}
