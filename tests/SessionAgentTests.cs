using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Tasks;
using Microsoft.Win32;
using Annex.Platform;
using Annex.Core;

static class SessionAgentTests
{
    public static void Run(Action<string, Action> check)
    {
        check("CursorTracker handles lock, resume, unpin, release mapping, and rejects invalid coordinates", delegate {
            var tracker = new CursorTracker();
            var desktop = new Size(1280, 720);
            string Sample(bool visible, bool pinned) => tracker.Update(visible, pinned, new Point(639, 359), desktop);
            Test.Assert(Sample(false, false) == null && Sample(true, false) == null, "typing moved pointer");
            Test.Assert(Sample(false, true) == "lock" && Sample(false, true) == null, "repeated camera lock");
            Test.Assert(Sample(false, false) == null, "release split over two samples lost position");
            string update = tracker.Update(true, false, new Point(1026, 518), desktop);
            Test.Assert(CursorTracker.Map(update, new Rectangle(-1280, 100, 640, 360)) == new Point(-767, 359), "off-center guest restore lost");
            Test.Assert(Sample(true, false) == null && Sample(false, true) == "lock", "second camera lock missed");
            Test.Assert(CursorTracker.Map(Sample(true, true), new Rectangle(0, 0, 3840, 2160)) == new Point(1918, 1078), "fullscreen scale");
            Test.Assert(Test.Refused<InvalidDataException>(() => CursorTracker.Map("show 1280 359 1280 720", new Rectangle(0, 0, 640, 360))), "invalid position accepted");

            var startup = new CursorTracker();
            Test.Assert(startup.Update(true, false, Point.Empty, desktop) == null && startup.Update(true, true, Point.Empty, desktop) == null && startup.Update(true, false, Point.Empty, desktop) == null, "visible cursor captured");
            Test.Assert(startup.Update(false, false, Point.Empty, desktop) == null && startup.Update(true, false, Point.Empty, desktop) == null, "temporary hide captured");
            Test.Assert(startup.Update(false, true, Point.Empty, desktop) == "lock" && startup.Update(true, false, Point.Empty, desktop) == "show 0 0 1280 720", "startup lock/return missed");

            var resume = new CursorTracker();
            Test.Assert(resume.Update(false, true, new Point(640, 360), desktop) == "resume" && resume.Update(false, true, new Point(640, 360), desktop) == null, "resume must be sent once");
            Test.Assert(resume.Update(true, false, new Point(640, 360), desktop) == "show 640 360 1280 720" && resume.Update(false, true, new Point(640, 360), desktop) == "lock", "Alt release or recapture failed");

            var unpin = new CursorTracker();
            var s800 = new Size(800, 600);
            Test.Assert(unpin.Update(false, true, Point.Empty, s800) == "resume", "initial lock missing");
            for (int i = 0; i < 20; i++) Test.Assert(unpin.Update(false, true, Point.Empty, s800) == null, "held lock expired");
            Test.Assert(unpin.Update(false, false, Point.Empty, s800) == null && unpin.Update(false, false, Point.Empty, s800) == null && unpin.Update(false, false, Point.Empty, s800) == "free", "unpin missed");
            Test.Assert(unpin.Update(true, false, Point.Empty, s800) == null, "late warp");
        });
        check("PeerIdentity and PipeIdentity enforce session, executable, WinStation, and installation boundaries", delegate {
            Test.Assert(PeerIdentity.MatchesChild(7, 7, true, 1, 1) && !PeerIdentity.MatchesChild(7, 8, true, 1, 1) && !PeerIdentity.MatchesChild(7, 7, false, 1, 1), "child match guard failed");
            Test.Assert(PeerIdentity.IsAgentSession(7, 7, 1) && !PeerIdentity.IsAgentSession(1, 1, 1) && !PeerIdentity.IsAgentSession(7, 8, 1) && !PeerIdentity.IsAgentSession(0, 0, 1), "agent session guard failed");
            Test.Assert(PeerIdentity.IsChildSession(49, 1, 2, "7A78855482A04FA781DC#0") && !PeerIdentity.IsChildSession(1, 1, 0, "Console") && !PeerIdentity.IsChildSession(2, 1, 0, "Console") && !PeerIdentity.IsChildSession(2, 1, 2, "RDP-Tcp#0") && !PeerIdentity.IsChildSession(0, 1, 2, "Services"), "WinStation guard failed");
            Test.Assert(!PeerIdentity.IsTarget(1, 1, 1) && !PeerIdentity.IsTarget(0, 1, 1) && !PeerIdentity.IsTarget(uint.MaxValue, 1, 1) && !PeerIdentity.IsTarget(3, 3, 1) && PeerIdentity.IsTarget(7, 1, 1), "target guard failed");

            string root = Path.GetTempPath(), path = Path.Combine(root, "Annex.exe");
            Test.Assert(PeerIdentity.IsServer(path, 7, path, 7) && !PeerIdentity.IsServer(path, 1, path, 7) && !PeerIdentity.IsServer(path + ".evil", 7, path, 7), "server peer guard failed");
            Test.Assert(!PeerIdentity.IsCaller(path, 7, path, 7) && PeerIdentity.IsCaller(path, 1, path, 7), "caller peer guard failed");

            string first = PipeIdentity.Name(root, "S-1-5-21-1", 7);
            Test.Assert(first != PipeIdentity.Name(root, "S-1-5-21-2", 7) && first != PipeIdentity.Name(root, "S-1-5-21-1", 8)
                && first != PipeIdentity.Name(Path.Combine(root, "other"), "S-1-5-21-1", 7)
                && first == PipeIdentity.Name(root.ToUpperInvariant(), "S-1-5-21-1", 7), "pipe naming isolation failed");
        });
        check("child session environment isolates VSCODE_APPDATA without touching console or absent sessions", delegate {
            string regRoot = @"Software\AnnexTests\" + Guid.NewGuid().ToString("N");
            using (var appData = Test.Temp("env")) {
                try {
                    using (RegistryKey s1 = Registry.CurrentUser.CreateSubKey(regRoot + @"\1"))
                    using (RegistryKey s49 = Registry.CurrentUser.CreateSubKey(regRoot + @"\49")) {
                        s1.SetValue("SESSIONNAME", "Console");
                        s49.SetValue("SESSIONNAME", "7A78855482A04FA781DC#0");
                    }
                    Test.Assert(!SessionEnvironment.WriteSessionVariables(Registry.CurrentUser, regRoot, 99, appData), "absent session key created");
                    using (RegistryKey absent = Registry.CurrentUser.OpenSubKey(regRoot + @"\99")) Test.Assert(absent == null, "persistent key created for ended session");
                    Test.Assert(SessionEnvironment.WriteSessionVariables(Registry.CurrentUser, regRoot, 49, appData), "active child volatile key rejected");
                    using (RegistryKey s1 = Registry.CurrentUser.OpenSubKey(regRoot + @"\1"))
                    using (RegistryKey s49 = Registry.CurrentUser.OpenSubKey(regRoot + @"\49")) {
                        Test.Assert(s1.GetValue(SessionEnvironment.VSCodeAppDataVariable) == null, "console session polluted");
                        Test.Assert((s49.GetValue(SessionEnvironment.VSCodeAppDataVariable) as string) == AppLauncher.VSCodeAppDataRoot(appData), "child VSCODE_APPDATA missing");
                    }
                } finally { Registry.CurrentUser.DeleteSubKeyTree(regRoot, false); }
            }
        });
        check("pipe framing round trips Unicode, enforces limits, and ACL denies network logons", delegate {
            using (var ms = new MemoryStream()) {
                PipeProtocol.WriteText(ms, "Sunshine: 日本語", 1000); ms.Position = 0;
                Test.Assert(PipeProtocol.ReadText(ms, 1000) == "Sunshine: 日本語", "frame changed text");
            }
            using (var ms = new MemoryStream()) Test.Assert(Test.Refused<InvalidDataException>(() => PipeProtocol.WriteText(ms, new string('a', 4097), 1000)), "oversized write accepted");
            foreach (int size in new[] { -1, 4097, int.MaxValue })
                using (var ms = new MemoryStream(BitConverter.GetBytes(size))) Test.Assert(Test.Refused<InvalidDataException, EndOfStreamException>(() => PipeProtocol.ReadText(ms, 1000)), "invalid length accepted");
            using (var ms = new MemoryStream(new byte[] { 1, 0 })) Test.Assert(Test.Refused<InvalidDataException, EndOfStreamException>(() => PipeProtocol.ReadText(ms, 1000)), "truncated header accepted");
            using (var ms = new MemoryStream(new byte[] { 4, 0, 0, 0, 65 })) Test.Assert(Test.Refused<InvalidDataException, EndOfStreamException>(() => PipeProtocol.ReadText(ms, 1000)), "truncated body accepted");

            using (var identity = WindowsIdentity.GetCurrent()) {
                var security = SessionAgent.CreatePipeSecurity(identity.User);
                var network = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
                bool userAllowed = false, networkDenied = false;
                foreach (PipeAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier))) {
                    if (rule.IdentityReference.Equals(identity.User) && rule.AccessControlType == AccessControlType.Allow) userAllowed = true;
                    if (rule.IdentityReference.Equals(network) && rule.AccessControlType == AccessControlType.Deny) networkDenied = true;
                }
                Test.Assert(security.AreAccessRulesProtected && userAllowed && networkDenied, "pipe ACL does not enforce local-user boundary");
            }
        });
        check("real local pipe carries bounded request/reply, verifies native peer PID, and times out on hang", delegate {
            string name = "Annex.Test." + Guid.NewGuid().ToString("N");
            using (var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous)) {
                Task peer = Task.Factory.StartNew(delegate {
                    server.WaitForConnection();
                    Test.Assert(AgentCodec.DecodeRequest(PipeProtocol.ReadText(server, 2000)).Command == "STATUS", "wrong request at server");
                    PipeProtocol.WriteText(server, AgentCodec.Encode(new AgentReply { Status = new HostSnapshot(HostState.Stopped, "off", 48989) }), 2000);
                });
                using (var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous)) {
                    client.Connect(2000); PipeProtocol.WriteText(client, AgentCodec.Encode(new AgentRequest { Command = "STATUS" }), 2000);
                    Test.Assert(Win32.GetNamedPipeServerProcessId(client.SafePipeHandle, out uint pid) && pid == (uint)Process.GetCurrentProcess().Id, "native server PID mismatch");
                    ProcessInfo actual = NativeProcess.Peer(pid);
                    Test.Assert(actual.SessionId == NativeProcess.CurrentSession() && HostController.SamePath(actual.ExecutablePath, typeof(SessionAgentTests).Assembly.Location), "native peer inspection failed");
                    Test.Assert(AgentCodec.DecodeReply(PipeProtocol.ReadText(client, 2000)).Status.State == HostState.Stopped, "wrong server reply");
                }
                Test.Assert(peer.Wait(3000), "server did not finish");
            }
            string hangName = "Annex.Test." + Guid.NewGuid().ToString("N");
            using (var server = new NamedPipeServerStream(hangName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous)) {
                var connected = server.BeginWaitForConnection(null, null);
                using (var client = new NamedPipeClientStream(".", hangName, PipeDirection.InOut, PipeOptions.Asynchronous)) {
                    client.Connect(2000); server.EndWaitForConnection(connected);
                    var clock = Stopwatch.StartNew();
                    Test.Assert(Test.Refused<TimeoutException>(() => PipeProtocol.ReadText(client, 100)) && clock.ElapsedMilliseconds < 5000, "pipe read hung");
                }
            }
        });
    }
}
