using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Annex.Platform;

namespace Annex.Core
{
    enum AppKind { Chrome, Edge, VSCode, Steam, WallpaperEngine, Other }
    enum AppLaunchState { Pending, Dispatched, EarlyExit, OtherSession, InspectionDenied, Failed }
    sealed class AppLaunchResult
    {
        public readonly AppLaunchState State; public readonly string Message;
        public AppLaunchResult(AppLaunchState state, string message) { State = state; Message = HostInstallation.Limit(message, 512); }
    }
    sealed class App
    {
        public readonly string Id, DisplayName, ExecutablePath; public readonly AppKind Kind; public readonly string[] Arguments;
        public App(string path, AppKind kind) : this(path, kind, Array.Empty<string>()) { }
        public App(string path, AppKind kind, string[] arguments) {
            if (arguments == null || arguments.Length != 0) throw new ArgumentException("Registered apps cannot supply command text or flags.", nameof(arguments));
            ExecutablePath = AppCatalog.ValidatePath(path); Kind = kind; Arguments = Array.Empty<string>();
            DisplayName = FormatName(ExecutablePath, kind);
            var info = new FileInfo(ExecutablePath); Id = HostProfiles.Digest(ExecutablePath.ToUpperInvariant() + "|" + kind + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks);
        }
        static string FormatName(string path, AppKind kind) {
            if (kind == AppKind.WallpaperEngine) return "Wallpaper Engine";
            if (kind == AppKind.VSCode) {
                string file = Path.GetFileName(path);
                if (string.Equals(file, "Code - Insiders.exe", StringComparison.OrdinalIgnoreCase)) return "VS Code Insiders";
                if (string.Equals(file, "VSCodium.exe", StringComparison.OrdinalIgnoreCase)) return "VSCodium";
                return "VS Code";
            }
            if (kind == AppKind.Other) return HostInstallation.Limit(Path.GetFileNameWithoutExtension(path), 80);
            return kind.ToString();
        }
    }
    interface IAppDiscoverySource { IEnumerable<App> Candidates(); }
    static class AppCatalog
    {
        public static string ValidatePath(string path) {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) || !string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Choose an installed .exe file. Shortcuts and scripts are not supported.", nameof(path));
            path = Path.GetFullPath(path);
            if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.Substring(2).Contains(":")) throw new ArgumentException("Choose an executable on a local drive.", nameof(path));
            string name = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
            if (new[] { "cmd", "powershell", "pwsh", "wscript", "cscript", "mshta", "wsl", "bash", "rundll32", "regsvr32" }.Contains(name, StringComparer.Ordinal)) throw new ArgumentException("Choose the app itself, rather than a shell or script runner.", nameof(path));
            if (!File.Exists(path)) throw new FileNotFoundException("The selected app is no longer installed."); return path;
        }
        public static App Register(string path) { path = ValidatePath(path); return new App(path, NativeAppDiscovery.Classify(path)); }
        public static App[] Find(IAppDiscoverySource source) {
            var result = new List<App>(); foreach (App app in source.Candidates()) if (app != null && !result.Any(a => HostController.SamePath(a.ExecutablePath, app.ExecutablePath)) && result.Count < 16) result.Add(app); return result.ToArray();
        }
        public static string[] LoadRegistered(string path) {
            try { if (!File.Exists(path) || new FileInfo(path).Length > 65536) return Array.Empty<string>(); return File.ReadAllLines(path).Take(16).Select(line => Encoding.UTF8.GetString(Convert.FromBase64String(line))).Where(p => p.Length <= 2048).ToArray(); }
            catch (Exception) { return Array.Empty<string>(); }
        }
        public static void SaveRegistered(string path, IEnumerable<string> paths) { File.WriteAllLines(path, paths.Distinct(StringComparer.OrdinalIgnoreCase).Take(16).Select(p => Convert.ToBase64String(Encoding.UTF8.GetBytes(p))), new UTF8Encoding(false)); }
    }
    sealed class NativeAppDiscovery : IAppDiscoverySource
    {
        public static AppKind Classify(string path) {
            var info = FileVersionInfo.GetVersionInfo(path); string branding = (info.ProductName ?? "") + " " + (info.FileDescription ?? "");
            string file = Path.GetFileName(path);
            if (branding.IndexOf("Google Chrome", StringComparison.OrdinalIgnoreCase) >= 0) return AppKind.Chrome;
            if (branding.IndexOf("Microsoft Edge", StringComparison.OrdinalIgnoreCase) >= 0) return AppKind.Edge;
            if ((string.Equals(file, "Code.exe", StringComparison.OrdinalIgnoreCase) || string.Equals(file, "Code - Insiders.exe", StringComparison.OrdinalIgnoreCase)) && branding.IndexOf("Visual Studio Code", StringComparison.OrdinalIgnoreCase) >= 0) return AppKind.VSCode;
            if (string.Equals(file, "VSCodium.exe", StringComparison.OrdinalIgnoreCase) && branding.IndexOf("VSCodium", StringComparison.OrdinalIgnoreCase) >= 0) return AppKind.VSCode;
            if (branding.IndexOf("Wallpaper Engine", StringComparison.OrdinalIgnoreCase) >= 0) return AppKind.WallpaperEngine;
            if (string.Equals(file, "steam.exe", StringComparison.OrdinalIgnoreCase) && branding.IndexOf("Steam", StringComparison.OrdinalIgnoreCase) >= 0) return AppKind.Steam;
            return AppKind.Other;
        }
        public IEnumerable<App> Candidates() {
            var paths = new List<string>();
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            foreach (string folder in new[] { programFiles, programFilesX86, localAppData }) {
                if (string.IsNullOrEmpty(folder)) continue;
                paths.Add(Path.Combine(folder, "Google", "Chrome", "Application", "chrome.exe")); paths.Add(Path.Combine(folder, "Microsoft", "Edge", "Application", "msedge.exe"));
            }
            string localPrograms = string.IsNullOrEmpty(localAppData) ? null : Path.Combine(localAppData, "Programs");
            foreach (string folder in new[] { localPrograms, programFiles, programFilesX86 }) {
                if (string.IsNullOrEmpty(folder)) continue;
                paths.Add(Path.Combine(folder, "Microsoft VS Code", "Code.exe"));
                paths.Add(Path.Combine(folder, "Microsoft VS Code Insiders", "Code - Insiders.exe"));
                paths.Add(Path.Combine(folder, "VSCodium", "VSCodium.exe"));
            }
            string steam = programFilesX86 + @"\Steam";
            try { using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam")) if (key != null && key.GetValue("SteamPath") is string) steam = ((string)key.GetValue("SteamPath")).Replace('/', '\\'); } catch (System.Security.SecurityException) { } catch (UnauthorizedAccessException) { }
            paths.Add(Path.Combine(steam, "steam.exe")); var libraries = new List<string> { steam };
            try { string file = Path.Combine(steam, "steamapps", "libraryfolders.vdf"); if (File.Exists(file) && new FileInfo(file).Length < 1024 * 1024) foreach (Match match in Regex.Matches(File.ReadAllText(file), "\"path\"\\s*\"([^\"]+)\"", RegexOptions.None, TimeSpan.FromSeconds(1))) libraries.Add(match.Groups[1].Value.Replace(@"\\", @"\")); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            foreach (string library in libraries) { paths.Add(Path.Combine(library, "steamapps", "common", "wallpaper_engine", "wallpaper64.exe")); paths.Add(Path.Combine(library, "steamapps", "common", "wallpaper_engine", "wallpaper32.exe")); }
            foreach (string path in paths.Distinct(StringComparer.OrdinalIgnoreCase)) { App app = null; try { if (File.Exists(path)) app = AppCatalog.Register(path); } catch (ArgumentException) { } catch (IOException) { } catch (UnauthorizedAccessException) { } if (app != null) yield return app; }
        }
    }
    sealed class AppLaunchSpec
    {
        public readonly string Executable, WorkingDirectory; public readonly string[] Arguments; public readonly AppKind Kind;
        public AppLaunchSpec(string executable, string[] arguments, string directory, AppKind kind) { Executable = executable; Arguments = (string[])arguments.Clone(); WorkingDirectory = directory; Kind = kind; }
    }
    static class AppLauncher
    {
        public static string VSCodeAppDataRoot(string localAppData) {
            return Path.Combine(Path.GetFullPath(localAppData), "Annex", "VSCode-Child");
        }
        public static string VSCodeUserDataPath(string executablePath, string localAppData) {
            string file = Path.GetFileName(executablePath);
            string folder = string.Equals(file, "Code - Insiders.exe", StringComparison.OrdinalIgnoreCase) ? "Code - Insiders"
                : string.Equals(file, "VSCodium.exe", StringComparison.OrdinalIgnoreCase) ? "VSCodium"
                : "Code";
            return Path.Combine(VSCodeAppDataRoot(localAppData), folder);
        }
        public static AppLaunchSpec Build(App app, string localAppData) {
            AppCatalog.ValidatePath(app.ExecutablePath);
            if (new App(app.ExecutablePath, app.Kind).Id != app.Id) throw new IOException("The selected app changed. Refresh and choose it again.");
            string[] arguments = Array.Empty<string>();
            if (app.Kind == AppKind.Chrome || app.Kind == AppKind.Edge) {
                string profile = Path.Combine(Path.GetFullPath(localAppData), "Annex", app.Kind + "-Child"); Directory.CreateDirectory(profile); arguments = new[] { "--user-data-dir=" + profile };
            } else if (app.Kind == AppKind.VSCode) {
                string profile = VSCodeUserDataPath(app.ExecutablePath, localAppData); Directory.CreateDirectory(profile); arguments = new[] { "--user-data-dir=" + profile };
            }
            return new AppLaunchSpec(app.ExecutablePath, arguments, Path.GetDirectoryName(app.ExecutablePath), app.Kind);
        }
        public static AppLaunchResult Ownership(AppLaunchSpec spec, int session, ProcessInfo[] processes) {
            if (spec.Kind != AppKind.Steam) return null;
            foreach (var process in processes) {
                if (process.InspectionDenied) return new AppLaunchResult(AppLaunchState.InspectionDenied, "Windows could not inspect an existing Steam process. Close Steam yourself if needed, then retry. No app was stopped.");
                if (process.SessionId != session && HostController.SamePath(process.ExecutablePath, spec.Executable)) return new AppLaunchResult(AppLaunchState.OtherSession, "Steam is already running on another desktop. Exit Steam there yourself, then open it here. Games, account sign-in and anti-cheat support still depend on Steam and the game.");
            }
            return null;
        }
        public static AppLaunchResult Launch(AppLaunchSpec spec, uint approvedChild, Func<uint> currentChild, Func<AppLaunchSpec, AppLaunchResult> start) {
            try { uint current = currentChild(); if (approvedChild == 0 || approvedChild > int.MaxValue || current != approvedChild) return new AppLaunchResult(AppLaunchState.Failed, "The Annex desktop changed. Reconnect and choose the app again."); return start(spec); }
            catch (Exception ex) { return new AppLaunchResult(AppLaunchState.Failed, "Could not open the app: " + ex.Message); }
        }
        public static AppLaunchResult NativeStart(AppLaunchSpec spec) {
            var ownership = Ownership(spec, NativeProcess.CurrentSession(), NativeProcess.Processes(spec.Executable)); if (ownership != null) return ownership;
            AppCatalog.ValidatePath(spec.Executable);
            using (var process = Process.Start(new ProcessStartInfo(spec.Executable, NativeArguments.Join(spec.Arguments)) { UseShellExecute = true, WorkingDirectory = spec.WorkingDirectory })) {
                if (process == null) return new AppLaunchResult(AppLaunchState.Failed, "Windows returned no app process. Check the Annex desktop for an existing window.");
                if (process.WaitForExit(600)) return new AppLaunchResult(AppLaunchState.EarlyExit, "The app launcher exited (code " + process.ExitCode + "). Check for an existing window in the Annex desktop. If none appears, the app may require its own launcher or may not support this session.");
                if (process.SessionId != NativeProcess.CurrentSession()) return new AppLaunchResult(AppLaunchState.Failed, "The app did not remain in the Annex desktop.");
                return new AppLaunchResult(AppLaunchState.Dispatched, spec.Kind == AppKind.WallpaperEngine ? "Wallpaper Engine was launched in the Annex desktop. Check its UI and RDP monitor mapping; its settings may also affect the main desktop." : "The app was launched in the Annex desktop. Check its window there; a running process does not verify rendering, sign-in or game compatibility.");
            }
        }
    }
}
