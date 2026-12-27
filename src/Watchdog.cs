using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GitHubProxy;

namespace GitHubProxyWatchdog
{
    static class Program
    {
        const int HealthIntervalMs = 2000;
        const int FailureThreshold = 3;
        const int ProbeTimeoutMs = 3000;
        const int StartupGraceMs = 5000;
        const int LoopPollMs = 250;

        static int Main(string[] args)
        {
            AppPaths.EnsureDirectories();
            AppLog.Initialize(AppPaths.WatchdogLog, AppPaths.LogMaxBytes, AppPaths.LogMaxFiles, LogLevel.Info);
            bool createdNew;
            Mutex mutex = new Mutex(true, AppPaths.WatchdogMutexName, out createdNew);
            if (!createdNew) return 0;
            try
            {
                // Launching the watchdog by hand re-enables management after --restore.
                // The manager it launches automatically uses --watchdog-child.
                try { File.Delete(AppPaths.UserStoppedFlag); } catch { }

                EventWaitHandle stopEvent = new EventWaitHandle(false, EventResetMode.ManualReset, AppPaths.StopEventName);
                stopEvent.Reset();
                CancellationTokenSource cts = new CancellationTokenSource();
                CancellationTokenSource captured = cts;
                RegisteredWaitHandle registration = ThreadPool.RegisterWaitForSingleObject(stopEvent, delegate
                {
                    try { captured.Cancel(); } catch { }
                }, null, Timeout.Infinite, true);
                try
                {
                    RunAsync(cts.Token).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException) { }
                finally
                {
                    try { registration.Unregister(null); } catch { }
                    try { stopEvent.Dispose(); } catch { }
                    try { cts.Dispose(); } catch { }
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("event=watchdog_fatal error=" + ex);
            }
            finally
            {
                try { mutex.ReleaseMutex(); } catch { }
                try { mutex.Dispose(); } catch { }
            }
            return 0;
        }

        static async Task RunAsync(CancellationToken token)
        {
            RestartPolicy policy = new RestartPolicy(
                TimeSpan.FromMinutes(10), 5, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(5));
            int proxyFailures = 0;
            DateTime nextCheck = DateTime.MinValue;
            AppLog.Info("event=watchdog_started manager=" + AppPaths.ManagerExe);
            ProxyOptions options = new ProxyOptions();

            while (!token.IsCancellationRequested)
            {
                if (File.Exists(AppPaths.UserStoppedFlag))
                {
                    AppLog.Info("event=watchdog_exit reason=user_stopped");
                    return;
                }
                DateTime now = DateTime.UtcNow;
                if (now < nextCheck)
                {
                    await Task.Delay(LoopPollMs, token);
                    continue;
                }

                ProcessIdentityRecord managerRecord = ProcessIdentity.Read(AppPaths.ManagerPidFile);
                Process managerProcess;
                bool managerAlive = ProcessIdentity.Matches(managerRecord, AppPaths.ManagerExe, out managerProcess);
                if (managerProcess != null) { try { managerProcess.Dispose(); } catch { } }

                bool proxyHealthy;
                try { proxyHealthy = await LocalProxyProbe.CheckAsync(options.HttpPort, ProbeTimeoutMs, token); }
                catch (OperationCanceledException) { return; }

                if (proxyHealthy)
                {
                    if (proxyFailures > 0) AppLog.Info("event=watchdog_proxy result=ok recovered=true");
                    proxyFailures = 0;
                    nextCheck = DateTime.UtcNow.AddMilliseconds(HealthIntervalMs);
                    continue;
                }

                if (File.Exists(AppPaths.UserStoppedFlag))
                {
                    AppLog.Info("event=watchdog_exit reason=user_stopped");
                    return;
                }

                if (managerAlive)
                {
                    bool startupGrace = managerRecord != null
                        && (now.Ticks - managerRecord.StartUtcTicks) < StartupGraceMs * TimeSpan.TicksPerMillisecond;
                    if (startupGrace)
                    {
                        nextCheck = now.AddMilliseconds(HealthIntervalMs);
                        continue;
                    }
                    proxyFailures++;
                    AppLog.Warn("event=watchdog_proxy result=fail manager_pid=" + managerRecord.Pid + " failures=" + proxyFailures + "/" + FailureThreshold);
                    if (proxyFailures >= FailureThreshold)
                    {
                        AppLog.Warn("event=watchdog_kill reason=local_proxy_unresponsive pid=" + managerRecord.Pid);
                        bool killed = ProcessIdentity.KillVerified(managerRecord, AppPaths.ManagerExe, 3000);
                        AppLog.Info("event=watchdog_kill result=" + (killed ? "ok" : "not_verified"));
                        proxyFailures = 0;
                        nextCheck = DateTime.UtcNow.AddMilliseconds(1000);
                    }
                    else
                    {
                        nextCheck = now.AddMilliseconds(HealthIntervalMs);
                    }
                    continue;
                }

                proxyFailures = 0;
                int waitMs;
                if (!policy.TryTake(now, out waitMs))
                {
                    int wait = Math.Max(1000, waitMs);
                    AppLog.Warn("event=watchdog_restart deferred wait_ms=" + wait + " reason=cooldown_or_limit");
                    nextCheck = now.AddMilliseconds(wait);
                    continue;
                }

                bool started = StartManager();
                if (!started)
                {
                    nextCheck = DateTime.UtcNow.AddMilliseconds(HealthIntervalMs);
                    continue;
                }
                proxyFailures = 0;
                nextCheck = DateTime.UtcNow.AddMilliseconds(StartupGraceMs);
            }
        }

        static bool StartManager()
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(AppPaths.ManagerExe);
                psi.Arguments = "--watchdog-child";
                psi.WorkingDirectory = AppPaths.BaseDir;
                psi.UseShellExecute = false;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                psi.CreateNoWindow = true;
                Process process = Process.Start(psi);
                int pid = process != null ? process.Id : 0;
                if (process != null) { try { process.Dispose(); } catch { } }
                AppLog.Info("event=watchdog_start_manager pid=" + pid);
                return process != null;
            }
            catch (Exception ex)
            {
                AppLog.Error("event=watchdog_start_manager result=fail error=" + ex.Message);
                return false;
            }
        }
    }
}
