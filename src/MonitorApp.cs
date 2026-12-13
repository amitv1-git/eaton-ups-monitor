// UpsMonitor.exe - Windows service + tray dashboard for an Eaton (HID) UPS.
//   UpsMonitor.exe --service       the Windows service (installed by Setup.exe): monitoring, history,
//                                  Telegram, HomeKit and the NUT server, with or without anyone signed in
//   UpsMonitor.exe [--tray]        the dashboard / tray icon. If the service is installed it connects
//                                  to it; otherwise it runs the monitoring itself (portable mode).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.ServiceProcess;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace UpsMonitor
{
    internal static class MonitorProgram
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (Array.IndexOf(args, "--service") >= 0)
            {
                if (Array.IndexOf(args, "--console") >= 0) new UpsService().RunInteractive();
                else ServiceBase.Run(new UpsService());
                return 0;
            }
            int m = Array.IndexOf(args, "--migrate-secrets");
            if (m >= 0 && m + 1 < args.Length)
            {
                // Used by Setup: re-encrypt the saved secrets so the service can read them.
                using (var db = new HistoryStore(args[m + 1]))
                    return Secrets.MigrateToMachine(db, delegate(string s) { Console.Error.WriteLine(s); }) >= 0 ? 0 : 1;
            }

            bool createdNew;
            using (var mutex = new Mutex(true, "UpsMonitor.SingleInstance", out createdNew))
            {
                if (!createdNew) return 0;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                IUpsBackend backend;
                if (UpsService.Installed) backend = new PipeBackend();
                else
                {
                    var engine = new UpsEngine(AppPaths.PortableDataDir, false);
                    engine.Start();
                    backend = new LocalBackend(engine);
                }
                Application.Run(new MainForm(backend, Array.IndexOf(args, "--tray") >= 0));
            }
            return 0;
        }
    }

    /// <summary>Snapshot of the values the dashboard cares about.</summary>
    internal sealed class UpsSnapshot
    {
        public bool Connected;
        public DateTime Time;
        public string Model, Serial, Manufacturer;
        public Dictionary<string, UpsReading> All;

        public double Charge = double.NaN, RuntimeSec = double.NaN, Load = double.NaN;
        public double InV = double.NaN, InHz = double.NaN;
        public double OutV = double.NaN, OutHz = double.NaN, OutA = double.NaN, OutW = double.NaN, OutVA = double.NaN;
        public double BattV = double.NaN, TempC = double.NaN;
        public int Beeper = -1;   // HID AudibleAlarmControl: 1 disabled, 2 enabled, 3 muted
        public bool AcPresent, Charging, Discharging, LowBattery, ShutdownImminent, Overload,
                    NeedReplacement, InternalFailure, OverTemperature, InputOutOfRange;
        // False when the status report could not be read this poll: the flags above are then
        // just "false" defaults, not what the UPS said.
        public bool StatusOk, InputStatusOk;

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
            return FromValues(dev.Manufacturer, dev.Product, dev.SerialNumber, v);
        }

        public static UpsSnapshot FromValues(string manufacturer, string model, string serial, Dictionary<string, UpsReading> v)
        {
            var s = new UpsSnapshot();
            s.Connected = true;
            s.Time = DateTime.Now;
            s.All = v;
            s.Manufacturer = manufacturer;
            s.Model = model;
            s.Serial = serial;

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
            s.StatusOk = Readable(v, ps + "ACPresent");
            s.InputStatusOk = Readable(v, "UPS.PowerConverter.Input[1].PresentStatus.VoltageOutOfRange");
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

        private static bool Readable(Dictionary<string, UpsReading> v, string key)
        {
            UpsReading r;
            return v.TryGetValue(key, out r) && r.Ok;
        }

        /// <summary>Copies the PresentStatus flags (one HID report) from an earlier snapshot.</summary>
        public void KeepStatusFrom(UpsSnapshot p)
        {
            AcPresent = p.AcPresent; Charging = p.Charging; Discharging = p.Discharging;
            LowBattery = p.LowBattery; ShutdownImminent = p.ShutdownImminent; Overload = p.Overload;
            NeedReplacement = p.NeedReplacement; InternalFailure = p.InternalFailure; OverTemperature = p.OverTemperature;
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
        private const int RefreshMs = 1000;
        private const string BeeperPath = "UPS.PowerSummary.AudibleAlarmControl";

        private readonly IUpsBackend _backend;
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
        private readonly Button _telegramButton = new Button();
        private readonly Button _homeKitButton = new Button();
        private readonly Button _nutButton = new Button();

        private readonly bool _startHidden;
        private bool _exiting;
        private Thread _poller;
        private volatile bool _stop;
        private UpsSnapshot _last;
        private DateTime _lastShown = DateTime.MinValue;
        private long _seq;          // poll thread only
        private bool _serviceDown;
        private PollResult _lastPoll;
        private IntPtr _trayIconHandle = IntPtr.Zero;
        private string _trayIconKey;
        private readonly VoltageLogger _voltLog;   // read-only: shows the minute in progress; the engine stores
        private VoltagePanel _voltPanel;
        private ControlsPanel _controls;

        public MainForm(IUpsBackend backend, bool startHidden)
        {
            _backend = backend;
            _startHidden = startHidden;
            _voltLog = new VoltageLogger(backend.History) { ReadOnly = true };
            Text = backend.IsService ? "UPS Monitor" : "UPS Monitor (portable)";
            Font = new Font("Segoe UI", 9f);
            BackColor = Color.FromArgb(244, 245, 247);
            ClientSize = new Size(1080, 760);
            MinimumSize = new Size(1020, 620);
            StartPosition = FormStartPosition.CenterScreen;
            Icon = AppIcon.Load();

            BuildLayout();
            BuildTray();
            UpdateTrayIcon(Color.FromArgb(120, 120, 120), 0);
        }

        // ------------------------------------------------------------ layout

        private Button HeaderButton(Button b, string text, int width, EventHandler click)
        {
            b.Text = text;
            b.Dock = DockStyle.Right;
            b.Width = width;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = Color.White;
            b.ForeColor = Color.White;
            b.Font = new Font("Segoe UI Semibold", 9.5f);
            b.Cursor = Cursors.Hand;
            b.Click += click;
            return b;
        }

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

            // Toggle: enabled -> muted, muted/disabled -> enabled.
            HeaderButton(_muteButton, "Mute beeper", 160, delegate
            {
                int current = _last != null ? _last.Beeper : -1;
                SetBeeper(current == 2 ? 3 : 2);
            });
            _muteButton.Visible = false;
            HeaderButton(_telegramButton, "Telegram...", 110, delegate { ShowTelegramSettings(); });
            HeaderButton(_homeKitButton, "HomeKit...", 100, delegate { ShowHomeKitSettings(); });
            HeaderButton(_nutButton, "Home Assistant...", 140, delegate { ShowNutSettings(); });

            _header.Controls.Add(_identity);
            _header.Controls.Add(_status);
            _header.Controls.Add(_muteButton);
            _header.Controls.Add(new Panel { Dock = DockStyle.Right, Width = 8 });
            _header.Controls.Add(_telegramButton);
            _header.Controls.Add(new Panel { Dock = DockStyle.Right, Width = 8 });
            _header.Controls.Add(_homeKitButton);
            _header.Controls.Add(new Panel { Dock = DockStyle.Right, Width = 8 });
            _header.Controls.Add(_nutButton);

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
            _voltPanel = new VoltagePanel(_voltLog, _backend.AddEvent);
            tabVolt.Controls.Add(_voltPanel);

            var tabControls = new TabPage("Controls");
            _controls = new ControlsPanel(_backend.Write);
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
            if (_backend.IsService) _autoStart.Text = "Show tray icon at sign-in";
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
            menu.Items.Add("Home Assistant (NUT server)...", null, delegate { ShowWindow(); ShowNutSettings(); });
            menu.Items.Add("Open event log", null, delegate
            {
                if (File.Exists(_backend.LogPath)) System.Diagnostics.Process.Start(_backend.LogPath);
            });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(_backend.IsService ? "Close tray icon (the service keeps monitoring)" : "Exit", null,
                delegate { _exiting = true; Close(); });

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
                _poller = new Thread(PollLoop) { IsBackground = true, Name = "dashboard refresh" };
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
            if (_poller != null) _poller.Join(3000);
            _backend.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            AppIcon.Free(_trayIconHandle);
            base.OnFormClosing(e);
        }

        // ------------------------------------------------------------ refresh

        private void PollLoop()
        {
            bool first = true;
            while (!_stop)
            {
                PollResult r;
                try { r = _backend.Poll(_seq); }
                catch (Exception) { r = null; }
                if (r != null && r.Seq < _seq)
                {
                    // The service restarted (its event numbers start again): reload the whole list.
                    first = true;
                    try { r = _backend.Poll(0); }
                    catch (Exception) { r = null; }
                }
                if (r != null) _seq = r.Seq;
                try
                {
                    // BeginInvoke, not Invoke: OnFormClosing waits for this thread.
                    if (!_stop && IsHandleCreated && !IsDisposed) BeginInvoke(new Action<PollResult, bool>(OnPoll), r, first);
                }
                catch (InvalidOperationException) { }
                if (r != null) first = false;
                for (int i = 0; i < RefreshMs / 100 && !_stop; i++) Thread.Sleep(100);
            }
        }

        private void OnPoll(PollResult r, bool first)
        {
            if (_stop) return;
            if (r == null)
            {
                if (!_serviceDown) ShowServiceDown();
                return;
            }
            if (_serviceDown) { _serviceDown = false; _lastShown = DateTime.MinValue; }
            _lastPoll = r;
            if (first) _events.Items.Clear();
            if (r.Events.Count > 0)
            {
                _events.BeginUpdate();
                foreach (UpsEvent e in r.Events)
                {
                    _events.Items.Insert(0, e.Line);
                    if (!first && e.NotifyTitle != null) _tray.ShowBalloonTip(8000, e.NotifyTitle, e.NotifyText, e.Icon);
                }
                while (_events.Items.Count > 500) _events.Items.RemoveAt(_events.Items.Count - 1);
                _events.EndUpdate();
            }
            if (r.Snapshot != null && r.Snapshot.Time != _lastShown)
            {
                _lastShown = r.Snapshot.Time;
                Apply(r.Snapshot);
            }
        }

        private void ShowServiceDown()
        {
            _serviceDown = true;
            _last = null;
            _header.BackColor = Color.FromArgb(120, 120, 120);
            _status.Text = "UPS Monitor service is not running";
            _identity.Text = "Start \"Eaton UPS Monitor\" in Windows Services, or run Setup.exe again. Retrying...";
            _muteButton.Visible = false;
            _beeperMenu.Enabled = false;
            _tray.Text = "UPS Monitor: service not running";
            UpdateTrayIcon(Color.FromArgb(120, 120, 120), 0);
        }

        private void SetBeeper(int mode)
        {
            _backend.Write(BeeperPath, mode, "Beeper set to " + Fmt.Beeper(mode) + " (requested)");
        }

        // ------------------------------------------------------------ display

        private void Apply(UpsSnapshot s)
        {
            _last = s;
            _header.BackColor = s.StatusColor;
            _status.Text = s.StatusText;
            _identity.Text = s.Connected
                ? string.Format("{0} {1}   ·   S/N {2}   ·   beeper {3}   ·   updated {4:HH:mm:ss}",
                    s.Manufacturer, s.Model, s.Serial, Fmt.Beeper(s.Beeper), s.Time)
                : "Waiting for an Eaton UPS on USB...";

            _beeperMenu.Enabled = s.Connected && s.Beeper > 0;
            _muteButton.Visible = s.Connected && s.Beeper > 0;
            _muteButton.Text = s.Beeper == 2 ? "🔇  Mute beeper" : (s.Beeper == 3 ? "🔊  Unmute beeper" : "🔊  Enable beeper");
            _beepMute.Checked = s.Beeper == 3;
            _beepOn.Checked = s.Beeper == 2;
            _beepOff.Checked = s.Beeper == 1;

            Color barColor = s.Charge < 30 ? Color.FromArgb(200, 40, 40)
                           : s.Charge < 60 ? Color.FromArgb(220, 130, 0) : Color.FromArgb(30, 150, 70);
            _tBattery.Set(Fmt.Num(s.Charge, "0", "%"), s.Charging ? "Charging" : (s.Discharging ? "Discharging" : (s.Connected ? "Idle / full" : "")));
            _tBattery.SetBar(s.Charge, barColor);

            _tRuntime.Set(Fmt.Runtime(s.RuntimeSec), s.Connected ? "Estimated at current load" : "");

            Color loadColor = s.Load > 80 ? Color.FromArgb(200, 40, 40)
                            : s.Load > 60 ? Color.FromArgb(220, 130, 0) : Color.FromArgb(40, 110, 200);
            _tLoad.Set(Fmt.Num(s.Load, "0", "%"), Fmt.Num(s.OutW, "0", " W") + "   " + Fmt.Num(s.OutVA, "0", " VA"));
            _tLoad.SetBar(s.Load, loadColor);

            _tInput.Set(Fmt.Num(s.InV, "0", " V"), Fmt.Num(s.InHz, "0.0", " Hz") + (s.InputOutOfRange ? "   OUT OF RANGE" : ""));
            _tOutput.Set(Fmt.Num(s.OutV, "0", " V"), Fmt.Num(s.OutHz, "0.0", " Hz") + "   " + Fmt.Num(s.OutA, "0.0", " A"));
            _tMisc.Set(Fmt.Num(s.BattV, "0.0", " V"), Fmt.Num(s.TempC, "0.0", " °C") + (s.OverTemperature ? "   OVER TEMP" : ""));

            _voltLog.Add(s);
            _voltPanel.UpdateFrom(s);
            _controls.UpdateFrom(s);
            UpdateAllValues(s);

            string tip = s.Connected
                ? string.Format("UPS: {0}\n{1} battery, {2}, load {3}", s.StatusText, Fmt.Num(s.Charge, "0", "%"),
                    Fmt.Runtime(s.RuntimeSec), Fmt.Num(s.Load, "0", "%"))
                : "UPS not connected";
            _tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;   // NotifyIcon limit
            UpdateTrayIcon(s.StatusColor, double.IsNaN(s.Charge) ? 0 : (int)Math.Round(s.Charge));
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

        private void UpdateTrayIcon(Color color, int level)
        {
            string key = color.ToArgb() + "/" + level;
            if (key == _trayIconKey) return;
            _trayIconKey = key;
            IntPtr handle;
            Icon icon = AppIcon.Tray(color, level, SystemInformation.SmallIconSize.Width, out handle);
            _tray.Icon = icon;
            AppIcon.Free(_trayIconHandle);
            _trayIconHandle = handle;
        }

        // ------------------------------------------------------------ settings dialogs

        private void ShowTelegramSettings()
        {
            using (var dlg = new TelegramSettingsForm(TelegramSettings.Load(_backend.History)))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK || dlg.Result == null) return;
                dlg.Result.Save(_backend.History);
                _backend.SettingsChanged("telegram");
                _backend.AddEvent(dlg.Result.Enabled ? "Telegram alerts enabled" : "Telegram alerts disabled");
            }
        }

        private void ShowHomeKitSettings()
        {
            using (var dlg = new HomeKit.HomeKitForm(_backend.HomeKit)) dlg.ShowDialog(this);
        }

        private void ShowNutSettings()
        {
            PollResult p = _lastPoll;
            using (var dlg = new NutForm(NutSettings.Load(_backend.History),
                delegate { PollResult q = _lastPoll; return q != null ? q.NutClients : 0; }, p != null && p.NutRunning))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK || dlg.Result == null) return;
                dlg.Result.Save(_backend.History);
                _backend.SettingsChanged("nut");
            }
        }

        // ------------------------------------------------------------ start with Windows (per user)

        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunName = "UpsMonitor";

        private static bool MachineAutoStart
        {
            get
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(RunKey))
                    return k != null && k.GetValue(RunName) != null;
            }
        }

        private static bool IsAutoStart()
        {
            if (MachineAutoStart) return true;
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                return k != null && k.GetValue(RunName) != null;
        }

        private static void SetAutoStart(bool on)
        {
            if (!on && MachineAutoStart)
            {
                MessageBox.Show("Setup set the tray icon to start for everyone who signs in.\nTo change that, run Setup.exe again and untick \"Show the tray icon when anyone signs in\".",
                    "UPS Monitor", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\" --tray");
                else k.DeleteValue(RunName, false);
            }
        }
    }
}
