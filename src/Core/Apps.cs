using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Annex.Core
{
    enum AppKind { Chrome, Edge, VSCode, Steam, WallpaperEngine, Other, Brave }
    enum AppLaunchState { Pending, Dispatched, EarlyExit, OtherSession, InspectionDenied, Failed }

    sealed class AppLaunchResult
    {
        public readonly AppLaunchState State;
        public readonly string Message;
        public AppLaunchResult(AppLaunchState state, string message) { State = state; Message = HostInstallation.Limit(message, 512); }
    }

    sealed class App
    {
        public readonly string Id, DisplayName, ExecutablePath;
        public readonly AppKind Kind;

        public App(string path, AppKind kind)
        {
            ExecutablePath = AppCatalog.ValidatePath(path);
            Kind = kind;
            DisplayName = FormatName(ExecutablePath, kind);
            var info = new FileInfo(ExecutablePath);
            Id = HostProfiles.Digest(ExecutablePath.ToUpperInvariant() + "|" + kind + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks);
        }

        static string FormatName(string path, AppKind kind)
        {
            if (kind == AppKind.WallpaperEngine) return "Wallpaper Engine";
            if (kind == AppKind.VSCode) {
                string variant = AppLauncher.VSCodeVariant(path);
                return variant == "Code - Insiders" ? "VS Code Insiders" : variant == "VSCodium" ? "VSCodium" : "VS Code";
            }
            return kind == AppKind.Other ? HostInstallation.Limit(Path.GetFileNameWithoutExtension(path), 80) : kind.ToString();
        }
    }

    static class AppCatalog
    {
        static readonly string[] BlockedShells = { "cmd", "powershell", "pwsh", "wscript", "cscript", "mshta", "wsl", "bash", "rundll32", "regsvr32" };

        public static string ValidatePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) || !string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Choose an installed .exe file. Shortcuts and scripts are not supported.", nameof(path));
            path = Path.GetFullPath(path);
            if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.Substring(2).Contains(":"))
                throw new ArgumentException("Choose an executable on a local drive.", nameof(path));
            if (BlockedShells.Contains(Path.GetFileNameWithoutExtension(path).ToLowerInvariant(), StringComparer.Ordinal))
                throw new ArgumentException("Choose the app itself, rather than a shell or script runner.", nameof(path));
            if (!File.Exists(path)) throw new FileNotFoundException("The selected app is no longer installed.");
            return path;
        }

        public static App Register(string path) { path = ValidatePath(path); return new App(path, NativeAppDiscovery.Classify(path)); }

        public static App[] Find()
        {
            var result = new List<App>();
            foreach (App app in NativeAppDiscovery.Candidates())
                if (app != null && !result.Any(a => HostController.SamePath(a.ExecutablePath, app.ExecutablePath)) && result.Count < 16)
                    result.Add(app);
            return result.ToArray();
        }
    }

    static class NativeAppDiscovery
    {
        public static AppKind Classify(string path)
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            string branding = (info.ProductName ?? "") + " " + (info.FileDescription ?? ""), file = Path.GetFileName(path);
            if (string.Equals(file, "brave.exe", StringComparison.OrdinalIgnoreCase) && branding.IndexOf("Brave Browser", StringComparison.OrdinalIgnoreCase) >= 0) return AppKind.Brave;
            if (branding.IndexOf("Google Chrome", StringComparison.OrdinalIgnoreCase) >= 0) return AppKind.Chrome;
            if (branding.IndexOf("Microsoft Edge", StringComparison.OrdinalIgnoreCase) >= 0) return AppKind.Edge;
            if ((string.Equals(file, "Code.exe", StringComparison.OrdinalIgnoreCase) || string.Equals(file, "Code - Insiders.exe", StringComparison.OrdinalIgnoreCase)) && branding.IndexOf("Visual Studio Code", StringComparison.OrdinalIgnoreCase) >= 0) return AppKind.VSCode;
            if (string.Equals(file, "VSCodium.exe", StringComparison.OrdinalIgnoreCase) && branding.IndexOf("VSCodium", StringComparison.OrdinalIgnoreCase) >= 0) return AppKind.VSCode;
            if (branding.IndexOf("Wallpaper Engine", StringComparison.OrdinalIgnoreCase) >= 0) return AppKind.WallpaperEngine;
            if (string.Equals(file, "steam.exe", StringComparison.OrdinalIgnoreCase) && branding.IndexOf("Steam", StringComparison.OrdinalIgnoreCase) >= 0) return AppKind.Steam;
            return AppKind.Other;
        }

        public static IEnumerable<App> Candidates()
        {
            var paths = new List<string>();
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            foreach (string folder in new[] { pf, pf86, local }) {
                if (string.IsNullOrEmpty(folder)) continue;
                paths.Add(Path.Combine(folder, "BraveSoftware", "Brave-Browser", "Application", "brave.exe"));
                paths.Add(Path.Combine(folder, "Google", "Chrome", "Application", "chrome.exe"));
                paths.Add(Path.Combine(folder, "Microsoft", "Edge", "Application", "msedge.exe"));
            }
            string localPrograms = string.IsNullOrEmpty(local) ? null : Path.Combine(local, "Programs");
            foreach (string folder in new[] { localPrograms, pf, pf86 }) {
                if (string.IsNullOrEmpty(folder)) continue;
                paths.Add(Path.Combine(folder, "Microsoft VS Code", "Code.exe"));
                paths.Add(Path.Combine(folder, "Microsoft VS Code Insiders", "Code - Insiders.exe"));
                paths.Add(Path.Combine(folder, "VSCodium", "VSCodium.exe"));
            }
            string steam = pf86 + @"\Steam";
            try { using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam")) if (key?.GetValue("SteamPath") is string s) steam = s.Replace('/', '\\'); }
            catch (Exception ex) when (ex is System.Security.SecurityException || ex is UnauthorizedAccessException) { }
            paths.Add(Path.Combine(steam, "steam.exe"));
            var libraries = new List<string> { steam };
            try {
                string file = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
                if (File.Exists(file) && new FileInfo(file).Length < 1024 * 1024)
                    foreach (Match m in Regex.Matches(File.ReadAllText(file), "\"path\"\\s*\"([^\"]+)\"", RegexOptions.None, TimeSpan.FromSeconds(1)))
                        libraries.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
            } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            foreach (string lib in libraries) {
                paths.Add(Path.Combine(lib, "steamapps", "common", "wallpaper_engine", "wallpaper64.exe"));
                paths.Add(Path.Combine(lib, "steamapps", "common", "wallpaper_engine", "wallpaper32.exe"));
            }
            foreach (string path in paths.Distinct(StringComparer.OrdinalIgnoreCase)) {
                App app = null;
                try { if (File.Exists(path)) app = AppCatalog.Register(path); }
                catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is UnauthorizedAccessException) { }
                if (app != null) yield return app;
            }
        }
    }

    sealed class AppLaunchSpec
    {
        public readonly string Executable, WorkingDirectory;
        public readonly string[] Arguments;
        public readonly AppKind Kind;
        public AppLaunchSpec(string executable, string[] arguments, string directory, AppKind kind)
        { Executable = executable; Arguments = (string[])arguments.Clone(); WorkingDirectory = directory; Kind = kind; }
    }

    static class AppLauncher
    {
        internal static string VSCodeVariant(string executablePath)
        {
            string file = Path.GetFileName(executablePath);
            if (string.Equals(file, "Code - Insiders.exe", StringComparison.OrdinalIgnoreCase)) return "Code - Insiders";
            return string.Equals(file, "VSCodium.exe", StringComparison.OrdinalIgnoreCase) ? "VSCodium" : "Code";
        }

        public static string VSCodeAppDataRoot(string localAppData) => Path.Combine(Path.GetFullPath(localAppData), "Annex", "VSCode-Child");
        public static string VSCodeUserDataPath(string executablePath, string localAppData) => Path.Combine(VSCodeAppDataRoot(localAppData), VSCodeVariant(executablePath));

        public static AppLaunchSpec Build(App app, string localAppData)
        {
            if (new App(app.ExecutablePath, app.Kind).Id != app.Id) throw new IOException("The selected app changed. Refresh and choose it again.");
            string[] arguments = Array.Empty<string>();
            if (app.Kind == AppKind.Brave || app.Kind == AppKind.Chrome || app.Kind == AppKind.Edge || app.Kind == AppKind.VSCode) {
                string profile = app.Kind == AppKind.VSCode
                    ? VSCodeUserDataPath(app.ExecutablePath, localAppData)
                    : Path.Combine(Path.GetFullPath(localAppData), "Annex", app.Kind + "-Child");
                Directory.CreateDirectory(profile);
                arguments = new[] { "--user-data-dir=" + profile };
            }
            return new AppLaunchSpec(app.ExecutablePath, arguments, Path.GetDirectoryName(app.ExecutablePath), app.Kind);
        }

        public static AppLaunchSpec BraveTaskbar(App app, string localAppData, bool child)
        {
            if (app.Kind != AppKind.Brave) throw new ArgumentException("Expected Brave Browser.", nameof(app));
            const string source = "--source-shortcut-location=taskbar";
            string[] arguments = child ? Build(app, localAppData).Arguments.Concat(new[] { source }).ToArray() : new[] { source };
            return new AppLaunchSpec(app.ExecutablePath, arguments, Path.GetDirectoryName(app.ExecutablePath), app.Kind);
        }

        public static AppLaunchResult Ownership(AppLaunchSpec spec, int session, ProcessInfo[] processes)
        {
            if (spec.Kind != AppKind.Steam) return null;
            foreach (var process in processes) {
                if (process.InspectionDenied) return new AppLaunchResult(AppLaunchState.InspectionDenied, "Cannot verify which desktop is running Steam.");
                if (process.SessionId != session && HostController.SamePath(process.ExecutablePath, spec.Executable))
                    return new AppLaunchResult(AppLaunchState.OtherSession, "Close Steam on the other desktop and try again.");
            }
            return null;
        }

        public static AppLaunchResult Launch(AppLaunchSpec spec, uint approvedChild, Func<uint> currentChild, Func<AppLaunchSpec, AppLaunchResult> start)
        {
            try {
                if (approvedChild == 0 || approvedChild > int.MaxValue || currentChild() != approvedChild)
                    return new AppLaunchResult(AppLaunchState.Failed, "The Annex desktop changed. Reconnect and choose the app again.");
                return start(spec);
            } catch (Exception ex) { return new AppLaunchResult(AppLaunchState.Failed, "Could not open the app: " + ex.Message); }
        }

        public static AppLaunchResult NativeStart(AppLaunchSpec spec)
        {
            var ownership = Ownership(spec, NativeProcess.CurrentSession(), NativeProcess.Processes(spec.Executable));
            if (ownership != null) return ownership;
            AppCatalog.ValidatePath(spec.Executable);
            using (var process = Process.Start(new ProcessStartInfo(spec.Executable, NativeArguments.Join(spec.Arguments)) { UseShellExecute = true, WorkingDirectory = spec.WorkingDirectory })) {
                if (process == null) return new AppLaunchResult(AppLaunchState.Failed, "No new process. Check for an existing app window.");
                if (process.WaitForExit(600)) return new AppLaunchResult(AppLaunchState.EarlyExit, "Launch process returned " + process.ExitCode + ". Check for an existing app window.");
                if (process.SessionId != NativeProcess.CurrentSession()) return new AppLaunchResult(AppLaunchState.Failed, "The app did not remain in the Annex desktop.");
                return new AppLaunchResult(AppLaunchState.Dispatched, spec.Kind == AppKind.WallpaperEngine
                    ? "Wallpaper Engine was launched in the Annex desktop. Check its UI and RDP monitor mapping; its settings may also affect the main desktop."
                    : "App started in the Annex desktop.");
            }
        }
    }
}
