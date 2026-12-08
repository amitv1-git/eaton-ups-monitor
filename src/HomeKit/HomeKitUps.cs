// Presents the UPS to Apple Home as one HomeKit accessory:
//   Mains power  - contact sensor: "open" while running on battery (Home notifications/automations)
//   UPS battery  - battery level, charging, low battery
//   Outlet group 1 / 2 - switchable outlets (optional)
//   Input / Output voltage - light sensors whose lux reading is the voltage (HomeKit has no voltage type)
//   UPS load     - humidity sensor whose % reading is the load %
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace UpsMonitor.HomeKit
{
    /// <summary>What the HomeKit dialog needs: implemented in-process and over the service pipe.</summary>
    internal interface IHomeKitControl
    {
        bool Enabled { get; set; }
        bool AllowOutlets { get; set; }
        bool Running { get; }
        string SetupCode { get; }
        string SetupUri { get; }
        int Port { get; }
        int PairingCount { get; }
        int ConnectedCount { get; }
        string Error { get; }
        void ResetPairing();
    }

    internal sealed class HomeKitUps : IDisposable, IHomeKitControl
    {
        public const string AppVersion = AppInfo.Version;

        private readonly HistoryStore _db;
        private readonly HapStore _store;
        private readonly HapAccessory _acc = new HapAccessory();
        private readonly Action<string> _log;
        private readonly WriteRequest _write;   // runs on any thread; caller marshals to the UI
        private HapServer _server;
        /// <summary>Self-test only: listen on loopback and don't advertise.</summary>
        internal static bool TestMode { get; set; }

        private readonly HapChar _model, _serial, _contact, _fault, _battery, _charging, _lowBatt,
                                 _out1, _inUse1, _out2, _inUse2, _inV, _outV, _load;

        public HomeKitUps(HistoryStore db, Action<string> log, WriteRequest write)
        {
            _db = db;
            _log = log;
            _write = write;
            _store = new HapStore(db);

            HapService info = _acc.AddService(1, "3E", false);
            HapChar identify = _acc.AddChar(info, 2, "14", "bool", "pw", null);
            identify.OnWrite = delegate { Log("HomeKit: identify (Home app asked the UPS to identify itself)"); return 0; };
            _acc.AddChar(info, 3, "20", "string", "pr", "Eaton");
            _model = _acc.AddChar(info, 4, "21", "string", "pr", "UPS");
            _acc.AddChar(info, 5, "23", "string", "pr", "Eaton UPS");
            _serial = _acc.AddChar(info, 6, "30", "string", "pr", "Unknown");
            _acc.AddChar(info, 7, "52", "string", "pr", AppVersion);

            HapService proto = _acc.AddService(8, "A2", false);
            _acc.AddChar(proto, 9, "37", "string", "pr", "1.1.0");

            HapService mains = _acc.AddService(10, "80", true);
            _contact = Range(_acc.AddChar(mains, 11, "6A", "uint8", "pr,ev", 0), 0, 1, 1);
            _acc.AddChar(mains, 12, "23", "string", "pr", "Mains power");
            _fault = Range(_acc.AddChar(mains, 13, "77", "uint8", "pr,ev", 1), 0, 1, 1);

            HapService batt = _acc.AddService(20, "96", false);
            _battery = Range(_acc.AddChar(batt, 21, "68", "uint8", "pr,ev", 0), 0, 100, 1);
            _battery.Unit = "percentage";
            _charging = Range(_acc.AddChar(batt, 22, "8F", "uint8", "pr,ev", 0), 0, 2, 1);
            _lowBatt = Range(_acc.AddChar(batt, 23, "79", "uint8", "pr,ev", 0), 0, 1, 1);
            _acc.AddChar(batt, 24, "23", "string", "pr", "UPS battery");

            _out1 = AddOutlet(30, 1, out _inUse1);
            _out2 = AddOutlet(40, 2, out _inUse2);

            _inV = AddLux(50, "Input voltage");
            _outV = AddLux(60, "Output voltage");

            HapService load = _acc.AddService(70, "82", false);
            _load = Range(_acc.AddChar(load, 71, "10", "float", "pr,ev", 0.0), 0, 100, 1);
            _load.Unit = "percentage";
            _acc.AddChar(load, 72, "23", "string", "pr", "UPS load");
        }

        private static HapChar Range(HapChar c, double min, double max, double step)
        {
            c.Min = min; c.Max = max; c.Step = step;
            return c;
        }

        private HapChar AddOutlet(int iid, int group, out HapChar inUse)
        {
            HapService s = _acc.AddService(iid, "47", false);
            HapChar on = _acc.AddChar(s, iid + 1, "25", "bool", "pr,pw,ev", true);
            inUse = _acc.AddChar(s, iid + 2, "26", "bool", "pr,ev", true);
            _acc.AddChar(s, iid + 3, "23", "string", "pr", "UPS outlet group " + group);
            string prefix = "UPS.OutletSystem.Outlet[" + group + "].";
            on.OnWrite = delegate(object v)
            {
                if (!AllowOutlets) { Log("HomeKit: outlet switching from Apple Home is turned off in UPS Monitor"); return -70401; }
                bool turnOn = (bool)v;
                _write(prefix + (turnOn ? "DelayBeforeStartup" : "DelayBeforeShutdown"), 0,
                    "HomeKit: outlet group " + group + (turnOn ? " turned on" : " turned off") + " from Apple Home");
                return 0;
            };
            return on;
        }

        private HapChar AddLux(int iid, string name)
        {
            HapService s = _acc.AddService(iid, "84", false);
            HapChar c = Range(_acc.AddChar(s, iid + 1, "6B", "float", "pr,ev", 0.0001), 0.0001, 100000, 0.0001);
            c.Unit = "lux";
            _acc.AddChar(s, iid + 2, "23", "string", "pr", name);
            return c;
        }

        private void Log(string text) { if (_log != null) _log(text); }

        // ------------------------------------------------------------ settings

        public bool Enabled
        {
            get { return _db.GetSetting("hk_enabled", "0") == "1"; }
            set
            {
                _db.SetSetting("hk_enabled", value ? "1" : "0");
                if (value) Start(); else Stop();
            }
        }

        public bool AllowOutlets
        {
            get { return _db.GetSetting("hk_outlets", "1") == "1"; }
            set { _db.SetSetting("hk_outlets", value ? "1" : "0"); }
        }

        public bool Running { get { return _server != null; } }
        public string SetupCode { get { return _store.SetupCode; } }
        public const int Category = 7;   // HomeKit accessory category: outlet
        /// <summary>X-HM:// setup payload for the pairing QR code.</summary>
        public string SetupUri { get { return _store.SetupUri(Category); } }
        public int Port { get { return _store.Port; } }
        public int PairingCount { get { return _store.PairingCount; } }
        public int ConnectedCount { get { return _server != null ? _server.SessionCount : 0; } }
        private string _startError;
        public string Error { get { return _server != null ? _server.AdvertiseError : _startError; } }

        public void Start()
        {
            if (_server != null) return;
            try
            {
                var server = new HapServer(_store, _acc, _log);
                server.Model = (string)_acc.GetValue(_model);
                server.Category = Category;
                if (TestMode) { server.BindAddress = System.Net.IPAddress.Loopback; server.AdvertiseEnabled = false; }
                server.Start();
                _server = server;
                _startError = null;
                Log("HomeKit: accessory running on port " + _store.Port + (_store.IsPaired ? " (paired)" : " - ready to pair, setup code " + _store.SetupCode));
            }
            catch (Exception ex)
            {
                _startError = ex.Message;
                Log("HomeKit: could not start - " + ex.Message);
            }
        }

        public void Stop()
        {
            if (_server == null) return;
            _server.Dispose();
            _server = null;
            Log("HomeKit: accessory stopped");
        }

        /// <summary>Forgets every Apple Home pairing and creates a new identity and setup code.</summary>
        public void ResetPairing()
        {
            bool wasRunning = Running;
            Stop();
            _store.NewIdentity();
            Log("HomeKit: pairing reset - new setup code " + _store.SetupCode);
            if (wasRunning) Start();
        }

        public void Dispose() { Stop(); }

        // ------------------------------------------------------------ live values (UI thread)

        public void Update(UpsSnapshot s)
        {
            var changed = new List<HapChar>();
            Set(_fault, s.Connected ? 0 : 1, changed);
            if (s.Connected)
            {
                Set(_model, string.IsNullOrEmpty(s.Model) ? "UPS" : s.Model, changed);
                Set(_serial, string.IsNullOrEmpty(s.Serial) ? "Unknown" : s.Serial, changed);
                Set(_contact, s.AcPresent ? 0 : 1, changed);
                if (!double.IsNaN(s.Charge)) Set(_battery, (int)Math.Round(Math.Max(0, Math.Min(100, s.Charge))), changed);
                Set(_charging, s.Charging ? 1 : 0, changed);
                Set(_lowBatt, s.LowBattery || s.ShutdownImminent ? 1 : 0, changed);
                if (!double.IsNaN(s.InV)) Set(_inV, Math.Max(0.0001, Math.Round(s.InV)), changed);
                if (!double.IsNaN(s.OutV)) Set(_outV, Math.Max(0.0001, Math.Round(s.OutV)), changed);
                if (!double.IsNaN(s.Load)) Set(_load, Math.Round(Math.Max(0, Math.Min(100, s.Load))), changed);
                SetOutlet(s, 1, _out1, _inUse1, changed);
                SetOutlet(s, 2, _out2, _inUse2, changed);
            }
            if (_server != null && changed.Count > 0) _server.Notify(changed, null);
        }

        private void SetOutlet(UpsSnapshot s, int group, HapChar on, HapChar inUse, List<HapChar> changed)
        {
            string key = "UPS.OutletSystem.Outlet[" + group + "].PresentStatus.SwitchOnOff";
            if (s.All == null || !s.All.ContainsKey(key)) return;
            bool isOn = UpsSnapshot.NumOr(s.All, key, 1) != 0;
            Set(on, isOn, changed);
            Set(inUse, isOn, changed);
        }

        private void Set(HapChar c, object v, List<HapChar> changed)
        {
            if (_acc.Set(c, v)) changed.Add(c);
        }
    }

    /// <summary>Settings dialog: turn HomeKit on/off, show the setup code and pairing status, reset.</summary>
    internal sealed class HomeKitForm : Form
    {
        private readonly IHomeKitControl _hk;
        private readonly CheckBox _enabled = new CheckBox();
        private readonly CheckBox _outlets = new CheckBox();
        private readonly Label _code = new Label();
        private readonly Label _status = new Label();
        private readonly Label _steps = new Label();
        private readonly PictureBox _qr = new PictureBox();
        private readonly Label _qrNote = new Label();
        private string _qrFor;
        private readonly Timer _timer = new Timer();

        public HomeKitForm(IHomeKitControl hk)
        {
            _hk = hk;
            Text = "Apple Home (HomeKit)";
            Font = new Font("Segoe UI", 9f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            ClientSize = new Size(700, 470);

            _qr.SetBounds(500, 14, 184, 184);
            _qr.SizeMode = PictureBoxSizeMode.CenterImage;
            _qr.BackColor = Color.White;
            _qrNote.SetBounds(500, 202, 184, 40);
            _qrNote.TextAlign = ContentAlignment.TopCenter;
            _qrNote.ForeColor = Color.FromArgb(90, 90, 90);

            _enabled.Text = "Show this UPS in Apple Home";
            _enabled.Font = new Font("Segoe UI Semibold", 9.5f);
            _enabled.SetBounds(16, 14, 400, 24);
            _enabled.Checked = hk.Enabled;
            _enabled.CheckedChanged += delegate { _hk.Enabled = _enabled.Checked; RefreshStatus(); };

            _outlets.Text = "Allow switching outlet groups 1 and 2 from Apple Home and Siri";
            _outlets.SetBounds(16, 42, 470, 22);
            _outlets.Checked = hk.AllowOutlets;
            _outlets.CheckedChanged += delegate { _hk.AllowOutlets = _outlets.Checked; };

            _status.SetBounds(16, 72, 470, 40);

            var codeCaption = new Label { Text = "HomeKit setup code" };
            codeCaption.SetBounds(16, 118, 300, 20);
            codeCaption.ForeColor = Color.FromArgb(90, 90, 90);
            _code.SetBounds(16, 138, 300, 46);
            _code.Font = new Font("Consolas", 26f, FontStyle.Bold);

            _steps.SetBounds(16, 250, 670, 140);
            _steps.Text =
                "To add it on your iPhone or iPad (same Wi-Fi/network as this PC):\n" +
                "1. Open the Home app, tap +, then Add Accessory, and point the camera at the QR code.\n" +
                "   (Or tap More options..., choose \"Eaton UPS\" and type the 8-digit code.)\n" +
                "2. If iOS says it's uncertified, tap Add Anyway.\n\n" +
                "You'll get: Mains power (a contact sensor that opens on a power failure - turn on its\n" +
                "notifications in Home), UPS battery, Outlet groups 1 and 2, Input/Output voltage\n" +
                "(shown as lux = volts) and UPS load (shown as humidity % = load %).";

            var reset = new Button { Text = "Reset pairing..." };
            reset.SetBounds(16, 426, 130, 28);
            reset.Click += delegate
            {
                if (MessageBox.Show(this, "Forget all Apple Home pairings and create a new setup code?\n\n" +
                        "Remove the UPS from the Home app too, then add it again with the new code.",
                        Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                {
                    _hk.ResetPairing();
                    RefreshStatus();
                }
            };
            var close = new Button { Text = "Close", DialogResult = DialogResult.OK };
            close.SetBounds(594, 426, 90, 28);
            AcceptButton = CancelButton = close;

            Controls.AddRange(new Control[] { _enabled, _outlets, _status, codeCaption, _code, _qr, _qrNote, _steps, reset, close });
            _timer.Interval = 1000;
            _timer.Tick += delegate { RefreshStatus(); };
            _timer.Start();
            RefreshStatus();
        }

        private void RefreshStatus()
        {
            _code.Text = _hk.SetupCode;
            bool paired = _hk.PairingCount > 0;
            string want = paired ? "" : _hk.SetupUri;
            if (want != _qrFor)
            {
                _qrFor = want;
                Image old = _qr.Image;
                if (!paired && want.Length > 0)
                {
                    QrCode qr = QrCode.Encode(want, QrEcc.M);
                    _qr.Image = qr.ToBitmap(Math.Max(2, _qr.Width / (qr.Size + 8)));   // whole pixels per module: crisp edges
                }
                else _qr.Image = null;
                if (old != null) old.Dispose();
                _qr.Visible = !paired && want.Length > 0;
            }
            _qrNote.Text = paired ? "Already added to Apple Home.\nUse Reset pairing to add it again."
                                  : "Scan with the Home app";
            if (!_hk.Running)
            {
                _status.ForeColor = _hk.Enabled ? Color.FromArgb(190, 30, 30) : Color.FromArgb(90, 90, 90);
                _status.Text = _hk.Enabled ? "Not running: " + _hk.Error : "Off. Tick the box above to make the UPS visible to the Home app.";
                return;
            }
            string err = _hk.Error;
            _status.ForeColor = err != null ? Color.FromArgb(190, 30, 30) : Color.FromArgb(30, 130, 60);
            _status.Text = (_hk.PairingCount > 0
                    ? string.Format("Paired with Apple Home ({0} device{1} connected now).", _hk.ConnectedCount, _hk.ConnectedCount == 1 ? "" : "s")
                    : "Waiting to be added in the Home app (TCP port " + _hk.Port + ").")
                + (err != null ? "\n" + err : "");
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _timer.Stop();
            _timer.Dispose();
            base.OnFormClosed(e);
        }
    }
}
