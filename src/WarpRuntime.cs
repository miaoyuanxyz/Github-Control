using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GitHubProxy
{
    public sealed class WarpPin
    {
        public string Version;
        public string Url;
        public string ZipSha256;
        public string ExeSha256;

        public static WarpPin Load(string path)
        {
            if (!File.Exists(path)) throw new FileNotFoundException("warp-plus pin file not found", path);
            Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                values[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }
            WarpPin pin = new WarpPin();
            pin.Version = Required(values, "version");
            pin.Url = Required(values, "url");
            pin.ZipSha256 = NormalizeSha256(Required(values, "zip_sha256"), "zip_sha256");
            pin.ExeSha256 = NormalizeSha256(Required(values, "exe_sha256"), "exe_sha256");
            if (!pin.Url.StartsWith("https://github.com/bepass-org/warp-plus/releases/download/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("warp-plus url is not an official pinned GitHub release URL");
            if (!pin.Url.Contains("/v" + pin.Version + "/"))
                throw new InvalidDataException("warp-plus url does not match pinned version");
            return pin;
        }

        static string Required(Dictionary<string, string> values, string key)
        {
            string value;
            if (!values.TryGetValue(key, out value) || string.IsNullOrEmpty(value))
                throw new InvalidDataException("warp-plus pin is missing " + key);
            return value;
        }

        static string NormalizeSha256(string value, string name)
        {
            string s = value.Trim().ToLowerInvariant();
            if (s.Length != 64) throw new InvalidDataException(name + " must be a 64-character SHA-256 hex digest");
            foreach (char c in s)
            {
                bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
                if (!hex) throw new InvalidDataException(name + " contains non-hex characters");
            }
            return s;
        }
    }

    public static class WarpInstaller
    {
        public static string ComputeSha256(string path)
        {
            using (FileStream stream = File.OpenRead(path))
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(stream);
                StringBuilder sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        // Installs only the pinned official archive and only after both the archive hash
        // and the extracted executable hash match the values recorded in dependencies/warp-plus.txt.
        public static bool EnsureInstalled(string warpExe, string pinPath, out string error)
        {
            error = null;
            string zipPath = warpExe + ".download.zip.tmp";
            string exeTemp = warpExe + ".new.tmp";
            try
            {
                WarpPin pin = WarpPin.Load(pinPath);
                if (File.Exists(warpExe))
                {
                    string existing = ComputeSha256(warpExe);
                    if (string.Equals(existing, pin.ExeSha256, StringComparison.OrdinalIgnoreCase)) return true;
                    AppLog.Warn("event=warp_verify result=mismatch expected=" + pin.ExeSha256 + " actual=" + existing + " action=download_pinned");
                }

                AppLog.Info("event=warp_download result=start version=" + pin.Version + " url=" + pin.Url);
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(pin.Url);
                request.UserAgent = "GitHub-Control/1.1";
                request.Timeout = 60000;
                request.ReadWriteTimeout = 60000;
                request.AllowAutoRedirect = true;
                // Never let a stale PAC from an earlier run route this download back
                // through the local proxy before the WARP tunnel is available.
                request.Proxy = null;
                using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                using (Stream input = response.GetResponseStream())
                using (FileStream output = File.Create(zipPath))
                {
                    byte[] buffer = new byte[65536];
                    int n;
                    while ((n = input.Read(buffer, 0, buffer.Length)) > 0) output.Write(buffer, 0, n);
                }

                string zipHash = ComputeSha256(zipPath);
                if (!string.Equals(zipHash, pin.ZipSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("warp-plus archive SHA-256 mismatch: expected " + pin.ZipSha256 + ", got " + zipHash);
                AppLog.Info("event=warp_download result=verified version=" + pin.Version + " zip_sha256=" + zipHash);

                if (File.Exists(exeTemp)) File.Delete(exeTemp);
                using (ZipArchive archive = ZipFile.OpenRead(zipPath))
                {
                    ZipArchiveEntry chosen = null;
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        string name = Path.GetFileName(entry.FullName);
                        if (name.StartsWith("warp-plus", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        {
                            chosen = entry;
                            break;
                        }
                    }
                    if (chosen == null) throw new InvalidDataException("warp-plus.exe not found in the verified archive");
                    chosen.ExtractToFile(exeTemp, true);
                }

                string exeHash = ComputeSha256(exeTemp);
                if (!string.Equals(exeHash, pin.ExeSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("warp-plus.exe SHA-256 mismatch: expected " + pin.ExeSha256 + ", got " + exeHash);

                if (File.Exists(warpExe))
                {
                    try { File.Replace(exeTemp, warpExe, null); }
                    catch
                    {
                        File.Delete(warpExe);
                        File.Move(exeTemp, warpExe);
                    }
                }
                else
                {
                    File.Move(exeTemp, warpExe);
                }
                AppLog.Info("event=warp_install result=ok version=" + pin.Version + " exe_sha256=" + exeHash);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                AppLog.Error("event=warp_install result=fail error=" + ex.Message);
                return false;
            }
            finally
            {
                try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
                try { if (File.Exists(exeTemp)) File.Delete(exeTemp); } catch { }
            }
        }
    }

    public sealed class ProcessIdentityRecord
    {
        public int Pid;
        public long StartUtcTicks;
        public string Path;
    }

    // A process is ours only if PID, executable path and start time all match.
    // This is deliberately stricter than looking up a name or a listening port.
    public static class ProcessIdentity
    {
        const string Magic = "GitHub-Control process identity v1";
        static readonly long StartToleranceTicks = TimeSpan.TicksPerSecond * 2;

        public static ProcessIdentityRecord Capture(Process process, string expectedPath)
        {
            if (process == null || process.HasExited) throw new InvalidOperationException("process is not running");
            ProcessIdentityRecord record = new ProcessIdentityRecord();
            record.Pid = process.Id;
            record.StartUtcTicks = process.StartTime.ToUniversalTime().Ticks;
            record.Path = Path.GetFullPath(expectedPath);
            return record;
        }

        public static void Write(string path, ProcessIdentityRecord record)
        {
            if (record == null) throw new ArgumentNullException("record");
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(Path.GetFullPath(record.Path)));
            StringBuilder sb = new StringBuilder();
            sb.Append(Magic).Append("\n");
            sb.Append(record.Pid.ToString(CultureInfo.InvariantCulture)).Append("|")
              .Append(record.StartUtcTicks.ToString(CultureInfo.InvariantCulture)).Append("|")
              .Append(encoded).Append("\n");
            string temp = path + ".tmp";
            File.WriteAllText(temp, sb.ToString(), new UTF8Encoding(false));
            if (File.Exists(path)) File.Delete(path);
            File.Move(temp, path);
        }

        public static ProcessIdentityRecord Read(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                if (lines.Length < 2 || lines[0] != Magic) return null;
                string[] parts = lines[1].Split('|');
                if (parts.Length != 3) return null;
                int pid;
                long ticks;
                if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out pid) || pid <= 0) return null;
                if (!long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out ticks) || ticks <= 0) return null;
                string procPath = Encoding.UTF8.GetString(Convert.FromBase64String(parts[2]));
                if (string.IsNullOrEmpty(procPath)) return null;
                ProcessIdentityRecord record = new ProcessIdentityRecord();
                record.Pid = pid;
                record.StartUtcTicks = ticks;
                record.Path = procPath;
                return record;
            }
            catch { return null; }
        }

        public static bool Matches(ProcessIdentityRecord record, string expectedPath, out Process process)
        {
            process = null;
            if (record == null || record.Pid <= 0 || string.IsNullOrEmpty(record.Path) || string.IsNullOrEmpty(expectedPath)) return false;
            string expected = Path.GetFullPath(expectedPath);
            if (!string.Equals(Path.GetFullPath(record.Path), expected, StringComparison.OrdinalIgnoreCase)) return false;
            Process candidate = null;
            try
            {
                candidate = Process.GetProcessById(record.Pid);
                if (candidate.HasExited) { candidate.Dispose(); return false; }
                string actualPath = Path.GetFullPath(candidate.MainModule.FileName);
                if (!string.Equals(actualPath, expected, StringComparison.OrdinalIgnoreCase)) { candidate.Dispose(); return false; }
                long actualTicks = candidate.StartTime.ToUniversalTime().Ticks;
                if (Math.Abs(actualTicks - record.StartUtcTicks) > StartToleranceTicks) { candidate.Dispose(); return false; }
                process = candidate;
                return true;
            }
            catch
            {
                if (candidate != null) { try { candidate.Dispose(); } catch { } }
                return false;
            }
        }

        public static bool KillVerified(ProcessIdentityRecord record, string expectedPath, int waitMs)
        {
            Process process;
            if (!Matches(record, expectedPath, out process)) return false;
            try
            {
                if (process.HasExited) return true;
                process.Kill();
                process.WaitForExit(Math.Max(0, waitMs));
                return process.HasExited;
            }
            catch { return false; }
            finally { try { process.Dispose(); } catch { } }
        }
    }

    public sealed class WarpManager
    {
        // warp-plus requires HTTP 200 from this URL before opening its SOCKS port.
        // The Microsoft connectivity endpoint is used only as that readiness gate;
        // real GitHub reachability is checked separately by HealthProbe over TLS.
        public const string DefaultTestUrl = "http://www.msftconnecttest.com/connecttest.txt";
        public static readonly string[] Endpoints = new string[]
        {
            "162.159.195.1:2408",
            "162.159.192.2:2408",
            "162.159.192.3:2408",
            "162.159.192.1:2408",
            "188.114.96.1:2408",
            "162.159.192.1:4500"
        };

        readonly string warpExe;
        readonly string baseDir;
        readonly string runtimeDir;
        readonly string cacheDir;
        readonly string pidFile;
        readonly string endpointFile;
        readonly ProxyOptions options;
        readonly int startupTimeoutMs;
        Process ownedProcess;
        ProcessIdentityRecord ownedRecord;
        int endpointIndex;
        bool loadedSavedEndpoint;

        public WarpManager(string baseDir, string runtimeDir, string cacheDir, string warpExe, ProxyOptions options, int startupTimeoutMs)
        {
            this.baseDir = baseDir;
            this.runtimeDir = runtimeDir;
            this.cacheDir = cacheDir;
            this.warpExe = warpExe;
            this.options = options;
            this.startupTimeoutMs = startupTimeoutMs;
            pidFile = Path.Combine(runtimeDir, "warp.pid");
            endpointFile = Path.Combine(runtimeDir, "warp-endpoint.txt");
        }

        public bool IsOwnedAlive
        {
            get
            {
                try { return ownedProcess != null && !ownedProcess.HasExited; }
                catch { return false; }
            }
        }

        public void RotateEndpoint()
        {
            endpointIndex = (endpointIndex + 1) % Endpoints.Length;
        }

        public void CleanupStaleOwned()
        {
            ProcessIdentityRecord record = ProcessIdentity.Read(pidFile);
            if (record != null)
            {
                if (ProcessIdentity.KillVerified(record, warpExe, 3000))
                    AppLog.Info("event=warp_stale_killed pid=" + record.Pid);
            }
            try { File.Delete(pidFile); } catch { }
        }

        public void KillOwned()
        {
            Process process = ownedProcess;
            ownedProcess = null;
            ownedRecord = null;
            if (process != null)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill();
                        process.WaitForExit(3000);
                    }
                }
                catch { }
                finally { try { process.Dispose(); } catch { } }
            }
            try { File.Delete(pidFile); } catch { }
        }

        public async Task<bool> StartAsync(CancellationToken token)
        {
            KillOwned();
            CleanupStaleOwned();
            if (!loadedSavedEndpoint)
            {
                loadedSavedEndpoint = true;
                try
                {
                    int saved;
                    if (int.TryParse(File.ReadAllText(endpointFile).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out saved)
                        && saved >= 0 && saved < Endpoints.Length)
                        endpointIndex = saved;
                }
                catch { }
            }
            if (await NetUtil.IsTcpListeningAsync(options.SocksPort, 400, token))
            {
                AppLog.Error("event=warp_start result=fail reason=socks_port_in_use port=" + options.SocksPort);
                return false;
            }

            int count = Endpoints.Length;
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                int index = (endpointIndex + i) % count;
                if (await TryStartEndpointAsync(Endpoints[index], token))
                {
                    endpointIndex = index;
                    try
                    {
                        Directory.CreateDirectory(runtimeDir);
                        File.WriteAllText(endpointFile, endpointIndex.ToString(CultureInfo.InvariantCulture));
                    }
                    catch { }
                    return true;
                }
            }
            AppLog.Error("event=warp_start result=fail reason=all_endpoints_failed");
            return false;
        }

        async Task<bool> TryStartEndpointAsync(string endpoint, CancellationToken token)
        {
            Process process = null;
            try
            {
                if (await NetUtil.IsTcpListeningAsync(options.SocksPort, 300, token))
                {
                    AppLog.Error("event=warp_start result=fail reason=socks_port_in_use port=" + options.SocksPort);
                    return false;
                }
                // warp-plus expects its cache root (and the primary profile directory) to exist.
                Directory.CreateDirectory(Path.Combine(cacheDir, "primary"));
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = warpExe;
                psi.Arguments = "-b 127.0.0.1:" + options.SocksPort.ToString(CultureInfo.InvariantCulture)
                    + " -4 -e " + endpoint
                    + " --test-url " + DefaultTestUrl
                    + " --cache-dir " + QuoteArgument(cacheDir);
                psi.WorkingDirectory = baseDir;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                process = new Process();
                process.StartInfo = psi;
                process.EnableRaisingEvents = true;
                process.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data == null) return;
                    if (IsWarpProblemLine(e.Data)) AppLog.Warn("[warp] " + e.Data);
                    else AppLog.Debug("[warp] " + e.Data);
                };
                process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data == null) return;
                    if (IsWarpProblemLine(e.Data)) AppLog.Warn("[warp-err] " + e.Data);
                    else AppLog.Debug("[warp-err] " + e.Data);
                };
                int startedPid = 0;
                process.Exited += delegate(object sender, EventArgs e)
                {
                    AppLog.Warn("event=warp_exited pid=" + startedPid.ToString(CultureInfo.InvariantCulture));
                };
                process.Start();
                startedPid = process.Id;
                ownedProcess = process;
                try
                {
                    ownedRecord = ProcessIdentity.Capture(process, warpExe);
                    ProcessIdentity.Write(pidFile, ownedRecord);
                }
                catch (Exception ex)
                {
                    AppLog.Error("event=warp_identity result=fail error=" + ex.Message);
                    KillOwned();
                    return false;
                }
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                AppLog.Info("event=warp_starting pid=" + process.Id.ToString(CultureInfo.InvariantCulture) + " endpoint=" + endpoint);

                DateTime deadline = DateTime.UtcNow.AddMilliseconds(startupTimeoutMs);
                while (DateTime.UtcNow < deadline)
                {
                    if (process.HasExited)
                    {
                        AppLog.Warn("event=warp_start result=fail reason=exited_early pid=" + process.Id.ToString(CultureInfo.InvariantCulture) + " exit_code=" + process.ExitCode.ToString(CultureInfo.InvariantCulture) + " endpoint=" + endpoint);
                        KillOwned();
                        return false;
                    }
                    if (await NetUtil.IsTcpListeningAsync(options.SocksPort, 400, token))
                    {
                        AppLog.Info("event=warp_start result=ok pid=" + process.Id.ToString(CultureInfo.InvariantCulture) + " endpoint=" + endpoint + " socks_port=" + options.SocksPort);
                        return true;
                    }
                    await Task.Delay(250, token);
                }
                AppLog.Warn("event=warp_start result=fail reason=startup_timeout endpoint=" + endpoint);
                KillOwned();
                return false;
            }
            catch (OperationCanceledException)
            {
                KillOwned();
                throw;
            }
            catch (Exception ex)
            {
                AppLog.Error("event=warp_start result=fail endpoint=" + endpoint + " error=" + ex.Message);
                KillOwned();
                return false;
            }
        }

        static string QuoteArgument(string value)
        {
            return "\"" + (value ?? "").Replace("\"", "\\\"") + "\"";
        }

        static bool IsWarpProblemLine(string line)
        {
            return line.IndexOf("level=ERROR", StringComparison.OrdinalIgnoreCase) >= 0
                || line.IndexOf("level=WARN", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
