using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace GitHubProxyWatchdog
{
    class Program
    {
        static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        static readonly string ManagerExe = Path.Combine(BaseDir, "GitHubProxy.exe");
        static readonly string LogFile = Path.Combine(BaseDir, @"logs\watchdog.log");
        const int HttpPort = 18086;

        static void Log(string msg)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogFile));
                if (File.Exists(LogFile) && new FileInfo(LogFile).Length > 3 * 1024 * 1024)
                {
                    try { File.Move(LogFile, LogFile + ".old"); } catch { }
                }
                File.AppendAllText(LogFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + msg + "\r\n");
            }
            catch { }
        }

        // Returns: 0 = proxy answered 200 (healthy), 1 = refused (not running), 2 = accepted but no/invalid response (zombie)
        static int CheckProxy(int timeoutMs)
        {
            TcpClient c = new TcpClient();
            try
            {
                IAsyncResult ar = c.BeginConnect("127.0.0.1", HttpPort, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(1500))
                {
                    return 2;
                }
                c.EndConnect(ar);
            }
            catch
            {
                try { c.Close(); } catch { }
                return 1;
            }
            try
            {
                c.NoDelay = true;
                NetworkStream ns = c.GetStream();
                ns.ReadTimeout = timeoutMs;
                ns.WriteTimeout = timeoutMs;
                byte[] req = Encoding.ASCII.GetBytes("GET http://www.baidu.com/ HTTP/1.1\r\nHost: www.baidu.com\r\nConnection: close\r\n\r\n");
                ns.Write(req, 0, req.Length);
                byte[] buf = new byte[64];
                int got = 0;
                DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                while (got < 12 && DateTime.UtcNow < deadline)
                {
                    int r = ns.Read(buf, got, buf.Length - got);
                    if (r <= 0) break;
                    got += r;
                }
                string s = Encoding.ASCII.GetString(buf, 0, got);
                if (s.StartsWith("HTTP/1.1 200") || s.StartsWith("HTTP/1.0 200")) return 0;
                return 2;
            }
            catch
            {
                return 2;
            }
            finally
            {
                try { c.Close(); } catch { }
            }
        }

        static string RunNetstat()
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("netstat.exe", "-ano -p tcp");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                using (Process p = Process.Start(psi))
                {
                    string outp = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(5000);
                    return outp;
                }
            }
            catch { return ""; }
        }

        static int FindListenerPid()
        {
            string outp = RunNetstat();
            foreach (string raw in outp.Split('\n'))
            {
                string line = raw.Trim();
                if (!line.StartsWith("TCP")) continue;
                if (!line.Contains("127.0.0.1:" + HttpPort) && !line.Contains("0.0.0.0:" + HttpPort)) continue;
                if (!line.Contains("LISTENING")) continue;
                string[] parts = line.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 5)
                {
                    int pid;
                    if (int.TryParse(parts[parts.Length - 1], out pid) && pid > 0 && pid != Process.GetCurrentProcess().Id) return pid;
                }
            }
            return 0;
        }

        static void KillPid(int pid)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("taskkill.exe", "/F /T /PID " + pid);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                using (Process p = Process.Start(psi)) { p.WaitForExit(5000); }
            }
            catch { }
        }

        static void KillStrayWarp()
        {
            try
            {
                foreach (Process p in Process.GetProcessesByName("warp-plus"))
                {
                    try { p.Kill(); } catch { }
                }
            }
            catch { }
        }

        static void StartManager()
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(ManagerExe);
                psi.WorkingDirectory = BaseDir;
                psi.UseShellExecute = false;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                psi.CreateNoWindow = true;
                Process p = Process.Start(psi);
                Log("Started manager pid=" + (p != null ? p.Id.ToString() : "?"));
            }
            catch (Exception ex) { Log("StartManager error: " + ex.Message); }
        }

        static void Main(string[] args)
        {
            bool createdNew;
            using (Mutex mutex = new Mutex(true, "Local\\GitHubProxyWatchdog", out createdNew))
            {
                if (!createdNew) return;
                int state = CheckProxy(6000);
                if (state == 0) return; // healthy, stay quiet

                if (state == 1)
                {
                    Log("Proxy not listening on 127.0.0.1:" + HttpPort + " -> starting manager");
                    KillStrayWarp();
                    StartManager();
                }
                else
                {
                    int pid = FindListenerPid();
                    Log("Proxy accepted connection but did not answer (zombie). Listener pid=" + pid + " -> killing and restarting");
                    if (pid > 0) KillPid(pid);
                    try
                    {
                        foreach (Process p in Process.GetProcessesByName("GitHubProxy"))
                        {
                            if (p.Id != Process.GetCurrentProcess().Id) { try { p.Kill(); } catch { } }
                        }
                    }
                    catch { }
                    KillStrayWarp();
                    Thread.Sleep(1000);
                    StartManager();
                }

                // Wait briefly and report outcome
                for (int i = 0; i < 30; i++)
                {
                    Thread.Sleep(1000);
                    int s2 = CheckProxy(4000);
                    if (s2 == 0) { Log("Proxy is healthy again"); return; }
                }
                Log("Proxy still not healthy after restart attempt (last state=" + CheckProxy(4000) + ")");
            }
        }
    }
}
