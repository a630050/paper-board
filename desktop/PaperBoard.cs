// PaperBoard 桌面外殼（Windows）
// - 以 Windows 內建的 .NET Framework 4.x 編譯（build.cmd），不需要另外安裝或下載任何東西
// - 在 127.0.0.1 開一個只給本機用的小服務，提供 app\index.html，並用 Edge 的應用程式視窗開啟
// - 資料檔放在程式旁邊的 data 資料夾，可整個資料夾放進 Google Drive／pCloud 帶著走
// - 提供本機檔案功能：用預設程式開啟、在檔案總管顯示、挑選檔案或資料夾
// 安全：只聽 127.0.0.1；每次啟動產生隨機權杖，只寫進本服務送出的頁面；
//       API 檢查 Host、Origin 與權杖；data 資料夾只允許單純檔名；程式類檔案不直接執行。
// - 代抓 iCal 行事曆（只接受 https；網頁受跨網域限制無法直接讀 Google 行事曆）
// - 視窗關掉後留在系統匣，時間到由程式提醒；全域快速鍵叫出「快記」小視窗，內容進收件匣
//   這些設定與排程只存在這台電腦的 %LOCALAPPDATA%\PaperBoard，不進 data 資料夾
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
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("PaperBoard 紙感工作看板")]
[assembly: System.Reflection.AssemblyProduct("PaperBoard")]
[assembly: System.Reflection.AssemblyVersion("1.3.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.3.0.0")]

namespace PaperBoard
{
    static class Program
    {
        public const string Version = "1.3.0";
        public const int BasePort = 47820;
        public static string BaseDir, AppDir, DataDir, ProfileDir;
        public static int Port;
        public static string Token;
        public static Invoker UI;
        public static long LastBeat = 0;          // 最後一次收到頁面心跳（UTC ticks）
        public static Process EdgeProc;
        public static long ByeAt = 0;             // 最後一次收到頁面關閉通知（UTC ticks）
        public static string PageTitle = "";      // 頁面目前的標題，用來找出已開啟的視窗
        public static string PendingOpen = null;  // 點了提醒後，等頁面來拿的工作編號
        static NotifyIcon tray;
        static string balloonTask;
        static ToolStripMenuItem miQuick, miResident, miAuto;
        static bool noBrowser;

        [STAThread]
        static void Main(string[] args)
        {
            BaseDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            AppDir = Path.Combine(BaseDir, "app");
            DataDir = Path.Combine(BaseDir, "data");
            // 每個 PaperBoard 資料夾用自己的視窗快取，同一台電腦放兩份也不會互相混到資料
            ProfileDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PaperBoard", "Profile-" + ShortHash(DataDir.ToLowerInvariant()));
            // 開機啟動用的小幫手：雲端硬碟可能比較晚掛載，等到程式檔出現再啟動
            if (args.Length >= 2 && args[0] == "--wait-start") { Startup.WaitAndStart(args[1]); return; }
            noBrowser = Array.IndexOf(args, "--no-browser") >= 0 || Array.IndexOf(args, "--tray") >= 0;

            if (!File.Exists(Path.Combine(AppDir, "index.html")))
            {
                MessageBox.Show("找不到 app\\index.html。\n請確認 PaperBoard.exe 旁邊有 app 資料夾。", "PaperBoard", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            Directory.CreateDirectory(DataDir);

            // 依序試連接埠：綁得到就用；綁不到的才問問看是不是同一份程式（已在執行就只開視窗）
            Token = RandomToken();
            TcpListener listener = null;
            for (int p = BasePort; p < BasePort + 10 && listener == null; p++)
            {
                try { var l = new TcpListener(IPAddress.Loopback, p); l.ExclusiveAddressUse = true; l.Start(); listener = l; Port = p; }
                catch (SocketException)
                {
                    string who = Ping(p);
                    if (who != null && who.StartsWith("paperboard-desktop") && who.Contains(DataDir.ToLowerInvariant()))
                    {
                        if (!noBrowser && !AskShow(p)) LaunchWindow(p);
                        return;
                    }
                }
            }
            if (listener == null)
            {
                MessageBox.Show("本機連接埠 47820～47829 都被占用，無法啟動。", "PaperBoard", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            Application.EnableVisualStyles();
            UI = new Invoker();
            Shell.Load(ShortHash(DataDir.ToLowerInvariant()));
            var server = new Server(listener);
            var th = new Thread(server.Run); th.IsBackground = true; th.Start();

            tray = new NotifyIcon();
            tray.Icon = TrayIcon();
            tray.Text = "PaperBoard 紙感工作看板";
            var menu = new ContextMenuStrip();
            menu.Items.Add("開啟工作看板", null, delegate { ShowBoard(); });
            miQuick = new ToolStripMenuItem("快記到收件匣", null, delegate { QuickForm.Popup(); });
            menu.Items.Add(miQuick);
            menu.Items.Add("開啟資料資料夾", null, delegate { Process.Start("explorer.exe", "\"" + DataDir + "\""); });
            menu.Items.Add(new ToolStripSeparator());
            miResident = new ToolStripMenuItem("關閉視窗後繼續在背景提醒", null, delegate { Shell.SetResident(!Shell.Resident); });
            miAuto = new ToolStripMenuItem("登入 Windows 時自動啟動", null, delegate
            {
                try { Startup.Set(!Startup.IsOn()); }
                catch (Exception ex) { MessageBox.Show("無法變更自動啟動：" + ex.Message, "PaperBoard", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            });
            menu.Items.Add(miResident);
            menu.Items.Add(miAuto);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("結束", null, delegate { Quit(); });
            menu.Opening += delegate
            {
                miResident.Checked = Shell.Resident;
                miAuto.Checked = Startup.IsOn();
                miQuick.ShortcutKeyDisplayString = Shell.HotkeyOk ? Shell.Hotkey : "";
            };
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += delegate { ShowBoard(); };
            tray.BalloonTipClicked += delegate { PendingOpen = balloonTask; ShowBoard(); };
            tray.Visible = true;
            UI.OnHotkey = delegate { QuickForm.Popup(); };
            Shell.ApplyHotkey();

            if (!noBrowser) LaunchWindow(Port);

            // 視窗關閉、且一段時間沒有心跳：有開「背景提醒」就留著，否則自動結束
            // （背景分頁的計時器可能一分鐘才跑一次，所以給寬一點）
            var watch = new System.Windows.Forms.Timer(); watch.Interval = 15000;
            long started = DateTime.UtcNow.Ticks;
            watch.Tick += delegate
            {
                try { Shell.FireDue(); } catch (Exception ex) { Debug.WriteLine(ex); }
                if (Shell.Resident || noBrowser) return;
                bool edgeAlive = false;
                try { edgeAlive = EdgeProc != null && !EdgeProc.HasExited; } catch { }
                long last = Interlocked.Read(ref LastBeat);
                long idleFrom = last > 0 ? last : started;
                if (!edgeAlive && DateTime.UtcNow.Ticks - idleFrom > TimeSpan.FromMinutes(3).Ticks) Quit();
            };
            watch.Start();
            Application.Run();
        }

        public static void Quit()
        {
            try { UI.ClearHotkey(); } catch { }
            try { tray.Visible = false; tray.Dispose(); } catch { }
            Application.Exit();
            Environment.Exit(0);
        }

        /* 頁面是否還開著：75 秒內有心跳，而且之後沒有收到關閉通知 */
        public static bool PageAlive()
        {
            long beat = Interlocked.Read(ref LastBeat);
            // 關視窗的瞬間瀏覽器可能來不及送出通知，所以也看 Edge 是不是在最後一次心跳之後結束了
            try { var ep = EdgeProc; if (ep != null && ep.HasExited && ep.ExitTime.ToUniversalTime().Ticks > beat) return false; } catch { }
            return beat > Interlocked.Read(ref ByeAt) && DateTime.UtcNow.Ticks - beat < TimeSpan.FromSeconds(75).Ticks;
        }

        /* 顯示系統通知；點一下會開啟看板（帶工作編號時直接打開那件工作）。要在 UI 執行緒呼叫 */
        public static void Balloon(string title, string text, string taskId)
        {
            balloonTask = taskId;
            title = string.IsNullOrWhiteSpace(title) ? "PaperBoard" : title.Trim();
            text = string.IsNullOrWhiteSpace(text) ? "點一下開啟工作看板" : text.Trim();
            if (title.Length > 60) title = title.Substring(0, 59) + "…";
            if (text.Length > 240) text = text.Substring(0, 239) + "…";
            tray.ShowBalloonTip(15000, title, text, ToolTipIcon.Info);
        }

        /* 視窗已經開著就帶到前面，沒有才開新的 */
        public static void ShowBoard()
        {
            IntPtr h = PageAlive() ? Win.FindBoard(PageTitle, EdgeProc) : IntPtr.Zero;
            if (h != IntPtr.Zero) Win.BringToFront(h); else LaunchWindow(Port);
        }

        /* 程式已在執行時又點一次圖示：請原本那一份把視窗叫出來（舊版沒有這個功能就回傳 false） */
        static bool AskShow(int port)
        {
            try
            {
                Win.AllowAnyForeground();
                var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/api/show");
                req.Method = "POST"; req.ContentLength = 0; req.Timeout = 3000; req.Proxy = null;
                req.Headers["X-PB-Show"] = "1";
                using (var res = (HttpWebResponse)req.GetResponse()) return res.StatusCode == HttpStatusCode.NoContent;
            }
            catch { return false; }
        }

        /* 系統匣用圖示檔裡的小尺寸版本（只有四色方塊，比縮小的大圖清楚） */
        static Icon TrayIcon()
        {
            try
            {
                using (var st = typeof(Program).Assembly.GetManifestResourceStream("PaperBoard.ico"))
                    if (st != null) return new Icon(st, SystemInformation.SmallIconSize);
            }
            catch { }
            try { return Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { return SystemIcons.Application; }
        }

        static string ShortHash(string text)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "").Substring(0, 12).ToLowerInvariant();
        }

        static string RandomToken()
        {
            var b = new byte[24];
            using (var r = RandomNumberGenerator.Create()) r.GetBytes(b);
            return BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
        }

        static string Ping(int port)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/api/ping");
                req.Timeout = 800; req.ReadWriteTimeout = 800; req.Proxy = null;
                using (var res = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(res.GetResponseStream(), Encoding.UTF8)) return sr.ReadToEnd().ToLowerInvariant();
            }
            catch { return null; }
        }

        public static string FindEdge()
        {
            foreach (var root in new[] { Microsoft.Win32.Registry.LocalMachine, Microsoft.Win32.Registry.CurrentUser })
            {
                try
                {
                    using (var k = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe"))
                    {
                        var v = k == null ? null : k.GetValue("") as string;
                        if (!string.IsNullOrEmpty(v) && File.Exists(v)) return v;
                    }
                }
                catch { }
            }
            foreach (var env in new[] { "ProgramFiles(x86)", "ProgramFiles", "LocalAppData" })
            {
                var b = Environment.GetEnvironmentVariable(env);
                if (string.IsNullOrEmpty(b)) continue;
                var p = Path.Combine(b, @"Microsoft\Edge\Application\msedge.exe");
                if (File.Exists(p)) return p;
            }
            return null;
        }

        public static void LaunchWindow(int port)
        {
            string url = "http://127.0.0.1:" + port + "/";
            string edge = FindEdge();
            try
            {
                if (edge != null)
                {
                    Directory.CreateDirectory(ProfileDir);
                    var psi = new ProcessStartInfo(edge,
                        "--app=" + url + " --user-data-dir=\"" + ProfileDir + "\" --no-first-run --no-default-browser-check --disable-features=msEdgeSidebarV2 --window-size=1400,900");
                    psi.UseShellExecute = false;
                    var p = Process.Start(psi);
                    if (EdgeProc == null || EdgeProc.HasExited) EdgeProc = p;
                }
                else Process.Start(url);
            }
            catch (Exception ex)
            {
                MessageBox.Show("無法開啟視窗：" + ex.Message + "\n可以手動用瀏覽器開啟 " + url, "PaperBoard", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }

    // 在 UI 執行緒顯示系統對話框用的隱形視窗
    class Invoker : Form
    {
        public Invoker()
        {
            ShowInTaskbar = false; FormBorderStyle = FormBorderStyle.None; Opacity = 0;
            StartPosition = FormStartPosition.Manual; Location = new Point(-32000, -32000); Size = new Size(1, 1);
            var h = Handle; // 建立視窗代碼，讓 Invoke 可用
        }
        public T Run<T>(Func<T> f) { return (T)Invoke(f); }

        // ---------- 全域快速鍵 ----------
        public Action OnHotkey;
        const int HotkeyId = 0x5042;
        bool hotkeySet;
        [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
        public void ClearHotkey() { if (hotkeySet) { UnregisterHotKey(Handle, HotkeyId); hotkeySet = false; } }
        public bool SetHotkey(uint mods, uint vk)
        {
            ClearHotkey();
            hotkeySet = RegisterHotKey(Handle, HotkeyId, mods | 0x4000 /*MOD_NOREPEAT*/, vk);
            return hotkeySet;
        }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312 /*WM_HOTKEY*/ && m.WParam.ToInt32() == HotkeyId && OnHotkey != null) { OnHotkey(); return; }
            base.WndProc(ref m);
        }
    }

    // 找出並帶出已開啟的看板視窗
    static class Win
    {
        delegate bool EnumProc(IntPtr h, IntPtr p);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr p);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder sb, int max);

        public static void AllowAnyForeground() { try { AllowSetForegroundWindow(-1); } catch { } }
        public static void BringToFront(IntPtr h) { if (IsIconic(h)) ShowWindow(h, 9 /*SW_RESTORE*/); SetForegroundWindow(h); }
        public static IntPtr FindBoard(string title, Process edge)
        {
            int edgePid = 0;
            try { if (edge != null && !edge.HasExited) edgePid = edge.Id; } catch { }
            IntPtr byPid = IntPtr.Zero, byTitle = IntPtr.Zero;
            EnumWindows(delegate (IntPtr h, IntPtr p)
            {
                if (!IsWindowVisible(h)) return true;
                var cls = new StringBuilder(64); GetClassName(h, cls, 64);
                if (cls.ToString() != "Chrome_WidgetWin_1") return true;
                var cap = new StringBuilder(512); GetWindowText(h, cap, 512);
                if (cap.Length == 0) return true;
                uint pid; GetWindowThreadProcessId(h, out pid);
                if (edgePid != 0 && pid == (uint)edgePid) { if (byPid == IntPtr.Zero) byPid = h; }
                else if (!string.IsNullOrEmpty(title) && cap.ToString() == title && byTitle == IntPtr.Zero)
                {
                    try { using (var pr = Process.GetProcessById((int)pid)) if (pr.ProcessName.Equals("msedge", StringComparison.OrdinalIgnoreCase)) byTitle = h; } catch { }
                }
                return true;
            }, IntPtr.Zero);
            return byPid != IntPtr.Zero ? byPid : byTitle;
        }
    }

    // 這台電腦專用的設定、提醒排程與快記暫存（%LOCALAPPDATA%\PaperBoard\shell-xxxx.json）
    static class Shell
    {
        public static readonly string[] Hotkeys = { "Ctrl+Alt+Q", "Ctrl+Shift+Space", "Ctrl+Alt+N", "Win+Alt+Q" };
        static readonly object Gate = new object();
        static string file;
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        public static bool Resident = true;
        public static string Hotkey = "Ctrl+Alt+Q";   // 空字串＝不使用
        public static bool HotkeyOk = false;
        static List<Dictionary<string, object>> reminders = new List<Dictionary<string, object>>();
        static List<Dictionary<string, object>> captures = new List<Dictionary<string, object>>();
        static readonly Dictionary<string, long> claimed = new Dictionary<string, long>();

        public static void Load(string hash)
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PaperBoard");
            Directory.CreateDirectory(dir);
            file = Path.Combine(dir, "shell-" + hash + ".json");
            try
            {
                if (!File.Exists(file)) return;
                var d = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(file, Encoding.UTF8));
                if (d.ContainsKey("resident") && d["resident"] is bool) Resident = (bool)d["resident"];
                var hk = d.ContainsKey("hotkey") ? d["hotkey"] as string : null;
                if (hk != null && (hk == "" || Array.IndexOf(Hotkeys, hk) >= 0)) Hotkey = hk;
                reminders = Rows(d, "reminders"); captures = Rows(d, "captures");
            }
            catch (Exception ex)
            {
                // 讀不懂就換新檔，但把原檔留著，避免還沒進看板的快記不見
                Debug.WriteLine(ex);
                try { File.Copy(file, file + ".bad", true); } catch { }
            }
        }
        public static List<Dictionary<string, object>> Rows(Dictionary<string, object> d, string key)
        {
            var list = new List<Dictionary<string, object>>();
            var arr = (d.ContainsKey(key) ? d[key] : null) as System.Collections.IEnumerable;
            if (arr != null && !(arr is string)) foreach (var o in arr) { var x = o as Dictionary<string, object>; if (x != null) list.Add(x); }
            return list;
        }
        static void Save()
        {
            var d = new Dictionary<string, object> { { "resident", Resident }, { "hotkey", Hotkey }, { "reminders", reminders }, { "captures", captures } };
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, Json.Serialize(d), new UTF8Encoding(false));
            if (File.Exists(file)) File.Replace(tmp, file, null, true); else File.Move(tmp, file);
        }
        static string Str(Dictionary<string, object> d, string k, int max)
        {
            var v = d.ContainsKey(k) && d[k] != null ? Convert.ToString(d[k]) : "";
            return v.Length > max ? v.Substring(0, max) : v;
        }
        static long NowMs() { return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds; }

        public static void SetResident(bool on) { lock (Gate) { Resident = on; Save(); } }
        /* 以下兩個要在 UI 執行緒呼叫 */
        public static bool SetHotkey(string hk)
        {
            lock (Gate) { Hotkey = hk; Save(); }
            return ApplyHotkey();
        }
        public static bool ApplyHotkey()
        {
            HotkeyOk = false;
            if (Hotkey == "") { Program.UI.ClearHotkey(); return true; }
            uint mods = 0, vk = 0;
            foreach (var part in Hotkey.Split('+'))
            {
                if (part == "Ctrl") mods |= 2; else if (part == "Alt") mods |= 1; else if (part == "Shift") mods |= 4; else if (part == "Win") mods |= 8;
                else if (part == "Space") vk = 0x20; else vk = part[0];
            }
            HotkeyOk = Program.UI.SetHotkey(mods, vk);
            return HotkeyOk;
        }

        // ---------- 提醒：頁面每次變更就送來整份「還沒到的提醒」 ----------
        public static int SetReminders(List<Dictionary<string, object>> items)
        {
            var list = new List<Dictionary<string, object>>();
            foreach (var x in items)
            {
                long at; if (!long.TryParse(Str(x, "at", 20), out at) || at <= 0) continue;
                list.Add(new Dictionary<string, object> { { "id", Str(x, "id", 20) }, { "at", at }, { "title", Str(x, "title", 200) }, { "body", Str(x, "body", 300) } });
                if (list.Count >= 500) break;
            }
            lock (Gate) { reminders = list; Save(); }
            return list.Count;
        }
        /* 頁面開著時由頁面提醒；超過 3 分鐘還沒處理（例如視窗被系統休眠）才由程式補上 */
        public static void FireDue()
        {
            var due = new List<Dictionary<string, object>>();
            long now = NowMs(), limit = Program.PageAlive() ? now - 180000 : now;
            lock (Gate)
            {
                foreach (var x in reminders) if (Convert.ToInt64(x["at"]) <= limit) due.Add(x);
                if (due.Count == 0) return;
                foreach (var x in due) reminders.Remove(x);
                Save();
            }
            if (due.Count == 1)
            {
                var t = Str(due[0], "title", 200);
                Program.Balloon("🔔 " + (t == "" ? "未命名工作" : t), Str(due[0], "body", 300), Str(due[0], "id", 20));
                return;
            }
            var sb = new StringBuilder();
            for (int i = 0; i < due.Count && i < 5; i++) sb.Append("・").Append(Str(due[i], "title", 40)).Append("\n");
            Program.Balloon("🔔 " + due.Count + " 個工作提醒", sb.ToString(), null);
        }

        // ---------- 快記：先存在本機，頁面來拿並確認存好後才刪 ----------
        public static void AddCapture(string text)
        {
            lock (Gate)
            {
                captures.Add(new Dictionary<string, object> { { "id", Guid.NewGuid().ToString("N") }, { "text", text }, { "at", NowMs() } });
                Save();
            }
        }
        /* 同一則一分鐘內只給一個視窗，避免開兩個視窗時重複建立 */
        public static List<Dictionary<string, object>> TakeCaptures()
        {
            var list = new List<Dictionary<string, object>>();
            long now = NowMs();
            lock (Gate)
                foreach (var x in captures)
                {
                    var id = Str(x, "id", 40); long until;
                    if (claimed.TryGetValue(id, out until) && until > now) continue;
                    claimed[id] = now + 60000; list.Add(x);
                }
            return list;
        }
        public static void AckCaptures(ICollection<string> ids)
        {
            lock (Gate)
            {
                int n = captures.RemoveAll(delegate (Dictionary<string, object> x) { return ids.Contains(Str(x, "id", 40)); });
                foreach (var id in ids) claimed.Remove(id);
                if (n > 0) Save();
            }
        }
    }

    // 登入 Windows 時自動啟動（預設關閉，只有使用者自己打開才會寫入）
    static class Startup
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        static string Name() { return "PaperBoard-" + Path.GetFileName(Program.ProfileDir).Replace("Profile-", ""); }
        static string Helper() { return Path.Combine(Path.GetDirectoryName(Program.ProfileDir), "PaperBoardStart.exe"); }
        public static bool IsOn()
        {
            try { using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue(Name()) != null; }
            catch { return false; }
        }
        public static void Set(bool on)
        {
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (!on) { k.DeleteValue(Name(), false); return; }
                // 程式可能放在雲端硬碟，登入當下還沒掛載；所以先啟動本機的小幫手，等程式檔出現再開
                Directory.CreateDirectory(Path.GetDirectoryName(Helper()));
                try { File.Copy(Application.ExecutablePath, Helper(), true); } catch (IOException) { if (!File.Exists(Helper())) throw; }
                k.SetValue(Name(), "\"" + Helper() + "\" --wait-start \"" + Application.ExecutablePath + "\"");
            }
        }
        public static void WaitAndStart(string exe)
        {
            if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return;
            for (int i = 0; i < 120; i++)
            {
                if (File.Exists(exe))
                {
                    try { var psi = new ProcessStartInfo(exe, "--tray"); psi.UseShellExecute = false; psi.WorkingDirectory = Path.GetDirectoryName(exe); Process.Start(psi); return; }
                    catch (Exception ex) { Debug.WriteLine(ex); }
                }
                Thread.Sleep(5000);
            }
        }
    }

    // 「快記」小視窗：任何程式中按快速鍵叫出，Enter 存進收件匣，Esc 取消
    class QuickForm : Form
    {
        static QuickForm current;
        readonly TextBox box; readonly Label hint;
        public static void Popup()
        {
            if (current != null && !current.IsDisposed) { current.Activate(); current.box.Focus(); return; }
            current = new QuickForm(); current.Show(); current.Activate(); current.box.Focus();
        }
        QuickForm()
        {
            Text = "PaperBoard 快記"; FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true;
            BackColor = Color.FromArgb(253, 246, 227); Size = new Size(560, 112); StartPosition = FormStartPosition.Manual;
            var area = Screen.FromPoint(Cursor.Position).WorkingArea;
            Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + area.Height / 4);
            var title = new Label { Text = "快記到收件匣", Location = new Point(18, 12), AutoSize = true, ForeColor = Color.FromArgb(120, 90, 40), Font = new Font("Microsoft JhengHei UI", 9.5f, FontStyle.Bold) };
            box = new TextBox { Location = new Point(20, 38), Width = 520, Font = new Font("Microsoft JhengHei UI", 13f), MaxLength = 500, BorderStyle = BorderStyle.FixedSingle };
            hint = new Label { Text = "Enter 儲存 · Shift＋Enter 存好再記一則 · Esc 取消", Location = new Point(18, 80), AutoSize = true, ForeColor = Color.FromArgb(130, 120, 100), Font = new Font("Microsoft JhengHei UI", 9f) };
            Controls.Add(title); Controls.Add(box); Controls.Add(hint);
            box.KeyDown += delegate (object o, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; Close(); }
                else if (e.KeyCode == Keys.Enter)
                {
                    e.SuppressKeyPress = true;
                    var t = box.Text.Trim();
                    if (t == "") { if (!e.Shift) Close(); return; }
                    try { Shell.AddCapture(t); }
                    catch (Exception ex) { hint.ForeColor = Color.Firebrick; hint.Text = "沒有存成功：" + ex.Message; return; }
                    if (e.Shift) { box.Clear(); hint.Text = "已記下「" + (t.Length > 18 ? t.Substring(0, 18) + "…" : t) + "」，可以繼續輸入"; }
                    else Close();
                }
            };
            // 點到別處：沒打字就收起來，有打字則留著，避免內容不見
            Deactivate += delegate { if (box.Text.Trim() == "" && !IsDisposed) BeginInvoke(new Action(Close)); };
            FormClosed += delegate { current = null; };
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var pen = new Pen(Color.FromArgb(200, 170, 110))) e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }
    }

    class Server
    {
        readonly TcpListener listener;
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        static readonly Regex SafeName = new Regex(@"^[A-Za-z0-9][A-Za-z0-9._\-]{0,119}$");
        static readonly HashSet<string> RunnableExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            ".exe",".com",".bat",".cmd",".ps1",".psm1",".psd1",".vbs",".vbe",".js",".jse",".wsf",".wsh",".msi",".msp",".msix",".appx",
            ".scr",".pif",".cpl",".hta",".reg",".lnk",".url",".jar",".appref-ms",".application",".gadget",".inf",".sys",".dll" };
        const int MaxBody = 64 * 1024 * 1024;

        public Server(TcpListener l) { listener = l; }

        public void Run()
        {
            while (true)
            {
                TcpClient c;
                try { c = listener.AcceptTcpClient(); } catch { return; }
                ThreadPool.QueueUserWorkItem(delegate { Handle(c); });
            }
        }

        class Req { public string Method, Path, Query; public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); public byte[] Body; }

        void Handle(TcpClient c)
        {
            using (c)
            {
                try
                {
                    c.ReceiveTimeout = 30000; c.SendTimeout = 30000;
                    var s = c.GetStream();
                    var req = Read(s);
                    if (req == null) return;
                    Route(req, s);
                }
                catch (Exception ex) { try { Debug.WriteLine(ex); } catch { } }
            }
        }

        static Req Read(NetworkStream s)
        {
            var head = new MemoryStream();
            int matched = 0, b;
            while (matched < 4)
            {
                b = s.ReadByte();
                if (b < 0) return null;
                head.WriteByte((byte)b);
                if (head.Length > 32768) return null;
                matched = (b == (matched % 2 == 0 ? '\r' : '\n')) ? matched + 1 : (b == '\r' ? 1 : 0);
            }
            var lines = Encoding.ASCII.GetString(head.ToArray()).Split(new[] { "\r\n" }, StringSplitOptions.None);
            var first = lines[0].Split(' ');
            if (first.Length < 2) return null;
            var r = new Req { Method = first[0].ToUpperInvariant() };
            var target = first[1];
            int q = target.IndexOf('?');
            r.Path = q >= 0 ? target.Substring(0, q) : target;
            r.Query = q >= 0 ? target.Substring(q + 1) : "";
            for (int i = 1; i < lines.Length; i++)
            {
                int k = lines[i].IndexOf(':');
                if (k > 0) r.Headers[lines[i].Substring(0, k).Trim()] = lines[i].Substring(k + 1).Trim();
            }
            int len = 0;
            string cl;
            if (r.Headers.TryGetValue("Content-Length", out cl)) int.TryParse(cl, out len);
            if (len < 0 || len > MaxBody) return null;
            r.Body = new byte[len];
            int got = 0;
            while (got < len) { int n = s.Read(r.Body, got, len - got); if (n <= 0) return null; got += n; }
            return r;
        }

        static string QueryValue(Req r, string key)
        {
            foreach (var part in r.Query.Split('&'))
            {
                int i = part.IndexOf('=');
                if (i > 0 && Uri.UnescapeDataString(part.Substring(0, i)) == key) return Uri.UnescapeDataString(part.Substring(i + 1).Replace('+', ' '));
            }
            return null;
        }

        static void Send(NetworkStream s, int code, string type, byte[] body, Dictionary<string, string> extra)
        {
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(code).Append(' ').Append(code == 200 ? "OK" : code == 204 ? "No Content" : code == 404 ? "Not Found" : code == 403 ? "Forbidden" : code == 400 ? "Bad Request" : code == 409 ? "Conflict" : "Error").Append("\r\n");
            sb.Append("Content-Type: ").Append(type).Append("\r\n");
            sb.Append("Content-Length: ").Append(body == null ? 0 : body.Length).Append("\r\n");
            sb.Append("Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n");
            if (extra != null) foreach (var kv in extra) sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
            sb.Append("\r\n");
            var h = Encoding.ASCII.GetBytes(sb.ToString());
            s.Write(h, 0, h.Length);
            if (body != null && body.Length > 0) s.Write(body, 0, body.Length);
        }
        static void SendJson(NetworkStream s, int code, object o) { Send(s, code, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(Json.Serialize(o)), null); }
        static void SendErr(NetworkStream s, int code, string msg) { SendJson(s, code, new Dictionary<string, object> { { "error", msg } }); }

        static bool HostOk(Req r)
        {
            string host;
            return r.Headers.TryGetValue("Host", out host) && (host == "127.0.0.1:" + Program.Port || host == "localhost:" + Program.Port);
        }

        void Route(Req r, NetworkStream s)
        {
            if (!HostOk(r)) { SendErr(s, 403, "host"); return; }

            if (r.Method == "GET" && (r.Path == "/" || r.Path == "/index.html")) { ServeIndex(s); return; }
            if (r.Method == "GET" && r.Path == "/api/ping")
            {
                Send(s, 200, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("paperboard-desktop " + Program.Version + " " + Program.DataDir.ToLowerInvariant()), null);
                return;
            }
            if (r.Method == "GET" && r.Path == "/favicon.ico") { Send(s, 404, "text/plain", null, null); return; }
            if (!r.Path.StartsWith("/api/")) { Send(s, 404, "text/plain", null, null); return; }

            // 再點一次程式圖示時用：只會把視窗叫出來。自訂標頭讓一般網頁無法跨網域呼叫
            if (r.Method == "POST" && r.Path == "/api/show")
            {
                if (!r.Headers.ContainsKey("X-PB-Show") || r.Headers.ContainsKey("Origin")) { SendErr(s, 403, "show"); return; }
                Program.UI.Run<bool>(delegate { Program.ShowBoard(); return true; });
                Send(s, 204, "text/plain", null, null); return;
            }

            // 以下都要權杖；瀏覽器若帶 Origin，必須是本服務自己
            string origin, token;
            if (r.Headers.TryGetValue("Origin", out origin) && origin != "http://127.0.0.1:" + Program.Port && origin != "http://localhost:" + Program.Port) { SendErr(s, 403, "origin"); return; }
            if (!r.Headers.TryGetValue("X-PB-Token", out token) || !FixedEquals(token, Program.Token)) { SendErr(s, 403, "token"); return; }
            if (r.Method != "POST" && r.Method != "GET") { SendErr(s, 400, "method"); return; }

            try
            {
                switch (r.Path)
                {
                    case "/api/heartbeat":
                        { var hb = Body(r); if (hb.ContainsKey("title")) Program.PageTitle = hb["title"] as string ?? ""; }
                        Interlocked.Exchange(ref Program.LastBeat, DateTime.UtcNow.Ticks); Send(s, 204, "text/plain", null, null); return;
                    case "/api/bye": Interlocked.Exchange(ref Program.ByeAt, DateTime.UtcNow.Ticks); Send(s, 204, "text/plain", null, null); return;
                    case "/api/reminders": SendJson(s, 200, new Dictionary<string, object> { { "count", Shell.SetReminders(Shell.Rows(Body(r), "items")) } }); return;
                    case "/api/notify": Notify(r, s); return;
                    case "/api/capture/take":
                        {
                            var open = Interlocked.Exchange(ref Program.PendingOpen, null);
                            SendJson(s, 200, new Dictionary<string, object> { { "items", Shell.TakeCaptures() }, { "open", open } }); return;
                        }
                    case "/api/capture/ack": CaptureAck(r, s); return;
                    case "/api/shell": ShellSettings(r, s); return;
                    case "/api/info": SendJson(s, 200, new Dictionary<string, object> { { "version", Program.Version }, { "dataDir", Program.DataDir }, { "baseDir", Program.BaseDir } }); return;
                    case "/api/data/list": DataList(s); return;
                    case "/api/data/read": DataRead(r, s); return;
                    case "/api/data/write": DataWrite(r, s); return;
                    case "/api/data/delete": DataDelete(r, s); return;
                    case "/api/open": OpenPath(r, s); return;
                    case "/api/reveal": Reveal(r, s); return;
                    case "/api/stat": Stat(r, s); return;
                    case "/api/locate": Locate(r, s); return;
                    case "/api/pick": Pick(r, s); return;
                    case "/api/ical": IcalFetch(r, s); return;
                    case "/api/open-data-dir": Process.Start("explorer.exe", "\"" + Program.DataDir + "\""); Send(s, 204, "text/plain", null, null); return;
                }
                SendErr(s, 404, "not found");
            }
            catch (ArgumentException ex) { SendErr(s, 400, ex.Message); }
            catch (Exception ex) { SendErr(s, 500, ex.Message); }
        }

        static void Notify(Req r, NetworkStream s)
        {
            if (r.Method != "POST") { SendErr(s, 400, "method"); return; }
            var b = Body(r);
            string title = b.ContainsKey("title") ? b["title"] as string : null, body = b.ContainsKey("body") ? b["body"] as string : null;
            string id = b.ContainsKey("id") && b["id"] != null ? Convert.ToString(b["id"]) : null;
            Program.UI.Run<bool>(delegate { Program.Balloon(title, body, id); return true; });
            Send(s, 204, "text/plain", null, null);
        }
        static void CaptureAck(Req r, NetworkStream s)
        {
            if (r.Method != "POST") { SendErr(s, 400, "method"); return; }
            var b = Body(r); var ids = new HashSet<string>();
            var arr = (b.ContainsKey("ids") ? b["ids"] : null) as System.Collections.IEnumerable;
            if (arr != null && !(arr is string)) foreach (var o in arr) if (o is string) ids.Add((string)o);
            Shell.AckCaptures(ids);
            Send(s, 204, "text/plain", null, null);
        }
        /* GET 讀設定；POST 只改有帶的項目 */
        static void ShellSettings(Req r, NetworkStream s)
        {
            if (r.Method == "POST")
            {
                var b = Body(r);
                if (b.ContainsKey("resident") && b["resident"] is bool) Shell.SetResident((bool)b["resident"]);
                if (b.ContainsKey("autostart") && b["autostart"] is bool) Startup.Set((bool)b["autostart"]);
                if (b.ContainsKey("hotkey"))
                {
                    var hk = b["hotkey"] as string ?? "";
                    if (hk != "" && Array.IndexOf(Shell.Hotkeys, hk) < 0) throw new ArgumentException("不支援這組快速鍵");
                    Program.UI.Run<bool>(delegate { return Shell.SetHotkey(hk); });
                }
            }
            SendJson(s, 200, new Dictionary<string, object> { { "resident", Shell.Resident }, { "autostart", Startup.IsOn() }, { "hotkey", Shell.Hotkey }, { "hotkeyOk", Shell.HotkeyOk }, { "hotkeys", Shell.Hotkeys } });
        }

        static bool FixedEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int d = 0; for (int i = 0; i < a.Length; i++) d |= a[i] ^ b[i];
            return d == 0;
        }

        static void ServeIndex(NetworkStream s)
        {
            string html = File.ReadAllText(Path.Combine(Program.AppDir, "index.html"), Encoding.UTF8);
            var info = new Dictionary<string, object> { { "token", Program.Token }, { "port", Program.Port }, { "version", Program.Version }, { "dataDir", Program.DataDir } };
            string inject = "<script>window.PB_DESKTOP=" + Json.Serialize(info).Replace("</", "<\\/") + ";</script>";
            int i = html.IndexOf("<head>", StringComparison.OrdinalIgnoreCase);
            html = i >= 0 ? html.Insert(i + 6, inject) : inject + html;
            Send(s, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html),
                new Dictionary<string, string> { { "Content-Security-Policy", "frame-ancestors 'none'" }, { "X-Frame-Options", "DENY" } });
        }

        // ---------- data 資料夾（只允許單純檔名，不能跳出資料夾） ----------
        static string DataPath(Req r)
        {
            var name = QueryValue(r, "name");
            if (name == null || !SafeName.IsMatch(name) || name.Contains("..")) throw new ArgumentException("檔名不合法");
            return Path.Combine(Program.DataDir, name);
        }
        static void DataList(NetworkStream s)
        {
            var list = new List<object>();
            foreach (var f in new DirectoryInfo(Program.DataDir).GetFiles())
            {
                if (!SafeName.IsMatch(f.Name)) continue;
                list.Add(new Dictionary<string, object> { { "name", f.Name }, { "size", f.Length }, { "mtime", ToMs(f.LastWriteTimeUtc) } });
            }
            SendJson(s, 200, list);
        }
        static long ToMs(DateTime utc) { return (long)(utc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds; }
        static void DataRead(Req r, NetworkStream s)
        {
            var p = DataPath(r);
            if (!File.Exists(p)) { SendErr(s, 404, "NotFoundError"); return; }
            byte[] bytes = null;
            for (int i = 0; i < 5 && bytes == null; i++)
            {
                try { using (var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { bytes = new byte[fs.Length]; int got = 0; while (got < bytes.Length) { int n = fs.Read(bytes, got, bytes.Length - got); if (n <= 0) break; got += n; } } }
                catch (IOException) { Thread.Sleep(150); }
            }
            if (bytes == null) { SendErr(s, 500, "檔案被占用，稍後再試"); return; }
            Send(s, 200, "application/octet-stream", bytes, new Dictionary<string, string> { { "X-Mtime", ToMs(File.GetLastWriteTimeUtc(p)).ToString() } });
        }
        static void DataWrite(Req r, NetworkStream s)
        {
            if (r.Method != "POST") { SendErr(s, 400, "method"); return; }
            var p = DataPath(r);
            Backup(p);
            var tmp = p + ".tmp-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            File.WriteAllBytes(tmp, r.Body);
            for (int i = 0; ; i++)
            {
                try
                {
                    if (File.Exists(p)) File.Replace(tmp, p, null, true); else File.Move(tmp, p);
                    break;
                }
                catch (IOException) { if (i >= 8) { try { File.Delete(tmp); } catch { } throw; } Thread.Sleep(200); }
                catch (UnauthorizedAccessException) { if (i >= 8) { try { File.Delete(tmp); } catch { } throw; } Thread.Sleep(200); }
            }
            SendJson(s, 200, new Dictionary<string, object> { { "ok", true }, { "mtime", ToMs(File.GetLastWriteTimeUtc(p)) }, { "size", new FileInfo(p).Length } });
        }
        // 每個檔案每天留一份覆寫前的備份，最多 14 份，放在 data\backups
        static void Backup(string p)
        {
            try
            {
                if (!File.Exists(p)) return;
                var dir = Path.Combine(Program.DataDir, "backups");
                Directory.CreateDirectory(dir);
                var name = Path.GetFileNameWithoutExtension(p) + "." + DateTime.Now.ToString("yyyyMMdd") + Path.GetExtension(p);
                var dest = Path.Combine(dir, name);
                if (File.Exists(dest)) return;
                File.Copy(p, dest);
                var prefix = Path.GetFileNameWithoutExtension(p) + ".";
                var olds = new List<FileInfo>();
                foreach (var f in new DirectoryInfo(dir).GetFiles(prefix + "*" + Path.GetExtension(p))) olds.Add(f);
                olds.Sort(delegate (FileInfo a, FileInfo b) { return string.CompareOrdinal(b.Name, a.Name); });
                for (int i = 14; i < olds.Count; i++) { try { olds[i].Delete(); } catch { } }
            }
            catch { }
        }
        static void DataDelete(Req r, NetworkStream s)
        {
            if (r.Method != "POST") { SendErr(s, 400, "method"); return; }
            var p = DataPath(r);
            if (File.Exists(p)) { Backup(p); File.Delete(p); }
            Send(s, 204, "text/plain", null, null);
        }

        // ---------- iCal 行事曆：只接受 https 網址，最多 10 MB，逾時 25 秒 ----------
        static void IcalFetch(Req r, NetworkStream s)
        {
            if (r.Method != "POST") { SendErr(s, 400, "method"); return; }
            var url = (Body(r).ContainsKey("url") ? Body(r)["url"] as string : null) ?? "";
            url = url.Trim();
            if (url.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase)) url = "https://" + url.Substring(9);
            Uri uri;
            if (url.Length > 2000 || !Uri.TryCreate(url, UriKind.Absolute, out uri) || uri.Scheme != Uri.UriSchemeHttps) throw new ArgumentException("請貼上 https:// 開頭的 iCal 網址");
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2
            var req = (HttpWebRequest)WebRequest.Create(uri);
            req.Timeout = 25000; req.ReadWriteTimeout = 25000;
            req.UserAgent = "PaperBoard/" + Program.Version;
            req.AllowAutoRedirect = true; req.MaximumAutomaticRedirections = 5;
            req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            try
            {
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    if (resp.ResponseUri.Scheme != Uri.UriSchemeHttps) { SendErr(s, 502, "行事曆網址被轉向到非加密連線，已停止"); return; }
                    using (var st = resp.GetResponseStream())
                    using (var ms = new MemoryStream())
                    {
                        var buf = new byte[65536]; int n;
                        while ((n = st.Read(buf, 0, buf.Length)) > 0)
                        {
                            ms.Write(buf, 0, n);
                            if (ms.Length > 10 * 1024 * 1024) { SendErr(s, 502, "行事曆檔案超過 10 MB"); return; }
                        }
                        Send(s, 200, "text/calendar; charset=utf-8", ms.ToArray(), null);
                    }
                }
            }
            catch (WebException ex)
            {
                var hr = ex.Response as HttpWebResponse;
                if (hr != null) SendErr(s, 502, "行事曆伺服器回應 HTTP " + (int)hr.StatusCode + ((int)hr.StatusCode == 404 ? "（網址可能已失效或重設）" : ""));
                else SendErr(s, 502, "無法連到行事曆：" + ex.Message);
            }
        }

        // ---------- 本機檔案 ----------
        static Dictionary<string, object> Body(Req r)
        {
            var txt = Encoding.UTF8.GetString(r.Body ?? new byte[0]);
            return string.IsNullOrWhiteSpace(txt) ? new Dictionary<string, object>() : Json.Deserialize<Dictionary<string, object>>(txt);
        }
        static string CleanPath(object raw)
        {
            var p = raw as string;
            if (string.IsNullOrWhiteSpace(p) || p.Length > 2000) throw new ArgumentException("路徑不合法");
            p = p.Trim().Trim('"');
            foreach (var ch in p) if (ch < 32) throw new ArgumentException("路徑不合法");
            if (!(Regex.IsMatch(p, @"^[A-Za-z]:\\") || p.StartsWith(@"\\"))) throw new ArgumentException("只接受完整路徑，例如 D:\\資料\\檔案.docx");
            return p;
        }
        static void OpenPath(Req r, NetworkStream s)
        {
            if (r.Method != "POST") { SendErr(s, 400, "method"); return; }
            var p = CleanPath(Body(r)["path"]);
            bool isDir = Directory.Exists(p);
            if (!isDir && !File.Exists(p)) { SendErr(s, 404, "找不到這個檔案或資料夾"); return; }
            if (!isDir && RunnableExt.Contains(Path.GetExtension(p))) { SendErr(s, 403, "為了安全，程式和捷徑類檔案不會直接執行，請改用「在檔案總管顯示」"); return; }
            if (isDir) Process.Start("explorer.exe", "\"" + p + "\"");
            else { var psi = new ProcessStartInfo(p); psi.UseShellExecute = true; Process.Start(psi); }
            Send(s, 204, "text/plain", null, null);
        }
        static void Reveal(Req r, NetworkStream s)
        {
            if (r.Method != "POST") { SendErr(s, 400, "method"); return; }
            var p = CleanPath(Body(r)["path"]);
            if (File.Exists(p) || Directory.Exists(p)) Process.Start("explorer.exe", "/select,\"" + p + "\"");
            else
            {
                var parent = Path.GetDirectoryName(p);
                if (parent != null && Directory.Exists(parent)) Process.Start("explorer.exe", "\"" + parent + "\"");
                else { SendErr(s, 404, "找不到這個位置"); return; }
            }
            Send(s, 204, "text/plain", null, null);
        }
        static void Stat(Req r, NetworkStream s)
        {
            if (r.Method != "POST") { SendErr(s, 400, "method"); return; }
            var b = Body(r);
            var arr = (b.ContainsKey("paths") ? b["paths"] : null) as System.Collections.IEnumerable;
            var outList = new List<object>();
            if (arr != null && !(arr is string))
                foreach (var o in arr)
                {
                    string p = null;
                    try { p = CleanPath(o); } catch { }
                    bool d = p != null && Directory.Exists(p), f = p != null && !d && File.Exists(p);
                    outList.Add(new Dictionary<string, object> { { "exists", d || f }, { "isDir", d } });
                    if (outList.Count >= 500) break;
                }
            SendJson(s, 200, outList);
        }
        // 從檔案總管拖進來的檔案，瀏覽器只給檔名與大小、不給完整路徑：
        // 到目前開著的檔案總管視窗（以及桌面、下載、文件）找同名的檔案或資料夾，大小與修改時間相符的優先
        static void Locate(Req r, NetworkStream s)
        {
            if (r.Method != "POST") { SendErr(s, 400, "method"); return; }
            var b = Body(r);
            var arr = (b.ContainsKey("items") ? b["items"] : null) as System.Collections.IEnumerable;
            var items = new List<Dictionary<string, object>>();
            if (arr != null && !(arr is string))
                foreach (var o in arr) { var d = o as Dictionary<string, object>; if (d != null) items.Add(d); if (items.Count >= 50) break; }
            var folders = Program.UI.Run<List<string>>(delegate { return ExplorerFolders(); }) ?? new List<string>();
            foreach (var sf in new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.CommonDesktopDirectory, Environment.SpecialFolder.MyDocuments })
            {
                try { var f = Environment.GetFolderPath(sf); if (!string.IsNullOrEmpty(f)) folders.Add(f); } catch { }
            }
            try { folders.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")); } catch { }
            var outList = new List<object>();
            foreach (var it in items)
            {
                string name = it.ContainsKey("name") ? it["name"] as string : null;
                bool isDir = it.ContainsKey("isDir") && it["isDir"] is bool && (bool)it["isDir"];
                long size = -1; double mtime = 0;
                try { if (it.ContainsKey("size") && it["size"] != null) size = Convert.ToInt64(it["size"]); } catch { }
                try { if (it.ContainsKey("mtime") && it["mtime"] != null) mtime = Convert.ToDouble(it["mtime"]); } catch { }
                string best = null; int bestScore = -1;
                if (!string.IsNullOrEmpty(name) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
                    foreach (var dir in folders)
                    {
                        string full;
                        try { full = Path.Combine(dir, name); } catch { continue; }
                        int score = -1;
                        try
                        {
                            if (isDir) { if (Directory.Exists(full)) score = 1; }
                            else if (File.Exists(full))
                            {
                                var fi = new FileInfo(full); score = 0;
                                if (size >= 0 && fi.Length == size) score += 2;
                                if (mtime > 0)
                                {
                                    double ms = (fi.LastWriteTimeUtc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
                                    if (Math.Abs(ms - mtime) < 3000) score += 1;
                                }
                            }
                        }
                        catch { }
                        if (score > bestScore) { bestScore = score; best = full; }
                    }
                outList.Add(best);
            }
            SendJson(s, 200, new Dictionary<string, object> { { "paths", outList } });
        }
        static List<string> ExplorerFolders()
        {
            var list = new List<string>();
            try
            {
                var t = Type.GetTypeFromProgID("Shell.Application");
                if (t == null) return list;
                object sh = Activator.CreateInstance(t);
                object wins = t.InvokeMember("Windows", System.Reflection.BindingFlags.InvokeMethod, null, sh, null);
                int count = Convert.ToInt32(wins.GetType().InvokeMember("Count", System.Reflection.BindingFlags.GetProperty, null, wins, null));
                for (int i = 0; i < count; i++)
                {
                    try
                    {
                        object w = wins.GetType().InvokeMember("Item", System.Reflection.BindingFlags.InvokeMethod, null, wins, new object[] { i });
                        if (w == null) continue;
                        object doc = w.GetType().InvokeMember("Document", System.Reflection.BindingFlags.GetProperty, null, w, null);
                        object folder = doc.GetType().InvokeMember("Folder", System.Reflection.BindingFlags.GetProperty, null, doc, null);
                        object self = folder.GetType().InvokeMember("Self", System.Reflection.BindingFlags.GetProperty, null, folder, null);
                        string path = self.GetType().InvokeMember("Path", System.Reflection.BindingFlags.GetProperty, null, self, null) as string;
                        if (!string.IsNullOrEmpty(path) && Directory.Exists(path) && !list.Contains(path)) list.Add(path);
                    }
                    catch { }
                }
                Marshal.ReleaseComObject(sh);
            }
            catch { }
            return list;
        }
        static void Pick(Req r, NetworkStream s)
        {
            if (r.Method != "POST") { SendErr(s, 400, "method"); return; }
            var b = Body(r);
            bool folder = (b.ContainsKey("kind") ? b["kind"] as string : "") == "folder";
            bool multi = b.ContainsKey("multi") && b["multi"] is bool && (bool)b["multi"];
            string[] picked = Program.UI.Run<string[]>(delegate { return folder ? Dialogs.PickFolder() : Dialogs.PickFiles(multi); });
            SendJson(s, 200, new Dictionary<string, object> { { "paths", picked ?? new string[0] } });
        }
    }

    static class Dialogs
    {
        static Form Owner()
        {
            var f = new Form { ShowInTaskbar = false, TopMost = true, FormBorderStyle = FormBorderStyle.None, Opacity = 0, StartPosition = FormStartPosition.CenterScreen, Size = new Size(1, 1) };
            f.Show(); f.Activate();
            return f;
        }
        public static string[] PickFiles(bool multi)
        {
            using (var owner = Owner())
            using (var d = new OpenFileDialog { Title = "選擇要連結的檔案", Multiselect = multi, CheckFileExists = true, DereferenceLinks = false, Filter = "所有檔案 (*.*)|*.*" })
                return d.ShowDialog(owner) == DialogResult.OK ? d.FileNames : null;
        }
        public static string[] PickFolder()
        {
            using (var owner = Owner())
            {
                var dlg = (IFileOpenDialog)new FileOpenDialogRCW();
                try
                {
                    uint opts; dlg.GetOptions(out opts);
                    dlg.SetOptions(opts | 0x20 /*PICKFOLDERS*/ | 0x40 /*FORCEFILESYSTEM*/ | 0x800 /*PATHMUSTEXIST*/);
                    dlg.SetTitle("選擇要連結的資料夾");
                    if (dlg.Show(owner.Handle) != 0) return null;
                    IShellItem item; dlg.GetResult(out item);
                    string path; item.GetDisplayName(0x80058000 /*SIGDN_FILESYSPATH*/, out path);
                    return string.IsNullOrEmpty(path) ? null : new[] { path };
                }
                catch (COMException) { return null; }
                finally { Marshal.ReleaseComObject(dlg); }
            }
        }

        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")] class FileOpenDialogRCW { }

        [ComImport, Guid("d57c7288-d4ad-4768-be02-9d969532d960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IFileOpenDialog
        {
            [PreserveSig] int Show(IntPtr parent);
            void SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
            void SetFileTypeIndex(uint iFileType);
            void GetFileTypeIndex(out uint piFileType);
            void Advise(IntPtr pfde, out uint pdwCookie);
            void Unadvise(uint dwCookie);
            void SetOptions(uint fos);
            void GetOptions(out uint pfos);
            void SetDefaultFolder(IShellItem psi);
            void SetFolder(IShellItem psi);
            void GetFolder(out IShellItem ppsi);
            void GetCurrentSelection(out IShellItem ppsi);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
            void GetResult(out IShellItem ppsi);
            void AddPlace(IShellItem psi, int fdap);
            void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
            void Close(int hr);
            void SetClientGuid(ref Guid guid);
            void ClearClientData();
            void SetFilter(IntPtr pFilter);
            void GetResults(out IntPtr ppenum);
            void GetSelectedItems(out IntPtr ppsai);
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
            void GetParent(out IShellItem ppsi);
            void GetDisplayName(uint sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string ppszName);
            void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
            void Compare(IShellItem psi, uint hint, out int piOrder);
        }
    }
}
