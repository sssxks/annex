using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Annex.Platform;
using Annex.Core;

static class HostProfileTests
{
    sealed class Fixture : IDisposable
    {
        readonly TempDir dir = Test.Temp("profile");
        public string Root => dir.Root;
        public HostInstallation Host;
        public Fixture()
        {
            string path = Path.Combine(Root, "Installed host", "sunshine.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, "fixture");
            Host = new HostInstallation(path, HostKind.Sunshine, new HostFileMetadata("Sunshine", "Sunshine", "2026.914.233613", "fixture"), "registry");
        }
        public HostProfile Prepare() => HostProfiles.Prepare(Root, Host, Array.Empty<NetworkPort>());
        public void Dispose() => dir.Dispose();
    }

    sealed class HostFixture : IDisposable
    {
        readonly TempDir dir = Test.Temp("host");
        public string Root => dir.Root;
        public readonly HostConfiguration Config;
        public readonly HostProfile Profile;
        public ProcessInfo[] Processes = Array.Empty<ProcessInfo>();
        public int Starts;
        public Action Launch;
        public HostFixture()
        {
            Config = HostConfiguration.Load(Root);
            Directory.CreateDirectory(Path.GetDirectoryName(Config.ExecutablePath));
            Directory.CreateDirectory(Path.GetDirectoryName(Config.ConfigPath));
            File.WriteAllText(Config.ExecutablePath, "never executed by tests");
            File.WriteAllText(Config.ConfigPath, "port = 48989\ncapture = wgc\n");
            var host = new HostInstallation(Config.ExecutablePath, HostKind.Sunshine, new HostFileMetadata("Sunshine", "Sunshine", "2026.1", "fixture"), "managed");
            Profile = HostProfiles.Prepare(Root, host, Array.Empty<NetworkPort>());
            Launch = () => { Interlocked.Increment(ref Starts); Processes = new[] { new ProcessInfo(7, Config.ExecutablePath, false, 42, 123, Config.ConfigPath) }; };
        }
        public HostController Controller() => new HostController(Profile, 7, () => Processes, () => { Launch(); return new HostLaunchReceipt(42, 123, Profile.Identity); });
        public void Dispose() => dir.Dispose();
    }

    public static void Run(Action<string, Action> check)
    {
        check("host port parser handles defaults, comments, boundaries, and rejects invalid entries", delegate {
            Test.Assert(HostConfiguration.ParsePort("capture = wgc") == 47989, "wrong default");
            Test.Assert(HostConfiguration.ParsePort("# port = 47989\n port = 48989 # child\n") == 48989, "wrong managed port");
            Test.Assert(HostConfiguration.ParsePort("port=6") == 6 && HostConfiguration.ParsePort("port=65514") == 65514, "valid boundary rejected");
            foreach (string bad in new[] { "port=0", "port=5", "port=65515", "port=-1", "port=+48989", "port=abc", "port=", "port 48989", "port=999999999999", "port=48989\nport=50000" })
                Test.Assert(Test.Refused<InvalidDataException>(() => HostConfiguration.ParsePort(bad)), "invalid port accepted: " + bad);
        });
        check("game input repair accepts generated profiles and refuses custom commands and unrelated files", delegate {
            using (var f = new Fixture()) {
                Finding Inspect() => HostProtection.InspectProfile(f.Root, f.Host);
                Test.Assert(Inspect() is Finding.Change missing && missing.Admin, "new profile has no setup action");
                var profile = f.Prepare();
                Test.Assert(Inspect() is Finding.Change writable && writable.Admin, "generated profile not repairable");
                string beforePairing = ((Finding.Change)Inspect()).Expected;
                File.WriteAllText(Path.Combine(profile.DataDirectory, "sunshine_state.json"), "{}");
                Test.Assert(((Finding.Change)Inspect()).Expected != beforePairing, "stale approval survived a pairing change");
                string apps = Path.Combine(profile.DataDirectory, "apps.json");
                File.WriteAllText(apps, @"{""apps"":[{""image-path"":""desktop.png"",""name"":""Desktop"",""uuid"":""216D5A22-FCC6-EB04-CD1D-8F1D73B4C0AE""}],""env"":{},""version"":2}");
                Test.Assert(Inspect() is Finding.Change, "Apollo Desktop profile not repairable");
                File.WriteAllText(apps, @"{""apps"":[{""name"":""Desktop"",""cmd"":""custom""}]}");
                Test.Assert(Test.Refused<IOException>(() => Inspect()), "custom app approved");
                File.WriteAllText(apps, HostProfiles.DefaultApps);
                string config = File.ReadAllText(profile.ConfigPath);
                File.AppendAllText(profile.ConfigPath, "prep_cmd = custom");
                Test.Assert(Test.Refused<IOException>(() => Inspect()), "custom config approved");
                File.WriteAllText(profile.ConfigPath, config);
                File.WriteAllText(Path.Combine(profile.DataDirectory, "other"), "private");
                Test.Assert(Test.Refused<IOException>(() => Inspect()), "unexpected file approved");
            }
        });
        check("hosts and configs the user can modify are never elevated and held files cannot be swapped", delegate {
            using (var dir = Test.Temp("elevation")) {
                string exe = Path.Combine(dir, "Sunshine", "sunshine.exe"), conf = Path.Combine(dir, "Sunshine", "config", "sunshine.conf");
                Directory.CreateDirectory(Path.GetDirectoryName(conf)); File.WriteAllText(exe, "host"); File.WriteAllText(conf, "port = 48989");
                Test.Assert(!ElevationPolicy.IsProtectedFile(exe) && !ElevationPolicy.IsProtectedFolder(dir), "user-owned files counted as protected");
                Test.Assert(!ElevationPolicy.CanElevate(exe, conf) && !ElevationPolicy.CanElevate(Path.Combine(dir, "missing.exe"), conf), "user-writable or missing host elevated");

                using (var held = ElevationPolicy.Hold(exe, conf)) {
                    Test.Assert(held != null, "files not held");
                    foreach (Action swap in new Action[] {
                        () => File.Move(exe, exe + ".old"), () => File.Move(conf, conf + ".old"),
                        () => Directory.Move(Path.GetDirectoryName(conf), Path.GetDirectoryName(conf) + "-old"),
                        () => Directory.Move(Path.Combine(dir, "Sunshine"), Path.Combine(dir, "Other"))
                    }) Test.Assert(Test.Refused<IOException, UnauthorizedAccessException>(swap), "a held path could be renamed");
                    using (new FileStream(exe, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { }
                }
                Directory.Move(Path.Combine(dir, "Sunshine"), Path.Combine(dir, "Other"));
                Test.Assert(ElevationPolicy.Hold(exe, conf) == null, "missing files reported as held");
            }
        });
        check("child profile isolates state, preserves managed upgrades, and expires identity on binary upgrade", delegate {
            using (var f = new Fixture()) {
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(f.Host.ExecutablePath), "sunshine.conf"), "global_prep_cmd = secret-main-command");
                var p = f.Prepare(); string text = File.ReadAllText(p.ConfigPath);
                foreach (string key in new[] { "file_state", "credentials_file", "pkey", "cert", "file_apps", "log_path" })
                    Test.Assert(text.Contains(key + " = " + p.DataDirectory), "path not isolated: " + key);
                Test.Assert(!text.Contains("secret-main-command") && !HostController.SamePath(p.DataDirectory, Path.GetDirectoryName(f.Host.ExecutablePath)), "main config reused");
                Test.Assert(p.Arguments.Length == 1 && p.Arguments[0] == p.ConfigPath, "custom config not first native argument");
                Test.Assert(HostProfiles.Prepare(f.Root, f.Host, HostPorts.Family(p.BasePort)).BasePort == p.BasePort, "running profile port silently reassigned");

                f.Host = new HostInstallation(f.Host.ExecutablePath, HostKind.Sunshine, new HostFileMetadata("Sunshine", "Sunshine", "2027.1", "new"), "registry");
                var updated = f.Prepare();
                Test.Assert(p.DataDirectory == updated.DataDirectory && p.Identity != updated.Identity, "upgrade lost data or retained old approval");
            }
            using (var f = new Fixture()) {
                var c = HostConfiguration.Load(f.Root); Directory.CreateDirectory(Path.GetDirectoryName(c.ConfigPath)); File.WriteAllText(c.ExecutablePath, "fixture");
                const string original = "# user settings\r\nport = 50123\r\ncapture = wgc\r\n"; File.WriteAllText(c.ConfigPath, original);
                string pairs = Path.Combine(Path.GetDirectoryName(c.ConfigPath), "sunshine_state.json"); File.WriteAllText(pairs, "paired-device-fixture");
                f.Host = new HostInstallation(c.ExecutablePath, HostKind.Sunshine, new HostFileMetadata("Sunshine", "Sunshine", "2026.914.233613", "x"), "managed");
                var p = f.Prepare();
                Test.Assert(p.ConfigPath == c.ConfigPath && p.BasePort == 50123, "legacy profile moved or port changed");
                Test.Assert(File.ReadAllText(c.ConfigPath) == original && File.ReadAllText(pairs) == "paired-device-fixture", "config/pairings overwritten");
            }
        });
        check("invalid, locked, unverified, or VibePollo profiles are explicit errors", delegate {
            using (var f = new Fixture()) {
                var p = f.Prepare(); File.WriteAllText(p.ConfigPath, "port = garbage");
                Test.Assert(Test.Refused<InvalidDataException>(() => f.Prepare()), "malformed config replaced");
                using (new FileStream(p.ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    Test.Assert(Test.Refused<IOException>(() => f.Prepare()), "unreadable config hidden");

                f.Host = new HostInstallation(f.Host.ExecutablePath, HostKind.Apollo, new HostFileMetadata("Apollo", "Apollo", "0.4.0", "x"), "registry");
                string apolloText = File.ReadAllText(f.Prepare().ConfigPath);
                Test.Assert(apolloText.Contains("isolated_virtual_display_option = disabled") && !apolloText.Contains("virtual_display_mode"), "unverified Apollo flag emitted");

                f.Host = new HostInstallation(f.Host.ExecutablePath, HostKind.Sunshine, new HostFileMetadata("Sunshine", "Sunshine", "", "x"), "registry");
                Test.Assert(Test.Refused<NotSupportedException>(() => f.Prepare()), "unknown build silently supported");

                f.Host = new HostInstallation(f.Host.ExecutablePath, HostKind.VibePollo, new HostFileMetadata("VibePollo", "VibePollo", "1.0", "x"), "registry");
                Test.Assert(Test.Refused<NotSupportedException>(() => f.Prepare()), "unsafe VibePollo fork silently launched");
            }
        });
        check("port collision family, exhaustion, overflow, and native IPv4/IPv6 listener ownership work", delegate {
            foreach (var member in HostPorts.Family(48989)) Test.Assert(HostPorts.FindAvailable(new[] { member }, 48989, 49050) != 48989, "collision missed: " + member.Port);
            Test.Assert(HostPorts.Family(48989).Length == 7 && HostPorts.FindAvailable(new[] { new NetworkPort(false, 48984) }, 48989, 49050) == 48989, "family or TCP/UDP mismatch");
            Test.Assert(Test.Refused<IOException>(() => HostPorts.FindAvailable(HostPorts.Family(48989), 48989, 48989)), "exhaustion guessed port");
            foreach (int port in new[] { 0, 1028, 65515, int.MaxValue }) Test.Assert(Test.Refused<ArgumentOutOfRangeException>(() => HostPorts.Family(port)), "invalid family accepted");

            int selfPid = Process.GetCurrentProcess().Id;
            foreach (IPAddress address in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback }) {
                if (address.AddressFamily == AddressFamily.InterNetworkV6 && !Socket.OSSupportsIPv6) continue;
                var listener = new TcpListener(address, 0); listener.Start();
                try {
                    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    Test.Assert(HostPorts.Occupied().Any(p => p.Tcp && p.Port == port), "listener address family omitted");
                    Test.Assert(TcpListeners.OwnerOf(port) == selfPid, "listener owner PID not found for " + address);
                } finally { listener.Stop(); }
            }
        });
        check("profile controller verifies path, session, config, web readiness, and denied inspection", delegate {
            using (var f = new Fixture()) {
                var p = f.Prepare();
                foreach (string config in new[] { null, Path.Combine(f.Root, "other.conf") }) {
                    var bad = new HostController(p, 7, () => new[] { new ProcessInfo(7, p.Installation.ExecutablePath, false, 42, 123, config) }, () => throw new Exception("must not launch"));
                    Test.Assert(bad.GetStatus().State == HostState.Unknown && bad.GetStatus().BasePort == 0 && bad.RequestStart().State == HostState.Unknown, "unverified config advertised");
                }
                ProcessInfo[] processes = { new ProcessInfo(1, p.Installation.ExecutablePath, false, 42, 123, p.ConfigPath) };
                var host = new HostController(p, 7, () => processes, () => throw new Exception("unused"));
                Test.Assert(host.GetStatus().State == HostState.Stopped, "console accepted");
                processes = new[] { new ProcessInfo(7, Path.Combine(f.Root, "other.exe"), false, 42, 123, p.ConfigPath) };
                Test.Assert(host.GetStatus().State == HostState.Stopped, "wrong executable accepted");
                processes = new[] { new ProcessInfo(7, p.Installation.ExecutablePath.ToUpperInvariant(), false, 42, 123, p.ConfigPath) };
                Test.Assert(host.GetStatus().State == HostState.Running && host.GetStatus().BasePort == p.BasePort, "verified config not accepted");
                var ready = HostController.WebReady; HostController.WebReady = _ => false;
                try {
                    var launching = new HostController(p, 7, () => new[] { new ProcessInfo(7, p.Installation.ExecutablePath, false, 43, DateTime.UtcNow.Ticks, p.ConfigPath) }, () => throw new Exception("unused"));
                    Test.Assert(launching.GetStatus().State == HostState.Starting && host.GetStatus().State == HostState.Error, "web UI readiness state wrong");
                } finally { HostController.WebReady = ready; }
            }
            using (var f = new HostFixture()) {
                Test.Assert(f.Controller().GetStatus().State == HostState.Stopped, "not stopped");
                f.Processes = new[] { new ProcessInfo(1, null, true) };
                Test.Assert(f.Controller().GetStatus().State == HostState.Stopped, "other-session denied blocked this session");
                f.Processes = new[] { new ProcessInfo(7, null, true) };
                var denied = f.Controller();
                Test.Assert(denied.GetStatus().State == HostState.Unknown, "inaccessible host treated as stopped");
                denied.RequestStart(); Test.Assert(f.Starts == 0, "host started despite denied inspection");
            }
        });
        check("missing or invalid host files never launch and concurrent/canceled/failed launches behave safely", delegate {
            using (var f = new HostFixture()) {
                File.Delete(f.Config.ExecutablePath);
                Test.Assert(f.Controller().RequestStart().State == HostState.Missing && f.Starts == 0, "missing exe started");
            }
            using (var f = new HostFixture()) {
                File.Delete(f.Config.ConfigPath);
                Test.Assert(f.Controller().RequestStart().State == HostState.Missing && f.Starts == 0, "missing config started");
            }
            using (var f = new HostFixture()) {
                File.WriteAllText(f.Config.ConfigPath, "port = 65535");
                HostSnapshot status = f.Controller().RequestStart();
                Test.Assert(status.State == HostState.Error && status.BasePort == 0 && f.Starts == 0, "invalid config started");
            }
            using (var f = new HostFixture()) {
                var host = f.Controller(); host.RequestStart();
                Test.Assert(SpinWait.SpinUntil(() => host.GetStatus().State == HostState.Running && !host.StartInProgress, 3000), "host did not start");
                host.RequestStart(); Test.Assert(f.Starts == 1, "running host launched twice");
            }
            using (var f = new HostFixture()) using (var entered = new ManualResetEvent(false)) using (var release = new ManualResetEvent(false)) {
                f.Launch = () => { Interlocked.Increment(ref f.Starts); entered.Set(); release.WaitOne(); f.Processes = new[] { new ProcessInfo(7, f.Config.ExecutablePath, false, 42, 123, f.Config.ConfigPath) }; };
                var host = f.Controller(); host.RequestStart(); Test.Assert(entered.WaitOne(3000), "launch worker did not start");
                try {
                    Parallel.For(0, 10, _ => Test.Assert(host.RequestStart().State == HostState.Starting, "delayed launch not in progress"));
                    Test.Assert(f.Starts == 1, "duplicate start during pending elevation");
                } finally { release.Set(); }
                Test.Assert(SpinWait.SpinUntil(() => host.GetStatus().State == HostState.Running && !host.StartInProgress, 3000), "worker did not finish");
            }
            using (var f = new HostFixture()) {
                f.Launch = () => { Interlocked.Increment(ref f.Starts); throw new Win32Exception(1223); };
                var host = f.Controller(); host.RequestStart();
                Test.Assert(SpinWait.SpinUntil(() => host.GetStatus().State == HostState.Error, 3000) && host.GetStatus().Message.IndexOf("cancel", StringComparison.OrdinalIgnoreCase) >= 0, "cancellation not reported");
                f.Launch = () => { Interlocked.Increment(ref f.Starts); f.Processes = new[] { new ProcessInfo(7, f.Config.ExecutablePath, false, 42, 123, f.Config.ConfigPath) }; };
                host.RequestStart();
                Test.Assert(SpinWait.SpinUntil(() => host.GetStatus().State == HostState.Running && !host.StartInProgress, 3000) && f.Starts == 2, "retry did not recover");
            }
            using (var f = new HostFixture()) {
                f.Launch = () => throw new IOException("address already in use");
                var host = f.Controller(); host.RequestStart();
                Test.Assert(SpinWait.SpinUntil(() => host.GetStatus().State == HostState.Error, 3000) && host.GetStatus().Message.Contains("address already in use"), "failure reason lost");
            }
        });
        check("owned launch receipt survives restart and web edits but rejects PID reuse and port edits", delegate {
            var listener = HostController.ListenerProcess;
            using (var f = new Fixture()) {
                try {
                    var p = f.Prepare(); ProcessInfo[] processes = Array.Empty<ProcessInfo>();
                    HostController.ListenerProcess = _ => 0;
                    var host = new HostController(p, 7, () => processes, () => { processes = new[] { new ProcessInfo(7, p.Installation.ExecutablePath, false, 42, 123, null) }; return new HostLaunchReceipt(42, 123, p.Identity); });
                    host.RequestStart(); Test.Assert(SpinWait.SpinUntil(() => host.GetStatus().State == HostState.Running && !host.StartInProgress, 3000), "owned launch not verified");

                    File.AppendAllText(p.ConfigPath, "\nmin_log_level = info\n"); // web UI saved a non-port setting
                    var rebuilt = new HostController(f.Prepare(), 7, () => processes, () => throw new Exception("must not launch"));
                    Test.Assert(rebuilt.GetStatus().State == HostState.Running, "receipt or saved settings lost across restart");

                    processes = new[] { new ProcessInfo(7, p.Installation.ExecutablePath, false, 42, 123, Path.Combine(f.Root, "different.conf")) };
                    Test.Assert(rebuilt.GetStatus().State == HostState.Unknown, "receipt overrode different config");
                    processes = new[] { new ProcessInfo(7, p.Installation.ExecutablePath, false, 42, 456, null) };
                    Test.Assert(rebuilt.GetStatus().State == HostState.Unknown, "PID reuse accepted");

                    // Restarted by web UI Apply (new PID): recognised only when owning this profile's web port.
                    processes = new[] { new ProcessInfo(7, p.Installation.ExecutablePath, false, 77, 999, null) };
                    Test.Assert(rebuilt.GetStatus().State == HostState.Unknown, "unrelated process accepted without proof");
                    HostController.ListenerProcess = port => port == p.BasePort + 1 ? 77 : 0;
                    Test.Assert(rebuilt.GetStatus().State == HostState.Running, "restarted host serving profile port not recognised");
                    HostController.ListenerProcess = port => port == p.BasePort + 1 ? 55 : 0;
                    Test.Assert(rebuilt.GetStatus().State == HostState.Unknown, "port owned by another process accepted");

                    HostController.ListenerProcess = _ => 0;
                    processes = new[] { new ProcessInfo(7, p.Installation.ExecutablePath, false, 42, 123, null) };
                    File.AppendAllText(p.ConfigPath, "\nport = 50000");
                    Test.Assert(rebuilt.GetStatus().State != HostState.Running, "edited launch port accepted");
                } finally { HostController.ListenerProcess = listener; }
            }
        });
        check("a host stalled after Apply on its web page can be replaced and never-ready hosts time out", delegate {
            using (var f = new Fixture()) {
                var web = HostController.WebReady; var now = HostController.UtcNow; var listener = HostController.ListenerProcess; var end = HostController.EndStalled;
                var ended = new List<int>(); HostController.EndStalled = old => ended.Add(old.ProcessId);
                try {
                    var p = f.Prepare();
                    DateTime clock = new DateTime(2026, 11, 24, 10, 0, 0, DateTimeKind.Utc); HostController.UtcNow = () => clock;
                    bool ready = false; HostController.WebReady = _ => ready; HostController.ListenerProcess = _ => 0;
                    ProcessInfo[] processes = Array.Empty<ProcessInfo>(); int launches = 0;
                    using (var release = new ManualResetEvent(true)) {
                        var host = new HostController(p, 7, () => processes, () => {
                            launches++; int pid = 40 + launches; long ticks = clock.Ticks + launches;
                            processes = processes.Concat(new[] { new ProcessInfo(7, p.Installation.ExecutablePath, false, pid, ticks, null) }).ToArray();
                            release.WaitOne(); return new HostLaunchReceipt(pid, ticks, p.Identity);
                        });
                        host.RequestStart(); Test.Assert(SpinWait.SpinUntil(() => !host.StartInProgress, 3000), "launch did not finish");
                        Test.Assert(host.GetStatus().State == HostState.Starting, "slow first start not starting");
                        clock = clock.AddSeconds(60); ready = true; Test.Assert(host.GetStatus().State == HostState.Running, "host not running");
                        ready = false; // Apply closed web UI
                        var stuck = host.GetStatus();
                        Test.Assert(stuck.State == HostState.Error && stuck.Message.Contains("Apply") && LauncherPolicy.CanStartHost(stuck, true), "stalled host blocked Start");
                        release.Reset(); host.RequestStart();
                        Test.Assert(SpinWait.SpinUntil(() => launches == 2, 3000) && host.GetStatus().State == HostState.Starting, "replacement not starting");
                        release.Set(); Test.Assert(SpinWait.SpinUntil(() => !host.StartInProgress, 3000), "relaunch did not finish");
                        ready = true;
                        Test.Assert(host.GetStatus().State == HostState.Running && ended.Count == 1 && ended[0] == 41, "replacement or stalled cleanup failed");

                        processes = processes.Where(x => x.ProcessId == 41).ToArray();
                        var rebuilt = new HostController(p, 7, () => processes, () => throw new Exception("must not launch"));
                        Test.Assert(rebuilt.GetStatus().State == HostState.Error && LauncherPolicy.CanStartHost(rebuilt.GetStatus(), true), "leftover stalled host hid retry");
                        processes = Array.Empty<ProcessInfo>(); ready = false;
                        Test.Assert(host.GetStatus().State == HostState.Stopped, "exited host not stopped");

                        processes = new[] { new ProcessInfo(7, p.Installation.ExecutablePath, false, 90, clock.Ticks, null) };
                        var fresh = new HostController(p, 7, () => processes, () => throw new Exception("must not launch"));
                        HostController.ListenerProcess = _ => 90;
                        Test.Assert(fresh.GetStatus().State == HostState.Starting, "fresh host declared stalled too early");
                        clock = clock.Add(HostController.StallAfter).AddSeconds(1);
                        Test.Assert(fresh.GetStatus().State == HostState.Error, "never-ready host blocks Start forever");
                    }
                } finally { HostController.WebReady = web; HostController.UtcNow = now; HostController.ListenerProcess = listener; HostController.EndStalled = end; }
            }
        });
    }
}
