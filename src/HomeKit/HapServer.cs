// HomeKit Accessory Protocol (IP transport) server:
//   - HTTP/1.1 over TCP, switching to ChaCha20-Poly1305 framed encryption after pair-verify
//   - /pair-setup (SRP + Ed25519), /pair-verify (X25519 + Ed25519), /pairings
//   - /accessories, /characteristics (read, write, event subscriptions), EVENT/1.0 notifications
//   - Bonjour advertisement of _hap._tcp through Windows' DNS-SD API
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace UpsMonitor.HomeKit
{
    internal sealed class HapRequest
    {
        public string Method, Path;
        public Dictionary<string, string> Query = new Dictionary<string, string>();
        public byte[] Body = new byte[0];
    }

    internal sealed class HapResponse
    {
        public int Status;
        public string ContentType;
        public byte[] Body = new byte[0];
        public Action AfterSend;

        public static HapResponse Tlv(Tlv t)
        {
            return new HapResponse { Status = 200, ContentType = "application/pairing+tlv8", Body = t.Encode() };
        }

        public static HapResponse TlvError(int state, byte error)
        {
            return Tlv(new Tlv().Add(TlvType.State, (byte)state).Add(TlvType.Error, error));
        }

        public static HapResponse Json(int status, string json)
        {
            return new HapResponse { Status = status, ContentType = "application/hap+json", Body = Encoding.UTF8.GetBytes(json) };
        }

        private static string Reason(int code)
        {
            switch (code)
            {
                case 200: return "OK";
                case 204: return "No Content";
                case 207: return "Multi-Status";
                case 400: return "Bad Request";
                case 404: return "Not Found";
                case 422: return "Unprocessable Entity";
                case 470: return "Connection Authorization Required";
                case 500: return "Internal Server Error";
                case 503: return "Service Unavailable";
                default: return "Status";
            }
        }

        public byte[] ToBytes()
        {
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(Status).Append(' ').Append(Reason(Status)).Append("\r\n");
            if (ContentType != null && Body.Length > 0) sb.Append("Content-Type: ").Append(ContentType).Append("\r\n");
            sb.Append("Content-Length: ").Append(Body.Length).Append("\r\n\r\n");
            return Bytes.Concat(Encoding.ASCII.GetBytes(sb.ToString()), Body);
        }

        public static byte[] Event(string json)
        {
            byte[] body = Encoding.UTF8.GetBytes(json);
            string head = "EVENT/1.0 200 OK\r\nContent-Type: application/hap+json\r\nContent-Length: " + body.Length + "\r\n\r\n";
            return Bytes.Concat(Encoding.ASCII.GetBytes(head), body);
        }
    }

    // ================================================================== one TCP connection

    internal sealed class HapSession
    {
        private readonly HapServer _server;
        private readonly TcpClient _client;
        private readonly NetworkStream _net;
        private readonly object _sendLock = new object();
        private byte[] _buf = new byte[0];
        private byte[] _readKey, _writeKey;
        private ulong _readCounter, _writeCounter;
        private volatile bool _closed;

        public volatile bool Verified;
        public string ControllerId;
        public readonly HashSet<int> Events = new HashSet<int>();
        public readonly string Remote;

        // pair-verify state
        public byte[] PvPublic, PvControllerPublic, PvShared, PvKey;

        public HapSession(HapServer server, TcpClient client)
        {
            _server = server;
            _client = client;
            _client.NoDelay = true;
            _net = client.GetStream();
            Remote = client.Client.RemoteEndPoint != null ? client.Client.RemoteEndPoint.ToString() : "?";
        }

        public bool IsOpen { get { return !_closed; } }

        public void Run()
        {
            try
            {
                while (!_closed)
                {
                    HapRequest req = ReadRequest();
                    if (req == null) break;
                    HapResponse resp;
                    try { resp = _server.Handle(this, req); }
                    catch (Exception ex)
                    {
                        _server.Log("HomeKit: error handling " + req.Method + " " + req.Path + ": " + ex.Message);
                        resp = HapResponse.Json(500, "{\"status\":-70402}");
                    }
                    Send(resp.ToBytes());
                    if (resp.AfterSend != null) resp.AfterSend();
                }
            }
            catch (IOException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            finally
            {
                Close();
                _server.Removed(this);
            }
        }

        public void StartEncryption(byte[] readKey, byte[] writeKey, string controllerId)
        {
            lock (_sendLock)
            {
                _readKey = readKey;
                _writeKey = writeKey;
                _readCounter = _writeCounter = 0;
                ControllerId = controllerId;
                Verified = true;
            }
        }

        public void Close()
        {
            _closed = true;
            try { _client.Close(); } catch (Exception) { }
        }

        public void Send(byte[] data)
        {
            lock (_sendLock)
            {
                if (_closed) return;
                if (_writeKey == null)
                {
                    _net.Write(data, 0, data.Length);
                    return;
                }
                for (int off = 0; off < data.Length; off += 1024)
                {
                    int n = Math.Min(1024, data.Length - off);
                    byte[] aad = BitConverter.GetBytes((ushort)n);
                    byte[] ct = ChaChaPoly.Encrypt(_writeKey, ChaChaPoly.Nonce(_writeCounter++), aad, Bytes.Slice(data, off, n));
                    byte[] frame = Bytes.Concat(aad, ct);
                    _net.Write(frame, 0, frame.Length);
                }
            }
        }

        private HapRequest ReadRequest()
        {
            while (true)
            {
                int end = IndexOf(_buf, HeaderEnd);
                if (end >= 0)
                {
                    string head = Encoding.ASCII.GetString(_buf, 0, end);
                    string[] lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
                    string[] first = lines[0].Split(' ');
                    if (first.Length < 2) throw new IOException("bad request line");
                    int length = 0;
                    for (int i = 1; i < lines.Length; i++)
                    {
                        int colon = lines[i].IndexOf(':');
                        if (colon > 0 && lines[i].Substring(0, colon).Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                            int.TryParse(lines[i].Substring(colon + 1).Trim(), out length);
                    }
                    if (length < 0 || length > 1 << 20) throw new IOException("bad length");
                    int total = end + 4 + length;
                    while (_buf.Length < total) if (!Fill()) return null;

                    var req = new HapRequest { Method = first[0].ToUpperInvariant(), Body = Bytes.Slice(_buf, end + 4, length) };
                    string target = first[1];
                    int q = target.IndexOf('?');
                    req.Path = q >= 0 ? target.Substring(0, q) : target;
                    if (q >= 0)
                        foreach (string kv in target.Substring(q + 1).Split('&'))
                        {
                            int eq = kv.IndexOf('=');
                            if (eq > 0) req.Query[Uri.UnescapeDataString(kv.Substring(0, eq))] = Uri.UnescapeDataString(kv.Substring(eq + 1));
                            else if (kv.Length > 0) req.Query[kv] = "";
                        }
                    _buf = Bytes.Slice(_buf, total, _buf.Length - total);
                    return req;
                }
                if (_buf.Length > 1 << 16) throw new IOException("header too large");
                if (!Fill()) return null;
            }
        }

        private static readonly byte[] HeaderEnd = { 13, 10, 13, 10 };

        private static int IndexOf(byte[] hay, byte[] needle)
        {
            for (int i = 0; i + needle.Length <= hay.Length; i++)
            {
                int j = 0;
                while (j < needle.Length && hay[i + j] == needle[j]) j++;
                if (j == needle.Length) return i;
            }
            return -1;
        }

        /// <summary>Reads more plaintext into the buffer; false at end of stream.</summary>
        private bool Fill()
        {
            if (_readKey == null)
            {
                var tmp = new byte[4096];
                int n = _net.Read(tmp, 0, tmp.Length);
                if (n <= 0) return false;
                _buf = Bytes.Concat(_buf, Bytes.Slice(tmp, 0, n));
                return true;
            }
            byte[] aad = ReadExact(2);
            if (aad == null) return false;
            int len = BitConverter.ToUInt16(aad, 0);
            if (len > 1024) throw new IOException("frame too large");
            byte[] ct = ReadExact(len + 16);
            if (ct == null) return false;
            byte[] plain = ChaChaPoly.Decrypt(_readKey, ChaChaPoly.Nonce(_readCounter++), aad, ct);
            if (plain == null) throw new IOException("decryption failed");
            _buf = Bytes.Concat(_buf, plain);
            return true;
        }

        private byte[] ReadExact(int n)
        {
            var r = new byte[n];
            int got = 0;
            while (got < n)
            {
                int k = _net.Read(r, got, n - got);
                if (k <= 0) return null;
                got += k;
            }
            return r;
        }
    }

    // ================================================================== server

    internal sealed class HapServer : IDisposable
    {
        private readonly HapStore _store;
        private readonly HapAccessory _acc;
        private readonly Action<string> _log;
        private readonly List<HapSession> _sessions = new List<HapSession>();
        private readonly DnsSdAdvertiser _mdns = new DnsSdAdvertiser();
        private TcpListener _listener;
        private volatile bool _stop;

        private readonly object _setupLock = new object();
        private HapSession _setupOwner;
        private SrpServer _srp;
        private int _failedAttempts;

        public string Name = "Eaton UPS";
        public string Model = "UPS";
        public int Category = 7;   // outlet
        public IPAddress BindAddress = IPAddress.Any;
        public bool AdvertiseEnabled = true;

        public HapServer(HapStore store, HapAccessory acc, Action<string> log)
        {
            _store = store;
            _acc = acc;
            _log = log;
        }

        public void Log(string text) { if (_log != null) _log(text); }

        public int SessionCount { get { lock (_sessions) { int n = 0; foreach (HapSession s in _sessions) if (s.Verified) n++; return n; } } }
        public string AdvertiseError { get { return _mdns.LastError; } }

        public void Start()
        {
            _store.CheckStructure(_acc.StructureKey());
            _listener = new TcpListener(BindAddress, _store.Port);
            _listener.Start();
            var t = new Thread(AcceptLoop) { IsBackground = true, Name = "HAP accept" };
            t.Start();
            Advertise();
        }

        public void Advertise()
        {
            if (!AdvertiseEnabled) return;
            var txt = new Dictionary<string, string>();
            txt["c#"] = _store.ConfigNumber.ToString(CultureInfo.InvariantCulture);
            txt["ff"] = "0";
            txt["id"] = _store.DeviceId;
            txt["md"] = Model;
            txt["pv"] = "1.1";
            txt["s#"] = "1";
            txt["sf"] = _store.IsPaired ? "0" : "1";
            txt["ci"] = Category.ToString(CultureInfo.InvariantCulture);
            txt["sh"] = _store.SetupHash;
            _mdns.Register(Name, _store.Port, txt);
        }

        private void AcceptLoop()
        {
            while (!_stop)
            {
                TcpClient c;
                try { c = _listener.AcceptTcpClient(); }
                catch (SocketException) { if (_stop) return; continue; }
                catch (ObjectDisposedException) { return; }
                catch (InvalidOperationException) { return; }
                var s = new HapSession(this, c);
                lock (_sessions) _sessions.Add(s);
                new Thread(s.Run) { IsBackground = true, Name = "HAP session" }.Start();
            }
        }

        internal void Removed(HapSession s)
        {
            lock (_sessions) _sessions.Remove(s);
            lock (_setupLock) if (_setupOwner == s) { _setupOwner = null; _srp = null; }
        }

        public void Dispose()
        {
            _stop = true;
            try { if (_listener != null) _listener.Stop(); } catch (Exception) { }
            List<HapSession> all;
            lock (_sessions) all = new List<HapSession>(_sessions);
            foreach (HapSession s in all) s.Close();
            _mdns.Dispose();
        }

        /// <summary>Sends EVENT notifications for changed characteristics to subscribed controllers.</summary>
        public void Notify(IList<HapChar> changed, HapSession except)
        {
            if (changed.Count == 0) return;
            List<HapSession> all;
            lock (_sessions) all = new List<HapSession>(_sessions);
            foreach (HapSession s in all)
            {
                if (!s.Verified || s == except) continue;
                var sb = new StringBuilder("{\"characteristics\":[");
                int n = 0;
                lock (s.Events)
                    foreach (HapChar c in changed)
                    {
                        if (!s.Events.Contains(c.Iid)) continue;
                        if (n++ > 0) sb.Append(',');
                        sb.Append("{\"aid\":1,\"iid\":").Append(c.Iid).Append(",\"value\":").Append(Json.Value(_acc.GetValue(c))).Append('}');
                    }
                if (n == 0) continue;
                sb.Append("]}");
                byte[] ev = HapResponse.Event(sb.ToString());
                HapSession target = s;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try { target.Send(ev); }
                    catch (Exception) { target.Close(); }
                });
            }
        }

        // ------------------------------------------------------------ routing

        internal HapResponse Handle(HapSession s, HapRequest r)
        {
            if (r.Method == "POST" && r.Path == "/pair-setup") return PairSetup(s, Tlv.Parse(r.Body));
            if (r.Method == "POST" && r.Path == "/pair-verify") return PairVerify(s, Tlv.Parse(r.Body));
            if (r.Method == "POST" && r.Path == "/identify")
            {
                if (_store.IsPaired) return HapResponse.Json(400, "{\"status\":-70401}");
                Log("HomeKit: identify requested");
                return new HapResponse { Status = 204 };
            }
            if (!s.Verified) return HapResponse.Json(470, "{\"status\":-70401}");

            if (r.Method == "GET" && r.Path == "/accessories") return HapResponse.Json(200, _acc.ToJson());
            if (r.Method == "GET" && r.Path == "/characteristics") return ReadChars(s, r);
            if (r.Method == "PUT" && r.Path == "/characteristics") return WriteChars(s, r);
            if (r.Method == "PUT" && r.Path == "/prepare") return HapResponse.Json(200, "{\"status\":0}");
            if (r.Method == "POST" && r.Path == "/pairings") return Pairings(s, Tlv.Parse(r.Body));
            return HapResponse.Json(404, "{\"status\":-70409}");
        }

        // ------------------------------------------------------------ pair setup

        private HapResponse PairSetup(HapSession s, Tlv req)
        {
            int state = req.GetByte(TlvType.State, 0);
            lock (_setupLock)
            {
                if (state == 1)
                {
                    if (_store.IsPaired) return HapResponse.TlvError(2, TlvError.Unavailable);
                    if (_failedAttempts >= 100) return HapResponse.TlvError(2, TlvError.MaxTries);
                    if (_setupOwner != null && _setupOwner != s && _setupOwner.IsOpen) return HapResponse.TlvError(2, TlvError.Busy);
                    _setupOwner = s;
                    _srp = new SrpServer(SrpServer.User, _store.SetupCode);
                    return HapResponse.Tlv(new Tlv().Add(TlvType.State, 2).Add(TlvType.PublicKey, _srp.B).Add(TlvType.Salt, _srp.Salt));
                }
                if (_setupOwner != s || _srp == null) return HapResponse.TlvError(state + 1, TlvError.Unknown);

                if (state == 3)
                {
                    byte[] m2 = _srp.Verify(req.Get(TlvType.PublicKey) ?? new byte[0], req.Get(TlvType.Proof) ?? new byte[0]);
                    if (m2 == null)
                    {
                        _failedAttempts++;
                        _setupOwner = null;
                        _srp = null;
                        Log("HomeKit: pairing failed - wrong setup code");
                        return HapResponse.TlvError(4, TlvError.Authentication);
                    }
                    return HapResponse.Tlv(new Tlv().Add(TlvType.State, 4).Add(TlvType.Proof, m2));
                }

                if (state == 5 && _srp.K != null)
                {
                    byte[] key = Hkdf.Sha512(_srp.K, "Pair-Setup-Encrypt-Salt", "Pair-Setup-Encrypt-Info", 32);
                    byte[] plain = ChaChaPoly.Decrypt(key, ChaChaPoly.Nonce("PS-Msg05"), null, req.Get(TlvType.EncryptedData));
                    if (plain == null) return HapResponse.TlvError(6, TlvError.Authentication);
                    Tlv sub = Tlv.Parse(plain);
                    byte[] id = sub.Get(TlvType.Identifier), ltpk = sub.Get(TlvType.PublicKey), sig = sub.Get(TlvType.Signature);
                    if (id == null || ltpk == null || sig == null) return HapResponse.TlvError(6, TlvError.Authentication);
                    byte[] iosX = Hkdf.Sha512(_srp.K, "Pair-Setup-Controller-Sign-Salt", "Pair-Setup-Controller-Sign-Info", 32);
                    if (!Ed25519.Verify(ltpk, Bytes.Concat(iosX, id, ltpk), sig)) return HapResponse.TlvError(6, TlvError.Authentication);

                    _store.Add(Encoding.UTF8.GetString(id), ltpk, true);

                    byte[] accX = Hkdf.Sha512(_srp.K, "Pair-Setup-Accessory-Sign-Salt", "Pair-Setup-Accessory-Sign-Info", 32);
                    byte[] accId = Encoding.UTF8.GetBytes(_store.DeviceId);
                    byte[] accSig = Ed25519.Sign(_store.Seed, Bytes.Concat(accX, accId, _store.PublicKey));
                    byte[] subResp = new Tlv().Add(TlvType.Identifier, accId).Add(TlvType.PublicKey, _store.PublicKey)
                                              .Add(TlvType.Signature, accSig).Encode();
                    byte[] enc = ChaChaPoly.Encrypt(key, ChaChaPoly.Nonce("PS-Msg06"), null, subResp);
                    _setupOwner = null;
                    _srp = null;
                    _failedAttempts = 0;
                    HapResponse resp = HapResponse.Tlv(new Tlv().Add(TlvType.State, 6).Add(TlvType.EncryptedData, enc));
                    resp.AfterSend = delegate
                    {
                        Log("HomeKit: paired with Apple Home");
                        Advertise();
                    };
                    return resp;
                }
                return HapResponse.TlvError(state + 1, TlvError.Unknown);
            }
        }

        // ------------------------------------------------------------ pair verify

        private HapResponse PairVerify(HapSession s, Tlv req)
        {
            int state = req.GetByte(TlvType.State, 0);
            if (state == 1)
            {
                byte[] ctrlPub = req.Get(TlvType.PublicKey);
                if (ctrlPub == null || ctrlPub.Length != 32) return HapResponse.TlvError(2, TlvError.Authentication);
                byte[] priv = Bytes.Random(32);
                byte[] pub = X25519.PublicKey(priv);
                byte[] shared = X25519.ScalarMult(priv, ctrlPub);
                byte[] accId = Encoding.UTF8.GetBytes(_store.DeviceId);
                byte[] sig = Ed25519.Sign(_store.Seed, Bytes.Concat(pub, accId, ctrlPub));
                byte[] key = Hkdf.Sha512(shared, "Pair-Verify-Encrypt-Salt", "Pair-Verify-Encrypt-Info", 32);
                byte[] enc = ChaChaPoly.Encrypt(key, ChaChaPoly.Nonce("PV-Msg02"), null,
                    new Tlv().Add(TlvType.Identifier, accId).Add(TlvType.Signature, sig).Encode());
                s.PvPublic = pub;
                s.PvControllerPublic = ctrlPub;
                s.PvShared = shared;
                s.PvKey = key;
                return HapResponse.Tlv(new Tlv().Add(TlvType.State, 2).Add(TlvType.PublicKey, pub).Add(TlvType.EncryptedData, enc));
            }
            if (state == 3)
            {
                if (s.PvKey == null) return HapResponse.TlvError(4, TlvError.Authentication);
                byte[] plain = ChaChaPoly.Decrypt(s.PvKey, ChaChaPoly.Nonce("PV-Msg03"), null, req.Get(TlvType.EncryptedData));
                if (plain == null) return HapResponse.TlvError(4, TlvError.Authentication);
                Tlv sub = Tlv.Parse(plain);
                byte[] id = sub.Get(TlvType.Identifier), sig = sub.Get(TlvType.Signature);
                if (id == null || sig == null) return HapResponse.TlvError(4, TlvError.Authentication);
                string controller = Encoding.UTF8.GetString(id);
                HapPairing p = _store.Get(controller);
                if (p == null || !Ed25519.Verify(p.PublicKey, Bytes.Concat(s.PvControllerPublic, id, s.PvPublic), sig))
                    return HapResponse.TlvError(4, TlvError.Authentication);

                byte[] readKey = Hkdf.Sha512(s.PvShared, "Control-Salt", "Control-Write-Encryption-Key", 32);
                byte[] writeKey = Hkdf.Sha512(s.PvShared, "Control-Salt", "Control-Read-Encryption-Key", 32);
                s.PvKey = s.PvShared = null;
                HapResponse resp = HapResponse.Tlv(new Tlv().Add(TlvType.State, 4));
                resp.AfterSend = delegate { s.StartEncryption(readKey, writeKey, controller); };
                return resp;
            }
            return HapResponse.TlvError(state + 1, TlvError.Unknown);
        }

        // ------------------------------------------------------------ pairings management

        private HapResponse Pairings(HapSession s, Tlv req)
        {
            HapPairing me = _store.Get(s.ControllerId);
            if (me == null || !me.Admin) return HapResponse.TlvError(2, TlvError.Authentication);
            int method = req.GetByte(TlvType.Method, -1);

            if (method == 3)   // add
            {
                byte[] id = req.Get(TlvType.Identifier), ltpk = req.Get(TlvType.PublicKey);
                if (id == null || ltpk == null) return HapResponse.TlvError(2, TlvError.Unknown);
                string sid = Encoding.UTF8.GetString(id);
                HapPairing existing = _store.Get(sid);
                if (existing != null && !Bytes.Equal(existing.PublicKey, ltpk)) return HapResponse.TlvError(2, TlvError.Unknown);
                if (existing == null && _store.PairingCount >= 16) return HapResponse.TlvError(2, TlvError.MaxPeers);
                _store.Add(sid, ltpk, req.GetByte(TlvType.Permissions, 0) == 1);
                Log("HomeKit: another Home user/device was given access");
                return HapResponse.Tlv(new Tlv().Add(TlvType.State, 2));
            }
            if (method == 4)   // remove
            {
                byte[] id = req.Get(TlvType.Identifier);
                if (id == null) return HapResponse.TlvError(2, TlvError.Unknown);
                List<string> removed = _store.Remove(Encoding.UTF8.GetString(id));
                HapResponse resp = HapResponse.Tlv(new Tlv().Add(TlvType.State, 2));
                resp.AfterSend = delegate
                {
                    List<HapSession> all;
                    lock (_sessions) all = new List<HapSession>(_sessions);
                    foreach (HapSession x in all) if (x.ControllerId != null && removed.Contains(x.ControllerId)) x.Close();
                    if (!_store.IsPaired)
                    {
                        Log("HomeKit: removed from Apple Home - ready to pair again");
                        Advertise();
                    }
                };
                return resp;
            }
            if (method == 5)   // list
            {
                var t = new Tlv().Add(TlvType.State, 2);
                bool first = true;
                foreach (HapPairing p in _store.All())
                {
                    if (!first) t.Add(TlvType.Separator, new byte[0]);
                    first = false;
                    t.Add(TlvType.Identifier, Encoding.UTF8.GetBytes(p.Id)).Add(TlvType.PublicKey, p.PublicKey)
                     .Add(TlvType.Permissions, (byte)(p.Admin ? 1 : 0));
                }
                return HapResponse.Tlv(t);
            }
            return HapResponse.TlvError(2, TlvError.Unknown);
        }

        // ------------------------------------------------------------ characteristics

        private HapResponse ReadChars(HapSession s, HapRequest r)
        {
            string ids;
            if (!r.Query.TryGetValue("id", out ids)) return HapResponse.Json(400, "{\"status\":-70410}");
            bool meta = Flag(r, "meta"), perms = Flag(r, "perms"), type = Flag(r, "type"), ev = Flag(r, "ev");
            var items = new List<string>();
            bool anyError = false;
            var statuses = new List<int>();
            var parts = ids.Split(',');
            var chars = new HapChar[parts.Length];
            var iids = new int[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                string[] ai = parts[i].Split('.');
                int aid = 0, iid = 0;
                if (ai.Length == 2) { int.TryParse(ai[0], out aid); int.TryParse(ai[1], out iid); }
                iids[i] = iid;
                HapChar c = aid == HapAccessory.Aid ? _acc.Get(iid) : null;
                int st = c == null ? -70409 : (!c.Can("pr") ? -70405 : 0);
                chars[i] = st == 0 ? c : null;
                statuses.Add(st);
                if (st != 0) anyError = true;
            }
            for (int i = 0; i < parts.Length; i++)
            {
                var sb = new StringBuilder();
                if (chars[i] == null)
                {
                    sb.Append("{\"aid\":1,\"iid\":").Append(iids[i]).Append(",\"status\":").Append(statuses[i]).Append('}');
                }
                else
                {
                    bool subscribed;
                    lock (s.Events) subscribed = s.Events.Contains(chars[i].Iid);
                    lock (_acc.Sync) _acc.AppendChar(sb, chars[i], meta, perms, type, ev, subscribed);
                    if (anyError) sb.Insert(sb.Length - 1, ",\"status\":0");
                }
                items.Add(sb.ToString());
            }
            return HapResponse.Json(anyError ? 207 : 200, "{\"characteristics\":[" + string.Join(",", items.ToArray()) + "]}");
        }

        private static bool Flag(HapRequest r, string name)
        {
            string v;
            return r.Query.TryGetValue(name, out v) && (v == "1" || v == "true");
        }

        private HapResponse WriteChars(HapSession s, HapRequest r)
        {
            object[] list;
            try
            {
                var root = new JavaScriptSerializer().DeserializeObject(Encoding.UTF8.GetString(r.Body)) as Dictionary<string, object>;
                object arr;
                list = root != null && root.TryGetValue("characteristics", out arr) ? arr as object[] : null;
            }
            catch (ArgumentException) { list = null; }
            catch (InvalidOperationException) { list = null; }
            if (list == null) return HapResponse.Json(400, "{\"status\":-70410}");

            var results = new List<string>();
            var changed = new List<HapChar>();
            bool anyError = false;
            foreach (object o in list)
            {
                var d = o as Dictionary<string, object>;
                if (d == null) continue;
                int aid = d.ContainsKey("aid") ? Convert.ToInt32(d["aid"], CultureInfo.InvariantCulture) : 0;
                int iid = d.ContainsKey("iid") ? Convert.ToInt32(d["iid"], CultureInfo.InvariantCulture) : 0;
                HapChar c = aid == HapAccessory.Aid ? _acc.Get(iid) : null;
                int status = 0;
                if (c == null) status = -70409;
                else
                {
                    object evObj;
                    if (d.TryGetValue("ev", out evObj))
                    {
                        if (!c.Can("ev")) status = -70406;
                        else
                        {
                            bool on = evObj is bool ? (bool)evObj : Convert.ToInt32(evObj, CultureInfo.InvariantCulture) != 0;
                            lock (s.Events) { if (on) s.Events.Add(iid); else s.Events.Remove(iid); }
                        }
                    }
                    object valObj;
                    if (status == 0 && d.TryGetValue("value", out valObj))
                    {
                        if (!c.Can("pw")) status = -70404;
                        else
                        {
                            object v = c.Coerce(valObj);
                            if (v == null) status = -70410;
                            else
                            {
                                status = c.OnWrite != null ? c.OnWrite(v) : 0;
                                if (status == 0 && c.Can("pr") && _acc.Set(c, v)) changed.Add(c);
                            }
                        }
                    }
                }
                if (status != 0) anyError = true;
                results.Add("{\"aid\":" + aid + ",\"iid\":" + iid + ",\"status\":" + status + "}");
            }
            Notify(changed, s);
            if (!anyError) return new HapResponse { Status = 204 };
            return HapResponse.Json(207, "{\"characteristics\":[" + string.Join(",", results.ToArray()) + "]}");
        }
    }
}
