using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Annex.Core;

static class HostDiscoveryTests
{
    sealed class Source : IHostDiscoverySource
    {
        public readonly List<HostCandidate> Items = new List<HostCandidate>();
        public readonly Dictionary<string, HostFileMetadata> Files = new Dictionary<string, HostFileMetadata>(StringComparer.OrdinalIgnoreCase);
        public string Denied; public bool Fail;
        public IEnumerable<HostCandidate> Candidates(string root) => Fail ? throw new UnauthorizedAccessException("fixture registry denied") : Items;
        public bool Exists(string path) => Files.ContainsKey(path);
        public HostFileMetadata Inspect(string path) => path == Denied ? throw new UnauthorizedAccessException("fixture metadata denied") : Files[path];
        public string Add(string root, string folder, string product, HostKind? hint, string origin)
        {
            string path = Path.Combine(root, folder, "sunshine.exe");
            Items.Add(new HostCandidate(path, hint, origin));
            Files[path] = new HostFileMetadata(product, product, "1.0", "first");
            return path;
        }
    }

    public static void Run(Action<string, Action> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "annex-discovery-" + Guid.NewGuid().ToString("N"));
        check("no streaming host is a valid empty discovery result", delegate {
            var result = HostDiscovery.Find(root, new Source());
            Test.Assert(result.Installations.Length == 0 && result.Diagnostics.Length == 0, "missing host became an error");
        });
        check("discovery identifies portable, installed, fork-branded, and deduplicated hosts", delegate {
            var source = new Source();
            string portable = source.Add(root, "portable", "Sunshine", HostKind.Sunshine, "managed");
            source.Add(root, "elsewhere & λ", "Sunshine", HostKind.Sunshine, "registry");
            source.Items.Add(new HostCandidate(portable.ToUpperInvariant(), HostKind.Sunshine, "known"));
            var result = HostDiscovery.Find(root, source);
            Test.Assert(result.Installations.Length == 2 && result.Installations.All(h => h.Kind == HostKind.Sunshine), "valid locations omitted or duplicated");

            var forks = new Source();
            forks.Add(root, "a", "Apollo", null, "known");
            forks.Add(root, "b", "Sunshine", HostKind.VibePollo, "registry");
            var forkResult = HostDiscovery.Find(root, forks);
            Test.Assert(forkResult.Installations.Length == 2 && forkResult.Installations[0].Kind == HostKind.Apollo && forkResult.Installations[1].Kind == HostKind.VibePollo, "forks collapsed into Sunshine");
        });
        check("discovery reports denied, failed, and unbranded candidates as diagnostics", delegate {
            var partial = new Source();
            partial.Denied = partial.Add(root, "denied", "Sunshine", null, "registry");
            partial.Add(root, "good", "Apollo", null, "known");
            var partialRes = HostDiscovery.Find(root, partial);
            Test.Assert(partialRes.Installations.Length == 1 && partialRes.Installations[0].Kind == HostKind.Apollo && partialRes.Diagnostics.Length == 1, "denied inspection hid another host");

            var failedRes = HostDiscovery.Find(root, new Source { Fail = true });
            Test.Assert(failedRes.Installations.Length == 0 && failedRes.Diagnostics.Length == 1, "discovery failure looked like clean empty result");

            var unbranded = new Source(); unbranded.Add(root, "unknown", "Unrelated product", null, "browse");
            var unbrandedRes = HostDiscovery.Find(root, unbranded);
            Test.Assert(unbrandedRes.Installations.Length == 0 && unbrandedRes.Diagnostics.Length == 1, "unrelated sunshine.exe accepted");
        });
        check("fresh scans and replacement binaries update installation identity", delegate {
            var source = new Source(); Test.Assert(HostDiscovery.Find(root, source).Installations.Length == 0, "initial scan not empty");
            string path = source.Add(root, "a", "Apollo", null, "registry");
            string oldId = HostDiscovery.Find(root, source).Installations[0].Id;
            source.Files[path] = new HostFileMetadata("Apollo", "Apollo", "2.0", "replacement");
            Test.Assert(HostDiscovery.Find(root, source).Installations[0].Id != oldId, "old approval identity survived replacement");
            source.Files.Clear(); Test.Assert(HostDiscovery.Find(root, source).Installations.Length == 0, "deleted executable remains available");
        });
        check("host selection prefers remembered, child, managed, none, and never VibePollo", delegate {
            var source = new Source();
            source.Add(root, "a", "Apollo", null, "registry");
            var first = HostDiscovery.Find(root, source).Installations[0];
            source.Add(root, "b", "Sunshine", null, "registry");
            var hosts = HostDiscovery.Find(root, source).Installations;
            Test.Assert(HostSelection.Choose(hosts, first.Id, null).Selected.Id == first.Id, "new host silently changed selection");
            Test.Assert(HostSelection.Choose(hosts, null, null).RequiresChoice, "multiple installations guessed");
            Test.Assert(HostSelection.Choose(hosts, null, hosts[1].Id).Selected.Id == hosts[1].Id, "running child selection ignored");
            source.Add(root, "c", "Sunshine", HostKind.Sunshine, "managed");
            hosts = HostDiscovery.Find(root, source).Installations;
            Test.Assert(HostSelection.Choose(hosts, "deleted selection", null).Selected.Source == "managed", "managed fallback ignored");
            var none = HostSelection.Choose(hosts, HostSelection.NoneId, hosts[0].Id);
            Test.Assert(none.IsNone && none.Selected == null && !none.RequiresChoice, "none selection still picked a host");

            var vp = new Source(); vp.Add(root, "v", "VibePollo", null, "registry");
            var foundVp = HostDiscovery.Find(root, vp);
            var onlyVp = HostSelection.Choose(foundVp.Installations, foundVp.Installations[0].Id, foundVp.Installations[0].Id);
            Test.Assert(onlyVp.Selected == null && !onlyVp.RequiresChoice && LauncherPolicy.DiscoverySnapshot(foundVp, true).State == HostState.Missing, "VibePollo selected");
            vp.Add(root, "s", "Sunshine", null, "registry");
            Test.Assert(HostSelection.Choose(HostDiscovery.Find(root, vp).Installations, null, null).Selected.Kind == HostKind.Sunshine, "Sunshine not preferred over VibePollo");
        });
        check("remembered host record rejects malformed data and retains portable or none selection", delegate {
            using (var dir = Test.Temp("discovery-state")) {
                var source = new Source(); string path = source.Add(dir, "portable", "Sunshine", null, "browse");
                string id = HostDiscovery.Find(dir, source).Installations[0].Id; StateStore.SetHostSelection(dir, id);
                Test.Assert(StateStore.GetHostSelection(dir) == id && HostInstallation.PathFromId(id).Equals(path, StringComparison.OrdinalIgnoreCase), "portable host cannot be rediscovered");
                File.WriteAllText(StateStore.FilePath(dir), "arbitrary command");
                Test.Assert(StateStore.GetHostSelection(dir) == null, "malformed selected host accepted");
                Test.Assert(Test.Refused<InvalidDataException>(() => StateStore.SetHostSelection(dir, HostSelection.NoneId))
                    && File.ReadAllText(StateStore.FilePath(dir)) == "arbitrary command", "invalid state was overwritten");
                File.Delete(StateStore.FilePath(dir));
                StateStore.SetHostSelection(dir, HostSelection.NoneId);
                Test.Assert(StateStore.GetHostSelection(dir) == HostSelection.NoneId, "explicit none selection not persisted");
            }
        });
    }
}
