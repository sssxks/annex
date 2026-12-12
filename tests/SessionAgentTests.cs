using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Annex.Platform;
using Annex.Core;
using Annex.Hud;
using Annex.App;

static class SessionAgentTests
{
    static void Assert(bool value, string message) { if (!value) throw new Exception(message); }
    static bool Refused(Action action)
    {
        try { action(); return false; }
        catch (InvalidDataException) { return true; }
        catch (EndOfStreamException) { return true; }
    }
    public static void Run(Action<string, Action> check)
    {
        check("camera handoff maps the guest release once and ignores ordinary hiding", delegate {
            var tracker = new CursorTracker();
            var desktop = new Size(1280, 720);
            string Sample(bool visible, bool pinned) => tracker.Update(visible, pinned, new Point(639, 359), desktop);
            Assert(Sample(false, false) == null && Sample(true, false) == null, "typing moved the pointer");
            Assert(Sample(false, true) == "lock" && Sample(false, true) == null, "repeated camera lock");
            Assert(Sample(false, false) == null, "release split over two samples lost its position");
            string update = tracker.Update(true, false, new Point(1026, 518), desktop);
            Assert(CursorTracker.Map(update, new Rectangle(-1280, 100, 640, 360)) == new Point(-767, 359), "off-center guest restore lost");
            Assert(Sample(true, false) == null, "absolute movement forced another warp");
            Assert(Sample(false, true) == "lock", "second camera lock missed");
            Assert(CursorTracker.Map(Sample(true, true), new Rectangle(0, 0, 3840, 2160)) == new Point(1918, 1078), "fullscreen scale");
            Assert(Refused(() => CursorTracker.Map("show 1280 359 1280 720", new Rectangle(0, 0, 640, 360))), "invalid position accepted");
        });
        check("a visible guest pointer at startup never requests capture, even during a clip change", delegate {
            var tracker = new CursorTracker();
            string Sample(bool visible, bool pinned) => tracker.Update(visible, pinned, Point.Empty, new Size(1280, 720));
            Assert(Sample(true, false) == null && Sample(true, true) == null && Sample(true, false) == null, "visible cursor captured");
            Assert(Sample(false, false) == null && Sample(true, false) == null, "temporary hide captured");
            Assert(Sample(false, true) == "lock", "actual camera lock missed");
            Assert(Sample(true, false) == "show 0 0 1280 720", "return to desktop missed");
        });
        check("Cursor1 distinguishes an existing camera lock from later capture", delegate {
            var tracker = new CursorTracker();
            string Sample(bool visible) => tracker.Update(visible, !visible, new Point(640, 360), new Size(1280, 720));
            Assert(Sample(false) == "resume" && Sample(false) == null, "resume must be sent once");
            Assert(Sample(true) == "show 640 360 1280 720", "Alt did not release the recovered lock");
            Assert(Sample(false) == "lock", "live recapture requested another recovery");
            tracker = new CursorTracker();
            Assert(Sample(true) == null && Sample(false) == "lock", "menu takeover requested recovery");
        });
        check("hidden but unpinned guest releases confinement without warping", delegate {
            var tracker = new CursorTracker();
            string Sample(bool pinned) => tracker.Update(false, pinned, Point.Empty, new Size(800, 600));
            Assert(Sample(true) == "resume", "initial lock missing");
            for (int i = 0; i < 20; i++) Assert(Sample(true) == null, "held lock expired");
            Assert(Sample(false) == null && Sample(false) == null && Sample(false) == "free", "unpin missed");
            Assert(tracker.Update(true, false, Point.Empty, new Size(800, 600)) == null, "late warp");
        });
        check("helper validates its bound session while child lookup belongs to the parent", delegate {
            Assert(PeerIdentity.MatchesChild(7, 7, true, 1, 1), "parent's actual child was rejected");
            Assert(PeerIdentity.IsAgentSession(7, 7, 1), "child helper incorrectly needs its own child session");
            Assert(!PeerIdentity.IsAgentSession(1, 1, 1), "console helper can launch child apps");
            Assert(!PeerIdentity.IsAgentSession(7, 8, 1) && !PeerIdentity.IsAgentSession(0, 0, 1), "unbound/service helper accepted");
            Assert(PeerIdentity.IsChildSession(49, 1, 2, "7A78855482A04FA781DC#0"), "child WinStation rejected");
            Assert(!PeerIdentity.IsChildSession(1, 1, 0, "Console") && !PeerIdentity.IsChildSession(2, 1, 0, "Console"), "console WinStation accepted");
            Assert(!PeerIdentity.IsChildSession(2, 1, 2, "RDP-Tcp#0") && !PeerIdentity.IsChildSession(0, 1, 2, "Services"), "remote RDP-Tcp or service session accepted as child");
        });
        check("child session environment isolates VSCODE_APPDATA without touching console or absent sessions", delegate {
            string regRoot = @"Software\AnnexTests\" + Guid.NewGuid().ToString("N");
            string appData = Path.Combine(Path.GetTempPath(), "annex-env-" + Guid.NewGuid().ToString("N"));
            try {
                using (RegistryKey s1 = Registry.CurrentUser.CreateSubKey(regRoot + @"\1"))
                using (RegistryKey s49 = Registry.CurrentUser.CreateSubKey(regRoot + @"\49")) {
                    s1.SetValue("SESSIONNAME", "Console");
                    s49.SetValue("SESSIONNAME", "7A78855482A04FA781DC#0");
                }
                Assert(!SessionEnvironment.WriteSessionVariables(Registry.CurrentUser, regRoot, 99, appData), "absent session key should not be created");
                using (RegistryKey absent = Registry.CurrentUser.OpenSubKey(regRoot + @"\99"))
                    Assert(absent == null, "persistent key created for ended session");
                Assert(SessionEnvironment.WriteSessionVariables(Registry.CurrentUser, regRoot, 49, appData), "active child volatile key rejected");
                using (RegistryKey s1 = Registry.CurrentUser.OpenSubKey(regRoot + @"\1"))
                using (RegistryKey s49 = Registry.CurrentUser.OpenSubKey(regRoot + @"\49")) {
                    Assert(s1.GetValue(SessionEnvironment.VSCodeAppDataVariable) == null, "console session environment was polluted");
                    Assert((s49.GetValue(SessionEnvironment.VSCodeAppDataVariable) as string) == AppLauncher.VSCodeAppDataRoot(appData), "child session VSCODE_APPDATA missing or mismatched");
                }
            }
            finally {
                Registry.CurrentUser.DeleteSubKeyTree(regRoot, false);
                if (Directory.Exists(appData)) Directory.Delete(appData, true);
            }
        });
        check("pipe frame round trips Unicode diagnostic text", delegate {
            using (var stream = new MemoryStream()) {
                PipeProtocol.WriteText(stream, "Sunshine: 日本語", 1000); stream.Position = 0;
                Assert(PipeProtocol.ReadText(stream, 1000) == "Sunshine: 日本語", "frame changed text");
            }
        });
        check("pipe rejects oversized outgoing messages", delegate {
            using (var stream = new MemoryStream()) Assert(Refused(delegate { PipeProtocol.WriteText(stream, new string('a', 4097), 1000); }), "oversized write accepted");
        });
        check("pipe rejects oversized and negative frame lengths", delegate {
            foreach (int size in new[] { -1, 4097, int.MaxValue })
                using (var stream = new MemoryStream(BitConverter.GetBytes(size)))
                    Assert(Refused(delegate { PipeProtocol.ReadText(stream, 1000); }), "invalid frame length accepted");
        });
        check("pipe rejects truncated header and body", delegate {
            using (var stream = new MemoryStream(new byte[] { 1, 0 })) Assert(Refused(delegate { PipeProtocol.ReadText(stream, 1000); }), "truncated header accepted");
            using (var stream = new MemoryStream(new byte[] { 4, 0, 0, 0, 65 })) Assert(Refused(delegate { PipeProtocol.ReadText(stream, 1000); }), "truncated body accepted");
        });
        check("pipe names separate users, sessions, and installations", delegate {
            string root = Path.GetTempPath();
            string first = PipeIdentity.Name(root, "S-1-5-21-1", 7);
            Assert(first != PipeIdentity.Name(root, "S-1-5-21-2", 7), "users share pipe");
            Assert(first != PipeIdentity.Name(root, "S-1-5-21-1", 8), "sessions share pipe");
            Assert(first != PipeIdentity.Name(Path.Combine(root, "other"), "S-1-5-21-1", 7), "installations share pipe");
            Assert(first == PipeIdentity.Name(root.ToUpperInvariant(), "S-1-5-21-1", 7), "path casing breaks pipe association");
        });
        check("peer validation rejects wrong path or session", delegate {
            string path = Path.Combine(Path.GetTempPath(), "Annex.exe");
            Assert(PeerIdentity.IsServer(path, 7, path, 7), "valid helper refused");
            Assert(!PeerIdentity.IsServer(path, 1, path, 7), "console helper accepted");
            Assert(!PeerIdentity.IsServer(path + ".evil", 7, path, 7), "wrong executable accepted");
            Assert(!PeerIdentity.IsCaller(path, 7, path, 7), "same-session caller accepted");
            Assert(PeerIdentity.IsCaller(path, 1, path, 7), "parent caller refused");
        });
        check("target guard refuses console, self, service, and sentinel", delegate {
            Assert(!PeerIdentity.IsTarget(1, 1, 1), "console/self accepted");
            Assert(!PeerIdentity.IsTarget(0, 1, 1), "service session accepted");
            Assert(!PeerIdentity.IsTarget(uint.MaxValue, 1, 1), "sentinel accepted");
            Assert(!PeerIdentity.IsTarget(3, 3, 1), "own session accepted");
            Assert(PeerIdentity.IsTarget(7, 1, 1), "actual child refused");
        });
        check("requests reject a stale or failed Windows child lookup", delegate {
            Assert(PeerIdentity.MatchesChild(7, 7, true, 1, 1), "actual child refused");
            Assert(!PeerIdentity.MatchesChild(7, 8, true, 1, 1), "stale child target accepted");
            Assert(!PeerIdentity.MatchesChild(7, 7, false, 1, 1), "failed child lookup accepted");
        });
        check("helper ACL allows its user and denies network logons", delegate {
            using (var identity = WindowsIdentity.GetCurrent()) {
                var security = SessionAgent.CreatePipeSecurity(identity.User);
                bool userAllowed = false, networkDenied = false;
                var network = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
                foreach (PipeAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier))) {
                    if (rule.IdentityReference.Equals(identity.User) && rule.AccessControlType == AccessControlType.Allow) userAllowed = true;
                    if (rule.IdentityReference.Equals(network) && rule.AccessControlType == AccessControlType.Deny) networkDenied = true;
                }
                Assert(security.AreAccessRulesProtected && userAllowed && networkDenied, "pipe ACL does not enforce local-user boundary");
            }
        });
        check("real local pipe carries a bounded request and reply", delegate {
            string name = "Annex.Test." + Guid.NewGuid().ToString("N");
            using (var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous)) {
                Task peer = Task.Factory.StartNew(delegate {
                    server.WaitForConnection();
                    AgentRequest req = AgentCodec.DecodeRequest(PipeProtocol.ReadText(server, 2000));
                    Assert(req.Command == "STATUS", "wrong request at server");
                    PipeProtocol.WriteText(server, AgentCodec.Encode(new AgentReply { Status = new HostSnapshot(HostState.Stopped, "off", 48989) }), 2000);
                });
                using (var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous)) {
                    client.Connect(2000); PipeProtocol.WriteText(client, AgentCodec.Encode(new AgentRequest { Command = "STATUS" }), 2000);
                    uint pid;
                    Assert(Win32.GetNamedPipeServerProcessId(client.SafePipeHandle, out pid) && pid == (uint)Process.GetCurrentProcess().Id, "native server PID did not match actual peer");
                    ProcessInfo actual = NativeProcess.Peer(pid);
                    Assert(actual.SessionId == NativeProcess.CurrentSession() && HostController.SamePath(actual.ExecutablePath, typeof(SessionAgentTests).Assembly.Location), "native peer path/session inspection failed");
                    Assert(AgentCodec.DecodeReply(PipeProtocol.ReadText(client, 2000)).Status.State == HostState.Stopped, "wrong server reply");
                }
                Assert(peer.Wait(3000), "server did not finish");
            }
        });
        check("unresponsive local pipe read times out", delegate {
            string name = "Annex.Test." + Guid.NewGuid().ToString("N");
            using (var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous)) {
                var connected = server.BeginWaitForConnection(null, null);
                using (var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous)) {
                    client.Connect(2000); server.EndWaitForConnection(connected);
                    var clock = Stopwatch.StartNew(); bool timedOut = false;
                    try { PipeProtocol.ReadText(client, 100); } catch (TimeoutException) { timedOut = true; }
                    Assert(timedOut && clock.ElapsedMilliseconds < 5000, "pipe read hung or did not time out");
                }
            }
        });
        check("unavailable helper connect times out", delegate {
            using (var client = new NamedPipeClientStream(".", "Annex.Absent." + Guid.NewGuid().ToString("N"), PipeDirection.InOut, PipeOptions.Asynchronous)) {
                var clock = Stopwatch.StartNew(); bool timedOut = false;
                try { client.Connect(100); } catch (TimeoutException) { timedOut = true; }
                Assert(timedOut && clock.ElapsedMilliseconds < 5000, "absent helper connection hung");
            }
        });
    }
}
