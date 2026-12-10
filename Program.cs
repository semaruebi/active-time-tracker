using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ActiveTimeTracker
{
    static class Program
    {
        // ---------------- Win32 ----------------
        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", SetLastError = true)]
        static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [StructLayout(LayoutKind.Sequential)]
        struct LASTINPUTINFO
        {
            public uint cbSize;
            public uint dwTime;
        }

        [DllImport("user32.dll")]
        static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

        // ---------------- Names ----------------
        const string AppFsp = "Fender Studio Pro";
        const string AppCsp = "CLIP STUDIO PAINT";
        const string AppChrome = "Google Chrome";
        const string CatPlugin = "プラグイン（単体）";
        const string AppGenshin = "原神";
        const string AppStarRail = "崩壊：スターレイル";
        const string AppZzz = "ゼンレスゾーンゼロ";
        const string AppEndfield = "アークナイツエンドフィールド";
        const string NoSub = "-";

        static readonly string[] MajorApps = new string[] { AppFsp, AppCsp, AppGenshin, AppStarRail, AppZzz, AppEndfield };
        static readonly HashSet<string> Games = new HashSet<string>(new string[] { AppGenshin, AppStarRail, AppZzz, AppEndfield });
        static readonly HashSet<string> SkipProcesses = new HashSet<string>(new string[] { "LockApp", "LogonUI", "TextInputHost", "ActiveTimeTracker", "Idle" });

        static readonly Dictionary<string, string> PluginProcesses = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "Pianoverse", "Pianoverse" },
            { "Kontakt 8", "Kontakt 8" },
            { "Kontakt", "Kontakt" },
            { "AmpliTube 5", "AmpliTube 5" },
            { "MODO BASS 2", "MODO BASS 2" },
            { "MODO DRUM", "MODO DRUM" },
            { "Philharmonik 2", "Miroslav Philharmonik 2" },
            { "Vital", "Vital" },
            { "SynthMaster2", "SynthMaster 2" },
            { "SynthMaster 2", "SynthMaster 2" },
            { "VoiSona Song", "VoiSona Song" },
            { "Scaler 3", "Scaler 3" },
        };

        static readonly Dictionary<string, string> FriendlyNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "chrome", "Google Chrome" },
            { "msedge", "Microsoft Edge" },
            { "firefox", "Firefox" },
            { "explorer", "エクスプローラー" },
            { "Discord", "Discord" },
            { "Spotify", "Spotify" },
            { "Notion", "Notion" },
            { "Code", "Visual Studio Code" },
            { "WindowsTerminal", "ターミナル" },
            { "CLIPStudio", "CLIP STUDIO（ランチャー）" },
            { "steam", "Steam" },
            { "obs64", "OBS Studio" },
            { "Spark", "Spark（Positive Grid）" },
        };

        // ---------------- Settings (changeable from the dashboard) ----------------
        static int IdleStopSec = 60;          // stop counting after this many seconds without input (all apps)
        static bool IdleStopEnabled = true;
        static List<KeyValuePair<string, string>> SiteRules = DefaultSiteRules();

        // User-defined detection rules: display name | exe names (comma separated) [| DAW]
        class AppRule
        {
            public string Name;
            public List<string> Exes = new List<string>();
            public bool Daw;
        }
        static List<AppRule> AppRules = new List<AppRule>();

        static string NormalizeExe(string s)
        {
            s = s.Trim();
            if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s = s.Substring(0, s.Length - 4);
            return s.Trim();
        }

        static AppRule ParseAppRule(string v)
        {
            string[] parts = v.Split('|');
            if (parts.Length < 2) return null;
            AppRule r = new AppRule();
            r.Name = parts[0].Trim();
            if (r.Name == "") return null;
            foreach (string e in parts[1].Split(','))
            {
                string n = NormalizeExe(e);
                if (n != "") r.Exes.Add(n);
            }
            if (r.Exes.Count == 0) return null;
            if (parts.Length >= 3 && parts[2].Trim().Equals("DAW", StringComparison.OrdinalIgnoreCase)) r.Daw = true;
            return r;
        }

        static string AppRuleToLine(AppRule r)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(r.Name).Append("|");
            for (int i = 0; i < r.Exes.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append(r.Exes[i]);
            }
            if (r.Daw) sb.Append("|DAW");
            return sb.ToString();
        }

        static AppRule MatchAppRule(string pname)
        {
            foreach (AppRule r in AppRules)
                foreach (string ex in r.Exes)
                    if (Eq(pname, ex)) return r;
            return null;
        }

        static List<string> DawCustomCategories()
        {
            List<string> names = new List<string>();
            foreach (AppRule r in AppRules)
                if (r.Daw && r.Name != AppFsp && r.Name != CatPlugin && !names.Contains(r.Name)) names.Add(r.Name);
            return names;
        }

        static bool IsMajorCategory(string name)
        {
            if (name == AppFsp || name == AppCsp || name == AppChrome || name == CatPlugin
                || name == AppGenshin || name == AppStarRail || name == AppZzz || name == AppEndfield) return true;
            foreach (AppRule r in AppRules) if (r.Name == name) return true;
            return false;
        }

        // Minor categories under 5 minutes are folded into one "misc" entry;
        // the folded apps stay visible as its sub rows. Raw data is untouched.
        static List<CatAgg> GroupMiscCats(List<CatAgg> cats)
        {
            List<CatAgg> kept = new List<CatAgg>();
            CatAgg misc = null;
            foreach (CatAgg c in cats)
            {
                if (!IsMajorCategory(c.Name) && c.Total < 300)
                {
                    if (misc == null) { misc = new CatAgg(); misc.Name = "その他"; }
                    misc.Subs[c.Name] = c.Total;
                    misc.Total += c.Total;
                }
                else kept.Add(c);
            }
            if (misc != null) kept.Add(misc);
            return kept;
        }

        static List<KeyValuePair<string, string>> DefaultSiteRules()
        {
            List<KeyValuePair<string, string>> list = new List<KeyValuePair<string, string>>();
            list.Add(new KeyValuePair<string, string>("x.com", "X"));
            list.Add(new KeyValuePair<string, string>("twitter.com", "X"));
            list.Add(new KeyValuePair<string, string>("muse.ai", "Muse"));
            list.Add(new KeyValuePair<string, string>("youtube.com", "YouTube"));
            list.Add(new KeyValuePair<string, string>("youtu.be", "YouTube"));
            list.Add(new KeyValuePair<string, string>("twitch.tv", "Twitch"));
            return list;
        }

        static string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ActiveTimeTracker");
        static string DataFile = Path.Combine(DataDir, "times.tsv");
        static string LegacyFile = Path.Combine(DataDir, "times.csv");
        static string SettingsFile = Path.Combine(DataDir, "settings.txt");

        // ---------------- Online update ----------------
        const string CurrentVersion = "1.1.1";
        const string UpdateManifestUrl = "https://raw.githubusercontent.com/semaruebi/active-time-tracker/main/version.json";
        static string UpdateDir = Path.Combine(DataDir, "update");
        static string UpdateLogFile = Path.Combine(DataDir, "update.log");
        static bool UpdateInProgress = false;
        static Form SyncForm;
        static System.Windows.Forms.Timer UpdateTimer;

        // Data[yyyy-MM-dd][category][subcategory] = seconds
        static Dictionary<string, Dictionary<string, Dictionary<string, long>>> Data =
            new Dictionary<string, Dictionary<string, Dictionary<string, long>>>();

        static Dictionary<string, string> FriendlyCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        static NotifyIcon Tray;
        static System.Windows.Forms.Timer TickTimer;
        static uint LastPid = 0;
        static string LastProcessName = "";
        static string CurrentFgName = "(なし)";
        static string LastTooltip = "";
        static int SaveCounter = 0;
        static int ServerPort = 0;

        // Chrome URL cache (re-read when the window or its title changes, or every 10 s)
        static IntPtr UrlHwnd = IntPtr.Zero;
        static string UrlTitle = null;
        static string UrlValue = null;
        static DateTime UrlReadAt = DateTime.MinValue;

        [STAThread]
        static void Main()
        {
            bool createdNew;
            Mutex mtx = new Mutex(true, "ActiveTimeTracker_SingleInstance_Mutex", out createdNew);
            if (!createdNew) return;

            try { Directory.CreateDirectory(DataDir); } catch { }
            LoadSettings();
            LoadData();
            EnsureStartupRegistration();

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            Tray = new NotifyIcon();
            Tray.Icon = LoadTrayIcon();
            Tray.Text = "ActiveTimeTracker";
            Tray.Visible = true;

            ContextMenu menu = new ContextMenu();
            menu.MenuItems.Add("ダッシュボードを開く", delegate { OpenDashboard(); });
            menu.MenuItems.Add("データフォルダを開く", delegate { try { Process.Start(DataDir); } catch { } });
            menu.MenuItems.Add("更新を確認（現在 v" + CurrentVersion + "）", delegate { ThreadPool.QueueUserWorkItem(delegate { CheckForUpdates(true); }); });
            menu.MenuItems.Add("-");
            menu.MenuItems.Add("終了", delegate { SaveData(); Tray.Visible = false; Application.Exit(); });
            Tray.ContextMenu = menu;
            Tray.MouseClick += delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) OpenDashboard();
            };

            TickTimer = new System.Windows.Forms.Timer();
            TickTimer.Interval = 1000;
            TickTimer.Tick += OnTick;
            TickTimer.Start();

            StartServer();

            SyncForm = new Form();
            IntPtr dummyHandle = SyncForm.Handle;

            ThreadPool.QueueUserWorkItem(delegate
            {
                try { Thread.Sleep(45000); CheckForUpdates(false); } catch { }
            });
            UpdateTimer = new System.Windows.Forms.Timer();
            UpdateTimer.Interval = 6 * 60 * 60 * 1000;
            UpdateTimer.Tick += delegate { ThreadPool.QueueUserWorkItem(delegate { CheckForUpdates(false); }); };
            UpdateTimer.Start();

            Application.Run();
            GC.KeepAlive(mtx);
        }

        static Icon LoadTrayIcon()
        {
            try
            {
                string p = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "icon.ico");
                if (File.Exists(p)) return new Icon(p);
            }
            catch { }
            return SystemIcons.Application;
        }

        static void EnsureStartupRegistration()
        {
            try
            {
                string want = "\"" + Application.ExecutablePath + "\"";
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (key != null)
                    {
                        object cur = key.GetValue("ActiveTimeTracker");
                        if (cur == null || !want.Equals(cur.ToString()))
                            key.SetValue("ActiveTimeTracker", want);
                    }
                }
            }
            catch { }
        }

        static void OpenDashboard()
        {
            if (ServerPort == 0) return;
            try { Process.Start("http://127.0.0.1:" + ServerPort + "/"); } catch { }
        }

        // ---------------- Online update (implementation) ----------------
        static void LogUpdate(string msg)
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                File.AppendAllText(UpdateLogFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + msg + "\r\n", Encoding.UTF8);
            }
            catch { }
        }

        static void Balloon(string title, string text)
        {
            try
            {
                if (Tray != null) Tray.ShowBalloonTip(6000, title, text, ToolTipIcon.Info);
            }
            catch { }
        }

        static string JsonGet(string json, string key)
        {
            try
            {
                string pat = "\"" + key + "\"";
                int i = json.IndexOf(pat, StringComparison.Ordinal);
                if (i < 0) return null;
                int c = json.IndexOf(':', i + pat.Length);
                if (c < 0) return null;
                int q1 = json.IndexOf('"', c + 1);
                if (q1 < 0) return null;
                StringBuilder sb = new StringBuilder();
                for (int j = q1 + 1; j < json.Length; j++)
                {
                    char ch = json[j];
                    if (ch == '\\' && j + 1 < json.Length) { sb.Append(json[j + 1]); j++; continue; }
                    if (ch == '"') return sb.ToString();
                    sb.Append(ch);
                }
                return null;
            }
            catch { return null; }
        }

        static int CompareVersions(string a, string b)
        {
            string[] pa = (a ?? "").Split('.');
            string[] pb = (b ?? "").Split('.');
            int n = Math.Max(pa.Length, pb.Length);
            for (int i = 0; i < n; i++)
            {
                int va = 0, vb = 0;
                if (i < pa.Length) int.TryParse(pa[i], out va);
                if (i < pb.Length) int.TryParse(pb[i], out vb);
                if (va != vb) return va < vb ? -1 : 1;
            }
            return 0;
        }

        static string Sha256File(string path)
        {
            using (FileStream fs = File.OpenRead(path))
            using (SHA256 sha = SHA256.Create())
            {
                byte[] h = sha.ComputeHash(fs);
                StringBuilder sb = new StringBuilder();
                foreach (byte by in h) sb.Append(by.ToString("x2"));
                return sb.ToString();
            }
        }

        static void DownloadFile(string url, string dest)
        {
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; } catch { }
            using (WebClient wc = new WebClient())
            {
                wc.Headers.Add("User-Agent", "ActiveTimeTracker/" + CurrentVersion);
                wc.DownloadFile(url, dest);
            }
        }

        static void CheckForUpdates(bool manual)
        {
            if (UpdateInProgress) return;
            UpdateInProgress = true;
            try
            {
                string json;
                try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; } catch { }
                using (WebClient wc = new WebClient())
                {
                    wc.Headers.Add("User-Agent", "ActiveTimeTracker/" + CurrentVersion);
                    wc.Encoding = Encoding.UTF8;
                    json = wc.DownloadString(UpdateManifestUrl);
                }
                string ver = JsonGet(json, "version");
                if (ver == null || CompareVersions(ver, CurrentVersion) <= 0)
                {
                    if (manual) Balloon("ActiveTimeTracker", "すでに最新です（v" + CurrentVersion + "）");
                    return;
                }
                string programUrl = JsonGet(json, "programUrl");
                string programSha = JsonGet(json, "programSha256");
                string dashUrl = JsonGet(json, "dashboardUrl");
                string dashSha = JsonGet(json, "dashboardSha256");
                string iconUrl = JsonGet(json, "iconUrl");
                string iconSha = JsonGet(json, "iconSha256");
                if (programUrl == null) { LogUpdate("manifest has no programUrl"); return; }

                Directory.CreateDirectory(UpdateDir);
                string newCs = Path.Combine(UpdateDir, "Program.cs");
                DownloadFile(programUrl, newCs);
                if (programSha != null && !Sha256File(newCs).Equals(programSha, StringComparison.OrdinalIgnoreCase))
                {
                    LogUpdate("Program.cs hash mismatch; update aborted");
                    if (manual) Balloon("ActiveTimeTracker", "更新ファイルの検証に失敗しました");
                    return;
                }
                if (dashUrl != null)
                {
                    string newDash = Path.Combine(UpdateDir, "dashboard.html");
                    DownloadFile(dashUrl, newDash);
                    if (dashSha != null && !Sha256File(newDash).Equals(dashSha, StringComparison.OrdinalIgnoreCase))
                    {
                        LogUpdate("dashboard.html hash mismatch; update aborted");
                        if (manual) Balloon("ActiveTimeTracker", "更新ファイルの検証に失敗しました");
                        return;
                    }
                }
                if (iconUrl != null)
                {
                    string newIcon = Path.Combine(UpdateDir, "icon.ico");
                    try
                    {
                        DownloadFile(iconUrl, newIcon);
                        if (iconSha != null && !Sha256File(newIcon).Equals(iconSha, StringComparison.OrdinalIgnoreCase))
                        {
                            try { File.Delete(newIcon); } catch { }
                        }
                    }
                    catch { }
                }

                WriteApplyScript();
                LogUpdate("update to v" + ver + " downloaded; applying");
                Balloon("ActiveTimeTracker", "更新 v" + ver + " を適用するため、トラッカーを再起動します");
                if (SyncForm != null)
                {
                    SyncForm.BeginInvoke(new MethodInvoker(delegate
                    {
                        try { SaveData(); } catch { }
                        try
                        {
                            ProcessStartInfo psi = new ProcessStartInfo(Path.Combine(UpdateDir, "apply-update.bat"));
                            psi.WindowStyle = ProcessWindowStyle.Hidden;
                            psi.CreateNoWindow = true;
                            Process.Start(psi);
                        }
                        catch { }
                        try { if (Tray != null) Tray.Visible = false; } catch { }
                        Application.Exit();
                    }));
                }
            }
            catch (Exception ex)
            {
                LogUpdate("check failed: " + ex.Message);
                if (manual) Balloon("ActiveTimeTracker", "更新の確認に失敗しました（通信エラー）");
            }
            finally
            {
                UpdateInProgress = false;
            }
        }

        static void WriteApplyScript()
        {
            List<string> lines = new List<string>();
            lines.Add("@echo off");
            lines.Add("setlocal");
            lines.Add("set DEST=%APPDATA%\\ActiveTimeTracker");
            lines.Add("set SRC=%DEST%\\update");
            lines.Add("set FDIR=%WINDIR%\\Microsoft.NET\\Framework64\\v4.0.30319");
            lines.Add("if not exist \"%FDIR%\\csc.exe\" set FDIR=%WINDIR%\\Microsoft.NET\\Framework\\v4.0.30319");
            lines.Add("if not exist \"%FDIR%\\csc.exe\" goto RESTARTOLD");
            lines.Add("set UIA1=");
            lines.Add("for /f \"delims=\" %%F in ('dir /b /s \"%WINDIR%\\Microsoft.NET\\assembly\\UIAutomationClient.dll\" 2^>nul') do set UIA1=%%F");
            lines.Add("set UIA2=");
            lines.Add("for /f \"delims=\" %%F in ('dir /b /s \"%WINDIR%\\Microsoft.NET\\assembly\\UIAutomationTypes.dll\" 2^>nul') do set UIA2=%%F");
            lines.Add("set WB=");
            lines.Add("for /f \"delims=\" %%F in ('dir /b /s \"%WINDIR%\\Microsoft.NET\\assembly\\WindowsBase.dll\" 2^>nul') do set WB=%%F");
            lines.Add("if \"%UIA1%\"==\"\" goto RESTARTOLD");
            lines.Add("if \"%UIA2%\"==\"\" goto RESTARTOLD");
            lines.Add("if \"%WB%\"==\"\" goto RESTARTOLD");
            lines.Add("set TRIES=0");
            lines.Add(":WAITLOOP");
            lines.Add("tasklist /fi \"IMAGENAME eq ActiveTimeTracker.exe\" 2>nul | find /i \"ActiveTimeTracker.exe\" >nul");
            lines.Add("if errorlevel 1 goto COMPILE");
            lines.Add("set /a TRIES+=1");
            lines.Add("if %TRIES% GTR 30 goto FORCEKILL");
            lines.Add("ping -n 2 127.0.0.1 >nul");
            lines.Add("goto WAITLOOP");
            lines.Add(":FORCEKILL");
            lines.Add("taskkill /im ActiveTimeTracker.exe /f >nul 2>&1");
            lines.Add("ping -n 2 127.0.0.1 >nul");
            lines.Add(":COMPILE");
            lines.Add("\"%FDIR%\\csc.exe\" /nologo /target:winexe /out:\"%DEST%\\ActiveTimeTracker.new.exe\" /reference:\"%FDIR%\\System.Windows.Forms.dll\" /reference:\"%FDIR%\\System.Drawing.dll\" /reference:\"%UIA1%\" /reference:\"%UIA2%\" /reference:\"%WB%\" \"%SRC%\\Program.cs\"");
            lines.Add("if errorlevel 1 goto RESTARTOLD");
            lines.Add("move /y \"%DEST%\\ActiveTimeTracker.new.exe\" \"%DEST%\\ActiveTimeTracker.exe\" >nul");
            lines.Add("if exist \"%SRC%\\dashboard.html\" copy /y \"%SRC%\\dashboard.html\" \"%DEST%\\dashboard.html\" >nul");
            lines.Add("if exist \"%SRC%\\icon.ico\" copy /y \"%SRC%\\icon.ico\" \"%DEST%\\icon.ico\" >nul");
            lines.Add("start \"\" \"%DEST%\\ActiveTimeTracker.exe\"");
            lines.Add("exit /b 0");
            lines.Add(":RESTARTOLD");
            lines.Add("start \"\" \"%DEST%\\ActiveTimeTracker.exe\"");
            lines.Add("exit /b 1");
            File.WriteAllText(Path.Combine(UpdateDir, "apply-update.bat"), string.Join("\r\n", lines.ToArray()) + "\r\n", Encoding.ASCII);
        }

        // ---------------- Settings ----------------
        static void LoadSettings()
        {
            try
            {
                if (!File.Exists(SettingsFile)) return;
                int? idleSec = null;
                bool? idleEnabled = null;
                List<KeyValuePair<string, string>> sites = new List<KeyValuePair<string, string>>();
                List<AppRule> apps = new List<AppRule>();
                foreach (string rawLine in File.ReadAllLines(SettingsFile, Encoding.UTF8))
                {
                    string line = rawLine.Trim();
                    if (line == "") continue;
                    string[] parts = line.Split(new char[] { '=' }, 2);
                    if (parts.Length != 2) continue;
                    string k = parts[0].Trim();
                    string v = parts[1].Trim();
                    int n;
                    if (k == "idleSec" && int.TryParse(v, out n)) idleSec = n;
                    else if (k == "gameIdleSec" && idleSec == null && int.TryParse(v, out n)) idleSec = n;
                    else if (k == "idleEnabled") idleEnabled = (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
                    else if (k == "gameIdleEnabled" && idleEnabled == null) idleEnabled = (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
                    else if (k == "site")
                    {
                        string[] sv = v.Split(new char[] { '|' }, 2);
                        if (sv.Length == 2 && sv[0].Trim() != "" && sv[1].Trim() != "")
                            sites.Add(new KeyValuePair<string, string>(sv[0].Trim().ToLowerInvariant(), sv[1].Trim()));
                    }
                    else if (k == "app")
                    {
                        AppRule r = ParseAppRule(v);
                        if (r != null) apps.Add(r);
                    }
                }
                if (idleSec != null) IdleStopSec = Math.Max(5, Math.Min(3600, idleSec.Value));
                if (idleEnabled != null) IdleStopEnabled = idleEnabled.Value;
                if (sites.Count > 0) SiteRules = sites;
                AppRules = apps;
            }
            catch { }
        }

        static void SaveSettings()
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("idleSec=" + IdleStopSec);
                sb.AppendLine("idleEnabled=" + (IdleStopEnabled ? "1" : "0"));
                foreach (KeyValuePair<string, string> rule in SiteRules)
                    sb.AppendLine("site=" + rule.Key + "|" + rule.Value);
                foreach (AppRule r in AppRules)
                    sb.AppendLine("app=" + AppRuleToLine(r));
                File.WriteAllText(SettingsFile, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }

        // ---------------- Tracking ----------------
        static void OnTick(object sender, EventArgs e)
        {
            try
            {
                IntPtr h = GetForegroundWindow();
                if (h != IntPtr.Zero)
                {
                    uint pid;
                    GetWindowThreadProcessId(h, out pid);
                    string pname = GetProcessName(pid);
                    string title = GetTitle(h);
                    CurrentFgName = pname == "" ? "(なし)" : pname;
                    bool idleStopped = IdleStopEnabled && IdleSeconds() >= IdleStopSec;
                    if (!idleStopped && pname != "" && !SkipProcesses.Contains(pname))
                    {
                        string category, subcategory;
                        ResolveCategory(h, pid, pname, title, out category, out subcategory);
                        if (category != null) AddSecond(category, subcategory);
                    }
                }
                UpdateTooltip();
            }
            catch { }

            SaveCounter++;
            if (SaveCounter >= 15)
            {
                SaveCounter = 0;
                SaveData();
            }
        }

        static string GetProcessName(uint pid)
        {
            if (pid == 0) return "";
            if (pid == LastPid && LastProcessName != "") return LastProcessName;
            string name = "";
            try
            {
                using (Process p = Process.GetProcessById((int)pid))
                {
                    name = p.ProcessName;
                }
            }
            catch { name = ""; }
            LastPid = pid;
            LastProcessName = name;
            return name;
        }

        static string GetTitle(IntPtr h)
        {
            try
            {
                StringBuilder sb = new StringBuilder(512);
                int len = GetWindowText(h, sb, 512);
                if (len <= 0) return "";
                return sb.ToString().Trim();
            }
            catch { return ""; }
        }

        static long IdleSeconds()
        {
            LASTINPUTINFO lii = new LASTINPUTINFO();
            lii.cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO));
            if (!GetLastInputInfo(ref lii)) return 0;
            uint now = unchecked((uint)Environment.TickCount);
            uint idleMs = unchecked(now - lii.dwTime);
            return idleMs / 1000;
        }

        static bool Eq(string a, string b)
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        static bool IsDawProcess(string pname)
        {
            return Eq(pname, "Studio Pro")
                || pname.IndexOf("Fender Studio", StringComparison.OrdinalIgnoreCase) >= 0
                || pname.IndexOf("Studio One", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static void ResolveCategory(IntPtr h, uint pid, string pname, string title, out string category, out string subcategory)
        {
            category = null;
            subcategory = NoSub;

            AppRule appRule = MatchAppRule(pname);
            if (appRule != null)
            {
                category = appRule.Name;
                if (appRule.Daw || appRule.Name == AppFsp) subcategory = DawSubcategory(title);
                return;
            }

            if (Eq(pname, "CLIPStudioPaint")) { category = AppCsp; return; }

            string pluginName;
            if (PluginProcesses.TryGetValue(pname, out pluginName))
            {
                category = CatPlugin;
                subcategory = pluginName;
                return;
            }

            if (IsDawProcess(pname))
            {
                category = AppFsp;
                subcategory = DawSubcategory(title);
                return;
            }

            if (Eq(pname, "chrome"))
            {
                category = AppChrome;
                string url = GetChromeUrl(h, title);
                string site = MatchSite(ExtractHost(url));
                subcategory = site != null ? site : "その他";
                return;
            }

            if (Eq(pname, "GenshinImpact") || Eq(pname, "YuanShen")) { category = AppGenshin; return; }
            if (Eq(pname, "StarRail")) { category = AppStarRail; return; }
            if (Eq(pname, "ZenlessZoneZero") || Eq(pname, "ZenlessZoneZeroBeta") || Eq(pname, "JueQuLing")) { category = AppZzz; return; }
            if (Eq(pname, "Endfield")) { category = AppEndfield; return; }

            if (Eq(pname, "ApplicationFrameHost") && title != "") { category = Sanitize(title); return; }

            category = FriendlyName(pid, pname);
        }

        static string DawSubcategory(string title)
        {
            if (string.IsNullOrEmpty(title)) return "メイン画面";
            if (title.IndexOf("Studio", StringComparison.OrdinalIgnoreCase) >= 0) return "メイン画面";
            string t = Sanitize(title);
            if (t == "") return "メイン画面";
            return t;
        }

        static string Sanitize(string t)
        {
            t = t.Replace("\t", " ").Replace("\r", " ").Replace("\n", " ").Trim();
            if (t.Length > 60) t = t.Substring(0, 60);
            return t;
        }

        static string FriendlyName(uint pid, string pname)
        {
            string cached;
            if (FriendlyCache.TryGetValue(pname, out cached)) return cached;
            string friendly;
            if (FriendlyNames.TryGetValue(pname, out friendly))
            {
                FriendlyCache[pname] = friendly;
                return friendly;
            }
            friendly = pname;
            try
            {
                using (Process p = Process.GetProcessById((int)pid))
                {
                    string path = p.MainModule.FileName;
                    FileVersionInfo fvi = FileVersionInfo.GetVersionInfo(path);
                    if (!string.IsNullOrEmpty(fvi.ProductName)) friendly = fvi.ProductName.Trim();
                }
            }
            catch { }
            FriendlyCache[pname] = friendly;
            return friendly;
        }

        // ---------------- Chrome URL (via UI Automation) ----------------
        static string GetChromeUrl(IntPtr h, string title)
        {
            try
            {
                if (h == UrlHwnd && title == UrlTitle && UrlValue != null && (DateTime.Now - UrlReadAt).TotalSeconds < 10)
                    return UrlValue;
                string url = ReadUrlViaUia(h);
                UrlHwnd = h;
                UrlTitle = title;
                UrlValue = url;
                UrlReadAt = DateTime.Now;
                return url;
            }
            catch { return null; }
        }

        static string ReadUrlViaUia(IntPtr h)
        {
            try
            {
                AutomationElement root = AutomationElement.FromHandle(h);
                if (root == null) return null;
                Condition cond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit);
                AutomationElementCollection edits = root.FindAll(TreeScope.Descendants, cond);
                AutomationElement omnibox = null;
                foreach (AutomationElement el in edits)
                {
                    string nm = "";
                    try { nm = el.Current.Name ?? ""; } catch { }
                    if (nm.IndexOf("Address", StringComparison.OrdinalIgnoreCase) >= 0 || nm.IndexOf("アドレス") >= 0)
                    {
                        omnibox = el;
                        break;
                    }
                }
                if (omnibox == null)
                {
                    double best = double.MaxValue;
                    foreach (AutomationElement el in edits)
                    {
                        try
                        {
                            Rect r = el.Current.BoundingRectangle;
                            if (!r.IsEmpty && r.Top < best)
                            {
                                best = r.Top;
                                omnibox = el;
                            }
                        }
                        catch { }
                    }
                }
                if (omnibox == null) return null;
                object pat;
                if (omnibox.TryGetCurrentPattern(ValuePattern.Pattern, out pat))
                    return ((ValuePattern)pat).Current.Value;
                return null;
            }
            catch { return null; }
        }

        static string ExtractHost(string url)
        {
            if (string.IsNullOrEmpty(url)) return null;
            string u = url.Trim();
            int i = u.IndexOf("://", StringComparison.Ordinal);
            if (i >= 0) u = u.Substring(i + 3);
            int slash = u.IndexOf('/');
            if (slash >= 0) u = u.Substring(0, slash);
            int colon = u.IndexOf(':');
            if (colon >= 0) u = u.Substring(0, colon);
            u = u.ToLowerInvariant();
            if (u.StartsWith("www.")) u = u.Substring(4);
            return u == "" ? null : u;
        }

        static string MatchSite(string host)
        {
            if (host == null) return null;
            foreach (KeyValuePair<string, string> rule in SiteRules)
            {
                if (host == rule.Key || host.EndsWith("." + rule.Key)) return rule.Value;
            }
            return null;
        }

        // ---------------- Data ----------------
        // The logical day rolls over at 05:00, not at midnight.
        static string TodayKey() { return DateTime.Now.AddHours(-5).ToString("yyyy-MM-dd"); }

        static void AddSecond(string category, string subcategory)
        {
            string d = TodayKey();
            Dictionary<string, Dictionary<string, long>> day;
            if (!Data.TryGetValue(d, out day))
            {
                day = new Dictionary<string, Dictionary<string, long>>();
                Data[d] = day;
            }
            Dictionary<string, long> cat;
            if (!day.TryGetValue(category, out cat))
            {
                cat = new Dictionary<string, long>();
                day[category] = cat;
            }
            long v;
            cat.TryGetValue(subcategory, out v);
            cat[subcategory] = v + 1;
        }

        static long GetCatSeconds(string date, string category)
        {
            Dictionary<string, Dictionary<string, long>> day;
            if (!Data.TryGetValue(date, out day)) return 0;
            Dictionary<string, long> cat;
            if (!day.TryGetValue(category, out cat)) return 0;
            long sum = 0;
            foreach (KeyValuePair<string, long> kv in cat) sum += kv.Value;
            return sum;
        }

        static Dictionary<string, long> GetCatSubs(string date, string category)
        {
            Dictionary<string, Dictionary<string, long>> day;
            if (!Data.TryGetValue(date, out day)) return new Dictionary<string, long>();
            Dictionary<string, long> cat;
            if (!day.TryGetValue(category, out cat)) return new Dictionary<string, long>();
            return cat;
        }

        static long GetToday(string category) { return GetCatSeconds(TodayKey(), category); }

        static long GetLast7Days(string category)
        {
            long sum = 0;
            for (int i = 0; i < 7; i++)
                sum += GetCatSeconds(DateTime.Parse(TodayKey()).AddDays(-i).ToString("yyyy-MM-dd"), category);
            return sum;
        }

        static long GetTotal(string category)
        {
            long sum = 0;
            foreach (KeyValuePair<string, Dictionary<string, Dictionary<string, long>>> kv in Data)
                sum += GetCatSeconds(kv.Key, category);
            return sum;
        }

        static List<string> GetTodayCategories()
        {
            Dictionary<string, Dictionary<string, long>> day;
            List<string> list = new List<string>();
            if (Data.TryGetValue(TodayKey(), out day))
                list.AddRange(day.Keys);
            list.Sort(delegate(string a, string b) { return GetToday(b).CompareTo(GetToday(a)); });
            return list;
        }

        static string ShortFmt(long sec)
        {
            return (sec / 3600).ToString() + ":" + ((sec % 3600) / 60).ToString("00");
        }

        static string NormalizeCategory(string c)
        {
            if (string.Equals(c, "Studio Pro", StringComparison.OrdinalIgnoreCase)) return AppFsp;
            return c;
        }

        static void LoadData()
        {
            LoadFile(DataFile, true);
            LoadFile(LegacyFile, false);
        }

        static void LoadFile(string path, bool tabSeparated)
        {
            try
            {
                if (!File.Exists(path)) return;
                string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                foreach (string raw in lines)
                {
                    if (string.IsNullOrEmpty(raw)) continue;
                    string date, category, subcategory;
                    long sec;
                    if (tabSeparated)
                    {
                        string[] parts = raw.Split('\t');
                        if (parts.Length != 4) continue;
                        date = parts[0]; category = parts[1]; subcategory = parts[2];
                        if (!long.TryParse(parts[3], out sec)) continue;
                    }
                    else
                    {
                        string[] parts = raw.Split(',');
                        if (parts.Length != 3) continue;
                        date = parts[0]; category = parts[1]; subcategory = NoSub;
                        if (!long.TryParse(parts[2], out sec)) continue;
                    }
                    // Older builds recorded the DAW under its process name "Studio Pro";
                    // fold those rows into the canonical DAW category.
                    string normCategory = NormalizeCategory(category);
                    bool wasRenamed = !string.Equals(normCategory, category, StringComparison.Ordinal);
                    category = normCategory;
                    Dictionary<string, Dictionary<string, long>> day;
                    if (!Data.TryGetValue(date, out day))
                    {
                        day = new Dictionary<string, Dictionary<string, long>>();
                        Data[date] = day;
                    }
                    Dictionary<string, long> cat;
                    if (!day.TryGetValue(category, out cat))
                    {
                        cat = new Dictionary<string, long>();
                        day[category] = cat;
                    }
                    long existingSec;
                    if (wasRenamed && cat.TryGetValue(subcategory, out existingSec))
                        cat[subcategory] = existingSec + sec;
                    else
                        cat[subcategory] = sec;
                }
            }
            catch { }
        }

        static void SaveData()
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                StringBuilder sb = new StringBuilder();
                List<string> dates = new List<string>(Data.Keys);
                dates.Sort();
                foreach (string d in dates)
                {
                    List<string> cats = new List<string>(Data[d].Keys);
                    cats.Sort();
                    foreach (string c in cats)
                    {
                        List<string> subs = new List<string>(Data[d][c].Keys);
                        subs.Sort();
                        foreach (string s in subs)
                        {
                            long v = Data[d][c][s];
                            if (v > 0) sb.AppendLine(d + "\t" + c + "\t" + s + "\t" + v.ToString());
                        }
                    }
                }
                string tmp = DataFile + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), Encoding.UTF8);
                if (File.Exists(DataFile)) File.Replace(tmp, DataFile, null);
                else File.Move(tmp, DataFile);
            }
            catch { }
        }

        // ---------------- Tooltip ----------------
        static void UpdateTooltip()
        {
            try
            {
                string t = "FSP " + ShortFmt(GetToday(AppFsp)) + " / CSP " + ShortFmt(GetToday(AppCsp)) + " / 原神 " + ShortFmt(GetToday(AppGenshin));
                if (t.Length > 63) t = t.Substring(0, 63);
                if (t != LastTooltip)
                {
                    LastTooltip = t;
                    Tray.Text = t;
                }
            }
            catch { }
        }

        // ---------------- Local dashboard server ----------------
        static void StartServer()
        {
            int[] ports = new int[] { 18765, 18766, 18767 };
            TcpListener listener = null;
            foreach (int p in ports)
            {
                try
                {
                    listener = new TcpListener(IPAddress.Loopback, p);
                    listener.Start();
                    ServerPort = p;
                    break;
                }
                catch { listener = null; }
            }
            if (listener == null) return;
            ServerListener = listener;
            Thread th = new Thread(ServerLoop);
            th.IsBackground = true;
            th.Start();
        }

        static TcpListener ServerListener;

        static void ServerLoop()
        {
            TcpListener listener = ServerListener;
            while (true)
            {
                TcpClient client;
                try { client = listener.AcceptTcpClient(); }
                catch { return; }
                TcpClient c = client;
                ThreadPool.QueueUserWorkItem(delegate { HandleClient(c); });
            }
        }

        static int IndexOfHeaderEnd(byte[] data, int len)
        {
            for (int i = 0; i + 3 < len; i++)
            {
                if (data[i] == 13 && data[i + 1] == 10 && data[i + 2] == 13 && data[i + 3] == 10) return i;
            }
            return -1;
        }

        static void HandleClient(TcpClient client)
        {
            try
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                using (NetworkStream ns = client.GetStream())
                {
                    MemoryStream ms = new MemoryStream();
                    byte[] buf = new byte[4096];
                    int headerEnd = -1;
                    while (headerEnd < 0 && ms.Length < 65536)
                    {
                        int n = ns.Read(buf, 0, buf.Length);
                        if (n <= 0) return;
                        ms.Write(buf, 0, n);
                        headerEnd = IndexOfHeaderEnd(ms.ToArray(), (int)ms.Length);
                    }
                    if (headerEnd < 0) return;
                    byte[] all = ms.ToArray();
                    string headerText = Encoding.ASCII.GetString(all, 0, headerEnd);
                    string[] lines = headerText.Split(new string[] { "\r\n" }, StringSplitOptions.None);
                    string[] first = lines[0].Split(' ');
                    if (first.Length < 2) return;
                    string method = first[0];
                    string path = first[1];
                    int q = path.IndexOf('?');
                    if (q >= 0) path = path.Substring(0, q);

                    int contentLength = 0;
                    foreach (string ln in lines)
                    {
                        if (ln.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                            int.TryParse(ln.Substring(15).Trim(), out contentLength);
                    }
                    int bodyStart = headerEnd + 4;
                    while (all.Length - bodyStart < contentLength && all.Length < 1048576)
                    {
                        int n = ns.Read(buf, 0, buf.Length);
                        if (n <= 0) break;
                        ms.Write(buf, 0, n);
                        all = ms.ToArray();
                    }
                    string body = "";
                    if (contentLength > 0 && all.Length > bodyStart)
                        body = Encoding.UTF8.GetString(all, bodyStart, Math.Min(contentLength, all.Length - bodyStart));

                    if (method == "GET" && (path == "/" || path == "/index.html"))
                    {
                        string htmlPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "dashboard.html");
                        string html = File.Exists(htmlPath)
                            ? File.ReadAllText(htmlPath, Encoding.UTF8)
                            : "<html><body>dashboard.html not found</body></html>";
                        html = html.Replace("/*__DATA__*/", BuildDataJson());
                        Respond(ns, "200 OK", "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html));
                    }
                    else if (method == "GET" && path == "/data")
                    {
                        Respond(ns, "200 OK", "application/json; charset=utf-8", Encoding.UTF8.GetBytes(BuildDataJson()));
                    }
                    else if (method == "GET" && (path == "/export" || path == "/export7"))
                    {
                        Respond(ns, "200 OK", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(BuildExport(path == "/export7")));
                    }
                    else if (method == "POST" && path == "/settings")
                    {
                        ApplySettingsForm(body);
                        SaveSettings();
                        Respond(ns, "200 OK", "application/json; charset=utf-8", Encoding.UTF8.GetBytes("{\"ok\":true}"));
                    }
                    else
                    {
                        Respond(ns, "404 Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("not found"));
                    }
                }
            }
            catch { }
            finally
            {
                try { client.Close(); } catch { }
            }
        }

        static void Respond(NetworkStream ns, string status, string contentType, byte[] payload)
        {
            string head = "HTTP/1.1 " + status + "\r\nContent-Type: " + contentType +
                          "\r\nContent-Length: " + payload.Length + "\r\nConnection: close\r\n\r\n";
            byte[] hb = Encoding.ASCII.GetBytes(head);
            ns.Write(hb, 0, hb.Length);
            ns.Write(payload, 0, payload.Length);
            ns.Flush();
        }

        static void ApplySettingsForm(string body)
        {
            try
            {
                string[] pairs = body.Split('&');
                foreach (string pair in pairs)
                {
                    string[] kv = pair.Split(new char[] { '=' }, 2);
                    if (kv.Length != 2) continue;
                    string key = UrlDecode(kv[0]);
                    string val = UrlDecode(kv[1]);
                    if (key == "idleSec")
                    {
                        int n;
                        if (int.TryParse(val, out n)) IdleStopSec = Math.Max(5, Math.Min(3600, n));
                    }
                    else if (key == "idleEnabled")
                    {
                        IdleStopEnabled = (val == "1" || val == "on" || val.Equals("true", StringComparison.OrdinalIgnoreCase));
                    }
                    else if (key == "sites")
                    {
                        List<KeyValuePair<string, string>> rules = new List<KeyValuePair<string, string>>();
                        string[] ruleLines = val.Replace("\r\n", "\n").Split('\n');
                        foreach (string rl in ruleLines)
                        {
                            string line = rl.Trim();
                            if (line == "") continue;
                            string[] sv = line.Split(new char[] { '|' }, 2);
                            if (sv.Length == 2 && sv[0].Trim() != "" && sv[1].Trim() != "")
                                rules.Add(new KeyValuePair<string, string>(sv[0].Trim().ToLowerInvariant(), sv[1].Trim()));
                        }
                        SiteRules = rules;
                    }
                    else if (key == "apps")
                    {
                        List<AppRule> rules = new List<AppRule>();
                        string[] ruleLines = val.Replace("\r\n", "\n").Split('\n');
                        foreach (string rl in ruleLines)
                        {
                            string line = rl.Trim();
                            if (line == "") continue;
                            AppRule r = ParseAppRule(line);
                            if (r != null) rules.Add(r);
                        }
                        AppRules = rules;
                    }
                }
            }
            catch { }
        }

        static string UrlDecode(string s)
        {
            try { return Uri.UnescapeDataString(s.Replace("+", " ")); }
            catch { return s; }
        }

        // Plain-text export for pasting into the Muse "work time report" Space.
        // Format: one line per (date, category, subcategory): date \t category \t sub \t seconds
        static string BuildExport(bool last7Only)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("# ActiveTimeTracker export v1\n");
            List<string> dates = new List<string>(Data.Keys);
            dates.Sort();
            string minDate = null;
            if (last7Only) minDate = DateTime.Parse(TodayKey()).AddDays(-6).ToString("yyyy-MM-dd");
            foreach (string d in dates)
            {
                if (minDate != null && string.Compare(d, minDate) < 0) continue;
                Dictionary<string, Dictionary<string, long>> day;
                if (!Data.TryGetValue(d, out day)) continue;
                List<string> catKeys = new List<string>(day.Keys);
                catKeys.Sort();
                foreach (string cat in catKeys)
                {
                    List<string> subKeys = new List<string>(day[cat].Keys);
                    subKeys.Sort();
                    foreach (string sub in subKeys)
                    {
                        long sec = day[cat][sub];
                        if (sec <= 0) continue;
                        sb.Append(d).Append("\t").Append(cat).Append("\t").Append(sub).Append("\t").Append(sec).Append("\n");
                    }
                }
            }
            return sb.ToString();
        }

        // ---------------- JSON for the dashboard ----------------
        class CatAgg
        {
            public string Name;
            public long Total;
            public Dictionary<string, long> Subs = new Dictionary<string, long>();
        }

        static List<CatAgg> AggregateCats(List<string> dates)
        {
            Dictionary<string, CatAgg> map = new Dictionary<string, CatAgg>();
            foreach (string d in dates)
            {
                Dictionary<string, Dictionary<string, long>> day;
                if (!Data.TryGetValue(d, out day)) continue;
                foreach (KeyValuePair<string, Dictionary<string, long>> catKv in day)
                {
                    CatAgg agg;
                    if (!map.TryGetValue(catKv.Key, out agg))
                    {
                        agg = new CatAgg();
                        agg.Name = catKv.Key;
                        map[catKv.Key] = agg;
                    }
                    foreach (KeyValuePair<string, long> subKv in catKv.Value)
                    {
                        long v;
                        agg.Subs.TryGetValue(subKv.Key, out v);
                        agg.Subs[subKv.Key] = v + subKv.Value;
                        agg.Total += subKv.Value;
                    }
                }
            }
            List<CatAgg> list = new List<CatAgg>(map.Values);
            list.Sort(delegate(CatAgg a, CatAgg b) { return b.Total.CompareTo(a.Total); });
            return list;
        }

        static void AppendCatsJson(StringBuilder sb, List<CatAgg> cats)
        {
            cats = GroupMiscCats(cats);
            for (int i = 0; i < cats.Count; i++)
            {
                if (i > 0) sb.Append(",");
                CatAgg c = cats[i];
                sb.Append("{\"name\":\"").Append(JsonEscape(c.Name)).Append("\",\"seconds\":").Append(c.Total).Append(",\"subs\":[");
                List<string> keys = new List<string>(c.Subs.Keys);
                keys.Sort(delegate(string a, string b) { return c.Subs[b].CompareTo(c.Subs[a]); });
                bool firstSub = true;
                foreach (string k in keys)
                {
                    if (k == NoSub && keys.Count > 1) continue;
                    if (!firstSub) sb.Append(",");
                    firstSub = false;
                    sb.Append("{\"name\":\"").Append(JsonEscape(k)).Append("\",\"seconds\":").Append(c.Subs[k]).Append("}");
                }
                sb.Append("]}");
            }
        }

        static long DayTotal(string date)
        {
            long total = 0;
            foreach (CatAgg c in AggregateCats(new List<string> { date })) total += c.Total;
            return total;
        }

        static void AppendDayJson(StringBuilder sb, string date)
        {
            List<CatAgg> cats = AggregateCats(new List<string> { date });
            long total = 0;
            foreach (CatAgg c in cats) total += c.Total;
            DateTime dt = DateTime.Parse(date);
            string dow = "日月火水木金土";
            string label = dt.ToString("M/d") + "（" + dow[(int)dt.DayOfWeek] + "）";
            sb.Append("{\"date\":\"").Append(date).Append("\",\"label\":\"").Append(JsonEscape(label)).Append("\",\"total\":").Append(total).Append(",\"cats\":[");
            AppendCatsJson(sb, cats);
            sb.Append("]}");
        }

        static void AppendPeriodJson(StringBuilder sb, string label, List<string> dates)
        {
            List<CatAgg> cats = AggregateCats(dates);
            long total = 0;
            foreach (CatAgg c in cats) total += c.Total;
            sb.Append("{\"label\":\"").Append(JsonEscape(label)).Append("\",\"total\":").Append(total).Append(",\"cats\":[");
            AppendCatsJson(sb, cats);
            sb.Append("],\"days\":[");
            List<string> sorted = new List<string>(dates);
            sorted.Sort();
            string dow = "日月火水木金土";
            for (int i = 0; i < sorted.Count; i++)
            {
                if (i > 0) sb.Append(",");
                string d = sorted[i];
                DateTime pdt = DateTime.Parse(d);
                string dl = pdt.ToString("M/d") + "（" + dow[(int)pdt.DayOfWeek] + "）";
                sb.Append("{\"date\":\"").Append(d).Append("\",\"label\":\"").Append(JsonEscape(dl)).Append("\",\"total\":").Append(DayTotal(d)).Append("}");
            }
            sb.Append("]}");
        }

        static string JsonEscape(string s)
        {
            if (s == null) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"")
                    .Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", " ");
        }

        static void AppendSubsJson(StringBuilder sb, string date, string category)
        {
            Dictionary<string, long> subs = GetCatSubs(date, category);
            List<string> keys = new List<string>(subs.Keys);
            keys.Sort(delegate(string a, string b) { return subs[b].CompareTo(subs[a]); });
            bool firstSub = true;
            foreach (string k in keys)
            {
                if (k == NoSub && keys.Count > 1) continue;
                if (!firstSub) sb.Append(",");
                firstSub = false;
                sb.Append("{\"name\":\"").Append(JsonEscape(k)).Append("\",\"seconds\":").Append(subs[k]).Append("}");
            }
        }

        static string BuildDataJson()
        {
            string today = TodayKey();
            StringBuilder sb = new StringBuilder();
            string dow = "日月火水木金土";
            string dateLabel = DateTime.Now.ToString("yyyy/M/d") + "（" + dow[(int)DateTime.Now.DayOfWeek] + "）";
            sb.Append("{");
            sb.Append("\"dateLabel\":\"").Append(JsonEscape(dateLabel)).Append("\",");
            sb.Append("\"current\":\"").Append(JsonEscape(CurrentFgName)).Append("\",");

            long dawTotal = GetToday(AppFsp) + GetToday(CatPlugin);
            List<string> dawCustom = DawCustomCategories();
            foreach (string cn in dawCustom) dawTotal += GetToday(cn);
            sb.Append("\"daw\":{\"today\":").Append(dawTotal).Append(",\"parts\":[");
            sb.Append("{\"name\":\"").Append(JsonEscape(AppFsp)).Append("\",\"seconds\":").Append(GetToday(AppFsp)).Append(",\"subs\":[");
            AppendSubsJson(sb, today, AppFsp);
            sb.Append("]},");
            sb.Append("{\"name\":\"").Append(JsonEscape(CatPlugin)).Append("\",\"seconds\":").Append(GetToday(CatPlugin)).Append(",\"subs\":[");
            AppendSubsJson(sb, today, CatPlugin);
            sb.Append("]}");
            foreach (string cn in dawCustom)
            {
                sb.Append(",{\"name\":\"").Append(JsonEscape(cn)).Append("\",\"seconds\":").Append(GetToday(cn)).Append(",\"subs\":[");
                AppendSubsJson(sb, today, cn);
                sb.Append("]}");
            }
            sb.Append("]},");

            sb.Append("\"today\":[");
            List<string> cats = GetTodayCategories();
            List<string> shownCats = new List<string>();
            List<string> miscCats = new List<string>();
            long miscTotal = 0;
            foreach (string c in cats)
            {
                long sec = GetToday(c);
                if (!IsMajorCategory(c) && sec < 300) { miscCats.Add(c); miscTotal += sec; }
                else shownCats.Add(c);
            }
            for (int i = 0; i < shownCats.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append("{\"name\":\"").Append(JsonEscape(shownCats[i])).Append("\",\"seconds\":").Append(GetToday(shownCats[i])).Append(",\"subs\":[");
                AppendSubsJson(sb, today, shownCats[i]);
                sb.Append("]}");
            }
            if (miscCats.Count > 0)
            {
                if (shownCats.Count > 0) sb.Append(",");
                sb.Append("{\"name\":\"その他\",\"seconds\":").Append(miscTotal).Append(",\"subs\":[");
                for (int j = 0; j < miscCats.Count; j++)
                {
                    if (j > 0) sb.Append(",");
                    sb.Append("{\"name\":\"").Append(JsonEscape(miscCats[j])).Append("\",\"seconds\":").Append(GetToday(miscCats[j])).Append("}");
                }
                sb.Append("]}");
            }
            sb.Append("],");

            List<string> majorNames = new List<string>();
            majorNames.Add("DAW合計");
            majorNames.Add(AppFsp);
            majorNames.Add(CatPlugin);
            foreach (string a in MajorApps) if (a != AppFsp) majorNames.Add(a);
            sb.Append("\"major\":[");
            for (int i = 0; i < majorNames.Count; i++)
            {
                if (i > 0) sb.Append(",");
                string name = majorNames[i];
                long t, w, tot;
                if (name == "DAW合計")
                {
                    t = GetToday(AppFsp) + GetToday(CatPlugin);
                    w = GetLast7Days(AppFsp) + GetLast7Days(CatPlugin);
                    tot = GetTotal(AppFsp) + GetTotal(CatPlugin);
                }
                else
                {
                    t = GetToday(name);
                    w = GetLast7Days(name);
                    tot = GetTotal(name);
                }
                sb.Append("{\"name\":\"").Append(JsonEscape(name)).Append("\",\"today\":").Append(t)
                  .Append(",\"week\":").Append(w).Append(",\"total\":").Append(tot).Append("}");
            }
            sb.Append("],");

            StringBuilder sitesText = new StringBuilder();
            foreach (KeyValuePair<string, string> rule in SiteRules)
            {
                if (sitesText.Length > 0) sitesText.Append("\n");
                sitesText.Append(rule.Key).Append("|").Append(rule.Value);
            }
            StringBuilder appsText = new StringBuilder();
            foreach (AppRule r in AppRules)
            {
                if (appsText.Length > 0) appsText.Append("\n");
                appsText.Append(AppRuleToLine(r));
            }
            // History: days (up to 31)
            List<string> allDates = new List<string>(Data.Keys);
            if (!allDates.Contains(today)) allDates.Add(today);
            allDates.Sort();
            allDates.Reverse();
            sb.Append("\"days\":[");
            int dayCount = 0;
            foreach (string d in allDates)
            {
                if (dayCount >= 31) break;
                if (dayCount > 0) sb.Append(",");
                AppendDayJson(sb, d);
                dayCount++;
            }
            sb.Append("],");

            // History: weeks, Monday start (up to 12)
            Dictionary<string, List<string>> weekGroups = new Dictionary<string, List<string>>();
            foreach (string d in allDates)
            {
                DateTime pdt = DateTime.Parse(d);
                DateTime ws = pdt.Date.AddDays(-(((int)pdt.DayOfWeek + 6) % 7));
                string key = ws.ToString("yyyy-MM-dd");
                List<string> g;
                if (!weekGroups.TryGetValue(key, out g)) { g = new List<string>(); weekGroups[key] = g; }
                g.Add(d);
            }
            List<string> weekKeys = new List<string>(weekGroups.Keys);
            weekKeys.Sort();
            weekKeys.Reverse();
            sb.Append("\"weeks\":[");
            int wkCount = 0;
            foreach (string wk in weekKeys)
            {
                if (wkCount >= 12) break;
                if (wkCount > 0) sb.Append(",");
                DateTime ws = DateTime.Parse(wk);
                DateTime we = ws.AddDays(6);
                string wlabel = ws.ToString("M/d") + "（" + dow[(int)ws.DayOfWeek] + "）〜" + we.ToString("M/d") + "（" + dow[(int)we.DayOfWeek] + "）";
                AppendPeriodJson(sb, wlabel, weekGroups[wk]);
                wkCount++;
            }
            sb.Append("],");

            // History: months (up to 12)
            Dictionary<string, List<string>> monthGroups = new Dictionary<string, List<string>>();
            foreach (string d in allDates)
            {
                string key = d.Substring(0, 7);
                List<string> g;
                if (!monthGroups.TryGetValue(key, out g)) { g = new List<string>(); monthGroups[key] = g; }
                g.Add(d);
            }
            List<string> monthKeys = new List<string>(monthGroups.Keys);
            monthKeys.Sort();
            monthKeys.Reverse();
            sb.Append("\"months\":[");
            int moCount = 0;
            foreach (string mk in monthKeys)
            {
                if (moCount >= 12) break;
                if (moCount > 0) sb.Append(",");
                DateTime mdt = DateTime.Parse(mk + "-01");
                AppendPeriodJson(sb, mdt.ToString("yyyy年M月"), monthGroups[mk]);
                moCount++;
            }
            sb.Append("],");

            sb.Append("\"settings\":{\"idleSec\":").Append(IdleStopSec)
              .Append(",\"idleEnabled\":").Append(IdleStopEnabled ? "true" : "false")
              .Append(",\"sitesText\":\"").Append(JsonEscape(sitesText.ToString()))
              .Append("\",\"appsText\":\"").Append(JsonEscape(appsText.ToString())).Append("\"}");
            sb.Append("}");
            return sb.ToString();
        }
    }
}
