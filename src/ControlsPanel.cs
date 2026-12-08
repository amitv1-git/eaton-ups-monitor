// "Controls" tab: battery self-test, the two switchable outlet groups, and
// whole-UPS output shutdown/restart. Every write goes through the main form's
// write queue (executed on the polling thread that owns the device).
using System;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace UpsMonitor
{
    internal delegate void WriteRequest(string path, long value, string description);

    internal sealed class ControlsPanel : Panel
    {
        private const string TestPath = "UPS.BatterySystem.Battery.Test";
        private const string UpsShutdownPath = "UPS.PowerSummary.DelayBeforeShutdown";
        private const string UpsStartupPath = "UPS.PowerSummary.DelayBeforeStartup";

        private readonly WriteRequest _write;
        private readonly Label _testResult = new Label();
        private readonly OutletBox _outlet1;
        private readonly OutletBox _outlet2;
        private readonly Label _upsState = new Label();
        private readonly NumericUpDown _upsShutdownDelay = Seconds(60);
        private readonly NumericUpDown _upsRestartDelay = Seconds(10);
        private readonly CheckBox _upsRestart = new CheckBox();

        public ControlsPanel(WriteRequest write)
        {
            _write = write;
            Dock = DockStyle.Fill;
            AutoScroll = true;
            BackColor = Color.White;

            var flow = new FlowLayoutPanel();
            flow.Dock = DockStyle.Top;
            flow.AutoSize = true;
            flow.FlowDirection = FlowDirection.LeftToRight;
            flow.WrapContents = true;
            flow.Padding = new Padding(6);

            flow.Controls.Add(BuildTestBox());
            _outlet1 = new OutletBox(1, write);
            _outlet2 = new OutletBox(2, write);
            flow.Controls.Add(_outlet1);
            flow.Controls.Add(_outlet2);
            flow.Controls.Add(BuildUpsBox());
            Controls.Add(flow);
        }

        // ------------------------------------------------------------ battery test

        private GroupBox BuildTestBox()
        {
            GroupBox box = Box("Battery self-test", 360, 120);
            _testResult.SetBounds(12, 24, 330, 22);
            _testResult.Text = "Last result: -";
            box.Controls.Add(_testResult);

            Button quick = Btn("Quick test", 12, 56, 100);
            quick.Click += delegate
            {
                _write(TestPath, 1, "Battery quick test started");
            };
            Button deep = Btn("Deep test", 118, 56, 100);
            deep.Click += delegate
            {
                if (Confirm("A deep test discharges the battery substantially and can take several minutes.\n" +
                            "Runtime is reduced until it recharges. Start it?"))
                    _write(TestPath, 2, "Battery deep test started");
            };
            Button abort = Btn("Abort test", 224, 56, 100);
            abort.Click += delegate { _write(TestPath, 3, "Battery test abort requested"); };
            box.Controls.Add(quick);
            box.Controls.Add(deep);
            box.Controls.Add(abort);
            return box;
        }

        public static string TestResultName(int code)
        {
            switch (code)
            {
                case 1: return "Passed";
                case 2: return "Warning";
                case 3: return "Error";
                case 4: return "Aborted";
                case 5: return "In progress...";
                case 6: return "No test run";
                case 7: return "Scheduled";
                default: return code < 0 ? "-" : "Code " + code;
            }
        }

        // ------------------------------------------------------------ whole UPS

        private GroupBox BuildUpsBox()
        {
            GroupBox box = Box("Whole UPS output (all sockets)", 360, 160);
            _upsState.SetBounds(12, 24, 330, 22);
            box.Controls.Add(_upsState);

            box.Controls.Add(Lbl("Shut down after", 12, 56));
            _upsShutdownDelay.SetBounds(130, 53, 70, 24);
            box.Controls.Add(_upsShutdownDelay);
            box.Controls.Add(Lbl("s", 204, 56));

            _upsRestart.Text = "Restart after";
            _upsRestart.Checked = true;
            _upsRestart.SetBounds(12, 84, 115, 24);
            box.Controls.Add(_upsRestart);
            _upsRestartDelay.SetBounds(130, 85, 70, 24);
            box.Controls.Add(_upsRestartDelay);
            box.Controls.Add(Lbl("s", 204, 88));

            Button shut = Btn("Shut down UPS", 12, 118, 140);
            shut.ForeColor = Color.FromArgb(180, 30, 30);
            shut.Click += delegate
            {
                int d = (int)_upsShutdownDelay.Value;
                string restart = _upsRestart.Checked
                    ? string.Format("It will turn back on {0} s later (when mains power is present).", (int)_upsRestartDelay.Value)
                    : "It will STAY OFF until you turn it on at the UPS front panel.";
                if (!Confirm(string.Format("Turn off ALL UPS outputs in {0} s?\n\n" +
                                           "Everything plugged into the UPS, probably including this PC, loses power.\n{1}",
                                           d, restart)))
                    return;
                _write(UpsStartupPath, _upsRestart.Checked ? (long)_upsRestartDelay.Value : -1,
                       _upsRestart.Checked ? "UPS restart delay set to " + (int)_upsRestartDelay.Value + " s" : "UPS restart disabled");
                _write(UpsShutdownPath, d, "UPS output shutdown scheduled in " + d + " s");
            };
            Button cancel = Btn("Cancel", 158, 118, 90);
            cancel.Click += delegate
            {
                _write(UpsShutdownPath, -1, "UPS shutdown cancelled");
                _write(UpsStartupPath, -1, "UPS restart cancelled");
            };
            box.Controls.Add(shut);
            box.Controls.Add(cancel);
            return box;
        }

        // ------------------------------------------------------------ refresh

        public void UpdateFrom(UpsSnapshot s)
        {
            Enabled = s.Connected;
            if (!s.Connected) return;

            int test = (int)UpsSnapshot.NumOr(s.All, TestPath, -1);
            _testResult.Text = "Last result: " + TestResultName(test);
            _testResult.ForeColor = test == 1 ? Color.FromArgb(30, 130, 60)
                                  : (test == 2 || test == 3) ? Color.FromArgb(190, 40, 40) : Color.FromArgb(40, 40, 40);

            _outlet1.UpdateFrom(s);
            _outlet2.UpdateFrom(s);

            long shut = (long)UpsSnapshot.NumOr(s.All, UpsShutdownPath, -1);
            long start = (long)UpsSnapshot.NumOr(s.All, UpsStartupPath, -1);
            _upsState.Text = PendingText(shut, start, -1, "Output on · nothing scheduled");
            _upsState.ForeColor = shut >= 0 ? Color.FromArgb(190, 40, 40) : Color.FromArgb(40, 40, 40);
        }

        internal static string PendingText(long shutdown, long startup, long reboot, string idle)
        {
            if (shutdown >= 0)
                return "Turning OFF in " + shutdown + " s" + (startup >= 0 ? ", back on " + startup + " s later" : "");
            if (reboot >= 0) return "Power-cycling in " + reboot + " s";
            if (startup >= 0) return "Turning ON in " + startup + " s";
            return idle;
        }

        // ------------------------------------------------------------ helpers

        internal static GroupBox Box(string title, int w, int h)
        {
            var b = new GroupBox();
            b.Text = title;
            b.Size = new Size(w, h);
            b.Margin = new Padding(6);
            b.Font = new Font("Segoe UI", 9f);
            return b;
        }

        internal static Button Btn(string text, int x, int y, int w)
        {
            var b = new Button();
            b.Text = text;
            b.SetBounds(x, y, w, 28);
            b.UseVisualStyleBackColor = true;
            return b;
        }

        internal static Label Lbl(string text, int x, int y)
        {
            var l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.Location = new Point(x, y);
            return l;
        }

        internal static NumericUpDown Seconds(int value)
        {
            var n = new NumericUpDown();
            n.Minimum = 0;
            n.Maximum = 32767;
            n.Value = value;
            return n;
        }

        internal static bool Confirm(string text)
        {
            return MessageBox.Show(text, "UPS Monitor - confirm", MessageBoxButtons.YesNo,
                       MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }
    }

    /// <summary>Controls for one switchable outlet group (load segment).</summary>
    internal sealed class OutletBox : GroupBox
    {
        private readonly string _prefix;
        private readonly int _n;
        private readonly WriteRequest _write;
        private readonly Label _state = new Label();
        private readonly NumericUpDown _delay = ControlsPanel.Seconds(10);

        public OutletBox(int n, WriteRequest write)
        {
            _n = n;
            _write = write;
            _prefix = "UPS.OutletSystem.Outlet[" + n + "].";
            Text = "Outlet group " + n;
            Size = new Size(360, 120);
            Margin = new Padding(6);
            Font = new Font("Segoe UI", 9f);

            _state.SetBounds(12, 24, 220, 22);
            _state.Font = new Font("Segoe UI Semibold", 9.5f);
            Controls.Add(_state);
            Controls.Add(ControlsPanel.Lbl("Delay", 238, 26));
            _delay.SetBounds(280, 22, 60, 24);
            Controls.Add(_delay);

            Button off = ControlsPanel.Btn("Turn off", 12, 56, 76);
            off.Click += delegate
            {
                int d = (int)_delay.Value;
                if (ControlsPanel.Confirm(string.Format("Turn OFF outlet group {0} in {1} s?\n\n" +
                        "Anything plugged into those sockets loses power. Make sure this PC isn't on group {0}.", _n, d)))
                    _write(_prefix + "DelayBeforeShutdown", d, string.Format("Outlet group {0}: off in {1} s", _n, d));
            };
            Button on = ControlsPanel.Btn("Turn on", 92, 56, 76);
            on.Click += delegate
            {
                int d = (int)_delay.Value;
                _write(_prefix + "DelayBeforeStartup", d, string.Format("Outlet group {0}: on in {1} s", _n, d));
            };
            Button cycle = ControlsPanel.Btn("Power-cycle", 172, 56, 90);
            cycle.Click += delegate
            {
                int d = (int)_delay.Value;
                if (ControlsPanel.Confirm(string.Format("Power-cycle outlet group {0} in {1} s?\n\n" +
                        "Its sockets turn off, then back on. Make sure this PC isn't on group {0}.", _n, d)))
                    _write(_prefix + "DelayBeforeReboot", d, string.Format("Outlet group {0}: power-cycle in {1} s", _n, d));
            };
            Button cancel = ControlsPanel.Btn("Cancel", 266, 56, 76);
            cancel.Click += delegate
            {
                _write(_prefix + "DelayBeforeShutdown", -1, "Outlet group " + _n + ": pending off cancelled");
                _write(_prefix + "DelayBeforeStartup", -1, "Outlet group " + _n + ": pending on cancelled");
                _write(_prefix + "DelayBeforeReboot", -1, "Outlet group " + _n + ": pending power-cycle cancelled");
            };
            Controls.Add(off);
            Controls.Add(on);
            Controls.Add(cycle);
            Controls.Add(cancel);
        }

        public void UpdateFrom(UpsSnapshot s)
        {
            bool known = s.All != null && s.All.ContainsKey(_prefix + "PresentStatus.SwitchOnOff");
            Enabled = known;
            if (!known) { _state.Text = "Not available"; return; }

            bool isOn = UpsSnapshot.NumOr(s.All, _prefix + "PresentStatus.SwitchOnOff", 1) != 0;
            long shut = (long)UpsSnapshot.NumOr(s.All, _prefix + "DelayBeforeShutdown", -1);
            long start = (long)UpsSnapshot.NumOr(s.All, _prefix + "DelayBeforeStartup", -1);
            long reboot = (long)UpsSnapshot.NumOr(s.All, _prefix + "DelayBeforeReboot", -1);
            _state.Text = ControlsPanel.PendingText(shut, start, reboot, isOn ? "ON" : "OFF");
            _state.ForeColor = !isOn || shut >= 0 || reboot >= 0 ? Color.FromArgb(190, 40, 40) : Color.FromArgb(30, 130, 60);
        }
    }
}
