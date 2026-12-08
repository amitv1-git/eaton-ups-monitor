// NUT (Network UPS Tools) server: speaks the upsd network protocol (RFC 9271) on TCP 3493,
// so Home Assistant's "Network UPS Tools" integration - and any other NUT client such as
// upsmon, Synology DSM or TrueNAS - can read this UPS and run commands.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace UpsMonitor
{
    internal sealed class NutSettings
    {
        public bool Enabled;
        public int Port = 3493;
        public string UpsName = "eaton";
        public string User = "";
        public string Password = "";
        public bool AllowPower;

        public static NutSettings Load(HistoryStore db)
        {
            var s = new NutSettings();
            s.Enabled = db.GetSetting("nut_enabled", "0") == "1";
            int port;
            if (int.TryParse(db.GetSetting("nut_port", ""), out port) && port > 0 && port < 65536) s.Port = port;
            s.UpsName = db.GetSetting("nut_name", "eaton");
            s.User = db.GetSetting("nut_user", "");
            s.Password = Unprotect(db.GetSetting("nut_pass", ""));
            s.AllowPower = db.GetSetting("nut_power", "0") == "1";
            return s;
        }

        public void Save(HistoryStore db)
        {
            db.SetSetting("nut_enabled", Enabled ? "1" : "0");
            db.SetSetting("nut_port", Port.ToString(CultureInfo.InvariantCulture));
            db.SetSetting("nut_name", UpsName);
            db.SetSetting("nut_user", User);
            db.SetSetting("nut_pass", Protect(Password));
            db.SetSetting("nut_power", AllowPower ? "1" : "0");
        }

        public NutSettings Clone() { return (NutSettings)MemberwiseClone(); }

        private static string Protect(string plain) { return Secrets.ProtectText(plain, "UpsMonitor.NUT"); }

        private static string Unprotect(string stored) { return Secrets.UnprotectText(stored, "UpsMonitor.NUT"); }
    }

    internal sealed class NutServer : IDisposable
    {
        public const string Version = AppInfo.Version;

        private sealed class Command
        {
            public string Desc;
            public bool Power;                       // cuts or restores power: needs "allow power commands"
            public KeyValuePair<string, long>[] Writes;
        }

        private readonly Dictionary<string, Command> _commands = new Dictionary<string, Command>();
        private readonly Action<string> _log;
        private readonly WriteRequest _write;        // thread-safe (marshals to the UI thread)
        private readonly object _sync = new object();
        private SortedDictionary<string, string> _vars = new SortedDictionary<string, string>(StringComparer.Ordinal);
        private bool _stale = true;
        private string _desc = "Eaton UPS";
        private NutSettings _settings;
        private TcpListener _listener;
        private volatile bool _stop;
        private readonly List<TcpClient> _clients = new List<TcpClient>();
        private int _logins;

        public NutServer(NutSettings settings, Action<string> log, WriteRequest write)
        {
            _settings = settings.Clone();
            _log = log;
            _write = write;

            const string beep = "UPS.PowerSummary.AudibleAlarmControl", test = "UPS.BatterySystem.Battery.Test";
            const string upsOff = "UPS.PowerSummary.DelayBeforeShutdown", upsOn = "UPS.PowerSummary.DelayBeforeStartup";
            Add("beeper.enable", "Enable the UPS beeper", false, W(beep, 2));
            Add("beeper.disable", "Disable the UPS beeper", false, W(beep, 1));
            Add("beeper.mute", "Mute the current UPS alarm", false, W(beep, 3));
            Add("test.battery.start.quick", "Start a quick battery test", false, W(test, 1));
            Add("test.battery.start.deep", "Start a deep battery test", false, W(test, 2));
            Add("test.battery.stop", "Stop a battery test", false, W(test, 3));
            Add("shutdown.return", "Turn off the load in 20 s and return when power is back", true, W(upsOn, 30), W(upsOff, 20));
            Add("shutdown.stayoff", "Turn off the load in 20 s and stay off", true, W(upsOn, -1), W(upsOff, 20));
            Add("shutdown.stop", "Cancel a pending shutdown", true, W(upsOff, -1), W(upsOn, -1));
            for (int n = 1; n <= 2; n++)
            {
                string p = "UPS.OutletSystem.Outlet[" + n + "].";
                Add("outlet." + n + ".load.off", "Turn off outlet group " + n, true, W(p + "DelayBeforeShutdown", 0));
                Add("outlet." + n + ".load.on", "Turn on outlet group " + n, true, W(p + "DelayBeforeStartup", 0));
                Add("outlet." + n + ".load.cycle", "Power-cycle outlet group " + n, true, W(p + "DelayBeforeReboot", 5));
            }
        }

        private static KeyValuePair<string, long> W(string path, long v) { return new KeyValuePair<string, long>(path, v); }

        private void Add(string name, string desc, bool power, params KeyValuePair<string, long>[] writes)
        {
            _commands[name] = new Command { Desc = desc, Power = power, Writes = writes };
        }

        public NutSettings Settings
        {
            get { lock (_sync) return _settings.Clone(); }
            set { lock (_sync) _settings = value.Clone(); }
        }

        public int ClientCount { get { lock (_clients) return _clients.Count; } }
        public bool Running { get { return _listener != null; } }

        public void Start()
        {
            _listener = new TcpListener(IPAddress.Any, _settings.Port);
            _listener.Start();
            new Thread(AcceptLoop) { IsBackground = true, Name = "NUT accept" }.Start();
        }

        public void Dispose()
        {
            _stop = true;
            try { if (_listener != null) _listener.Stop(); } catch (Exception) { }
            lock (_clients) foreach (TcpClient c in _clients) try { c.Close(); } catch (Exception) { }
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
                lock (_clients)
                {
                    if (_clients.Count >= 16) { c.Close(); continue; }
                    _clients.Add(c);
                }
                TcpClient client = c;
                new Thread(delegate() { Serve(client); }) { IsBackground = true, Name = "NUT client" }.Start();
            }
        }

        // ------------------------------------------------------------ live values (UI thread)

        public void Update(UpsSnapshot s)
        {
            var v = new SortedDictionary<string, string>(StringComparer.Ordinal);
            if (s.Connected)
            {
                string mfr = string.IsNullOrEmpty(s.Manufacturer) ? "EATON" : s.Manufacturer.Trim();
                string model = string.IsNullOrEmpty(s.Model) ? "UPS" : s.Model.Trim();
                v["device.mfr"] = v["ups.mfr"] = mfr;
                v["device.model"] = v["ups.model"] = model;
                if (!string.IsNullOrEmpty(s.Serial)) v["device.serial"] = v["ups.serial"] = s.Serial.Trim();
                v["device.type"] = "ups";
                v["driver.name"] = "UpsMonitor";
                v["driver.version"] = Version;
                v["ups.status"] = Status(s);
                Num(v, "ups.load", s.Load, "0");
                Num(v, "ups.realpower", s.OutW, "0");
                Num(v, "ups.power", s.OutVA, "0");
                Num(v, "ups.temperature", s.TempC, "0.0");
                Num(v, "battery.charge", s.Charge, "0");
                Num(v, "battery.runtime", s.RuntimeSec, "0");
                Num(v, "battery.voltage", s.BattV, "0.0");
                Num(v, "input.voltage", s.InV, "0.0");
                Num(v, "input.frequency", s.InHz, "0.0");
                Num(v, "output.voltage", s.OutV, "0.0");
                Num(v, "output.frequency", s.OutHz, "0.0");
                Num(v, "output.current", s.OutA, "0.0");
                if (s.Beeper > 0) v["ups.beeper.status"] = s.Beeper == 1 ? "disabled" : s.Beeper == 2 ? "enabled" : "muted";
                Num(v, "battery.charge.low", UpsSnapshot.NumOr(s.All, "UPS.PowerSummary.RemainingCapacityLimit", double.NaN), "0");
                int test = (int)UpsSnapshot.NumOr(s.All, "UPS.BatterySystem.Battery.Test", -1);
                if (test > 0) v["ups.test.result"] = ControlsPanel.TestResultName(test);
                Num(v, "ups.timer.shutdown", UpsSnapshot.NumOr(s.All, "UPS.PowerSummary.DelayBeforeShutdown", double.NaN), "0");
                Num(v, "ups.timer.start", UpsSnapshot.NumOr(s.All, "UPS.PowerSummary.DelayBeforeStartup", double.NaN), "0");
                for (int n = 1; n <= 2; n++)
                {
                    string key = "UPS.OutletSystem.Outlet[" + n + "].PresentStatus.SwitchOnOff";
                    if (s.All == null || !s.All.ContainsKey(key)) continue;
                    v["outlet." + n + ".desc"] = "Outlet group " + n;
                    v["outlet." + n + ".status"] = UpsSnapshot.NumOr(s.All, key, 1) != 0 ? "on" : "off";
                    v["outlet." + n + ".switchable"] = "yes";
                }
                var alarms = new List<string>();
                if (s.InternalFailure) alarms.Add("Internal failure");
                if (s.OverTemperature) alarms.Add("Over temperature");
                if (s.NeedReplacement) alarms.Add("Replace battery");
                if (s.InputOutOfRange) alarms.Add("Input voltage out of range");
                if (alarms.Count > 0) v["ups.alarm"] = string.Join(", ", alarms.ToArray());
            }
            lock (_sync)
            {
                _vars = v;
                _stale = !s.Connected;
                if (s.Connected) _desc = (s.Manufacturer + " " + s.Model).Trim();
            }
        }

        private static void Num(IDictionary<string, string> v, string key, double value, string fmt)
        {
            if (!double.IsNaN(value)) v[key] = value.ToString(fmt, CultureInfo.InvariantCulture);
        }

        private static string Status(UpsSnapshot s)
        {
            var f = new List<string>();
            bool onBattery = !s.AcPresent || s.Discharging;
            f.Add(onBattery ? "OB" : "OL");
            if (s.Discharging) f.Add("DISCHRG");
            else if (s.Charging) f.Add("CHRG");
            if (s.LowBattery || s.ShutdownImminent) f.Add("LB");
            if (s.Overload) f.Add("OVER");
            if (s.NeedReplacement) f.Add("RB");
            if (s.InternalFailure || s.OverTemperature || s.InputOutOfRange) f.Add("ALARM");
            return string.Join(" ", f.ToArray());
        }

        // ------------------------------------------------------------ protocol

        private void Serve(TcpClient client)
        {
            string remote = client.Client.RemoteEndPoint is IPEndPoint ? ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString() : "?";
            string user = null, pass = null;
            bool loggedIn = false;
            try
            {
                client.ReceiveTimeout = 0;
                NetworkStream ns = client.GetStream();
                var reader = new StreamReader(ns, new UTF8Encoding(false));
                var writer = new StreamWriter(ns, new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };
                while (!_stop)
                {
                    string line = reader.ReadLine();
                    if (line == null) break;
                    if (line.Length > 1024) { writer.WriteLine("ERR INVALID-ARGUMENT"); break; }
                    List<string> a = Tokenize(line);
                    if (a.Count == 0) continue;
                    string cmd = a[0].ToUpperInvariant();
                    if (cmd == "LOGOUT") { writer.WriteLine("OK Goodbye"); break; }
                    var reply = new StringBuilder();
                    Handle(cmd, a, remote, ref user, ref pass, ref loggedIn, reply);
                    writer.Write(reply.ToString());
                }
            }
            catch (IOException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                if (loggedIn) Interlocked.Decrement(ref _logins);
                lock (_clients) _clients.Remove(client);
                try { client.Close(); } catch (Exception) { }
            }
        }

        private void Handle(string cmd, List<string> a, string remote, ref string user, ref string pass, ref bool loggedIn, StringBuilder r)
        {
            NutSettings set = Settings;
            switch (cmd)
            {
                case "VER":
                    Line(r, "Network UPS Tools upsd 2.8.1 - UpsMonitor " + Version);
                    return;
                case "NETVER":
                    Line(r, "1.3");
                    return;
                case "HELP":
                    Line(r, "Commands: HELP VER GET LIST SET INSTCMD LOGIN LOGOUT USERNAME PASSWORD STARTTLS");
                    return;
                case "STARTTLS":
                    Line(r, "ERR FEATURE-NOT-CONFIGURED");
                    return;
                case "USERNAME":
                    if (a.Count < 2) { Line(r, "ERR INVALID-ARGUMENT"); return; }
                    if (user != null) { Line(r, "ERR ALREADY-SET-USERNAME"); return; }
                    user = a[1];
                    Line(r, "OK");
                    return;
                case "PASSWORD":
                    if (a.Count < 2) { Line(r, "ERR INVALID-ARGUMENT"); return; }
                    if (pass != null) { Line(r, "ERR ALREADY-SET-PASSWORD"); return; }
                    pass = a[1];
                    Line(r, "OK");
                    return;
                case "LOGIN":
                    if (a.Count < 2) { Line(r, "ERR INVALID-ARGUMENT"); return; }
                    if (!Ups(a[1], set)) { Line(r, "ERR UNKNOWN-UPS"); return; }
                    if (loggedIn) { Line(r, "ERR ALREADY-LOGGED-IN"); return; }
                    loggedIn = true;
                    Interlocked.Increment(ref _logins);
                    Line(r, "OK");
                    return;
                case "PRIMARY":
                case "MASTER":
                    if (a.Count < 2 || !Ups(a[1], set)) { Line(r, "ERR UNKNOWN-UPS"); return; }
                    Line(r, Authorized(user, pass, set) ? "OK" : "ERR ACCESS-DENIED");
                    return;
                case "FSD":
                    Line(r, "ERR ACCESS-DENIED");
                    return;
                case "SET":
                    Line(r, a.Count >= 3 && a[1].ToUpperInvariant() == "VAR" && !Ups(a[2], set) ? "ERR UNKNOWN-UPS" : "ERR READONLY");
                    return;
                case "INSTCMD":
                    InstCmd(a, remote, user, pass, set, r);
                    return;
                case "GET":
                    Get(a, set, r);
                    return;
                case "LIST":
                    List(a, set, r);
                    return;
                default:
                    Line(r, "ERR UNKNOWN-COMMAND");
                    return;
            }
        }

        private static bool Ups(string name, NutSettings set) { return string.Equals(name, set.UpsName, StringComparison.Ordinal); }

        private static bool Authorized(string user, string pass, NutSettings set)
        {
            if (set.User.Length == 0 || set.Password.Length == 0 || user == null || pass == null) return false;
            byte[] a = Encoding.UTF8.GetBytes(user + "\n" + pass), b = Encoding.UTF8.GetBytes(set.User + "\n" + set.Password);
            if (a.Length != b.Length) return false;
            int d = 0;
            for (int i = 0; i < a.Length; i++) d |= a[i] ^ b[i];
            return d == 0;
        }

        private void InstCmd(List<string> a, string remote, string user, string pass, NutSettings set, StringBuilder r)
        {
            if (a.Count < 3) { Line(r, "ERR INVALID-ARGUMENT"); return; }
            if (!Ups(a[1], set)) { Line(r, "ERR UNKNOWN-UPS"); return; }
            Command c;
            if (!_commands.TryGetValue(a[2], out c) || (c.Power && !set.AllowPower)) { Line(r, "ERR CMD-NOT-SUPPORTED"); return; }
            if (user == null) { Line(r, "ERR USERNAME-REQUIRED"); return; }
            if (pass == null) { Line(r, "ERR PASSWORD-REQUIRED"); return; }
            if (!Authorized(user, pass, set))
            {
                Log("NUT: command " + a[2] + " from " + remote + " refused (wrong username or password)");
                Line(r, "ERR ACCESS-DENIED");
                return;
            }
            bool stale;
            lock (_sync) stale = _stale;
            if (stale) { Line(r, "ERR DATA-STALE"); return; }
            for (int i = 0; i < c.Writes.Length; i++)
                _write(c.Writes[i].Key, c.Writes[i].Value, i == c.Writes.Length - 1
                    ? "NUT: " + a[2] + " (" + c.Desc.ToLowerInvariant() + ") requested by " + user + " from " + remote
                    : null);
            Line(r, "OK");
        }

        private void Get(List<string> a, NutSettings set, StringBuilder r)
        {
            if (a.Count < 3) { Line(r, "ERR INVALID-ARGUMENT"); return; }
            string what = a[1].ToUpperInvariant(), ups = a[2];
            if (!Ups(ups, set)) { Line(r, "ERR UNKNOWN-UPS"); return; }
            lock (_sync)
            {
                switch (what)
                {
                    case "UPSDESC":
                        Line(r, "UPSDESC " + ups + " " + Q(_desc));
                        return;
                    case "NUMLOGINS":
                        Line(r, "NUMLOGINS " + ups + " " + _logins);
                        return;
                    case "VAR":
                    case "TYPE":
                    case "DESC":
                    {
                        if (a.Count < 4) { Line(r, "ERR INVALID-ARGUMENT"); return; }
                        if (_stale) { Line(r, "ERR DATA-STALE"); return; }
                        string val;
                        if (!_vars.TryGetValue(a[3], out val)) { Line(r, "ERR VAR-NOT-SUPPORTED"); return; }
                        if (what == "VAR") Line(r, "VAR " + ups + " " + a[3] + " " + Q(val));
                        else if (what == "DESC") Line(r, "DESC " + ups + " " + a[3] + " " + Q("Description unavailable"));
                        else
                        {
                            double d;
                            bool num = double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out d);
                            Line(r, "TYPE " + ups + " " + a[3] + " " + (num ? "NUMBER" : "STRING:64"));
                        }
                        return;
                    }
                    case "CMDDESC":
                    {
                        Command c;
                        if (a.Count < 4 || !_commands.TryGetValue(a[3], out c) || (c.Power && !set.AllowPower)) { Line(r, "ERR CMD-NOT-SUPPORTED"); return; }
                        Line(r, "CMDDESC " + ups + " " + a[3] + " " + Q(c.Desc));
                        return;
                    }
                    default:
                        Line(r, "ERR INVALID-ARGUMENT");
                        return;
                }
            }
        }

        private void List(List<string> a, NutSettings set, StringBuilder r)
        {
            if (a.Count < 2) { Line(r, "ERR INVALID-ARGUMENT"); return; }
            string what = a[1].ToUpperInvariant();
            if (what == "UPS")
            {
                string desc;
                lock (_sync) desc = _desc;
                Line(r, "BEGIN LIST UPS");
                Line(r, "UPS " + set.UpsName + " " + Q(desc));
                Line(r, "END LIST UPS");
                return;
            }
            if (a.Count < 3) { Line(r, "ERR INVALID-ARGUMENT"); return; }
            string ups = a[2];
            if (!Ups(ups, set)) { Line(r, "ERR UNKNOWN-UPS"); return; }
            switch (what)
            {
                case "VAR":
                    lock (_sync)
                    {
                        if (_stale) { Line(r, "ERR DATA-STALE"); return; }
                        Line(r, "BEGIN LIST VAR " + ups);
                        foreach (var kv in _vars) Line(r, "VAR " + ups + " " + kv.Key + " " + Q(kv.Value));
                        Line(r, "END LIST VAR " + ups);
                    }
                    return;
                case "CMD":
                    Line(r, "BEGIN LIST CMD " + ups);
                    var names = new List<string>(_commands.Keys);
                    names.Sort(StringComparer.Ordinal);
                    foreach (string n in names) if (!_commands[n].Power || set.AllowPower) Line(r, "CMD " + ups + " " + n);
                    Line(r, "END LIST CMD " + ups);
                    return;
                case "RW":
                case "CLIENT":
                    Line(r, "BEGIN LIST " + what + " " + ups);
                    Line(r, "END LIST " + what + " " + ups);
                    return;
                case "ENUM":
                case "RANGE":
                    Line(r, "ERR INVALID-ARGUMENT");
                    return;
                default:
                    Line(r, "ERR INVALID-ARGUMENT");
                    return;
            }
        }

        private static void Line(StringBuilder r, string s) { r.Append(s).Append('\n'); }

        private static string Q(string s)
        {
            return "\"" + (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }

        /// <summary>Splits a NUT command line; double-quoted arguments may contain spaces and \" \\ escapes.</summary>
        public static List<string> Tokenize(string line)
        {
            var t = new List<string>();
            var cur = new StringBuilder();
            bool inQ = false, any = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (inQ)
                {
                    if (c == '\\' && i + 1 < line.Length) cur.Append(line[++i]);
                    else if (c == '"') inQ = false;
                    else cur.Append(c);
                }
                else if (c == '"') { inQ = true; any = true; }
                else if (c == ' ' || c == '\t' || c == '\r')
                {
                    if (any) { t.Add(cur.ToString()); cur.Length = 0; any = false; }
                }
                else { cur.Append(c); any = true; }
            }
            if (any) t.Add(cur.ToString());
            return t;
        }

        private void Log(string s) { if (_log != null) _log(s); }
    }

    /// <summary>Settings dialog for the NUT server / Home Assistant connection.</summary>
    internal sealed class NutForm : Form
    {
        private readonly CheckBox _enabled = new CheckBox();
        private readonly NumericUpDown _port = new NumericUpDown();
        private readonly TextBox _name = new TextBox(), _user = new TextBox(), _pass = new TextBox();
        private readonly CheckBox _power = new CheckBox();
        private readonly Label _status = new Label();
        private readonly Func<int> _clients;

        public NutSettings Result { get; private set; }

        public NutForm(NutSettings s, Func<int> clients, bool running)
        {
            _clients = clients;
            Text = "Home Assistant / NUT server";
            Font = new Font("Segoe UI", 9f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            ClientSize = new Size(620, 470);

            _enabled.Text = "Share this UPS over NUT (Network UPS Tools)";
            _enabled.Font = new Font("Segoe UI Semibold", 9.5f);
            _enabled.SetBounds(16, 14, 500, 24);
            _enabled.Checked = s.Enabled;

            AddRow("TCP port:", _port, 50, 90);
            _port.Minimum = 1; _port.Maximum = 65535; _port.Value = s.Port;
            AddRow("UPS name:", _name, 82, 150);
            _name.Text = s.UpsName;
            AddRow("Username:", _user, 114, 150);
            _user.Text = s.User;
            AddRow("Password:", _pass, 146, 150);
            _pass.Text = s.Password;
            _pass.UseSystemPasswordChar = true;
            var hint = new Label { Text = "Username and password are only needed to run commands (beeper, battery test, ...).\nReading values needs no login." };
            hint.SetBounds(270, 116, 340, 56);
            hint.ForeColor = Color.FromArgb(90, 90, 90);

            _power.Text = "Allow power commands (turn outlet groups on/off, shut down the UPS output)";
            _power.SetBounds(16, 180, 590, 22);
            _power.Checked = s.AllowPower;

            _status.SetBounds(16, 210, 590, 22);
            _status.ForeColor = running ? Color.FromArgb(30, 130, 60) : Color.FromArgb(90, 90, 90);
            _status.Text = running ? "Running. Connected clients: " + clients() : "Off.";

            var ips = new List<string>();
            foreach (System.Net.NetworkInformation.NetworkInterface ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                        ips.Add(ua.Address + " (" + ni.Name + ")");
            }
            var help = new Label();
            help.SetBounds(16, 240, 590, 180);
            help.Text =
                "In Home Assistant: Settings > Devices & services > Add integration > Network UPS Tools (NUT).\n" +
                "  Host: this PC's address - " + (ips.Count > 0 ? string.Join(", ", ips.ToArray()) : "(no network)") + "\n" +
                "     (Home Assistant in WSL/Docker on this PC: use the Windows host address it sees,\n" +
                "      e.g. the default gateway inside WSL, or 127.0.0.1 with WSL mirrored networking)\n" +
                "  Port: the TCP port above.   Username / password: as above (optional).\n\n" +
                "Home Assistant then shows status, battery charge and runtime, load, input/output voltage,\n" +
                "frequency, beeper and test results; commands appear as device actions.\n" +
                "Other NUT clients (upsmon, Synology, TrueNAS, ...) can use the same server.";

            var ok = new Button { Text = "Save", DialogResult = DialogResult.OK };
            ok.SetBounds(420, 430, 90, 28);
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
            cancel.SetBounds(516, 430, 90, 28);
            AcceptButton = ok;
            CancelButton = cancel;
            Controls.AddRange(new Control[] { _enabled, hint, _power, _status, help, ok, cancel });
        }

        private void AddRow(string caption, Control c, int y, int width)
        {
            var l = new Label { Text = caption };
            l.SetBounds(16, y + 3, 90, 20);
            c.SetBounds(110, y, width, 24);
            Controls.Add(l);
            Controls.Add(c);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (DialogResult == DialogResult.OK)
            {
                string name = _name.Text.Trim();
                if (name.Length == 0 || name.IndexOfAny(new[] { ' ', '"', '\\', '@' }) >= 0)
                {
                    MessageBox.Show(this, "The UPS name must be a single word, e.g. eaton.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    e.Cancel = true;
                    return;
                }
                if ((_user.Text.Trim().Length == 0) != (_pass.Text.Length == 0))
                {
                    MessageBox.Show(this, "Enter both a username and a password, or leave both empty.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    e.Cancel = true;
                    return;
                }
                Result = new NutSettings
                {
                    Enabled = _enabled.Checked,
                    Port = (int)_port.Value,
                    UpsName = name,
                    User = _user.Text.Trim(),
                    Password = _pass.Text,
                    AllowPower = _power.Checked,
                };
            }
            base.OnFormClosing(e);
        }
    }
}
