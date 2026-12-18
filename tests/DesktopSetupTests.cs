using System;
using System.Collections.Generic;
using System.IO;
using Annex.Core;

static class DesktopSetupTests
{
    sealed class Actions : IDesktopSetupActions
    {
        public bool Enabled = true, FailRegistry;
        public string Registered;
        public readonly Dictionary<string, int> Registry = new Dictionary<string, int>(StringComparer.Ordinal);
        public bool EnableChildSessions() => Enabled;
        public void WriteRegistryDword(string path, string name, int value)
        {
            if (FailRegistry) throw new IOException("fixture registry failure");
            Registry[path + "\\" + name] = value;
        }
        public void WriteInstallationRecord(string root) => Registered = root;
    }

    public static void Run(Action<string, Action> check)
    {
        using (var root = Test.Temp("setup")) {
            string install = Path.Combine(root, "installed & 100% ' λ");
            Directory.CreateDirectory(install);
            File.WriteAllText(Path.Combine(install, "Annex.exe"), "not executed");

            check("Troubleshooting classifies defaults, blocks unknown writes and redacts diagnostic details", delegate {
                var policy = Troubleshooting.Evaluate(Check.Graphics, null) as Finding.Change;
                Test.Assert(policy != null && policy.Optional && policy.Admin && policy.Status == "Default", "default graphics policy treated as broken");
                Test.Assert(Troubleshooting.Evaluate(Check.FrameInterval, "invalid") is Finding.Unknown
                    && Troubleshooting.Evaluate(Check.Background, 2) is Finding.Ready, "invalid or ready setting offered a fix");
                var disabled = Troubleshooting.Evaluate(Check.RemoteDesktop, 1) as Finding.Change;
                Test.Assert(disabled != null && !disabled.Optional && disabled.Admin, "machine change not identified");
                string report = Troubleshooting.Report(new Finding[] { new Finding.Unknown(Check.Helper, "private"), new Finding.Change(Check.Folder, "Different folder", "private") });
                Test.Assert(!report.Contains("private") && report.Contains("Unknown"), "report exposed local details");
            });
            check("Troubleshooting only probes a connected helper and refuses stale installation changes", delegate {
                string path = Path.Combine(root, "record.txt");
                int pings = 0;
                var checks = new Troubleshooting(install, Path.Combine(root, "startup.lnk"), path, id => {
                    pings++;
                    return new AgentReply { Status = new HostSnapshot(HostState.Waiting, "PONG", 0) };
                });
                Test.Assert(checks.Inspect(Check.Helper, 0) is Finding.Unchecked && pings == 0, "probed detached helper");
                Test.Assert(checks.Inspect(Check.Helper, 7) is Finding.Ready && pings == 1, "live helper not detected");
                var registration = checks.Inspect(Check.Startup, 0);
                Test.Assert(registration is Finding.Change, registration.Status);
                checks.Apply((Finding.Change)registration);
                Test.Assert(checks.Inspect(Check.Startup, 0) is Finding.Ready && File.Exists(Path.Combine(root, "startup.lnk")), "standalone helper registration failed");
                var moved = new Troubleshooting(root, Path.Combine(root, "startup.lnk"), path, _ => null);
                var replacement = moved.Inspect(Check.Startup, 0) as Finding.Change;
                Test.Assert(replacement != null && replacement.Status == "Different folder", "wrong shortcut target accepted");
                File.WriteAllText(Path.Combine(root, "Annex.exe"), "not executed");
                moved.Apply(replacement);
                Test.Assert(moved.Inspect(Check.Startup, 0) is Finding.Ready && checks.Inspect(Check.Startup, 0) is Finding.Change,
                    "repair did not update the shortcut target");
                var missing = (Finding.Change)checks.Inspect(Check.Folder, 0);
                Test.Assert(!File.Exists(path), "inspection modified installation");
                File.WriteAllText(path, "changed");
                Test.Assert(Test.Refused<InvalidOperationException>(() => checks.Apply(missing)) && File.ReadAllText(path) == "changed", "stale repair changed folder");
                checks.Apply((Finding.Change)checks.Inspect(Check.Folder, 0));
                Test.Assert(checks.Inspect(Check.Folder, 0) is Finding.Ready, "new installation not verified");
            });
            check("desktop setup works without a streaming host and enables hardware graphics", delegate {
                var actions = new Actions();
                var result = DesktopSetup.Apply(DesktopSetup.Create(install), actions);
                Test.Assert(result.Success, result.Message);
                Test.Assert(actions.Registered == install && !Directory.Exists(Path.Combine(install, "Sunshine")), "wrong registration or mandatory host");
                Test.Assert(actions.Registry[@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Terminal Server\fDenyTSConnections"] == 0, "RDP setup omitted");
                Test.Assert(actions.Registry[@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\DWMFRAMEINTERVAL"] == 8, "compositor setting omitted");
                Test.Assert(actions.Registry[@"HKEY_CURRENT_USER\Software\Microsoft\Terminal Server Client\RemoteDesktop_SuppressWhenMinimized"] == 2, "minimized rendering omitted");
                Test.Assert(actions.Registry[HardwareGraphics.PolicyKey + "\\" + HardwareGraphics.ValueName] == 1, "hardware graphics policy not applied");
            });
            check("failed native enable or registry write never registers a usable installation", delegate {
                var failedEnable = new Actions { Enabled = false };
                Test.Assert(!DesktopSetup.Apply(DesktopSetup.Create(install), failedEnable).Success && failedEnable.Registered == null && failedEnable.Registry.Count == 0, "failed enable looked successful");
                var failedReg = new Actions { FailRegistry = true };
                var regResult = DesktopSetup.Apply(DesktopSetup.Create(install), failedReg);
                Test.Assert(!regResult.Success && regResult.Message.Contains("fixture registry failure") && failedReg.Registered == null, "partial failure hidden");
                Test.Assert(Test.Refused<IOException>(() => DesktopSetup.Create(Path.Combine(root, "absent"))), "nonexistent install accepted");
            });
            check("installation record validates, canonicalizes, and compares folder paths", delegate {
                string record = Path.Combine(root, "record", "installation.txt");
                InstallationIdentity.Save(record, install + Path.DirectorySeparatorChar);
                Test.Assert(InstallationIdentity.Load(record) == install, "installation path did not round trip");
                File.WriteAllText(record, "not an absolute installation path");
                Test.Assert(InstallationIdentity.Load(record) == null, "corrupt registration accepted");
                Test.Assert(InstallationIdentity.SameRoot(install, install.ToUpperInvariant() + Path.DirectorySeparatorChar), "casing/slash broke equality");
                Test.Assert(!InstallationIdentity.SameRoot(install, Path.Combine(root, "other")) && !InstallationIdentity.SameRoot(install, "relative"), "wrong folder accepted");
            });
            check("Sunshine rejects unverified downloads and preserves an existing installation", delegate {
                using var data = new MemoryStream(new byte[] { 1, 2, 3 });
                Test.Assert(Test.Refused<InvalidDataException>(() => SunshineInstaller.Verify(data, new string('0', 64))), "accepted wrong digest");
                Test.Assert(Test.Refused<InvalidDataException>(() => SunshineInstaller.Select("{\"assets\":[{\"name\":\"test\"}]}", "test")), "accepted missing digest");
                string exe = HostConfiguration.Load(install).ExecutablePath;
                Directory.CreateDirectory(Path.GetDirectoryName(exe));
                File.WriteAllText(exe, "existing");
                Test.Assert(Test.Refused<IOException>(() => SunshineInstaller.Install(install, null, null, default).GetAwaiter().GetResult())
                    && File.ReadAllText(exe) == "existing", "existing host modified");
            });
            check("Restore validates the whole snapshot before changing Windows and removes originally absent values", delegate {
                int writes = 0;
                bool sessions = true;
                void Write(string key, string name, int? value) {
                    writes++;
                    if (name == "DWMFRAMEINTERVAL") Test.Assert(!value.HasValue, "missing value became zero");
                }
                Test.Assert(Test.Refused<InvalidDataException>(() => SetupState.RestoreValues("{\"ChildSessions\":false}", Write, v => sessions = v))
                    && writes == 0 && sessions, "partial snapshot changed settings");
                SetupState.RestoreValues("{\"ChildSessions\":false,\"fDenyTSConnections\":1,\"DWMFRAMEINTERVAL\":null,\"SuppressWhenMinimized\":2,\"bEnumerateHWBeforeSW\":0}", Write, v => sessions = v);
                Test.Assert(writes == 4 && !sessions, "restore did not apply all original settings");
            });
            check("setup state records each original value once and keeps earlier ones", delegate {
                string path = Path.Combine(root, "setup-state.json");
                File.WriteAllText(path, "{\"fDenyTSConnections\":1,\"RemoteDesktopRulesEnabled\":[\"RemoteDesktop-UserMode-In-TCP\"]}");
                SetupState.RecordMissing(path, new Dictionary<string, Func<object>>(StringComparer.Ordinal) {
                    { "fDenyTSConnections", () => 0 }, { "bEnumerateHWBeforeSW", () => null }, { "ChildSessions", () => false }
                });
                var state = (Dictionary<string, object>)new System.Web.Script.Serialization.JavaScriptSerializer().DeserializeObject(File.ReadAllText(path));
                Test.Assert((int)state["fDenyTSConnections"] == 1, "original value overwritten");
                Test.Assert(state.ContainsKey("bEnumerateHWBeforeSW") && state["bEnumerateHWBeforeSW"] == null, "absent original not recorded");
                Test.Assert((bool)state["ChildSessions"] == false && state.ContainsKey("RemoteDesktopRulesEnabled"), "values lost");
                File.Delete(path);
                SetupState.RecordMissing(path, new Dictionary<string, Func<object>>(StringComparer.Ordinal) { { "DWMFRAMEINTERVAL", () => 15 } });
                Test.Assert(File.ReadAllText(path).Contains("\"DWMFRAMEINTERVAL\":15"), "first Setup / repair recorded nothing");
            });
        }
    }
}
