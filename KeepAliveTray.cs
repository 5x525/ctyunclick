// ============================================================================
// ctyunclick v3.1 — TeleAgent 星辰超级智能体：本地保活 + 云端实例保活 + 手动登录 + 每日积分
// ----------------------------------------------------------------------------
// 基于 v1.1/v1.2 的托盘保活程序扩展而来，保持"单文件、静默托盘"的设计。
// 编译（与原仓库一致的 Windows 自带 csc，C# 5 语法，见 README 第六章）：
//   csc /nologo /target:winexe /out:ClickKeepAlive.exe /main:UnifiedMain ^
//       /reference:System.dll /reference:System.Windows.Forms.dll ^
//       /reference:System.Drawing.dll /reference:System.Numerics.dll ^
//       /reference:System.Core.dll ^
//       UnifiedMain.cs KeepAliveTray.cs ClickKeepAlive.cs
// 登录方式：前台窗口手动登录（参考 CtyunHelper 的"验证码展示给用户"思路）——
//   账号密码不再从任何文件读取，全部在托盘菜单「手动登录」窗口里填写；
//   滑块验证码（背景图 + 拼图块）显示在窗口里，用户拖动滑动条/直接在图上拖动拼图块
//   对准缺口后，程序把像素偏移提交给服务端完成校验并登录。
//   accounts.txt 仅记录已登录过的账号名（不含密码）；token 缓存用于免重复登录。
// 风险：涉及第三方平台私有接口，随时可能变更；请仅用于自己的账号。
// ============================================================================

// ============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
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
    private const string APP_VERSION = "3.1";   // 3.1：修复滑块不可拖动/对不准，登录链路全异步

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
    private static Mutex instanceMutex;      // 必须由静态字段持有，否则会被 GC 回收导致互斥体失效
    private static int uiThreadId;
    private static readonly object workerRandomLock = new object();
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
        instanceMutex = new Mutex(false, mutexName, out createdNew);
        if (!createdNew)
        {
            // 已有旧实例占用：结束它（尤其旧版带 bug 的进程），再抢占 Mutex，保证新版能启动
            WriteLog(Stamp() + " old instance detected, terminating it before startup");
            try
            {
                foreach (string procName in new string[] { "ClickKeepAlive", "KeepAlive" })
                {
                    foreach (Process old in Process.GetProcessesByName(procName))
                    {
                        if (old.Id == Process.GetCurrentProcess().Id) continue;
                        try { old.Kill(); old.WaitForExit(3000); }
                        catch (Exception) { }
                    }
                }
            }
            catch (Exception) { }
            try
            {
                createdNew = instanceMutex.WaitOne(3000, false);
            }
            catch (Exception) { }
            if (!createdNew)
            {
                WriteLog(Stamp() + " startup skipped: could not acquire mutex after killing old instance");
                return;
            }
        }
        GC.KeepAlive(instanceMutex);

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

        uiThreadId = Thread.CurrentThread.ManagedThreadId;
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
        // Random 不是线程安全的，后台循环与手动“立即领取”可能并发取随机数
        lock (workerRandomLock)
        {
            return workerRandom.Next(CLOUD_REFRESH_SEC - CLOUD_REFRESH_JITTER_SEC,
                                     CLOUD_REFRESH_SEC + CLOUD_REFRESH_JITTER_SEC + 1);
        }
    }

    private static int NextClaimMinute()
    {
        lock (workerRandomLock)
        {
            return workerRandom.Next(CLAIM_HOUR_START * 60, CLAIM_HOUR_END * 60);
        }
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
            // NotifyIcon 属于 UI 线程，后台 Worker 直接改 Text 在部分系统上会卡顿/异常
            if (uiAnchor != null && uiAnchor.IsHandleCreated
                && Thread.CurrentThread.ManagedThreadId != uiThreadId)
            {
                uiAnchor.BeginInvoke(new MethodInvoker(UpdateTrayTextCore));
                return;
            }
            UpdateTrayTextCore();
        }
        catch (Exception) { }
    }

    private static void UpdateTrayTextCore()
    {
        try
        {
            if (trayIcon == null) return;
            int total = 0, ok = 0;
            foreach (Session s in SessionSnapshot())
            {
                total++;
                if (!string.IsNullOrEmpty(s.Token)) ok++;
            }
            trayIcon.Text = "保活运行中 v" + APP_VERSION + "（云端 " + ok + "/" + total + " 在线）";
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

    // 说明：旧版内置的“白色描边连通域”自动识别（SolveCaptcha / SolveOffset / IsWhite）
    // 会把背景里的白色区域误判成缺口，识别率不稳定；登录改为手动/半自动对位后这段
    // 代码已经没有调用点，故删除。新的自动对位在 LoginForm 内重新实现：先找白色描边
    // 连通域、填洞后用拼图块的 alpha 掩码算 IoU（形状匹配），颜色模板匹配在这个接口
    // 上不可用——缺口内部是被抹掉/压暗的，颜色和拼图块本来就对不上。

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
            s.ClaimTargetMin = NextClaimMinute();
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
    // 前台手动登录窗口：账号 + 密码 + 滑块验证码（v3.1 修复“滑块拖不动”）
    // -------------------------------------------------------------------------
    // 本次修复集中在滑块验证码这条链路上：
    //  1. 旧代码载入图片后立即 captchaImage = null（为省内存），但后续所有判据仍然
    //     是 captchaImage == null：SetBusy 里 slider.Enabled 恒为 false，点图/拖滑块
    //     直接 return，登录也永远提示“请先获取验证码”——滑块实际一直处于禁用状态。
    //     现在统一改用 captchaBmp 作为“验证码已就绪”的唯一标志。
    //  2. 旧 TrackBar 的 Value 并不等于像素：WinForms 把 0..Maximum 映射到
    //     “控件宽度 - 滑块宽度”的行程，值被压缩，对齐误差可达十几像素；而服务端
    //     blockPuzzle 的容差实测约 ±5px（偏移 6px 起就返回 6111 验证失败）。
    //     现在换成自绘的像素级滑动条（1px 拖动 = 1px 拼图位移），并允许直接在图上拖动。
    //  3. 拉取验证码、校验、登录全部改为后台线程执行，窗口不再同步假死。
    //  4. Bitmap 从 MemoryStream 构造后必须保持流打开，旧代码 using 结束后再绘制
    //     会偶发 GDI+ 错误；改为在 using 内克隆成独立位图。
    //  5. 提交坐标：x = 拼图块像素位移，y = 5。实测该接口只接受 y≈5（填缺口真实 y
    //     会 6111），而 x 的容差是 ±5px，所以滑块必须是像素级的。
    // =========================================================================
    private class LoginForm : Form
    {
        // blockPuzzle 的 y 实测固定为 5（见 README“验证码坐标”一节）
        private const int CAPTCHA_Y = 5;

        private TextBox txtUser, txtPass;
        private CaptchaView captchaView;
        private SlideBar slider;
        private Label lblStatus, lblCaptchaHint, slideHint, note;
        private Button btnRefresh, btnLogin, btnCancel, btnAuto;
        private string captchaSecret, captchaToken;
        private Bitmap captchaBmp, jigsawBmp;
        private int pieceMinX, pieceVisW;
        private int clickX;
        private bool busy, closed, moved;

        public LoginForm(Session s)
        {
            Text = "手动登录 TeleAgent";
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            // 像素级对齐：不做 DPI 自动缩放，避免控件被放大而图片仍按像素绘制导致错位
            AutoScaleMode = AutoScaleMode.None;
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
            lblStatus.Height = 36; lblStatus.Text = "请填写账号密码，然后点击「获取/刷新验证码」";

            btnRefresh = new Button(); btnRefresh.Text = "获取/刷新验证码";
            btnRefresh.Left = 18; btnRefresh.Top = 126; btnRefresh.Width = 130; btnRefresh.Height = 26;
            btnRefresh.Click += new EventHandler(OnRefreshCaptcha);

            btnAuto = new Button(); btnAuto.Text = "自动对位（辅助）";
            btnAuto.Left = 152; btnAuto.Top = 126; btnAuto.Width = 112; btnAuto.Height = 26;
            btnAuto.Enabled = false;
            btnAuto.Click += new EventHandler(OnAutoAlign);

            lblCaptchaHint = new Label(); lblCaptchaHint.Left = 270; lblCaptchaHint.Top = 126;
            lblCaptchaHint.Width = 182; lblCaptchaHint.Height = 30;
            lblCaptchaHint.Text = "验证码未加载";

            // 验证码画布：自绘控件，直接绘制背景图 + 拼图块，支持鼠标拖动
            captchaView = new CaptchaView(); captchaView.Left = 18; captchaView.Top = 164;
            captchaView.Width = 434; captchaView.Height = 155;
            captchaView.PieceChanged += new EventHandler(OnCanvasPieceChanged);

            // 滑动条：自绘像素级控件，Value 与图片像素 1:1
            slideHint = new Label(); slideHint.Left = 18; slideHint.Top = 327; slideHint.Width = 434;
            slideHint.Height = 20; slideHint.Text = "① 拖动滑块或拖动图上的拼图块，把拼图块对准白色缺口";

            slider = new SlideBar(); slider.Left = 18; slider.Top = 351; slider.Width = 434;
            slider.Enabled = false;
            slider.ValueChanged += new EventHandler(OnSliderChanged);

            btnLogin = new Button(); btnLogin.Text = "登录";
            btnLogin.Left = 254; btnLogin.Top = 397; btnLogin.Width = 88; btnLogin.Height = 28;
            btnLogin.Click += new EventHandler(OnLogin);
            btnCancel = new Button(); btnCancel.Text = "取消";
            btnCancel.Left = 352; btnCancel.Top = 397; btnCancel.Width = 100; btnCancel.Height = 28;
            btnCancel.DialogResult = DialogResult.Cancel;

            note = new Label(); note.Left = 18; note.Top = 435; note.Width = 434;
            note.Height = 30;
            note.Text = "密码只用于本次登录，不写入任何文件。";

            Controls.AddRange(new Control[] { l1, txtUser, l2, txtPass, lblStatus, btnRefresh, btnAuto,
                                              lblCaptchaHint, captchaView, slideHint, slider,
                                              btnLogin, btnCancel, note });
            AcceptButton = btnLogin;
            CancelButton = btnCancel;
            ApplyLayout(434, 155);
            this.FormClosing += new FormClosingEventHandler(OnFormClosing);
            // 打开窗口即自动拉一张验证码，省掉“先点一下获取”的步骤
            this.Shown += new EventHandler(OnFormShown);
        }

        private void OnFormShown(object sender, EventArgs e)
        {
            if (!CaptchaReady && !busy) LoadCaptcha();
        }

        // 按验证码图片实际尺寸重排界面（图片变宽时窗口跟着变宽，避免右侧被裁掉）
        private void ApplyLayout(int imgW, int imgH)
        {
            if (imgW < 1) imgW = 434;
            if (imgH < 1) imgH = 155;
            int contentW = Math.Max(434, imgW);
            int formW = contentW + 36;
            int canvasLeft = 18 + Math.Max(0, (contentW - imgW) / 2);
            int canvasTop = 164;
            int hintTop = canvasTop + imgH + 8;
            int sliderTop = hintTop + 24;
            int btnTop = sliderTop + 42;
            int noteTop = btnTop + 36;
            int formH = noteTop + 30 + 10;

            ClientSize = new Size(formW, Math.Max(492, formH));
            txtUser.Width = formW - 98;
            lblStatus.Width = formW - 36;
            lblCaptchaHint.Width = formW - 288;

            captchaView.Left = canvasLeft; captchaView.Top = canvasTop;
            captchaView.Width = imgW; captchaView.Height = imgH;

            slideHint.Left = 18; slideHint.Top = hintTop; slideHint.Width = formW - 36;
            // 左移半个拇指宽：让拇指中心与控制内的 value 像素严格对齐图片坐标，
            // 用户把拇指拖到缺口下方时，拼图块也恰好落在缺口上
            slider.Left = canvasLeft - SlideBar.ThumbHalfWidth;
            slider.Top = sliderTop; slider.Width = imgW;

            btnLogin.Left = formW - 216; btnLogin.Top = btnTop;
            btnCancel.Left = formW - 118; btnCancel.Top = btnTop;
            note.Left = 18; note.Top = noteTop; note.Width = formW - 36;
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            closed = true;
            // 释放验证码图片资源，避免 GDI+ 句柄泄漏
            if (captchaView != null) captchaView.ClearImages();
            if (captchaBmp != null) { captchaBmp.Dispose(); captchaBmp = null; }
            if (jigsawBmp != null) { jigsawBmp.Dispose(); jigsawBmp = null; }
            captchaSecret = null; captchaToken = null;
        }

        // 统一的“是否已就绪”判据：只看位图，不再看已被释放的字节数组
        private bool CaptchaReady { get { return captchaBmp != null && !string.IsNullOrEmpty(captchaSecret); } }

        private void SetBusy(bool value)
        {
            busy = value;
            btnLogin.Enabled = !value;
            btnRefresh.Enabled = !value;
            btnAuto.Enabled = (!value) && CaptchaReady;
            txtUser.Enabled = !value;
            txtPass.Enabled = !value;
            slider.Enabled = (!value) && CaptchaReady;
            captchaView.Enabled = (!value) && CaptchaReady;
            Cursor = value ? Cursors.WaitCursor : Cursors.Default;
        }

        private void UiInvoke(MethodInvoker action)
        {
            try
            {
                if (closed || IsDisposed) return;
                if (InvokeRequired) BeginInvoke(action);
                else action();
            }
            catch (Exception) { }
        }

        // ---------------- 验证码拉取（后台线程） ----------------
        private void OnRefreshCaptcha(object sender, EventArgs e)
        {
            LoadCaptcha();
        }

        private void LoadCaptcha()
        {
            if (busy || closed) return;
            SetBusy(true);
            lblStatus.Text = "正在获取滑块验证码…";
            lblCaptchaHint.Text = "加载中…";
            ThreadPool.QueueUserWorkItem(delegate
            {
                CapData data = null;
                string err = null;
                try { data = FetchCaptcha(); }
                catch (Exception ex) { err = ex.Message; }

                UiInvoke(delegate
                {
                    if (closed)
                    {
                        if (data != null) data.Dispose();
                        return;
                    }
                    SetBusy(false);
                    if (data == null)
                    {
                        lblStatus.Text = "验证码获取失败：" + err;
                        lblCaptchaHint.Text = "加载失败，可重试";
                        return;
                    }
                    ApplyCaptcha(data);
                });
            });
        }

        private void ApplyCaptcha(CapData data)
        {
            if (captchaBmp != null) { captchaBmp.Dispose(); captchaBmp = null; }
            if (jigsawBmp != null) { jigsawBmp.Dispose(); jigsawBmp = null; }

            captchaBmp = data.Base;
            jigsawBmp = data.Piece;
            data.Base = null;          // 所有权转移给窗口
            data.Piece = null;
            captchaSecret = data.Secret;
            captchaToken = data.Token;
            pieceMinX = data.PieceMinX;
            pieceVisW = data.PieceW;
            clickX = 0;
            moved = false;

            ApplyLayout(captchaBmp.Width, captchaBmp.Height);

            // 拼图块可移动的最大位移：让拼图块右缘正好贴到图片右缘
            int maxPiece = Math.Max(0, captchaBmp.Width - pieceVisW - pieceMinX);
            captchaView.SetImages(captchaBmp, jigsawBmp, pieceMinX, pieceVisW, maxPiece);
            slider.Maximum = maxPiece;
            slider.SetValue(0, false);
            captchaView.SetPiece(0, false);

            lblStatus.Text = "拖动下方滑块或直接拖动图上的拼图块，对准白色缺口后点「登录」";
            lblCaptchaHint.Text = "图片 " + captchaBmp.Width.ToString()
                                + "x" + captchaBmp.Height.ToString() + "，拼图块 "
                                + pieceVisW.ToString() + "px，1px 拖动 = 1px 位移";
            SetBusy(false);
            slider.Focus();
        }

        private static CapData FetchCaptcha()
        {
            HttpResult r = Req(AUTH_API + "/upms/public/captcha/get", "POST",
                "{\"captchaType\":\"blockPuzzle\"}", JsonPostHeaders(),
                new CookieContainer(), true, 20000);
            object obj = Json.Parse(r.Body);
            string code = DictStr(obj, "repCode");
            object d = DictObj(obj, "repData");
            string b64 = DictStr(d, "originalImageBase64");
            string jigB64 = DictStr(d, "jigsawImageBase64");
            string secret = DictStr(d, "secretKey");
            string token = DictStr(d, "token");
            if (code != "0000")
                throw new Exception("验证码接口返回 " + (code.Length == 0 ? "无 repCode" : code)
                                    + " " + DictStr(obj, "repMsg"));
            if (string.IsNullOrEmpty(b64) || string.IsNullOrEmpty(secret))
                throw new Exception("验证码响应缺少图片或密钥");

            CapData cd = new CapData();
            cd.Secret = secret;
            cd.Token = token;
            cd.Base = DecodeBitmap(b64);
            if (!string.IsNullOrEmpty(jigB64))
            {
                try
                {
                    cd.Piece = DecodeBitmap(jigB64);
                    int mnx, mny, mxx, mxy;
                    PieceBounds(cd.Piece, out mnx, out mny, out mxx, out mxy);
                    cd.PieceMinX = mnx;
                    cd.PieceMinY = mny;
                    cd.PieceW = Math.Max(1, mxx - mnx + 1);
                    cd.PieceH = Math.Max(1, mxy - mny + 1);
                }
                catch (Exception)
                {
                    if (cd.Piece != null) { cd.Piece.Dispose(); cd.Piece = null; }
                }
            }
            return cd;
        }

        // 从 base64 解码成独立位图：必须在 MemoryStream 打开期间完成克隆，
        // 否则流释放后再绘制会报“GDI+ 中发生一般性错误”
        private static Bitmap DecodeBitmap(string b64)
        {
            byte[] bytes = Convert.FromBase64String(b64);
            using (MemoryStream ms = new MemoryStream(bytes))
            using (Bitmap tmp = new Bitmap(ms))
            {
                Bitmap copy = new Bitmap(tmp.Width, tmp.Height, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(copy))
                {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.DrawImage(tmp, 0, 0, tmp.Width, tmp.Height);
                }
                return copy;
            }
        }

        // 用 LockBits 一次性读取透明通道，找拼图块在透明画布中的包围盒
        private static void PieceBounds(Bitmap bmp, out int minX, out int minY, out int maxX, out int maxY)
        {
            int w = bmp.Width, h = bmp.Height;
            minX = w; minY = h; maxX = -1; maxY = -1;
            BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int stride = bd.Stride;
                byte[] buf = new byte[stride * h];
                Marshal.Copy(bd.Scan0, buf, 0, buf.Length);
                for (int y = 0; y < h; y++)
                {
                    int row = y * stride;
                    for (int x = 0; x < w; x++)
                    {
                        if (buf[row + x * 4 + 3] <= 10) continue;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }
            finally { bmp.UnlockBits(bd); }

            if (maxX < 0)   // 全透明：退化为整张图
            {
                minX = 0; minY = 0; maxX = w - 1; maxY = h - 1;
            }
        }

        // ---------------- 滑块 / 交互 ----------------
        private int ClampPiece(int x)
        {
            if (x < 0) return 0;
            if (x > slider.Maximum) return slider.Maximum;
            return x;
        }

        private void OnSliderChanged(object sender, EventArgs e)
        {
            if (busy) return;
            clickX = slider.Value;
            moved = true;
            captchaView.SetPiece(clickX, false);
            lblStatus.Text = "拼图块位置 X=" + clickX.ToString() + "（服务端容差约 ±5px），对准缺口后点「登录」";
        }

        private void OnCanvasPieceChanged(object sender, EventArgs e)
        {
            if (busy) return;
            clickX = captchaView.PieceX;
            moved = true;
            slider.SetValue(clickX, false);
            lblStatus.Text = "拼图块位置 X=" + clickX.ToString() + "（服务端容差约 ±5px），对准缺口后点「登录」";
        }

        // ---------------- 自动对位（辅助） ----------------
        private void OnAutoAlign(object sender, EventArgs e)
        {
            if (busy || closed || !CaptchaReady) return;

            SetBusy(true);
            lblStatus.Text = "正在自动寻找缺口…";

            // 传副本给后台线程：窗口关闭时 UI 线程会释放原图，副本可避免争用
            Bitmap baseCopy = (Bitmap)captchaBmp.Clone();
            Bitmap pieceCopy = jigsawBmp == null ? null : (Bitmap)jigsawBmp.Clone();
            ThreadPool.QueueUserWorkItem(delegate
            {
                int res = -1;
                string err = null;
                double score = 0;
                try
                {
                    if (pieceCopy != null) res = FindGapOffset(baseCopy, pieceCopy, out score);
                }
                catch (Exception ex) { err = ex.Message; }
                finally
                {
                    if (baseCopy != null) baseCopy.Dispose();
                    if (pieceCopy != null) pieceCopy.Dispose();
                }

                UiInvoke(delegate
                {
                    if (closed) return;
                    SetBusy(false);
                    if (res < 0)
                    {
                        lblStatus.Text = "自动对位失败，请手动拖动滑块"
                                       + (err == null ? "" : "（" + err + "）");
                        return;
                    }
                    clickX = ClampPiece(res);
                    moved = true;
                    slider.SetValue(clickX, false);
                    captchaView.SetPiece(clickX, false);
                    lblStatus.Text = "已自动对位 X=" + clickX.ToString()
                                   + "（匹配度 " + score.ToString("0.00") + "），可微调后点「登录」";
                });
            });
        }

        // ---------------- 缺口定位（白色描边 + 形状 + 内容相关性） ----------------
        // 这个服务返回的背景图上会画 1~2 个"白色描边拼图轮廓"，只有一个是真缺口，
        // 其余是干扰轮廓（有时形状和拼图块完全一样，光看形状分不出来）。实测有两条线索：
        //   a) 形状：真缺口轮廓 ≈ 拼图块的不透明掩码（IoU 接近 1）；
        //   b) 内容：真缺口内部残留的就是拼图块那一块的图像（被压暗/模糊过），和拼图块
        //      的灰度高度相关（实测 0.8~0.98）；干扰轮廓内部是原图内容，相关性接近 0。
        // 所以先用 IoU 过滤形状，再取灰度相关性最高的那个，实测 13/13 通过校验。
        // 返回"拼图位图左上角应放的 x" = 轮廓左边界 + 1 - 拼图块左边距。
        // 已用真实接口验证：x 落在缺口、y 固定 5 时 check 返回 0000，容差约 ±5px
        // （y 填缺口的真实纵坐标反而会失败）。都认不出来时返回 -1，交给用户手动拖。
        private static int FindGapOffset(Bitmap baseBmp, Bitmap pieceBmp, out double bestScore)
        {
            bestScore = 0;
            int bw, bh, pgw, pgh;
            byte[] gray = BitmapToGray(baseBmp, out bw, out bh);
            byte[] pieceGray = BitmapToGray(pieceBmp, out pgw, out pgh);
            if (pgw <= 0 || pgh <= 0) throw new Exception("图片尺寸异常");

            int pmnx, pmny, pmxx, pmxy;
            bool[] pieceMask = AlphaMask(pieceBmp, out pmnx, out pmny, out pmxx, out pmxy);
            int pcw = pmxx - pmnx + 1, pch = pmxy - pmny + 1;
            if (pcw < 8 || pch < 8) throw new Exception("拼图块透明区域过大");

            bool[] pieceCrop = new bool[pcw * pch];
            for (int y = 0; y < pch; y++)
                for (int x = 0; x < pcw; x++)
                    pieceCrop[y * pcw + x] = pieceMask[(pmny + y) * pgw + pmnx + x];

            bool[] white = WhiteMask(baseBmp, 245, bw, bh);
            if (CountTrue(white) < 20) white = WhiteMask(baseBmp, 232, bw, bh);
            if (CountTrue(white) < 20) throw new Exception("背景图里找不到白色描边");

            bool[] reach = FloodFromBorder(white, bw, bh);
            bool[] filled = new bool[bw * bh];
            for (int i = 0; i < filled.Length; i++) filled[i] = white[i] || !reach[i];

            bool[] visited = new bool[bw * bh];
            int bestX = -1;
            double bestCorr = 0;

            for (int seed = 0; seed < white.Length; seed++)
            {
                if (!white[seed] || visited[seed]) continue;

                int minX = bw, maxX = -1, minY = bh, maxY = -1, area = 0;
                Stack<int> stack = new Stack<int>();
                stack.Push(seed);
                visited[seed] = true;
                while (stack.Count > 0)
                {
                    int p = stack.Pop();
                    int x = p % bw, y = p / bw;
                    area++;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dy == 0) continue;
                            int nx = x + dx, ny = y + dy;
                            if (nx < 0 || ny < 0 || nx >= bw || ny >= bh) continue;
                            int np = ny * bw + nx;
                            if (white[np] && !visited[np])
                            {
                                visited[np] = true;
                                stack.Push(np);
                            }
                        }
                    }
                }

                int cw = maxX - minX + 1, ch = maxY - minY + 1;
                if (area < 60 || area > 600) continue;
                if (cw < pcw - 8 || cw > pcw + 8) continue;
                if (ch < pch - 8 || ch > pch + 8) continue;

                bool[] cand = new bool[cw * ch];
                for (int y = 0; y < ch; y++)
                    for (int x = 0; x < cw; x++)
                        cand[y * cw + x] = filled[(minY + y) * bw + minX + x];

                double iou = MaskIoU(cand, cw, ch, pieceCrop, pcw, pch);
                if (iou < 0.65) continue;   // 形状都不像，直接跳过

                double corr = Correlation(gray, bw, minX, minY, cw, ch,
                                          pieceGray, pgw, pmnx, pmny, pieceCrop, pcw, pch);
                if (bestX < 0 || corr > bestCorr)
                {
                    bestCorr = corr;
                    bestX = minX;
                }
            }

            if (bestX < 0 || bestCorr < 0.65) return -1;   // 认不出来就交给用户手动拖
            bestScore = bestCorr;

            // 描边画在缺口外沿 1px；拼图块内容在画布里还有 pmnx 的透明边距
            int bx = bestX + 1 - pmnx;
            if (bx < 0) bx = 0;
            int xMax = bw - pgw;
            if (xMax < 0) xMax = 0;
            if (bx > xMax) bx = xMax;
            return bx;
        }

        // 拼图块的 alpha 掩码，同时给出内容包围盒
        private static bool[] AlphaMask(Bitmap bmp, out int minX, out int minY, out int maxX, out int maxY)
        {
            int w = bmp.Width, h = bmp.Height;
            bool[] mask = new bool[w * h];
            minX = w; minY = h; maxX = -1; maxY = -1;
            BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int stride = bd.Stride;
                byte[] buf = new byte[stride * h];
                Marshal.Copy(bd.Scan0, buf, 0, buf.Length);
                for (int y = 0; y < h; y++)
                {
                    int row = y * stride;
                    for (int x = 0; x < w; x++)
                    {
                        if (buf[row + x * 4 + 3] <= 128) continue;
                        mask[y * w + x] = true;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }
            finally { bmp.UnlockBits(bd); }
            return mask;
        }

        // 近白掩码：描边是纯白，三通道都过阈值才认（避免把亮色高光当成描边）
        private static bool[] WhiteMask(Bitmap bmp, int threshold, int w, int h)
        {
            bool[] mask = new bool[w * h];
            BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int stride = bd.Stride;
                byte[] buf = new byte[stride * h];
                Marshal.Copy(bd.Scan0, buf, 0, buf.Length);
                for (int y = 0; y < h; y++)
                {
                    int row = y * stride;
                    for (int x = 0; x < w; x++)
                    {
                        int i = row + x * 4;   // BGRA
                        if (buf[i] >= threshold && buf[i + 1] >= threshold && buf[i + 2] >= threshold)
                            mask[y * w + x] = true;
                    }
                }
            }
            finally { bmp.UnlockBits(bd); }
            return mask;
        }

        private static byte[] BitmapToGray(Bitmap bmp, out int w, out int h)
        {
            w = bmp.Width;
            h = bmp.Height;
            byte[] gray = new byte[w * h];
            BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int stride = bd.Stride;
                byte[] buf = new byte[stride * h];
                Marshal.Copy(bd.Scan0, buf, 0, buf.Length);
                for (int y = 0; y < h; y++)
                {
                    int row = y * stride, outRow = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int i = row + x * 4;
                        gray[outRow + x] = (byte)((buf[i] * 28 + buf[i + 1] * 151 + buf[i + 2] * 77) >> 8);
                    }
                }
            }
            finally { bmp.UnlockBits(bd); }
            return gray;
        }

        // 从图像四边向内 flood 非描边像素；填不到的区域就是轮廓内部（等价于填洞）
        private static bool[] FloodFromBorder(bool[] wall, int w, int h)
        {
            bool[] reach = new bool[w * h];
            Stack<int> stack = new Stack<int>();
            for (int x = 0; x < w; x++)
            {
                PushIfFree(stack, reach, wall, x, w, h);
                PushIfFree(stack, reach, wall, (h - 1) * w + x, w, h);
            }
            for (int y = 0; y < h; y++)
            {
                PushIfFree(stack, reach, wall, y * w, w, h);
                PushIfFree(stack, reach, wall, y * w + w - 1, w, h);
            }
            while (stack.Count > 0)
            {
                int p = stack.Pop();
                int x = p % w, y = p / w;
                for (int d = 0; d < 4; d++)
                {
                    int nx = x + (d == 0 ? -1 : d == 1 ? 1 : 0);
                    int ny = y + (d == 2 ? -1 : d == 3 ? 1 : 0);
                    if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                    PushIfFree(stack, reach, wall, ny * w + nx, w, h);
                }
            }
            return reach;
        }

        private static void PushIfFree(Stack<int> stack, bool[] reach, bool[] wall, int p, int w, int h)
        {
            if (p < 0 || p >= reach.Length) return;
            if (reach[p] || wall[p]) return;
            reach[p] = true;
            stack.Push(p);
        }

        // 把候选形状按最近邻缩放到拼图块掩码尺寸后算 IoU
        private static double MaskIoU(bool[] a, int aw, int ah, bool[] b, int bw, int bh)
        {
            int inter = 0, uni = 0;
            for (int y = 0; y < bh; y++)
            {
                int ay = ah == bh ? y : (int)((long)y * ah / bh);
                for (int x = 0; x < bw; x++)
                {
                    int ax = aw == bw ? x : (int)((long)x * aw / bw);
                    bool va = a[ay * aw + ax];
                    bool vb = b[y * bw + x];
                    if (va && vb) inter++;
                    if (va || vb) uni++;
                }
            }
            return uni == 0 ? 0 : (double)inter / uni;
        }

        // 候选缺口内部的灰度 vs 拼图块灰度（掩码内做皮尔逊相关）
        private static double Correlation(byte[] gray, int gw, int gx, int gy, int cw, int ch,
                                          byte[] pieceGray, int pw, int pmnx, int pmny,
                                          bool[] pieceCrop, int pcw, int pch)
        {
            int n = 0;
            double sx = 0, sy = 0, sxy = 0, sxx = 0, syy = 0;
            for (int y = 0; y < pch; y++)
            {
                int cy = gy + (int)((long)y * ch / pch);
                int py = pmny + y;
                for (int x = 0; x < pcw; x++)
                {
                    if (!pieceCrop[y * pcw + x]) continue;
                    int cx = gx + (int)((long)x * cw / pcw);
                    double a = gray[cy * gw + cx];
                    double b = pieceGray[py * pw + pmnx + x];
                    n++;
                    sx += a; sy += b; sxy += a * b; sxx += a * a; syy += b * b;
                }
            }
            if (n < 30) return 0;
            double vx = n * sxx - sx * sx;
            double vy = n * syy - sy * sy;
            if (vx < 1 || vy < 1) return 0;
            return (n * sxy - sx * sy) / Math.Sqrt(vx * vy);
        }

        private static int CountTrue(bool[] flags)
        {
            int n = 0;
            for (int i = 0; i < flags.Length; i++) if (flags[i]) n++;
            return n;
        }

        // ---------------- 登录 ----------------
        private void OnLogin(object sender, EventArgs e)
        {
            if (busy || closed) return;
            string user = txtUser.Text.Trim().ToLowerInvariant();
            string pass = txtPass.Text;
            if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(pass))
            {
                lblStatus.Text = "请输入账号和密码";
                (string.IsNullOrEmpty(user) ? txtUser : txtPass).Focus();
                return;
            }
            if (!CaptchaReady)
            {
                lblStatus.Text = "请先点击「获取/刷新验证码」";
                return;
            }
            if (!moved)
            {
                lblStatus.Text = "请先拖动滑块（或直接拖动图上的拼图块）把拼图块对准缺口";
                return;
            }

            SetBusy(true);
            lblStatus.Text = "正在校验滑块并登录…";

            // 固定本次请求的坐标，后台线程不再读取控件
            string pointJson = "{\"x\":" + clickX.ToString(CultureInfo.InvariantCulture)
                             + ",\"y\":" + CAPTCHA_Y.ToString(CultureInfo.InvariantCulture) + "}";
            string secret = captchaSecret, token = captchaToken;
            int px = clickX;
            Session doneSession = null;
            string err = null;

            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    string encPoint = AesEcbString(secret, pointJson);
                    string checkBody = "{\"captchaType\":\"blockPuzzle\",\"pointJson\":" + Json.Quote(encPoint)
                                     + ",\"token\":" + Json.Quote(token) + "}";
                    HttpResult chk = Req(AUTH_API + "/upms/public/captcha/check", "POST", checkBody,
                        JsonPostHeaders(), new CookieContainer(), true, 20000);
                    object chkObj = Json.Parse(chk.Body);
                    if (DictStr(chkObj, "repCode") != "0000")
                    {
                        throw new Exception("滑块未通过：" + DictStr(chkObj, "repMsg")
                                          + "（x=" + px.ToString() + "）。验证码已作废，"
                                          + "请点「获取/刷新验证码」换一张后重试。");
                    }

                    // 校验通过：server 要求 verification = AES(token + "---" + pointJson)
                    string verification = AesEcbString(secret, token + "---" + pointJson);
                    object captcha = new Dictionary<string, object>();
                    ((Dictionary<string, object>)captcha)["captchaVerification"] = verification;

                    Session s = FindOrCreateSession(user, pass);
                    if (!DoLogin(s, captcha))
                        throw new Exception("登录失败，请查看 heartbeat.log");
                    SaveCachedToken(s);
                    SaveAccountNames();
                    doneSession = s;
                }
                catch (Exception ex) { err = ex.Message; }

                UiInvoke(delegate
                {
                    if (closed) return;
                    SetBusy(false);
                    if (doneSession != null)
                    {
                        // token 已在 DoLogin 内写入该会话，不能回写到 seed/target，
                        // 否则登录第二个账号时会把 token 覆盖到第一个账号。
                        txtPass.Text = "";   // 密码立即从内存控件清除
                        WriteLog(Stamp() + " manual login OK [" + Mask(user) + "]");
                        DialogResult = DialogResult.OK;
                        return;
                    }

                    lblStatus.Text = "登录失败：" + err;
                });
            });
        }

        // ---------------- 内嵌控件 ----------------
        // 验证码画布：自绘背景图与拼图块，支持鼠标拖动 / 点击定位 / 方向键微调
        private class CaptchaView : Control
        {
            private Bitmap baseBmp, pieceBmp;
            private int pieceX, maxPiece, pieceMinX, pieceVisW;
            private bool dragging, movedInDrag;
            private int grabDX, downX;
            public event EventHandler PieceChanged;

            public CaptchaView()
            {
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                       | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                BackColor = Color.FromArgb(246, 247, 249);
                Cursor = Cursors.Hand;
                TabStop = true;
            }

            public int PieceX { get { return pieceX; } }

            public void SetImages(Bitmap baseImage, Bitmap pieceImage, int minX, int visW, int maxMove)
            {
                baseBmp = baseImage;
                pieceBmp = pieceImage;
                pieceMinX = minX;
                pieceVisW = visW;
                maxPiece = Math.Max(0, maxMove);
                pieceX = 0;
                Invalidate();
            }

            public void ClearImages()
            {
                baseBmp = null;
                pieceBmp = null;
                Invalidate();
            }

            public void SetPiece(int x, bool raise)
            {
                int nv = x;
                if (nv < 0) nv = 0;
                if (nv > maxPiece) nv = maxPiece;
                bool changed = (nv != pieceX);
                pieceX = nv;
                Invalidate();
                if (changed && raise && PieceChanged != null) PieceChanged(this, EventArgs.Empty);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.Clear(BackColor);
                if (baseBmp == null)
                {
                    using (StringFormat sf = new StringFormat())
                    {
                        sf.Alignment = StringAlignment.Center;
                        sf.LineAlignment = StringAlignment.Center;
                        g.DrawString("验证码加载后显示", Font, SystemBrushes.GrayText,
                            new RectangleF(0, 0, Width, Height), sf);
                    }
                    using (Pen p = new Pen(Color.FromArgb(205, 210, 216)))
                        g.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
                    return;
                }

                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(baseBmp, 0, 0, baseBmp.Width, baseBmp.Height);
                if (pieceBmp != null)
                    g.DrawImage(pieceBmp, pieceX, 0, pieceBmp.Width, pieceBmp.Height);
                else
                {
                    // 拼图块图缺失时退化为红色竖线，仍可手动对齐
                    using (Pen p = new Pen(Color.Red, 2))
                        g.DrawLine(p, pieceX, 0, pieceX, Height);
                }

                using (Pen p = new Pen(Color.FromArgb(205, 210, 216)))
                    g.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
            }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                base.OnMouseDown(e);
                if (baseBmp == null || e.Button != MouseButtons.Left) return;
                dragging = true;
                movedInDrag = false;
                grabDX = e.X - pieceX;
                downX = e.X;
                Capture = true;
                Focus();
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                if (!dragging) return;
                if (Math.Abs(e.X - downX) > 2) movedInDrag = true;
                SetPiece(e.X - grabDX, true);
            }

            protected override void OnMouseUp(MouseEventArgs e)
            {
                base.OnMouseUp(e);
                if (e.Button != MouseButtons.Left || !dragging) return;
                dragging = false;
                Capture = false;
                if (!movedInDrag)
                {
                    // 单击：把拼图块的中心放到点击处（相当于“点缺口”）
                    SetPiece(e.X - pieceMinX - pieceVisW / 2, true);
                }
            }

            protected override bool IsInputKey(Keys keyData)
            {
                Keys k = keyData & Keys.KeyCode;
                if (k == Keys.Left || k == Keys.Right || k == Keys.Home || k == Keys.End) return true;
                return base.IsInputKey(keyData);
            }

            protected override void OnKeyDown(KeyEventArgs e)
            {
                base.OnKeyDown(e);
                if (baseBmp == null) return;
                int step = e.Shift ? 10 : 1;
                if (e.KeyCode == Keys.Left) SetPiece(pieceX - step, true);
                else if (e.KeyCode == Keys.Right) SetPiece(pieceX + step, true);
                else if (e.KeyCode == Keys.Home) SetPiece(0, true);
                else if (e.KeyCode == Keys.End) SetPiece(maxPiece, true);
            }
        }

        // 像素级滑动条：Value 就是滑块中心相对控件左边的像素位移，1:1 对应图片坐标。
        // 原 TrackBar 把值域压缩到“宽度 - 滑块宽度”的行程，导致精度不足以通过 ±5px 校验。
        private class SlideBar : Control
        {
            public const int ThumbHalfWidth = 12;   // 拇指半宽，供布局对齐使用
            private const int ThumbW = ThumbHalfWidth * 2;
            private int maximum = 100;
            private int current;
            private bool dragging;
            public event EventHandler ValueChanged;

            public SlideBar()
            {
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint
                       | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                Height = 36;
                Cursor = Cursors.Hand;
                TabStop = true;
            }

            public int Maximum
            {
                get { return maximum; }
                set
                {
                    maximum = Math.Max(1, value);
                    if (current > maximum) current = maximum;
                    Invalidate();
                }
            }

            public int Value
            {
                get { return current; }
                set { SetValue(value, false); }
            }

            public void SetValue(int v, bool raise)
            {
                int nv = v;
                if (nv < 0) nv = 0;
                if (nv > maximum) nv = maximum;
                bool changed = (nv != current);
                current = nv;
                Invalidate();
                if (changed && raise && ValueChanged != null) ValueChanged(this, EventArgs.Empty);
            }

            private void SetFromMouse(int mouseX)
            {
                SetValue(mouseX - ThumbW / 2, true);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Parent != null ? Parent.BackColor : SystemColors.Control);

                int cy = Height / 2;
                int x0 = ThumbW / 2;
                int x1 = Width - ThumbW / 2;
                int thumbCx = x0 + current;
                if (thumbCx > x1) thumbCx = x1;

                using (Pen back = new Pen(Color.FromArgb(214, 219, 225), 6))
                {
                    back.StartCap = LineCap.Round; back.EndCap = LineCap.Round;
                    g.DrawLine(back, x0, cy, x1, cy);
                }
                if (thumbCx > x0)
                {
                    using (Pen fill = new Pen(Enabled ? Color.FromArgb(64, 132, 255) : Color.FromArgb(175, 182, 190), 6))
                    {
                        fill.StartCap = LineCap.Round; fill.EndCap = LineCap.Round;
                        g.DrawLine(fill, x0, cy, thumbCx, cy);
                    }
                }

                Rectangle thumb = new Rectangle(thumbCx - ThumbW / 2, cy - 14, ThumbW, 28);
                using (GraphicsPath path = RoundRect(thumb, 8))
                {
                    using (SolidBrush b = new SolidBrush(Enabled ? Color.FromArgb(37, 99, 235) : Color.FromArgb(165, 172, 180)))
                        g.FillPath(b, path);
                    using (Pen p = new Pen(Color.White, 2))
                        g.DrawPath(p, path);
                }
                using (Pen grip = new Pen(Color.FromArgb(226, 234, 255), 2))
                {
                    g.DrawLine(grip, thumbCx - 3, cy - 7, thumbCx - 3, cy + 7);
                    g.DrawLine(grip, thumbCx + 3, cy - 7, thumbCx + 3, cy + 7);
                }
            }

            private static GraphicsPath RoundRect(Rectangle r, int rad)
            {
                GraphicsPath p = new GraphicsPath();
                int d = rad * 2;
                p.AddArc(r.X, r.Y, d, d, 180, 90);
                p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
                p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
                p.CloseFigure();
                return p;
            }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                base.OnMouseDown(e);
                if (e.Button != MouseButtons.Left) return;
                dragging = true;
                Capture = true;
                Focus();
                SetFromMouse(e.X);
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                if (dragging) SetFromMouse(e.X);
            }

            protected override void OnMouseUp(MouseEventArgs e)
            {
                base.OnMouseUp(e);
                if (e.Button != MouseButtons.Left) return;
                dragging = false;
                Capture = false;
            }

            protected override bool IsInputKey(Keys keyData)
            {
                Keys k = keyData & Keys.KeyCode;
                if (k == Keys.Left || k == Keys.Right || k == Keys.Home || k == Keys.End) return true;
                return base.IsInputKey(keyData);
            }

            protected override void OnKeyDown(KeyEventArgs e)
            {
                base.OnKeyDown(e);
                int step = e.Shift ? 10 : 1;
                if (e.KeyCode == Keys.Left) SetValue(current - step, true);
                else if (e.KeyCode == Keys.Right) SetValue(current + step, true);
                else if (e.KeyCode == Keys.Home) SetValue(0, true);
                else if (e.KeyCode == Keys.End) SetValue(maximum, true);
            }
        }

        // 一次验证码的完整数据（后台线程产出，UI 线程接管位图）
        private class CapData
        {
            public Bitmap Base, Piece;
            public int PieceMinX, PieceMinY, PieceW, PieceH;
            public string Secret, Token;

            public void Dispose()
            {
                if (Base != null) { Base.Dispose(); Base = null; }
                if (Piece != null) { Piece.Dispose(); Piece = null; }
            }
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
