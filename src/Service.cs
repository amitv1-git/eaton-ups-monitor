// Windows service host and the link between the service and the tray app.
//   UpsService     - "UpsMonitor" service (LocalSystem): runs UpsEngine + PipeServer.
//   PipeServer     - local named pipe \\.\pipe\UpsMonitor.Service, one text line per request,
//                    one JSON line per answer. Local signed-in users only (network logons are denied).
//   IUpsBackend    - what the dashboard needs. LocalBackend = engine in this process (portable mode);
//                    PipeBackend = the service.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace UpsMonitor
{
    internal interface IUpsBackend : IDisposable
    {
        bool IsService { get; }
        /// <summary>New snapshot and events after <paramref name="since"/>; null when the service can't be reached.</summary>
        PollResult Poll(long since);
        void Write(string path, long value, string description);
        void AddEvent(string text);
        HistoryStore History { get; }
        HomeKit.IHomeKitControl HomeKit { get; }
        /// <summary>Tell the engine that settings were saved to the database ("telegram" or "nut").</summary>
        void SettingsChanged(string what);
        string LogPath { get; }
    }

    internal sealed class LocalBackend : IUpsBackend
    {
        private readonly UpsEngine _engine;
        public LocalBackend(UpsEngine engine) { _engine = engine; }
        public bool IsService { get { return false; } }
        public PollResult Poll(long since) { return _engine.Poll(since); }
        public void Write(string path, long value, string description) { _engine.Write(path, value, description); }
        public void AddEvent(string text) { _engine.AddEvent(text); }
        public HistoryStore History { get { return _engine.History; } }
        public HomeKit.IHomeKitControl HomeKit { get { return _engine.HomeKit; } }
        public void SettingsChanged(string what) { if (what == "telegram") _engine.ReloadTelegram(); else if (what == "nut") _engine.ReloadNut(); }
        public string LogPath { get { return _engine.LogPath; } }
        public void Dispose() { _engine.Dispose(); }
    }

    // ===================================================================== service

    internal sealed class UpsService : ServiceBase
    {
        private UpsEngine _engine;
        private PipeServer _pipe;

        public UpsService()
        {
            ServiceName = AppPaths.ServiceName;
            CanStop = true;
            CanShutdown = true;
            AutoLog = true;
        }

        public static bool Installed
        {
            get
            {
                try
                {
                    foreach (ServiceController sc in ServiceController.GetServices())
                        using (sc) if (string.Equals(sc.ServiceName, AppPaths.ServiceName, StringComparison.OrdinalIgnoreCase)) return true;
                }
                catch (Exception) { }
                return false;
            }
        }

        protected override void OnStart(string[] args)
        {
            Secrets.MachineScope = true;
            _engine = new UpsEngine(AppPaths.ServiceDataDir, true);
            _engine.Start();
            _pipe = new PipeServer(_engine);
            _pipe.Start();
        }

        protected override void OnStop()
        {
            if (_pipe != null) _pipe.Dispose();
            if (_engine != null) _engine.Dispose();
            _pipe = null;
            _engine = null;
        }

        protected override void OnShutdown() { OnStop(); }

        /// <summary>Runs the service code in a console window (for testing, as administrator).</summary>
        public void RunInteractive()
        {
            OnStart(new string[0]);
            Console.WriteLine("Running. Press Enter to stop.");
            Console.ReadLine();
            OnStop();
        }
    }

    // ===================================================================== wire format

    internal static class Wire
    {
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };

        public static string Encode(object o) { return Json.Serialize(o); }
        public static Dictionary<string, object> Decode(string s) { return Json.Deserialize<Dictionary<string, object>>(s); }

        public static string B64(string s) { return Convert.ToBase64String(Encoding.UTF8.GetBytes(s ?? "")); }
        public static string UnB64(string s) { return Encoding.UTF8.GetString(Convert.FromBase64String(s)); }

        private static double Finite(double v) { return double.IsNaN(v) || double.IsInfinity(v) ? 0 : v; }

        public static Dictionary<string, object> FromPoll(PollResult r)
        {
            var d = new Dictionary<string, object>();
            d["seq"] = r.Seq;
            d["nutRunning"] = r.NutRunning;
            d["nutClients"] = r.NutClients;
            var ev = new List<object>();
            foreach (UpsEvent e in r.Events)
                ev.Add(new object[] { e.Seq, e.Time.Ticks, e.Text, e.NotifyTitle, e.NotifyText, (int)e.Icon });
            d["events"] = ev;
            UpsSnapshot s = r.Snapshot;
            if (s != null)
            {
                var sd = new Dictionary<string, object>();
                sd["connected"] = s.Connected;
                sd["time"] = s.Time.Ticks;
                sd["mfr"] = s.Manufacturer;
                sd["model"] = s.Model;
                sd["serial"] = s.Serial;
                var all = new List<object>();
                if (s.All != null)
                    foreach (KeyValuePair<string, UpsReading> kv in s.All)
                        all.Add(new object[] { kv.Key, kv.Value.Ok, kv.Value.Raw, Finite(kv.Value.Value), kv.Value.Text, kv.Value.ToString() });
                sd["all"] = all;
                sd["beeper"] = s.Beeper;
                d["snap"] = sd;
            }
            return d;
        }

        public static PollResult ToPoll(Dictionary<string, object> d)
        {
            var r = new PollResult();
            r.Seq = Convert.ToInt64(d["seq"]);
            r.NutRunning = Convert.ToBoolean(d["nutRunning"]);
            r.NutClients = Convert.ToInt32(d["nutClients"]);
            foreach (object o in (ArrayList)d["events"])
            {
                var a = (ArrayList)o;
                r.Events.Add(new UpsEvent
                {
                    Seq = Convert.ToInt64(a[0]),
                    Time = new DateTime(Convert.ToInt64(a[1])),
                    Text = (string)a[2],
                    NotifyTitle = (string)a[3],
                    NotifyText = (string)a[4],
                    Icon = (ToolTipIcon)Convert.ToInt32(a[5]),
                });
            }
            object so;
            if (d.TryGetValue("snap", out so) && so != null)
            {
                var sd = (Dictionary<string, object>)so;
                if (!Convert.ToBoolean(sd["connected"])) r.Snapshot = new UpsSnapshot();
                else
                {
                    var all = new Dictionary<string, UpsReading>();
                    foreach (object o in (ArrayList)sd["all"])
                    {
                        var a = (ArrayList)o;
                        all[(string)a[0]] = new UpsReading
                        {
                            Ok = Convert.ToBoolean(a[1]),
                            Raw = Convert.ToInt64(a[2]),
                            Value = Convert.ToDouble(a[3]),
                            Text = (string)a[4],
                            Display = (string)a[5],
                        };
                    }
                    r.Snapshot = UpsSnapshot.FromValues((string)sd["mfr"], (string)sd["model"], (string)sd["serial"], all);
                    int beeper = Convert.ToInt32(sd["beeper"]);
                    if (beeper > 0) r.Snapshot.Beeper = beeper;
                }
                r.Snapshot.Time = new DateTime(Convert.ToInt64(sd["time"]));
            }
            return r;
        }
    }

    // ===================================================================== pipe server (in the service)

    internal sealed class PipeServer : IDisposable
    {
        private readonly UpsEngine _engine;
        private volatile bool _stop;
        private readonly List<NamedPipeServerStream> _open = new List<NamedPipeServerStream>();

        public PipeServer(UpsEngine engine) { _engine = engine; }

        public void Start() { Spawn(); }

        private void Spawn()
        {
            if (_stop) return;
            new Thread(Serve) { IsBackground = true, Name = "pipe" }.Start();
        }

        private static PipeSecurity Security()
        {
            var ps = new PipeSecurity();
            ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
            ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            // The account running the server needs full control to open more instances of the pipe.
            using (WindowsIdentity me = WindowsIdentity.GetCurrent())
                ps.AddAccessRule(new PipeAccessRule(me.User, PipeAccessRights.FullControl, AccessControlType.Allow));
            ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
            return ps;
        }

        private void Serve()
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = new NamedPipeServerStream(AppPaths.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.None, 65536, 65536, Security());
            }
            catch (Exception ex)
            {
                _engine.AddEvent("Tray link (named pipe) failed: " + ex.Message);
                Thread.Sleep(5000);
                Spawn();
                return;
            }
            lock (_open) _open.Add(pipe);
            try
            {
                pipe.WaitForConnection();
                Spawn();   // next client
                var reader = new StreamReader(pipe, new UTF8Encoding(false));
                var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                while (!_stop)
                {
                    string line = reader.ReadLine();
                    if (line == null) break;
                    string answer;
                    try { answer = Handle(line); }
                    catch (Exception ex) { answer = Wire.Encode(new Dictionary<string, object> { { "error", ex.Message } }); }
                    writer.WriteLine(answer);
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            finally
            {
                lock (_open) _open.Remove(pipe);
                try { pipe.Dispose(); } catch (Exception) { }
            }
        }

        private string Handle(string line)
        {
            string[] a = line.Split(' ');
            switch (a[0])
            {
                case "POLL":
                    return Wire.Encode(Wire.FromPoll(_engine.Poll(long.Parse(a[1]))));
                case "WRITE":
                    _engine.Write(a[1], long.Parse(a[2]), a.Length > 3 && a[3].Length > 0 ? Wire.UnB64(a[3]) : null);
                    return "{}";
                case "LOG":
                    _engine.AddEvent(Wire.UnB64(a[1]));
                    return "{}";
                case "RELOAD":
                    if (a[1] == "telegram") _engine.ReloadTelegram();
                    else if (a[1] == "nut") _engine.ReloadNut();
                    return "{}";
                case "HK":
                {
                    HomeKit.IHomeKitControl hk = _engine.HomeKit;
                    return Wire.Encode(new Dictionary<string, object>
                    {
                        { "enabled", hk.Enabled }, { "outlets", hk.AllowOutlets }, { "running", hk.Running },
                        { "code", hk.SetupCode }, { "uri", hk.SetupUri }, { "port", hk.Port },
                        { "pairings", hk.PairingCount }, { "connected", hk.ConnectedCount }, { "error", hk.Error },
                    });
                }
                case "HKSET":
                {
                    HomeKit.IHomeKitControl hk = _engine.HomeKit;
                    if (a[1] == "enabled") hk.Enabled = a[2] == "1";
                    else if (a[1] == "outlets") hk.AllowOutlets = a[2] == "1";
                    else if (a[1] == "reset") hk.ResetPairing();
                    return "{}";
                }
                default:
                    return Wire.Encode(new Dictionary<string, object> { { "error", "unknown request" } });
            }
        }

        public void Dispose()
        {
            _stop = true;
            lock (_open) foreach (NamedPipeServerStream p in _open.ToArray()) try { p.Dispose(); } catch (Exception) { }
        }
    }

    // ===================================================================== pipe client (in the tray app)

    internal sealed class PipeBackend : IUpsBackend
    {
        private readonly object _lock = new object();
        private NamedPipeClientStream _pipe;
        private StreamReader _reader;
        private StreamWriter _writer;
        private readonly HistoryStore _history;

        public PipeBackend()
        {
            Secrets.MachineScope = true;
            _history = new HistoryStore(Path.Combine(AppPaths.ServiceDataDir, "data", "ups-history.db"));
        }

        public bool IsService { get { return true; } }
        public HistoryStore History { get { return _history; } }
        public string LogPath { get { return Path.Combine(AppPaths.ServiceDataDir, "ups-events.log"); } }
        public HomeKit.IHomeKitControl HomeKit { get { return new RemoteHomeKit(this); } }

        /// <summary>Sends one request; returns the answer, or null if the service is unreachable.</summary>
        public string Request(string line)
        {
            lock (_lock)
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        if (_pipe == null || !_pipe.IsConnected)
                        {
                            Close();
                            _pipe = new NamedPipeClientStream(".", AppPaths.PipeName, PipeDirection.InOut);
                            _pipe.Connect(400);
                            _reader = new StreamReader(_pipe, new UTF8Encoding(false));
                            _writer = new StreamWriter(_pipe, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                        }
                        _writer.WriteLine(line);
                        string answer = _reader.ReadLine();
                        if (answer != null) return answer;
                    }
                    catch (System.TimeoutException) { Close(); return null; }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { Close(); return null; }
                    catch (InvalidOperationException) { }
                    Close();
                }
                return null;
            }
        }

        private void Close()
        {
            try { if (_pipe != null) _pipe.Dispose(); } catch (Exception) { }
            _pipe = null;
            _reader = null;
            _writer = null;
        }

        public PollResult Poll(long since)
        {
            string a = Request("POLL " + since);
            return a == null ? null : Wire.ToPoll(Wire.Decode(a));
        }

        public void Write(string path, long value, string description)
        {
            if (Request("WRITE " + path + " " + value + " " + (description == null ? "" : Wire.B64(description))) == null)
                MessageBox.Show("The UPS Monitor service is not running, so the command was not sent.", "UPS Monitor", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        public void AddEvent(string text) { Request("LOG " + Wire.B64(text)); }

        public void SettingsChanged(string what) { Request("RELOAD " + what); }

        public void Dispose()
        {
            lock (_lock) Close();
            _history.Dispose();
        }

        private sealed class RemoteHomeKit : HomeKit.IHomeKitControl
        {
            private readonly PipeBackend _b;
            private Dictionary<string, object> _s;
            private DateTime _at;

            public RemoteHomeKit(PipeBackend b) { _b = b; }

            private object Get(string key)
            {
                if (_s == null || (DateTime.Now - _at).TotalMilliseconds > 500)
                {
                    string a = _b.Request("HK");
                    _s = a != null ? Wire.Decode(a) : new Dictionary<string, object> { { "error", "The UPS Monitor service is not running." } };
                    _at = DateTime.Now;
                }
                object v;
                return _s.TryGetValue(key, out v) ? v : null;
            }

            private void Set(string what, string value) { _b.Request("HKSET " + what + " " + value); _s = null; }

            public bool Enabled { get { return Convert.ToBoolean(Get("enabled")); } set { Set("enabled", value ? "1" : "0"); } }
            public bool AllowOutlets { get { return Convert.ToBoolean(Get("outlets")); } set { Set("outlets", value ? "1" : "0"); } }
            public bool Running { get { return Convert.ToBoolean(Get("running")); } }
            public string SetupCode { get { return (string)Get("code") ?? "---- ----"; } }
            public string SetupUri { get { return (string)Get("uri") ?? ""; } }
            public int Port { get { return Convert.ToInt32(Get("port")); } }
            public int PairingCount { get { return Convert.ToInt32(Get("pairings")); } }
            public int ConnectedCount { get { return Convert.ToInt32(Get("connected")); } }
            public string Error { get { return (string)Get("error"); } }
            public void ResetPairing() { Set("reset", "1"); }
        }
    }
}
