// ============================================================================
// ctyunkeep v2.1 — TeleAgent 星辰超级智能体：本地保活 + 云端实例保活 + 手动登录 + 每日积分
// ----------------------------------------------------------------------------
// 基于 v1.1/v1.2 的托盘保活程序扩展而来，保持"单文件、静默托盘"的设计。
// 编译（与原仓库一致的 Windows 自带 csc，C# 5 语法）：
//   csc /nologo /target:winexe /out:KeepAlive.exe ^
//       /reference:System.Windows.Forms.dll /reference:System.Drawing.dll ^
//       /reference:System.Numerics.dll ^
//       KeepAliveTray.cs
// 登录方式：前台窗口手动登录（参考 CtyunHelper 的"验证码展示给用户手动输入"思路）——
//   账号密码不再从任何文件读取，全部在托盘菜单「手动登录」窗口里填写；
//   滑块验证码图显示在窗口里由用户点击缺口位置，程序据此完成校验并登录。
//   accounts.txt 仅记录已登录过的账号名（不含密码）；token 缓存用于免重复登录。
// 风险：涉及第三方平台私有接口，随时可能变更；请仅用于自己的账号。
// ============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

internal static class KeepAliveTray
{
    // ---------------- 原有常量 ----------------
    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint esFlags);

    private const byte VK_F15 = 0x74;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint ES_CONTINUOUS = 0x80000000;
    private const uint ES_SYSTEM_REQUIRED = 0x00000001;
    private const uint ES_DISPLAY_REQUIRED = 0x00000002;
    private const string RUN_KEY_PATH = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const int PULSE_BASE_MS = 100000;
    private const int PULSE_JITTER_MS = 19000;
    private const long MAX_LOG_BYTES = 512 * 1024;
    private const string APP_VERSION = "3.0";   // 统一版：托盘登录/积分 + Click 三通道协议级保活

    // ---------------- 新增：平台接口常量 ----------------
    private const string AUTH_API = "https://www.teleai.com.cn/teleai-api";
    private const string AGENT_BASE = "https://agent.teleai.com.cn/superCowork/sapi";
    private const string MGR_BASE = "https://agent.teleai.com.cn/teleagent-manager/v1";
    private const string SUPER_CLIENT_ID = "Z2veLLEHhZfq3hb5hWIwqJuPajIuasYi";
    private const string SUPER_REDIRECT =
        "https://agent.teleai.com.cn/superCowork/sapi/cowork/auth?source=4&state=https://agent.teleai.com.cn/teleagent";
    private const string AUTH_REFERER = "https://www.teleai.com.cn/master-auth";
    private const string UA =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/137.0.0.0 Safari/537.36";

    private const int CLOUD_REFRESH_SEC = 300;          // 云端实例保活基准间隔（秒）
    private const int CLOUD_REFRESH_JITTER_SEC = 25;    // 云端保活随机浮动 ±25 秒 → 275~325 秒
    private const int CLAIM_HOUR_START = 9;             // 每日积分领取窗口起始（北京时间，含）
    private const int CLAIM_HOUR_END = 10;              // 每日积分领取窗口结束（北京时间，不含）
    private const int RELOGIN_MARGIN_MS = 10 * 60 * 1000; // token 剩余不足 10 分钟则重登

    // ---------------- 运行状态 ----------------
    private static readonly Random intervalRandom = new Random();   // UI 线程：本地保活间隔
    private static readonly Random workerRandom = new Random();     // 后台线程：云端间隔 + 积分随机时刻
    private static NotifyIcon trayIcon;
    private static System.Windows.Forms.Timer pulseTimer;
    private static string logFile;
    private static string exeDir;
    private static bool workerStop;
    private static Thread workerThread;
    private static readonly object logLock = new object();
    private static List<Session> sessions = new List<Session>();
    private static Form uiAnchor;   // UI 线程锚点，供后台线程 Invoke 弹前台登录窗口

    // =========================================================================
    // 会话（每个账号一套 Cookie/JWT）
    // =========================================================================
    private class Session
    {
        public string User;
        public string Pass;
        public CookieContainer Jar;
        public string Token;
        public long ExpMs;
        public string LastClaimDate;
        public string ClaimTargetDate;    // 随机领取时刻所属日期（北京时间 yyyy-MM-dd）
        public int ClaimTargetMin = -1;   // 今日随机领取时刻（北京时间当天分钟数，-1=未生成）
        public int FailCount;
        public string State = "未登录";
        public bool SkipAutoLogin;   // 用户取消登录后不再自动弹窗，直到手动触发
    }

    private class HttpResult
    {
        public int Status;
        public string Body;
        public string FinalUrl;
        public WebHeaderCollection Headers;
    }

    // 兼容入口：单独编译本文件为旧版 KeepAlive.exe 时使用。
    // 统一版由 /main:UnifiedMain 指定入口，这个方法不会作为程序入口。
    [STAThread]
    private static void Main() { StartTray(); }

    // 统一版里由 UnifiedMain.Main 调用（STA 由统一入口保证）。
    public static void StartTray()
    {
        exeDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
        if (string.IsNullOrEmpty(exeDir)) exeDir = AppDomain.CurrentDomain.BaseDirectory;

        // 日志改为 exe 同目录，便于随手查看和打包带走
        logFile = Path.Combine(exeDir, "heartbeat.log");

        try
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += new ThreadExceptionEventHandler(OnThreadException);
            AppDomain.CurrentDomain.UnhandledException += new UnhandledExceptionEventHandler(OnDomainException);
        }
        catch (Exception) { }

        bool createdNew;
        string mutexName = @"Global\KeepAliveTray_SingleInstance";
        Mutex mutex = new Mutex(false, mutexName, out createdNew);
        if (!createdNew)
        {
            // 已有旧实例占用：结束它（尤其旧版带 bug 的进程），再抢占 Mutex，保证新版能启动
            WriteLog(Stamp() + " old instance detected, terminating it before startup");
            try
            {
                foreach (Process old in Process.GetProcessesByName("KeepAlive"))
                {
                    if (old.Id == Process.GetCurrentProcess().Id) continue;
                    try { old.Kill(); old.WaitForExit(3000); }
                    catch (Exception) { }
                }
            }
            catch (Exception) { }
            try
            {
                createdNew = mutex.WaitOne(3000, false);
            }
            catch (Exception) { }
            if (!createdNew)
            {
                WriteLog(Stamp() + " startup skipped: could not acquire mutex after killing old instance");
                return;
            }
        }
        GC.KeepAlive(mutex);

        try
        {
            RegistryKey runKey = Registry.CurrentUser.CreateSubKey(RUN_KEY_PATH);
            runKey.SetValue("KeepAliveTray", "\"" + Application.ExecutablePath + "\"");
            runKey.Close();
        }
        catch (Exception) { }

        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        ServicePointManager.ServerCertificateValidationCallback = delegate { return true; };

        sessions = LoadAccounts(Path.Combine(exeDir, "accounts.txt"));
        WriteLog(Stamp() + " ctyunkeep v" + APP_VERSION + " starting, accounts=" + sessions.Count.ToString());
        foreach (Session s in SessionSnapshot()) LoadCachedToken(s);

        uiAnchor = new Form();  // 不显示，仅作为 UI 线程 Invoke 锚点
        uiAnchor.CreateControl();

        trayIcon = new NotifyIcon();
        trayIcon.Icon = System.Drawing.SystemIcons.Shield;
        trayIcon.Text = "保活 v" + APP_VERSION + "（" + sessions.Count.ToString() + " 账号 + Click）";
        ContextMenuStrip menu = new ContextMenuStrip();
        menu.Items.Add("手动登录（账号+密码+滑块）", null, new EventHandler(OnManualLogin));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("立即本地保活一次（F15）", null, new EventHandler(OnLocalPulse));
        menu.Items.Add("立即云端保活一次（实例+换票）", null, new EventHandler(OnCloudPulse));
        menu.Items.Add("立即领取今日积分", null, new EventHandler(OnClaimNow));
        menu.Items.Add(new ToolStripSeparator());
        ToolStripMenuItem clickSw = new ToolStripMenuItem("Click 三通道保活（已启用）");
        clickSw.Checked = true;
        clickSw.Click += new EventHandler(OnToggleClick);
        menu.Items.Add(clickSw);
        menu.Items.Add("Click 状态 / 立即重连", null, new EventHandler(OnClickStatus));
        menu.Items.Add("打开日志", null, new EventHandler(OnOpenLog));
        menu.Items.Add(new ToolStripSeparator());
        ToolStripMenuItem autoStart = new ToolStripMenuItem("开机自动启动");
        autoStart.Click += new EventHandler(OnToggleAutoStart);
        autoStart.Checked = IsAutoStartEnabled();
        menu.Items.Add(autoStart);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出保活", null, new EventHandler(OnExit));
        trayIcon.ContextMenuStrip = menu;
        trayIcon.DoubleClick += new EventHandler(OnPulseNow);
        trayIcon.Visible = true;

        SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED);

        pulseTimer = new System.Windows.Forms.Timer();
        pulseTimer.Interval = NextInterval();
        pulseTimer.Tick += new EventHandler(OnTick);
        pulseTimer.Start();

        workerStop = false;
        workerThread = new Thread(new ThreadStart(WorkerLoop));
        workerThread.IsBackground = true;
        workerThread.Start();

        WriteLog(Stamp() + " keepalive v" + APP_VERSION + " started silently in background, local interval "
                 + (PULSE_BASE_MS - PULSE_JITTER_MS) + "~" + (PULSE_BASE_MS + PULSE_JITTER_MS)
                 + "ms random, cloud interval "
                 + (CLOUD_REFRESH_SEC - CLOUD_REFRESH_JITTER_SEC) + "~"
                 + (CLOUD_REFRESH_SEC + CLOUD_REFRESH_JITTER_SEC) + "s random");
        WriteLog(Stamp() + " Click three-channel monitor active: tokens auto-discovered after manual login");
        Pulse("startup");
        Application.Run();
    }

    private static int NextInterval()
    {
        return intervalRandom.Next(PULSE_BASE_MS - PULSE_JITTER_MS, PULSE_BASE_MS + PULSE_JITTER_MS + 1);
    }

    private static void OnTick(object sender, EventArgs e)
    {
        Pulse("timer");
        int next = NextInterval();
        pulseTimer.Interval = next;
        WriteLog(Stamp() + " next local pulse scheduled in " + next + "ms");
    }

    // 双击托盘：只做本地保活（与 F15 定时一致）
    private static void OnPulseNow(object sender, EventArgs e)
    {
        Pulse("manual-doubleclick");
    }

    // 右键菜单：单独本地保活
    private static void OnLocalPulse(object sender, EventArgs e)
    {
        Pulse("manual-local");
    }

    // 右键菜单：单独云端保活
    private static void OnCloudPulse(object sender, EventArgs e)
    {
        ThreadPool.QueueUserWorkItem(delegate { CloudRoundAll(); });
    }

    private static void Pulse(string source)
    {
        try
        {
            keybd_event(VK_F15, 0, 0, UIntPtr.Zero);
            Thread.Sleep(30);
            keybd_event(VK_F15, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED);
            WriteLog(Stamp() + " local heartbeat ok (" + source + ")");
        }
        catch (Exception err)
        {
            WriteLog(Stamp() + " ERROR: local heartbeat: " + err.Message);
        }
    }

    // =========================================================================
    // 后台主循环：登录 → 积分 → 云端保活
    // =========================================================================
    private static void WorkerLoop()
    {
        int loopCount = 0;
        while (!workerStop)
        {
            loopCount++;
            foreach (Session s in SessionSnapshot())
            {
                if (workerStop) break;
                try
                {
                    if (!EnsureLogin(s))
                    {
                        s.State = "登录失败";
                        continue;
                    }
                    if (NeedClaim(s)) ClaimDaily(s);
                    CloudRound(s);
                }
                catch (Exception ex)
                {
                    s.FailCount++;
                    WriteLog(Stamp() + " worker error [" + Mask(s.User) + "]: " + ex.Message);
                    if (s.FailCount >= 3) { s.Token = null; s.FailCount = 0; }
                }
            }
            UpdateTrayText();
            int waitSec = NextCloudInterval();
            for (int i = 0; i < waitSec && !workerStop; i++) Thread.Sleep(1000);
        }
        WriteLog(Stamp() + " background worker stopped");
    }

    // 云端保活间隔：300 ± 25 秒
    private static int NextCloudInterval()
    {
        return workerRandom.Next(CLOUD_REFRESH_SEC - CLOUD_REFRESH_JITTER_SEC,
                                 CLOUD_REFRESH_SEC + CLOUD_REFRESH_JITTER_SEC + 1);
    }

    private static void CloudRoundAll()
    {
        foreach (Session s in SessionSnapshot())
        {
            try { if (EnsureLogin(s)) CloudRound(s); }
            catch (Exception ex) { WriteLog(Stamp() + " manual cloud round error: " + ex.Message); }
        }
        UpdateTrayText();
    }

    private static void UpdateTrayText()
    {
        try
        {
            if (trayIcon == null) return;
            int ok = 0;
            foreach (Session s in SessionSnapshot()) if (!string.IsNullOrEmpty(s.Token)) ok++;
            trayIcon.Text = "保活运行中 v" + APP_VERSION + "（云端 " + ok + "/" + sessions.Count + " 在线）";
        }
        catch (Exception) { }
    }

    // =========================================================================
    // 账号读取：accounts.txt（仅账号名，绝不含密码）
    // 密码只在手动登录窗口里输入，仅存于内存用于本次登录，不落盘。
    // =========================================================================
    private static List<Session> LoadAccounts(string path)
    {
        List<Session> result = new List<Session>();
        if (!File.Exists(path))
        {
            // 首次运行：自动生成空模板，便于用户直观看到账号清单位置
            try
            {
                StringBuilder tpl = new StringBuilder();
                tpl.AppendLine("# TeleAgent 账号清单（仅账号名，绝不含密码）");
                tpl.AppendLine("# 账号请通过托盘菜单「手动登录」添加，登录成功后会自动写入");
                tpl.AppendLine("# 由此程序维护，请勿手动填写密码");
                File.WriteAllText(path, tpl.ToString(), Encoding.UTF8);
                WriteLog(Stamp() + " accounts.txt created (empty template) at " + path);
            }
            catch (Exception ex)
            {
                WriteLog(Stamp() + " create accounts.txt failed: " + ex.Message);
            }
            return result;
        }
        string[] lines;
        try { lines = File.ReadAllLines(path, Encoding.UTF8); }
        catch (Exception ex) { WriteLog(Stamp() + " read accounts.txt failed: " + ex.Message); return result; }

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            // 兼容旧格式：若用户仍写 账号:密码，只取冒号前的账号，密码丢弃
            int p = line.IndexOfAny(new char[] { ':', '\uFF1A', ',', '\uFF0C', '=', '\t', ' ' });
            string user = (p > 0 ? line.Substring(0, p) : line).Trim().ToLowerInvariant();
            if (user.Length == 0) continue;
            Session s = new Session();
            s.User = user;
            s.Pass = null;                 // 密码不再从文件读取
            s.Jar = new CookieContainer();
            s.State = "待手动登录";
            s.SkipAutoLogin = true;        // 无密码，绝不自动弹窗
            result.Add(s);
            WriteLog(Stamp() + " account loaded (no password): " + Mask(s.User));
        }
        if (result.Count == 0) WriteLog(Stamp() + " no account found in accounts.txt");
        return result;
    }

    private static void SaveAccountNames()
    {
        try
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# 仅保存账号名（不含密码），密码请在托盘菜单「手动登录」里输入");
            foreach (Session s in SessionSnapshot())
                if (!string.IsNullOrEmpty(s.User)) sb.AppendLine(s.User);
            File.WriteAllText(Path.Combine(exeDir, "accounts.txt"), sb.ToString(), Encoding.UTF8);
        }
        catch (Exception ex) { WriteLog(Stamp() + " save accounts.txt failed: " + ex.Message); }
    }

    // 快照遍历：后台保活线程与前台登录窗口可能同时增删 sessions，直接 foreach 会抛"集合已修改"
    private static List<Session> SessionSnapshot()
    {
        lock (sessions) { return new List<Session>(sessions); }
    }

    private static string Mask(string user)
    {
        if (string.IsNullOrEmpty(user)) return "(空)";
        if (user.Length <= 3) return "***";
        return user.Substring(0, 3) + "****" + user.Substring(user.Length - 2);
    }

    // =========================================================================
    // 登录：RSA 公钥 → 滑块 → AES-GCM 密码 → accountNameLogin → operationToken
    // =========================================================================
    private static bool EnsureLogin(Session s)
    {
        if (!string.IsNullOrEmpty(s.Token) && s.ExpMs > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + RELOGIN_MARGIN_MS)
        {
            s.State = "在线";
            return true;
        }
        if (!string.IsNullOrEmpty(s.Token) && s.ExpMs == 0)
        {
            // 无法解析 exp：用 userCenter 探活
            try
            {
                HttpResult r = ApiGet(s, "/user/portal/companyStore/userCenter");
                if (r.Status == 200 && r.Body.IndexOf("current_points_balance") >= 0)
                {
                    s.State = "在线";
                    return true;
                }
            }
            catch (Exception) { /* 失效则等待手动登录 */ }
        }
        // 密码不落盘，无法自动重登：提示用户从托盘菜单手动登录
        s.State = "待手动登录";
        if (!s.SkipAutoLogin)
        {
            WriteLog(Stamp() + " token expired/invalid [" + Mask(s.User) + "] — manual login required (tray menu)");
            s.SkipAutoLogin = true; // 只记一次，避免每 5 分钟刷日志
        }
        return false;
    }

    private static bool DoLogin(Session s, object captcha)
    {
        try
        {
            WriteLog(Stamp() + " login start [" + Mask(s.User) + "]");
            s.Jar = new CookieContainer();

            // 1) RSA 公钥
            HttpResult keyRes = Req(AUTH_API + "/upms/public/auth/getRsaPublicKey", "GET", null,
                AuthHeaders(), s.Jar, true, 20000);
            object keyObj = Json.Parse(keyRes.Body);
            if (DictStr(keyObj, "code") != "10980001")
                throw new Exception("获取公钥失败: " + DictStr(keyObj, "message"));
            object keyData = DictObj(keyObj, "data");
            string publicKey = DictStr(keyData, "publicKey");
            string keyId = DictStr(keyData, "keyId");
            if (string.IsNullOrEmpty(publicKey) || string.IsNullOrEmpty(keyId))
                throw new Exception("公钥响应缺少 publicKey/keyId");

            // 2) 滑块验证码：由前台登录窗口手动点选后传入，这里不再自动识别

            // 3) AES-GCM 加密密码 + RSA-OAEP-SHA256 封装密钥
            byte[] aesKey = RandomBytes(16);
            byte[] iv = RandomBytes(12);
            long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string requestId = Guid.NewGuid().ToString();
            string aad = "loginName=" + s.User + "&keyId=" + keyId
                       + "&timestamp=" + timestamp.ToString(CultureInfo.InvariantCulture)
                       + "&requestId=" + requestId + "&clientId=" + SUPER_CLIENT_ID;

            byte[] cipher, tag;
            AesGcmEncrypt(aesKey, iv, Encoding.UTF8.GetBytes(aad), Encoding.UTF8.GetBytes(s.Pass), out cipher, out tag);
            byte[] keyIv = new byte[28];
            Array.Copy(aesKey, 0, keyIv, 0, 16);
            Array.Copy(iv, 0, keyIv, 16, 12);
            byte[] encryptedKeyIv = RsaOaepSha256Encrypt(publicKey, keyIv);

            StringBuilder body = new StringBuilder();
            body.Append("{\"loginName\":").Append(Json.Quote(s.User));
            body.Append(",\"keyId\":").Append(Json.Quote(keyId));
            body.Append(",\"timestamp\":").Append(timestamp.ToString(CultureInfo.InvariantCulture));
            body.Append(",\"requestId\":").Append(Json.Quote(requestId));
            body.Append(",\"redirectUri\":").Append(Json.Quote(SUPER_REDIRECT));
            body.Append(",\"clientId\":").Append(Json.Quote(SUPER_CLIENT_ID));
            body.Append(",\"encryptedKeyIv\":").Append(Json.Quote(Convert.ToBase64String(encryptedKeyIv)));
            body.Append(",\"ciphertext\":").Append(Json.Quote(Convert.ToBase64String(cipher)));
            body.Append(",\"tag\":").Append(Json.Quote(Convert.ToBase64String(tag)));
            body.Append(",\"invitationCode\":\"\"");
            body.Append(",\"captchaCheckResult\":").Append(Json.Serialize(captcha));
            body.Append(",\"publicKey\":").Append(Json.Quote(publicKey));
            body.Append("}");

            Dictionary<string, string> h = AuthHeaders();
            h["Content-Type"] = "application/json";
            HttpResult loginRes = Req(AUTH_API + "/upms/public/auth/accountNameLogin", "POST", body.ToString(), h, s.Jar, true, 25000);
            object loginObj = Json.Parse(loginRes.Body);
            string code = DictStr(loginObj, "code");
            if (code != "10980001")
                throw new Exception("登录失败: " + DictStr(loginObj, "message") + " (code=" + code + ")");

            object loginData = DictObj(loginObj, "data");
            string redirect = DictStr(loginData, "redirectUri");
            if (string.IsNullOrEmpty(redirect)) redirect = SUPER_REDIRECT;
            if (redirect.IndexOf("agent.teleai.com.cn", StringComparison.OrdinalIgnoreCase) < 0)
                throw new Exception("回跳地址不是 agent 域，可能已变更");

            // 4) GET 回跳拿 Set-Cookie: operationToken
            HttpResult cb = Req(redirect, "GET", null, AuthHeaders(), s.Jar, true, 25000);
            string token = ExtractToken(s.Jar, cb);
            if (string.IsNullOrEmpty(token)) throw new Exception("回跳后未拿到 operationToken");

            s.Token = token;
            s.ExpMs = JwtExpMs(token);
            s.FailCount = 0;
            s.State = "在线";
            SaveCachedToken(s);
            WriteLog(Stamp() + " login OK [" + Mask(s.User) + "], token len=" + token.Length.ToString()
                     + ", exp=" + (s.ExpMs == 0 ? "unknown" : DateTimeOffset.FromUnixTimeMilliseconds(s.ExpMs).ToString("yyyy-MM-dd HH:mm")));
            return true;
        }
        catch (Exception ex)
        {
            s.Token = null;
            WriteLog(Stamp() + " login FAILED [" + Mask(s.User) + "]: " + ex.Message);
            return false;
        }
    }

    private static Dictionary<string, string> AuthHeaders()
    {
        Dictionary<string, string> h = new Dictionary<string, string>();
        h["User-Agent"] = UA;
        h["Origin"] = "https://www.teleai.com.cn";
        h["Referer"] = AUTH_REFERER;
        h["Accept"] = "application/json, text/plain, */*";
        return h;
    }

    private static object SolveCaptcha()
    {
        for (int i = 0; i < 6; i++)
        {
            if (i > 0) Thread.Sleep(2000);
            HttpResult r = Req(AUTH_API + "/upms/public/captcha/get", "POST",
                "{\"captchaType\":\"blockPuzzle\"}", JsonPostHeaders(), new CookieContainer(), true, 20000);
            object obj = Json.Parse(r.Body);
            object d = DictObj(obj, "repData");
            string origB64 = DictStr(d, "originalImageBase64");
            string secretKey = DictStr(d, "secretKey");
            string token = DictStr(d, "token");
            if (string.IsNullOrEmpty(origB64) || string.IsNullOrEmpty(secretKey))
                throw new Exception("验证码图获取失败");

            int x;
            try { x = SolveOffset(Convert.FromBase64String(origB64)); }
            catch (Exception) { WriteLog(Stamp() + " slider image solve failed, retry " + (i + 1)); continue; }

            string pointJson = "{\"x\":" + x.ToString(CultureInfo.InvariantCulture) + ",\"y\":5}";
            string encPoint = AesEcbString(secretKey, pointJson);
            string checkBody = "{\"captchaType\":\"blockPuzzle\",\"pointJson\":" + Json.Quote(encPoint)
                             + ",\"token\":" + Json.Quote(token) + "}";
            HttpResult chk = Req(AUTH_API + "/upms/public/captcha/check", "POST", checkBody,
                JsonPostHeaders(), new CookieContainer(), true, 20000);
            object chkObj = Json.Parse(chk.Body);
            if (DictStr(chkObj, "repCode") == "0000")
            {
                string verification = AesEcbString(secretKey, token + "---" + pointJson);
                object res = new Dictionary<string, object>();
                ((Dictionary<string, object>)res)["captchaVerification"] = verification;
                WriteLog(Stamp() + " slider passed (x=" + x.ToString() + ", try " + (i + 1) + ")");
                return res;
            }
            WriteLog(Stamp() + " slider check failed, retry " + (i + 1));
        }
        throw new Exception("滑块连续 6 次未通过");
    }

    // 在原始图中找白色描边的拼图缺口，返回拖拽距离（缺口左上角 x - 2）
    private static int SolveOffset(byte[] pngBytes)
    {
        using (MemoryStream ms = new MemoryStream(pngBytes))
        using (Bitmap bmp = new Bitmap(ms))
        {
            int w = bmp.Width, h = bmp.Height;
            bool[,] seen = new bool[w, h];
            int best = -1, bestN = 0;
            int[] dx = { -1, 0, 1, -1, 1, -1, 0, 1 };
            int[] dy = { -1, -1, -1, 0, 0, 1, 1, 1 };
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    if (seen[x, y] || !IsWhite(bmp.GetPixel(x, y))) continue;
                    Queue<int> qx = new Queue<int>(), qy = new Queue<int>();
                    qx.Enqueue(x); qy.Enqueue(y); seen[x, y] = true;
                    int n = 0, minX = x;
                    while (qx.Count > 0)
                    {
                        int cx = qx.Dequeue(), cy = qy.Dequeue();
                        n++;
                        if (cx < minX) minX = cx;
                        for (int k = 0; k < 8; k++)
                        {
                            int nx = cx + dx[k], ny = cy + dy[k];
                            if (nx < 0 || ny < 0 || nx >= w || ny >= h || seen[nx, ny]) continue;
                            if (!IsWhite(bmp.GetPixel(nx, ny))) continue;
                            seen[nx, ny] = true;
                            qx.Enqueue(nx); qy.Enqueue(ny);
                        }
                    }
                    if (n > 60 && n > bestN) { bestN = n; best = minX; }
                }
            }
            if (best < 0) throw new Exception("滑块图未识别到缺口");
            return Math.Max(0, best - 2);
        }
    }

    private static bool IsWhite(Color c)
    {
        int mn = Math.Min(c.R, Math.Min(c.G, c.B));
        int mx = Math.Max(c.R, Math.Max(c.G, c.B));
        return mn > 225 && (mx - mn) < 18;
    }

    // =========================================================================
    // 积分：每日登录积分（100/天）
    // =========================================================================
    private static bool NeedClaim(Session s)
    {
        string today = BeijingToday();
        if (s.LastClaimDate == today) return false;

        // 每天在 9:00~10:00（北京时间）之间生成一个随机领取时刻，当天固定不变。
        // 到点后才领；没到点就跳过，等下一轮云端保活循环（约 5 分钟）再检查。
        if (s.ClaimTargetDate != today || s.ClaimTargetMin < 0)
        {
            s.ClaimTargetDate = today;
            s.ClaimTargetMin = workerRandom.Next(CLAIM_HOUR_START * 60, CLAIM_HOUR_END * 60);
            WriteLog(Stamp() + " [" + Mask(s.User) + "] today's random claim time set to "
                     + (s.ClaimTargetMin / 60).ToString("00") + ":" + (s.ClaimTargetMin % 60).ToString("00")
                     + " Beijing");
        }
        DateTime bjNow = DateTime.UtcNow.AddHours(8);
        int nowMinute = bjNow.Hour * 60 + bjNow.Minute;
        if (nowMinute < s.ClaimTargetMin)
        {
            WriteLog(Stamp() + " [" + Mask(s.User) + "] claim not due yet (now "
                     + bjNow.Hour.ToString("00") + ":" + bjNow.Minute.ToString("00")
                     + ", target " + (s.ClaimTargetMin / 60).ToString("00") + ":"
                     + (s.ClaimTargetMin % 60).ToString("00") + ")");
            return false;
        }

        // 到点后先探查 checkDayTask，若当天已领取则直接记录，避免重复请求
        try
        {
            HttpResult r = ApiGet(s, "/user/portal/companyStore/v3/checkDayTask?theme=light");
            if (r.Status == 200)
            {
                string b = r.Body;
                if (b.IndexOf("daily_login", StringComparison.OrdinalIgnoreCase) >= 0
                    && (b.IndexOf("already", StringComparison.OrdinalIgnoreCase) >= 0
                        || b.IndexOf("received", StringComparison.OrdinalIgnoreCase) >= 0
                        || b.IndexOf("claimed", StringComparison.OrdinalIgnoreCase) >= 0
                        || b.IndexOf("已领取", StringComparison.Ordinal) >= 0))
                {
                    s.LastClaimDate = today;
                    return false;
                }
            }
        }
        catch (Exception) { }
        return true;
    }

    private static void ClaimDaily(Session s)
    {
        try
        {
            HttpResult r = ApiGet(s, "/user/portal/companyStore/checkTask?type=daily_login");
            s.LastClaimDate = BeijingToday();
            WriteLog(Stamp() + " claim daily points [" + Mask(s.User) + "]: HTTP " + r.Status.ToString()
                     + " body=" + Trim(r.Body, 160));
        }
        catch (Exception ex)
        {
            WriteLog(Stamp() + " claim failed [" + Mask(s.User) + "]: " + ex.Message);
            if (ex.Message.IndexOf("401") >= 0) s.Token = null;
        }
    }

    private static void OnClaimNow(object sender, EventArgs e)
    {
        ThreadPool.QueueUserWorkItem(delegate
        {
            foreach (Session s in SessionSnapshot())
            {
                try { if (EnsureLogin(s)) ClaimDaily(s); }
                catch (Exception ex) { WriteLog(Stamp() + " manual claim error: " + ex.Message); }
            }
        });
    }

    // =========================================================================
    // 前台手动登录窗口：账号 + 密码 + 滑块验证码（用户手动点缺口）
    // 参考 CtyunHelper 的"验证码图片展示给用户手动输入"交互，密码只留内存不落盘。
    // =========================================================================
    private class LoginForm : Form
    {
        private TextBox txtUser, txtPass;
        private PictureBox picCaptcha;
        private TrackBar slider;
        private Label lblStatus, lblCaptchaHint;
        private Button btnRefresh, btnLogin, btnCancel;
        private string captchaSecret, captchaToken;
        private byte[] captchaImage;
        private Bitmap captchaBmp;
        private Bitmap jigsawBmp;      // 小拼图块（透明 PNG），跟随滑块移动
        private int jigsawTop = 45;    // 拼图形状在 jigsaw 图内的 y 起点
        private int clickX = -1;
        private bool busy;
        private Session target;

        public LoginForm(Session s)
        {
            target = s;
            Text = "手动登录 TeleAgent";
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ClientSize = new Size(470, 492);

            Label l1 = new Label(); l1.Text = "账号"; l1.Left = 18; l1.Top = 20; l1.Width = 56;
            txtUser = new TextBox(); txtUser.Left = 80; txtUser.Top = 16; txtUser.Width = 370;
            // 账号框留空：每次都可登录任意账号（含第二个），已登录的账号会预填以便重登
            txtUser.Text = (s == null ? "" : s.User);

            Label l2 = new Label(); l2.Text = "密码"; l2.Left = 18; l2.Top = 54; l2.Width = 56;
            txtPass = new TextBox(); txtPass.Left = 80; txtPass.Top = 50; txtPass.Width = 370;
            txtPass.PasswordChar = '*';
            txtPass.UseSystemPasswordChar = false;

            lblStatus = new Label(); lblStatus.Left = 18; lblStatus.Top = 86; lblStatus.Width = 430;
            lblStatus.Height = 36; lblStatus.Text = "请填写账号密码，然后点击「获取验证码」";

            btnRefresh = new Button(); btnRefresh.Text = "获取/刷新验证码";
            btnRefresh.Left = 18; btnRefresh.Top = 126; btnRefresh.Width = 130;
            btnRefresh.Click += new EventHandler(OnRefreshCaptcha);

            lblCaptchaHint = new Label(); lblCaptchaHint.Left = 158; lblCaptchaHint.Top = 130;
            lblCaptchaHint.Width = 292; lblCaptchaHint.Height = 30;
            lblCaptchaHint.Text = "验证码未加载";

            picCaptcha = new PictureBox(); picCaptcha.Left = 18; picCaptcha.Top = 164;
            picCaptcha.Width = 434; picCaptcha.Height = 168;
            picCaptcha.SizeMode = PictureBoxSizeMode.Normal;
            picCaptcha.BorderStyle = BorderStyle.FixedSingle;
            picCaptcha.MouseClick += new MouseEventHandler(OnPicClick);

            // 滑动条：拖拽把拼图滑块移到缺口位置；与点击图片两种方式等价
            Label slideHint = new Label(); slideHint.Left = 18; slideHint.Top = 336; slideHint.Width = 434;
            slideHint.Height = 20; slideHint.Text = "① 拖动下方滑块，把深色拼图块移到图中白色缺口处（也可直接点缺口）";
            slider = new TrackBar(); slider.Left = 18; slider.Top = 356; slider.Width = 434;
            slider.Height = 42; slider.Minimum = 0; slider.Maximum = 434; slider.Value = 0;
            slider.TickFrequency = 20; slider.Enabled = false;
            slider.Scroll += new EventHandler(OnSliderScroll);

            btnLogin = new Button(); btnLogin.Text = "登录";
            btnLogin.Left = 252; btnLogin.Top = 408; btnLogin.Width = 88;
            btnLogin.Click += new EventHandler(OnLogin);
            btnCancel = new Button(); btnCancel.Text = "取消";
            btnCancel.Left = 352; btnCancel.Top = 408; btnCancel.Width = 100;
            btnCancel.DialogResult = DialogResult.Cancel;

            Label note = new Label(); note.Left = 18; note.Top = 450; note.Width = 434;
            note.Height = 30;
            note.Text = "密码只用于本次登录，不写入任何文件。";

            Controls.AddRange(new Control[] { l1, txtUser, l2, txtPass, lblStatus, btnRefresh,
                                              lblCaptchaHint, picCaptcha, slideHint, slider,
                                              btnLogin, btnCancel, note });
            AcceptButton = btnLogin;
            CancelButton = btnCancel;
            this.FormClosing += new FormClosingEventHandler(OnFormClosing);
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            // 释放验证码图片资源，避免 GDI+ 句柄泄漏
            if (captchaBmp != null) { captchaBmp.Dispose(); captchaBmp = null; }
            if (jigsawBmp != null) { jigsawBmp.Dispose(); jigsawBmp = null; }
            captchaImage = null;
            if (picCaptcha.Image != null) { picCaptcha.Image.Dispose(); picCaptcha.Image = null; }
        }

        private void SetBusy(bool value)
        {
            busy = value;
            btnLogin.Enabled = !value;
            btnRefresh.Enabled = !value;
            txtUser.Enabled = !value;
            txtPass.Enabled = !value;
            slider.Enabled = (!value) && (captchaImage != null);
            Cursor = value ? Cursors.WaitCursor : Cursors.Default;
            Application.DoEvents();
        }

        private void OnRefreshCaptcha(object sender, EventArgs e)
        {
            if (busy) return;
            SetBusy(true);
            clickX = -1;
            lblStatus.Text = "正在获取滑块验证码…";
            try
            {
                HttpResult r = Req(AUTH_API + "/upms/public/captcha/get", "POST",
                    "{\"captchaType\":\"blockPuzzle\"}", JsonPostHeaders(),
                    new CookieContainer(), true, 20000);
                object obj = Json.Parse(r.Body);
                object d = DictObj(obj, "repData");
                string b64 = DictStr(d, "originalImageBase64");
                string jigB64 = DictStr(d, "jigsawImageBase64");
                captchaSecret = DictStr(d, "secretKey");
                captchaToken = DictStr(d, "token");
                if (string.IsNullOrEmpty(b64) || string.IsNullOrEmpty(captchaSecret))
                    throw new Exception("验证码响应缺少图片或密钥");
                captchaImage = Convert.FromBase64String(b64);
                Bitmap newBmp;
                using (MemoryStream ms = new MemoryStream(captchaImage))
                {
                    newBmp = new Bitmap(ms);
                }
                captchaImage = null;   // 原始字节不再需要，释放引用
                if (picCaptcha.Image != null) picCaptcha.Image.Dispose();
                captchaBmp = newBmp;

                // 小拼图块（透明 PNG）：叠加到背景图上，随滑块移动
                if (jigsawBmp != null) { jigsawBmp.Dispose(); jigsawBmp = null; }
                if (!string.IsNullOrEmpty(jigB64))
                {
                    try
                    {
                        byte[] jb = Convert.FromBase64String(jigB64);
                        using (MemoryStream jms = new MemoryStream(jb))
                        {
                            jigsawBmp = new Bitmap(jms);
                        }
                        // 自动检测拼图形状在 jig 图内的 y 起点（跳过全透明行）
                        jigsawTop = FindJigsawTop(jigsawBmp);
                    }
                    catch (Exception) { jigsawBmp = null; }
                }

                // 图片按原始尺寸显示，滑块范围与图片实际宽度对齐，保证坐标精确
                picCaptcha.Width = captchaBmp.Width;
                picCaptcha.Height = captchaBmp.Height;
                slider.Maximum = captchaBmp.Width;
                slider.Value = 0;
                slider.Enabled = true;
                clickX = 0;
                DrawMark();   // 初始就把拼图块画在起点
                lblStatus.Text = "拖动下方滑块，把拼图块对准图中缺口位置，然后点「登录」";
                lblCaptchaHint.Text = "图片 " + captchaBmp.Width.ToString() + "x" + captchaBmp.Height.ToString() + "，请拖动滑块";
            }
            catch (Exception ex)
            {
                lblStatus.Text = "验证码获取失败：" + ex.Message;
                lblCaptchaHint.Text = "加载失败，可重试";
            }
            finally { SetBusy(false); }
        }

        private void OnPicClick(object sender, MouseEventArgs e)
        {
            if (captchaImage == null || busy) return;
            // 点图片与拖滑块等价：把点击位置换算成滑块值并同步
            int val = Math.Max(0, Math.Min(slider.Maximum, e.X));
            slider.Value = val;
            clickX = val;
            DrawMark();
            lblStatus.Text = "已记录缺口位置 X=" + clickX.ToString() + "，点「登录」完成验证";
        }

        private void OnSliderScroll(object sender, EventArgs e)
        {
            if (captchaImage == null || busy) return;
            clickX = slider.Value;
            DrawMark();
            lblStatus.Text = "滑块位置 X=" + clickX.ToString() + "，对准缺口后点「登录」";
        }

        // 从原始图重画：把小拼图块叠加到背景图上并随滑块移动（拼图块带透明通道）
        private void DrawMark()
        {
            if (captchaBmp == null) return;
            try
            {
                Bitmap marked = new Bitmap(captchaBmp.Width, captchaBmp.Height);
                using (Graphics g = Graphics.FromImage(marked))
                {
                    g.DrawImage(captchaBmp, 0, 0);
                    if (jigsawBmp != null)
                    {
                        // 拼图块图宽 47px，形状从 x=0 起、y=jigsawTop 起；按滑块值水平平移
                        g.DrawImage(jigsawBmp, clickX, 0);
                    }
                    else
                    {
                        // 拼图块缺失时退化为红色竖线，仍可手动对齐
                        using (Pen p = new Pen(Color.Red, 2))
                            g.DrawLine(p, clickX, 0, clickX, marked.Height);
                    }
                }
                if (picCaptcha.Image != null && picCaptcha.Image != captchaBmp) picCaptcha.Image.Dispose();
                picCaptcha.Image = marked;
            }
            catch (Exception ex) { WriteLog(Stamp() + " DrawMark error: " + ex.Message); }
        }

        // 自动检测拼图形状在 jig 透明图内的 y 起点（第一条有非透明像素的行）
        private static int FindJigsawTop(Bitmap bmp)
        {
            try
            {
                for (int y = 0; y < bmp.Height; y++)
                    for (int x = 0; x < bmp.Width; x++)
                        if (bmp.GetPixel(x, y).A > 10) return y;
            }
            catch (Exception) { }
            return 45;
        }

        private void OnLogin(object sender, EventArgs e)
        {
            if (busy) return;
            string user = txtUser.Text.Trim().ToLowerInvariant();
            string pass = txtPass.Text;
            if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(pass))
            {
                MessageBox.Show(this, "请输入账号和密码", "手动登录", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (captchaImage == null || string.IsNullOrEmpty(captchaSecret) || clickX < 0)
            {
                MessageBox.Show(this, "请先获取验证码并点击图中缺口位置", "手动登录", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            SetBusy(true);
            lblStatus.Text = "正在校验滑块并登录…";
            try
            {
                string pointJson = "{\"x\":" + Math.Max(0, clickX - 2).ToString(CultureInfo.InvariantCulture) + ",\"y\":5}";
                string encPoint = AesEcbString(captchaSecret, pointJson);
                string checkBody = "{\"captchaType\":\"blockPuzzle\",\"pointJson\":" + Json.Quote(encPoint)
                                 + ",\"token\":" + Json.Quote(captchaToken) + "}";
                HttpResult chk = Req(AUTH_API + "/upms/public/captcha/check", "POST", checkBody,
                    JsonPostHeaders(), new CookieContainer(), true, 20000);
                object chkObj = Json.Parse(chk.Body);
                if (DictStr(chkObj, "repCode") != "0000")
                    throw new Exception("滑块未通过，请刷新验证码重新点选");

                string verification = AesEcbString(captchaSecret, captchaToken + "---" + pointJson);
                object captcha = new Dictionary<string, object>();
                ((Dictionary<string, object>)captcha)["captchaVerification"] = verification;

                Session s = FindOrCreateSession(user, pass);
                if (!DoLogin(s, captcha))
                    throw new Exception("登录失败，请查看 heartbeat.log");

                SaveCachedToken(s);
                SaveAccountNames();
                // 注意：token 已在 DoLogin(s,...) 内部写入 s 自身，不能再回写到 seed/target，
                // 否则登录第二个账号时会把它的 token 覆盖到第一个账号。
                txtPass.Text = "";   // 密码立即从内存控件清除
                WriteLog(Stamp() + " manual login OK [" + Mask(user) + "]");
                DialogResult = DialogResult.OK;
            }
            catch (Exception ex)
            {
                lblStatus.Text = "登录失败：" + ex.Message;
                MessageBox.Show(this, ex.Message, "手动登录失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally { SetBusy(false); }
        }
    }

    private static Session FindOrCreateSession(string user, string pass)
    {
        Session found = null;
        foreach (Session s in sessions)
            if (s.User == user) { found = s; break; }
        if (found == null)
        {
            found = new Session();
            found.User = user;
            found.Jar = new CookieContainer();
            lock (sessions) { sessions.Add(found); }
        }
        found.Pass = pass;              // 只存内存
        found.SkipAutoLogin = false;
        found.Jar = new CookieContainer();
        return found;
    }

    private static void OnManualLogin(object sender, EventArgs e)
    {
        // 托盘菜单事件本身就在 UI 线程，直接 ShowDialog，不要 ThreadPool+Invoke（会卡住不弹窗）
        try
        {
            WriteLog(Stamp() + " manual login menu clicked, opening window (accounts=" + sessions.Count.ToString() + ")");
            // 账号框留空：每次可登录任意账号，已登录账号再次登录会更新其 token（多账号各自独立保活）
            using (LoginForm form = new LoginForm(null))
            {
                form.ShowDialog();
            }
            UpdateTrayText();
            WriteLog(Stamp() + " manual login window closed");
        }
        catch (Exception ex)
        {
            WriteLog(Stamp() + " open login form error: " + ex.Message);
        }
    }

    // =========================================================================
    // 云端实例保活：list → 自愈 start → refresh/heartbeat → connect 换票
    // =========================================================================
    private static void CloudRound(Session s)
    {
        string list = MgrReq(s, "GET", "/instance/list", null);
        object listObj = Json.Parse(list);
        // data 是实例数组
        List<object> items = AsArray(DictValue(listObj, "data"));
        if (items.Count == 0) { WriteLog(Stamp() + " no cloud instance [" + Mask(s.User) + "]"); return; }

        object ins = items[0];
        string id = DictStr(ins, "id");
        int status = DictInt(ins, "status");
        if (string.IsNullOrEmpty(id)) throw new Exception("instance/list 未返回 id");

        if (status != 100 && status != 4)
        {
            WriteLog(Stamp() + " instance status=" + status.ToString() + " [" + Mask(s.User) + "], calling instance/start");
            try { MgrReq(s, "POST", "/instance/start", "{\"id\":" + Json.Quote(id) + "}"); }
            catch (Exception ex) { WriteLog(Stamp() + " instance/start error: " + ex.Message); }
        }

        // 官方活跃信号：refresh + heartbeat（失败不阻断换票）
        try { MgrReq(s, "POST", "/instance/refresh", "{\"id\":" + Json.Quote(id) + "}"); }
        catch (Exception) { }
        try { MgrReq(s, "POST", "/instance/heartbeat", "{\"id\":" + Json.Quote(id) + "}"); }
        catch (Exception) { }

        // 换票（最多 3 次）
        string url = null;
        for (int i = 0; i < 3; i++)
        {
            try
            {
                string c = MgrReq(s, "POST", "/instance/connect", "{\"id\":" + Json.Quote(id) + "}");
                object co = Json.Parse(c);
                object cd = DictObj(co, "data");
                url = DictStr(cd, "connectURL");
                if (!string.IsNullOrEmpty(url)) break;
            }
            catch (Exception ex) { WriteLog(Stamp() + " connect retry " + (i + 1) + ": " + ex.Message); }
            Thread.Sleep(4000);
        }
        if (string.IsNullOrEmpty(url)) throw new Exception("connect 换票失败");
        s.State = "在线";
        WriteLog(Stamp() + " cloud keepalive OK [" + Mask(s.User) + "], instance=" + id
                 + ", status=" + status.ToString());
    }

    private static string MgrReq(Session s, string method, string path, string body)
    {
        Dictionary<string, string> h = new Dictionary<string, string>();
        h["User-Agent"] = UA;
        h["Content-Type"] = "application/json";
        h["Cookie"] = "operationToken=" + s.Token;
        h["x-client-platform"] = "web";
        h["Referer"] = "https://agent.teleai.com.cn/teleagent";
        h["Accept"] = "application/json, text/plain, */*";
        HttpResult r = Req(MGR_BASE + path, method, body, h, null, false, 20000);
        if (r.Status == 401) { s.Token = null; throw new Exception("会话已失效(401)"); }
        if (r.Status != 200) throw new Exception("HTTP " + r.Status + " " + Trim(r.Body, 80));
        return r.Body;
    }

    private static HttpResult ApiGet(Session s, string path)
    {
        Dictionary<string, string> h = new Dictionary<string, string>();
        h["User-Agent"] = UA;
        h["Accept"] = "application/json, text/plain, */*";
        h["Origin"] = "https://agent.teleai.com.cn";
        h["Referer"] = "https://agent.teleai.com.cn/teleagent";
        h["Cookie"] = "operationToken=" + s.Token;
        HttpResult r = Req(AGENT_BASE + path, "GET", null, h, null, false, 15000);
        if (r.Status == 401) { s.Token = null; throw new Exception("会话已失效(401)"); }
        if (r.Status != 200) throw new Exception("HTTP " + r.Status);
        return r;
    }

    // =========================================================================
    // HTTP 基础设施
    // =========================================================================
    private static Dictionary<string, string> JsonPostHeaders()
    {
        Dictionary<string, string> h = AuthHeaders();
        h["Content-Type"] = "application/json";
        return h;
    }

    private static HttpResult Req(string url, string method, string body, Dictionary<string, string> headers,
                                  CookieContainer jar, bool allowRedirect, int timeoutMs)
    {
        HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
        req.Method = method;
        req.Timeout = timeoutMs;
        req.ReadWriteTimeout = timeoutMs;
        req.AllowAutoRedirect = allowRedirect;
        req.MaximumAutomaticRedirections = 10;
        req.KeepAlive = true;
        if (jar != null) req.CookieContainer = jar;
        if (headers != null)
        {
            foreach (KeyValuePair<string, string> kv in headers)
            {
                if (kv.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)) req.Headers["Cookie"] = kv.Value;
                else if (kv.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) req.UserAgent = kv.Value;
                else if (kv.Key.Equals("Referer", StringComparison.OrdinalIgnoreCase)) req.Referer = kv.Value;
                else if (kv.Key.Equals("Origin", StringComparison.OrdinalIgnoreCase)) req.Headers["Origin"] = kv.Value;
                else if (kv.Key.Equals("Accept", StringComparison.OrdinalIgnoreCase)) req.Accept = kv.Value;
                else if (kv.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) req.ContentType = kv.Value;
                else req.Headers[kv.Key] = kv.Value;
            }
        }
        if (body != null)
        {
            byte[] data = Encoding.UTF8.GetBytes(body);
            req.ContentLength = data.Length;
            using (Stream st = req.GetRequestStream()) { st.Write(data, 0, data.Length); }
        }

        HttpWebResponse resp = null;
        HttpResult res = new HttpResult();
        try
        {
            resp = (HttpWebResponse)req.GetResponse();
            res.Status = (int)resp.StatusCode;
            res.FinalUrl = resp.ResponseUri == null ? url : resp.ResponseUri.ToString();
            res.Headers = resp.Headers;
            using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                res.Body = sr.ReadToEnd();
        }
        catch (WebException we)
        {
            resp = we.Response as HttpWebResponse;
            if (resp != null)
            {
                res.Status = (int)resp.StatusCode;
                res.FinalUrl = resp.ResponseUri == null ? url : resp.ResponseUri.ToString();
                res.Headers = resp.Headers;
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    res.Body = sr.ReadToEnd();
            }
            else throw new Exception("网络错误: " + we.Message);
        }
        finally { if (resp != null) resp.Close(); }
        return res;
    }

    private static string ExtractToken(CookieContainer jar, HttpResult resp)
    {
        try
        {
            CookieCollection cc = jar.GetCookies(new Uri("https://agent.teleai.com.cn"));
            foreach (Cookie c in cc) if (c.Name == "operationToken") return c.Value;
        }
        catch (Exception) { }
        if (resp != null && resp.Headers != null)
        {
            string[] vals = resp.Headers.GetValues("Set-Cookie");
            if (vals != null)
                foreach (string v in vals)
                    if (v != null && v.IndexOf("operationToken=") >= 0)
                    {
                        string part = v.Substring(v.IndexOf("operationToken=") + "operationToken=".Length);
                        int p = part.IndexOf(';');
                        if (p > 0) part = part.Substring(0, p);
                        return part.Trim();
                    }
        }
        return null;
    }

    // =========================================================================
    // 加密：RSA-OAEP-SHA256、AES-128-GCM、AES-128-ECB
    // =========================================================================
    private static byte[] RandomBytes(int n)
    {
        byte[] b = new byte[n];
        using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider()) rng.GetBytes(b);
        return b;
    }

    private static byte[] RsaOaepSha256Encrypt(string spkiBase64, byte[] data)
    {
        byte[] der = Convert.FromBase64String(spkiBase64);
        int pos = 0;
        byte[] seq = ReadDer(der, ref pos, 0x30);
        int p2 = 0;
        ReadDer(seq, ref p2, 0x30);            // AlgorithmIdentifier
        byte[] bitStr = ReadDer(seq, ref p2, 0x03);
        int p3 = 1;                            // skip unused-bits byte
        byte[] rsaSeq = ReadDer(bitStr, ref p3, 0x30);
        int p4 = 0;
        byte[] mod = ReadDer(rsaSeq, ref p4, 0x02);
        byte[] exp = ReadDer(rsaSeq, ref p4, 0x02);
        if (mod.Length > 0 && mod[0] == 0) { byte[] t = new byte[mod.Length - 1]; Array.Copy(mod, 1, t, 0, t.Length); mod = t; }

        // RSA-OAEP-SHA256 手工实现（不依赖 CSP 是否支持 OAEP-SHA256）
        // EM = 0x00 || maskedSeed || maskedDB，随后 c = m^e mod n
        int k = mod.Length;
        int hLen = 32;
        if (data.Length > k - 2 * hLen - 2) throw new Exception("明文过长，无法 OAEP 填充");

        byte[] lHash = SHA256.Create().ComputeHash(new byte[0]);
        int psLen = k - data.Length - 2 * hLen - 2;
        byte[] db = new byte[hLen + psLen + 1 + data.Length];
        Array.Copy(lHash, 0, db, 0, hLen);
        db[hLen + psLen] = 0x01;
        Array.Copy(data, 0, db, hLen + psLen + 1, data.Length);

        byte[] seed = RandomBytes(hLen);
        byte[] dbMask = Mgf1(seed, k - hLen - 1);
        byte[] maskedDb = new byte[db.Length];
        for (int i = 0; i < db.Length; i++) maskedDb[i] = (byte)(db[i] ^ dbMask[i]);
        byte[] seedMask = Mgf1(maskedDb, hLen);
        byte[] maskedSeed = new byte[hLen];
        for (int i = 0; i < hLen; i++) maskedSeed[i] = (byte)(seed[i] ^ seedMask[i]);

        byte[] em = new byte[k];
        em[0] = 0x00;
        Array.Copy(maskedSeed, 0, em, 1, hLen);
        Array.Copy(maskedDb, 0, em, 1 + hLen, k - hLen - 1);

        BigInteger n = Os2ip(mod);
        BigInteger e = Os2ip(exp);
        BigInteger m = Os2ip(em);
        BigInteger c = BigInteger.ModPow(m, e, n);
        return I2osp(c, k);
    }

    private static byte[] Mgf1(byte[] seed, int length)
    {
        byte[] result = new byte[length];
        int pos = 0;
        uint counter = 0;
        using (SHA256 sha = SHA256.Create())
        {
            while (pos < length)
            {
                byte[] input = new byte[seed.Length + 4];
                Array.Copy(seed, input, seed.Length);
                input[seed.Length] = (byte)(counter >> 24);
                input[seed.Length + 1] = (byte)(counter >> 16);
                input[seed.Length + 2] = (byte)(counter >> 8);
                input[seed.Length + 3] = (byte)counter;
                byte[] digest = sha.ComputeHash(input);
                int n = Math.Min(digest.Length, length - pos);
                Array.Copy(digest, 0, result, pos, n);
                pos += n;
                counter++;
            }
        }
        return result;
    }

    private static BigInteger Os2ip(byte[] bytes)
    {
        byte[] reversed = (byte[])bytes.Clone();
        Array.Reverse(reversed);
        // .NET BigInteger(byte[]) 按小端「有符号」解析：若最高字节 bit7=1（RSA 模数几乎总是如此）
        // 会被当成负数，导致 ModPow 用负模数算出错误结果。追加 0x00 强制为正数。
        if (reversed.Length > 0 && (reversed[reversed.Length - 1] & 0x80) != 0)
        {
            byte[] tmp = new byte[reversed.Length + 1];
            Array.Copy(reversed, tmp, reversed.Length);
            reversed = tmp;
        }
        return new BigInteger(reversed);
    }

    private static byte[] I2osp(BigInteger value, int length)
    {
        byte[] raw = value.ToByteArray();
        // BigInteger.ToByteArray 可能多出 1 字节符号位，且为小端序
        int skip = (raw.Length > length && raw[raw.Length - 1] == 0) ? 1 : 0;
        int count = raw.Length - skip;
        byte[] result = new byte[length];
        for (int i = 0; i < count && i < length; i++)
            result[i] = raw[raw.Length - 1 - i];
        return result;
    }

    private static byte[] ReadDer(byte[] buf, ref int pos, byte expectedTag)
    {
        if (pos >= buf.Length || buf[pos] != expectedTag) throw new Exception("DER 标签不符");
        pos++;
        if (pos >= buf.Length) throw new Exception("DER 长度缺失");
        int len = buf[pos++];
        if ((len & 0x80) != 0)
        {
            int n = len & 0x7f;
            len = 0;
            for (int i = 0; i < n; i++) len = (len << 8) | buf[pos++];
        }
        if (pos + len > buf.Length) throw new Exception("DER 长度越界");
        byte[] v = new byte[len];
        Array.Copy(buf, pos, v, 0, len);
        pos += len;
        return v;
    }

    private static string AesEcbString(string keyStr, string plain)
    {
        byte[] key = Encoding.UTF8.GetBytes(keyStr);
        if (key.Length != 16)
        {
            byte[] fixedKey = new byte[16];
            Array.Copy(key, fixedKey, Math.Min(16, key.Length));
            key = fixedKey;
        }
        byte[] enc = AesEcbTransform(key, Encoding.UTF8.GetBytes(plain), true, PaddingMode.PKCS7);
        return Convert.ToBase64String(enc);
    }

    private static byte[] AesEcbTransform(byte[] key, byte[] data, bool encrypt, PaddingMode padding)
    {
        using (Aes aes = Aes.Create())
        {
            aes.Key = key;
            aes.Mode = CipherMode.ECB;
            aes.Padding = padding;
            ICryptoTransform t = encrypt ? aes.CreateEncryptor() : aes.CreateDecryptor();
            return t.TransformFinalBlock(data, 0, data.Length);
        }
    }

    // AES-128-GCM：CTR 模式 + GHASH（GF(2^128) 乘法）
    private static void AesGcmEncrypt(byte[] key, byte[] iv, byte[] aad, byte[] plain, out byte[] cipher, out byte[] tag)
    {
        byte[] h = AesEcbTransform(key, new byte[16], true, PaddingMode.None);
        byte[] j0 = new byte[16];
        Array.Copy(iv, 0, j0, 0, 12);
        j0[15] = 1;

        byte[] ctr = (byte[])j0.Clone();
        cipher = new byte[plain.Length];
        for (int i = 0; i < plain.Length; i += 16)
        {
            Inc32(ctr);
            byte[] ks = AesEcbTransform(key, ctr, true, PaddingMode.None);
            int n = Math.Min(16, plain.Length - i);
            for (int j = 0; j < n; j++) cipher[i + j] = (byte)(plain[i + j] ^ ks[j]);
        }

        List<byte> ghashInput = new List<byte>();
        ghashInput.AddRange(aad);
        Pad16(ghashInput, aad.Length);
        ghashInput.AddRange(cipher);
        Pad16(ghashInput, cipher.Length);
        byte[] lenA = new byte[8], lenC = new byte[8];
        WriteUInt64BE(lenA, (ulong)((long)aad.Length) * 8UL);
        WriteUInt64BE(lenC, (ulong)((long)cipher.Length) * 8UL);
        ghashInput.AddRange(lenA);
        ghashInput.AddRange(lenC);

        byte[] s = GHASH(h, ghashInput.ToArray());
        byte[] ej0 = AesEcbTransform(key, j0, true, PaddingMode.None);
        tag = new byte[16];
        for (int i = 0; i < 16; i++) tag[i] = (byte)(s[i] ^ ej0[i]);
    }

    private static void Inc32(byte[] b)
    {
        for (int i = 15; i >= 12; i--)
        {
            b[i]++;
            if (b[i] != 0) break;
        }
    }

    private static void Pad16(List<byte> list, int len)
    {
        int rem = len % 16;
        if (rem == 0) return;
        for (int i = 0; i < 16 - rem; i++) list.Add(0);
    }

    private static void WriteUInt64BE(byte[] b, ulong v)
    {
        for (int i = 7; i >= 0; i--) { b[i] = (byte)(v & 0xff); v >>= 8; }
    }

    private static byte[] GHASH(byte[] h, byte[] data)
    {
        byte[] x = new byte[16];
        for (int i = 0; i < data.Length; i += 16)
        {
            byte[] blk = new byte[16];
            Array.Copy(data, i, blk, 0, 16);
            for (int j = 0; j < 16; j++) x[j] ^= blk[j];
            x = GfMul(x, h);
        }
        return x;
    }

    private static byte[] GfMul(byte[] x, byte[] y)
    {
        byte[] z = new byte[16];
        byte[] v = (byte[])y.Clone();
        byte[] r = new byte[16];
        r[0] = 0xe1;
        for (int i = 0; i < 128; i++)
        {
            int bit = (x[i / 8] >> (7 - (i % 8))) & 1;
            if (bit == 1) for (int j = 0; j < 16; j++) z[j] ^= v[j];
            bool lsb = (v[15] & 1) == 1;
            ShiftRightOne(v);
            if (lsb) for (int j = 0; j < 16; j++) v[j] ^= r[j];
        }
        return z;
    }

    private static void ShiftRightOne(byte[] b)
    {
        int carry = 0;
        for (int i = 0; i < 16; i++)
        {
            int next = (b[i] & 1) << 7;
            b[i] = (byte)((b[i] >> 1) | carry);
            carry = next;
        }
    }

    // =========================================================================
    // JWT / token 缓存
    // =========================================================================
    private static long JwtExpMs(string token)
    {
        try
        {
            string[] parts = token.Split('.');
            if (parts.Length < 2) return 0;
            string payload = parts[1].Replace('-', '+').Replace('_', '/');
            while (payload.Length % 4 != 0) payload += "=";
            string json = Encoding.UTF8.GetString(Convert.FromBase64String(payload));
            Match m = Regex.Match(json, "\"exp\"\\s*:\\s*(\\d+)");
            if (m.Success) return long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 1000L;
        }
        catch (Exception) { }
        return 0;
    }

    private static string TokenCachePath(Session s)
    {
        string name = "keepalive_token_" + Sanitize(s.User) + ".txt";
        return Path.Combine(exeDir, name);
    }

    private static string Sanitize(string s)
    {
        StringBuilder sb = new StringBuilder();
        foreach (char c in s) sb.Append(char.IsLetterOrDigit(c) ? c : '_');
        return sb.ToString();
    }

    private static void LoadCachedToken(Session s)
    {
        try
        {
            string p = TokenCachePath(s);
            if (!File.Exists(p)) return;
            string t = File.ReadAllText(p, Encoding.UTF8).Trim();
            if (t.Length == 0) return;
            s.Token = t;
            s.ExpMs = JwtExpMs(t);
            s.State = "使用缓存凭据";
            WriteLog(Stamp() + " cached token loaded [" + Mask(s.User) + "]");
        }
        catch (Exception ex) { WriteLog(Stamp() + " load cached token failed: " + ex.Message); }
    }

    private static void SaveCachedToken(Session s)
    {
        try { File.WriteAllText(TokenCachePath(s), s.Token, Encoding.UTF8); }
        catch (Exception ex) { WriteLog(Stamp() + " save cached token failed: " + ex.Message); }
    }

    // =========================================================================
    // 极简 JSON 解析（仅依赖 mscorlib / System.dll）
    // =========================================================================
    private static class Json
    {
        private class Parser
        {
            private readonly string s;
            private int i;
            public Parser(string text) { s = text; }
            public object Parse()
            {
                Ws();
                object v = Value();
                return v;
            }
            private void Ws() { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }
            public object Value()
            {
                Ws();
                if (i >= s.Length) return null;
                char c = s[i];
                if (c == '{') return Obj();
                if (c == '[') return Arr();
                if (c == '"') return Str();
                if (c == 't') { i += 4; return true; }
                if (c == 'f') { i += 5; return false; }
                if (c == 'n') { i += 4; return null; }
                return Num();
            }
            private Dictionary<string, object> Obj()
            {
                Dictionary<string, object> d = new Dictionary<string, object>();
                i++;
                Ws();
                if (i < s.Length && s[i] == '}') { i++; return d; }
                while (i < s.Length)
                {
                    Ws();
                    string k = Str();
                    Ws();
                    if (i < s.Length && s[i] == ':') i++;
                    object v = Value();
                    d[k] = v;
                    Ws();
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    if (i < s.Length && s[i] == '}') { i++; break; }
                    break;
                }
                return d;
            }
            private List<object> Arr()
            {
                List<object> a = new List<object>();
                i++;
                Ws();
                if (i < s.Length && s[i] == ']') { i++; return a; }
                while (i < s.Length)
                {
                    a.Add(Value());
                    Ws();
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    if (i < s.Length && s[i] == ']') { i++; break; }
                    break;
                }
                return a;
            }
            private string Str()
            {
                Ws();
                if (i >= s.Length || s[i] != '"') return "";
                i++;
                StringBuilder sb = new StringBuilder();
                while (i < s.Length)
                {
                    char c = s[i++];
                    if (c == '"') break;
                    if (c == '\\' && i < s.Length)
                    {
                        char e = s[i++];
                        if (e == 'n') sb.Append('\n');
                        else if (e == 'r') sb.Append('\r');
                        else if (e == 't') sb.Append('\t');
                        else if (e == 'b') sb.Append('\b');
                        else if (e == 'f') sb.Append('\f');
                        else if (e == 'u')
                        {
                            string hex = s.Substring(i, Math.Min(4, s.Length - i));
                            i += hex.Length;
                            try { sb.Append((char)int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture)); }
                            catch (Exception) { }
                        }
                        else sb.Append(e);
                    }
                    else sb.Append(c);
                }
                return sb.ToString();
            }
            private object Num()
            {
                int start = i;
                while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '-' || s[i] == '+' || s[i] == '.' || s[i] == 'e' || s[i] == 'E')) i++;
                string t = s.Substring(start, i - start);
                double d;
                if (double.TryParse(t, NumberStyles.Any, CultureInfo.InvariantCulture, out d)) return d;
                return t;
            }
        }

        public static object Parse(string text)
        {
            try { return new Parser(text == null ? "" : text).Parse(); }
            catch (Exception) { return new Dictionary<string, object>(); }
        }
        public static string Quote(string s)
        {
            if (s == null) return "null";
            StringBuilder sb = new StringBuilder("\"");
            foreach (char c in s)
            {
                if (c == '"') sb.Append("\\\"");
                else if (c == '\\') sb.Append("\\\\");
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\t') sb.Append("\\t");
                else sb.Append(c);
            }
            sb.Append("\"");
            return sb.ToString();
        }
        public static string Serialize(object o)
        {
            Dictionary<string, object> d = o as Dictionary<string, object>;
            if (d == null) return "{}";
            StringBuilder sb = new StringBuilder("{");
            bool first = true;
            foreach (KeyValuePair<string, object> kv in d)
            {
                if (!first) sb.Append(",");
                first = false;
                sb.Append(Quote(kv.Key)).Append(":");
                string v = kv.Value as string;
                if (v != null) sb.Append(Quote(v));
                else sb.Append(kv.Value == null ? "null" : kv.Value.ToString());
            }
            sb.Append("}");
            return sb.ToString();
        }
    }

    private static object DictValue(object o, string key)
    {
        Dictionary<string, object> d = o as Dictionary<string, object>;
        if (d == null) return null;
        object v;
        return d.TryGetValue(key, out v) ? v : null;
    }
    private static object DictObj(object o, string key) { return DictValue(o, key); }
    private static string DictStr(object o, string key)
    {
        object v = DictValue(o, key);
        return v == null ? "" : v.ToString();
    }
    private static int DictInt(object o, string key)
    {
        object v = DictValue(o, key);
        if (v == null) return 0;
        try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); }
        catch (Exception) { return 0; }
    }
    private static List<object> AsArray(object o)
    {
        List<object> l = o as List<object>;
        return l == null ? new List<object>() : l;
    }

    private static string BeijingToday()
    {
        return DateTime.UtcNow.AddHours(8).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static string Trim(string s, int max)
    {
        if (s == null) return "";
        s = s.Replace("\r", " ").Replace("\n", " ");
        return s.Length > max ? s.Substring(0, max) + "..." : s;
    }

    // =========================================================================
    // 日志 / 托盘事件（沿用 v1.x 静默策略）
    // =========================================================================
    private static string Stamp() { return DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"); }

    private static void WriteLog(string line)
    {
        lock (logLock)
        {
            try
            {
                File.AppendAllText(logFile, line + Environment.NewLine);
                FileInfo info = new FileInfo(logFile);
                if (info.Length > MAX_LOG_BYTES)
                {
                    string tempPath = logFile + ".trim";
                    using (StreamReader reader = new StreamReader(logFile))
                    {
                        reader.BaseStream.Seek(-256 * 1024, SeekOrigin.End);
                        reader.ReadLine();
                        string tail = reader.ReadToEnd();
                        File.WriteAllText(tempPath, tail);
                    }
                    File.Delete(logFile);
                    File.Move(tempPath, logFile);
                }
            }
            catch (Exception) { }
        }
    }

    private static bool IsAutoStartEnabled()
    {
        try
        {
            RegistryKey runKey = Registry.CurrentUser.OpenSubKey(RUN_KEY_PATH);
            if (runKey == null) return false;
            object value = runKey.GetValue("KeepAliveTray");
            runKey.Close();
            return value != null;
        }
        catch (Exception) { return false; }
    }

    private static void OnToggleAutoStart(object sender, EventArgs e)
    {
        try
        {
            ToolStripMenuItem item = (ToolStripMenuItem)sender;
            RegistryKey runKey = Registry.CurrentUser.CreateSubKey(RUN_KEY_PATH);
            if (item.Checked)
            {
                runKey.DeleteValue("KeepAliveTray", false);
                item.Checked = false;
            }
            else
            {
                runKey.SetValue("KeepAliveTray", "\"" + Application.ExecutablePath + "\"");
                item.Checked = true;
            }
            runKey.Close();
            WriteLog(Stamp() + " autostart set to " + item.Checked.ToString());
        }
        catch (Exception err) { WriteLog(Stamp() + " autostart update failed (silent): " + err.Message); }
    }

    private static void OnOpenLog(object sender, EventArgs e)
    {
        try { Process.Start("notepad.exe", logFile); }
        catch (Exception) { }
    }

    private static void OnThreadException(object sender, ThreadExceptionEventArgs e)
    {
        WriteLog(Stamp() + " UI exception suppressed (no popup): " + e.Exception.Message);
    }

    private static void OnDomainException(object sender, UnhandledExceptionEventArgs e)
    {
        object obj = e.ExceptionObject;
        WriteLog(Stamp() + " fatal exception suppressed (no popup): " + (obj == null ? "unknown" : obj.ToString()));
    }

    // ---- Click 三通道托盘控制 ----
    private static void OnToggleClick(object sender, EventArgs e)
    {
        ToolStripMenuItem item = sender as ToolStripMenuItem;
        if (item == null) return;
        bool on = !item.Checked;
        try { ClickKeepAlive.SetClickEnabled(on); }
        catch (Exception ex) { WriteLog(Stamp() + " toggle click failed: " + ex.Message); return; }
        item.Checked = on;
        item.Text = on ? "Click 三通道保活（已启用）" : "Click 三通道保活（已停用）";
        WriteLog(Stamp() + " Click " + (on ? "enabled" : "disabled") + " from tray");
    }

    private static void OnClickStatus(object sender, EventArgs e)
    {
        try
        {
            string st = ClickKeepAlive.GetStatus();
            ClickKeepAlive.ReconnectAll();
            MessageBox.Show(st + "\r\n\r\n已触发一次重连，监控线程会在 15 秒内重建三通道。",
                "Click 三通道保活", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex) { WriteLog(Stamp() + " click status failed: " + ex.Message); }
    }

    private static void OnExit(object sender, EventArgs e)
    {
        workerStop = true;
        try { ClickKeepAlive.StopClick(); }
        catch (Exception) { }
        try { pulseTimer.Stop(); pulseTimer.Dispose(); trayIcon.Visible = false; trayIcon.Dispose(); }
        catch (Exception) { }
        SetThreadExecutionState(ES_CONTINUOUS);
        // 退出前主动回收内存，确保 WebSocket/Timer/Bitmap 等资源释放
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Environment.Exit(0);
    }
}
