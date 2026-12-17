using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Annex.Core;
using Annex.App;

static class ChildAppTests
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CommandLineToArgvW(string command, out int count);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr memory);

    sealed class EmptyHosts : IHostDiscoverySource
    {
        public IEnumerable<HostCandidate> Candidates(string root) => Array.Empty<HostCandidate>();
        public bool Exists(string path) => false;
        public HostFileMetadata Inspect(string path) => throw new Exception("unused");
    }

    public static void Run(Action<string, Action> check)
    {
        check("launch feedback survives wire format and native arguments round trip verbatim", delegate {
            foreach (AppLaunchState state in Enum.GetValues(typeof(AppLaunchState))) {
                var reply = new AgentReply();
                reply.SetLaunchResult(new AppLaunchResult(state, "identical message"));
                var decoded = AgentCodec.DecodeReply(AgentCodec.Encode(reply));
                bool blocked = state == AppLaunchState.OtherSession || state == AppLaunchState.InspectionDenied || state == AppLaunchState.Failed;
                Test.Assert(decoded.AppDiagnostic == (blocked ? "identical message" : "") && decoded.AppLaunchDetail == "identical message", "wrong feedback for " + state);
            }
            string[] expected = { "", "a b", "日本語 & %PATH%", "a\"b", @"C:\directory with spaces\", "back\\\\\"quote" };
            IntPtr memory = CommandLineToArgvW("app.exe " + NativeArguments.Join(expected), out int count);
            try {
                Test.Assert(memory != IntPtr.Zero && count == expected.Length + 1, "wrong argument count");
                for (int i = 0; i < expected.Length; i++)
                    Test.Assert(Marshal.PtrToStringUni(Marshal.ReadIntPtr(memory, (i + 1) * IntPtr.Size)) == expected[i], "argument changed: " + i);
            } finally { if (memory != IntPtr.Zero) LocalFree(memory); }
        });
        check("Brave taskbar uses the child app profile only in the child session", delegate {
            using (var root = Test.Temp("brave-taskbar")) {
                string exe = Path.Combine(root, "brave.exe");
                File.WriteAllText(exe, "fixture");
                var app = new App(exe, AppKind.Brave);
                const string source = "--source-shortcut-location=taskbar";
                Test.Assert(AppLauncher.BraveTaskbar(app, root, false).Arguments.SequenceEqual(new[] { source }, StringComparer.Ordinal)
                    && !Directory.Exists(Path.Combine(root, "Annex")), "parent profile changed");
                Test.Assert(AppLauncher.BraveTaskbar(app, root, true).Arguments.SequenceEqual(new[] {
                    "--user-data-dir=" + Path.Combine(root, "Annex", "Brave-Child"), source }, StringComparer.Ordinal), "wrong taskbar profile");
            }
        });
        check("child browsers and VS Code use stable independent profiles aligned with VSCODE_APPDATA", delegate {
            using (var root = Test.Temp("apps")) {
                foreach (AppKind kind in new[] { AppKind.Chrome, AppKind.Edge, AppKind.Brave }) {
                    string exe = Path.Combine(root, kind + ".exe"); File.WriteAllText(exe, "fixture");
                    var app = new App(exe, kind);
                    var first = AppLauncher.Build(app, root); var second = AppLauncher.Build(app, root);
                    Test.Assert(first.Arguments.SequenceEqual(second.Arguments, StringComparer.Ordinal) && first.Arguments.Length == 1 && first.Arguments[0] == "--user-data-dir=" + Path.Combine(root, "Annex", kind + "-Child"), "wrong or unstable child profile");
                    Test.Assert(!Directory.Exists(Path.Combine(root, "Google")) && !first.Arguments.Any(a => a.Contains("no-sandbox")), "normal browser data or sandbox changed");
                }
                string vscodeAppData = AppLauncher.VSCodeAppDataRoot(root);
                foreach (var pair in new[] { Tuple.Create("Code.exe", "Code", "VS Code"), Tuple.Create("Code - Insiders.exe", "Code - Insiders", "VS Code Insiders"), Tuple.Create("VSCodium.exe", "VSCodium", "VSCodium") }) {
                    string exe = Path.Combine(root, pair.Item1); File.WriteAllText(exe, "fixture");
                    var app = new App(exe, AppKind.VSCode);
                    Test.Assert(app.DisplayName == pair.Item3, "unexpected VS Code display name: " + app.DisplayName);
                    var spec = AppLauncher.Build(app, root);
                    string expectedDir = Path.Combine(vscodeAppData, pair.Item2);
                    Test.Assert(spec.Arguments.Length == 1 && spec.Arguments[0] == "--user-data-dir=" + expectedDir && Directory.Exists(expectedDir), "VS Code --user-data-dir diverged");
                    Test.Assert(AppLauncher.Ownership(spec, 7, new[] { new ProcessInfo(1, exe, false) }) == null, "isolated VS Code blocked by main desktop");
                    Test.Assert(NativeAppDiscovery.Classify(exe) == AppKind.Other, "unbranded executable basename classified as VS Code");
                }
            }
        });
        check("registered apps reject unsafe targets, respect Steam ownership, and handle dispatch failures", delegate {
            using (var root = Test.Temp("reg-apps")) {
                foreach (string name in new[] { "absent.exe", "thing.lnk", "script.ps1", "cmd.exe", "powershell.exe" }) {
                    string path = Path.Combine(root, name); if (name != "absent.exe") File.WriteAllText(path, "fixture");
                    Test.Assert(Test.Refused<ArgumentException, IOException>(() => AppCatalog.Register(path)), "unsafe record accepted: " + name);
                }
                string exe = Path.Combine(root, "game.exe"); File.WriteAllText(exe, "fixture");
                var app = AppCatalog.Register(exe); File.Delete(exe);
                Test.Assert(Test.Refused<ArgumentException, IOException>(() => AppLauncher.Build(app, root)), "removed game dispatched");

                var spec = new AppLaunchSpec("fixture.exe", Array.Empty<string>(), root, AppKind.Other); bool started = false;
                Test.Assert(AppLauncher.Launch(spec, 7, () => 8, _ => { started = true; return new AppLaunchResult(AppLaunchState.Dispatched, "x"); }).State == AppLaunchState.Failed && !started, "replacement child received app");
                Test.Assert(AppLauncher.Launch(spec, 7, () => 7, _ => throw new IOException("denied")).State == AppLaunchState.Failed, "failure escaped");
                Test.Assert(AppLauncher.Launch(spec, 7, () => 7, _ => new AppLaunchResult(AppLaunchState.EarlyExit, "exited")).State == AppLaunchState.EarlyExit, "early exit became success");

                string steamPath = Path.Combine(root, "steam.exe");
                var steam = new AppLaunchSpec(steamPath, Array.Empty<string>(), root, AppKind.Steam);
                Test.Assert(AppLauncher.Ownership(steam, 7, new[] { new ProcessInfo(1, steamPath, false) }).State == AppLaunchState.OtherSession, "main Steam ownership ignored");
                Test.Assert(AppLauncher.Ownership(steam, 7, new[] { new ProcessInfo(-1, null, true) }).State == AppLaunchState.InspectionDenied, "unknown ownership guessed safe");
                Test.Assert(AppLauncher.Ownership(new AppLaunchSpec(steamPath, Array.Empty<string>(), root, AppKind.Chrome), 7, new[] { new ProcessInfo(1, steamPath, false) }) == null, "isolated browser blocked");
            }
        });
        check("registered app IDs expire on replacement/restart and app picker search matches compact queries", delegate {
            using (var root = Test.Temp("app-id")) {
                string exe = Path.Combine(root, "registered game.exe"); File.WriteAllText(exe, "fixture");
                var service = new AgentService(root, 7, new EmptyHosts(), _ => Array.Empty<ProcessInfo>(), _ => throw new Exception("unused"), () => true);
                var reply = service.Handle(new AgentRequest { Command = "REGISTER_APP", ExecutablePath = exe });
                var app = reply.Apps.First(a => a.Path == exe);
                File.WriteAllText(exe, "replacement fixture");
                reply = service.Handle(new AgentRequest { Command = "LAUNCH_APP", AppId = app.Id });
                Test.Assert(reply.Diagnostic.Contains("changed"), "replacement received old app approval");
                app = reply.Apps.First(a => a.Path == exe);
                var restarted = new AgentService(root, 7, new EmptyHosts(), _ => Array.Empty<ProcessInfo>(), _ => throw new Exception("unused"), () => true);
                Test.Assert(restarted.Handle(new AgentRequest { Command = "LAUNCH_APP", AppId = app.Id }).Diagnostic.Contains("changed"), "old helper app ID accepted");
            }
            var entry = new AgentApp { Id = new string('a', 64), Name = "VS Code", Path = @"D:\Tools\Code\Code.exe" };
            foreach (string q in new[] { "", "vscode", "VS Code", "vs-code", "code" }) Test.Assert(AppWindow.MatchesQuery(entry, q), "query missed: " + q);
            Test.Assert(!AppWindow.MatchesQuery(entry, "chrome"), "unrelated query matched");
        });
    }
}
