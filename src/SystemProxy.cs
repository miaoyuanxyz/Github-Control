using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace GitHubProxy
{
    public enum ProxyValueKind
    {
        Missing = 0,
        DWord = 1,
        String = 2,
        ExpandString = 3
    }

    public sealed class ProxyValue
    {
        public readonly ProxyValueKind Kind;
        public readonly string Value;

        public ProxyValue(ProxyValueKind kind, string value)
        {
            Kind = kind;
            Value = value;
        }

        public bool Exists { get { return Kind != ProxyValueKind.Missing; } }

        public bool SameAs(ProxyValue other)
        {
            if (other == null) return false;
            return Kind == other.Kind && string.Equals(Value ?? "", other.Value ?? "", StringComparison.Ordinal);
        }
    }

    public sealed class ProxySnapshot
    {
        readonly Dictionary<string, ProxyValue> values = new Dictionary<string, ProxyValue>(StringComparer.OrdinalIgnoreCase);

        public void Set(string name, ProxyValue value)
        {
            values[name] = value;
        }

        public ProxyValue Get(string name)
        {
            ProxyValue value;
            if (values.TryGetValue(name, out value)) return value;
            return new ProxyValue(ProxyValueKind.Missing, null);
        }

        public string GetString(string name)
        {
            ProxyValue value = Get(name);
            return value.Exists ? (value.Value ?? "") : "";
        }

        public IEnumerable<KeyValuePair<string, ProxyValue>> Values
        {
            get { return values; }
        }

        public int Count { get { return values.Count; } }
    }

    public enum ProxyBackupLoadStatus
    {
        Missing = 0,
        Loaded = 1,
        Invalid = 2
    }

    public static class ProxyBackup
    {
        public const string Magic = "GitHub-Control proxy backup v2";
        public static readonly string[] Names = new string[]
        {
            "ProxyEnable", "ProxyServer", "ProxyOverride", "AutoConfigURL", "AutoDetect"
        };

        public static string Serialize(ProxySnapshot snapshot)
        {
            if (snapshot == null) throw new ArgumentNullException("snapshot");
            StringBuilder sb = new StringBuilder();
            sb.Append(Magic).Append("\n");
            foreach (string name in Names)
            {
                ProxyValue value = snapshot.Get(name);
                switch (value.Kind)
                {
                    case ProxyValueKind.Missing:
                        sb.Append(name).Append("|M||\n");
                        break;
                    case ProxyValueKind.DWord:
                        int dword;
                        if (!int.TryParse(value.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out dword))
                            throw new FormatException("invalid DWORD value for " + name);
                        sb.Append(name).Append("|D|").Append(dword.ToString(CultureInfo.InvariantCulture)).Append("|\n");
                        break;
                    case ProxyValueKind.String:
                    case ProxyValueKind.ExpandString:
                        string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(value.Value ?? ""));
                        sb.Append(name).Append(value.Kind == ProxyValueKind.ExpandString ? "|E|" : "|S|").Append(encoded).Append("|\n");
                        break;
                    default:
                        throw new FormatException("unsupported proxy value kind");
                }
            }
            return sb.ToString();
        }

        public static ProxyBackupLoadStatus TryLoad(string path, out ProxySnapshot snapshot, out bool legacy)
        {
            snapshot = null;
            legacy = false;
            if (!File.Exists(path)) return ProxyBackupLoadStatus.Missing;
            string text;
            try { text = File.ReadAllText(path, Encoding.UTF8); }
            catch { return ProxyBackupLoadStatus.Invalid; }
            return TryParse(text, out snapshot, out legacy);
        }

        public static ProxyBackupLoadStatus TryParse(string text, out ProxySnapshot snapshot, out bool legacy)
        {
            snapshot = null;
            legacy = false;
            if (text == null) return ProxyBackupLoadStatus.Invalid;
            string[] rawLines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            List<string> lines = new List<string>();
            foreach (string line in rawLines) if (line.Length > 0) lines.Add(line);
            if (lines.Count == 0) return ProxyBackupLoadStatus.Invalid;

            if (lines[0] == Magic)
            {
                ProxySnapshot parsed = new ProxySnapshot();
                HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 1; i < lines.Count; i++)
                {
                    string[] parts = lines[i].Split(new char[] { '|' }, StringSplitOptions.None);
                    if (parts.Length != 4) return ProxyBackupLoadStatus.Invalid;
                    string name = parts[0];
                    if (Array.IndexOf(Names, name) < 0 || !seen.Add(name)) return ProxyBackupLoadStatus.Invalid;
                    string kind = parts[1];
                    string payload = parts[2];
                    if (kind == "M")
                    {
                        parsed.Set(name, new ProxyValue(ProxyValueKind.Missing, null));
                    }
                    else if (kind == "D")
                    {
                        int dword;
                        if (!int.TryParse(payload, NumberStyles.Integer, CultureInfo.InvariantCulture, out dword))
                            return ProxyBackupLoadStatus.Invalid;
                        parsed.Set(name, new ProxyValue(ProxyValueKind.DWord, dword.ToString(CultureInfo.InvariantCulture)));
                    }
                    else if (kind == "S" || kind == "E")
                    {
                        string value;
                        try { value = Encoding.UTF8.GetString(Convert.FromBase64String(payload)); }
                        catch { return ProxyBackupLoadStatus.Invalid; }
                        parsed.Set(name, new ProxyValue(kind == "E" ? ProxyValueKind.ExpandString : ProxyValueKind.String, value));
                    }
                    else return ProxyBackupLoadStatus.Invalid;
                }
                if (seen.Count != Names.Length) return ProxyBackupLoadStatus.Invalid;
                snapshot = parsed;
                return ProxyBackupLoadStatus.Loaded;
            }

            // Compatibility with v1.0.0 backups (key=value, only four values, no header).
            ProxySnapshot old = new ProxySnapshot();
            bool recognized = false;
            foreach (string line in lines)
            {
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string name = line.Substring(0, eq);
                string value = line.Substring(eq + 1);
                if (Array.IndexOf(Names, name) < 0) continue;
                if (name == "AutoDetect") continue; // v1 never backed this value up; leave it untouched
                recognized = true;
                if (name == "ProxyEnable")
                {
                    int dword;
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out dword))
                        return ProxyBackupLoadStatus.Invalid;
                    old.Set(name, new ProxyValue(ProxyValueKind.DWord, dword.ToString(CultureInfo.InvariantCulture)));
                }
                else if (value.Length == 0)
                {
                    old.Set(name, new ProxyValue(ProxyValueKind.Missing, null));
                }
                else
                {
                    old.Set(name, new ProxyValue(ProxyValueKind.String, value));
                }
            }
            if (!recognized) return ProxyBackupLoadStatus.Invalid;
            snapshot = old;
            legacy = true;
            return ProxyBackupLoadStatus.Loaded;
        }
    }

    public interface IProxyRegistry
    {
        ProxySnapshot Capture();
        void Restore(ProxySnapshot snapshot);
        string GetAutoConfigUrl();
        void SetAutoConfigUrl(string value);
        void DeleteAutoConfigUrl();
        void Notify();
    }

    public sealed class WinInetProxyRegistry : IProxyRegistry
    {
        const string SettingsPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

        [DllImport("wininet.dll", SetLastError = true)]
        static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

        public ProxySnapshot Capture()
        {
            ProxySnapshot snapshot = new ProxySnapshot();
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(SettingsPath, false))
            {
                if (key == null) throw new InvalidOperationException("Internet Settings registry key not found");
                foreach (string name in ProxyBackup.Names)
                {
                    object raw = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (raw == null)
                    {
                        snapshot.Set(name, new ProxyValue(ProxyValueKind.Missing, null));
                        continue;
                    }
                    RegistryValueKind kind = key.GetValueKind(name);
                    if (kind == RegistryValueKind.DWord)
                    {
                        int dword = Convert.ToInt32(raw, CultureInfo.InvariantCulture);
                        snapshot.Set(name, new ProxyValue(ProxyValueKind.DWord, dword.ToString(CultureInfo.InvariantCulture)));
                    }
                    else if (kind == RegistryValueKind.String)
                    {
                        snapshot.Set(name, new ProxyValue(ProxyValueKind.String, raw.ToString()));
                    }
                    else if (kind == RegistryValueKind.ExpandString)
                    {
                        snapshot.Set(name, new ProxyValue(ProxyValueKind.ExpandString, raw.ToString()));
                    }
                    else
                    {
                        throw new NotSupportedException("unsupported registry value kind for " + name);
                    }
                }
            }
            return snapshot;
        }

        public void Restore(ProxySnapshot snapshot)
        {
            if (snapshot == null) throw new ArgumentNullException("snapshot");
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(SettingsPath, true))
            {
                if (key == null) throw new InvalidOperationException("Internet Settings registry key not writable");
                foreach (KeyValuePair<string, ProxyValue> pair in snapshot.Values)
                {
                    string name = pair.Key;
                    ProxyValue value = pair.Value;
                    if (!value.Exists)
                    {
                        try { key.DeleteValue(name, false); } catch { }
                    }
                    else if (value.Kind == ProxyValueKind.DWord)
                    {
                        int dword = int.Parse(value.Value, NumberStyles.Integer, CultureInfo.InvariantCulture);
                        key.SetValue(name, dword, RegistryValueKind.DWord);
                    }
                    else if (value.Kind == ProxyValueKind.ExpandString)
                    {
                        key.SetValue(name, value.Value ?? "", RegistryValueKind.ExpandString);
                    }
                    else
                    {
                        key.SetValue(name, value.Value ?? "", RegistryValueKind.String);
                    }
                }
            }
        }

        public string GetAutoConfigUrl()
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(SettingsPath, false))
            {
                if (key == null) return null;
                object raw = key.GetValue("AutoConfigURL", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                return raw == null ? null : raw.ToString();
            }
        }

        public void SetAutoConfigUrl(string value)
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(SettingsPath, true))
            {
                if (key == null) throw new InvalidOperationException("Internet Settings registry key not writable");
                key.SetValue("AutoConfigURL", value, RegistryValueKind.String);
            }
        }

        public void DeleteAutoConfigUrl()
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(SettingsPath, true))
            {
                if (key == null) throw new InvalidOperationException("Internet Settings registry key not writable");
                try { key.DeleteValue("AutoConfigURL", false); } catch { }
            }
        }

        public void Notify()
        {
            try { InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0); } catch { }
            try { InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0); } catch { }
        }
    }

    public enum ProxyApplyResult
    {
        Applied = 0,
        AlreadyManaged = 1,
        ConflictUserAutoConfig = 2,
        BackupInvalid = 3,
        Failed = 4,
        ConflictUserStaticProxy = 5
    }

    public enum ProxyRestoreResult
    {
        Restored = 0,
        NothingToRestore = 1,
        UserModified = 2,
        Failed = 3
    }

    // Owns only HKCU AutoConfigURL. Static proxy values are never changed by this version;
    // they are captured so stale v1.0.0 state can be repaired and so the backup is complete.
    // expectedUrl points at the PAC served by the running local HTTP proxy. Chromium-based
    // browsers refuse PAC scripts loaded from file://, so a local HTTP URL is required.
    public sealed class SystemProxyManager
    {
        readonly IProxyRegistry registry;
        readonly string backupPath;
        readonly string expectedUrl;
        readonly int proxyPort;
        bool applied;
        bool detached;
        ProxySnapshot appliedSnapshot;

        public SystemProxyManager(IProxyRegistry registry, string pacUrl, string backupPath, int proxyPort)
        {
            this.registry = registry;
            this.backupPath = backupPath;
            this.proxyPort = proxyPort;
            if (string.IsNullOrWhiteSpace(pacUrl)) throw new ArgumentException("PAC URL is required", "pacUrl");
            expectedUrl = pacUrl;
        }

        public bool Applied { get { return applied; } }
        public bool Detached { get { return detached; } }
        public string ExpectedPacUrl { get { return expectedUrl; } }

        public ProxyApplyResult Apply()
        {
            string beforeUrl = NormalizeUrl(registry.GetAutoConfigUrl());
            if (applied)
            {
                if (UrlEquals(beforeUrl, expectedUrl)) return ProxyApplyResult.AlreadyManaged;
                MarkDetached("reason=autoconfig_changed_external");
                return ProxyApplyResult.ConflictUserAutoConfig;
            }
            if (!string.IsNullOrEmpty(beforeUrl) && !UrlEquals(beforeUrl, expectedUrl))
                return ProxyApplyResult.ConflictUserAutoConfig;

            ProxySnapshot backup;
            bool legacy;
            ProxyBackupLoadStatus status = ProxyBackup.TryLoad(backupPath, out backup, out legacy);
            if (status == ProxyBackupLoadStatus.Invalid)
            {
                if (UrlEquals(beforeUrl, expectedUrl))
                {
                    // The PAC is already ours from an earlier run; we can still cleanly release it later.
                    AppLog.Warn("event=proxy_apply note=backup_invalid_but_owned");
                    return FinishApply(beforeUrl);
                }
                return ProxyApplyResult.BackupInvalid;
            }

            try
            {
                if (status == ProxyBackupLoadStatus.Loaded)
                {
                    if (UrlEquals(beforeUrl, expectedUrl))
                    {
                        // Crash recovery: keep the original pre-proxy backup.
                        AppLog.Info("event=proxy_recover backup=" + (legacy ? "legacy" : "v2"));
                    }
                    else
                    {
                        ProxySnapshot current = registry.Capture();
                        if (legacy && IsLegacyResidual(current, backup, proxyPort))
                        {
                            registry.Restore(backup);
                            registry.Notify();
                            AppLog.Info("event=proxy_legacy_repaired");
                            current = registry.Capture();
                            string afterRepair = NormalizeUrl(registry.GetAutoConfigUrl());
                            if (!string.IsNullOrEmpty(afterRepair) && !UrlEquals(afterRepair, expectedUrl))
                                return ProxyApplyResult.ConflictUserAutoConfig;
                            beforeUrl = afterRepair;
                        }
                        if (HasUserStaticProxy(current))
                        {
                            AppLog.Warn("event=proxy_apply result=conflict_user_static_proxy action=left_unchanged");
                            return ProxyApplyResult.ConflictUserStaticProxy;
                        }
                        WriteBackup(current);
                        AppLog.Info("event=proxy_backup result=refreshed");
                    }
                }
                else
                {
                    if (UrlEquals(beforeUrl, expectedUrl))
                    {
                        AppLog.Warn("event=proxy_recover backup=missing");
                    }
                    else
                    {
                        ProxySnapshot current = registry.Capture();
                        if (HasUserStaticProxy(current))
                        {
                            AppLog.Warn("event=proxy_apply result=conflict_user_static_proxy action=left_unchanged");
                            return ProxyApplyResult.ConflictUserStaticProxy;
                        }
                        WriteBackup(current);
                        AppLog.Info("event=proxy_backup result=created");
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("event=proxy_backup result=fail error=" + ex.Message);
                return ProxyApplyResult.BackupInvalid;
            }

            return FinishApply(beforeUrl);
        }

        ProxyApplyResult FinishApply(string beforeUrl)
        {
            bool changed = false;
            bool changedAutoDetect = false;
            ProxySnapshot preApply = registry.Capture();
            // Chromium tries WPAD before a custom PAC URL when auto-detect is on.
            // Disable it only for the duration of our PAC and restore it from the backup on exit.
            bool disableAutoDetect = preApply.GetString("AutoDetect") == "1";
            try
            {
                if (disableAutoDetect)
                {
                    ProxySnapshot autoOff = new ProxySnapshot();
                    autoOff.Set("AutoDetect", new ProxyValue(ProxyValueKind.DWord, "0"));
                    registry.Restore(autoOff);
                    changedAutoDetect = true;
                }
                registry.SetAutoConfigUrl(expectedUrl);
                changed = true;
                string readback = NormalizeUrl(registry.GetAutoConfigUrl());
                if (!UrlEquals(readback, expectedUrl))
                    throw new IOException("AutoConfigURL readback mismatch");
                if (disableAutoDetect && registry.Capture().GetString("AutoDetect") != "0")
                    throw new IOException("AutoDetect readback mismatch");
                registry.Notify();
                applied = true;
                detached = false;
                appliedSnapshot = registry.Capture();
                AppLog.Info("event=proxy_apply result=ok pac=" + expectedUrl);
                return ProxyApplyResult.Applied;
            }
            catch (Exception ex)
            {
                AppLog.Error("event=proxy_apply result=fail error=" + ex.Message);
                if (changed)
                {
                    try
                    {
                        if (string.IsNullOrEmpty(beforeUrl)) registry.DeleteAutoConfigUrl();
                        else registry.SetAutoConfigUrl(beforeUrl);
                    }
                    catch { }
                }
                if (changedAutoDetect)
                {
                    try
                    {
                        ProxySnapshot autoRestore = new ProxySnapshot();
                        autoRestore.Set("AutoDetect", preApply.Get("AutoDetect"));
                        registry.Restore(autoRestore);
                    }
                    catch { }
                }
                if (changed) { try { registry.Notify(); } catch { } }
                return ProxyApplyResult.Failed;
            }
        }

        public bool PollDetached()
        {
            try
            {
                if (!applied || detached) return detached;
                string current = NormalizeUrl(registry.GetAutoConfigUrl());
                if (!UrlEquals(current, expectedUrl))
                {
                    MarkDetached("reason=autoconfig_changed");
                    return true;
                }
                if (appliedSnapshot != null)
                {
                    ProxySnapshot now = registry.Capture();
                    bool otherChanged = false;
                    foreach (string name in ProxyBackup.Names)
                    {
                        if (string.Equals(name, "AutoConfigURL", StringComparison.OrdinalIgnoreCase)) continue;
                        if (!now.Get(name).SameAs(appliedSnapshot.Get(name))) { otherChanged = true; break; }
                    }
                    if (otherChanged)
                    {
                        // Someone else changed proxy settings while we were active. Release our
                        // PAC and leave every other value exactly as the user has it now.
                        try
                        {
                            // Re-check right before writing: the user may have replaced the PAC
                            // in the tiny gap between the detection read and this cleanup write.
                            if (UrlEquals(NormalizeUrl(registry.GetAutoConfigUrl()), expectedUrl))
                            {
                                registry.DeleteAutoConfigUrl();
                                registry.Notify();
                            }
                        }
                        catch (Exception ex) { AppLog.Warn("event=proxy_detached release_failed error=" + ex.Message); }
                        MarkDetached("reason=other_proxy_fields_changed action=released_our_pac");
                        return true;
                    }
                }
                return false;
            }
            catch (Exception ex)
            {
                AppLog.Warn("event=proxy_poll_failed error=" + ex.Message);
                return detached;
            }
        }

        public bool RepairLegacyResidue()
        {
            try
            {
                string currentUrl = NormalizeUrl(registry.GetAutoConfigUrl());
                if (UrlEquals(currentUrl, expectedUrl)) return false;
                ProxySnapshot backup;
                bool legacy;
                if (ProxyBackup.TryLoad(backupPath, out backup, out legacy) != ProxyBackupLoadStatus.Loaded || !legacy) return false;
                ProxySnapshot current = registry.Capture();
                if (!IsLegacyResidual(current, backup, proxyPort)) return false;
                registry.Restore(backup);
                registry.Notify();
                TryDeleteBackup();
                AppLog.Info("event=proxy_legacy_repaired");
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Warn("event=proxy_legacy_repair_failed error=" + ex.Message);
                return false;
            }
        }

        public ProxyRestoreResult Restore()
        {
            string current = NormalizeUrl(registry.GetAutoConfigUrl());
            try
            {
                ProxySnapshot backup;
                bool legacy;
                ProxyBackupLoadStatus status = ProxyBackup.TryLoad(backupPath, out backup, out legacy);

                if (!UrlEquals(current, expectedUrl))
                {
                    // If our PAC is not active, never touch the user's current AutoConfigURL.
                    // The one exception is repairing static proxy values left by v1.0.0.
                    if (status == ProxyBackupLoadStatus.Loaded && legacy)
                    {
                        ProxySnapshot currentSnapshot = registry.Capture();
                        if (IsLegacyResidual(currentSnapshot, backup, proxyPort))
                        {
                            registry.Restore(backup);
                            registry.Notify();
                            TryDeleteBackup();
                            applied = false;
                            detached = false;
                            appliedSnapshot = null;
                            AppLog.Info("event=proxy_restore result=ok source=legacy_backup");
                            return ProxyRestoreResult.Restored;
                        }
                    }
                    if (applied || detached)
                    {
                        if (!detached) MarkDetached("reason=autoconfig_changed_before_restore");
                        return ProxyRestoreResult.UserModified;
                    }
                    return ProxyRestoreResult.NothingToRestore;
                }

                if (status == ProxyBackupLoadStatus.Loaded && legacy)
                {
                    ProxySnapshot currentSnapshot = registry.Capture();
                    if (IsLegacyResidual(currentSnapshot, backup, proxyPort))
                    {
                        registry.Restore(backup);
                        registry.Notify();
                        TryDeleteBackup();
                        applied = false;
                        detached = false;
                        appliedSnapshot = null;
                        AppLog.Info("event=proxy_restore result=ok source=legacy_backup");
                        return ProxyRestoreResult.Restored;
                    }
                }

                // We only changed AutoConfigURL. Removing it restores that one value and
                // preserves any other proxy fields the user changed while we were running.
                if (status == ProxyBackupLoadStatus.Loaded && !legacy
                    && backup.GetString("AutoDetect") == "1"
                    && registry.Capture().GetString("AutoDetect") == "0")
                {
                    // Restore the auto-detect setting we temporarily disabled for the PAC.
                    // A fresh --restore process has no in-memory snapshot, so derive this from the backup.
                    ProxySnapshot autoRestore = new ProxySnapshot();
                    autoRestore.Set("AutoDetect", backup.Get("AutoDetect"));
                    registry.Restore(autoRestore);
                }
                if (!UrlEquals(NormalizeUrl(registry.GetAutoConfigUrl()), expectedUrl))
                {
                    if (!detached) MarkDetached("reason=autoconfig_changed_before_restore");
                    return ProxyRestoreResult.UserModified;
                }
                registry.DeleteAutoConfigUrl();
                if (!string.IsNullOrEmpty(NormalizeUrl(registry.GetAutoConfigUrl())))
                    throw new IOException("AutoConfigURL still present after restore");
                registry.Notify();
                if (status != ProxyBackupLoadStatus.Loaded)
                    AppLog.Warn("event=proxy_restore backup=" + (status == ProxyBackupLoadStatus.Missing ? "missing" : "invalid") + " action=removed_only_our_pac");
                TryDeleteBackup();
                applied = false;
                detached = false;
                appliedSnapshot = null;
                AppLog.Info("event=proxy_restore result=ok");
                return ProxyRestoreResult.Restored;
            }
            catch (Exception ex)
            {
                AppLog.Error("event=proxy_restore result=fail error=" + ex.Message);
                return ProxyRestoreResult.Failed;
            }
        }

        void MarkDetached(string reason)
        {
            AppLog.Warn("event=proxy_detached " + (reason ?? "reason=unknown"));
            detached = true;
            appliedSnapshot = null;
            TryDeleteBackup();
        }

        void WriteBackup(ProxySnapshot snapshot)
        {
            string text = ProxyBackup.Serialize(snapshot);
            string dir = Path.GetDirectoryName(backupPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string temp = backupPath + ".tmp";
            File.WriteAllText(temp, text, new UTF8Encoding(false));
            if (File.Exists(backupPath)) File.Delete(backupPath);
            File.Move(temp, backupPath);
            // Read it back now: a bad backup must never be mistaken for a valid original.
            ProxySnapshot check;
            bool legacy;
            if (ProxyBackup.TryLoad(backupPath, out check, out legacy) != ProxyBackupLoadStatus.Loaded || legacy)
            {
                try { File.Delete(backupPath); } catch { }
                throw new IOException("proxy backup validation failed");
            }
        }

        void TryDeleteBackup()
        {
            try { if (File.Exists(backupPath)) File.Delete(backupPath); } catch { }
            try { if (File.Exists(backupPath + ".tmp")) File.Delete(backupPath + ".tmp"); } catch { }
        }

        static bool IsLegacyResidual(ProxySnapshot current, ProxySnapshot backup, int proxyPort)
        {
            string enabled = current.GetString("ProxyEnable");
            string server = current.GetString("ProxyServer");
            bool pointsToUs = enabled == "1" && string.Equals(server, "127.0.0.1:" + proxyPort, StringComparison.OrdinalIgnoreCase);
            if (!pointsToUs) return false;
            bool backupAlreadySame = backup.GetString("ProxyEnable") == "1"
                && string.Equals(backup.GetString("ProxyServer"), server, StringComparison.OrdinalIgnoreCase);
            return !backupAlreadySame;
        }

        static bool HasUserStaticProxy(ProxySnapshot current)
        {
            if (current == null) return false;
            return current.GetString("ProxyEnable") == "1" && !string.IsNullOrWhiteSpace(current.GetString("ProxyServer"));
        }

        static string NormalizeUrl(string url)
        {
            return string.IsNullOrEmpty(url) ? null : url.Trim();
        }

        static bool UrlEquals(string a, string b)
        {
            return string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);
        }
    }
}
