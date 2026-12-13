// The monitoring engine: polls the UPS, detects power events, keeps the voltage history and runs
// Telegram, HomeKit and the NUT server. It has no UI. It runs either inside the Windows service
// (UpsMonitor.exe --service) or, in portable mode, inside the tray app itself.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace UpsMonitor
{
    internal sealed class UpsEvent
    {
        public long Seq;
        public DateTime Time;
        public string Text;
        public string NotifyTitle, NotifyText;   // set for events that deserve a tray balloon
        public ToolTipIcon Icon;

        public string Line { get { return Time.ToString("yyyy-MM-dd HH:mm:ss") + "  " + Text; } }
    }

    internal sealed class PollResult
    {
        public UpsSnapshot Snapshot;
        public List<UpsEvent> Events = new List<UpsEvent>();
        public long Seq;
        public bool NutRunning;
        public int NutClients;
    }

    internal static class AppPaths
    {
        public const string ServiceName = "UpsMonitor";
        public static string PipeName = "UpsMonitor.Service";   // settable for self-tests

        /// <summary>Data folder used by the Windows service (and the tray app talking to it).</summary>
        public static string ServiceDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Eaton UPS Monitor");

        /// <summary>Data folder of the portable (no service) mode: next to the exe.</summary>
        public static string PortableDataDir { get { return AppDomain.CurrentDomain.BaseDirectory; } }
    }

    internal sealed class UpsEngine : IDisposable
    {
        private const int PollMs = 2000;
        private const int MaxEvents = 500;
        private const string BeeperPath = "UPS.PowerSummary.AudibleAlarmControl";

        public readonly string DataDir, LogPath;
        public HistoryStore History { get; private set; }

        private readonly bool _service;
        private readonly VoltageLogger _voltLog;
        private readonly TelegramNotifier _telegram;
        private readonly HomeKit.HomeKitUps _homeKit;
        private NutServer _nut;
        private NutSettings _nutSettings;

        private readonly object _sync = new object();              // engine state: Apply, HomeKit, NUT, Telegram
        private readonly Queue<KeyValuePair<string, long>> _writes = new Queue<KeyValuePair<string, long>>();
        private readonly LinkedList<UpsEvent> _events = new LinkedList<UpsEvent>();
        private long _seq;
        private volatile UpsSnapshot _last;
        private DateTime _outageStart = DateTime.MinValue;
        private DateTime _lastCleanup = DateTime.MinValue;
        // USB reads of this UPS fail now and then for a single poll. Without these, one bad read
        // showed up as "Power failure" / "UPS disconnected" followed by recovery 2 s later.
        private const int AcConfirmPolls = 2;          // mains change must be seen on this many polls in a row
        private const int LostPollsBeforeDisconnect = 3;
        private int _acPending;
        private int _lostPolls;
        private Thread _poller;
        private volatile bool _stop;

        public UpsEngine(string dataDir, bool service)
        {
            _service = service;
            DataDir = dataDir;
            Directory.CreateDirectory(dataDir);
            LogPath = Path.Combine(dataDir, "ups-events.log");
            History = new HistoryStore(Path.Combine(dataDir, "data", "ups-history.db"));
            int imported = History.ImportCsvOnce(Path.Combine(dataDir, "logs"));
            _voltLog = new VoltageLogger(History);
            _telegram = new TelegramNotifier(TelegramSettings.Load(History), AddEvent);
            _homeKit = new HomeKit.HomeKitUps(History, AddEvent, Write);
            _nutSettings = NutSettings.Load(History);
            if (imported > 0) AddEvent("Imported " + imported + " minute(s) of earlier CSV voltage logs into the database");
        }

        public void Start()
        {
            AddEvent(_service ? "Monitor service started" : "Monitor started");
            lock (_sync)
            {
                if (_homeKit.Enabled) _homeKit.Start();
                StartNut();
            }
            _poller = new Thread(PollLoop) { IsBackground = true, Name = "UPS poll" };
            _poller.Start();
        }

        public void Dispose()
        {
            _stop = true;
            if (_poller != null) _poller.Join(6000);
            lock (_sync)
            {
                _telegram.Dispose();
                _homeKit.Dispose();
                if (_nut != null) { _nut.Dispose(); _nut = null; }
                _voltLog.Flush();
            }
            if (_service) AddEvent("Monitor service stopped");
            History.Dispose();
        }

        // ------------------------------------------------------------ public API (any thread)

        public PollResult Poll(long since)
        {
            var r = new PollResult { Snapshot = _last };
            lock (_events)
            {
                foreach (UpsEvent e in _events) if (e.Seq > since) r.Events.Add(e);
                r.Seq = _seq;
            }
            NutServer nut = _nut;
            r.NutRunning = nut != null;
            r.NutClients = nut != null ? nut.ClientCount : 0;
            return r;
        }

        /// <summary>Queues a HID write for the polling thread (which owns the device).</summary>
        public void Write(string path, long value, string description)
        {
            lock (_writes) _writes.Enqueue(new KeyValuePair<string, long>(path, value));
            if (description != null) AddEvent(description);
        }

        public void AddEvent(string text) { AddEvent(text, null, null, ToolTipIcon.None); }

        private void AddEvent(string text, string title, string notify, ToolTipIcon icon)
        {
            var e = new UpsEvent { Time = DateTime.Now, Text = text, NotifyTitle = title, NotifyText = notify, Icon = icon };
            lock (_events)
            {
                e.Seq = ++_seq;
                _events.AddLast(e);
                while (_events.Count > MaxEvents) _events.RemoveFirst();
                try { File.AppendAllText(LogPath, e.Line + Environment.NewLine); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        public HomeKit.IHomeKitControl HomeKit { get { return new LockedHomeKit(this); } }

        public void ReloadTelegram()
        {
            lock (_sync) _telegram.Settings = TelegramSettings.Load(History);
        }

        public void ReloadNut()
        {
            lock (_sync)
            {
                NutSettings n = NutSettings.Load(History);
                bool wasRunning = _nut != null;
                bool restart = n.Enabled != _nutSettings.Enabled || n.Port != _nutSettings.Port || (!wasRunning && n.Enabled);
                _nutSettings = n;
                if (restart) StartNut();
                else if (_nut != null) _nut.Settings = n;
                if (wasRunning && _nut == null) AddEvent("NUT server turned off");
            }
        }

        private void StartNut()
        {
            if (_nut != null) { _nut.Dispose(); _nut = null; }
            if (!_nutSettings.Enabled) return;
            var nut = new NutServer(_nutSettings, AddEvent, Write);
            try
            {
                nut.Start();
                _nut = nut;
                if (_last != null) _nut.Update(_last);
                AddEvent("NUT server for Home Assistant listening on TCP port " + _nutSettings.Port + " (UPS name '" + _nutSettings.UpsName + "')");
            }
            catch (System.Net.Sockets.SocketException ex)
            {
                nut.Dispose();
                AddEvent("NUT server could not start on TCP port " + _nutSettings.Port + ": " + ex.Message);
            }
        }

        // ------------------------------------------------------------ polling

        private void PollLoop()
        {
            UpsDevice dev = null;
            while (!_stop)
            {
                UpsSnapshot snap;
                try
                {
                    if (dev == null) dev = UpsDevice.OpenFirst();
                    if (dev == null) snap = new UpsSnapshot();
                    else
                    {
                        ProcessWrites(dev);
                        Dictionary<string, UpsReading> values = dev.ReadAll();
                        UpsReading probe;
                        if (values.TryGetValue("UPS.PowerSummary.RemainingCapacity", out probe) && probe.Ok)
                            snap = UpsSnapshot.From(dev, values);
                        else
                        {
                            dev.Dispose();
                            dev = null;
                            snap = new UpsSnapshot();
                        }
                    }
                }
                catch (Exception)
                {
                    if (dev != null) { dev.Dispose(); dev = null; }
                    snap = new UpsSnapshot();
                }

                Feed(snap);

                for (int i = 0; i < PollMs / 100 && !_stop; i++) Thread.Sleep(100);
            }
            if (dev != null) dev.Dispose();
        }

        private void Feed(UpsSnapshot snap)
        {
            // Ride out a short loss of communication: keep the last reading until
            // several polls in a row have failed.
            UpsSnapshot last = _last;
            if (snap.Connected) _lostPolls = 0;
            else if (last != null && last.Connected && ++_lostPolls < LostPollsBeforeDisconnect) return;

            try { lock (_sync) Apply(snap); }
            catch (Exception ex) { AddEvent("Internal error: " + ex.Message); }
        }

        private void ProcessWrites(UpsDevice dev)
        {
            while (true)
            {
                KeyValuePair<string, long> w;
                lock (_writes)
                {
                    if (_writes.Count == 0) return;
                    w = _writes.Dequeue();
                }
                try { dev.WriteRaw(w.Key, w.Value); }
                catch (Exception ex) { AddEvent("Could not write " + w.Key + ": " + ex.Message); }
            }
        }

        private void Apply(UpsSnapshot s)
        {
            UpsSnapshot prev = _last;
            // A single failed read of the beeper report shouldn't flicker the control.
            if (s.Connected && s.Beeper <= 0 && prev != null && prev.Connected) s.Beeper = prev.Beeper;
            if (s.Connected && prev != null && prev.Connected)
            {
                // An unreadable status report is "unknown", not "everything off".
                if (!s.StatusOk) s.KeepStatusFrom(prev);
                if (!s.InputStatusOk) s.InputOutOfRange = prev.InputOutOfRange;
                // Mains lost or back must hold for AcConfirmPolls polls before it counts.
                if (s.AcPresent != prev.AcPresent && ++_acPending < AcConfirmPolls)
                {
                    s.AcPresent = prev.AcPresent;
                    s.Charging = prev.Charging;
                    s.Discharging = prev.Discharging;
                }
                else _acPending = 0;
            }
            else _acPending = 0;
            s.Time = DateTime.Now;
            DetectEvents(prev, s);
            _last = s;
            _voltLog.Add(s);
            _homeKit.Update(s);
            if (_nut != null) _nut.Update(s);

            // Voltage history cleanup: at start and then hourly.
            if ((DateTime.Now - _lastCleanup).TotalHours >= 1)
            {
                _lastCleanup = DateTime.Now;
                try
                {
                    int n = History.Cleanup(History.RetentionDays);
                    if (n > 0) AddEvent(string.Format("History cleanup: removed {0} minute(s) older than {1} days", n, History.RetentionDays));
                }
                catch (InvalidOperationException ex) { AddEvent("History cleanup failed: " + ex.Message); }
            }
        }

        private void DetectEvents(UpsSnapshot prev, UpsSnapshot cur)
        {
            if (prev == null)
            {
                if (cur.Connected)
                {
                    AddEvent(string.Format("Connected to {0} {1} (S/N {2})", cur.Manufacturer, cur.Model, cur.Serial));
                    if (!cur.AcPresent)
                    {
                        _outageStart = DateTime.Now;
                        Notify(AlertKind.PowerFailure, "On battery", string.Format("The UPS is running on battery: {0}, about {1} left.",
                            Fmt.Num(cur.Charge, "0", "%"), Fmt.Runtime(cur.RuntimeSec)), ToolTipIcon.Warning);
                    }
                }
                else AddEvent("No UPS found - waiting");
                return;
            }

            if (prev.Connected != cur.Connected)
            {
                if (cur.Connected) { AddEvent("UPS connected"); return; }
                Notify(AlertKind.Other, "UPS disconnected", "Lost USB communication with the UPS.", ToolTipIcon.Warning);
                return;
            }
            if (!cur.Connected) return;

            if (prev.AcPresent && !cur.AcPresent)
            {
                _outageStart = DateTime.Now;
                Notify(AlertKind.PowerFailure, "Power failure", string.Format("Running on battery: {0}, about {1} left. Input {2}.",
                    Fmt.Num(cur.Charge, "0", "%"), Fmt.Runtime(cur.RuntimeSec), Fmt.Num(cur.InV, "0", " V")), ToolTipIcon.Warning);
            }
            if (!prev.AcPresent && cur.AcPresent)
            {
                string lasted = _outageStart == DateTime.MinValue ? "" : " after " + Fmt.Duration(DateTime.Now - _outageStart);
                _outageStart = DateTime.MinValue;
                Notify(AlertKind.PowerRestored, "Power restored", string.Format("Mains power is back{0}. Battery {1}.",
                    lasted, Fmt.Num(cur.Charge, "0", "%")), ToolTipIcon.Info);
            }

            bool prevLow = prev.LowBattery || prev.ShutdownImminent, curLow = cur.LowBattery || cur.ShutdownImminent;
            if (!prevLow && curLow)
                Notify(AlertKind.LowBattery, "Battery LOW", string.Format("The UPS battery is almost empty: {0}, about {1} left.",
                    Fmt.Num(cur.Charge, "0", "%"), Fmt.Runtime(cur.RuntimeSec)), ToolTipIcon.Error);

            if (!prev.Overload && cur.Overload) Notify(AlertKind.Other, "Overload", "UPS output is overloaded.", ToolTipIcon.Error);
            if (prev.Overload && !cur.Overload) AddEvent("Overload cleared");
            if (!prev.NeedReplacement && cur.NeedReplacement)
                Notify(AlertKind.Other, "Replace battery", "The UPS reports its battery needs replacement.", ToolTipIcon.Warning);
            if (!prev.InternalFailure && cur.InternalFailure)
                Notify(AlertKind.Other, "UPS fault", "The UPS reports an internal failure.", ToolTipIcon.Error);
            if (!prev.OverTemperature && cur.OverTemperature)
                Notify(AlertKind.Other, "Over temperature", "The UPS reports over-temperature.", ToolTipIcon.Warning);
            if (prev.Beeper != cur.Beeper && prev.Beeper > 0 && cur.Beeper > 0)
                AddEvent("UPS beeper is now " + Fmt.Beeper(cur.Beeper));
            int prevTest = (int)UpsSnapshot.NumOr(prev.All, "UPS.BatterySystem.Battery.Test", -1);
            int curTest = (int)UpsSnapshot.NumOr(cur.All, "UPS.BatterySystem.Battery.Test", -1);
            if (prevTest != curTest && curTest > 0 && prevTest > 0)
            {
                if (curTest == 2 || curTest == 3)
                    Notify(AlertKind.Other, "Battery test: " + ControlsPanel.TestResultName(curTest), "The UPS battery self-test did not pass.", ToolTipIcon.Warning);
                else
                    AddEvent("Battery test: " + ControlsPanel.TestResultName(curTest));
            }
            if (!prev.InputOutOfRange && cur.InputOutOfRange)
                AddEvent("Input voltage out of range: " + Fmt.Num(cur.InV, "0", " V"));
        }

        private void Notify(AlertKind kind, string title, string text, ToolTipIcon icon)
        {
            AddEvent(title + " - " + text, title, text, icon);
            string emoji = kind == AlertKind.PowerFailure ? "⚡" : kind == AlertKind.PowerRestored ? "✅"
                         : icon == ToolTipIcon.Error ? "🔴" : "⚠️";
            _telegram.Alert(kind, string.Format("{0} {1} - {2}\n{3}\n{4:yyyy-MM-dd HH:mm:ss}",
                emoji, title, Environment.MachineName, text, DateTime.Now));
        }

        /// <summary>HomeKit settings/status for the dialogs, serialized with the polling thread.</summary>
        private sealed class LockedHomeKit : HomeKit.IHomeKitControl
        {
            private readonly UpsEngine _e;
            public LockedHomeKit(UpsEngine e) { _e = e; }
            public bool Enabled { get { lock (_e._sync) return _e._homeKit.Enabled; } set { lock (_e._sync) _e._homeKit.Enabled = value; } }
            public bool AllowOutlets { get { lock (_e._sync) return _e._homeKit.AllowOutlets; } set { lock (_e._sync) _e._homeKit.AllowOutlets = value; } }
            public bool Running { get { lock (_e._sync) return _e._homeKit.Running; } }
            public string SetupCode { get { lock (_e._sync) return _e._homeKit.SetupCode; } }
            public string SetupUri { get { lock (_e._sync) return _e._homeKit.SetupUri; } }
            public int Port { get { lock (_e._sync) return _e._homeKit.Port; } }
            public int PairingCount { get { lock (_e._sync) return _e._homeKit.PairingCount; } }
            public int ConnectedCount { get { lock (_e._sync) return _e._homeKit.ConnectedCount; } }
            public string Error { get { lock (_e._sync) return _e._homeKit.Error; } }
            public void ResetPairing() { lock (_e._sync) _e._homeKit.ResetPairing(); }
        }
    }

    /// <summary>Formatting helpers shared by the engine and the UI.</summary>
    internal static class Fmt
    {
        public static string Num(double v, string format, string unit)
        {
            return double.IsNaN(v) ? "-" : v.ToString(format, CultureInfo.CurrentCulture) + unit;
        }

        public static string Runtime(double seconds)
        {
            if (double.IsNaN(seconds) || seconds < 0) return "-";
            var t = TimeSpan.FromSeconds(seconds);
            return t.TotalHours >= 1
                ? string.Format("{0}h {1:00}m", (int)t.TotalHours, t.Minutes)
                : string.Format("{0}m {1:00}s", t.Minutes, t.Seconds);
        }

        public static string Duration(TimeSpan t)
        {
            if (t.TotalHours >= 1) return string.Format("{0}h {1:00}m", (int)t.TotalHours, t.Minutes);
            if (t.TotalMinutes >= 1) return string.Format("{0}m {1:00}s", t.Minutes, t.Seconds);
            return string.Format("{0}s", Math.Max(1, (int)t.TotalSeconds));
        }

        public static string Beeper(int mode)
        {
            switch (mode)
            {
                case 1: return "disabled";
                case 2: return "enabled";
                case 3: return "muted";
                default: return "unknown";
            }
        }
    }
}
