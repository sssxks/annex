using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Principal;
using Annex.Platform;
using Microsoft.Win32;

namespace Annex.Core
{
    enum Check { Viewer, Helper, Startup, Folder, Sessions, RemoteDesktop, Graphics, FrameInterval, Background, DisplayDriver, GameInput }

    abstract class Finding
    {
        public Check Check { get; }
        public string Status { get; }
        private Finding(Check check, string status) { Check = check; Status = status; }

        public sealed class Ready : Finding { public Ready(Check check, string status) : base(check, status) { } }
        public sealed class Unchecked : Finding { public Unchecked(Check check, string status) : base(check, status) { } }
        public sealed class Unknown : Finding
        {
            public string Reason { get; }
            public Unknown(Check check, string reason) : base(check, "Unknown") { Reason = reason; }
        }
        public sealed class Issue : Finding
        {
            public string Guidance { get; }
            public Issue(Check check, string status, string guidance) : base(check, status) { Guidance = guidance; }
        }
        public sealed class Change : Finding
        {
            public string Expected { get; }
            public bool Optional => Check == Check.Graphics || Check == Check.FrameInterval || Check == Check.Background;
            public bool Admin => Check == Check.GameInput || Check == Check.Sessions || Check == Check.RemoteDesktop || Check == Check.Graphics || Check == Check.FrameInterval;
            public Change(Check check, string status, string expected) : base(check, status) { Expected = expected; }
        }
    }

    sealed class Troubleshooting
    {
        readonly string root, startup, record;
        readonly Func<uint, AgentReply> ping;
        public Troubleshooting(string directory, AgentClient client) : this(directory,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "annex-helper.cmd"),
            InstallationIdentity.RecordPath, id => client.Request(id, new AgentRequest { Command = "PING" })) { }

        internal Troubleshooting(string directory, string startupPath, string installRecord, Func<uint, AgentReply> probe)
        {
            root = InstallationIdentity.Normalize(directory);
            startup = startupPath;
            record = installRecord;
            ping = probe;
        }

        public Finding[] Inspect(uint child) => Enum.GetValues(typeof(Check)).Cast<Check>().Select(c => Inspect(c, child)).ToArray();

        public Finding Inspect(Check check, uint child)
        {
            try {
                switch (check) {
                    case Check.Viewer:
                        return child == 0 ? (Finding)new Finding.Unchecked(check, "Not attached") : new Finding.Ready(check, "Connected");
                    case Check.Helper:
                        if (child == 0) return new Finding.Unchecked(check, "Start desktop to check");
                        var result = ping(child);
                        if (result.Status.Message == "PONG") return new Finding.Ready(check, "Responding");
                        return new Finding.Issue(check, "No reply", result.Status.Message == AgentClient.OutdatedAgent
                            ? "A different helper is running. Save your work before signing out. Check the startup folder below first."
                            : "Check Helper at sign-in first. In the Annex desktop, open File Explorer and type shell:startup in the address bar. Open annex-helper.cmd, then choose Check again.");
                    case Check.GameInput:
                        return HostProtection.Inspect(root);
                    case Check.Startup:
                        return Startup();
                    case Check.Folder:
                        string path = ReadSmallFile(record);
                        return InstallationIdentity.SameRoot(root, path) ? (Finding)new Finding.Ready(check, "Matches")
                            : new Finding.Change(check, path == null ? "Not recorded" : "Different folder", path);
                    case Check.Sessions:
                        if (!Win32.ChildSessionsEnabled(out bool enabled)) return new Finding.Unknown(check, "Windows could not report child session support.");
                        return enabled ? (Finding)new Finding.Ready(check, "Enabled") : new Finding.Change(check, "Disabled", "0");
                    case Check.DisplayDriver:
                        return RdpGraphicsHealth.ReadRestriction()
                            ? (Finding)new Finding.Issue(check, "Restricted", "Windows restricts the remote display driver. Copy diagnostics before changing driver settings.")
                            : new Finding.Ready(check, "No restriction");
                    default:
                        var setting = Setting(check);
                        return Evaluate(check, Registry.GetValue(setting.Path, setting.Name, null));
                }
            } catch (Exception ex) { return new Finding.Unknown(check, ex.Message); }
        }

        static string ReadSmallFile(string path)
        {
            try {
                if (new FileInfo(path).Length > 32768) throw new IOException("Unexpected file size. Review this file manually.");
                return File.ReadAllText(path).Trim();
            } catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        Finding Startup()
        {
            if (AgentStartup.ReadDisabled()) return new Finding.Issue(Check.Startup, "Disabled", AgentStartup.DisabledMessage);
            string script = Path.Combine(root, "scripts", "annex-autostart.ps1");
            if (!File.Exists(script) || !File.Exists(Path.Combine(root, "scripts", "setup.ps1")))
                return new Finding.Issue(Check.Startup, "Scripts missing", "Restore the scripts folder from this Annex installation.");
            string text = ReadSmallFile(startup);
            const string prefix = "@powershell -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"";
            if (string.Equals(text, prefix + script + "\"", StringComparison.OrdinalIgnoreCase))
                return new Finding.Ready(Check.Startup, "Registered");
            if (text != null && (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || text.LastIndexOf('"', text.Length - 2) != prefix.Length - 1
                || !text.EndsWith("\\scripts\\annex-autostart.ps1\"", StringComparison.OrdinalIgnoreCase)
                || text.IndexOfAny(new[] { '\r', '\n' }) >= 0))
                return new Finding.Issue(Check.Startup, "Customized", "Inspect annex-helper.cmd in your Startup folder. Annex will not overwrite a custom command.");
            return new Finding.Change(Check.Startup, text == null ? "Missing" : "Different folder", text);
        }

        static (string Path, string Name, int Target, string Key) Setting(Check check) => check switch {
            Check.RemoteDesktop => (DesktopSetup.TerminalServerKey, "fDenyTSConnections", 0, "fDenyTSConnections"),
            Check.Graphics => (HardwareGraphics.PolicyKey, HardwareGraphics.ValueName, 1, HardwareGraphics.ValueName),
            Check.FrameInterval => (DesktopSetup.WinStationsKey, "DWMFRAMEINTERVAL", 8, "DWMFRAMEINTERVAL"),
            Check.Background => (DesktopSetup.ClientKey, "RemoteDesktop_SuppressWhenMinimized", 2, "SuppressWhenMinimized"),
            _ => throw new ArgumentOutOfRangeException(nameof(check))
        };

        internal static Finding Evaluate(Check check, object value)
        {
            var setting = Setting(check);
            if (value != null && !(value is int)) return new Finding.Unknown(check, "Unexpected registry type. No changes made.");
            string actual = value == null ? "Default" : ((int)value).ToString(CultureInfo.InvariantCulture);
            if (value is int number && number == setting.Target)
                return new Finding.Ready(check, check == Check.FrameInterval ? "8 ms" : "Enabled");
            string status = value == null ? "Default" : check == Check.FrameInterval ? actual + " ms"
                : check == Check.Background ? "Not forced" : "Disabled";
            return new Finding.Change(check, status, actual);
        }

        public static string Report(IEnumerable<Finding> checks) =>
            "Annex / Windows " + Environment.OSVersion.Version + Environment.NewLine +
            string.Join(Environment.NewLine, checks.Select(f => f.Check + " = " + f.Status));

        Finding.Change Current(Check check, string expected)
        {
            if (Inspect(check, 0) is Finding.Change change && change.Expected == expected) return change;
            throw new InvalidOperationException("The setting changed. Check again before applying a fix.");
        }

        public void Apply(Finding.Change change)
        {
            Check check = change.Check;
            Current(check, change.Expected);
            if (check == Check.GameInput) {
                Start(Path.Combine(root, "Annex.exe"), new[] { "-repair", check.ToString(), change.Expected, Win32.CurrentUserSid.Value }, true);
            } else if (check == Check.Folder) {
                InstallationIdentity.Save(record, root);
            } else if (check == Check.Startup) {
                string powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                Start(powershell, new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
                    Path.Combine(root, "scripts", "setup.ps1"), "-HelperOnly" }, false);
            } else {
                string key = check == Check.Sessions ? "ChildSessions" : Setting(check).Key;
                var state = Path.Combine(root, "setup-state.json");
                var original = SetupState.NativeOriginals()[key];
                FileLock.WithLock(state, () => SetupState.RecordMissing(state, new Dictionary<string, Func<object>>(StringComparer.Ordinal) { [key] = original }));
                if (change.Admin) {
                    Start(Path.Combine(root, "Annex.exe"), new[] { "-repair", check.ToString(), change.Expected, Win32.CurrentUserSid.Value }, true);
                } else {
                    Current(check, change.Expected);
                    WriteSetting(check);
                }
            }
            if (!(Inspect(check, 0) is Finding.Ready)) throw new IOException("The new value could not be verified. Check Windows policy and try again.");
        }

        static void Start(string file, string[] args, bool admin)
        {
            var info = new ProcessStartInfo(file, NativeArguments.Join(args)) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden };
            if (admin) info.Verb = "runas";
            using (var process = Process.Start(info)) {
                if (process == null) throw new IOException("Windows did not start the repair.");
                process.WaitForExit();
                if (process.ExitCode != 0) throw new IOException("The repair failed (exit " + process.ExitCode + "). Check permissions and launcher.log.");
            }
        }

        static void WriteSetting(Check check)
        {
            var setting = Setting(check);
            Registry.SetValue(setting.Path, setting.Name, setting.Target, RegistryValueKind.DWord);
        }

        public static int Elevated(string root, string[] args)
        {
            try {
                using (var identity = WindowsIdentity.GetCurrent()) {
                    if (args.Length != 4 || args[3] != identity.User.Value || !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)
                        || !Enum.TryParse(args[1], out Check check) || check.ToString() != args[1]) return 2;
                    if (check == Check.GameInput) {
                        HostProtection.Repair(root, args[2]);
                        return 0;
                    }
                    var diagnostics = new Troubleshooting(root, new AgentClient(root));
                    if (!diagnostics.Current(check, args[2]).Admin) return 2;
                    if (check == Check.Sessions) return Win32.EnableChildSessions() ? 0 : 1;
                    WriteSetting(check);
                    return 0;
                }
            } catch (Exception ex) { AppLog.Write("repair failed: " + ex.Message); return 1; }
        }
    }
}
