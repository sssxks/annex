using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Annex.Platform;
using Annex.Core;
using Annex.Hud;
using Annex.App;

static class ChildAppTests
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CommandLineToArgvW(string command, out int count);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr memory);
    static void Assert(bool value, string message) { if (!value) throw new Exception(message); }
    static bool Refused(Action action) { try { action(); return false; } catch (ArgumentException) { return true; } catch (IOException) { return true; } }
    public static void Run(Action<string, Action> check) {
        check("launch feedback survives the helper wire format without classifying text", delegate {
            foreach (AppLaunchState state in Enum.GetValues(typeof(AppLaunchState))) {
                var reply = new AgentReply();
                reply.SetLaunchResult(new AppLaunchResult(state, "identical message"));
                var decoded = AgentCodec.DecodeReply(AgentCodec.Encode(reply));
                bool blocked = state == AppLaunchState.OtherSession || state == AppLaunchState.InspectionDenied || state == AppLaunchState.Failed;
                Assert(decoded.AppDiagnostic == (blocked ? "identical message" : ""), "wrong notification for " + state);
                Assert(blocked || decoded.Status.Message == "identical message", "lost picker detail for " + state);
            }
        });
        check("native arguments round trip spaces Unicode quotes and final backslashes", delegate {
            string[] expected = { "", "a b", "日本語 & %PATH%", "a\"b", @"C:\directory with spaces\", "back\\\\\"quote" };
            int count; IntPtr memory = CommandLineToArgvW("app.exe " + NativeArguments.Join(expected), out count);
            try { Assert(memory != IntPtr.Zero && count == expected.Length + 1, "wrong argument count"); for (int i = 0; i < expected.Length; i++) Assert(Marshal.PtrToStringUni(Marshal.ReadIntPtr(memory, (i + 1) * IntPtr.Size)) == expected[i], "argument changed: " + i); }
            finally { if (memory != IntPtr.Zero) LocalFree(memory); }
        });
        string root = Path.Combine(Path.GetTempPath(), "annex-apps-" + Guid.NewGuid().ToString("N"));
        check("child browsers and VS Code use stable independent profiles aligned with VSCODE_APPDATA", delegate {
            Directory.CreateDirectory(root);
            try {
                foreach (AppKind kind in new[] { AppKind.Chrome, AppKind.Edge }) {
                    string exe = Path.Combine(root, kind + ".exe"); File.WriteAllText(exe, "fixture"); var app = new App(exe, kind);
                    var first = AppLauncher.Build(app, root); var second = AppLauncher.Build(app, root);
                    Assert(first.Arguments.SequenceEqual(second.Arguments, StringComparer.Ordinal) && first.Arguments.Length == 1 && first.Arguments[0] == "--user-data-dir=" + Path.Combine(root, "Annex", kind + "-Child"), "wrong or unstable child profile");
                    Assert(!Directory.Exists(Path.Combine(root, "Google")) && !first.Arguments.Any(a => a.Contains("no-sandbox")), "normal browser data or sandbox changed");
                }
                string vscodeAppData = AppLauncher.VSCodeAppDataRoot(root);
                foreach (var pair in new[] { Tuple.Create("Code.exe", "Code", "VS Code"), Tuple.Create("Code - Insiders.exe", "Code - Insiders", "VS Code Insiders"), Tuple.Create("VSCodium.exe", "VSCodium", "VSCodium") }) {
                    string exe = Path.Combine(root, pair.Item1); File.WriteAllText(exe, "fixture");
                    var app = new App(exe, AppKind.VSCode);
                    Assert(app.DisplayName == pair.Item3, "unexpected VS Code display name: " + app.DisplayName);
                    var spec = AppLauncher.Build(app, root);
                    string expectedDir = Path.Combine(vscodeAppData, pair.Item2);
                    Assert(spec.Arguments.Length == 1 && spec.Arguments[0] == "--user-data-dir=" + expectedDir && Directory.Exists(expectedDir), "VS Code --user-data-dir diverged from VSCODE_APPDATA/<nameShort>");
                    Assert(AppLauncher.Ownership(spec, 7, new[] { new ProcessInfo(1, exe, false) }) == null, "isolated VS Code blocked by main desktop instance");
                    Assert(NativeAppDiscovery.Classify(exe) == AppKind.Other, "unbranded executable basename classified as VS Code");
                }
            } finally { Directory.Delete(root, true); }
        });
        check("registered apps reject missing executables shortcuts scripts shells and external flags", delegate {
            Directory.CreateDirectory(root); try {
                foreach (string name in new[] { "absent.exe", "thing.lnk", "script.ps1", "cmd.exe", "powershell.exe" }) { string path = Path.Combine(root, name); if (name != "absent.exe") File.WriteAllText(path, "fixture"); Assert(Refused(() => AppCatalog.Register(path)), "unsafe record accepted: " + name); }
                string exe = Path.Combine(root, "game.exe"); File.WriteAllText(exe, "fixture"); Assert(Refused(() => new App(exe, AppKind.Chrome, new[] { "--user-data-dir=C:\\normal", "--no-sandbox" })), "external profile/sandbox flags accepted");
                var app = AppCatalog.Register(exe); File.Delete(exe); Assert(Refused(() => AppLauncher.Build(app, root)), "removed game dispatched");
            } finally { Directory.Delete(root, true); }
        });
        check("child app launch rejects stale child identity before dispatch", delegate {
            var spec = new AppLaunchSpec("fixture.exe", Array.Empty<string>(), root, AppKind.Other); bool started = false;
            var result = AppLauncher.Launch(spec, 7, () => 8, s => { started = true; return new AppLaunchResult(AppLaunchState.Dispatched, "unverified"); });
            Assert(!started && result.State == AppLaunchState.Failed, "replacement child received app");
        });
        check("Steam ownership and denied inspection preserve other sessions", delegate {
            string path = Path.Combine(root, "steam.exe"); var spec = new AppLaunchSpec(path, Array.Empty<string>(), root, AppKind.Steam);
            Assert(AppLauncher.Ownership(spec, 7, new[] { new ProcessInfo(1, path, false) }).State == AppLaunchState.OtherSession, "main Steam ownership ignored");
            Assert(AppLauncher.Ownership(spec, 7, new[] { new ProcessInfo(-1, null, true) }).State == AppLaunchState.InspectionDenied, "unknown ownership guessed safe");
            var browser = new AppLaunchSpec(path, Array.Empty<string>(), root, AppKind.Chrome); Assert(AppLauncher.Ownership(browser, 7, new[] { new ProcessInfo(1, path, false) }) == null, "isolated browser blocked by main instance");
        });
        check("app dispatch failures and early exits never claim a usable child window", delegate {
            var spec = new AppLaunchSpec("fixture.exe", Array.Empty<string>(), root, AppKind.Other);
            Assert(AppLauncher.Launch(spec, 7, () => 7, s => { throw new IOException("denied"); }).State == AppLaunchState.Failed, "failure escaped");
            var result = AppLauncher.Launch(spec, 7, () => 7, s => new AppLaunchResult(AppLaunchState.EarlyExit, "exited")); Assert(result.State == AppLaunchState.EarlyExit, "early exit became success");
        });
        check("registered app IDs expire on replacement and helper restart", delegate {
            Directory.CreateDirectory(root); try {
                string exe = Path.Combine(root, "registered game.exe"); File.WriteAllText(exe, "fixture");
                var service = new AgentService(root, 7, new EmptyHosts(), path => Array.Empty<ProcessInfo>(), profile => { throw new Exception("unused"); }, () => true);
                var reply = service.Handle(new AgentRequest { Command = "REGISTER_APP", ExecutablePath = exe }); Assert(reply.Apps.Any(a => a.Path == exe), "registered app missing: " + reply.Diagnostic + " entries=" + string.Join(",", reply.Apps.Select(a => a.Path))); var app = reply.Apps.First(a => a.Path == exe);
                File.WriteAllText(exe, "replacement fixture");
                reply = service.Handle(new AgentRequest { Command = "LAUNCH_APP", AppId = app.Id }); Assert(reply.Diagnostic.Contains("changed"), "replacement received old app approval");
                app = reply.Apps.First(a => a.Path == exe);
                var restarted = new AgentService(root, 7, new EmptyHosts(), path => Array.Empty<ProcessInfo>(), profile => { throw new Exception("unused"); }, () => true);
                Assert(restarted.Handle(new AgentRequest { Command = "LAUNCH_APP", AppId = app.Id }).Diagnostic.Contains("changed"), "old helper app ID accepted");
            } finally { Directory.Delete(root, true); }
        });
        check("app picker search matches spaced and compact VS Code queries", delegate {
            var entry = new AgentApp { Id = new string('a', 64), Name = "VS Code", Path = @"D:\Tools\Code\Code.exe" };
            foreach (string query in new[] { "", "vscode", "VS Code", "vs-code", "code" })
                Assert(AppWindow.MatchesQuery(entry, query), "query did not match VS Code: " + query);
            Assert(!AppWindow.MatchesQuery(entry, "chrome"), "unrelated query matched VS Code");
        });
    }
    sealed class EmptyHosts : IHostDiscoverySource {
        public System.Collections.Generic.IEnumerable<HostCandidate> Candidates(string root) { return Array.Empty<HostCandidate>(); }
        public bool Exists(string path) { return false; }
        public HostFileMetadata Inspect(string path) { throw new Exception("unused"); }
    }
}
