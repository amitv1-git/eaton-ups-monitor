// UpsMonitor.exe - Windows tray + dashboard for an Eaton (HID) UPS.
// Polls the UPS every 2 s on a background thread, shows a dashboard, keeps a
// tray icon with live battery level, pops notifications on power events and
// writes them to ups-events.log next to the exe.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace UpsMonitor
{
    internal static class MonitorProgram
    {
        [STAThread]
        private static void Main(string[] args)
        {
            bool createdNew;
            using (var mutex = new Mutex(true, "UpsMonitor.SingleInstance", out createdNew))
            {
                if (!createdNew) return;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                bool startHidden = Array.IndexOf(args, "--tray") >= 0;
                Application.Run(new MainForm(startHidden));
            }
        }
    }

    /// <summary>Snapshot of the values the dashboard cares about.</summary>
    internal sealed class UpsSnapshot
    {
        public bool Connected;
        public string Model, Serial, Manufacturer;
        public Dictionary<string, UpsReading> All;

        public double Charge = double.NaN, RuntimeSec = double.NaN, Load = double.NaN;
        public double InV = double.NaN, InHz = double.NaN;
        public double OutV = double.NaN, OutHz = double.NaN, OutA = double.NaN, OutW = double.NaN, OutVA = double.NaN;
        public double BattV = double.NaN, TempC = double.NaN;
        public int Beeper = -1;   // HID AudibleAlarmControl: 1 disabled, 2 enabled, 3 muted
        public bool AcPresent, Charging, Discharging, LowBattery, ShutdownImminent, Overload,
                    NeedReplacement, InternalFailure, OverTemperature, InputOutOfRange;

        public string StatusText
        {
            get
            {
                if (!Connected) return "UPS not connected";
                if (InternalFailure) return "UPS fault";
                if (!AcPresent || Discharging)
                    return (LowBattery || ShutdownImminent) ? "On battery - LOW" : "On battery";
                if (Overload) return "Overload";
                if (NeedReplacement) return "Replace battery";
                if (Charging) return "Online - charging";
                return "Online";
            }
        }

        public Color StatusColor
        {
            get
            {
                if (!Connected) return Color.FromArgb(120, 120, 120);
                if (InternalFailure || LowBattery || ShutdownImminent || Overload) return Color.FromArgb(200, 40, 40);
                if (!AcPresent || Discharging || NeedReplacement) return Color.FromArgb(220, 130, 0);
                return Color.FromArgb(30, 150, 70);
            }
        }

        public static UpsSnapshot From(UpsDevice dev, Dictionary<string, UpsReading> v)
        {
            var s = new UpsSnapshot();
            s.Connected = true;
            s.All = v;
            s.Manufacturer = dev.Manufacturer;
            s.Model = dev.Product;
            s.Serial = dev.SerialNumber;

            s.Charge = Num(v, "UPS.PowerSummary.RemainingCapacity");
            s.RuntimeSec = Num(v, "UPS.PowerSummary.RunTimeToEmpty");
            s.Load = Num(v, "UPS.PowerSummary.PercentLoad");
            s.InV = Num(v, "UPS.PowerConverter.Input[1].Voltage");
            s.InHz = Num(v, "UPS.PowerConverter.Input[1].Frequency");
            s.OutV = Num(v, "UPS.PowerConverter.Output.Voltage");
            s.OutHz = Num(v, "UPS.PowerConverter.Output.Frequency");
            s.OutA = Num(v, "UPS.PowerConverter.Output.Current");
            s.OutW = Num(v, "UPS.PowerConverter.Output.ActivePower");
            s.OutVA = Num(v, "UPS.PowerConverter.Output.ApparentPower");
            s.BattV = Num(v, "UPS.PowerSummary.Voltage");
            double k = Num(v, "UPS.PowerSummary.Temperature");
            s.TempC = double.IsNaN(k) ? k : k - 273.15;
            double beep = Num(v, "UPS.PowerSummary.AudibleAlarmControl");
            s.Beeper = double.IsNaN(beep) ? -1 : (int)beep;

            const string ps = "UPS.PowerSummary.PresentStatus.";
            s.AcPresent = Flag(v, ps + "ACPresent");
            s.Charging = Flag(v, ps + "Charging");
            s.Discharging = Flag(v, ps + "Discharging");
            s.LowBattery = Flag(v, ps + "BelowRemainingCapacityLimit");
            s.ShutdownImminent = Flag(v, ps + "ShutdownImminent");
            s.Overload = Flag(v, ps + "Overload");
            s.NeedReplacement = Flag(v, ps + "NeedReplacement");
            s.InternalFailure = Flag(v, ps + "InternalFailure");
            s.OverTemperature = Flag(v, ps + "OverTemperature");
            s.InputOutOfRange = Flag(v, "UPS.PowerConverter.Input[1].PresentStatus.VoltageOutOfRange");
            return s;
        }

        private static double Num(Dictionary<string, UpsReading> v, string key)
        {
            return NumOr(v, key, double.NaN);
        }

        public static double NumOr(Dictionary<string, UpsReading> v, string key, double fallback)
        {
            UpsReading r;
            return v != null && v.TryGetValue(key, out r) && r.Ok ? r.Value : fallback;
        }

        private static bool Flag(Dictionary<string, UpsReading> v, string key)
        {
            UpsReading r;
            return v.TryGetValue(key, out r) && r.Ok && r.Raw != 0;
        }
    }

    /// <summary>One dashboard tile: caption, big value, small detail line.</summary>
    internal sealed class Tile : Panel
    {
        private readonly Label _caption = new Label();
        private readonly Label _value = new Label();
        private readonly Label _detail = new Label();
        private double _bar = double.NaN;
        private Color _barColor = Color.FromArgb(30, 150, 70);

        public Tile(string caption)
        {
            Dock = DockStyle.Fill;
            Margin = new Padding(6);
            Padding = new Padding(12, 8, 12, 8);
            BackColor = Color.White;
            DoubleBuffered = true;

            _caption.Text = caption.ToUpperInvariant();
            _caption.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            _caption.ForeColor = Color.FromArgb(110, 110, 110);
            _caption.Dock = DockStyle.Top;
            _caption.Height = 20;

            _value.Font = new Font("Segoe UI Semibold", 20f);
            _value.ForeColor = Color.FromArgb(30, 30, 30);
            _value.Dock = DockStyle.Top;
            _value.Height = 42;
            _value.Text = "-";

            _detail.Font = new Font("Segoe UI", 9f);
            _detail.ForeColor = Color.FromArgb(90, 90, 90);
            _detail.Dock = DockStyle.Top;
            _detail.Height = 20;

            Controls.Add(_detail);
            Controls.Add(_value);
            Controls.Add(_caption);
        }

        public void Set(string value, string detail)
        {
            _value.Text = value;
            _detail.Text = detail;
        }

        /// <summary>Optional 0-100 bar drawn along the bottom edge.</summary>
        public void SetBar(double percent, Color color)
        {
            _bar = percent;
            _barColor = color;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var pen = new Pen(Color.FromArgb(225, 225, 225)))
                e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
            if (!double.IsNaN(_bar))
            {
                int h = 6, y = Height - h - 8, x = 12, w = Width - 24;
                using (var bg = new SolidBrush(Color.FromArgb(235, 235, 235)))
                    e.Graphics.FillRectangle(bg, x, y, w, h);
                using (var fg = new SolidBrush(_barColor))
                    e.Graphics.FillRectangle(fg, x, y, (int)(w * Math.Max(0, Math.Min(100, _bar)) / 100.0), h);
            }
        }
    }

    internal sealed class MainForm : Form
    {
        private const int PollMs = 2000;

        private readonly Panel _header = new Panel();
        private readonly Label _status = new Label();
        private readonly Label _identity = new Label();
        private readonly Tile _tBattery = new Tile("Battery");
        private readonly Tile _tRuntime = new Tile("Runtime");
        private readonly Tile _tLoad = new Tile("Load");
        private readonly Tile _tInput = new Tile("Input");
        private readonly Tile _tOutput = new Tile("Output");
        private readonly Tile _tMisc = new Tile("Battery voltage / temp");
        private readonly ListBox _events = new ListBox();
        private readonly ListView _allValues = new ListView();
        private readonly NotifyIcon _tray = new NotifyIcon();
        private readonly ToolStripMenuItem _autoStart = new ToolStripMenuItem("Start with Windows");
        private readonly ToolStripMenuItem _beeperMenu = new ToolStripMenuItem("UPS beeper");
        private readonly ToolStripMenuItem _beepMute = new ToolStripMenuItem("Mute current alarm");
        private readonly ToolStripMenuItem _beepOn = new ToolStripMenuItem("Enabled");
        private readonly ToolStripMenuItem _beepOff = new ToolStripMenuItem("Disabled (always silent)");
        private readonly Button _muteButton = new Button();
        private const string BeeperPath = "UPS.PowerSummary.AudibleAlarmControl";

        // Writes requested from the UI; executed on the polling thread, which owns the device.
        private readonly Queue<KeyValuePair<string, long>> _writes = new Queue<KeyValuePair<string, long>>();

        private readonly bool _startHidden;
        private bool _exiting;
        private Thread _poller;
        private volatile bool _stop;
        private UpsSnapshot _last;
        private IntPtr _trayIconHandle = IntPtr.Zero;
        private string _trayIconKey;
        private readonly string _logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ups-events.log");
        private readonly HistoryStore _history;
        private readonly VoltageLogger _voltLog;
        private VoltagePanel _voltPanel;
        private ControlsPanel _controls;
        private readonly TelegramNotifier _telegram;
        private readonly Button _telegramButton = new Button();
        private readonly Button _homeKitButton = new Button();
        private readonly HomeKit.HomeKitUps _homeKit;
        private DateTime _outageStart = DateTime.MinValue;

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr handle);

        public MainForm(bool startHidden)
        {
            _startHidden = startHidden;
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            _history = new HistoryStore(Path.Combine(baseDir, "data", "ups-history.db"));
            int imported = _history.ImportCsvOnce(Path.Combine(baseDir, "logs"));
            _voltLog = new VoltageLogger(_history);
            _telegram = new TelegramNotifier(TelegramSettings.Load(_history), LogFromWorker);
            // HomeKit writes arrive on network threads; hand them to the UI thread's write queue.
            _homeKit = new HomeKit.HomeKitUps(_history, LogFromWorker, delegate(string path, long value, string description)
            {
                try { BeginInvoke(new WriteRequest(RequestWrite), path, value, description); }
                catch (InvalidOperationException) { }
            });
            Text = "UPS Monitor";
            Font = new Font("Segoe UI", 9f);
            BackColor = Color.FromArgb(244, 245, 247);
            ClientSize = new Size(960, 760);
            MinimumSize = new Size(900, 620);
            StartPosition = FormStartPosition.CenterScreen;

            BuildLayout();
            BuildTray();
            Icon = MakeIcon(Color.Gray, 0, out _trayIconHandle);
            _tray.Icon = Icon;
            if (imported > 0) AddEvent("Imported " + imported + " minute(s) of earlier CSV voltage logs into the database");
        }

        // ------------------------------------------------------------ layout

        private void BuildLayout()
        {
            _header.Dock = DockStyle.Top;
            _header.Height = 78;
            _header.Padding = new Padding(16, 10, 16, 8);
            _header.BackColor = Color.Gray;

            _status.Dock = DockStyle.Top;
            _status.Height = 36;
            _status.Font = new Font("Segoe UI Semibold", 18f);
            _status.ForeColor = Color.White;
            _status.Text = "Connecting...";

            _identity.Dock = DockStyle.Top;
            _identity.Height = 22;
            _identity.ForeColor = Color.FromArgb(235, 255, 255, 255);
            _identity.Font = new Font("Segoe UI", 9.5f);

            _muteButton.Text = "Mute beeper";
            _muteButton.Dock = DockStyle.Right;
            _muteButton.Width = 160;
            _muteButton.Margin = new Padding(0, 8, 0, 8);
            _muteButton.FlatStyle = FlatStyle.Flat;
            _muteButton.FlatAppearance.BorderColor = Color.White;
            _muteButton.ForeColor = Color.White;
            _muteButton.Font = new Font("Segoe UI Semibold", 9.5f);
            _muteButton.Cursor = Cursors.Hand;
            // Toggle: enabled -> muted, muted/disabled -> enabled.
            _muteButton.Click += delegate
            {
                int current = _last != null ? _last.Beeper : -1;
                SetBeeper(current == 2 ? 3 : 2);
            };

            _telegramButton.Text = "Telegram...";
            _telegramButton.Dock = DockStyle.Right;
            _telegramButton.Width = 110;
            _telegramButton.FlatStyle = FlatStyle.Flat;
            _telegramButton.FlatAppearance.BorderColor = Color.White;
            _telegramButton.ForeColor = Color.White;
            _telegramButton.Font = new Font("Segoe UI Semibold", 9.5f);
            _telegramButton.Cursor = Cursors.Hand;
            _telegramButton.Click += delegate { ShowTelegramSettings(); };
            var gap = new Panel { Dock = DockStyle.Right, Width = 8 };

            _homeKitButton.Text = "HomeKit...";
            _homeKitButton.Dock = DockStyle.Right;
            _homeKitButton.Width = 100;
            _homeKitButton.FlatStyle = FlatStyle.Flat;
            _homeKitButton.FlatAppearance.BorderColor = Color.White;
            _homeKitButton.ForeColor = Color.White;
            _homeKitButton.Font = new Font("Segoe UI Semibold", 9.5f);
            _homeKitButton.Cursor = Cursors.Hand;
            _homeKitButton.Click += delegate { ShowHomeKitSettings(); };
            var gap2 = new Panel { Dock = DockStyle.Right, Width = 8 };

            _header.Controls.Add(_identity);
            _header.Controls.Add(_status);
            _header.Controls.Add(_muteButton);
            _header.Controls.Add(gap);
            _header.Controls.Add(_telegramButton);
            _header.Controls.Add(gap2);
            _header.Controls.Add(_homeKitButton);

            var grid = new TableLayoutPanel();
            grid.Dock = DockStyle.Top;
            grid.Height = 250;
            grid.Padding = new Padding(10, 8, 10, 0);
            grid.ColumnCount = 3;
            grid.RowCount = 2;
            for (int i = 0; i < 3; i++) grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
            for (int i = 0; i < 2; i++) grid.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
            grid.Controls.Add(_tBattery, 0, 0);
            grid.Controls.Add(_tRuntime, 1, 0);
            grid.Controls.Add(_tLoad, 2, 0);
            grid.Controls.Add(_tInput, 0, 1);
            grid.Controls.Add(_tOutput, 1, 1);
            grid.Controls.Add(_tMisc, 2, 1);

            var tabs = new TabControl();
            tabs.Dock = DockStyle.Fill;
            var tabEvents = new TabPage("Events");
            var tabAll = new TabPage("All values");

            _events.Dock = DockStyle.Fill;
            _events.BorderStyle = BorderStyle.None;
            _events.IntegralHeight = false;
            _events.Font = new Font("Consolas", 9.5f);
            tabEvents.Controls.Add(_events);

            _allValues.Dock = DockStyle.Fill;
            _allValues.View = View.Details;
            _allValues.FullRowSelect = true;
            _allValues.BorderStyle = BorderStyle.None;
            _allValues.Columns.Add("Path", 440);
            _allValues.Columns.Add("Value", 200);
            tabAll.Controls.Add(_allValues);

            var tabVolt = new TabPage("Input voltage");
            _voltPanel = new VoltagePanel(_voltLog, AddEvent);
            tabVolt.Controls.Add(_voltPanel);

            var tabControls = new TabPage("Controls");
            _controls = new ControlsPanel(RequestWrite);
            tabControls.Controls.Add(_controls);

            tabs.TabPages.Add(tabEvents);
            tabs.TabPages.Add(tabVolt);
            tabs.TabPages.Add(tabControls);
            tabs.TabPages.Add(tabAll);

            var bottom = new Panel();
            bottom.Dock = DockStyle.Fill;
            bottom.Padding = new Padding(16, 8, 16, 16);
            bottom.Controls.Add(tabs);

            Controls.Add(bottom);
            Controls.Add(grid);
            Controls.Add(_header);
        }

        private void BuildTray()
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("Open", null, delegate { ShowWindow(); });
            _autoStart.Checked = IsAutoStart();
            _autoStart.Click += delegate { SetAutoStart(!_autoStart.Checked); _autoStart.Checked = IsAutoStart(); };
            menu.Items.Add(_autoStart);
            _beepMute.Click += delegate { SetBeeper(3); };
            _beepOn.Click += delegate { SetBeeper(2); };
            _beepOff.Click += delegate { SetBeeper(1); };
            _beeperMenu.DropDownItems.Add(_beepMute);
            _beeperMenu.DropDownItems.Add(new ToolStripSeparator());
            _beeperMenu.DropDownItems.Add(_beepOn);
            _beeperMenu.DropDownItems.Add(_beepOff);
            menu.Items.Add(_beeperMenu);
            menu.Items.Add("Telegram alerts...", null, delegate { ShowWindow(); ShowTelegramSettings(); });
            menu.Items.Add("Apple Home (HomeKit)...", null, delegate { ShowWindow(); ShowHomeKitSettings(); });
            menu.Items.Add("Open event log", null, delegate
            {
                if (File.Exists(_logPath)) System.Diagnostics.Process.Start(_logPath);
            });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, delegate { _exiting = true; Close(); });

            _tray.ContextMenuStrip = menu;
            _tray.Text = "UPS Monitor";
            _tray.Visible = true;
            _tray.DoubleClick += delegate { ShowWindow(); };
        }

        private void ShowWindow()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        protected override void SetVisibleCore(bool value)
        {
            // Start straight in the tray when launched with --tray (e.g. at Windows sign-in).
            if (_startHidden && !IsHandleCreated)
            {
                CreateHandle();
                value = false;
            }
            base.SetVisibleCore(value);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (_poller == null)
            {
                AddEvent("Monitor started");
                if (_homeKit.Enabled) _homeKit.Start();
                _poller = new Thread(PollLoop);
                _poller.IsBackground = true;
                _poller.Start();
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // The X button hides to the tray; "Exit" in the tray menu really quits.
            if (!_exiting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            _stop = true;
            _telegram.Dispose();
            _homeKit.Dispose();
            _voltLog.Flush();
            _history.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            base.OnFormClosing(e);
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
                    if (dev == null)
                    {
                        snap = new UpsSnapshot();
                    }
                    else
                    {
                        ProcessWrites(dev);
                        Dictionary<string, UpsReading> values = dev.ReadAll();
                        UpsReading probe;
                        bool alive = values.TryGetValue("UPS.PowerSummary.RemainingCapacity", out probe) && probe.Ok;
                        if (alive)
                        {
                            snap = UpsSnapshot.From(dev, values);
                        }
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

                try
                {
                    if (IsHandleCreated && !IsDisposed)
                        BeginInvoke(new Action<UpsSnapshot>(Apply), snap);
                }
                catch (InvalidOperationException) { }

                for (int i = 0; i < PollMs / 100 && !_stop; i++) Thread.Sleep(100);
            }
            if (dev != null) dev.Dispose();
        }

        private void SetBeeper(int mode)
        {
            RequestWrite(BeeperPath, mode, "Beeper set to " + BeeperName(mode) + " (requested)");
        }

        private void RequestWrite(string path, long value, string description)
        {
            lock (_writes) _writes.Enqueue(new KeyValuePair<string, long>(path, value));
            AddEvent(description);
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
                string result;
                try
                {
                    dev.WriteRaw(w.Key, w.Value);
                    result = null;
                }
                catch (Exception ex)
                {
                    result = ex.Message;
                }
                if (result != null)
                {
                    string msg = "Could not write " + w.Key + ": " + result;
                    try { BeginInvoke(new Action<string>(AddEvent), msg); }
                    catch (InvalidOperationException) { }
                }
            }
        }

        private static string BeeperName(int mode)
        {
            switch (mode)
            {
                case 1: return "disabled";
                case 2: return "enabled";
                case 3: return "muted";
                default: return "unknown";
            }
        }

        // ------------------------------------------------------------ display

        private void Apply(UpsSnapshot s)
        {
            // A single failed read of the beeper report shouldn't flicker the control.
            if (s.Connected && s.Beeper <= 0 && _last != null && _last.Connected) s.Beeper = _last.Beeper;

            DetectEvents(_last, s);
            _last = s;

            _header.BackColor = s.StatusColor;
            _status.Text = s.StatusText;
            _identity.Text = s.Connected
                ? string.Format("{0} {1}   ·   S/N {2}   ·   beeper {3}   ·   updated {4:HH:mm:ss}",
                    s.Manufacturer, s.Model, s.Serial, BeeperName(s.Beeper), DateTime.Now)
                : "Waiting for an Eaton UPS on USB...";

            _beeperMenu.Enabled = s.Connected && s.Beeper > 0;
            _muteButton.Visible = s.Connected && s.Beeper > 0;
            _muteButton.Text = s.Beeper == 2 ? "🔇  Mute beeper" : (s.Beeper == 3 ? "🔊  Unmute beeper" : "🔊  Enable beeper");
            _beepMute.Checked = s.Beeper == 3;
            _beepOn.Checked = s.Beeper == 2;
            _beepOff.Checked = s.Beeper == 1;

            Color barColor = s.Charge < 30 ? Color.FromArgb(200, 40, 40)
                           : s.Charge < 60 ? Color.FromArgb(220, 130, 0) : Color.FromArgb(30, 150, 70);
            _tBattery.Set(Fmt(s.Charge, "0", "%"), s.Charging ? "Charging" : (s.Discharging ? "Discharging" : (s.Connected ? "Idle / full" : "")));
            _tBattery.SetBar(s.Charge, barColor);

            _tRuntime.Set(FormatRuntime(s.RuntimeSec), s.Connected ? "Estimated at current load" : "");

            Color loadColor = s.Load > 80 ? Color.FromArgb(200, 40, 40)
                            : s.Load > 60 ? Color.FromArgb(220, 130, 0) : Color.FromArgb(40, 110, 200);
            _tLoad.Set(Fmt(s.Load, "0", "%"), Fmt(s.OutW, "0", " W") + "   " + Fmt(s.OutVA, "0", " VA"));
            _tLoad.SetBar(s.Load, loadColor);

            _tInput.Set(Fmt(s.InV, "0", " V"), Fmt(s.InHz, "0.0", " Hz") + (s.InputOutOfRange ? "   OUT OF RANGE" : ""));
            _tOutput.Set(Fmt(s.OutV, "0", " V"), Fmt(s.OutHz, "0.0", " Hz") + "   " + Fmt(s.OutA, "0.0", " A"));
            _tMisc.Set(Fmt(s.BattV, "0.0", " V"), Fmt(s.TempC, "0.0", " °C") + (s.OverTemperature ? "   OVER TEMP" : ""));

            _voltLog.Add(s);
            _voltPanel.UpdateFrom(s);
            _controls.UpdateFrom(s);
            _homeKit.Update(s);
            UpdateAllValues(s);
            UpdateTray(s);
        }

        private void UpdateAllValues(UpsSnapshot s)
        {
            if (s.All == null) return;
            var keys = new List<string>(s.All.Keys);
            keys.Sort(StringComparer.Ordinal);
            _allValues.BeginUpdate();
            if (_allValues.Items.Count != keys.Count)
            {
                _allValues.Items.Clear();
                foreach (string k in keys)
                {
                    var item = new ListViewItem(k);
                    item.Name = k;
                    item.SubItems.Add(s.All[k].ToString());
                    _allValues.Items.Add(item);
                }
            }
            else
            {
                foreach (string k in keys)
                {
                    ListViewItem[] found = _allValues.Items.Find(k, false);
                    if (found.Length > 0) found[0].SubItems[1].Text = s.All[k].ToString();
                }
            }
            _allValues.EndUpdate();
        }

        private void UpdateTray(UpsSnapshot s)
        {
            string tip = s.Connected
                ? string.Format("UPS: {0}\n{1} battery, {2}, load {3}", s.StatusText, Fmt(s.Charge, "0", "%"),
                    FormatRuntime(s.RuntimeSec), Fmt(s.Load, "0", "%"))
                : "UPS not connected";
            _tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;   // NotifyIcon limit

            int level = double.IsNaN(s.Charge) ? 0 : (int)Math.Round(s.Charge);
            string key = s.StatusColor.ToArgb() + "/" + level;
            if (key == _trayIconKey) return;
            _trayIconKey = key;

            IntPtr newHandle;
            Icon icon = MakeIcon(s.StatusColor, level, out newHandle);
            _tray.Icon = icon;
            Icon = icon;
            if (_trayIconHandle != IntPtr.Zero) DestroyIcon(_trayIconHandle);
            _trayIconHandle = newHandle;
        }

        /// <summary>Draws a small battery glyph filled to the charge level in the status color.</summary>
        private static Icon MakeIcon(Color color, int level, out IntPtr handle)
        {
            using (var bmp = new Bitmap(32, 32))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var outline = new Pen(Color.FromArgb(40, 40, 40), 2.5f))
                using (var fill = new SolidBrush(color))
                using (var cap = new SolidBrush(Color.FromArgb(40, 40, 40)))
                {
                    var body = new Rectangle(6, 5, 20, 25);
                    g.FillRectangle(cap, 12, 1, 8, 4);
                    int inner = (int)(21 * Math.Max(0, Math.Min(100, level)) / 100.0);
                    if (level > 0 && inner < 3) inner = 3;
                    g.FillRectangle(fill, 8, 7 + (21 - inner), 16, inner);
                    g.DrawRectangle(outline, body);
                }
                handle = bmp.GetHicon();
                return Icon.FromHandle(handle);
            }
        }

        // ------------------------------------------------------------ events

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
                            Fmt(cur.Charge, "0", "%"), FormatRuntime(cur.RuntimeSec)), ToolTipIcon.Warning);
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
                    Fmt(cur.Charge, "0", "%"), FormatRuntime(cur.RuntimeSec), Fmt(cur.InV, "0", " V")), ToolTipIcon.Warning);
            }
            if (!prev.AcPresent && cur.AcPresent)
            {
                string lasted = _outageStart == DateTime.MinValue ? "" : " after " + FormatDuration(DateTime.Now - _outageStart);
                _outageStart = DateTime.MinValue;
                Notify(AlertKind.PowerRestored, "Power restored", string.Format("Mains power is back{0}. Battery {1}.",
                    lasted, Fmt(cur.Charge, "0", "%")), ToolTipIcon.Info);
            }

            bool prevLow = prev.LowBattery || prev.ShutdownImminent, curLow = cur.LowBattery || cur.ShutdownImminent;
            if (!prevLow && curLow)
                Notify(AlertKind.LowBattery, "Battery LOW", string.Format("The UPS battery is almost empty: {0}, about {1} left.",
                    Fmt(cur.Charge, "0", "%"), FormatRuntime(cur.RuntimeSec)), ToolTipIcon.Error);

            if (!prev.Overload && cur.Overload) Notify(AlertKind.Other, "Overload", "UPS output is overloaded.", ToolTipIcon.Error);
            if (prev.Overload && !cur.Overload) AddEvent("Overload cleared");
            if (!prev.NeedReplacement && cur.NeedReplacement)
                Notify(AlertKind.Other, "Replace battery", "The UPS reports its battery needs replacement.", ToolTipIcon.Warning);
            if (!prev.InternalFailure && cur.InternalFailure)
                Notify(AlertKind.Other, "UPS fault", "The UPS reports an internal failure.", ToolTipIcon.Error);
            if (!prev.OverTemperature && cur.OverTemperature)
                Notify(AlertKind.Other, "Over temperature", "The UPS reports over-temperature.", ToolTipIcon.Warning);
            if (prev.Beeper != cur.Beeper && prev.Beeper > 0 && cur.Beeper > 0)
                AddEvent("UPS beeper is now " + BeeperName(cur.Beeper));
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
                AddEvent("Input voltage out of range: " + Fmt(cur.InV, "0", " V"));
        }

        private void Notify(AlertKind kind, string title, string text, ToolTipIcon icon)
        {
            AddEvent(title + " - " + text);
            _tray.ShowBalloonTip(8000, title, text, icon);
            string emoji = kind == AlertKind.PowerFailure ? "⚡" : kind == AlertKind.PowerRestored ? "✅"
                         : icon == ToolTipIcon.Error ? "🔴" : "⚠️";
            _telegram.Alert(kind, string.Format("{0} {1} - {2}\n{3}\n{4:yyyy-MM-dd HH:mm:ss}",
                emoji, title, Environment.MachineName, text, DateTime.Now));
        }

        /// <summary>Event-log lines from background threads (the Telegram sender).</summary>
        private void LogFromWorker(string text)
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action<string>(AddEvent), text); }
            catch (InvalidOperationException) { }
        }

        private void ShowTelegramSettings()
        {
            using (var dlg = new TelegramSettingsForm(_telegram.Settings))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK || dlg.Result == null) return;
                dlg.Result.Save(_history);
                _telegram.Settings = dlg.Result;
                AddEvent(dlg.Result.Enabled ? "Telegram alerts enabled" : "Telegram alerts disabled");
            }
        }

        private void ShowHomeKitSettings()
        {
            using (var dlg = new HomeKit.HomeKitForm(_homeKit)) dlg.ShowDialog(this);
        }

        private static string FormatDuration(TimeSpan t)
        {
            if (t.TotalHours >= 1) return string.Format("{0}h {1:00}m", (int)t.TotalHours, t.Minutes);
            if (t.TotalMinutes >= 1) return string.Format("{0}m {1:00}s", t.Minutes, t.Seconds);
            return string.Format("{0}s", Math.Max(1, (int)t.TotalSeconds));
        }

        private void AddEvent(string text)
        {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + text;
            _events.Items.Insert(0, line);
            if (_events.Items.Count > 500) _events.Items.RemoveAt(_events.Items.Count - 1);
            try { File.AppendAllText(_logPath, line + Environment.NewLine); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // ------------------------------------------------------------ helpers

        private static string Fmt(double v, string format, string unit)
        {
            return double.IsNaN(v) ? "-" : v.ToString(format, CultureInfo.CurrentCulture) + unit;
        }

        private static string FormatRuntime(double seconds)
        {
            if (double.IsNaN(seconds) || seconds < 0) return "-";
            var t = TimeSpan.FromSeconds(seconds);
            return t.TotalHours >= 1
                ? string.Format("{0}h {1:00}m", (int)t.TotalHours, t.Minutes)
                : string.Format("{0}m {1:00}s", t.Minutes, t.Seconds);
        }

        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunName = "UpsMonitor";

        private static bool IsAutoStart()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                return k != null && k.GetValue(RunName) != null;
        }

        private static void SetAutoStart(bool on)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\" --tray");
                else k.DeleteValue(RunName, false);
            }
        }
    }
}
