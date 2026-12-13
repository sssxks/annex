using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Annex.Core
{
    enum HostKind { Sunshine, Apollo, VibePollo }

    sealed class HostCandidate
    {
        public string ExecutablePath, Source, Diagnostic;
        public HostKind? Hint;
        public HostCandidate(string path, HostKind? hint, string source) { ExecutablePath = path; Hint = hint; Source = source; }
    }

    sealed class HostFileMetadata
    {
        public string ProductName, Description, Version, Stamp;
        public HostFileMetadata(string product, string description, string version, string stamp) { ProductName = product ?? ""; Description = description ?? ""; Version = version ?? ""; Stamp = stamp ?? ""; }
    }

    interface IHostDiscoverySource
    {
        IEnumerable<HostCandidate> Candidates(string installRoot);
        bool Exists(string path);
        HostFileMetadata Inspect(string path);
    }

    sealed class HostInstallation
    {
        public string Id { get; }
        public HostKind Kind { get; }
        public string DisplayName => Kind.ToString();
        public string ExecutablePath { get; }
        public string Version { get; }
        public string Source { get; }
        public bool IsManaged { get; internal set; }

        public HostInstallation(string path, HostKind kind, HostFileMetadata metadata, string source)
        {
            ExecutablePath = Path.GetFullPath(path);
            Kind = kind;
            Version = Limit(metadata.Version, 80);
            Source = Limit(source, 40);
            IsManaged = source == "managed";
            Id = kind + "|" + Encode(ExecutablePath.ToUpperInvariant()) + "|" + Encode(Version) + "|" + Encode(Limit(metadata.Stamp, 120));
        }

        static string Encode(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        internal static string Limit(string text, int limit) { text = text ?? ""; return text.Length > limit ? text.Substring(0, limit) : text; }

        public static string PathFromId(string id)
        {
            try {
                if (string.IsNullOrEmpty(id) || id.Length > 4096) return null;
                string[] parts = id.Split('|');
                if (parts.Length != 4 || !Enum.TryParse(parts[0], out HostKind kind) || kind.ToString() != parts[0]) return null;
                var utf8 = new UTF8Encoding(false, true);
                string path = utf8.GetString(Convert.FromBase64String(parts[1]));
                utf8.GetString(Convert.FromBase64String(parts[2]));
                utf8.GetString(Convert.FromBase64String(parts[3]));
                if (!Path.IsPathRooted(path) || !string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase)) return null;
                return Path.GetFullPath(path);
            } catch (Exception) { return null; }
        }
    }

    sealed class HostDiscoveryResult
    {
        public HostInstallation[] Installations;
        public string[] Diagnostics;
    }

    static class HostDiscovery
    {
        static bool IsRootedExe(string path) =>
            !string.IsNullOrWhiteSpace(path) && Path.IsPathRooted(path) && string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase);

        public static HostInstallation FromExecutable(string path, IHostDiscoverySource source)
        {
            if (!IsRootedExe(path) || !source.Exists(path)) throw new InvalidDataException("Choose an installed streaming host EXE.");
            var metadata = source.Inspect(path);
            HostKind? kind = Identify(null, metadata);
            if (!kind.HasValue) throw new InvalidDataException("Could not identify Sunshine, Apollo or VibePollo in this executable's metadata.");
            return new HostInstallation(path, kind.Value, metadata, "browse");
        }

        static HostKind? Identify(HostKind? hint, HostFileMetadata metadata)
        {
            string branding = metadata.ProductName + " " + metadata.Description;
            if (branding.IndexOf("vibepollo", StringComparison.OrdinalIgnoreCase) >= 0) return HostKind.VibePollo;
            if (branding.IndexOf("apollo", StringComparison.OrdinalIgnoreCase) >= 0) return HostKind.Apollo;
            if (branding.IndexOf("sunshine", StringComparison.OrdinalIgnoreCase) >= 0) return hint ?? HostKind.Sunshine;
            return null;
        }

        public static HostDiscoveryResult Find(string installRoot, IHostDiscoverySource source)
        {
            var installations = new List<HostInstallation>();
            var diagnostics = new List<string>();
            void Diagnose(string message) { if (diagnostics.Count < 8) diagnostics.Add(HostInstallation.Limit(message, 240)); }
            try {
                foreach (HostCandidate candidate in source.Candidates(installRoot)) {
                    if (candidate == null) continue;
                    if (!string.IsNullOrEmpty(candidate.Diagnostic)) { Diagnose(candidate.Diagnostic); continue; }
                    try {
                        string path = candidate.ExecutablePath;
                        if (!IsRootedExe(path)) { Diagnose("A host candidate has an invalid executable path."); continue; }
                        path = Path.GetFullPath(path);
                        if (!source.Exists(path)) continue;
                        HostFileMetadata metadata = source.Inspect(path);
                        HostKind? kind = Identify(candidate.Hint, metadata);
                        if (!kind.HasValue) { Diagnose("Could not verify the streaming-host identity at " + path + ". Choose a supported host executable."); continue; }
                        var installation = new HostInstallation(path, kind.Value, metadata, candidate.Source);
                        int existing = installations.FindIndex(h => HostController.SamePath(h.ExecutablePath, path));
                        if (existing >= 0) {
                            bool managed = installations[existing].IsManaged || installation.IsManaged;
                            if (candidate.Source == "registry" && installations[existing].Source != "registry") installations[existing] = installation;
                            installations[existing].IsManaged = managed;
                        } else if (installations.Count < 16) installations.Add(installation);
                        else Diagnose("More than 16 host installations were found. Choose an executable explicitly.");
                    } catch (Exception ex) { Diagnose("A host could not be inspected: " + ex.Message); }
                }
            } catch (Exception ex) { Diagnose("Host discovery did not finish: " + ex.Message); }
            return new HostDiscoveryResult { Installations = installations.ToArray(), Diagnostics = diagnostics.ToArray() };
        }
    }

    sealed class HostSelectionChoice
    {
        public HostInstallation Selected;
        public bool RequiresChoice;
        public bool IsNone;
    }

    static class HostSelection
    {
        public const string NoneId = "none";

        public static HostSelectionChoice Choose(HostInstallation[] candidates, string rememberedId, string runningChildId)
        {
            if (rememberedId == NoneId) return new HostSelectionChoice { IsNone = true };
            candidates = (candidates ?? Array.Empty<HostInstallation>()).Where(Usable).ToArray();
            HostInstallation selected = candidates.FirstOrDefault(h => h.Id == rememberedId)
                ?? candidates.FirstOrDefault(h => h.Id == runningChildId)
                ?? candidates.FirstOrDefault(h => h.IsManaged)
                ?? (candidates.Length == 1 ? candidates[0] : null);
            return new HostSelectionChoice { Selected = selected, RequiresChoice = selected == null && candidates.Length > 1 };
        }

        public static bool Usable(HostInstallation host) => host != null && host.Kind != HostKind.VibePollo;
    }

    sealed class NativeHostDiscovery : IHostDiscoverySource
    {
        readonly Dictionary<string, HostFileMetadata> cache = new Dictionary<string, HostFileMetadata>(StringComparer.OrdinalIgnoreCase);

        static void AddDirectory(List<HostCandidate> list, string directory, HostKind kind, string source)
        {
            if (string.IsNullOrWhiteSpace(directory)) return;
            directory = directory.Trim().Trim('"');
            list.Add(new HostCandidate(Path.Combine(directory, "sunshine.exe"), kind, source));
            if (kind != HostKind.Sunshine) list.Add(new HostCandidate(Path.Combine(directory, kind.ToString().ToLowerInvariant() + ".exe"), kind, source));
        }

        static HostKind? RegistryKind(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            foreach (HostKind kind in new[] { HostKind.VibePollo, HostKind.Apollo, HostKind.Sunshine }) {
                string prefix = kind.ToString();
                if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && (name.Length == prefix.Length || char.IsWhiteSpace(name[prefix.Length])))
                    return kind;
            }
            return null;
        }

        static void RegistryCandidates(List<HostCandidate> list, RegistryHive hive, RegistryView view)
        {
            try {
                using (var baseKey = RegistryKey.OpenBaseKey(hive, view))
                using (var uninstall = baseKey.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall")) {
                    if (uninstall == null) return;
                    foreach (string name in uninstall.GetSubKeyNames()) {
                        try {
                            using (var entry = uninstall.OpenSubKey(name)) {
                                if (entry == null) continue;
                                HostKind? kind = RegistryKind(entry.GetValue("DisplayName") as string);
                                if (!kind.HasValue) continue;
                                AddDirectory(list, entry.GetValue("InstallLocation") as string, kind.Value, "registry");
                                string icon = entry.GetValue("DisplayIcon") as string;
                                if (!string.IsNullOrWhiteSpace(icon)) {
                                    Match m = Regex.Match(icon.Trim(), "^(?:\"([^\"]+\\.exe)\"|(.+\\.exe))(?:,\\s*-?\\d+)?$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
                                    if (m.Success) list.Add(new HostCandidate(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, kind.Value, "registry"));
                                }
                            }
                        } catch (Exception ex) { list.Add(new HostCandidate(null, null, "registry") { Diagnostic = "An installed-host record was inaccessible: " + ex.Message }); }
                    }
                }
            } catch (Exception ex) { list.Add(new HostCandidate(null, null, "registry") { Diagnostic = "An installation registry view could not be read: " + ex.Message }); }
        }

        public IEnumerable<HostCandidate> Candidates(string installRoot)
        {
            var list = new List<HostCandidate>();
            foreach (RegistryHive hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
                foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                    RegistryCandidates(list, hive, view);

            string saved = HostInstallation.PathFromId(StateStore.GetHostSelection(installRoot));
            if (saved != null) list.Add(new HostCandidate(saved, null, "saved"));
            AddDirectory(list, Path.Combine(installRoot, "Sunshine", "Sunshine"), HostKind.Sunshine, "managed");
            AddDirectory(list, Path.Combine(installRoot, "Sunshine"), HostKind.Sunshine, "managed");
            foreach (string folder in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }) {
                if (string.IsNullOrEmpty(folder)) continue;
                foreach (HostKind kind in Enum.GetValues(typeof(HostKind))) AddDirectory(list, Path.Combine(folder, kind.ToString()), kind, "known");
            }
            foreach (string name in Enum.GetNames(typeof(HostKind))) {
                try {
                    foreach (var process in Process.GetProcessesByName(name.ToLowerInvariant())) using (process) {
                        try { list.Add(new HostCandidate(NativeProcess.ProcessPath((uint)process.Id), null, "running")); }
                        catch (InvalidOperationException) { }
                        catch (System.ComponentModel.Win32Exception ex) { if (ex.NativeErrorCode != 5) list.Add(new HostCandidate(null, null, "running") { Diagnostic = "A running host path could not be inspected: " + ex.Message }); }
                        catch (Exception ex) { list.Add(new HostCandidate(null, null, "running") { Diagnostic = "A running host path could not be inspected: " + ex.Message }); }
                    }
                } catch (Exception ex) { list.Add(new HostCandidate(null, null, "running") { Diagnostic = "Running host discovery failed: " + ex.Message }); }
            }
            return list;
        }

        public bool Exists(string path)
        {
            try { return (File.GetAttributes(path) & FileAttributes.Directory) != FileAttributes.Directory; }
            catch (Exception ex) when (ex is FileNotFoundException || ex is DirectoryNotFoundException) { return false; }
        }

        public HostFileMetadata Inspect(string path)
        {
            var file = new FileInfo(path);
            string stamp = file.Length.ToString(CultureInfo.InvariantCulture) + ":" + file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
            lock (cache) { if (cache.TryGetValue(path, out HostFileMetadata cached) && cached.Stamp == stamp) return cached; }
            var version = FileVersionInfo.GetVersionInfo(path);
            file.Refresh();
            string after = file.Length.ToString(CultureInfo.InvariantCulture) + ":" + file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
            if (stamp != after) throw new IOException("The host changed during discovery; refresh its status.");
            var metadata = new HostFileMetadata(version.ProductName, version.FileDescription, version.FileVersion, stamp);
            lock (cache) { cache[path] = metadata; }
            return metadata;
        }
    }
}
