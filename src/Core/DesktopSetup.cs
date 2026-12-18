using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.VisualBasic.FileIO;
using Annex.Platform;

namespace Annex.Core
{
    interface IDesktopSetupActions
    {
        bool EnableChildSessions();
        void WriteRegistryDword(string path, string name, int value);
        void WriteInstallationRecord(string installRoot);
    }

    sealed class DesktopSetupPlan { public string InstallRoot; }

    sealed class DesktopSetupResult
    {
        public bool Success { get; }
        public string Message { get; }
        public DesktopSetupResult(bool success, string message) { Success = success; Message = HostInstallation.Limit(message, 512); }
    }

    static class InstallationIdentity
    {
        public static string RecordPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Annex", "installation.txt");

        public static string Normalize(string root)
        {
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathRooted(root)) throw new IOException("Choose an absolute installation folder.");
            string full = Path.GetFullPath(root);
            if (full.Length <= Path.GetPathRoot(full).Length) throw new IOException("Choose a private installation folder, not a drive root.");
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        public static string Load() => Load(RecordPath);

        public static bool SameRoot(string left, string right)
        {
            try { return string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase); }
            catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is NotSupportedException) { return false; }
        }

        public static string Load(string path)
        {
            try {
                var file = new FileInfo(path);
                if (!file.Exists || file.Length > 32768) return null;
                string root = Normalize(File.ReadAllText(path, Encoding.UTF8).Trim());
                return File.Exists(Path.Combine(root, "Annex.exe")) ? root : null;
            } catch (Exception) { return null; }
        }

        public static void Save(string path, string root)
        {
            root = Normalize(root);
            if (!File.Exists(Path.Combine(root, "Annex.exe"))) throw new IOException("Annex.exe is missing from the installation folder.");
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
            File.WriteAllText(path, root, new UTF8Encoding(false));
        }
    }

    static class DesktopSetup
    {
        internal const string TerminalServerKey = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Terminal Server";
        internal const string WinStationsKey = TerminalServerKey + @"\WinStations";
        internal const string ClientKey = @"HKEY_CURRENT_USER\Software\Microsoft\Terminal Server Client";

        public static DesktopSetupPlan Create(string installRoot)
        {
            string root = InstallationIdentity.Normalize(installRoot);
            if (!File.Exists(Path.Combine(root, "Annex.exe"))) throw new IOException("Annex.exe is missing. Keep the executable in its installation folder.");
            return new DesktopSetupPlan { InstallRoot = root };
        }

        public static DesktopSetupResult Apply(DesktopSetupPlan plan, IDesktopSetupActions actions)
        {
            try {
                if (!actions.EnableChildSessions()) return new DesktopSetupResult(false, "Windows could not enable child sessions. No installation was registered.");
                actions.WriteRegistryDword(TerminalServerKey, "fDenyTSConnections", 0);
                actions.WriteRegistryDword(WinStationsKey, "DWMFRAMEINTERVAL", 8);
                actions.WriteRegistryDword(ClientKey, "RemoteDesktop_SuppressWhenMinimized", 2);
                actions.WriteRegistryDword(HardwareGraphics.PolicyKey, HardwareGraphics.ValueName, 1);
                actions.WriteInstallationRecord(plan.InstallRoot);
                return new DesktopSetupResult(true, "Windows desktop setup is ready. A streaming host is optional.");
            } catch (Exception ex) { return new DesktopSetupResult(false, "Windows setup did not finish: " + ex.Message + " Some earlier settings may have changed; repair explicitly after resolving the error."); }
        }

        public static int Run(string root, string expectedUser, bool restore = false)
        {
            using (var identity = WindowsIdentity.GetCurrent()) {
                string sid = identity.User.Value;
                if (!string.IsNullOrEmpty(expectedUser) && !string.Equals(expectedUser, sid, StringComparison.Ordinal)) {
                    MessageBox.Show("Run setup as the same Windows user who runs Annex.", "Annex setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }
                if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) {
                    try {
                        using (var process = Process.Start(new ProcessStartInfo(Application.ExecutablePath, (restore ? "-restore " : "-setup ") + sid) { UseShellExecute = true, Verb = "runas", WorkingDirectory = root })) {
                            if (process == null) return 1;
                            process.WaitForExit();
                            return process.ExitCode;
                        }
                    } catch (Exception ex) { AppLog.Write("setup elevation failed: " + ex.Message); return 1; }
                }
            }
            try {
                if (restore) {
                    SetupState.Restore(root);
                    MessageBox.Show("Windows settings restored. Your Annex files are still in place.", "Annex", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 0;
                }
                var plan = Create(root);
                string state = Path.Combine(plan.InstallRoot, "setup-state.json");
                FileLock.WithLock(state, () => SetupState.RecordMissing(state, SetupState.NativeOriginals()));
                var result = Apply(plan, new NativeDesktopSetupActions());
                if (result.Success) {
                    string note;
                    try { note = HostProtection.Setup(root); }
                    catch (Exception ex) {
                        AppLog.Write("streaming profile: " + ex.Message);
                        note = "Streaming profile protection skipped. Check Troubleshoot > Apps. " + ex.Message;
                    }
                    if (note.Length > 0) result = new DesktopSetupResult(true, result.Message + Environment.NewLine + note);
                }
                if (RdpGraphicsHealth.IsPoolRestricted()) AppLog.Write(RdpGraphicsHealth.WarningMessage);
                AppLog.Write("desktop setup: " + result.Message);
                MessageBox.Show(result.Message, "Annex setup", MessageBoxButtons.OK, result.Success ? MessageBoxIcon.Information : MessageBoxIcon.Error);
                return result.Success ? 0 : 1;
            } catch (Exception ex) {
                AppLog.Write("setup failed: " + ex.Message);
                MessageBox.Show(ex.Message, "Annex setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }
    }

    sealed class NativeDesktopSetupActions : IDesktopSetupActions
    {
        public bool EnableChildSessions() => Win32.EnableChildSessions();
        public void WriteRegistryDword(string path, string name, int value) => Registry.SetValue(path, name, value, RegistryValueKind.DWord);
        public void WriteInstallationRecord(string root) => InstallationIdentity.Save(InstallationIdentity.RecordPath, root);
    }

    static class RdpGraphicsHealth
    {
        public const string WarningMessage = "warning: RdpIdd_IndirectDisplay is restricted in HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\WUDF\\PoolRestrictions; child desktop graphics may fail with 0x80004005 until cleared.";

        public static bool IsPoolRestricted()
        {
            try { return ReadRestriction(); } catch (Exception) { return false; }
        }

        public static bool ReadRestriction()
        {
            using (RegistryKey pool = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\WUDF\PoolRestrictions", false))
                return pool?.GetValue("rdpidd.inf#RdpIdd_Install.NT") != null;
        }
    }

    static class HardwareGraphics
    {
        public const string PolicyKey = @"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services";
        public const string ValueName = "bEnumerateHWBeforeSW";

        public static bool Enabled()
        {
            try { return Registry.GetValue(PolicyKey, ValueName, null) is int v && v == 1; }
            catch (Exception) { return false; }
        }
    }

    // setup-state.json: Windows settings as they were before Annex, restored by uninstall (uninstall.ps1 -Admin).
    static class SetupState
    {
        public static void RecordMissing(string path, IDictionary<string, Func<object>> originals)
        {
            var serializer = new JavaScriptSerializer();
            var state = (File.Exists(path) ? serializer.DeserializeObject(File.ReadAllText(path)) as Dictionary<string, object> : null)
                ?? new Dictionary<string, object>(StringComparer.Ordinal);
            bool changed = false;
            foreach (var original in originals) if (!state.ContainsKey(original.Key)) { state[original.Key] = original.Value(); changed = true; }
            if (changed) AtomicFile.WriteAllText(path, serializer.Serialize(state));
        }

        internal static void RestoreValues(string json, Action<string, string, int?> write, Action<bool> sessions)
        {
            var state = new JavaScriptSerializer().DeserializeObject(json) as Dictionary<string, object>;
            if (state == null || !state.TryGetValue("ChildSessions", out var saved) || !(saved is bool enabled))
                throw new InvalidDataException("Missing the original Windows session setting.");
            var settings = new[] {
                ("fDenyTSConnections", DesktopSetup.TerminalServerKey, "fDenyTSConnections"),
                ("DWMFRAMEINTERVAL", DesktopSetup.WinStationsKey, "DWMFRAMEINTERVAL"),
                ("SuppressWhenMinimized", DesktopSetup.ClientKey, "RemoteDesktop_SuppressWhenMinimized"),
                (HardwareGraphics.ValueName, HardwareGraphics.PolicyKey, HardwareGraphics.ValueName)
            };
            foreach (var (key, _, _) in settings)
                if (!state.TryGetValue(key, out var value) || (value != null && !(value is int)))
                    throw new InvalidDataException("Missing or invalid original value for " + key + ".");
            foreach (var (key, path, name) in settings) write(path, name, (int?)state[key]);
            sessions(enabled);
        }

        public static void Restore(string root)
        {
            if (!InstallationIdentity.SameRoot(root, InstallationIdentity.Load()))
                throw new IOException("Run Restore from the registered Annex folder.");
            if (Win32.WTSGetChildSessionId(out uint id) && id != 0 && id != uint.MaxValue)
                throw new IOException("Sign out of the Annex desktop first.");
            string state = Path.Combine(root, "setup-state.json");
            string link = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "annex-helper.lnk");
            if (File.Exists(Path.ChangeExtension(link, ".cmd")))
                throw new IOException("Use the original installer or uninstall script for a script-based installation.");
            if (File.Exists(link) && !(HelperShortcut.Inspect(link, root) is Finding.Ready))
                throw new IOException("Review the existing Annex startup shortcut before restoring settings.");
            RestoreValues(File.ReadAllText(state), (path, name, value) => {
                if (value.HasValue) Registry.SetValue(path, name, value.Value, RegistryValueKind.DWord);
                else {
                    int split = path.IndexOf('\\');
                    var hive = path.StartsWith("HKEY_CURRENT_USER", StringComparison.Ordinal) ? Registry.CurrentUser : Registry.LocalMachine;
                    using var key = hive.OpenSubKey(path.Substring(split + 1), true);
                    key?.DeleteValue(name, false);
                }
            }, enabled => {
                if (!Win32.WTSEnableChildSessions(enabled)) throw new IOException("Could not restore Windows child sessions.");
            });
            foreach (string path in new[] { link, state, InstallationIdentity.RecordPath })
                if (File.Exists(path)) FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
        }

        public static IDictionary<string, Func<object>> NativeOriginals() =>
            new Dictionary<string, Func<object>>(StringComparer.Ordinal) {
                { "fDenyTSConnections", () => Registry.GetValue(DesktopSetup.TerminalServerKey, "fDenyTSConnections", null) },
                { "DWMFRAMEINTERVAL", () => Registry.GetValue(DesktopSetup.WinStationsKey, "DWMFRAMEINTERVAL", null) },
                { "SuppressWhenMinimized", () => Registry.GetValue(DesktopSetup.ClientKey, "RemoteDesktop_SuppressWhenMinimized", null) },
                { "ChildSessions", () => Win32.ChildSessionsEnabled(out bool enabled) ? enabled : throw new IOException("Could not read Windows child session settings.") },
                { HardwareGraphics.ValueName, () => Registry.GetValue(HardwareGraphics.PolicyKey, HardwareGraphics.ValueName, null) },
            };
    }
}
