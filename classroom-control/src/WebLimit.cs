using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using System.Runtime.InteropServices;

namespace ClassLock
{
    // =====================================================================
    //  网页白名单限制
    //  原理：本机起一个 HTTP 代理（127.0.0.1:19528），系统代理指向它；
    //        白名单域名正常转发，其它域名直接返回 403 拦截页。
    //  说明：只能限制走系统代理的浏览器（Chrome/Edge 等），
    //        绕开代理（直接填 IP、改代理设置、用 DoH）无法完全防住。
    // =====================================================================
    class WebLimit
    {
        TcpListener listener;
        Thread acceptThread;
        volatile bool running;
        List<string> whitelist = new List<string>();

        public bool Running { get { return running; } }

        public int Count
        {
            get { lock (whitelist) return whitelist.Count; }
        }

        public void SetWhitelist(List<string> hosts)
        {
            List<string> l = new List<string>();
            if (hosts != null)
            {
                foreach (string h in hosts)
                    if (!string.IsNullOrEmpty(h) && !l.Contains(h)) l.Add(h);
            }
            lock (whitelist) whitelist = l;
        }

        public void Start()
        {
            if (running) return;
            running = true;
            try
            {
                listener = new TcpListener(IPAddress.Loopback, Cfg.ProxyPort);
                listener.Start();
            }
            catch (Exception ex) { Cfg.LogError(ex); }

            acceptThread = new Thread(AcceptLoop);
            acceptThread.IsBackground = true;
            acceptThread.Start();
        }

        public void Stop()
        {
            running = false;
            try { if (listener != null) listener.Stop(); } catch { }
        }

        void AcceptLoop()
        {
            while (running)
            {
                TcpClient c = null;
                try { c = listener.AcceptTcpClient(); }
                catch (Exception ex)
                {
                    if (!running) return;
                    Cfg.LogText("代理 Accept 异常（已忽略）: " + ex.Message);
                    Thread.Sleep(200);
                    continue;
                }
                try { ThreadPool.QueueUserWorkItem(HandleClient, c); }
                catch { try { c.Close(); } catch { } }
            }
        }

        bool Allowed(string host)
        {
            List<string> l;
            lock (whitelist) l = whitelist;
            return Cfg.MatchHost(host, l);
        }

        void HandleClient(object o)
        {
            TcpClient c = (TcpClient)o;
            try
            {
                c.NoDelay = true;
                using (NetworkStream ns = c.GetStream())
                {
                    ns.ReadTimeout = 20000;
                    ns.WriteTimeout = 20000;

                    byte[] headBytes = ReadHead(ns);
                    if (headBytes == null || headBytes.Length == 0) return;

                    Encoding latin = Encoding.GetEncoding(28591);   // 逐字节保真
                    string head = latin.GetString(headBytes);
                    string firstLine = head;
                    int nl = firstLine.IndexOf("\r\n");
                    if (nl > 0) firstLine = firstLine.Substring(0, nl);

                    string[] fp = firstLine.Split(' ');
                    if (fp.Length < 3) return;
                    string method = fp[0].ToUpperInvariant();
                    string target = fp[1];

                    string host;
                    int port;
                    if (method == "CONNECT") ParseHostPort(target, 443, out host, out port);
                    else ParseHostPort(target, 80, out host, out port);

                    if (string.IsNullOrEmpty(host)) return;

                    if (!Allowed(host))
                    {
                        WriteBlockPage(ns, host);
                        return;
                    }

                    TcpClient upstream = new TcpClient();
                    try
                    {
                        upstream.NoDelay = true;
                        IAsyncResult ar = upstream.BeginConnect(host, port, null, null);
                        if (!ar.AsyncWaitHandle.WaitOne(8000, false))
                            throw new TimeoutException("连接目标网站超时");
                        upstream.EndConnect(ar);

                        NetworkStream us = upstream.GetStream();
                        us.ReadTimeout = 30000;
                        us.WriteTimeout = 30000;

                        if (method == "CONNECT")
                        {
                            byte[] ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
                            ns.Write(ok, 0, ok.Length);
                            ns.Flush();
                        }
                        else
                        {
                            us.Write(headBytes, 0, headBytes.Length);
                            us.Flush();
                            // 请求体（如有）继续往上游送
                            Thread t = new Thread(delegate () { Pipe(ns, us); });
                            t.IsBackground = true;
                            t.Start();
                        }

                        Pipe(us, ns);
                    }
                    finally { try { upstream.Close(); } catch { } }
                }
            }
            catch (Exception ex) { Cfg.LogText("代理转发异常: " + ex.Message); }
            finally { try { c.Close(); } catch { } }
        }

        /// <summary>读到空行为止（HTTP 请求头结束）</summary>
        static byte[] ReadHead(NetworkStream ns)
        {
            MemoryStream ms = new MemoryStream();
            byte[] one = new byte[1];
            int tail = 0;
            while (ms.Length < 16384)
            {
                int n;
                try { n = ns.Read(one, 0, 1); }
                catch { break; }
                if (n <= 0) break;
                ms.WriteByte(one[0]);
                if (one[0] == (byte)'\n')
                {
                    tail++;
                    if (tail >= 2) break;
                }
                else if (one[0] != (byte)'\r') tail = 0;
            }
            return ms.ToArray();
        }

        static void ParseHostPort(string target, int defaultPort, out string host, out int port)
        {
            host = "";
            port = defaultPort;
            if (string.IsNullOrEmpty(target)) return;

            string s = target.Trim();
            if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) s = s.Substring(7);
            else if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) s = s.Substring(8);

            int slash = s.IndexOf('/');
            if (slash >= 0) s = s.Substring(0, slash);

            int colon = s.LastIndexOf(':');
            if (colon > 0)
            {
                int p;
                if (int.TryParse(s.Substring(colon + 1), out p)) port = p;
                s = s.Substring(0, colon);
            }
            host = s.Trim().ToLowerInvariant();
        }

        static void Pipe(Stream from, Stream to)
        {
            byte[] buf = new byte[8192];
            try
            {
                while (true)
                {
                    int n = from.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    to.Write(buf, 0, n);
                    to.Flush();
                }
            }
            catch { }
        }

        static void WriteBlockPage(NetworkStream ns, string host)
        {
            string html =
                "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>访问受限</title></head>" +
                "<body style=\"margin:0;background:#111;color:#eee;font-family:'Microsoft YaHei',sans-serif;" +
                "display:flex;align-items:center;justify-content:center;height:100vh\">" +
                "<div style=\"text-align:center\">" +
                "<div style=\"font-size:22px;font-weight:bold;margin-bottom:18px\">该网站不在允许访问的名单内</div>" +
                "<div style=\"font-size:15px;color:#999;line-height:1.9\">" +
                "如需访问，请联系老师。<br>被拦截的网址：" + EscapeHtml(host) +
                "</div></div></body></html>";
            byte[] body = Encoding.UTF8.GetBytes(html);
            string header = "HTTP/1.1 403 Forbidden\r\n" +
                            "Content-Type: text/html; charset=utf-8\r\n" +
                            "Content-Length: " + body.Length + "\r\n" +
                            "Connection: close\r\n\r\n";
            byte[] hb = Encoding.ASCII.GetBytes(header);
            try
            {
                ns.Write(hb, 0, hb.Length);
                ns.Write(body, 0, body.Length);
                ns.Flush();
            }
            catch { }
        }

        static string EscapeHtml(string s)
        {
            if (s == null) return "";
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        }
    }

    // =====================================================================
    //  系统代理开关（HKCU\...\Internet Settings，只影响当前登录用户）
    //  开启时备份原有设置，关闭时原样还原，避免把学校原本的代理弄丢
    // =====================================================================
    static class SysProxy
    {
        const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
        const int INTERNET_OPTION_REFRESH = 37;
        const int INTERNET_OPTION_SETTINGS_CHANGED = 39;

        [DllImport("wininet.dll", SetLastError = true)]
        static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

        static string BackupPath { get { return Path.Combine(Cfg.StateDir, "proxy.orig"); } }

        public static void Enable(int port)
        {
            try
            {
                Cfg.EnsureDir(Cfg.StateDir);
                using (RegistryKey rk = Registry.CurrentUser.OpenSubKey(KeyPath, true))
                {
                    if (rk == null) return;
                    if (!File.Exists(BackupPath))
                    {
                        object en = rk.GetValue("ProxyEnable", 0);
                        object sv = rk.GetValue("ProxyServer", "");
                        object ov = rk.GetValue("ProxyOverride", "");
                        File.WriteAllText(BackupPath, en + "|" + sv + "|" + ov);
                    }
                    rk.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
                    rk.SetValue("ProxyServer", "127.0.0.1:" + port, RegistryValueKind.String);
                    rk.SetValue("ProxyOverride", "", RegistryValueKind.String);
                }
                Refresh();
            }
            catch (Exception ex) { Cfg.LogError(ex); }
        }

        public static void Disable()
        {
            try
            {
                using (RegistryKey rk = Registry.CurrentUser.OpenSubKey(KeyPath, true))
                {
                    if (rk != null)
                    {
                        int en = 0;
                        string sv = "", ov = "";
                        try
                        {
                            if (File.Exists(BackupPath))
                            {
                                string[] p = File.ReadAllText(BackupPath).Split('|');
                                if (p.Length >= 1) int.TryParse(p[0].Trim(), out en);
                                if (p.Length >= 2) sv = p[1];
                                if (p.Length >= 3) ov = p[2];
                            }
                        }
                        catch { }
                        rk.SetValue("ProxyEnable", en, RegistryValueKind.DWord);
                        rk.SetValue("ProxyServer", sv, RegistryValueKind.String);
                        rk.SetValue("ProxyOverride", ov, RegistryValueKind.String);
                    }
                }
                try { if (File.Exists(BackupPath)) File.Delete(BackupPath); } catch { }
                Refresh();
            }
            catch (Exception ex) { Cfg.LogError(ex); }
        }

        static void Refresh()
        {
            try { InternetSetOption(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0); } catch { }
            try { InternetSetOption(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0); } catch { }
        }
    }
}
