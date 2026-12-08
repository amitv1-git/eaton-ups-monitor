// Input-voltage history.
//  - Every poll (2 s) feeds a 1-minute bucket (avg/min/max, so short dips are kept).
//  - Each finished minute is stored in a SQLite database (bin\data\ups-history.db,
//    via Windows' built-in winsqlite3.dll).
//  - Rows older than the configurable retention period are deleted automatically.
//  - The "Input voltage" tab charts any window from 1 hour to the whole retention period,
//    and can export the selected window as CSV.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace UpsMonitor
{
    internal sealed class VoltageRow
    {
        public DateTime Time;          // local time, start of the bucket
        public double Avg, Min, Max, Hz, OutV, Load;
        public bool OnBattery;
    }

    // ===================================================================== storage

    internal sealed class HistoryStore : IDisposable
    {
        public const int DefaultRetentionDays = 31;
        private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private readonly SqliteDb _db;

        public string FilePath { get; private set; }

        public HistoryStore(string path)
        {
            FilePath = path;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            _db = new SqliteDb(path);
            _db.Execute("PRAGMA busy_timeout=5000");   // the service and the tray app share the file
            _db.Execute("PRAGMA journal_mode=WAL");
            _db.Execute("CREATE TABLE IF NOT EXISTS voltage (" +
                        " ts INTEGER PRIMARY KEY," +      // unix seconds (UTC), start of minute
                        " v_avg REAL, v_min REAL, v_max REAL, hz REAL, out_v REAL, load REAL, on_batt INTEGER)");
            _db.Execute("CREATE TABLE IF NOT EXISTS settings (key TEXT PRIMARY KEY, value TEXT)");
        }

        public static long ToUnix(DateTime local) { return (long)(local.ToUniversalTime() - Epoch).TotalSeconds; }
        public static DateTime FromUnix(long ts) { return Epoch.AddSeconds(ts).ToLocalTime(); }

        public void Insert(VoltageRow r)
        {
            _db.Execute("INSERT OR REPLACE INTO voltage VALUES (?,?,?,?,?,?,?,?)",
                ToUnix(r.Time), r.Avg, r.Min, r.Max, r.Hz, r.OutV, r.Load, r.OnBattery);
        }

        /// <summary>Rows in [from, to), averaged into buckets of bucketSec seconds (min/max kept).</summary>
        public List<VoltageRow> Query(DateTime from, DateTime to, int bucketSec)
        {
            if (bucketSec < 60) bucketSec = 60;
            var list = new List<VoltageRow>();
            lock (_db.SyncRoot)
            {
                using (SqliteStatement s = _db.Prepare(
                    "SELECT ts - ts % ?1 AS b, AVG(v_avg), MIN(v_min), MAX(v_max), AVG(hz), AVG(out_v), AVG(load), MAX(on_batt) " +
                    "FROM voltage WHERE ts >= ?2 AND ts < ?3 GROUP BY b ORDER BY b"))
                {
                    s.Bind(1, (long)bucketSec);
                    s.Bind(2, ToUnix(from));
                    s.Bind(3, ToUnix(to));
                    while (s.Step())
                    {
                        var r = new VoltageRow();
                        r.Time = FromUnix(s.Int64(0));
                        r.Avg = s.Double(1);
                        r.Min = s.Double(2);
                        r.Max = s.Double(3);
                        r.Hz = s.Double(4);
                        r.OutV = s.Double(5);
                        r.Load = s.Double(6);
                        r.OnBattery = s.Int64(7) != 0;
                        list.Add(r);
                    }
                }
            }
            return list;
        }

        /// <summary>Deletes rows older than the given number of days; returns rows deleted.</summary>
        public int Cleanup(int days)
        {
            long cutoff = ToUnix(DateTime.Now.AddDays(-days));
            return _db.Execute("DELETE FROM voltage WHERE ts < ?", cutoff);
        }

        public void Info(out long rows, out DateTime oldest)
        {
            rows = 0;
            oldest = DateTime.MinValue;
            lock (_db.SyncRoot)
            {
                using (SqliteStatement s = _db.Prepare("SELECT COUNT(*), MIN(ts) FROM voltage"))
                {
                    if (s.Step())
                    {
                        rows = s.Int64(0);
                        if (!s.IsNull(1)) oldest = FromUnix(s.Int64(1));
                    }
                }
            }
        }

        public long FileSize
        {
            get
            {
                long size = 0;
                foreach (string f in new[] { FilePath, FilePath + "-wal" })
                    if (File.Exists(f)) size += new FileInfo(f).Length;
                return size;
            }
        }

        public string GetSetting(string key, string fallback)
        {
            lock (_db.SyncRoot)
            {
                using (SqliteStatement s = _db.Prepare("SELECT value FROM settings WHERE key = ?"))
                {
                    s.Bind(1, key);
                    return s.Step() ? s.Text(0) : fallback;
                }
            }
        }

        public void SetSetting(string key, string value)
        {
            _db.Execute("INSERT OR REPLACE INTO settings VALUES (?, ?)", key, value);
        }

        public int RetentionDays
        {
            get
            {
                int d;
                return int.TryParse(GetSetting("retention_days", ""), out d) && d > 0 ? d : DefaultRetentionDays;
            }
            set { SetSetting("retention_days", value.ToString(CultureInfo.InvariantCulture)); }
        }

        /// <summary>One-time import of the older per-day CSV logs (logs\input-voltage-*.csv).</summary>
        public int ImportCsvOnce(string dir)
        {
            if (GetSetting("csv_imported", null) != null || !Directory.Exists(dir)) return 0;
            int n = 0;
            CultureInfo inv = CultureInfo.InvariantCulture;
            foreach (string file in Directory.GetFiles(dir, "input-voltage-*.csv"))
            {
                foreach (string line in File.ReadAllLines(file))
                {
                    string[] p = line.Split(',');
                    if (p.Length < 8 || p[0] == "timestamp") continue;
                    var r = new VoltageRow();
                    if (!DateTime.TryParseExact(p[0], "yyyy-MM-dd HH:mm", inv, DateTimeStyles.None, out r.Time)) continue;
                    double.TryParse(p[1], NumberStyles.Float, inv, out r.Avg);
                    double.TryParse(p[2], NumberStyles.Float, inv, out r.Min);
                    double.TryParse(p[3], NumberStyles.Float, inv, out r.Max);
                    double.TryParse(p[4], NumberStyles.Float, inv, out r.Hz);
                    double.TryParse(p[5], NumberStyles.Float, inv, out r.OutV);
                    double.TryParse(p[6], NumberStyles.Float, inv, out r.Load);
                    r.OnBattery = p[7].Trim() == "1";
                    Insert(r);
                    n++;
                }
            }
            SetSetting("csv_imported", DateTime.Now.ToString("s", inv));
            return n;
        }

        public void Dispose() { _db.Dispose(); }
    }

    // ===================================================================== sampling

    internal sealed class VoltageLogger
    {
        private readonly HistoryStore _store;
        private DateTime _bucket = DateTime.MinValue;
        private double _sum, _min, _max, _hz, _outV, _load;
        private int _count;
        private bool _onBattery;

        public event EventHandler MinuteStored;

        public VoltageLogger(HistoryStore store) { _store = store; }

        public HistoryStore Store { get { return _store; } }

        /// <summary>Only tracks the minute in progress; another process stores the rows.</summary>
        public bool ReadOnly { get; set; }

        /// <summary>The minute in progress (not yet stored), or null.</summary>
        public VoltageRow Current { get { return _count == 0 ? null : MakeRow(); } }

        public void Add(UpsSnapshot s)
        {
            if (!s.Connected || double.IsNaN(s.InV)) return;
            DateTime now = DateTime.Now;
            var minute = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Local);
            if (minute != _bucket)
            {
                Flush();
                _bucket = minute;
                _sum = 0; _count = 0; _min = double.MaxValue; _max = double.MinValue; _onBattery = false;
            }
            _sum += s.InV;
            _count++;
            _min = Math.Min(_min, s.InV);
            _max = Math.Max(_max, s.InV);
            _hz = s.InHz;
            _outV = s.OutV;
            _load = s.Load;
            _onBattery |= !s.AcPresent || s.Discharging;
        }

        public void Flush()
        {
            if (_count == 0) return;
            VoltageRow row = MakeRow();
            _count = 0;
            if (!ReadOnly)
            {
                try { _store.Insert(row); }
                catch (InvalidOperationException) { return; }
            }
            if (MinuteStored != null) MinuteStored(this, EventArgs.Empty);
        }

        private VoltageRow MakeRow()
        {
            var r = new VoltageRow();
            r.Time = _bucket;
            r.Avg = _sum / _count;
            r.Min = _min;
            r.Max = _max;
            r.Hz = _hz;
            r.OutV = _outV;
            r.Load = _load;
            r.OnBattery = _onBattery;
            return r;
        }
    }

    // ===================================================================== chart

    /// <summary>Chart of input voltage: min-max band, average line, on-battery shading.</summary>
    internal sealed class VoltageChart : Control
    {
        public List<VoltageRow> Rows = new List<VoltageRow>();
        public int BucketSec = 60;
        public DateTime Start, End;
        public double LowTransfer = double.NaN, HighTransfer = double.NaN, Nominal = 230;

        public VoltageChart()
        {
            DoubleBuffered = true;
            BackColor = Color.White;
            Font = new Font("Segoe UI", 8.5f);
            SetStyle(ControlStyles.ResizeRedraw, true);
        }

        public Rectangle PlotArea { get { return new Rectangle(48, 12, Width - 64, Height - 40); } }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;

            Rectangle plot = PlotArea;
            if (plot.Width < 50 || plot.Height < 40) return;
            DateTime start = Start, end = End;
            double span = (end - start).TotalSeconds;
            if (span <= 0) return;
            List<VoltageRow> rows = Rows;

            using (var axisPen = new Pen(Color.FromArgb(200, 200, 200)))
            using (var gridPen = new Pen(Color.FromArgb(238, 238, 238)))
            using (var textBrush = new SolidBrush(Color.FromArgb(100, 100, 100)))
            {
                if (rows.Count == 0)
                {
                    g.DrawRectangle(axisPen, plot);
                    g.DrawString("No data in this period yet - a point is stored every minute.", Font, textBrush, plot.X + 10, plot.Y + 10);
                    return;
                }

                double lo = double.MaxValue, hi = double.MinValue;
                foreach (VoltageRow r in rows) { lo = Math.Min(lo, r.Min); hi = Math.Max(hi, r.Max); }
                lo = Math.Min(lo, Nominal); hi = Math.Max(hi, Nominal);
                lo = Math.Floor((lo - 5) / 5) * 5;
                hi = Math.Ceiling((hi + 5) / 5) * 5;
                if (hi - lo < 20) { lo -= 10; hi += 10; }

                Func<DateTime, float> X = t => plot.Left + (float)((t - start).TotalSeconds / span * plot.Width);
                Func<double, float> Y = v => plot.Bottom - (float)((v - lo) / (hi - lo) * plot.Height);

                double step = (hi - lo) > 120 ? 40 : (hi - lo) > 60 ? 20 : ((hi - lo) > 30 ? 10 : 5);
                for (double v = lo; v <= hi + 0.01; v += step)
                {
                    float y = Y(v);
                    g.DrawLine(gridPen, plot.Left, y, plot.Right, y);
                    g.DrawString(v.ToString("0", CultureInfo.CurrentCulture) + " V", Font, textBrush, 2, y - 7);
                }

                double hours = span / 3600;
                TimeSpan tick = hours <= 1 ? TimeSpan.FromMinutes(10)
                              : hours <= 6 ? TimeSpan.FromHours(1)
                              : hours <= 24 ? TimeSpan.FromHours(3)
                              : hours <= 48 ? TimeSpan.FromHours(6)
                              : hours <= 24 * 7 ? TimeSpan.FromDays(1)
                              : TimeSpan.FromDays(hours <= 24 * 31 ? 3 : 7);
                DateTime t0 = tick.TotalDays >= 1 ? start.Date.AddDays(1)
                            : new DateTime(start.Ticks - start.Ticks % tick.Ticks).Add(tick);
                string fmt = hours > 24 * 7 ? "dd MMM" : hours > 24 ? "ddd HH:mm" : "HH:mm";
                for (DateTime t = t0; t <= end; t = t.Add(tick))
                {
                    float x = X(t);
                    g.DrawLine(gridPen, x, plot.Top, x, plot.Bottom);
                    string label = t.ToString(fmt, CultureInfo.CurrentCulture);
                    SizeF sz = g.MeasureString(label, Font);
                    g.DrawString(label, Font, textBrush, x - sz.Width / 2, plot.Bottom + 4);
                }

                float bucketW = Math.Max(1f, (float)(BucketSec / span * plot.Width));

                using (var batt = new SolidBrush(Color.FromArgb(60, 220, 130, 0)))
                    foreach (VoltageRow r in rows)
                        if (r.OnBattery) g.FillRectangle(batt, X(r.Time), plot.Top, bucketW, plot.Height);

                DrawRef(g, plot, Y(Nominal), Color.FromArgb(150, 150, 150), "nominal " + Nominal.ToString("0") + " V", lo, hi, Nominal);
                DrawRef(g, plot, Y(LowTransfer), Color.FromArgb(200, 60, 60), "battery below " + LowTransfer.ToString("0") + " V", lo, hi, LowTransfer);
                DrawRef(g, plot, Y(HighTransfer), Color.FromArgb(200, 60, 60), "battery above " + HighTransfer.ToString("0") + " V", lo, hi, HighTransfer);

                using (var band = new SolidBrush(Color.FromArgb(70, 40, 110, 200)))
                    foreach (VoltageRow r in rows)
                    {
                        float yTop = Y(r.Max), yBot = Y(r.Min);
                        g.FillRectangle(band, X(r.Time), yTop, bucketW, Math.Max(1f, yBot - yTop));
                    }

                using (var line = new Pen(Color.FromArgb(40, 110, 200), 1.8f))
                using (var dot = new SolidBrush(Color.FromArgb(40, 110, 200)))
                {
                    for (int i = 1; i < rows.Count; i++)
                    {
                        if ((rows[i].Time - rows[i - 1].Time).TotalSeconds > BucketSec * 3) continue;   // gap
                        g.DrawLine(line, X(rows[i - 1].Time) + bucketW / 2, Y(rows[i - 1].Avg),
                                         X(rows[i].Time) + bucketW / 2, Y(rows[i].Avg));
                    }
                    if (rows.Count == 1)
                        g.FillEllipse(dot, X(rows[0].Time) - 2, Y(rows[0].Avg) - 2, 4, 4);
                }

                g.DrawRectangle(axisPen, plot);
            }
        }

        private void DrawRef(Graphics g, Rectangle plot, float y, Color c, string label, double lo, double hi, double v)
        {
            if (double.IsNaN(v) || v < lo || v > hi) return;
            using (var pen = new Pen(c, 1f))
            using (var brush = new SolidBrush(c))
            {
                pen.DashStyle = DashStyle.Dash;
                g.DrawLine(pen, plot.Left, y, plot.Right, y);
                g.DrawString(label, Font, brush, plot.Right - g.MeasureString(label, Font).Width - 4, y - 15);
            }
        }
    }

    // ===================================================================== tab

    /// <summary>"Input voltage" tab: window selector, stats, chart, retention setting, export.</summary>
    internal sealed class VoltagePanel : Panel
    {
        private static readonly string[] WindowNames =
            { "Last 1 hour", "Last 6 hours", "Last 24 hours", "Last 48 hours", "Last 7 days", "Last 30 days", "All stored" };
        private static readonly double[] WindowHours = { 1, 6, 24, 48, 24 * 7, 24 * 30, -1 };

        private readonly VoltageLogger _logger;
        private readonly HistoryStore _store;
        private readonly Action<string> _log;
        private readonly VoltageChart _chart = new VoltageChart();
        private readonly Label _summary = new Label();
        private readonly Label _dbInfo = new Label();
        private readonly ComboBox _window = new ComboBox();
        private readonly NumericUpDown _retention = new NumericUpDown();
        private DateTime _lastReload = DateTime.MinValue;
        private DateTime _lastCleanup = DateTime.MinValue;

        public VoltagePanel(VoltageLogger logger, Action<string> log)
        {
            _logger = logger;
            _store = logger.Store;
            _log = log;
            Dock = DockStyle.Fill;
            BackColor = Color.White;

            // --- row 1: window, stats, export, folder
            var row1 = new Panel();
            row1.Dock = DockStyle.Top;
            row1.Height = 36;

            _window.DropDownStyle = ComboBoxStyle.DropDownList;
            _window.Items.AddRange(WindowNames);
            _window.SelectedIndex = 1;
            _window.SetBounds(8, 6, 120, 24);
            _window.SelectedIndexChanged += delegate { Reload(); };

            _summary.AutoSize = false;
            _summary.SetBounds(140, 9, 400, 22);

            var export = new Button();
            export.Text = "Export CSV...";
            export.UseVisualStyleBackColor = true;
            export.Click += delegate { ExportCsv(); };

            var open = new Button();
            open.Text = "Open data folder";
            open.UseVisualStyleBackColor = true;
            open.Click += delegate
            {
                System.Diagnostics.Process.Start("explorer.exe", "\"" + Path.GetDirectoryName(_store.FilePath) + "\"");
            };

            row1.Controls.Add(_window);
            row1.Controls.Add(_summary);
            row1.Controls.Add(export);
            row1.Controls.Add(open);
            row1.Resize += delegate
            {
                open.SetBounds(row1.Width - 128, 4, 120, 28);
                export.SetBounds(row1.Width - 128 - 108, 4, 100, 28);
                _summary.Width = Math.Max(100, row1.Width - 140 - 240);
            };

            // --- row 2: retention
            var row2 = new Panel();
            row2.Dock = DockStyle.Top;
            row2.Height = 34;

            var keepLbl = new Label();
            keepLbl.Text = "Keep history for";
            keepLbl.AutoSize = true;
            keepLbl.Location = new Point(10, 8);

            _retention.Minimum = 1;
            _retention.Maximum = 3650;
            _retention.Value = Math.Min(3650, Math.Max(1, _store.RetentionDays));
            _retention.SetBounds(112, 5, 64, 24);

            var daysLbl = new Label();
            daysLbl.Text = "days";
            daysLbl.AutoSize = true;
            daysLbl.Location = new Point(180, 8);

            var apply = new Button();
            apply.Text = "Apply && clean up";
            apply.UseVisualStyleBackColor = true;
            apply.SetBounds(220, 3, 130, 28);
            apply.Click += delegate { ApplyRetention(); };

            _dbInfo.AutoSize = false;
            _dbInfo.ForeColor = Color.FromArgb(100, 100, 100);
            _dbInfo.SetBounds(362, 8, 500, 22);

            row2.Controls.Add(keepLbl);
            row2.Controls.Add(_retention);
            row2.Controls.Add(daysLbl);
            row2.Controls.Add(apply);
            row2.Controls.Add(_dbInfo);
            row2.Resize += delegate { _dbInfo.Width = Math.Max(100, row2.Width - 370); };

            _chart.Dock = DockStyle.Fill;

            Controls.Add(_chart);
            Controls.Add(row2);
            Controls.Add(row1);

            _logger.MinuteStored += delegate { Reload(); };
        }

        public void UpdateFrom(UpsSnapshot s)
        {
            if (s.Connected)
            {
                _chart.LowTransfer = UpsSnapshot.NumOr(s.All, "UPS.PowerConverter.Output.LowVoltageTransfer", double.NaN);
                _chart.HighTransfer = UpsSnapshot.NumOr(s.All, "UPS.PowerConverter.Output.HighVoltageTransfer", double.NaN);
                _chart.Nominal = UpsSnapshot.NumOr(s.All, "UPS.Flow[1].ConfigVoltage", 230);
            }

            // The short windows also show the minute in progress; refresh them every poll.
            if (WindowHours[_window.SelectedIndex] > 0 && WindowHours[_window.SelectedIndex] <= 6)
                Reload();
            else if ((DateTime.Now - _lastReload).TotalMinutes >= 1)
                Reload();
        }

        private void GetWindow(out DateTime from, out DateTime to)
        {
            to = DateTime.Now;
            double h = WindowHours[_window.SelectedIndex];
            if (h > 0)
            {
                from = to.AddHours(-h);
            }
            else
            {
                long rows; DateTime oldest;
                _store.Info(out rows, out oldest);
                from = rows > 0 ? oldest : to.AddHours(-1);
            }
        }

        public void Reload()
        {
            _lastReload = DateTime.Now;
            DateTime from, to;
            GetWindow(out from, out to);

            // About one bucket per 2 pixels, in whole minutes.
            int px = Math.Max(100, _chart.PlotArea.Width);
            int bucket = (int)Math.Ceiling((to - from).TotalSeconds / (px / 2.0) / 60.0) * 60;
            if (bucket < 60) bucket = 60;

            List<VoltageRow> rows;
            try { rows = _store.Query(from, to, bucket); }
            catch (InvalidOperationException ex) { _summary.Text = "Database error: " + ex.Message; return; }

            VoltageRow cur = _logger.Current;
            if (cur != null && bucket == 60) rows.Add(cur);

            _chart.Rows = rows;
            _chart.BucketSec = bucket;
            _chart.Start = from;
            _chart.End = to;
            _chart.Invalidate();

            double lo = double.MaxValue, hi = double.MinValue, sum = 0;
            int battMinutes = 0;
            foreach (VoltageRow r in rows)
            {
                lo = Math.Min(lo, r.Min); hi = Math.Max(hi, r.Max); sum += r.Avg;
                if (r.OnBattery) battMinutes++;
            }
            _summary.Text = rows.Count == 0 ? "No data yet"
                : string.Format(CultureInfo.CurrentCulture, "Min {0:0} V   ·   Avg {1:0.0} V   ·   Max {2:0} V{3}",
                    lo, sum / rows.Count, hi, battMinutes > 0 ? "   ·   on battery in " + battMinutes + " interval(s)" : "");
            UpdateDbInfo();
        }

        private void UpdateDbInfo()
        {
            long rows; DateTime oldest;
            _store.Info(out rows, out oldest);
            _dbInfo.Text = rows == 0 ? "Database is empty"
                : string.Format(CultureInfo.CurrentCulture, "Database: {0:N0} minutes stored since {1:g}  ·  {2:0.0} MB",
                    rows, oldest, _store.FileSize / 1048576.0);
        }

        private void ApplyRetention()
        {
            int days = (int)_retention.Value;
            int previous = _store.RetentionDays;
            if (days < previous)
            {
                DateTime cutoff = DateTime.Now.AddDays(-days);
                if (MessageBox.Show(string.Format("Keep only the last {0} days?\n\nAll voltage history before {1:g} will be deleted now.", days, cutoff),
                        "UPS Monitor - confirm", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                {
                    _retention.Value = previous;
                    return;
                }
            }
            _store.RetentionDays = days;
            _log("Voltage history retention set to " + days + " days");
            RunCleanup(true);
            Reload();
        }

        private void RunCleanup(bool always)
        {
            _lastCleanup = DateTime.Now;
            try
            {
                int n = _store.Cleanup(_store.RetentionDays);
                if (n > 0 || always)
                    _log(string.Format("History cleanup: removed {0} minute(s) older than {1} days", n, _store.RetentionDays));
            }
            catch (InvalidOperationException ex)
            {
                _log("History cleanup failed: " + ex.Message);
            }
        }

        private void ExportCsv()
        {
            DateTime from, to;
            GetWindow(out from, out to);
            using (var dlg = new SaveFileDialog())
            {
                dlg.Filter = "CSV files (*.csv)|*.csv";
                dlg.FileName = string.Format(CultureInfo.InvariantCulture, "ups-input-voltage_{0:yyyy-MM-dd_HHmm}_to_{1:yyyy-MM-dd_HHmm}.csv", from, to);
                if (dlg.ShowDialog(this) != DialogResult.OK) return;

                CultureInfo inv = CultureInfo.InvariantCulture;
                var sb = new StringBuilder();
                sb.AppendLine("timestamp,input_v_avg,input_v_min,input_v_max,input_hz,output_v,load_pct,on_battery");
                List<VoltageRow> rows = _store.Query(from, to, 60);
                foreach (VoltageRow r in rows)
                    sb.AppendLine(string.Format(inv, "{0:yyyy-MM-dd HH:mm},{1:0.0},{2:0},{3:0},{4:0.0},{5:0},{6:0},{7}",
                        r.Time, r.Avg, r.Min, r.Max, r.Hz, r.OutV, r.Load, r.OnBattery ? 1 : 0));
                File.WriteAllText(dlg.FileName, sb.ToString());
                _log(string.Format("Exported {0} minute(s) of voltage history to {1}", rows.Count, dlg.FileName));
            }
        }
    }
}
