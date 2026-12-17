using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Annex.Core;

static class AgentMessageTests
{
    sealed class Source : IHostDiscoverySource
    {
        public HostCandidate Candidate; public string Version = "2026.914.233613"; public bool Fail;
        public IEnumerable<HostCandidate> Candidates(string root) => Fail ? throw new IOException("fixture discovery failed") : Candidate == null ? Array.Empty<HostCandidate>() : new[] { Candidate };
        public bool Exists(string path) => Candidate != null && File.Exists(path);
        public HostFileMetadata Inspect(string path) => new HostFileMetadata("Sunshine", "Sunshine", Version, Version);
    }

    public static void Run(Action<string, Action> check)
    {
        check("v2 request and reply preserve Unicode paths and reject invalid versions, commands, or payloads", delegate {
            var request = new AgentRequest { Command = "REGISTER_APP", ExecutablePath = @"C:\Games & tools\日本語 app.exe" };
            Test.Assert(AgentCodec.DecodeRequest(AgentCodec.Encode(request)).ExecutablePath == request.ExecutablePath, "native path changed");
            var reply = new AgentReply { SelectionId = new string('a', 64), Status = new HostSnapshot(HostState.Stopped, "✓ off", 48989), Hosts = new[] { new AgentHost { Id = new string('b', 64), Name = "Sunshine", Path = @"C:\日本語\sunshine.exe", Version = "2026.1" } } };
            var decoded = AgentCodec.DecodeReply(AgentCodec.Encode(reply));
            Test.Assert(decoded.Hosts[0].Path == reply.Hosts[0].Path && decoded.Status.Message == "✓ off", "reply changed");

            foreach (string json in new[] { "{}", "{\"Version\":1,\"Command\":\"STATUS\"}", "{\"Version\":2,\"Command\":\"START evil\"}", "{\"Version\":2,\"Command\":\"STATUS\",\"Extra\":1}", "{\"Version\":2,\"Command\":7}", "{\"Version\":2,\"Command\":\"STATUS\",\"SelectionId\":false}", "{\"Version\":2,\"Command\":\"STATUS\"", "[]", "null" })
                Test.Assert(Test.Refused<InvalidDataException>(() => AgentCodec.DecodeRequest(json)), "invalid request accepted: " + json);
            Test.Assert(Test.Refused<InvalidDataException>(() => AgentCodec.Encode(new AgentRequest { Command = "REGISTER_APP", ExecutablePath = new string('x', 2049) })), "oversized path accepted");
            Test.Assert(Test.Refused<InvalidDataException>(() => AgentCodec.DecodeReply("1|Missing|0|")), "old helper accepted without upgrade");
            Test.Assert(Test.Refused<InvalidDataException>(() => AgentCodec.DecodeReply("{\"Version\":2,\"State\":\"999\",\"Port\":0}")), "invalid enum accepted");
        });
        check("helper distinguishes missing host, refuses stale/replaced/non-child starts, and handles lone VibePollo", delegate {
            using (var root = Test.Temp("agent")) {
                var source = new Source(); int launches = 0;
                var service = new AgentService(root, 7, source, _ => Array.Empty<ProcessInfo>(), _ => { launches++; throw new IOException("fixture"); }, () => true);
                source.Fail = true;
                var ping = AgentCodec.DecodeRequest(AgentCodec.Encode(new AgentRequest { Command = "PING" }));
                Test.Assert(AgentCodec.DecodeReply(AgentCodec.Encode(service.Handle(ping))).Status.Message == "PONG" && launches == 0, "ping touched host discovery");
                source.Fail = false;
                Test.Assert(service.Handle(new AgentRequest { Command = "STATUS" }).Status.State == HostState.Missing, "missing host became missing helper");

                string exe = Path.Combine(root, "sunshine.exe"); File.WriteAllText(exe, "fixture");
                source.Candidate = new HostCandidate(exe, HostKind.Sunshine, "registry");
                var reply = service.Handle(new AgentRequest { Command = "STATUS" });
                Test.Assert(reply.Status.State == HostState.Stopped && reply.SelectionId.Length == 64, "newly installed host ignored");

                var restarted = new AgentService(root, 7, source, _ => Array.Empty<ProcessInfo>(), _ => { launches++; throw new IOException("fixture"); }, () => true);
                Test.Assert(restarted.Handle(new AgentRequest { Command = "START_HOST", SelectionId = reply.SelectionId }).Diagnostic.Contains("changed"), "old helper selection accepted");

                source.Version = "2027.1";
                var replaced = service.Handle(new AgentRequest { Command = "START_HOST", SelectionId = reply.SelectionId });
                Test.Assert(launches == 0 && replaced.Diagnostic.Contains("changed"), "replacement launched under old approval");

                source.Candidate = null;
                Test.Assert(service.Handle(new AgentRequest { Command = "START_HOST", SelectionId = replaced.SelectionId }).Status.State == HostState.Missing && launches == 0, "removed host launched");

                source.Candidate = new HostCandidate(exe, HostKind.VibePollo, "known");
                var vpReply = AgentCodec.DecodeReply(AgentCodec.Encode(service.Handle(new AgentRequest { Command = "STATUS" })));
                Test.Assert(vpReply.Status.State == HostState.Missing, "lone VibePollo not reported as no usable host");

                source.Candidate = new HostCandidate(exe, HostKind.Sunshine, "registry");
                var nonChild = new AgentService(root, 7, source, _ => Array.Empty<ProcessInfo>(), _ => { launches++; throw new Exception("must not launch"); }, () => false);
                var status = nonChild.Handle(new AgentRequest { Command = "STATUS" });
                Test.Assert(nonChild.Handle(new AgentRequest { Command = "START_HOST", SelectionId = status.SelectionId }).Status.State == HostState.Unavailable && launches == 0, "non-child start authorized");
            }
            var failService = new AgentService(Path.GetTempPath(), 7, new Source { Fail = true }, _ => Array.Empty<ProcessInfo>(), _ => throw new Exception("must not launch"), () => true);
            var failReply = failService.Handle(new AgentRequest { Command = "STATUS" });
            Test.Assert(failReply.Status.State == HostState.Unknown && failReply.Diagnostic.Contains("fixture discovery failed"), "failed inspection labeled no host");
        });
        check("edited child profile expires approval while pending launch survives config refresh", delegate {
            using (var root = Test.Temp("review")) {
                string exe = Path.Combine(root, "sunshine.exe"); File.WriteAllText(exe, "fixture");
                var source = new Source { Candidate = new HostCandidate(exe, HostKind.Sunshine, "registry") }; int starts = 0;
                var service = new AgentService(root, 7, source, _ => Array.Empty<ProcessInfo>(), _ => { Interlocked.Increment(ref starts); throw new IOException("fixture"); }, () => true);
                var before = service.Handle(new AgentRequest { Command = "STATUS" });
                string config = Directory.GetFiles(Path.Combine(root, "Hosts"), "sunshine.conf", SearchOption.AllDirectories).Single();
                File.WriteAllText(config, "port = 49099\ncapture = wgc\n");
                var after = service.Handle(new AgentRequest { Command = "START_HOST", SelectionId = before.SelectionId });
                Test.Assert(after.Status.State != HostState.Starting && after.SelectionId != before.SelectionId && starts == 0, "edited config launched using old approval");
            }
            using (var root = Test.Temp("pending")) using (var entered = new ManualResetEvent(false)) using (var release = new ManualResetEvent(false)) {
                AgentService service = null;
                try {
                    string exe = Path.Combine(root, "sunshine.exe"); File.WriteAllText(exe, "fixture");
                    var source = new Source { Candidate = new HostCandidate(exe, HostKind.Sunshine, "registry") }; int starts = 0;
                    service = new AgentService(root, 7, source, _ => Array.Empty<ProcessInfo>(), p => { Interlocked.Increment(ref starts); entered.Set(); release.WaitOne(); return new HostLaunchReceipt(42, 123, p.Identity); }, () => true);
                    var before = service.Handle(new AgentRequest { Command = "STATUS" });
                    service.Handle(new AgentRequest { Command = "START_HOST", SelectionId = before.SelectionId });
                    Test.Assert(entered.WaitOne(3000), "fixture launch not entered");
                    File.WriteAllText(Directory.GetFiles(Path.Combine(root, "Hosts"), "sunshine.conf", SearchOption.AllDirectories).Single(), "port = 49199\ncapture = wgc\n");
                    var refresh = service.Handle(new AgentRequest { Command = "STATUS" });
                    Test.Assert(refresh.Status.State == HostState.Starting, "refresh lost pending launch ownership");
                    service.Handle(new AgentRequest { Command = "START_HOST", SelectionId = refresh.SelectionId });
                    Test.Assert(!SpinWait.SpinUntil(() => Interlocked.CompareExchange(ref starts, 0, 0) > 1, 150), "second launch dispatched during pending elevation");
                } finally { release.Set(); if (service != null) SpinWait.SpinUntil(() => service.Handle(new AgentRequest { Command = "STATUS" }).Status.State != HostState.Starting, 3000); }
            }
        });
        check("helper persists none host selection and refuses START_HOST/STOP_HOST for none", delegate {
            using (var root = Test.Temp("none")) {
                string exe = Path.Combine(root, "sunshine.exe"); File.WriteAllText(exe, "fixture");
                var service = new AgentService(root, 7, new Source { Candidate = new HostCandidate(exe, HostKind.Sunshine, "registry") }, _ => Array.Empty<ProcessInfo>(), _ => throw new Exception("must not launch"), () => true);
                var decoded = AgentCodec.DecodeReply(AgentCodec.Encode(service.Handle(new AgentRequest { Command = "SELECT_HOST", SelectionId = HostSelection.NoneId })));
                Test.Assert(decoded.SelectionId == HostSelection.NoneId && decoded.Hosts.Length == 1 && StateStore.GetHostSelection(root) == HostSelection.NoneId, "none selection not saved");
                var status = service.Handle(new AgentRequest { Command = "STATUS" });
                Test.Assert(status.SelectionId == HostSelection.NoneId && status.Status.BasePort == 0, "status reverted from none");
                Test.Assert(Test.Refused<InvalidDataException>(() => AgentCodec.Encode(new AgentRequest { Command = "START_HOST", SelectionId = HostSelection.NoneId })), "START_HOST accepted none");
                Test.Assert(Test.Refused<InvalidDataException>(() => AgentCodec.Encode(new AgentRequest { Command = "STOP_HOST", SelectionId = HostSelection.NoneId })), "STOP_HOST accepted none");
            }
        });
        check("an app waiting for an admin prompt does not stall the helper", delegate {
            using (var root = Test.Temp("launch")) using (var release = new ManualResetEvent(false)) {
                int wait = AgentService.LaunchWaitMilliseconds; AgentService.LaunchWaitMilliseconds = 200;
                try {
                    var clock = Stopwatch.StartNew();
                    var pending = AgentService.WithinReplyTime(() => { release.WaitOne(); return new AppLaunchResult(AppLaunchState.Dispatched, "launched late"); }, root);
                    Test.Assert(clock.ElapsedMilliseconds < 1500 && pending.State == AppLaunchState.Pending && pending.Message.Contains("approval"), "helper blocked on pending launch");
                    release.Set();
                    Test.Assert(SpinWait.SpinUntil(() => { try { return File.ReadAllText(Path.Combine(root, "autostart.log")).Contains("launched late"); } catch (IOException) { return false; } }, 3000), "late result not logged");
                    Test.Assert(AgentService.WithinReplyTime(() => new AppLaunchResult(AppLaunchState.Dispatched, "quick result"), root).Message == "quick result", "fast launch result lost");
                } finally { AgentService.LaunchWaitMilliseconds = wait; release.Set(); Thread.Sleep(100); }
            }
        });
    }
}
