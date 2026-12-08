// Telegram alerts: sends UPS events (power failure, power restored, low battery, ...)
// to a chat through a Telegram bot you create with @BotFather.
//  - Settings live in the history database's settings table. The bot token is encrypted
//    with Windows DPAPI (current user), so the database file alone doesn't reveal it.
//  - Messages are sent on a background thread. If the network is down (common during a
//    power cut when the router isn't on the UPS), they are retried for up to 12 hours and
//    delivered with the time the event actually happened.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace UpsMonitor
{
    /// <summary>Kinds of events that can be sent; each can be switched on or off.</summary>
    internal enum AlertKind { PowerFailure, PowerRestored, LowBattery, Other }

    internal sealed class TelegramSettings
    {
        public bool Enabled;
        public string Token = "";
        public string ChatId = "";
        public bool PowerFailure = true, PowerRestored = true, LowBattery = true, Other = true;

        public bool Wants(AlertKind kind)
        {
            switch (kind)
            {
                case AlertKind.PowerFailure: return PowerFailure;
                case AlertKind.PowerRestored: return PowerRestored;
                case AlertKind.LowBattery: return LowBattery;
                default: return Other;
            }
        }

        public bool Complete { get { return Token.Length > 0 && ChatId.Length > 0; } }

        public static TelegramSettings Load(HistoryStore store)
        {
            var s = new TelegramSettings();
            s.Enabled = store.GetSetting("tg_enabled", "0") == "1";
            s.Token = Unprotect(store.GetSetting("tg_token", ""));
            s.ChatId = store.GetSetting("tg_chat", "");
            s.PowerFailure = store.GetSetting("tg_power_failure", "1") == "1";
            s.PowerRestored = store.GetSetting("tg_power_restored", "1") == "1";
            s.LowBattery = store.GetSetting("tg_low_battery", "1") == "1";
            s.Other = store.GetSetting("tg_other", "1") == "1";
            return s;
        }

        public void Save(HistoryStore store)
        {
            store.SetSetting("tg_enabled", Enabled ? "1" : "0");
            store.SetSetting("tg_token", Protect(Token));
            store.SetSetting("tg_chat", ChatId);
            store.SetSetting("tg_power_failure", PowerFailure ? "1" : "0");
            store.SetSetting("tg_power_restored", PowerRestored ? "1" : "0");
            store.SetSetting("tg_low_battery", LowBattery ? "1" : "0");
            store.SetSetting("tg_other", Other ? "1" : "0");
        }

        public TelegramSettings Clone() { return (TelegramSettings)MemberwiseClone(); }

        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("UpsMonitor.Telegram");

        private static string Protect(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return "";
            byte[] enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(enc);
        }

        private static string Unprotect(string stored)
        {
            if (string.IsNullOrEmpty(stored)) return "";
            try
            {
                byte[] dec = ProtectedData.Unprotect(Convert.FromBase64String(stored), Entropy, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(dec);
            }
            catch (Exception) { return ""; }   // different Windows user, or corrupted value
        }
    }

    /// <summary>Minimal Telegram Bot API client (sendMessage, getMe, getUpdates).</summary>
    internal static class TelegramApi
    {
        static TelegramApi()
        {
            // .NET Framework 4.x may default to TLS 1.0, which api.telegram.org rejects.
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;   // TLS 1.2
        }

        /// <summary>Calls a Bot API method; returns the "result" object, or throws with Telegram's description.</summary>
        public static object Call(string token, string method, Dictionary<string, string> args)
        {
            string url = "https://api.telegram.org/bot" + token + "/" + method;
            var body = new StringBuilder();
            if (args != null)
                foreach (KeyValuePair<string, string> a in args)
                {
                    if (body.Length > 0) body.Append('&');
                    body.Append(Uri.EscapeDataString(a.Key)).Append('=').Append(Uri.EscapeDataString(a.Value));
                }
            byte[] data = Encoding.UTF8.GetBytes(body.ToString());

            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.ContentType = "application/x-www-form-urlencoded";
            req.Timeout = 15000;
            req.ReadWriteTimeout = 15000;
            req.ContentLength = data.Length;

            string json;
            try
            {
                using (Stream s = req.GetRequestStream()) s.Write(data, 0, data.Length);
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var r = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    json = r.ReadToEnd();
            }
            catch (WebException ex)
            {
                // Telegram answers errors (bad token, unknown chat, ...) with a JSON description.
                if (ex.Response == null) throw new IOException("Network error: " + ex.Message);
                using (var r = new StreamReader(ex.Response.GetResponseStream(), Encoding.UTF8))
                    json = r.ReadToEnd();
            }

            var parsed = new JavaScriptSerializer().DeserializeObject(json) as Dictionary<string, object>;
            if (parsed == null) throw new IOException("Unexpected reply from Telegram");
            object ok;
            if (parsed.TryGetValue("ok", out ok) && ok is bool && (bool)ok)
            {
                object result;
                parsed.TryGetValue("result", out result);
                return result;
            }
            object desc;
            parsed.TryGetValue("description", out desc);
            throw new InvalidOperationException("Telegram: " + (desc ?? "request failed"));
        }

        public static void SendMessage(string token, string chatId, string text)
        {
            var args = new Dictionary<string, string>();
            args["chat_id"] = chatId;
            args["text"] = text;
            Call(token, "sendMessage", args);
        }

        public static string BotName(string token)
        {
            var me = Call(token, "getMe", null) as Dictionary<string, object>;
            object u;
            return me != null && me.TryGetValue("username", out u) ? "@" + u : "bot";
        }

        /// <summary>Chats that recently messaged the bot, newest first: (chat id, display name).</summary>
        public static List<KeyValuePair<string, string>> RecentChats(string token)
        {
            var found = new List<KeyValuePair<string, string>>();
            var seen = new HashSet<string>();
            var updates = Call(token, "getUpdates", null) as object[];
            if (updates == null) return found;
            for (int i = updates.Length - 1; i >= 0; i--)
            {
                var u = updates[i] as Dictionary<string, object>;
                if (u == null) continue;
                Dictionary<string, object> msg = null;
                foreach (string k in new[] { "message", "channel_post", "my_chat_member" })
                {
                    object m;
                    if (u.TryGetValue(k, out m) && m is Dictionary<string, object>) { msg = (Dictionary<string, object>)m; break; }
                }
                if (msg == null) continue;
                object chatObj;
                var chat = msg.TryGetValue("chat", out chatObj) ? chatObj as Dictionary<string, object> : null;
                if (chat == null) continue;
                object idObj;
                if (!chat.TryGetValue("id", out idObj)) continue;
                string id = Convert.ToString(idObj, System.Globalization.CultureInfo.InvariantCulture);
                if (!seen.Add(id)) continue;
                object title, first, last, user;
                string name = chat.TryGetValue("title", out title) ? Convert.ToString(title)
                            : ((chat.TryGetValue("first_name", out first) ? Convert.ToString(first) : "") + " " +
                               (chat.TryGetValue("last_name", out last) ? Convert.ToString(last) : "")).Trim();
                if (chat.TryGetValue("username", out user)) name += " (@" + user + ")";
                found.Add(new KeyValuePair<string, string>(id, name.Trim()));
            }
            return found;
        }
    }

    /// <summary>Queues alerts and delivers them on a background thread, retrying while offline.</summary>
    internal sealed class TelegramNotifier : IDisposable
    {
        private static readonly TimeSpan GiveUpAfter = TimeSpan.FromHours(12);

        private sealed class Pending { public DateTime Time; public string Text; public bool Reported; }

        private readonly Queue<Pending> _queue = new Queue<Pending>();
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly Action<string> _log;   // called on the worker thread
        private readonly Thread _worker;
        private volatile bool _stop;
        private TelegramSettings _settings;

        public TelegramNotifier(TelegramSettings settings, Action<string> log)
        {
            _settings = settings;
            _log = log;
            _worker = new Thread(Run);
            _worker.IsBackground = true;
            _worker.Name = "Telegram";
            _worker.Start();
        }

        public TelegramSettings Settings
        {
            get { lock (_queue) return _settings.Clone(); }
            set { lock (_queue) _settings = value.Clone(); _wake.Set(); }
        }

        /// <summary>Queues an alert if Telegram is enabled and this kind is switched on.</summary>
        public void Alert(AlertKind kind, string text)
        {
            lock (_queue)
            {
                if (!_settings.Enabled || !_settings.Complete || !_settings.Wants(kind)) return;
                _queue.Enqueue(new Pending { Time = DateTime.Now, Text = text });
            }
            _wake.Set();
        }

        public int PendingCount { get { lock (_queue) return _queue.Count; } }

        private void Run()
        {
            int delayMs = 0;
            while (!_stop)
            {
                if (delayMs > 0) _wake.WaitOne(delayMs);
                else if (PendingCount == 0) _wake.WaitOne();
                if (_stop) return;

                Pending p;
                TelegramSettings s;
                lock (_queue)
                {
                    if (_queue.Count == 0) { delayMs = 0; continue; }
                    p = _queue.Peek();
                    s = _settings.Clone();
                }

                if (DateTime.Now - p.Time > GiveUpAfter || !s.Complete)
                {
                    lock (_queue) _queue.Dequeue();
                    _log("Telegram: dropped an alert that could not be sent for " + (int)GiveUpAfter.TotalHours + " hours");
                    continue;
                }

                string text = p.Text;
                if (DateTime.Now - p.Time > TimeSpan.FromMinutes(1))
                    text += "\n(delayed - happened at " + p.Time.ToString("yyyy-MM-dd HH:mm:ss") + ")";
                try
                {
                    TelegramApi.SendMessage(s.Token, s.ChatId, text);
                    lock (_queue) _queue.Dequeue();
                    if (p.Reported) _log("Telegram: delayed alert delivered");
                    delayMs = 0;
                }
                catch (Exception ex)
                {
                    if (ex is InvalidOperationException)
                    {
                        // Telegram rejected it (bad token / chat): retrying won't help.
                        lock (_queue) _queue.Dequeue();
                        _log("Telegram alert not sent - " + ex.Message);
                        delayMs = 0;
                    }
                    else
                    {
                        if (!p.Reported) { p.Reported = true; _log("Telegram: can't reach Telegram, will keep retrying (" + ex.Message + ")"); }
                        delayMs = 30000;
                    }
                }
            }
        }

        public void Dispose()
        {
            _stop = true;
            _wake.Set();
        }
    }

    /// <summary>Settings dialog: bot token, chat ID (with auto-detect), which events, test message.</summary>
    internal sealed class TelegramSettingsForm : Form
    {
        private readonly CheckBox _enabled = new CheckBox();
        private readonly TextBox _token = new TextBox();
        private readonly TextBox _chat = new TextBox();
        private readonly CheckBox _cFail = new CheckBox(), _cRestore = new CheckBox(), _cLow = new CheckBox(), _cOther = new CheckBox();
        private readonly Label _status = new Label();
        private readonly Button _find = new Button(), _test = new Button();

        public TelegramSettings Result { get; private set; }

        public TelegramSettingsForm(TelegramSettings current)
        {
            Text = "Telegram alerts";
            Font = new Font("Segoe UI", 9f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(520, 430);
            ShowInTaskbar = false;

            var help = new Label();
            help.SetBounds(16, 12, 488, 78);
            help.Text = "1. In Telegram, message @BotFather, send /newbot and copy the token it gives you.\n" +
                        "2. Paste the token below, then open your new bot and send it any message (e.g. /start).\n" +
                        "3. Click \"Find chat ID\", then \"Send test message\".\n" +
                        "The token is stored encrypted for your Windows user.";

            _enabled.Text = "Send UPS alerts to Telegram";
            _enabled.SetBounds(16, 96, 300, 22);
            _enabled.Font = new Font("Segoe UI Semibold", 9.5f);

            var lt = new Label { Text = "Bot token:" };
            lt.SetBounds(16, 130, 80, 20);
            _token.SetBounds(100, 127, 404, 23);
            _token.UseSystemPasswordChar = true;
            var show = new CheckBox { Text = "Show" };
            show.SetBounds(100, 153, 80, 20);
            show.CheckedChanged += delegate { _token.UseSystemPasswordChar = !show.Checked; };

            var lc = new Label { Text = "Chat ID:" };
            lc.SetBounds(16, 183, 80, 20);
            _chat.SetBounds(100, 180, 220, 23);
            _find.Text = "Find chat ID";
            _find.SetBounds(330, 179, 174, 26);
            _find.Click += delegate { FindChat(); };

            var box = new GroupBox { Text = "Send these events" };
            box.SetBounds(16, 216, 488, 110);
            _cFail.Text = "Power failure (running on battery)";
            _cFail.SetBounds(14, 22, 460, 20);
            _cRestore.Text = "Power restored (with how long the outage lasted)";
            _cRestore.SetBounds(14, 44, 460, 20);
            _cLow.Text = "Battery low";
            _cLow.SetBounds(14, 66, 460, 20);
            _cOther.Text = "Other alarms: overload, fault, replace battery, over-temperature, USB lost";
            _cOther.SetBounds(14, 88, 470, 20);
            box.Controls.AddRange(new Control[] { _cFail, _cRestore, _cLow, _cOther });
            box.Height = 116;

            _test.Text = "Send test message";
            _test.SetBounds(16, 340, 160, 28);
            _test.Click += delegate { SendTest(); };
            _status.SetBounds(186, 340, 318, 40);
            _status.ForeColor = Color.FromArgb(80, 80, 80);

            var ok = new Button { Text = "Save", DialogResult = DialogResult.OK };
            ok.SetBounds(318, 390, 90, 28);
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
            cancel.SetBounds(414, 390, 90, 28);
            AcceptButton = ok;
            CancelButton = cancel;

            Controls.AddRange(new Control[] { help, _enabled, lt, _token, show, lc, _chat, _find, box, _test, _status, ok, cancel });

            _enabled.Checked = current.Enabled;
            _token.Text = current.Token;
            _chat.Text = current.ChatId;
            _cFail.Checked = current.PowerFailure;
            _cRestore.Checked = current.PowerRestored;
            _cLow.Checked = current.LowBattery;
            _cOther.Checked = current.Other;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (DialogResult == DialogResult.OK)
            {
                TelegramSettings s = Collect();
                if (s.Enabled && !s.Complete)
                {
                    MessageBox.Show(this, "Enter both the bot token and the chat ID, or untick \"Send UPS alerts to Telegram\".",
                        Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    e.Cancel = true;
                    return;
                }
                Result = s;
            }
            base.OnFormClosing(e);
        }

        private TelegramSettings Collect()
        {
            var s = new TelegramSettings();
            s.Enabled = _enabled.Checked;
            s.Token = _token.Text.Trim();
            s.ChatId = _chat.Text.Trim();
            s.PowerFailure = _cFail.Checked;
            s.PowerRestored = _cRestore.Checked;
            s.LowBattery = _cLow.Checked;
            s.Other = _cOther.Checked;
            return s;
        }

        /// <summary>Runs a Telegram call off the UI thread, then shows the outcome in the status label.</summary>
        private void RunAsync(string busyText, Func<string> work, Action<string> onSuccess)
        {
            _status.Text = busyText;
            _find.Enabled = _test.Enabled = false;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string result = null, error = null;
                try { result = work(); }
                catch (Exception ex) { error = ex.Message; }
                try
                {
                    BeginInvoke(new Action(delegate
                    {
                        _find.Enabled = _test.Enabled = true;
                        if (error != null) { _status.ForeColor = Color.FromArgb(190, 30, 30); _status.Text = error; }
                        else { _status.ForeColor = Color.FromArgb(30, 130, 60); onSuccess(result); }
                    }));
                }
                catch (InvalidOperationException) { }   // dialog already closed
            });
        }

        private void FindChat()
        {
            string token = _token.Text.Trim();
            if (token.Length == 0) { _status.Text = "Paste the bot token first."; return; }
            List<KeyValuePair<string, string>> chats = null;
            RunAsync("Asking Telegram...", delegate
            {
                chats = TelegramApi.RecentChats(token);
                return chats.Count == 0 ? null : chats[0].Key;
            }, delegate(string id)
            {
                if (id == null)
                {
                    _status.ForeColor = Color.FromArgb(190, 30, 30);
                    _status.Text = "No messages yet. Open your bot in Telegram, send it /start, then try again.";
                    return;
                }
                _chat.Text = id;
                _status.Text = "Found chat: " + chats[0].Value + (chats.Count > 1 ? " (newest of " + chats.Count + ")" : "");
            });
        }

        private void SendTest()
        {
            TelegramSettings s = Collect();
            if (!s.Complete) { _status.Text = "Enter the bot token and chat ID first."; return; }
            RunAsync("Sending...", delegate
            {
                TelegramApi.SendMessage(s.Token, s.ChatId, "✅ UPS Monitor on " + Environment.MachineName + ": test message. Alerts will arrive here.");
                return TelegramApi.BotName(s.Token);
            }, delegate(string bot) { _status.Text = "Sent via " + bot + ". Check Telegram."; });
        }
    }
}
