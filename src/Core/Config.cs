using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Tomlyn.Syntax;

namespace Annex.Core
{
    sealed class Config
    {
        public const int MaxRegisteredApps = 16;
        public readonly DisplaySettings Display;
        public readonly ResolutionPreset[] Presets;
        public readonly string[] RegisteredApps;

        public Config(DisplaySettings display, ResolutionPreset[] presets, string[] registeredApps)
        {
            Display = display ?? DisplaySettings.Parse(null);
            Presets = presets != null && presets.Length > 0 ? presets : ResolutionPresets.Defaults();
            RegisteredApps = registeredApps ?? Array.Empty<string>();
        }

        public static Config Default() => new Config(DisplaySettings.Parse(null), ResolutionPresets.Defaults(), Array.Empty<string>());

        public static Config Parse(string tomlText)
        {
            if (string.IsNullOrWhiteSpace(tomlText)) return Default();
            ConfigDocument doc = ConfigDocument.Parse(tomlText);
            return new Config(ParseDisplay(doc), ParsePresets(doc), ParseRegisteredApps(doc));
        }

        static DisplaySettings ParseDisplay(ConfigDocument doc)
        {
            DisplaySettings defaults = DisplaySettings.Parse(null);
            int? Number(string key, int fallback) => doc.Value("display", key) switch {
                null => fallback,
                IntegerValueSyntax n when n.Value >= 0 && n.Value <= int.MaxValue => (int)n.Value,
                _ => null
            };
            bool missingWidth = doc.Value("display", "width") == null;
            bool missingHeight = doc.Value("display", "height") == null;
            if (missingWidth != missingHeight || Number("width", defaults.Width) is not int w
                || Number("height", defaults.Height) is not int h || Number("scale", 0) is not int scale)
                return defaults;
            return DisplaySettings.Parse(FormattableString.Invariant($"{w}x{h}x{scale}"));
        }

        static ResolutionPreset[] ParsePresets(ConfigDocument doc) =>
            ResolutionPresets.FromLines(doc.Strings("display", "presets"));

        static string[] ParseRegisteredApps(ConfigDocument doc) =>
            doc.Strings("apps", "registered").Where(p => !string.IsNullOrWhiteSpace(p) && p.Length <= 2048)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxRegisteredApps).ToArray();

        public static string FormatPresetEntry(int width, int height, string tag, int? scale = null)
        {
            string cleanTag = (tag ?? "").Trim();
            if (cleanTag.Length > 24) cleanTag = cleanTag.Substring(0, 24).Trim();
            string dims = width.ToString(CultureInfo.InvariantCulture) + "x" + height.ToString(CultureInfo.InvariantCulture);
            if (scale.HasValue) dims += "x" + scale.Value.ToString(CultureInfo.InvariantCulture);
            return cleanTag.Length > 0 ? dims + " " + cleanTag : dims;
        }

        public string Format()
        {
            string nl = Environment.NewLine;
            return "# Annex configuration" + nl
                + "# Edit and save this file — resolution presets reload automatically." + nl + nl
                + "[display]" + nl
                + "width = " + Display.Width.ToString(CultureInfo.InvariantCulture) + nl
                + "height = " + Display.Height.ToString(CultureInfo.InvariantCulture) + nl
                + "scale = " + Display.Scale.ToString(CultureInfo.InvariantCulture) + nl
                + "# Example: 1920x1080x125 Full HD sets 125% scaling. Omit x125 to keep the current scale." + nl
                + "presets = " + ConfigDocument.FormatStringArray(Presets.Select(p => FormatPresetEntry(p.Width, p.Height, p.Tag, p.Scale)), false, nl) + nl + nl
                + "[apps]" + nl
                + "# Use single quotes for Windows paths, e.g. 'C:\\Games\\game.exe'" + nl
                + "registered = " + ConfigDocument.FormatStringArray(RegisteredApps, true, nl) + nl;
        }
    }

    static class ConfigStore
    {
        public const string FileName = "annex.toml";
        const int MaxFileBytes = 128 * 1024;

        public static string FilePath(string root) => Path.Combine(root, FileName);

        public static Config Load(string root)
        {
            try {
                string text = AtomicFile.TryReadAllText(FilePath(root), MaxFileBytes);
                return text != null ? Config.Parse(text) : Config.Default();
            } catch (Exception) { return Config.Default(); }
        }

        public static string EnsureFile(string root)
        {
            string path = FilePath(root);
            FileLock.WithLock(path, () => {
                if (!File.Exists(path))
                    AtomicFile.WriteAllText(path, Config.Default().Format());
            });
            return path;
        }

        public static void SetDisplay(string root, DisplaySettings display)
        {
            if (display == null) throw new ArgumentNullException(nameof(display));
            string path = FilePath(root);
            FileLock.WithLock(path, () => {
                string updated = ConfigDocument.SetValue(ReadOrDefault(path), "display", "width", display.Width.ToString(CultureInfo.InvariantCulture));
                updated = ConfigDocument.SetValue(updated, "display", "height", display.Height.ToString(CultureInfo.InvariantCulture));
                updated = ConfigDocument.SetValue(updated, "display", "scale", display.Scale.ToString(CultureInfo.InvariantCulture));
                WriteValidated(path, updated);
            });
        }

        public static bool AddPreset(string root, int width, int height, string tag = "")
        {
            if (width < ResolutionPresets.MinDimension || width > ResolutionPresets.MaxDimension
                || height < ResolutionPresets.MinDimension || height > ResolutionPresets.MaxDimension)
                throw new ArgumentOutOfRangeException(nameof(width));
            string path = FilePath(root);
            return FileLock.WithLock(path, () => {
                string existing = ReadOrDefault(path);
                Config current = Config.Parse(existing);
                if (current.Presets.Any(p => p.Width == width && p.Height == height && !p.Scale.HasValue)) return false;
                string entry = Config.FormatPresetEntry(width, height, tag);
                IEnumerable<string> fallbackAll = current.Presets.Select(p => Config.FormatPresetEntry(p.Width, p.Height, p.Tag, p.Scale)).Concat(new[] { entry });
                WriteValidated(path, ConfigDocument.AppendArrayString(existing, "display", "presets", ConfigDocument.FormatString(entry, false), fallbackAll, false));
                return true;
            });
        }

        public static string[] RegisterApp(string root, string executablePath)
        {
            if (string.IsNullOrWhiteSpace(executablePath)) throw new ArgumentException("Executable path is required.", nameof(executablePath));
            string path = FilePath(root);
            return FileLock.WithLock(path, () => {
                string existing = ReadOrDefault(path);
                var list = new List<string>(Config.Parse(existing).RegisteredApps);
                bool alreadyPresent = list.Contains(executablePath, StringComparer.OrdinalIgnoreCase);
                if (list.Count >= Config.MaxRegisteredApps && !alreadyPresent)
                    throw new IOException("The child app list is full (16). Remove an entry from annex.toml before adding another.");
                if (!alreadyPresent) {
                    list.Add(executablePath);
                    WriteValidated(path, ConfigDocument.AppendArrayString(existing, "apps", "registered", ConfigDocument.FormatString(executablePath, true), list, true));
                }
                return list.ToArray();
            });
        }

        static void WriteValidated(string path, string text)
        {
            ConfigDocument.Parse(text);
            AtomicFile.WriteAllText(path, text);
        }

        static string ReadOrDefault(string path) => !File.Exists(path) ? Config.Default().Format()
            : AtomicFile.TryReadAllText(path, MaxFileBytes) ?? throw new IOException("Cannot read annex.toml for editing.");
    }
}
