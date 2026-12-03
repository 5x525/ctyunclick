// ============================================================================
// ClickKeepAlive — TeleAgent 云电脑协议级保活（三通道 + 假鼠标）
// ----------------------------------------------------------------------------
// 原理：复刻天翼云 PC 客户端的 Clink 协议，建立 MAIN / DISPLAY / INPUTS 三条
// 真实 WebSocket 长连接，完成 mTLS 代理握手 + SPICE REDQ 票据认证，发 112
// 桌面登录，并按周期投递假鼠标移动。服务端视角=有人在用，重置空闲计时器。
//
// 链路：
//   TeleAgent operationToken → instance/list → (status=3 时 start) → connect
//   → connectURL 里的 token → desk.ctyun.cn getConnectDataByToken（RSA/AES 协商）
//   → wss://<gw>/clinkProxy/<desktopId>/{MAIN,DISPLAY,INPUTS}
//   → 代理握手 JSON → REDQ 应答（SHA1-OAEP ticket）→ READY → 心跳 + 假鼠标
//
// 账号来源：exe 同目录 keepalive_token_*.txt（由 KeepAlive.exe 手动登录后生成）
//   每行一个 operationToken（Em9xR4:... 或直接 token 值）。本程序只读，不落密码。
//
// 编译（Windows 自带 csc，C# 5 语法）：
//   csc /nologo /target:exe /out:ClickKeepAlive.exe ^
//       /reference:System.dll /reference:System.Numerics.dll ClickKeepAlive.cs
//
// 风险：第三方私有接口，随时可能变更；请仅用于自己的账号。
// ============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal static class ClickKeepAlive
{
    private const string VERSION = "1.0";
    private const string MGR_BASE = "https://agent.teleai.com.cn/teleagent-manager/v1";
    private const string CTYUN_BASE = "https://desk.ctyun.cn:8810";
    private const string UA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    // 设备标识：固定 deviceType/version，deviceCode 每账号独立持久化
    private const string DEVICE_TYPE = "60";
    private const string APP_MODEL = "2";
    private const string VERSION_HDR = "204000200";
    private const string SOFTWARE_CODE = "web_client";
    private const string ORIGIN = "https://pc.ctyun.cn";

    // 保活参数
    private const int MOVE_SEC = 30;          // 假鼠标周期（秒）
    private const int KICK_WAIT_SEC = 1800;   // 被顶后退避 30 分钟
    private const int MAIN_HEART_MS = 5000;
    private const int SUB_HEART_MS = 30000;
    private const long MAX_LOG_BYTES = 512 * 1024;

    private static readonly object logLock = new object();
    private static string logFile = "click-keepalive.log";
    private static bool verbose = false;
    private static bool noProxy = false;

    private static void Log(string line)
    {
        string full = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + line;
        lock (logLock)
        {
            try { File.AppendAllText(logFile, full + Environment.NewLine); }
            catch (Exception) { }
            try
            {
                FileInfo fi = new FileInfo(logFile);
                if (fi.Length > MAX_LOG_BYTES)
                {
                    string old = logFile + ".old";
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(logFile, old);
                }
            }
            catch (Exception) { }
        }
        if (verbose) Console.WriteLine(full);
    }

    // ========================================================================
    // JSON — 轻量解析器（自包含）
    // ========================================================================
    private static class J
    {
        private class Parser
        {
            private readonly string s; private int i;
            public Parser(string text) { s = text; }
            public object Parse() { Ws(); return Value(); }
            private void Ws() { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }
            private object Value()
            {
                Ws(); if (i >= s.Length) return null;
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
                i++; Ws();
                if (i < s.Length && s[i] == '}') { i++; return d; }
                while (i < s.Length)
                {
                    Ws(); string k = Str(); Ws();
                    if (i < s.Length && s[i] == ':') i++;
                    object v = Value(); d[k] = v; Ws();
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    if (i < s.Length && s[i] == '}') { i++; break; }
                    break;
                }
                return d;
            }
            private List<object> Arr()
            {
                List<object> a = new List<object>();
                i++; Ws();
                if (i < s.Length && s[i] == ']') { i++; return a; }
                while (i < s.Length)
                {
                    a.Add(Value()); Ws();
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    if (i < s.Length && s[i] == ']') { i++; break; }
                    break;
                }
                return a;
            }
            private string Str()
            {
                Ws(); if (i >= s.Length || s[i] != '"') return "";
                i++; StringBuilder sb = new StringBuilder();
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
    }

    private static object DV(object o, string k)
    {
        Dictionary<string, object> d = o as Dictionary<string, object>;
        if (d == null) return null;
        object v; return d.TryGetValue(k, out v) ? v : null;
    }
    private static string DS(object o, string k) { object v = DV(o, k); return v == null ? "" : v.ToString(); }
    private static int DI(object o, string k)
    {
        object v = DV(o, k); if (v == null) return 0;
        try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); } catch (Exception) { return 0; }
    }
    private static List<object> DA(object o) { List<object> l = o as List<object>; return l == null ? new List<object>() : l; }

    // ========================================================================
    // 二进制工具
    // ========================================================================
    private static byte[] U8(int n) { return new byte[] { (byte)(n & 0xff) }; }
    private static byte[] U16(int n)
    {
        byte[] b = new byte[2]; b[0] = (byte)(n & 0xff); b[1] = (byte)((n >> 8) & 0xff); return b;
    }
    private static byte[] U32(long n)
    {
        byte[] b = new byte[4];
        b[0] = (byte)(n & 0xff); b[1] = (byte)((n >> 8) & 0xff);
        b[2] = (byte)((n >> 16) & 0xff); b[3] = (byte)((n >> 24) & 0xff);
        return b;
    }
    private static byte[] Cat(params byte[][] parts)
    {
        int len = 0; foreach (byte[] p in parts) len += p.Length;
        byte[] r = new byte[len]; int o = 0;
        foreach (byte[] p in parts) { Buffer.BlockCopy(p, 0, r, o, p.Length); o += p.Length; }
        return r;
    }
    private static uint RdU32(byte[] b, int off)
    {
        return (uint)(b[off] | (b[off + 1] << 8) | (b[off + 2] << 16) | (b[off + 3] << 24));
    }
    private static ushort RdU16(byte[] b, int off)
    {
        return (ushort)(b[off] | (b[off + 1] << 8));
    }

    // ========================================================================
    // 加密工具
    // ========================================================================
    private static byte[] Sha1(byte[] b)
    {
        using (var sha = new SHA1CryptoServiceProvider())
            return sha.ComputeHash(b);
    }
    private static byte[] Md5(byte[] b)
    {
        using (var md5 = new MD5CryptoServiceProvider())
            return md5.ComputeHash(b);
    }
    private static string HexUpper(byte[] b) { return BitConverter.ToString(b).Replace("-", ""); }

    // MGF1-SHA1
    private static byte[] Mgf1Sha1(byte[] seed, int len)
    {
        byte[] buf = new byte[len]; int off = 0, counter = 0;
        while (off < len)
        {
            byte[] ctr = new byte[4];
            ctr[0] = (byte)((counter >> 24) & 0xff); ctr[1] = (byte)((counter >> 16) & 0xff);
            ctr[2] = (byte)((counter >> 8) & 0xff); ctr[3] = (byte)(counter & 0xff);
            counter++;
            byte[] h = Sha1(Cat(seed, ctr));
            int n = Math.Min(h.Length, len - off);
            Buffer.BlockCopy(h, 0, buf, off, n); off += n;
        }
        return buf;
    }

    // 有符号 BigInteger → 无符号大端字节（修正 .NET 小端有符号解析的坑）
    private static byte[] BigToBytesUnsigned(BigInteger v, int len)
    {
        byte[] be = v.ToByteArray();
        // BigInteger.ToByteArray() 是小端；末尾可能多一个 0x00 符号位
        Array.Reverse(be); // 现在是大端
        if (be.Length > len + 1)
            throw new Exception("RSA result too long: " + be.Length + " > " + (len + 1));
        if (be.Length == len + 1 && be[0] == 0x00)
        {
            byte[] t = new byte[len]; Buffer.BlockCopy(be, 1, t, 0, len); return t;
        }
        if (be.Length == len) return be;
        byte[] r = new byte[len]; Buffer.BlockCopy(be, be.Length - Math.Min(len, be.Length), r, len - Math.Min(len, be.Length), Math.Min(len, be.Length));
        return r;
    }

    // Os2ip: 无符号大端字节 → 正 BigInteger
    private static BigInteger Os2ip(byte[] bytes)
    {
        byte[] rev = (byte[])bytes.Clone();
        Array.Reverse(rev); // 小端
        if ((rev[rev.Length - 1] & 0x80) != 0)
            rev = Cat(rev, new byte[] { 0x00 }); // 强制正数
        return new BigInteger(rev);
    }

    // SPICE spice_encrypt_link: SHA1-OAEP 手工填充 + 裸 RSA(modexp)
    private static byte[] SpiceTicket(byte[] spkiDer)
    {
        // 从 SPKI DER 里解析 RSA n, e
        BigInteger n, e;
        ParseSpkiRsa(spkiDer, out n, out e);
        // RSA 模数最高位恒为 1，字节长 = ceil(bitlen/8)
        int bitLen = (int)Math.Floor(BigInteger.Log(n, 2)) + 1;
        int keyLen = (bitLen + 7) / 8;

        const int HL = 20; // SHA1
        byte[] seed = new byte[HL];
        using (var rng = new RNGCryptoServiceProvider())
            rng.GetBytes(seed);
        int iLen = keyLen - 1 - HL;
        byte[] block = new byte[iLen];
        byte[] pwHash = Sha1(new byte[0]); // 空口令
        Buffer.BlockCopy(pwHash, 0, block, 0, Math.Min(pwHash.Length, iLen));
        int sPos = iLen - 0 - 1; // password.Length=0
        block[sPos] = 0x01;
        byte[] l = Mgf1Sha1(seed, iLen);
        for (int k = 0; k < iLen; k++) block[k] ^= l[k];
        byte[] u = Mgf1Sha1(block, HL);
        for (int k = 0; k < HL; k++) seed[k] ^= u[k];
        byte[] msg = Cat(new byte[] { 0x00 }, seed, block);
        BigInteger m = Os2ip(msg);
        BigInteger c = BigInteger.ModPow(m, e, n);
        return BigToBytesUnsigned(c, keyLen);
    }

    // 从 DER SPKI (RSAPublicKey) 提取 n, e。兼容带/不带 BIT STRING 前缀。
    private static void ParseSpkiRsa(byte[] der, out BigInteger n, out BigInteger e)
    {
        int p = 0;
        // 找 0x30 0x82 len 0x30 0x82 len 0x02 ... 结构；用简单 TLV 扫描
        // 直接找第一个 INTEGER(0x02) 序列：n, e
        // 更稳妥：跳过外层 SEQUENCE 和 AlgorithmIdentifier，定位 BIT STRING 内的 RSAPublicKey
        int bitStr = FindDerTag(der, 0, 0x03); // BIT STRING
        int inner = bitStr;
        // BIT STRING: tag(1) len(...) unused-bits(1) then content
        inner += 1;
        inner += DerLenLen(der, inner);
        inner += 1; // unused bits
        // 此时 inner 指向 RSAPublicKey SEQUENCE
        int seq = inner;
        if (der[seq] == 0x30) { seq += 1; seq += DerLenLen(der, seq); }
        // n
        if (der[seq] != 0x02) throw new Exception("DER: expected INTEGER for n");
        seq += 1; int nLen = DerLen(der, seq); seq += DerLenLen(der, seq);
        byte[] nb = new byte[nLen]; Buffer.BlockCopy(der, seq, nb, 0, nLen); seq += nLen;
        // e
        if (der[seq] != 0x02) throw new Exception("DER: expected INTEGER for e");
        seq += 1; int eLen = DerLen(der, seq); seq += DerLenLen(der, seq);
        byte[] eb = new byte[eLen]; Buffer.BlockCopy(der, seq, eb, 0, eLen);
        n = Os2ip(nb); e = Os2ip(eb);
    }

    private static int FindDerTag(byte[] d, int from, byte tag)
    {
        for (int i = from; i < d.Length - 1; i++) if (d[i] == tag) return i;
        return 0;
    }
    private static int DerLenLen(byte[] d, int at)
    {
        byte b = d[at];
        if ((b & 0x80) == 0) return 1;
        return 1 + (b & 0x7f);
    }
    private static int DerLen(byte[] d, int at)
    {
        byte b = d[at];
        if ((b & 0x80) == 0) return b;
        int n = b & 0x7f, v = 0;
        for (int i = 0; i < n; i++) v = (v << 8) | d[at + 1 + i];
        return v;
    }

    // 生成 RSA-2048 公钥的 SPKI DER（.NET4 无 ExportSubjectPublicKeyInfo，手工构造）
    private static byte[] ExportSpki(RSACryptoServiceProvider rsa)
    {
        RSAParameters p = rsa.ExportParameters(false);
        byte[] n = StripLeadingZero(p.Modulus);
        byte[] e = StripLeadingZero(p.Exponent);
        byte[] intN = Tlv(0x02, n);
        byte[] intE = Tlv(0x02, e);
        byte[] rsaKey = Tlv(0x30, Cat(intN, intE));
        // AlgorithmIdentifier: SEQUENCE { OID rsaEncryption 1.2.840.113549.1.1.1, NULL }
        byte[] oid = new byte[] { 0x06, 0x09, 0x2a, 0x86, 0x48, 0x86, 0xf7, 0x0d, 0x01, 0x01, 0x01 };
        byte[] alg = Tlv(0x30, Cat(oid, new byte[] { 0x05, 0x00 }));
        byte[] bit = Tlv(0x03, Cat(new byte[] { 0x00 }, rsaKey));
        return Tlv(0x30, Cat(alg, bit));
    }
    private static byte[] StripLeadingZero(byte[] b)
    {
        int i = 0; while (i < b.Length - 1 && b[i] == 0) i++;
        if (i == 0) return b;
        byte[] r = new byte[b.Length - i]; Buffer.BlockCopy(b, i, r, 0, r.Length); return r;
    }
    private static byte[] Tlv(byte tag, byte[] val)
    {
        byte[] len;
        if (val.Length < 128) len = new byte[] { (byte)val.Length };
        else if (val.Length < 256) len = new byte[] { 0x81, (byte)val.Length };
        else len = new byte[] { 0x82, (byte)((val.Length >> 8) & 0xff), (byte)(val.Length & 0xff) };
        return Cat(new byte[] { tag }, len, val);
    }

    private static byte[] AesCbcEncrypt(byte[] plain, byte[] key)
    {
        using (RijndaelManaged aes = new RijndaelManaged())
        {
            aes.Key = key; aes.IV = new byte[16]; aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7;
            using (ICryptoTransform t = aes.CreateEncryptor())
                return t.TransformFinalBlock(plain, 0, plain.Length);
        }
    }
    private static byte[] AesCbcDecrypt(byte[] cipher, byte[] key)
    {
        using (RijndaelManaged aes = new RijndaelManaged())
        {
            aes.Key = key; aes.IV = new byte[16]; aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7;
            using (ICryptoTransform t = aes.CreateDecryptor())
                return t.TransformFinalBlock(cipher, 0, cipher.Length);
        }
    }
    private static string RandomDeviceCode()
    {
        const string chars = "abcdefghijklmnopqrstuvwxyz0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        byte[] buf = new byte[32];
        using (var rng = new RNGCryptoServiceProvider())
            rng.GetBytes(buf);
        StringBuilder sb = new StringBuilder("web_");
        for (int i = 0; i < 32; i++) sb.Append(chars[buf[i] % chars.Length]);
        return sb.ToString();
    }

    // ========================================================================
    // HTTP
    // ========================================================================
    private class Resp
    {
        public int Status;
        public string Body = "";
        public WebHeaderCollection Headers;
    }

    private static Resp Req(string url, string method, string body, Dictionary<string, string> headers, int timeoutMs)
    {
        HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
        // 只让本程序的 HTTP 在直连模式下绕过代理；不动全局 DefaultWebProxy，
        // 否则会干扰统一 exe 里托盘程序的登录/积分请求。
        if (noProxy) req.Proxy = null;
        req.Method = method; req.Timeout = timeoutMs; req.ReadWriteTimeout = timeoutMs;
        req.AllowAutoRedirect = false; req.KeepAlive = true;
        req.ServicePoint.Expect100Continue = false;
        if (headers != null)
            foreach (KeyValuePair<string, string> kv in headers)
            {
                if (kv.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) req.UserAgent = kv.Value;
                else if (kv.Key.Equals("Referer", StringComparison.OrdinalIgnoreCase)) req.Referer = kv.Value;
                else if (kv.Key.Equals("Origin", StringComparison.OrdinalIgnoreCase)) req.Headers["Origin"] = kv.Value;
                else if (kv.Key.Equals("Accept", StringComparison.OrdinalIgnoreCase)) req.Accept = kv.Value;
                else if (kv.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) req.ContentType = kv.Value;
                else req.Headers[kv.Key] = kv.Value;
            }
        if (body != null)
        {
            byte[] data = Encoding.UTF8.GetBytes(body);
            req.ContentLength = data.Length;
            using (Stream st = req.GetRequestStream()) st.Write(data, 0, data.Length);
        }
        HttpWebResponse resp = null; Resp r = new Resp();
        try
        {
            resp = (HttpWebResponse)req.GetResponse();
            r.Status = (int)resp.StatusCode; r.Headers = resp.Headers;
            using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                r.Body = sr.ReadToEnd();
        }
        catch (WebException we)
        {
            resp = we.Response as HttpWebResponse;
            if (resp != null)
            {
                r.Status = (int)resp.StatusCode; r.Headers = resp.Headers;
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    r.Body = sr.ReadToEnd();
            }
            else throw new Exception("network: " + we.Message);
        }
        finally { if (resp != null) resp.Close(); }
        return r;
    }

    // ========================================================================
    // CtyunClient — 密钥协商 + 加密请求 + getConnectDataByToken
    // ========================================================================
    private class CtyunClient
    {
        private string deviceCode;
        private string eid = "";
        private byte[] aesKey = null;   // encKey 解出的 key（仅用于解 encData）
        private byte[] reqKey = null;   // evalue：加密请求体/解 edata 用
        private long seq = 0, lastReq = 0;

        public CtyunClient(string deviceCode) { this.deviceCode = deviceCode; }

        private string ReqId()
        {
            long v = DateTimeOffset.Now.ToUnixTimeMilliseconds() + seq++;
            if (v <= lastReq) v = lastReq + 1;
            lastReq = v; return v.ToString(CultureInfo.InvariantCulture);
        }

        private Dictionary<string, string> Headers(string reqId, string ts, bool enc)
        {
            Dictionary<string, string> h = new Dictionary<string, string>();
            h["CTG-APPMODEL"] = APP_MODEL;
            h["CTG-DEVICECODE"] = deviceCode;
            h["CTG-DEVICETYPE"] = DEVICE_TYPE;
            h["CTG-REQUESTID"] = reqId;
            h["CTG-SOFTWARECODE"] = SOFTWARE_CODE;
            h["CTG-TIMESTAMP"] = ts;
            h["CTG-VERSION"] = VERSION_HDR;
            h["Origin"] = ORIGIN;
            h["Referer"] = ORIGIN + "/";
            h["User-Agent"] = UA;
            if (enc && !string.IsNullOrEmpty(eid))
            {
                h["CTG-REQDATA-ETYPE"] = "2";
                h["CTG-NEGO-EKEYID"] = eid;
            }
            return h;
        }

        // GET /api/cdserv/client/getServData （匿名）
        public object GetServData()
        {
            string reqId = ReqId(), ts = DateTimeOffset.Now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
            Resp r = Req(CTYUN_BASE + "/api/cdserv/client/getServData", "GET", null, Headers(reqId, ts, false), 20000);
            return J.Parse(r.Body);
        }

        // POST /api/auth/client/negotiationEncKey ：RSA2048(PKCS1v1.5) 交换 32 字节 AES key
        public void Negotiate()
        {
            RSACryptoServiceProvider rsa = new RSACryptoServiceProvider(2048);
            byte[] spki;
            try
            {
                spki = ExportSpki(rsa);
            }
            finally
            {
                rsa.Dispose();
            }
            string certData = Convert.ToBase64String(spki);

            string reqId = ReqId(), ts = DateTimeOffset.Now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
            Dictionary<string, string> h = Headers(reqId, ts, false);
            h["Content-Type"] = "application/json";
            string payload = "{\"etype\":\"2\",\"certType\":\"2\",\"certData\":" + J.Quote(certData) + "}";
            Resp r = Req(CTYUN_BASE + "/api/auth/client/negotiationEncKey", "POST", payload, h, 20000);
            object jo = J.Parse(r.Body);
            if (DI(jo, "code") != 0) throw new Exception("negotiationEncKey failed: " + Trunc(r.Body, 120));

            object data = DV(jo, "data");
            string encKey = DS(data, "encKey");
            string encData = DS(data, "encData");
            byte[] raw = rsa.Decrypt(Convert.FromBase64String(encKey), false); // PKCS1 v1.5
            string aesKeyStr = Encoding.UTF8.GetString(raw).TrimEnd('\0');
            aesKey = Encoding.UTF8.GetBytes(aesKeyStr); // 32 字节 ASCII
            if (aesKey.Length != 32) throw new Exception("unexpected AES key len=" + aesKey.Length);

            string infoJson;
            try { infoJson = Encoding.UTF8.GetString(AesCbcDecrypt(Convert.FromBase64String(encData), aesKey)); }
            catch (Exception) { infoJson = Encoding.UTF8.GetString(raw); }
            object info = J.Parse(infoJson);
            eid = DS(info, "eid");
            string evalue = DS(info, "evalue");
            if (string.IsNullOrEmpty(eid)) throw new Exception("no eid from negotiation");
            reqKey = Encoding.UTF8.GetBytes(string.IsNullOrEmpty(evalue) ? aesKeyStr : evalue);
            Log("negotiate ok, eid=" + Trunc(eid, 16) + " evalueLen=" + reqKey.Length);
        }

        // 通用加密请求：POST body -> {data: base64(AES(JSON))}；响应 edata 用同一 key 解密
        public object Request(string path, object payloadObj)
        {
            if (reqKey == null) throw new Exception("not negotiated");
            string reqId = ReqId(), ts = DateTimeOffset.Now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
            Dictionary<string, string> h = Headers(reqId, ts, true);
            h["Content-Type"] = "application/json";
            string json = SerializeSimple(payloadObj);
            byte[] enc = AesCbcEncrypt(Encoding.UTF8.GetBytes(json), reqKey);
            string body = "{\"data\":" + J.Quote(Convert.ToBase64String(enc)) + "}";
            Resp r = Req(CTYUN_BASE + "/api/" + path, "POST", body, h, 20000);
            object jo = J.Parse(r.Body);
            // 响应体可能直接是 {edata:"..."}，需要解密
            string edata = DS(jo, "edata");
            if (!string.IsNullOrEmpty(edata))
            {
                try
                {
                    string dec = Encoding.UTF8.GetString(AesCbcDecrypt(Convert.FromBase64String(edata), reqKey));
                    return J.Parse(dec);
                }
                catch (Exception ex) { Log("edata decrypt failed: " + ex.Message); }
            }
            return jo;
        }

        // 用 TeleAgent connectURL 里的 token 换桌面连接信息（匿名）
        public object ConnectByToken(string connectToken)
        {
            Dictionary<string, object> p = new Dictionary<string, object>();
            p["connectToken"] = connectToken;
            p["osType"] = "windows";
            p["deviceType"] = DEVICE_TYPE;
            p["from"] = "_ai_target_";
            return Request("desktop/client/getConnectDataByToken", p);
        }

        private static string SerializeSimple(object o)
        {
            Dictionary<string, object> d = o as Dictionary<string, object>;
            if (d == null) return "{}";
            StringBuilder sb = new StringBuilder("{"); bool first = true;
            foreach (KeyValuePair<string, object> kv in d)
            {
                if (!first) sb.Append(",");
                first = false;
                sb.Append(J.Quote(kv.Key)).Append(":");
                if (kv.Value is string) sb.Append(J.Quote((string)kv.Value));
                else if (kv.Value is bool) sb.Append((bool)kv.Value ? "true" : "false");
                else sb.Append(kv.Value == null ? "null" : Convert.ToString(kv.Value, CultureInfo.InvariantCulture));
            }
            sb.Append("}"); return sb.ToString();
        }
    }

    private static string Trunc(string s, int n) { return s == null ? "" : (s.Length > n ? s.Substring(0, n) + "..." : s); }

    // ========================================================================
    // ClickChannel — 单条 WebSocket 通道的协议状态机
    // ========================================================================
    private class ChannelCfg
    {
        public string Base;         // wss://gw/clinkProxy
        public long DesktopId;
        public string Host, Port, Ca, Cert, Key, ServerName;
        public int Type;            // 1=MAIN 2=DISPLAY 3=INPUTS
        public long ConnectionId;
        public int[] ChannelCaps;
        public int HeartMs;
        public string Name;
    }

    private class ClickChannel
    {
        private readonly ChannelCfg cfg;
        private ClientWebSocket ws;
        private readonly byte[] RX = new byte[1 << 16];
        private MemoryStream buf = new MemoryStream();
        private int need = 1;
        private int state = 0; // 0=connecting 1=open 2=start 3=link 4=ticket 5=ready
        private int pendingType = 0;
        private Timer heart;
        private volatile bool stopping = false;
        public bool Ready { get; private set; }
        public int Heartbeats = 0;
        public int CloseCode = 0;

        // 回调
        public Action<ClickChannel> OnReady;
        public Action<ClickChannel, int, byte[]> OnMessage;
        public Action<ClickChannel> OnClose;
        public Action<ClickChannel, int> OnAuthFail;
        public Action<ClickChannel> OnHeartbeat;

        public ClickChannel(ChannelCfg c) { cfg = c; }

        private void L(string m) { Log("[" + cfg.Name + "] " + m); }

        public void Connect()
        {
            Task.Run(() => ConnectAsync()).ContinueWith(t =>
            {
                if (t.IsFaulted) L("connect fault: " + Trunc(t.Exception.ToString(), 200));
            });
        }

        private async Task ConnectAsync()
        {
            try
            {
                ws = new ClientWebSocket();
                if (noProxy) ws.Options.Proxy = null;   // 绕过系统代理直连网关
                ws.Options.AddSubProtocol("binary");
                ws.Options.SetRequestHeader("Origin", ORIGIN);
                // User-Agent / Referer 在 .NET ClientWebSocket 里是受保护头，
                // 不能通过 SetRequestHeader 设置；框架会自行发送 UA，服务端可接受。
                string url = cfg.Base + "/" + cfg.DesktopId + "/" + cfg.Name;
                L("ws -> " + url);
                CancellationTokenSource cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await ws.ConnectAsync(new Uri(url), cts.Token);
                L("ws open");

                // 代理握手 JSON
                Dictionary<string, object> handshake = new Dictionary<string, object>();
                handshake["type"] = cfg.Type; handshake["ssl"] = 1;
                handshake["host"] = cfg.Host; handshake["port"] = cfg.Port;
                handshake["ca"] = cfg.Ca; handshake["cert"] = cfg.Cert; handshake["key"] = cfg.Key;
                handshake["servername"] = cfg.ServerName; handshake["oqs"] = 0;
                byte[] hb = Encoding.UTF8.GetBytes(SimpleJson(handshake));
                await ws.SendAsync(new ArraySegment<byte>(hb), WebSocketMessageType.Text, true, CancellationToken.None);

                await ReceiveLoop();
            }
            catch (Exception ex)
            {
                if (!stopping) L("error: " + Trunc(ex.Message, 200));
            }
            finally
            {
                Ready = false;
                if (heart != null) { try { heart.Dispose(); } catch (Exception) { } heart = null; }
                L("closed code=" + CloseCode);
                if (!stopping && OnClose != null) OnClose(this);
            }
        }

        private async Task ReceiveLoop()
        {
            while (!stopping && ws.State == WebSocketState.Open)
            {
                WebSocketReceiveResult rr;
                try { rr = await ws.ReceiveAsync(new ArraySegment<byte>(RX), CancellationToken.None); }
                catch (Exception) { break; }
                if (rr.MessageType == WebSocketMessageType.Close) { CloseCode = rr.CloseStatus.HasValue ? (int)rr.CloseStatus.Value : 1005; break; }
                if (rr.Count > 0)
                {
                    buf.Write(RX, 0, rr.Count);
                    if (rr.EndOfMessage) Pump();
                }
            }
        }

        private void Pump()
        {
            byte[] all = buf.ToArray();
            int pos = 0;
            while (need > 0 && all.Length - pos >= need)
            {
                byte[] chunk = new byte[need];
                Buffer.BlockCopy(all, pos, chunk, 0, need); pos += need;
                Step(chunk);
            }
            // 复用同一 MemoryStream，避免每次 Pump 分配新对象
            buf.SetLength(0);
            if (pos < all.Length) buf.Write(all, pos, all.Length - pos);
        }

        private void Step(byte[] chunk)
        {
            if (state == 0) // OPEN: 等 1 字节代理确认
            {
                if (chunk[0] != 1) { L("proxy rejected: " + Encoding.UTF8.GetString(chunk)); return; }
                // linkMess(type, channelId=0, commonCaps=[9], channelCaps=cfg.ChannelCaps)
                byte[] mess = LinkMess(cfg.Type, 0, new int[] { 9 }, cfg.ChannelCaps ?? new int[0]);
                // 前 4 字节写 connectionId
                byte[] cid = U32(cfg.ConnectionId);
                Buffer.BlockCopy(cid, 0, mess, 0, 4);
                byte[] hdr = LinkHeader(mess.Length);
                Send(Cat(hdr, mess));
                state = 1; need = 16; return;
            }
            if (state == 1) // START: REDQ header 16 字节
            {
                if (Encoding.ASCII.GetString(chunk, 0, 4) != "REDQ") { L("bad magic"); return; }
                need = (int)RdU32(chunk, 12);
                state = 2; return;
            }
            if (state == 2) // LINK: 服务端公钥 + caps
            {
                uint err = RdU32(chunk, 0);
                if (err != 0) { L("link error " + err); return; }
                byte[] der = new byte[162]; Buffer.BlockCopy(chunk, 4, der, 0, 162);
                byte[] auth = new byte[4 + 128];
                byte[] ec = U32(1); Buffer.BlockCopy(ec, 0, auth, 0, 4);
                byte[] ticket = SpiceTicket(der);
                Buffer.BlockCopy(ticket, 0, auth, 4, Math.Min(128, ticket.Length));
                Send(auth);
                state = 3; need = 4; return;
            }
            if (state == 3) // TICKET: 认证结果
            {
                uint code = RdU32(chunk, 0);
                if (code != 0) { L("auth failed code=" + code); if (OnAuthFail != null) OnAuthFail(this, (int)code); return; }
                state = 4; need = 6; Ready = true;
                L("READY (auth ok), heartbeat " + cfg.HeartMs + "ms");
                StartHeartbeat();
                if (OnReady != null) OnReady(this);
                return;
            }
            if (state == 4) // READY: 消息头 6 字节
            {
                int type = RdU16(chunk, 0);
                uint size = RdU32(chunk, 2);
                if (size == 0) { Handle(type, new byte[0]); need = 6; return; }
                pendingType = type; need = (int)size; state = 5; return;
            }
            if (state == 5) // BODY
            {
                Handle(pendingType, chunk); state = 4; need = 6; return;
            }
        }

        private void Handle(int type, byte[] data)
        {
            if (type == 4) { byte[] d = Sub(data, 0, 12); Send(Cat(U16(3), U32(d.Length), d)); return; }   // PING->PONG
            if (type == 3) { byte[] d = U32(RdU32(data, 0)); Send(Cat(U16(1), U32(d.Length), d)); return; } // SET_ACK->ACK_SYNC
            if (type == 9) { Heartbeats++; if (OnHeartbeat != null) OnHeartbeat(this); return; }
            if (type == 7) { L("NOTIFY: " + Trunc(Encoding.UTF8.GetString(Sub(data, 4, Math.Min(80, Math.Max(0, data.Length - 4)))), 80)); return; }
            if (OnMessage != null) OnMessage(this, type, data);
        }

        private void StartHeartbeat()
        {
            heart = new Timer(delegate
            {
                if (!Ready || stopping) return;
                try { Send(Msg(7)); Heartbeats++; }
                catch (Exception) { }
            }, null, cfg.HeartMs, cfg.HeartMs);
        }

        private byte[] LinkMess(int type, int channelId, int[] commonCaps, int[] channelCaps)
        {
            byte[] cc = new byte[commonCaps.Length * 4];
            for (int i = 0; i < commonCaps.Length; i++) Buffer.BlockCopy(U32(commonCaps[i]), 0, cc, i * 4, 4);
            byte[] hc = new byte[channelCaps.Length * 4];
            for (int i = 0; i < channelCaps.Length; i++) Buffer.BlockCopy(U32(channelCaps[i]), 0, hc, i * 4, 4);
            return Cat(
                U32(0), U8(type), U8(channelId),
                U32(commonCaps.Length), U32(channelCaps.Length), U32(18),
                cc, hc);
        }
        private byte[] LinkHeader(int size) { return Cat(Encoding.ASCII.GetBytes("REDQ"), U32(2), U32(2), U32(size)); }
        private byte[] Msg(int type) { return Cat(U16(type), U32(0)); }
        private byte[] Sub(byte[] b, int off, int len)
        {
            if (len <= 0 || off >= b.Length) return new byte[0];
            len = Math.Min(len, b.Length - off);
            byte[] r = new byte[len]; Buffer.BlockCopy(b, off, r, 0, len); return r;
        }

        private readonly object sendLock = new object();
        private void Send(byte[] data)
        {
            if (ws == null || ws.State != WebSocketState.Open) return;
            // ClientWebSocket 不允许两个线程同时 SendAsync；心跳和假鼠标都走这里。
            lock (sendLock)
            {
                if (ws == null || ws.State != WebSocketState.Open) return;
                ws.SendAsync(new ArraySegment<byte>(data), WebSocketMessageType.Binary, true, CancellationToken.None).Wait();
            }
        }
        public bool SendMsg(int type, byte[] data)
        {
            if (!Ready) return false;
            try { Send(Cat(U16(type), U32(data.Length), data)); return true; }
            catch (Exception) { return false; }
        }
        public void Close()
        {
            stopping = true; Ready = false;
            if (heart != null) { try { heart.Dispose(); } catch (Exception) { } heart = null; }
            try { if (ws != null) ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "reset", CancellationToken.None).Wait(1000); } catch (Exception) { }
            try { if (ws != null) ws.Dispose(); } catch (Exception) { }
        }

        private static string SimpleJson(Dictionary<string, object> d)
        {
            StringBuilder sb = new StringBuilder("{"); bool first = true;
            foreach (KeyValuePair<string, object> kv in d)
            {
                if (!first) sb.Append(","); first = false;
                sb.Append(J.Quote(kv.Key)).Append(":");
                object v = kv.Value;
                if (v is string) sb.Append(J.Quote((string)v));
                else if (v is int) sb.Append(((int)v).ToString(CultureInfo.InvariantCulture));
                else if (v is int[]) { sb.Append("["); bool f2 = true; foreach (int x in (int[])v) { if (!f2) sb.Append(","); f2 = false; sb.Append(x.ToString(CultureInfo.InvariantCulture)); } sb.Append("]"); }
                else sb.Append(v == null ? "null" : v.ToString());
            }
            sb.Append("}"); return sb.ToString();
        }
    }

    // ========================================================================
    // Worker — 单账号：token → 凭据 → 三通道 → 心跳 + 假鼠标
    // ========================================================================
    private class Worker
    {
        private readonly string name;
        private readonly string token;      // operationToken
        private readonly string deviceCode;
        private readonly string dataDir;
        private volatile bool stop = false;

        private ClickChannel main, display, inputs;
        private long sessionId = 0;
        private int mouseMode = 1;
        private int sent = 0, acked = 0, reconnects = 0, netFailures = 0;
        private long nextRetryAt = 0;
        private Timer mouseTimer;
        private Thread mouseBurstThread;
        private readonly object mouseBurstLock = new object();
        private readonly object chLock = new object();

        public Worker(string name, string token, string dataDir)
        {
            this.name = name; this.token = token.Trim(); this.dataDir = dataDir;
            this.deviceCode = LoadDeviceCode(name, dataDir);
        }
        private void L(string m) { Log("[" + name + "] " + m); }

        private string LoadDeviceCode(string nm, string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
                string safe = Sanitize(nm);
                string path = Path.Combine(dir, "device_" + safe + ".txt");
                if (File.Exists(path)) return File.ReadAllText(path).Trim();
                string dc = RandomDeviceCode();
                File.WriteAllText(path, dc);
                L("deviceCode generated: " + Trunc(dc, 12));
                return dc;
            }
            catch (Exception ex) { L("deviceCode error: " + ex.Message); return RandomDeviceCode(); }
        }

        public void Start() { Task.Run(() => Run()); }

        // 供统一托盘程序显示状态：三通道是否全部就绪
        public bool IsReady
        {
            get
            {
                lock (chLock)
                {
                    return main != null && main.Ready
                        && display != null && display.Ready
                        && inputs != null && inputs.Ready;
                }
            }
        }

        public void Stop()
        {
            stop = true;
            CloseAll();
            if (mouseTimer != null) { try { mouseTimer.Dispose(); } catch (Exception) { } mouseTimer = null; }
            lock (mouseBurstLock) { mouseBurstThread = null; }
            L("stopped");
        }

        private void Run()
        {
            while (!stop)
            {
                try
                {
                    Connect();
                    return; // Connect 内部通过回调异步维持；这里返回后靠 timer 唤醒检查
                }
                catch (Exception ex)
                {
                    L("connect failed: " + Trunc(ex.Message, 200));
                    ScheduleRetry(KICK_WAIT_SEC * 1000, "error");
                    return;
                }
            }
        }

        private void ScheduleRetry(int delayMs, string kind)
        {
            if (stop) return;
            nextRetryAt = DateTimeOffset.Now.ToUnixTimeMilliseconds() + delayMs;
            L("retry in " + Math.Round(delayMs / 1000.0) + "s (" + kind + ")");
            Timer t = null;
            t = new Timer(delegate
            {
                if (t != null) { try { t.Dispose(); } catch (Exception) { } }
                if (stop) return;
                reconnects++; L("reconnect #" + reconnects);
                CloseAll();
                try { Connect(); } catch (Exception ex) { L("reconnect failed: " + Trunc(ex.Message, 160)); ScheduleRetry(60000, "error"); }
            }, null, delayMs, Timeout.Infinite);
        }

        private object Mgr(string path, string method, string body)
        {
            Dictionary<string, string> h = new Dictionary<string, string>();
            h["User-Agent"] = UA; h["Content-Type"] = "application/json";
            h["Cookie"] = "operationToken=" + token;
            h["x-client-platform"] = "web";
            h["Referer"] = "https://agent.teleai.com.cn/teleagent";
            h["Accept"] = "application/json, text/plain, */*";
            Resp r = Req(MGR_BASE + path, method, body, h, 20000);
            return J.Parse(r.Body);
        }

        private void Connect()
        {
            L("get connect credentials...");
            // 1) instance/list
            object list = Mgr("/instance/list", "GET", null);
            List<object> insts = DA(DV(list, "data"));
            if (insts.Count == 0) throw new Exception("no instance");
            object inst = insts[0];
            int status = DI(inst, "status");
            string iid = DS(inst, "id");
            L("instance status=" + status + " id=" + Trunc(iid, 18));

            // 2) status=3 关机 -> start 并等待就绪
            if (status == 3)
            {
                L("instance stopped, calling start");
                Mgr("/instance/start", "POST", "{\"id\":" + J.Quote(iid) + "}");
                for (int i = 0; i < 60; i++)
                {
                    Thread.Sleep(3000);
                    object l2 = Mgr("/instance/list", "GET", null);
                    List<object> a2 = DA(DV(l2, "data"));
                    if (a2.Count > 0 && DI(a2[0], "status") == 100) { L("instance ready (status=100)"); break; }
                }
            }

            // 3) connect -> connectURL
            object con = Mgr("/instance/connect", "POST", "{\"id\":" + J.Quote(iid) + "}");
            string url = DS(DV(con, "data"), "connectURL");
            if (string.IsNullOrEmpty(url)) throw new Exception("no connectURL");
            string connectToken = ParseFragToken(url);
            if (string.IsNullOrEmpty(connectToken)) throw new Exception("no token in connectURL");
            L("connectURL token len=" + connectToken.Length);

            // 4) ctyun 协商 + getConnectDataByToken
            CtyunClient c = new CtyunClient(deviceCode);
            c.GetServData();
            c.Negotiate();
            object cd = c.ConnectByToken(connectToken);
            if (DI(cd, "code") != 0) throw new Exception("getConnectDataByToken failed: " + Trunc(SimpleDump(cd), 160));
            object d = DV(cd, "data");
            object di = DV(d, "desktopInfo");
            if (di == null) throw new Exception("no desktopInfo");

            long desktopId = ParseLong(DS(di, "desktopId"));
            string gw = DS(di, "clinkLvsOutHost");
            if (string.IsNullOrEmpty(gw)) gw = "deskmsgz.ctyun.cn:9011";
            string host = DS(di, "internalIp");
            string port = DS(di, "internalPort");
            string servername = host + ":" + port;
            L("desktopId=" + desktopId + " gw=" + gw + " host=" + Trunc(host, 30));

            ChannelCfg common = new ChannelCfg();
            mcfg = common;
            common.Base = "wss://" + gw + "/clinkProxy";
            common.DesktopId = desktopId;
            common.Host = host; common.Port = port;
            common.Ca = DS(di, "caCert"); common.Cert = DS(di, "clientCert"); common.Key = DS(di, "clientKey");
            common.ServerName = servername;
            string deskToken = DS(di, "token");
            common.ConnectionId = 0;

            // 5) 构建三通道
            ClickChannel m = new ClickChannel(CfgFor(common, "MAIN", 1, new int[] { 4 + 2048 }, MAIN_HEART_MS));
            m.OnReady = delegate(ClickChannel ch)
            {
                L("MAIN READY, sending LOGIN_INFO(112)");
                byte[] li = LoginInfo(desktopId, deskToken, DEVICE_TYPE, deviceCode, "");
                ch.SendMsg(112, li);
                CheckAllReady();
            };
            m.OnHeartbeat = delegate(ClickChannel ch) { };
            m.OnAuthFail = delegate(ClickChannel ch, int code)
            {
                L("MAIN auth failed code=" + code + " -> someone is using this desktop, backoff " + (KICK_WAIT_SEC / 60) + "min");
                ScheduleRetry(KICK_WAIT_SEC * 1000, "kick");
            };
            m.OnMessage = delegate(ClickChannel ch, int type, byte[] data)
            {
                if (type == 103 && data.Length >= 16)
                {
                    sessionId = RdU32(data, 0);
                    mouseMode = RdU32(data, 12) == 2 ? 2 : 1;
                    common.ConnectionId = sessionId;
                    L("MAIN_INIT mouseMode=" + (mouseMode == 2 ? "CLIENT(pos)" : "SERVER(rel)") + " session=" + sessionId);
                    // 启动 DISPLAY / INPUTS
                    ClickChannel dch = new ClickChannel(CfgFor(common, "DISPLAY", 2, new int[] { 1 }, SUB_HEART_MS));
                    dch.OnReady = delegate(ClickChannel c2)
                    {
                        c2.SendMsg(101, Cat(U32(1), U32(0), U32(10485760), U32(0)));
                        CheckAllReady();
                    };
                    dch.OnClose = delegate(ClickChannel c2) { RestartChannel("DISPLAY"); };
                    ClickChannel ich = new ClickChannel(CfgFor(common, "INPUTS", 3, new int[0], SUB_HEART_MS));
                    ich.OnReady = delegate(ClickChannel c2)
                    {
                        c2.SendMsg(103, U16(0));
                        L("INPUTS ready, fake mouse every " + MOVE_SEC + "s");
                        StartMouse(c2);
                        CheckAllReady();
                    };
                    ich.OnMessage = delegate(ClickChannel c2, int t2, byte[] d2)
                    {
                        if (t2 == 111) { Interlocked.Increment(ref acked); }
                    };
                    ich.OnClose = delegate(ClickChannel c2) { RestartChannel("INPUTS"); };
                    lock (chLock) { display = dch; inputs = ich; }
                    dch.Connect(); ich.Connect();
                }
                else if (type == 107) L("AGENT_CONNECTED");
                else if (type == 108) L("AGENT_DISCONNECTED");
                else if (type == 119) { L("CLIENT_OFFLINE: session taken over, backoff " + (KICK_WAIT_SEC / 60) + "min"); ScheduleRetry(KICK_WAIT_SEC * 1000, "kick"); }
            };
            m.OnClose = delegate(ClickChannel ch)
            {
                if (stop) return;
                int code = ch.CloseCode;
                bool clean = code == 1000 || code == 1001 || code == 1005 || code == 0;
                if (clean) { L("MAIN closed cleanly (code=" + code + ") -> treated as takeover, backoff " + (KICK_WAIT_SEC / 60) + "min"); ScheduleRetry(KICK_WAIT_SEC * 1000, "kick"); }
                else { netFailures++; int delay = (int)Math.Min(300000, 15000 * Math.Pow(2, netFailures - 1)); L("MAIN abnormal close code=" + code + " -> network backoff " + (delay / 1000) + "s"); ScheduleRetry(delay, "error"); }
            };

            lock (chLock) { main = m; }
            m.Connect();
            L("three-channel worker started");
        }

        private ChannelCfg CfgFor(ChannelCfg c, string name, int type, int[] caps, int heartMs)
        {
            ChannelCfg x = new ChannelCfg();
            x.Base = c.Base; x.DesktopId = c.DesktopId; x.Host = c.Host; x.Port = c.Port;
            x.Ca = c.Ca; x.Cert = c.Cert; x.Key = c.Key; x.ServerName = c.ServerName;
            x.ConnectionId = c.ConnectionId; x.Name = name; x.Type = type;
            x.ChannelCaps = caps; x.HeartMs = heartMs;
            return x;
        }

        private void CheckAllReady()
        {
            ClickChannel a, b, c;
            lock (chLock) { a = main; b = inputs; c = display; }
            if (a != null && a.Ready && b != null && b.Ready && c != null && c.Ready)
                L("ALL THREE CHANNELS READY (mouse sent=" + sent + " ack=" + acked + ")");
        }

        private void RestartChannel(string which)
        {
            if (stop) return;
            ClickChannel m;
            lock (chLock) { m = main; }
            if (m == null || !m.Ready) return;
            Timer t = null;
            t = new Timer(delegate
            {
                if (t != null) { try { t.Dispose(); } catch (Exception) { } }
                if (stop) return;
                lock (chLock)
                {
                    m = main; if (m == null || !m.Ready) return;
                    if (which == "DISPLAY") { if (display != null) display.Close(); display = BuildDisplay(m); display.Connect(); }
                    if (which == "INPUTS") { if (inputs != null) inputs.Close(); inputs = BuildInputs(m); inputs.Connect(); }
                }
                L(which + " restarted");
            }, null, 3000, Timeout.Infinite);
        }

        private ClickChannel BuildDisplay(ClickChannel m)
        {
            ChannelCfg c = CfgFor(mcfg, "DISPLAY", 2, new int[] { 1 }, SUB_HEART_MS);
            ClickChannel d = new ClickChannel(c);
            d.OnReady = delegate(ClickChannel x) { x.SendMsg(101, Cat(U32(1), U32(0), U32(10485760), U32(0))); CheckAllReady(); };
            d.OnClose = delegate(ClickChannel x) { RestartChannel("DISPLAY"); };
            return d;
        }
        private ClickChannel BuildInputs(ClickChannel m)
        {
            ChannelCfg c = CfgFor(mcfg, "INPUTS", 3, new int[0], SUB_HEART_MS);
            ClickChannel i = new ClickChannel(c);
            i.OnReady = delegate(ClickChannel x) { x.SendMsg(103, U16(0)); StartMouse(x); CheckAllReady(); };
            i.OnMessage = delegate(ClickChannel x, int t, byte[] d) { if (t == 111) Interlocked.Increment(ref acked); };
            i.OnClose = delegate(ClickChannel x) { RestartChannel("INPUTS"); };
            return i;
        }
        private ChannelCfg mcfg; // 在 Connect 里赋值

        private void StartMouse(ClickChannel ch)
        {
            if (mouseTimer != null) { try { mouseTimer.Dispose(); } catch (Exception) { } }
            int[] step = new int[] { 0 };
            int[,] ring = new int[4, 2] { { 0, 0 }, { 20, 0 }, { 20, 20 }, { 0, 20 } };

            // 每 30 秒触发一批。每批 4 条，间隔 250ms，由独立后台线程顺序发送：
            // - 不用局部 Timer，避免被 GC 回收导致“安排了但没执行”
            // - 日志在 4 条真正发完后打印，sent 才是可信值
            // - 用 mouseBurstLock 防止上一批未发完就被下一批覆盖
            mouseTimer = new Timer(delegate
            {
                if (stop || ch == null || !ch.Ready) return;
                lock (mouseBurstLock)
                {
                    if (mouseBurstThread != null && mouseBurstThread.IsAlive) return;
                    int batchNo = Interlocked.Increment(ref step[0]);
                    int mode = mouseMode;
                    mouseBurstThread = new Thread((ThreadStart)delegate
                    {
                        int localSent = 0;
                        try
                        {
                            for (int i = 0; i < 4; i++)
                            {
                                if (stop || ch == null || !ch.Ready) break;
                                int idx = (batchNo - 1 + i) % 4;
                                int x = 1180 + ring[idx, 0], y = 680 + ring[idx, 1];
                                int mt = mode == 2 ? 112 : 111;
                                byte[] payload = Cat(U32(x), U32(y), U16(0), U8(0));
                                if (ch.SendMsg(mt, payload))
                                {
                                    Interlocked.Increment(ref sent);
                                    localSent++;
                                }
                                if (i < 3) Thread.Sleep(250);
                            }
                        }
                        catch (Exception ex)
                        {
                            if (verbose) L("fake mouse error: " + Trunc(ex.Message, 120));
                        }
                        int total = Interlocked.CompareExchange(ref sent, 0, 0);
                        int totalAck = Interlocked.CompareExchange(ref acked, 0, 0);
                        if (verbose) L("fake mouse batch #" + batchNo + " sent=" + localSent + " total=" + total + " ack=" + totalAck);
                        else if (total % 40 == 0) L("fake mouse sent=" + total + " ack=" + totalAck);
                    });
                    mouseBurstThread.IsBackground = true;
                    mouseBurstThread.Name = "fake-mouse-burst";
                    mouseBurstThread.Start();
                }
            }, null, MOVE_SEC * 1000, MOVE_SEC * 1000);
        }

        private void CloseAll()
        {
            ClickChannel a, b, c;
            lock (chLock) { a = main; b = display; c = inputs; }
            if (a != null) a.Close(); if (b != null) b.Close(); if (c != null) c.Close();
        }

        private static byte[] LoginInfo(long desktopId, string token, string deviceType, string deviceCode, string account)
        {
            string[] parts = new string[] { token, deviceType, deviceCode, account };
            List<byte[]> segs = new List<byte[]>();
            segs.Add(U32(desktopId));
            int off = 36;
            foreach (string p in parts) { segs.Add(U32(p.Length + 1)); segs.Add(U32(off)); off += p.Length + 1; }
            List<byte[]> body = new List<byte[]>();
            foreach (string p in parts) body.Add(Cat(Encoding.UTF8.GetBytes(p), new byte[] { 0x00 }));
            segs.AddRange(body);
            return Cat(segs.ToArray());
        }

        private static string ParseFragToken(string url)
        {
            try
            {
                int h = url.IndexOf('#'); if (h < 0) return "";
                string frag = url.Substring(h + 1);
                int q = frag.IndexOf('?'); if (q < 0) return "";
                string qs = frag.Substring(q + 1);
                foreach (string pair in qs.Split('&'))
                {
                    int eq = pair.IndexOf('=');
                    if (eq > 0 && Uri.UnescapeDataString(pair.Substring(0, eq)) == "token")
                        return Uri.UnescapeDataString(pair.Substring(eq + 1));
                }
            }
            catch (Exception) { }
            return "";
        }

        private static long ParseLong(string s)
        {
            long v; return long.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out v) ? v : 0;
        }
        private static string Sanitize(string s)
        {
            StringBuilder sb = new StringBuilder();
            foreach (char c in s) sb.Append(char.IsLetterOrDigit(c) ? c : '_');
            return sb.ToString();
        }
        private static string SimpleDump(object o)
        {
            Dictionary<string, object> d = o as Dictionary<string, object>;
            if (d == null) return o == null ? "" : o.ToString();
            StringBuilder sb = new StringBuilder("{"); bool first = true;
            foreach (KeyValuePair<string, object> kv in d) { if (!first) sb.Append(","); first = false; sb.Append(kv.Key).Append("=").Append(kv.Value); }
            sb.Append("}"); return sb.ToString();
        }
    }

    // ========================================================================
    // 入口
    // ========================================================================

    private static string ExeDir()
    {
        return AppDomain.CurrentDomain.BaseDirectory;
    }

    private static List<KeyValuePair<string, string>> LoadTokens(string dir)
    {
        List<KeyValuePair<string, string>> r = new List<KeyValuePair<string, string>>();
        string[] files = Directory.GetFiles(dir, "keepalive_token_*.txt");
        foreach (string f in files)
        {
            try
            {
                string txt = File.ReadAllText(f, Encoding.UTF8).Trim().TrimStart('\uFEFF');
                if (string.IsNullOrEmpty(txt)) continue;
                string nm = Path.GetFileNameWithoutExtension(f).Replace("keepalive_token_", "");
                r.Add(new KeyValuePair<string, string>(nm, txt));
            }
            catch (Exception ex) { Log("load token " + Path.GetFileName(f) + " failed: " + ex.Message); }
        }
        return r;
    }

    // ========================================================================
    // 统一版 API（由 UnifiedMain 调用，不再是独立进程入口）
    //   StartClick  非阻塞：启动后台监控线程
    //   StopClick / SetClickEnabled / ReconnectAll / GetStatus  供托盘菜单调用
    // 监控线程每 15 秒扫描 keepalive_token_*.txt：
    //   新账号 → 起 Worker；token 变化（重新登录）→ 重启 Worker；文件删除 → 停 Worker
    // 这样首次运行没有 token 也没关系：用户手动登录后会自动被发现并起三通道。
    // ========================================================================
    private static readonly Dictionary<string, Worker> activeWorkers = new Dictionary<string, Worker>();
    private static readonly Dictionary<string, string> knownTokens = new Dictionary<string, string>();
    private static readonly object clickLock = new object();
    private static volatile bool clickStop = false;
    private static volatile bool clickEnabled = true;
    private static Thread monitorThread;
    private static string clickDir = "";
    private static string clickDataDir = "";
    private static int memLogCounter = 0;   // 每 20 轮（~5 分钟）输出一次内存

    public static void StartClick(string[] args)
    {
        clickDir = ExeDir();
        logFile = Path.Combine(clickDir, "click-keepalive.log");
        verbose = true;   // 统一版无控制台，详细统计一律写 click-keepalive.log
        noProxy = Array.IndexOf(args, "-useproxy") < 0;   // 默认直连 WS 网关
        if (Array.IndexOf(args, "-noproxy") >= 0) noProxy = true;

        // 强制 TLS 1.2（.NET4 默认可能只到 TLS1.0，与云网关握手失败）
        try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; }
        catch (Exception) { try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; } catch (Exception) { } }
        // 提高连接池上限，避免多 Worker 同时请求时排队堆积
        try { ServicePointManager.DefaultConnectionLimit = 10; } catch (Exception) { }

        clickDataDir = Path.Combine(clickDir, "click-data");
        clickStop = false;
        clickEnabled = true;

        monitorThread = new Thread((ThreadStart)delegate { MonitorLoop(); });
        monitorThread.IsBackground = true;
        monitorThread.Name = "click-token-monitor";
        monitorThread.Start();
        Log("=== ClickKeepAlive v" + VERSION + " unified-tray starting, dir=" + clickDir + " ===");
        Log("token monitor every 15s; noProxy=" + noProxy + " (WS+own HTTP direct, tray HTTP untouched)");
    }

    public static void StopClick()
    {
        clickStop = true;
        clickEnabled = false;
        ClearWorkers("Click stopped");
    }

    public static bool IsClickEnabled { get { return clickEnabled; } }

    public static void SetClickEnabled(bool on)
    {
        clickEnabled = on;
        if (!on) ClearWorkers("Click disabled from tray");
        else Log("Click enabled from tray, monitor will pick up tokens shortly");
    }

    public static void ReconnectAll()
    {
        ClearWorkers("Click reconnect requested, monitor will restart workers");
    }

    public static string GetStatus()
    {
        int total = 0, ready = 0;
        lock (clickLock)
        {
            total = activeWorkers.Count;
            foreach (Worker w in activeWorkers.Values) if (w.IsReady) ready++;
        }
        return "Click 三通道：" + (clickEnabled ? "已启用" : "已停用")
             + "\r\n账号 " + total + " 个，三通道就绪 " + ready + " 个"
             + "\r\n日志：click-keepalive.log"
             + "\r\n登录/积分/本地保活日志：heartbeat.log";
    }

    private static void ClearWorkers(string reason)
    {
        lock (clickLock)
        {
            foreach (Worker w in activeWorkers.Values) { try { w.Stop(); } catch (Exception) { } }
            activeWorkers.Clear();
            knownTokens.Clear();
        }
        Log(reason);
        // 释放所有 Worker 关联的 WebSocket/Timer/线程后，主动回收内存
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static void MonitorLoop()
    {
        while (!clickStop)
        {
            try { if (clickEnabled) SyncWorkers(); }
            catch (Exception ex) { Log("token monitor error: " + Trunc(ex.Message, 160)); }
            // 每 ~5 分钟输出一次进程内存占用，便于观察是否有内存泄漏
            if (++memLogCounter >= 20)
            {
                memLogCounter = 0;
                try
                {
                    Process p = Process.GetCurrentProcess();
                    long ws = p.WorkingSet64;
                    long pm = p.PeakWorkingSet64;
                    Log("mem: WS=" + (ws / 1024 / 1024) + "MB peak=" + (pm / 1024 / 1024) + "MB workers=" + activeWorkers.Count);
                }
                catch (Exception) { }
            }
            for (int i = 0; i < 15 && !clickStop; i++) Thread.Sleep(1000);
        }
    }

    private static void SyncWorkers()
    {
        List<KeyValuePair<string, string>> toks = LoadTokens(clickDir);
        Dictionary<string, string> seen = new Dictionary<string, string>();
        foreach (KeyValuePair<string, string> kv in toks) seen[kv.Key] = kv.Value;

        lock (clickLock)
        {
            // token 文件被删除 → 停掉对应 Worker
            List<string> gone = new List<string>();
            foreach (string nm in activeWorkers.Keys) if (!seen.ContainsKey(nm)) gone.Add(nm);
            foreach (string nm in gone)
            {
                try { activeWorkers[nm].Stop(); } catch (Exception) { }
                activeWorkers.Remove(nm);
                knownTokens.Remove(nm);
                Log("token removed, worker stopped for " + nm);
            }

            // 新账号 / token 变化（重新登录换票）
            foreach (KeyValuePair<string, string> kv in seen)
            {
                string prev;
                bool has = knownTokens.TryGetValue(kv.Key, out prev);
                if (has && prev == kv.Value) continue;

                if (has)
                {
                    try { activeWorkers[kv.Key].Stop(); } catch (Exception) { }
                    activeWorkers.Remove(kv.Key);
                    Log("token changed, restarting worker for " + kv.Key);
                }

                Worker w = new Worker(kv.Key, kv.Value, clickDataDir);
                activeWorkers[kv.Key] = w;
                knownTokens[kv.Key] = kv.Value;
                w.Start();
                Log("worker started for " + kv.Key + " (unified tray)");
            }
        }
    }
}
