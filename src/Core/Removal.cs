using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Forms;
using Annex.Platform;
using Microsoft.VisualBasic.FileIO;

namespace Annex.Core
{
    // Only the unelevated interactive process recycles application files. Never
    // recursively remove the installation root: it may be a repository or Downloads.
    sealed class Removal
    {
        readonly string root;
        readonly string[] profiles;
        readonly string sunshine;

        public bool Settings { get; set; } = true;
        public bool Sunshine { get; set; }
        public bool Profiles { get; set; }
        public bool HasProfiles => profiles.Length != 0;
        public bool HasSunshine => sunshine != null;

        public Removal(string directory, string localData)
        {
            root = InstallationIdentity.Normalize(directory);
            string parent = Path.Combine(root, "Sunshine");
            string host = Path.Combine(parent, "Sunshine");
            if (PlainDirectory(parent) && OwnedSunshine(host)) {
                sunshine = host;
                Sunshine = true;
            }
            string data = Path.Combine(localData, "Annex");
            profiles = PlainDirectory(data) ? new[] { "Chrome", "Brave", "Edge", "VSCode" }
                .Select(name => Path.Combine(data, name + "-Child")).Where(PlainDirectory).ToArray() : Array.Empty<string>();
        }

        static bool OwnedSunshine(string path)
        {
            if (!PlainDirectory(path)) return false;
            string marker = Path.Combine(path, SunshineInstaller.Marker);
            return File.Exists(marker) && (File.GetAttributes(marker) & FileAttributes.ReparsePoint) == default
                && AtomicFile.TryReadAllText(marker, 64) == "Annex Sunshine";
        }

        static bool PlainDirectory(string path) =>
            Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == default;

        internal IEnumerable<string> Files()
        {
            yield return "launcher.log";
            yield return "autostart.log";
            if (Settings) yield return "annex.toml";
            string shim = Path.Combine(root, "Annex.com");
            if (File.Exists(shim) && FileVersionInfo.GetVersionInfo(shim).OriginalFilename == "Annex.Cli.exe") yield return "Annex.com";
        }

        static void RecycleFile(string path)
        {
            if (!File.Exists(path)) return;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != default) throw new IOException("Review the linked file " + path);
            FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
        }

        static void RecycleFolder(string path)
        {
            if (!PlainDirectory(path) || !PlainDirectory(Path.GetDirectoryName(path))) throw new IOException("Review the folder " + path);
            FileSystem.DeleteDirectory(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
        }

        public void Finish()
        {
            WindowsSettings.EnsureSignedOut();
            if (!InstallationIdentity.SameRoot(root, InstallationIdentity.Load()))
                throw new IOException("The registered Annex folder changed.");
            string link = HelperShortcut.StartupPath;
            if (File.Exists(link) && HelperShortcut.Inspect(link, root) is Finding.Ready) RecycleFile(link);
            if (Sunshine && HasSunshine && OwnedSunshine(sunshine)) RecycleFolder(sunshine);
            if (Profiles) foreach (string profile in profiles) RecycleFolder(profile);
            foreach (string name in Files()) RecycleFile(Path.Combine(root, name));
            // Keep the recovery snapshot and registration until the original
            // image has closed. The temporary copy has no path argument.
            string copy = Path.Combine(Path.GetTempPath(), "Annex-Uninstall-" + Guid.NewGuid().ToString("N") + ".exe");
            string pid = Win32.GetCurrentProcessId().ToString(CultureInfo.InvariantCulture);
            using var ready = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Annex.Uninstall." + pid);
            File.Copy(Application.ExecutablePath, copy);
            File.SetAttributes(copy, FileAttributes.Temporary);
            var info = new ProcessStartInfo(copy, "--finish-uninstall " + pid + (Settings ? " remove" : " keep")) {
                UseShellExecute = false, WorkingDirectory = Path.GetTempPath()
            };
            using var child = Process.Start(info);
            if (child == null || !ready.WaitOne(10000)) throw new IOException("Could not start the temporary uninstaller. Run uninstall again.");
        }

        static bool Matches(string path)
        {
            using var sha = SHA256.Create();
            using var original = File.OpenRead(path);
            using var copy = File.OpenRead(Application.ExecutablePath);
            return sha.ComputeHash(original).SequenceEqual(sha.ComputeHash(copy));
        }

        public static int FinishAfterExit(string[] args)
        {
            if (args.Length != 3 || !uint.TryParse(args[1], out uint pid) || pid > int.MaxValue ||
                (args[2] != "keep" && args[2] != "remove") ||
                !Path.GetFileName(Application.ExecutablePath).StartsWith("Annex-Uninstall-", StringComparison.Ordinal)) return 2;
            string folder = InstallationIdentity.Load();
            if (folder == null) return 2;
            string exe = Path.Combine(folder, "Annex.exe");
            using var parent = Process.GetProcessById((int)pid);
            if (!HostController.SamePath(NativeProcess.ProcessPath(pid), exe) || parent.SessionId != NativeProcess.CurrentSession() || !Matches(exe)) return 2;
            using var ready = EventWaitHandle.OpenExisting(@"Local\Annex.Uninstall." + args[1]);
            ready.Set();
            if (!parent.WaitForExit(15000)) throw new IOException("Annex did not exit. Try uninstall again.");
            if (!InstallationIdentity.SameRoot(folder, InstallationIdentity.Load()) || !Matches(exe))
                throw new IOException("Annex changed during removal. Review the registered folder.");
            WindowsSettings.EnsureSignedOut();
            FileLock.WithLock(StateStore.FilePath(folder), () => {
                var snapshot = StateStore.ReadRequired(folder).Setup;
                if (snapshot == null || !snapshot.Encode().SequenceEqual(new SetupSnapshot().Encode()))
                    throw new IOException("Windows restore is incomplete. Run uninstall again.");
                RecycleFile(exe);
                if (args[2] == "remove") RecycleFile(StateStore.FilePath(folder));
                else StateStore.Update(folder, data => data.Setup = null, required: true);
                InstallationIdentity.Remove(InstallationIdentity.RecordPath, folder);
            });
            return 0;
        }
    }
}
