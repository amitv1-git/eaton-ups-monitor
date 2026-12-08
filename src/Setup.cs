// Setup.exe: single-file installer/uninstaller for Eaton UPS Monitor (runs as administrator).
//   Program files  -> %ProgramFiles%\Eaton UPS Monitor
//   Data           -> %ProgramData%\Eaton UPS Monitor (history database, settings, event log)
//   Windows service "UpsMonitor" (LocalSystem, automatic start, restarts on failure) does the monitoring,
//   so alerts, history, HomeKit and Home Assistant keep working with nobody signed in.
//   The tray app (UpsMonitor.exe without arguments) starts at sign-in and talks to the service.
// The program files are embedded as resources (see build.ps1).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace UpsMonitor.Setup
{
    internal sealed class InstallOptions
    {
        public string Dir, DataDir;
        public bool StartMenu = true, Desktop, TrayAtSignIn = true, Service = true, Firewall = true, Driver, Launch = true,
                    Register = true, RemoveOld = true;
        public string ImportFrom;
    }

    internal static class SetupProgram
    {
        public const string AppName = AppInfo.Name;
        public const string Version = AppInfo.Version;
        public const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\EatonUpsMonitor";
        public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        public const string RunName = "UpsMonitor";
        public const string ExeName = "UpsMonitor.exe";
        public const string ServiceName = "UpsMonitor";
        public static readonly string[] Payload = { "UpsMonitor.exe", "UpsProbe.exe", "README.md", "LICENSE", "switch-to-hid-driver.ps1" };

        // name, protocol, port, program-specific
        public static readonly string[][] Rules =
        {
            new[] { "UPS Monitor - HomeKit (TCP 51826)", "TCP", "51826", "1" },
            new[] { "UPS Monitor - HomeKit discovery (mDNS UDP 5353)", "UDP", "5353", "0" },
            new[] { "UPS Monitor - Home Assistant NUT (TCP 3493)", "TCP", "3493", "1" },
        };

        public static string DefaultDir
        {
            get
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(UninstallKey))
                {
                    string loc = k != null ? k.GetValue("InstallLocation") as string : null;
                    if (!string.IsNullOrEmpty(loc)) return loc;
                }
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), AppName);
            }
        }

        public static string DefaultDataDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), AppName); }
        }

        public static string SelfPath { get { return Assembly.GetExecutingAssembly().Location; } }

        [STAThread]
        private static int Main(string[] args)
        {
            var a = new List<string>(args);
            Func<string, bool> flag = delegate(string f) { return a.Contains(f); };
            Func<string, string> value = delegate(string f) { int i = a.IndexOf(f); return i >= 0 && i + 1 < a.Count ? a[i + 1] : null; };

            bool quiet = flag("--quiet");
            string logFile = value("--log");
            Action<string> fileLog = delegate(string s)
            {
                if (logFile != null) try { File.AppendAllText(logFile, s + Environment.NewLine); } catch (IOException) { }
            };

            if (flag("--uninstall"))
            {
                string dir = value("--dir") ?? Path.GetDirectoryName(SelfPath);
                string dataDir = value("--data-dir") ?? DefaultDataDir;
                if (quiet) return Installer.Uninstall(dir, dataDir, flag("--delete-data"), !flag("--no-service"), fileLog) ? 0 : 1;
                Application.EnableVisualStyles();
                DialogResult go = MessageBox.Show("Remove " + AppName + " (the program and its Windows service)?", AppName + " uninstall",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
                if (go != DialogResult.OK) return 1;
                DialogResult data = MessageBox.Show("Also delete the voltage history and settings\n(Telegram token, HomeKit pairing, Home Assistant login)?\n\n" +
                    "Choose No to keep them in " + dataDir + ".", AppName + " uninstall",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
                var log = new StringBuilder();
                bool ok = Installer.Uninstall(dir, dataDir, data == DialogResult.Yes, true, delegate(string s) { log.AppendLine(s); });
                MessageBox.Show((ok ? AppName + " was removed." : "Uninstall finished with problems:") + "\n\n" + log, AppName + " uninstall",
                    MessageBoxButtons.OK, ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                return ok ? 0 : 1;
            }

            if (quiet)
            {
                bool noShortcuts = flag("--no-shortcuts");
                var o = new InstallOptions
                {
                    Dir = value("--dir") ?? DefaultDir,
                    DataDir = value("--data-dir") ?? DefaultDataDir,
                    StartMenu = !noShortcuts,
                    Desktop = !noShortcuts && flag("--desktop"),
                    TrayAtSignIn = !flag("--no-tray"),
                    Service = !flag("--no-service"),
                    Firewall = !flag("--no-firewall"),
                    Driver = flag("--driver"),
                    Launch = !flag("--no-launch"),
                    Register = !flag("--no-register"),
                    RemoveOld = !flag("--keep-old"),
                    ImportFrom = value("--import"),
                };
                return Installer.Install(o, fileLog) ? 0 : 1;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new SetupForm());
            return 0;
        }

        public static int Run(string exe, string args, out string output)
        {
            var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using (Process p = Process.Start(psi))
            {
                string o = p.StandardOutput.ReadToEnd();
                string e = p.StandardError.ReadToEnd();
                p.WaitForExit();
                output = (o + e).Trim();
                return p.ExitCode;
            }
        }

        public static int Run(string exe, string args) { string o; return Run(exe, args, out o); }
    }

    internal static class Installer
    {
        public static bool Install(InstallOptions o, Action<string> log)
        {
            bool ok = true;
            string dir = Path.GetFullPath(o.Dir), dataDir = Path.GetFullPath(o.DataDir);
            string exe = Path.Combine(dir, SetupProgram.ExeName);
            log("Installing " + SetupProgram.AppName + " " + SetupProgram.Version);
            log("  program: " + dir);
            log("  data:    " + dataDir);

            OldInstall old = o.RemoveOld ? OldInstall.Find(dir) : null;
            if (o.Service) StopService(log);
            StopRunning(o.Service || o.RemoveOld ? null : dir, log);

            // Program files
            Directory.CreateDirectory(dir);
            Assembly asm = Assembly.GetExecutingAssembly();
            foreach (string name in SetupProgram.Payload)
            {
                using (Stream s = asm.GetManifestResourceStream("payload." + name))
                {
                    if (s == null) { log("  missing in installer: " + name); ok = false; continue; }
                    var buf = new MemoryStream();
                    s.CopyTo(buf);
                    WriteWithRetry(Path.Combine(dir, name), buf.ToArray());
                }
            }
            string setupCopy = Path.Combine(dir, "Setup.exe");
            if (!string.Equals(Path.GetFullPath(SetupProgram.SelfPath), setupCopy, StringComparison.OrdinalIgnoreCase))
                WriteWithRetry(setupCopy, File.ReadAllBytes(SetupProgram.SelfPath));
            log("  copied program files");

            // Data folder: the service (SYSTEM) writes it; the tray app of any signed-in user reads it and saves settings.
            Directory.CreateDirectory(Path.Combine(dataDir, "data"));
            try
            {
                var sec = new DirectorySecurity();
                sec.SetAccessRuleProtection(true, false);
                const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
                sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
                sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
                sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify, inherit, PropagationFlags.None, AccessControlType.Allow));
                Directory.SetAccessControl(dataDir, sec);
                // Re-apply inheritance to anything already inside.
                foreach (string f in Directory.GetFiles(dataDir, "*", SearchOption.AllDirectories)) ResetAcl(f);
                foreach (string d in Directory.GetDirectories(dataDir, "*", SearchOption.AllDirectories)) ResetDirAcl(d);
            }
            catch (Exception ex) { log("  could not set data folder permissions: " + ex.Message); ok = false; }

            string importFrom = o.ImportFrom ?? (old != null ? old.Dir : null);
            if (importFrom != null) Import(importFrom, dataDir, exe, log);

            // Windows service
            if (o.Service && !InstallService(exe, log)) ok = false;

            // Firewall
            if (o.Firewall)
            {
                int failures = 0;
                foreach (string[] r in SetupProgram.Rules) SetupProgram.Run("netsh.exe", "advfirewall firewall delete rule name=\"" + r[0] + "\"");
                foreach (string[] r in SetupProgram.Rules)
                {
                    string cmd = "advfirewall firewall add rule name=\"" + r[0] + "\" dir=in action=allow protocol=" + r[1] +
                                 " localport=" + r[2] + " remoteip=localsubnet profile=any" + (r[3] == "1" ? " program=\"" + exe + "\"" : "");
                    if (SetupProgram.Run("netsh.exe", cmd) != 0) failures++;
                }
                if (failures == 0) log("  firewall: allowed TCP 51826, UDP 5353 and TCP 3493 from the local subnet");
                else { log("  firewall: " + failures + " rule(s) failed"); ok = false; }
            }

            if (o.Driver)
            {
                log("  switching the UPS to the Windows HID driver...");
                string output;
                int rc = SetupProgram.Run("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -File \"" + Path.Combine(dir, "switch-to-hid-driver.ps1") + "\"", out output);
                log(rc == 0 ? "  driver switch done" : "  driver switch failed: " + output);
                if (rc != 0) ok = false;
            }

            if (o.StartMenu) Shortcut(CommonStartMenuLink, exe, log);
            if (o.Desktop) Shortcut(CommonDesktopLink, exe, log);

            if (o.TrayAtSignIn || o.Register)
            using (RegistryKey k = Registry.LocalMachine.CreateSubKey(SetupProgram.RunKey))
            {
                if (o.TrayAtSignIn) { k.SetValue(SetupProgram.RunName, "\"" + exe + "\" --tray"); log("  tray icon starts when anyone signs in"); }
                else if (o.Register) k.DeleteValue(SetupProgram.RunName, false);
            }

            if (o.Register)
            {
                using (RegistryKey k = Registry.LocalMachine.CreateSubKey(SetupProgram.UninstallKey))
                {
                    k.SetValue("DisplayName", SetupProgram.AppName);
                    k.SetValue("DisplayVersion", SetupProgram.Version);
                    k.SetValue("Publisher", "eaton-ups-monitor (open source)");
                    k.SetValue("URLInfoAbout", "https://github.com/amitv1-git/eaton-ups-monitor");
                    k.SetValue("InstallLocation", dir);
                    k.SetValue("DataLocation", dataDir);
                    k.SetValue("DisplayIcon", exe);
                    k.SetValue("UninstallString", "\"" + setupCopy + "\" --uninstall");
                    k.SetValue("QuietUninstallString", "\"" + setupCopy + "\" --uninstall --quiet");
                    k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                    k.SetValue("EstimatedSize", (int)(DirSize(dir) / 1024), RegistryValueKind.DWord);
                }
                log("  added to Apps & features (for uninstall)");
            }

            if (old != null) old.Remove(log);

            if (o.Launch)
            {
                // Start the tray app as the signed-in user, not elevated like Setup.
                try { Process.Start(new ProcessStartInfo("explorer.exe", "\"" + exe + "\"") { UseShellExecute = false }); log("  opened UPS Monitor"); }
                catch (Exception ex) { log("  could not open UPS Monitor: " + ex.Message); }
            }
            log(ok ? "Done." : "Finished with problems.");
            return ok;
        }

        public static bool Uninstall(string dir, string dataDir, bool deleteData, bool service, Action<string> log)
        {
            dir = Path.GetFullPath(dir);
            bool ok = true;
            log("Removing " + SetupProgram.AppName + " from " + dir);
            if (service)
            {
                StopService(log);
                if (ServiceExists && IsInside(ServiceExe, dir))
                {
                    string output;
                    if (SetupProgram.Run("sc.exe", "delete " + SetupProgram.ServiceName, out output) == 0) log("  removed the Windows service");
                    else { log("  could not remove the service: " + output); ok = false; }
                }
            }
            StopRunning(dir, log);

            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(SetupProgram.RunKey, true))
            {
                string v = k != null ? k.GetValue(SetupProgram.RunName) as string : null;
                if (v != null && v.IndexOf(dir, StringComparison.OrdinalIgnoreCase) >= 0) { k.DeleteValue(SetupProgram.RunName, false); log("  removed the tray icon from sign-in"); }
            }
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(SetupProgram.RunKey, true))
            {
                string v = k != null ? k.GetValue(SetupProgram.RunName) as string : null;
                if (v != null && v.IndexOf(dir, StringComparison.OrdinalIgnoreCase) >= 0) k.DeleteValue(SetupProgram.RunName, false);
            }
            foreach (string lnk in new[] { CommonStartMenuLink, CommonDesktopLink })
                if (File.Exists(lnk) && IsInside(LinkTarget(lnk), dir)) { File.Delete(lnk); log("  removed shortcut " + Path.GetFileName(lnk)); }

            bool ours = false;
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(SetupProgram.UninstallKey))
                ours = k != null && string.Equals(k.GetValue("InstallLocation") as string, dir, StringComparison.OrdinalIgnoreCase);
            if (ours)
            {
                foreach (string[] r in SetupProgram.Rules) SetupProgram.Run("netsh.exe", "advfirewall firewall delete rule name=\"" + r[0] + "\"");
                log("  removed the firewall rules");
                Registry.LocalMachine.DeleteSubKeyTree(SetupProgram.UninstallKey, false);
            }

            foreach (string name in SetupProgram.Payload)
            {
                string p = Path.Combine(dir, name);
                try { if (File.Exists(p)) File.Delete(p); }
                catch (Exception ex) { log("  could not delete " + name + ": " + ex.Message); ok = false; }
            }
            if (deleteData)
            {
                try
                {
                    if (Directory.Exists(dataDir)) Directory.Delete(dataDir, true);
                    log("  deleted history and settings");
                }
                catch (Exception ex) { log("  could not delete data: " + ex.Message); ok = false; }
            }
            else if (Directory.Exists(dataDir)) log("  kept history and settings in " + dataDir);

            // Setup.exe may be the running program: delete it (and the folder, if empty) once we exit.
            string setup = Path.Combine(dir, "Setup.exe");
            if (string.Equals(Path.GetFullPath(SetupProgram.SelfPath), setup, StringComparison.OrdinalIgnoreCase))
            {
                Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 3 127.0.0.1 >nul & del /f /q \"" + setup + "\" & rmdir \"" + dir + "\"")
                    { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath() });
            }
            else
            {
                try { if (File.Exists(setup)) File.Delete(setup); if (Directory.Exists(dir) && Directory.GetFileSystemEntries(dir).Length == 0) Directory.Delete(dir); }
                catch (Exception ex) { log("  " + ex.Message); }
            }
            log(ok ? "Done." : "Finished with problems.");
            return ok;
        }

        // ------------------------------------------------------------ service

        public static bool ServiceExists
        {
            get
            {
                foreach (ServiceController sc in ServiceController.GetServices())
                    using (sc) if (string.Equals(sc.ServiceName, SetupProgram.ServiceName, StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }
        }

        /// <summary>Executable path the installed service points at, or null.</summary>
        public static string ServiceExe
        {
            get
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + SetupProgram.ServiceName))
                {
                    string p = k != null ? k.GetValue("ImagePath") as string : null;
                    if (p == null) return null;
                    if (p.StartsWith("\"")) { int e = p.IndexOf('"', 1); return e > 1 ? p.Substring(1, e - 1) : null; }
                    int sp = p.IndexOf(" --", StringComparison.Ordinal);
                    return sp > 0 ? p.Substring(0, sp) : p;
                }
            }
        }

        private static void StopService(Action<string> log)
        {
            if (!ServiceExists) return;
            using (var sc = new ServiceController(SetupProgram.ServiceName))
            {
                if (sc.Status == ServiceControllerStatus.Stopped) return;
                try
                {
                    if (sc.Status != ServiceControllerStatus.StopPending) sc.Stop();
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                    log("  stopped the UPS Monitor service");
                }
                catch (Exception ex) { log("  could not stop the service: " + ex.Message); }
            }
            Thread.Sleep(500);
        }

        private static bool InstallService(string exe, Action<string> log)
        {
            string bin = "\"\\\"" + exe + "\\\" --service\"";
            string output;
            int rc = ServiceExists
                ? SetupProgram.Run("sc.exe", "config " + SetupProgram.ServiceName + " binPath= " + bin + " start= auto DisplayName= \"" + SetupProgram.AppName + "\"", out output)
                : SetupProgram.Run("sc.exe", "create " + SetupProgram.ServiceName + " binPath= " + bin + " start= auto DisplayName= \"" + SetupProgram.AppName + "\"", out output);
            if (rc != 0) { log("  could not register the service: " + output); return false; }
            SetupProgram.Run("sc.exe", "description " + SetupProgram.ServiceName + " \"Monitors the Eaton UPS on USB: power alerts, voltage history, Telegram, Apple Home and Home Assistant (NUT).\"");
            SetupProgram.Run("sc.exe", "failure " + SetupProgram.ServiceName + " reset= 86400 actions= restart/5000/restart/10000/restart/60000");
            try
            {
                using (var sc = new ServiceController(SetupProgram.ServiceName))
                {
                    sc.Start();
                    sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
                }
                log("  Windows service \"" + SetupProgram.AppName + "\" installed and running (starts automatically)");
                return true;
            }
            catch (Exception ex)
            {
                log("  service registered but did not start: " + ex.Message);
                return false;
            }
        }

        // ------------------------------------------------------------ the earlier per-user install (1.3 preview)

        internal sealed class OldInstall
        {
            public string Dir;

            public static OldInstall Find(string newDir)
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(SetupProgram.UninstallKey))
                {
                    string loc = k != null ? k.GetValue("InstallLocation") as string : null;
                    if (string.IsNullOrEmpty(loc) || IsInside(loc, newDir) || !Directory.Exists(loc)) return null;
                    return new OldInstall { Dir = loc };
                }
            }

            public void Remove(Action<string> log)
            {
                foreach (string name in SetupProgram.Payload.Concat(new[] { "Setup.exe" }))
                    try { string p = Path.Combine(Dir, name); if (File.Exists(p)) File.Delete(p); } catch (Exception) { }
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(SetupProgram.RunKey, true))
                {
                    string v = k != null ? k.GetValue(SetupProgram.RunName) as string : null;
                    if (v != null && v.IndexOf(Dir, StringComparison.OrdinalIgnoreCase) >= 0) k.DeleteValue(SetupProgram.RunName, false);
                }
                foreach (string lnk in new[] { UserStartMenuLink, UserDesktopLink })
                    if (File.Exists(lnk) && IsInside(LinkTarget(lnk), Dir)) File.Delete(lnk);
                Registry.CurrentUser.DeleteSubKeyTree(SetupProgram.UninstallKey, false);
                log("  removed the earlier per-user install (" + Dir + "); its old data folder is left there as a backup");
            }
        }

        // ------------------------------------------------------------ helpers

        public static string CommonStartMenuLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), SetupProgram.AppName + ".lnk"); } }
        public static string CommonDesktopLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), SetupProgram.AppName + ".lnk"); } }
        public static string UserStartMenuLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), SetupProgram.AppName + ".lnk"); } }
        public static string UserDesktopLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), SetupProgram.AppName + ".lnk"); } }

        /// <summary>Folders of other UpsMonitor copies (running, per-user install, or set to start at sign-in) that hold a history database.</summary>
        public static List<string> FindOtherInstalls(string targetDir)
        {
            var dirs = new List<string>();
            Action<string> addDir = delegate(string d)
            {
                if (d == null || IsInside(d, targetDir) || dirs.Exists(x => string.Equals(x, d, StringComparison.OrdinalIgnoreCase))) return;
                if (File.Exists(Path.Combine(d, "data", "ups-history.db"))) dirs.Add(d);
            };
            Action<string> addExe = delegate(string exePath) { if (!string.IsNullOrEmpty(exePath)) addDir(Path.GetDirectoryName(exePath)); };
            OldInstall old = OldInstall.Find(targetDir);
            if (old != null) addDir(old.Dir);
            foreach (Process p in Process.GetProcessesByName("UpsMonitor"))
            {
                try { addExe(p.MainModule.FileName); } catch (Exception) { }
            }
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(SetupProgram.RunKey))
            {
                string v = k != null ? k.GetValue(SetupProgram.RunName) as string : null;
                if (v != null && v.StartsWith("\"")) { int e = v.IndexOf('"', 1); if (e > 1) addExe(v.Substring(1, e - 1)); }
            }
            return dirs;
        }

        private static void StopRunning(string onlyDir, Action<string> log)
        {
            foreach (Process p in Process.GetProcessesByName("UpsMonitor"))
            {
                string path = null;
                try { path = p.MainModule.FileName; } catch (Exception) { }
                if (onlyDir != null && !IsInside(path, onlyDir)) continue;
                try
                {
                    p.Kill();
                    p.WaitForExit(5000);
                    log("  closed a running UPS Monitor (" + (path ?? "pid " + p.Id) + ")");
                }
                catch (Exception ex) { log("  could not close UPS Monitor: " + ex.Message); }
            }
        }

        private static void Import(string from, string dataDir, string exe, Action<string> log)
        {
            string srcData = Path.Combine(from, "data"), dstData = Path.Combine(dataDir, "data");
            if (File.Exists(Path.Combine(dstData, "ups-history.db"))) { log("  kept the existing history in " + dataDir + " (not importing)"); return; }
            if (!Directory.Exists(srcData)) { log("  nothing to import from " + from); return; }
            Directory.CreateDirectory(dstData);
            foreach (string f in Directory.GetFiles(srcData)) { string d = Path.Combine(dstData, Path.GetFileName(f)); File.Copy(f, d, true); ResetAcl(d); }
            string ev = Path.Combine(from, "ups-events.log"), evDst = Path.Combine(dataDir, "ups-events.log");
            if (File.Exists(ev) && !File.Exists(evDst)) { File.Copy(ev, evDst); ResetAcl(evDst); }
            log("  copied history and settings from " + from);

            // Secrets were encrypted for this Windows user; re-encrypt them so the service can read them.
            string output;
            int rc = SetupProgram.Run(exe, "--migrate-secrets \"" + Path.Combine(dstData, "ups-history.db") + "\"", out output);
            log(rc == 0 ? "  Telegram token, HomeKit keys and NUT password made readable by the service"
                        : "  could not convert the saved secrets: " + output);
        }

        private static void ResetAcl(string file)
        {
            try
            {
                var fs = new FileSecurity();
                fs.SetAccessRuleProtection(false, false);
                File.SetAccessControl(file, fs);
            }
            catch (Exception) { }
        }

        private static void ResetDirAcl(string dir)
        {
            try
            {
                var ds = new DirectorySecurity();
                ds.SetAccessRuleProtection(false, false);
                Directory.SetAccessControl(dir, ds);
            }
            catch (Exception) { }
        }

        internal static bool IsInside(string path, string dir)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(dir)) return false;
            string d = Path.GetFullPath(dir).TrimEnd('\\') + "\\";
            string p = Path.GetFullPath(path).TrimEnd('\\') + "\\";
            return p.StartsWith(d, StringComparison.OrdinalIgnoreCase);
        }

        private static void WriteWithRetry(string path, byte[] data)
        {
            for (int i = 0; ; i++)
            {
                try { File.WriteAllBytes(path, data); return; }
                catch (IOException) { if (i >= 40) throw; Thread.Sleep(250); }
                catch (UnauthorizedAccessException) { if (i >= 40) throw; Thread.Sleep(250); }
            }
        }

        private static long DirSize(string dir)
        {
            long n = 0;
            foreach (string f in Directory.GetFiles(dir)) n += new FileInfo(f).Length;
            return n;
        }

        private static void Shortcut(string lnk, string target, Action<string> log)
        {
            object shell = null, sc = null;
            try
            {
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                shell = Activator.CreateInstance(t);
                sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                Type st = sc.GetType();
                st.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { target });
                st.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { Path.GetDirectoryName(target) });
                st.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { "Monitor the Eaton UPS" });
                st.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { target + ",0" });
                st.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
                log("  created shortcut " + lnk);
            }
            catch (Exception ex) { log("  could not create shortcut " + Path.GetFileName(lnk) + ": " + ex.Message); }
            finally
            {
                if (sc != null) Marshal.FinalReleaseComObject(sc);
                if (shell != null) Marshal.FinalReleaseComObject(shell);
            }
        }

        private static string LinkTarget(string lnk)
        {
            object shell = null, sc = null;
            try
            {
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                shell = Activator.CreateInstance(t);
                sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                return sc.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, sc, null) as string;
            }
            catch (Exception) { return null; }
            finally
            {
                if (sc != null) Marshal.FinalReleaseComObject(sc);
                if (shell != null) Marshal.FinalReleaseComObject(shell);
            }
        }

        /// <summary>True if the UPS is reachable through the Windows HID driver right now.</summary>
        public static bool UpsOnHid()
        {
            try
            {
                using (UpsDevice d = UpsDevice.OpenFirst()) return d != null;
            }
            catch (Exception) { return false; }
        }

        /// <summary>True if Windows has seen an Eaton USB UPS (VID 0463) on this PC.</summary>
        public static bool EatonUsbKnown()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB\VID_0463&PID_FFFF")) return k != null;
            }
            catch (Exception) { return false; }
        }
    }

    internal static class Seq
    {
        public static IEnumerable<string> Concat(this string[] a, string[] b)
        {
            foreach (string s in a) yield return s;
            foreach (string s in b) yield return s;
        }
    }

    internal sealed class SetupForm : Form
    {
        private readonly TextBox _dir = new TextBox();
        private readonly CheckBox _startMenu = new CheckBox(), _desktop = new CheckBox(), _tray = new CheckBox(),
            _firewall = new CheckBox(), _driver = new CheckBox(), _import = new CheckBox(), _launch = new CheckBox();
        private readonly TextBox _log = new TextBox();
        private readonly Button _install = new Button(), _close = new Button(), _browse = new Button();
        private string _importDir;
        private bool _busy;

        public SetupForm()
        {
            Text = SetupProgram.AppName + " Setup";
            Font = new Font("Segoe UI", 9f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(620, 540);
            try { Icon = Icon.ExtractAssociatedIcon(SetupProgram.SelfPath); } catch (Exception) { }

            var header = new Panel { BackColor = Color.FromArgb(30, 120, 70) };
            header.SetBounds(0, 0, 620, 64);
            var title = new Label { Text = SetupProgram.AppName + " " + SetupProgram.Version, ForeColor = Color.White, Font = new Font("Segoe UI Semibold", 15f), AutoSize = true };
            title.Location = new Point(16, 8);
            var sub = new Label { Text = "Installs to Program Files and runs as a Windows service, so monitoring never stops", ForeColor = Color.FromArgb(225, 255, 255, 255), AutoSize = true };
            sub.Location = new Point(18, 38);
            header.Controls.Add(title);
            header.Controls.Add(sub);

            var dirLabel = new Label { Text = "Program folder (data goes to " + SetupProgram.DefaultDataDir + "):", AutoSize = true };
            dirLabel.Location = new Point(16, 80);
            _dir.SetBounds(16, 100, 490, 24);
            _dir.Text = SetupProgram.DefaultDir;
            _browse.Text = "Browse...";
            _browse.SetBounds(514, 99, 90, 26);
            _browse.Click += delegate
            {
                using (var fb = new FolderBrowserDialog { SelectedPath = _dir.Text, Description = "Choose the program folder" })
                    if (fb.ShowDialog(this) == DialogResult.OK) _dir.Text = Path.Combine(fb.SelectedPath, SetupProgram.AppName);
            };

            int y = 136;
            Check(_startMenu, "Start menu shortcut", true, ref y);
            Check(_desktop, "Desktop shortcut", false, ref y);
            Check(_tray, "Show the tray icon when anyone signs in", true, ref y);
            Check(_firewall, "Allow Apple Home and Home Assistant through the firewall (local network only)", true, ref y);
            if (Installer.UpsOnHid())
                Check(_driver, "UPS found on the Windows HID driver - no driver change needed", false, ref y);
            else
                Check(_driver, "Switch the UPS to the Windows HID driver (removes Eaton's driver)", Installer.EatonUsbKnown(), ref y);
            _driver.Enabled = !_driver.Text.StartsWith("UPS found");
            Check(_import, "", true, ref y);
            Check(_launch, "Open UPS Monitor when done", true, ref y);

            List<string> others;
            try { others = Installer.FindOtherInstalls(_dir.Text); } catch (Exception) { others = new List<string>(); }
            _importDir = others.Count > 0 ? others[0] : null;
            bool haveData = File.Exists(Path.Combine(SetupProgram.DefaultDataDir, "data", "ups-history.db"));
            _import.Visible = _importDir != null && !haveData;
            _import.Text = _importDir != null ? "Move history and settings from " + _importDir : "";

            _log.Multiline = true;
            _log.ReadOnly = true;
            _log.ScrollBars = ScrollBars.Vertical;
            _log.BackColor = Color.White;
            _log.Font = new Font("Consolas", 8.5f);
            _log.SetBounds(16, y + 6, 588, 490 - y - 6);
            _log.Text = "UPS Monitor runs as the Windows service \"" + SetupProgram.AppName + "\". The tray app shows the dashboard" + Environment.NewLine +
                        "and connects to it. Any running UPS Monitor is closed first; existing history and settings are kept." + Environment.NewLine;

            _install.Text = "Install";
            _install.SetBounds(418, 502, 90, 28);
            _install.Click += delegate { DoInstall(); };
            _close.Text = "Close";
            _close.SetBounds(514, 502, 90, 28);
            _close.Click += delegate { Close(); };
            AcceptButton = _install;

            Controls.AddRange(new Control[] { header, dirLabel, _dir, _browse, _startMenu, _desktop, _tray, _firewall, _driver, _import, _launch, _log, _install, _close });
        }

        private void Check(CheckBox c, string text, bool on, ref int y)
        {
            c.Text = text;
            c.Checked = on;
            c.SetBounds(16, y, 590, 22);
            y += 25;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_busy) e.Cancel = true;
            base.OnFormClosing(e);
        }

        private void Log(string s)
        {
            if (InvokeRequired) { BeginInvoke(new Action<string>(Log), s); return; }
            _log.AppendText(s + Environment.NewLine);
        }

        private void DoInstall()
        {
            string dir = _dir.Text.Trim();
            try { dir = Path.GetFullPath(dir); }
            catch (Exception) { MessageBox.Show(this, "That is not a valid folder.", Text); return; }
            var o = new InstallOptions
            {
                Dir = dir,
                DataDir = SetupProgram.DefaultDataDir,
                StartMenu = _startMenu.Checked,
                Desktop = _desktop.Checked,
                TrayAtSignIn = _tray.Checked,
                Firewall = _firewall.Checked,
                Driver = _driver.Enabled && _driver.Checked,
                Launch = _launch.Checked,
                ImportFrom = _import.Visible && _import.Checked ? _importDir : null,
                RemoveOld = !_import.Visible || _import.Checked,
            };
            _busy = true;
            foreach (Control c in Controls) if (c != _log) c.Enabled = false;
            _log.Clear();
            new Thread(delegate()
            {
                bool ok;
                try { ok = Installer.Install(o, Log); }
                catch (Exception ex) { Log("Error: " + ex.Message); ok = false; }
                BeginInvoke(new Action(delegate
                {
                    _busy = false;
                    _close.Enabled = true;
                    _install.Text = ok ? "Installed" : "Install";
                    _install.Enabled = !ok;
                    if (!ok) foreach (Control c in Controls) c.Enabled = true;
                    AcceptButton = _close;
                    _close.Focus();
                }));
            }) { IsBackground = true }.Start();
        }
    }
}
