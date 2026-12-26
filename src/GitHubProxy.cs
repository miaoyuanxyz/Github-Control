using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.IO.Compression;
using Microsoft.Win32;

namespace GitHubProxy
{
    class Program
    {
        static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        static readonly string LogFile = Path.Combine(BaseDir, @"logs\manager.log");
        static readonly string WarpExe = Path.Combine(BaseDir, "warp-plus.exe");
        const string TestUrl = "http://www.msftconnecttest.com/connecttest.txt";
        const int SocksPort = 8086;
        const int HttpPort = 18086;
        static readonly string[] Endpoints = new string[] {
            "162.159.192.1:2408",
            "162.159.192.2:2408",
            "162.159.192.3:2408",
            "162.159.195.1:2408",
            "188.114.96.1:2408",
            "162.159.192.1:4500"
        };
        static int endpointIndex = 0;
        static Process warp;
        static readonly object logLock = new object();
        static volatile bool stopping = false;
        static TcpListener httpListener;
        static int consecutiveFail = 0;
        static DateTime lastHealth = DateTime.MinValue;
        static bool lastHealthy = true;
        static DateTime lastProxyAssert = DateTime.MinValue;

        [DllImport("wininet.dll", SetLastError = true)]
        static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

        static void Log(string msg)
        {
            lock (logLock)
            {
                try { File.AppendAllText(LogFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + msg + "\r\n"); } catch { }
            }
        }

        static void NotifyWinInet()
        {
            try { InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0); } catch { }
            try { InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0); } catch { }
        }

        static RegistryKey OpenInetKey(bool writable)
        {
            return Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings", writable);
        }

        static string GetVal(RegistryKey k, string name)
        {
            object v = k.GetValue(name);
            return v == null ? "" : v.ToString();
        }

        static readonly string[] WarpUrls = new string[] {
            "https://github.com/bepass-org/warp-plus/releases/latest/download/warp-plus_windows-amd64.zip"
        };

        // Download the official warp-plus Windows release into BaseDir if it is missing.
        static void EnsureWarp()
        {
            if (File.Exists(WarpExe)) return;
            Log("warp-plus.exe not found, downloading the official release...");
            string tmp = Path.Combine(BaseDir, "warp-plus-download.zip");
            foreach (string url in WarpUrls)
            {
                try
                {
                    ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls;
                    HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                    req.UserAgent = "GitHubProxy";
                    req.Timeout = 60000;
                    req.ReadWriteTimeout = 60000;
                    req.AllowAutoRedirect = true;
                    using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                    using (Stream input = resp.GetResponseStream())
                    using (FileStream output = File.Create(tmp))
                    {
                        byte[] buf = new byte[65536];
                        int n;
                        while ((n = input.Read(buf, 0, buf.Length)) > 0) output.Write(buf, 0, n);
                    }
                    Log("Downloaded " + url + " (" + new FileInfo(tmp).Length + " bytes)");
                    string staging = Path.Combine(BaseDir, "warp-plus-staging");
                    if (Directory.Exists(staging)) Directory.Delete(staging, true);
                    System.IO.Compression.ZipFile.ExtractToDirectory(tmp, staging);
                    string found = null;
                    foreach (string f in Directory.GetFiles(staging, "warp-plus*.exe", SearchOption.AllDirectories))
                    {
                        found = f;
                        break;
                    }
                    if (found == null) throw new IOException("warp-plus.exe not found in archive");
                    if (File.Exists(WarpExe)) File.Delete(WarpExe);
                    File.Move(found, WarpExe);
                    Log("Installed warp-plus.exe to " + WarpExe);
                    try { Directory.Delete(staging, true); } catch { }
                    try { File.Delete(tmp); } catch { }
                    return;
                }
                catch (Exception ex)
                {
                    Log("warp-plus download failed from " + url + " : " + ex.Message);
                }
            }
        }

        static void EnableProxy()
        {
            try
            {
                string backup = Path.Combine(BaseDir, "proxy-backup.txt");
                if (!File.Exists(backup))
                {
                    using (RegistryKey k = OpenInetKey(false))
                    {
                        string[] lines = new string[] {
                            "ProxyEnable=" + GetVal(k, "ProxyEnable"),
                            "ProxyServer=" + GetVal(k, "ProxyServer"),
                            "ProxyOverride=" + GetVal(k, "ProxyOverride"),
                            "AutoConfigURL=" + GetVal(k, "AutoConfigURL")
                        };
                        File.WriteAllLines(backup, lines, Encoding.UTF8);
                    }
                }
                using (RegistryKey k = OpenInetKey(true))
                {
                    k.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
                    k.SetValue("ProxyServer", "127.0.0.1:" + HttpPort, RegistryValueKind.String);
                    k.SetValue("ProxyOverride", "<local>", RegistryValueKind.String);
                    if (GetVal(k, "AutoConfigURL") != "")
                    {
                        try { k.DeleteValue("AutoConfigURL", false); } catch { }
                    }
                }
                NotifyWinInet();
            }
            catch (Exception ex) { Log("EnableProxy error: " + ex.Message); }
        }

        static void DisableProxy()
        {
            try
            {
                string backup = Path.Combine(BaseDir, "proxy-backup.txt");
                string[] orig = null;
                if (File.Exists(backup)) orig = File.ReadAllLines(backup, Encoding.UTF8);
                using (RegistryKey k = OpenInetKey(true))
                {
                    string enable = "0", server = "", over = "", auto = "";
                    if (orig != null)
                    {
                        foreach (string l in orig)
                        {
                            int i = l.IndexOf('=');
                            if (i < 0) continue;
                            string key = l.Substring(0, i), val = l.Substring(i + 1);
                            if (key == "ProxyEnable") enable = val;
                            else if (key == "ProxyServer") server = val;
                            else if (key == "ProxyOverride") over = val;
                            else if (key == "AutoConfigURL") auto = val;
                        }
                    }
                    int en = 0; int.TryParse(enable, out en);
                    k.SetValue("ProxyEnable", en, RegistryValueKind.DWord);
                    SetOrDelete(k, "ProxyServer", server);
                    SetOrDelete(k, "ProxyOverride", over);
                    SetOrDelete(k, "AutoConfigURL", auto);
                }
                NotifyWinInet();
                Log("System proxy restored to original settings");
            }
            catch (Exception ex) { Log("DisableProxy error: " + ex.Message); }
        }

        static void SetOrDelete(RegistryKey k, string name, string val)
        {
            if (string.IsNullOrEmpty(val)) { try { k.DeleteValue(name, false); } catch { } }
            else k.SetValue(name, val, RegistryValueKind.String);
        }

        static bool PortOpen(int port)
        {
            try
            {
                using (TcpClient c = new TcpClient())
                {
                    IAsyncResult ar = c.BeginConnect("127.0.0.1", port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(800)) return false;
                    c.EndConnect(ar);
                    return true;
                }
            }
            catch { return false; }
        }

        static void KillWarp()
        {
            try
            {
                if (warp != null)
                {
                    try { if (!warp.HasExited) warp.Kill(); } catch { }
                    try { warp.WaitForExit(3000); } catch { }
                    warp = null;
                }
            }
            catch { }
            try
            {
                foreach (Process p in Process.GetProcessesByName("warp-plus"))
                {
                    try { p.Kill(); } catch { }
                }
            }
            catch { }
        }

        static bool TryStartWarp(int idx)
        {
            string ep = Endpoints[idx];
            KillWarp();
            Thread.Sleep(800);
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = WarpExe;
                psi.Arguments = "-b 127.0.0.1:" + SocksPort + " -4 -e " + ep + " --test-url " + TestUrl + " --cache-dir " + Path.Combine(BaseDir, "cache");
                psi.WorkingDirectory = BaseDir;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                Process p = new Process();
                p.StartInfo = psi;
                p.EnableRaisingEvents = true;
                p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data != null && !e.Data.Contains("msg=EOF") && (e.Data.Contains("ERROR") || e.Data.Contains("serving proxy") || e.Data.Contains("connection test") || e.Data.Contains("handshake complete"))) Log("[warp] " + e.Data);
                };
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data != null) Log("[warp-err] " + e.Data);
                };
                p.Exited += delegate(object s, EventArgs e) { Log("warp-plus exited"); };
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                warp = p;
                Log("Started warp-plus endpoint " + ep + " pid=" + p.Id);
                DateTime deadline = DateTime.UtcNow.AddSeconds(22);
                while (DateTime.UtcNow < deadline)
                {
                    if (p.HasExited) { Log("warp-plus exited early code=" + p.ExitCode); break; }
                    if (PortOpen(SocksPort)) { Log("warp-plus SOCKS5 listening on 127.0.0.1:" + SocksPort); return true; }
                    Thread.Sleep(500);
                }
                Log("warp-plus failed to open SOCKS port with endpoint " + ep);
                try { if (!p.HasExited) p.Kill(); } catch { }
            }
            catch (Exception ex) { Log("TryStartWarp error: " + ex.Message); }
            return false;
        }

        static void StartWarpLoop()
        {
            int tries = 0;
            while (!stopping)
            {
                if (TryStartWarp(endpointIndex)) { consecutiveFail = 0; lastHealthy = true; return; }
                endpointIndex = (endpointIndex + 1) % Endpoints.Length;
                tries++;
                Thread.Sleep(1000);
            }
        }

        static void RestartWarp()
        {
            KillWarp();
            endpointIndex = (endpointIndex + 1) % Endpoints.Length;
            StartWarpLoop();
            lastHealth = DateTime.MinValue;
        }

        // ---------- SOCKS5 client helpers ----------
        static NetworkStream SocksConnect(string host, int port, out TcpClient owner, int timeoutMs)
        {
            owner = null;
            TcpClient c = new TcpClient();
            try
            {
                IAsyncResult ar = c.BeginConnect("127.0.0.1", SocksPort, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) throw new TimeoutException("socks connect timeout");
                c.EndConnect(ar);
                c.NoDelay = true;
                NetworkStream ns = c.GetStream();
                ns.ReadTimeout = timeoutMs; ns.WriteTimeout = timeoutMs;
                byte[] greet = new byte[] { 5, 1, 0 };
                ns.Write(greet, 0, greet.Length);
                byte[] resp = ReadExact(ns, 2);
                if (resp[0] != 5 || resp[1] != 0) throw new IOException("socks auth failed");
                byte[] hb = Encoding.ASCII.GetBytes(host);
                if (hb.Length > 255) throw new IOException("host too long");
                MemoryStream ms = new MemoryStream();
                ms.WriteByte(5); ms.WriteByte(1); ms.WriteByte(0); ms.WriteByte(3); ms.WriteByte((byte)hb.Length);
                ms.Write(hb, 0, hb.Length);
                ms.WriteByte((byte)(port >> 8)); ms.WriteByte((byte)(port & 0xff));
                byte[] req = ms.ToArray();
                ns.Write(req, 0, req.Length);
                byte[] rep = ReadExact(ns, 4);
                if (rep[0] != 5 || rep[1] != 0) throw new IOException("socks connect failed rep=" + rep[1]);
                int atyp = rep[3];
                if (atyp == 1) ReadExact(ns, 4 + 2);
                else if (atyp == 4) ReadExact(ns, 16 + 2);
                else if (atyp == 3) { byte[] l = ReadExact(ns, 1); ReadExact(ns, l[0] + 2); }
                else throw new IOException("bad atyp");
                ns.ReadTimeout = Timeout.Infinite; ns.WriteTimeout = Timeout.Infinite;
                owner = c;
                return ns;
            }
            catch
            {
                try { c.Close(); } catch { }
                throw;
            }
        }

        static byte[] ReadExact(NetworkStream ns, int n)
        {
            byte[] buf = new byte[n];
            int got = 0;
            while (got < n)
            {
                int r = ns.Read(buf, got, n - got);
                if (r <= 0) throw new IOException("unexpected eof");
                got += r;
            }
            return buf;
        }

        static bool HealthCheck()
        {
            try
            {
                TcpClient owner;
                NetworkStream ns = SocksConnect("www.msftconnecttest.com", 80, out owner, 8000);
                try
                {
                    string req = "GET /connecttest.txt HTTP/1.1\r\nHost: www.msftconnecttest.com\r\nConnection: close\r\n\r\n";
                    byte[] rb = Encoding.ASCII.GetBytes(req);
                    ns.Write(rb, 0, rb.Length);
                    ns.ReadTimeout = 8000;
                    byte[] buf = new byte[256];
                    int r = ns.Read(buf, 0, buf.Length);
                    if (r <= 0) return false;
                    string s = Encoding.ASCII.GetString(buf, 0, r);
                    return s.StartsWith("HTTP/1.1 200") || s.StartsWith("HTTP/1.0 200");
                }
                finally { try { owner.Close(); } catch { } }
            }
            catch { return false; }
        }

        // ---------- HTTP proxy ----------
        static bool RouteViaWarp(string host)
        {
            host = host.ToLowerInvariant().TrimEnd('.');
            string[] suffixes = new string[] {
                "github.com", "githubusercontent.com", "githubassets.com", "github.io", "github.dev",
                "github.blog", "githubapp.com", "githubcopilot.com", "githubstatus.com", "ghcr.io", "git.io"
            };
            foreach (string s in suffixes)
            {
                if (host == s || host.EndsWith("." + s)) return true;
            }
            return false;
        }

        static TcpClient DirectConnect(string host, int port, int timeoutMs)
        {
            IPAddress[] addrs;
            IPAddress ip;
            if (IPAddress.TryParse(host, out ip)) addrs = new IPAddress[] { ip };
            else addrs = Dns.GetHostAddresses(host);
            Exception last = null;
            foreach (IPAddress a in addrs)
            {
                TcpClient c = new TcpClient(a.AddressFamily);
                try
                {
                    IAsyncResult ar = c.BeginConnect(a, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) throw new TimeoutException("connect timeout");
                    c.EndConnect(ar);
                    c.NoDelay = true;
                    return c;
                }
                catch (Exception ex) { last = ex; try { c.Close(); } catch { } }
            }
            throw (last != null ? last : new IOException("no address for " + host));
        }

        static void Pipe(Stream src, Stream dst, Socket dstSock)
        {
            byte[] buf = new byte[16384];
            try
            {
                while (true)
                {
                    int r = src.Read(buf, 0, buf.Length);
                    if (r <= 0) break;
                    dst.Write(buf, 0, r);
                    dst.Flush();
                }
            }
            catch { }
            finally
            {
                try { dstSock.Shutdown(SocketShutdown.Send); } catch { }
            }
        }

        static void Relay(TcpClient client, TcpClient upstream, byte[] leftover)
        {
            try
            {
                client.NoDelay = true; upstream.NoDelay = true;
                NetworkStream cs = client.GetStream();
                NetworkStream us = upstream.GetStream();
                if (leftover != null && leftover.Length > 0) { us.Write(leftover, 0, leftover.Length); us.Flush(); }
                Thread t = new Thread(delegate() { Pipe(us, cs, client.Client); });
                t.IsBackground = true;
                t.Start();
                Pipe(cs, us, upstream.Client);
                t.Join(120000);
            }
            catch { }
            finally
            {
                try { upstream.Close(); } catch { }
                try { client.Close(); } catch { }
            }
        }

        static void HandleClient(object state)
        {
            TcpClient client = (TcpClient)state;
            TcpClient upstream = null;
            try
            {
                client.ReceiveTimeout = 20000;
                client.SendTimeout = 20000;
                NetworkStream ns = client.GetStream();
                MemoryStream hdr = new MemoryStream();
                int matched = 0;
                byte[] endSeq = new byte[] { 13, 10, 13, 10 };
                while (hdr.Length < 65536)
                {
                    int b = ns.ReadByte();
                    if (b < 0) break;
                    hdr.WriteByte((byte)b);
                    if (b == endSeq[matched]) matched++; else matched = (b == endSeq[0] ? 1 : 0);
                    if (matched == 4) break;
                }
                byte[] all = hdr.ToArray();
                if (all.Length == 0) { client.Close(); return; }
                string head = Encoding.ASCII.GetString(all);
                string[] lines = head.Split(new string[] { "\r\n" }, StringSplitOptions.None);
                string[] parts = lines[0].Split(' ');
                if (parts.Length < 3) { SendError(client, "400 Bad Request"); return; }
                string method = parts[0].ToUpperInvariant();
                string target = parts[1];
                if (method == "CONNECT")
                {
                    string host; int port;
                    if (!SplitHostPort(target, 443, out host, out port)) { SendError(client, "400 Bad Request"); return; }
                    bool viaWarp = RouteViaWarp(host);
                    Log("CONNECT " + host + ":" + port + (viaWarp ? " via WARP" : " direct"));
                    upstream = ConnectUpstream(host, port, viaWarp);
                    byte[] ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\nProxy-Agent: GitHubProxy\r\n\r\n");
                    ns.Write(ok, 0, ok.Length);
                    client.ReceiveTimeout = Timeout.Infinite; client.SendTimeout = Timeout.Infinite;
                    upstream.ReceiveTimeout = Timeout.Infinite; upstream.SendTimeout = Timeout.Infinite;
                    Relay(client, upstream, null);
                    return;
                }
                else
                {
                    Uri uri;
                    if (!Uri.TryCreate(target, UriKind.Absolute, out uri) || uri.Scheme != "http") { SendError(client, "400 Bad Request"); return; }
                    string host = uri.Host; int port = uri.Port;
                    bool viaWarp = RouteViaWarp(host);
                    upstream = ConnectUpstream(host, port, viaWarp);
                    StringBuilder sb = new StringBuilder();
                    string path = uri.PathAndQuery;
                    sb.Append(method + " " + path + " HTTP/1.1\r\n");
                    for (int i = 1; i < lines.Length; i++)
                    {
                        if (lines[i].Length == 0) continue;
                        if (lines[i].ToLowerInvariant().StartsWith("proxy-connection:")) continue;
                        sb.Append(lines[i] + "\r\n");
                    }
                    sb.Append("\r\n");
                    byte[] reqBytes = Encoding.ASCII.GetBytes(sb.ToString());
                    NetworkStream us = upstream.GetStream();
                    us.Write(reqBytes, 0, reqBytes.Length);
                    us.Flush();
                    client.ReceiveTimeout = Timeout.Infinite; client.SendTimeout = Timeout.Infinite;
                    upstream.ReceiveTimeout = Timeout.Infinite; upstream.SendTimeout = Timeout.Infinite;
                    Relay(client, upstream, null);
                    return;
                }
            }
            catch (Exception ex)
            {
                try { Log("HandleClient error: " + ex.Message); } catch { }
                try { if (upstream != null) upstream.Close(); } catch { }
                try { SendError(client, "502 Bad Gateway"); } catch { }
                try { client.Close(); } catch { }
            }
        }

        static bool SplitHostPort(string s, int defaultPort, out string host, out int port)
        {
            host = null; port = defaultPort;
            if (string.IsNullOrEmpty(s)) return false;
            if (s.StartsWith("["))
            {
                int e = s.IndexOf(']');
                if (e < 0) return false;
                host = s.Substring(1, e - 1);
                if (s.Length > e + 1 && s[e + 1] == ':') { if (!int.TryParse(s.Substring(e + 2), out port)) return false; }
                return true;
            }
            int i = s.LastIndexOf(':');
            if (i > 0)
            {
                host = s.Substring(0, i);
                if (!int.TryParse(s.Substring(i + 1), out port)) return false;
                return true;
            }
            host = s;
            return true;
        }

        static TcpClient ConnectUpstream(string host, int port, bool viaWarp)
        {
            if (viaWarp)
            {
                Exception last = null;
                for (int attempt = 1; attempt <= 3; attempt++)
                {
                    try
                    {
                        TcpClient owner;
                        NetworkStream ns = SocksConnect(host, port, out owner, 20000);
                        return owner;
                    }
                    catch (Exception ex)
                    {
                        last = ex;
                        Log("WARP connect attempt " + attempt + "/3 failed for " + host + ":" + port + " : " + ex.Message);
                        Thread.Sleep(400);
                    }
                }
                throw (last != null ? last : new IOException("warp connect failed"));
            }
            return DirectConnect(host, port, 15000);
        }

        static void SendError(TcpClient client, string status)
        {
            try
            {
                NetworkStream ns = client.GetStream();
                byte[] b = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                ns.Write(b, 0, b.Length);
            }
            catch { }
        }

        static void StartHttpProxy()
        {
            httpListener = new TcpListener(IPAddress.Loopback, HttpPort);
            httpListener.Start(256);
            Thread t = new Thread(delegate()
            {
                while (!stopping)
                {
                    try
                    {
                        TcpClient c = httpListener.AcceptTcpClient();
                        ThreadPool.QueueUserWorkItem(HandleClient, c);
                    }
                    catch { if (stopping) break; Thread.Sleep(100); }
                }
            });
            t.IsBackground = true;
            t.Start();
            Log("Local HTTP proxy listening on 127.0.0.1:" + HttpPort);
        }

        static void Main(string[] args)
        {
            try { Directory.CreateDirectory(Path.Combine(BaseDir, "logs")); } catch { }
            if (args.Length > 0 && args[0] == "--restore")
            {
                DisableProxy();
                return;
            }
            bool createdNew;
            using (Mutex mutex = new Mutex(true, "Local\\GitHubProxyManager", out createdNew))
            {
                if (!createdNew) return;
                Log("=== GitHubProxy manager starting ===");
                try { Directory.CreateDirectory(BaseDir); } catch { }
                EnsureWarp();
                EnableProxy();
                StartHttpProxy();
                StartWarpLoop();
                Console.CancelKeyPress += delegate(object s, ConsoleCancelEventArgs e)
                {
                    e.Cancel = true;
                    stopping = true;
                };
                while (!stopping)
                {
                    Thread.Sleep(3000);
                    bool alive = warp != null && !warp.HasExited && PortOpen(SocksPort);
                    if (!alive)
                    {
                        Log("warp-plus not alive or SOCKS port closed -> restarting");
                        RestartWarp();
                        consecutiveFail = 0;
                        continue;
                    }
                    if ((DateTime.UtcNow - lastHealth).TotalSeconds >= 12)
                    {
                        lastHealth = DateTime.UtcNow;
                        bool ok = HealthCheck();
                        if (ok)
                        {
                            if (!lastHealthy) Log("WARP health OK again");
                            lastHealthy = true; consecutiveFail = 0;
                        }
                        else
                        {
                            consecutiveFail++;
                            lastHealthy = false;
                            Log("WARP health check failed (" + consecutiveFail + "/3)");
                            if (consecutiveFail >= 3)
                            {
                                Log("Restarting warp-plus due to health failures");
                                RestartWarp();
                                consecutiveFail = 0;
                            }
                        }
                    }
                    if ((DateTime.UtcNow - lastProxyAssert).TotalSeconds >= 60)
                    {
                        lastProxyAssert = DateTime.UtcNow;
                        try
                        {
                            using (RegistryKey k = OpenInetKey(false))
                            {
                                string en = GetVal(k, "ProxyEnable"), srv = GetVal(k, "ProxyServer");
                                if (en != "1" || srv != "127.0.0.1:" + HttpPort)
                                {
                                    Log("System proxy not set correctly (en=" + en + ", server=" + srv + ") -> re-applying");
                                    EnableProxy();
                                }
                            }
                        }
                        catch { }
                    }
                }
                stopping = true;
                try { DisableProxy(); } catch { }
                KillWarp();
            }
        }
    }
}
