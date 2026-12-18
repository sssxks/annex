using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Windows.Forms;
using Microsoft.Win32;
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
        public const string RecordPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Annex";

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
            using var key = Registry.CurrentUser.OpenSubKey(path);
            string root = key?.GetValue("InstallLocation") as string;
            if (string.IsNullOrEmpty(root)) return null;
            try { return Normalize(root); }
            catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is NotSupportedException) { return null; }
        }

        public static void Save(string path, string root)
        {
            root = Normalize(root);
            string exe = Path.Combine(root, "Annex.exe");
            if (!File.Exists(exe)) throw new IOException("Annex.exe is missing from the installation folder.");
            using var key = Registry.CurrentUser.CreateSubKey(path);
            key.SetValue("DisplayName", "Annex");
            key.SetValue("DisplayIcon", "\"" + exe + "\",0");
            key.SetValue("InstallLocation", root);
            key.SetValue("UninstallString", "\"" + exe + "\" --uninstall");
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }

        public static void Remove(string path, string root)
        {
            if (!SameRoot(root, Load(path))) throw new IOException("The registered Annex folder changed.");
            Registry.CurrentUser.DeleteSubKey(path);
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
                foreach (var check in WindowsSettings.Dwords) {
                    var setting = WindowsSettings.Setting(check);
                    actions.WriteRegistryDword(setting.Path, setting.Name, setting.Target);
                }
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
                    if (expectedUser != null) return 1;
                    try {
                        using (var process = Process.Start(new ProcessStartInfo(Application.ExecutablePath, (restore ? "-restore-windows " : "-setup ") + sid) { UseShellExecute = true, Verb = "runas", WorkingDirectory = root })) {
                            if (process == null) return 1;
                            process.WaitForExit();
                            return process.ExitCode;
                        }
                    } catch (Exception ex) { AppLog.Write("setup elevation failed: " + ex.Message); return 1; }
                }
            }
            try {
                if (restore) {
                    WindowsSettings.Restore(root);
                    return 0;
                }
                var plan = Create(root);
                WindowsSettings.Record(plan.InstallRoot);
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

}
