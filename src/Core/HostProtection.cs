using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Annex.Platform;
using Microsoft.Win32.SafeHandles;

namespace Annex.Core
{
    static class HostProtection
    {
        const Check Key = Check.GameInput;
        static readonly string[] KnownFiles = {
            "apps.json", "sunshine.conf", "credentials.json", "private-key.pem", "certificate.pem",
            "sunshine_state.json", "sunshine.log", "sunshine.log.backup"
        };

        static HostInstallation Selected(string root)
        {
            var found = HostDiscovery.Find(root, new NativeHostDiscovery());
            return HostSelection.Choose(found.Installations, StateStore.GetHostSelection(root), null).Selected;
        }

        public static Finding Inspect(string root)
        {
            var host = Selected(root);
            if (host == null || host.IsManaged) return new Finding.Unchecked(Key, "No external host");
            if (!ProfilePermissions.TrustedInstallation(host.ExecutablePath))
                return new Finding.Issue(Key, "Host writable", "Install the streaming host in an administrator-protected folder such as Program Files. Then check again.");
            return InspectProfile(root, host);
        }

        internal static Finding InspectProfile(string root, HostInstallation host)
        {
            string dir = HostProfiles.ExternalDirectory(root, host);
            if (Directory.Exists(Path.GetDirectoryName(dir))) RejectLink(Path.GetDirectoryName(dir));
            if (!Directory.Exists(dir)) return new Finding.Change(Key, "Not set up", ProfileId(host, dir, Array.Empty<string>()));
            RejectLink(dir);
            var files = Files(dir);
            if (Protected(dir, files))
                return new Finding.Ready(Key, "Protected");
            Validate(dir, host, files);
            return new Finding.Change(Key, "Unprotected", ProfileId(host, dir, files));
        }

        // Bind the confirmation to the actual apps, credentials and pairings. Logs can
        // rotate during inspection and do not affect which commands or clients are trusted.
        static string ProfileId(HostInstallation host, string dir, string[] files)
        {
            var entries = files.Where(name => !name.StartsWith("sunshine.log", StringComparison.Ordinal))
                .OrderBy(name => name, StringComparer.Ordinal)
                .Select(name => name + "=" + HostProfiles.Digest(HostProfiles.ReadConfiguration(Path.Combine(dir, name))));
            return HostProfiles.Digest(host.Id + "|" + dir + "|" + string.Join("|", entries));
        }

        static bool Protected(string dir, string[] files) =>
            files.Contains("sunshine.conf", StringComparer.Ordinal) && files.Contains("apps.json", StringComparer.Ordinal)
            && ProfilePermissions.Protected(dir, true) && files.All(name => ProfilePermissions.Protected(Path.Combine(dir, name), false));

        public static bool CanElevate(HostProfile profile)
        {
            if (!ElevationPolicy.CanElevate(profile.Installation.ExecutablePath, profile.ConfigPath)) return false;
            if (!HostController.SamePath(profile.DataDirectory, HostProfiles.ExternalDirectory(profile.InstallRoot, profile.Installation))) return true;
            try {
                RejectLink(Path.GetDirectoryName(profile.DataDirectory));
                RejectLink(profile.DataDirectory);
                return ProfilePermissions.TrustedInstallation(profile.Installation.ExecutablePath) && Protected(profile.DataDirectory, Files(profile.DataDirectory));
            } catch (Exception ex) {
                AppLog.Write("streaming profile permissions: " + ex.Message);
                return false;
            }
        }

        static void RejectLink(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != default)
                throw new IOException("Review the linked profile path " + path + ".");
        }

        static string[] Files(string dir)
        {
            var names = new List<string>();
            foreach (string path in Directory.EnumerateFileSystemEntries(dir)) {
                RejectLink(path);
                string name = Path.GetFileName(path);
                if (!KnownFiles.Contains(name, StringComparer.Ordinal) || Directory.Exists(path)) throw new IOException("Review unexpected profile entry " + name + ".");
                names.Add(name);
            }
            return names.ToArray();
        }

        static void Validate(string dir, HostInstallation host, string[] files)
        {
            if (files.Length == 0) return;
            if (!files.Contains("sunshine.conf", StringComparer.Ordinal) || !files.Contains("apps.json", StringComparer.Ordinal)) throw new IOException("The streaming profile is incomplete. Review " + dir);
            string config = HostProfiles.ReadConfiguration(Path.Combine(dir, "sunshine.conf"));
            string expected = HostProfiles.BuildConfiguration(host.Kind, dir, HostConfiguration.ParsePort(config));
            if (config != expected) throw new IOException("Review custom settings in " + Path.Combine(dir, "sunshine.conf") + " before running this host as administrator.");
            // Apollo rewrites the built-in Desktop entry with an image and UUID.
            string apps = HostProfiles.ReadConfiguration(Path.Combine(dir, "apps.json"));
            const string apollo = @"\A\{""apps"":\[\{""image-path"":""desktop\.png"",""name"":""Desktop"",""uuid"":""[0-9a-fA-F-]{36}""\}\],""env"":\{\},""version"":2\}\z";
            string compact = Regex.Replace(apps, @"[ \r\n\t]+", "", RegexOptions.None, TimeSpan.FromSeconds(1));
            if (compact != HostProfiles.DefaultApps && !Regex.IsMatch(compact, apollo, RegexOptions.None, TimeSpan.FromSeconds(1)))
                throw new IOException("Review custom apps or commands in " + Path.Combine(dir, "apps.json") + " before running this host as administrator.");
        }

        public static string Setup(string root)
        {
            var host = Selected(root);
            if (host == null || host.IsManaged) return "";
            if (!ProfilePermissions.TrustedInstallation(host.ExecutablePath)) return "Install the streaming host in an administrator-protected folder first.";
            if (!(InspectProfile(root, host) is Finding.Change)) return "Streaming profile already protected.";
            return Protect(root, host, null);
        }

        public static void Repair(string root, string expected)
        {
            var host = Selected(root);
            if (host == null || host.IsManaged || !ProfilePermissions.TrustedInstallation(host.ExecutablePath) || !(InspectProfile(root, host) is Finding.Change change) || change.Expected != expected)
                throw new IOException("The selected streaming profile changed. Check again.");
            Protect(root, host, expected);
        }

        static string Protect(string root, HostInstallation host, string expected)
        {
            string dir = HostProfiles.ExternalDirectory(root, host);
            string parent = Path.GetDirectoryName(dir);
            Directory.CreateDirectory(parent);
            using var hosts = ProfilePermissions.Pin(parent, true, false);
            Directory.CreateDirectory(dir);
            using var folder = ProfilePermissions.Pin(dir, true, true);
            string[] files = Files(dir);
            if (expected == null && files.Any(name => name != "sunshine.conf" && name != "apps.json"))
                return "Review paired devices and protect game input in Troubleshoot > Apps.";
            var handles = new List<SafeFileHandle>();
            try {
                foreach (string name in files) handles.Add(ProfilePermissions.Pin(Path.Combine(dir, name), false, true));
                Validate(dir, host, files);
                if (expected != null && expected != ProfileId(host, dir, files))
                    throw new IOException("Streaming credentials or settings changed. Check again.");
                ProfilePermissions.Protect(folder, true);
                if (!new HashSet<string>(files, StringComparer.Ordinal).SetEquals(Files(dir))) throw new IOException("Profile contents changed. Check again.");
                foreach (var file in handles) ProfilePermissions.Protect(file, false);
                if (files.Length == 0) HostProfiles.Prepare(root, host, HostPorts.Occupied());
            } finally {
                foreach (var file in handles) file.Dispose();
            }
            if (!(InspectProfile(root, host) is Finding.Ready)) throw new IOException("Could not verify the streaming profile permissions.");
            return "Streaming profile protected. Restart the streaming host to apply.";
        }
    }
}
