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
        public bool AutoStartDesktop { get; private set; } = true;
        public string AddressKey { get; private set; }
        public string CustomHost { get; private set; }
        public string SingBoxUrl { get; private set; }
        public readonly ResolutionPreset[] Presets;
        public readonly string[] RegisteredApps;

        public Config(DisplaySettings display, ResolutionPreset[] presets, string[] registeredApps)
        {
            Display = display ?? DisplaySettings.Parse(null);
            Presets = presets != null && presets.Length > 0 ? presets : ResolutionPresets.Defaults();
            RegisteredApps = registeredApps ?? Array.Empty<string>();
        }

        public static Config Default() => new Config(DisplaySettings.Parse(null), ResolutionPresets.Defaults(), Array.Empty<string>());

        public static Config Parse(string tomlText, bool requireDisplay = false)
        {
            if (!requireDisplay && string.IsNullOrWhiteSpace(tomlText)) return Default();
            ConfigDocument doc = ConfigDocument.Parse(tomlText);
            if (doc.Value("launcher", "auto_connect") != null)
                throw new InvalidDataException("Rename launcher.auto_connect to launcher.auto_start_desktop in annex.toml.");
            return new Config(ParseDisplay(doc, requireDisplay), ParsePresets(doc), ParseRegisteredApps(doc)) {
                AutoStartDesktop = doc.Value("launcher", "auto_start_desktop") switch {
                    null => true,
                    BooleanValueSyntax flag => flag.Value,
                    _ => throw new InvalidDataException("launcher.auto_start_desktop must be true or false.")
                },
                AddressKey = (doc.Value("streaming", "address") as StringValueSyntax)?.Value,
                CustomHost = (doc.Value("streaming", "custom_host") as StringValueSyntax)?.Value,
                SingBoxUrl = (doc.Value("sing_box", "api_url") as StringValueSyntax)?.Value
            };
        }

        static DisplaySettings ParseDisplay(ConfigDocument doc, bool requireDisplay)
        {
            ValueSyntax width = doc.Value("display", "width"), height = doc.Value("display", "height");
            ValueSyntax scale = doc.Value("display", "scale");
            if (!requireDisplay && width == null && height == null && scale == null) return DisplaySettings.Parse(null);
            if (width is not IntegerValueSyntax w || height is not IntegerValueSyntax h
                || w.Value < ResolutionPresets.MinDimension || w.Value > ResolutionPresets.MaxDimension
                || h.Value < ResolutionPresets.MinDimension || h.Value > ResolutionPresets.MaxDimension)
                throw new InvalidDataException("display.width and height must both be integers from 200 to 8192.");
            int dpi = scale switch {
                StringValueSyntax name when string.Equals(name.Value, "auto", StringComparison.OrdinalIgnoreCase) => DisplaySettings.AutoScale,
                IntegerValueSyntax percent when percent.Value >= 100 && percent.Value <= 500 => (int)percent.Value,
                _ => throw new InvalidDataException("display.scale must be 100–500 or \"auto\".")
            };
            return new DisplaySettings((int)w.Value, (int)h.Value, dpi);
        }

        static ResolutionPreset[] ParsePresets(ConfigDocument doc)
        {
            ValueSyntax presets = doc.Value("display", "presets");
            if (presets == null) return ResolutionPresets.Defaults();
            if (presets is not ArraySyntax array) throw new InvalidDataException("display.presets must be an array.");
            return ResolutionPresets.FromLines(array.Items.Select(item => (item.Value as StringValueSyntax)?.Value));
        }

        internal static string[] ParseRegisteredApps(ConfigDocument doc) =>
            doc.Strings("apps", "registered").Where(p => !string.IsNullOrWhiteSpace(p) && p.Length <= 2048)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxRegisteredApps).ToArray();

        public static string FormatPresetEntry(int width, int height, string tag, int scale)
        {
            string cleanTag = (tag ?? "").Trim();
            if (cleanTag.Length > 24) cleanTag = cleanTag.Substring(0, 24).Trim();
            string dims = width.ToString(CultureInfo.InvariantCulture) + "x" + height.ToString(CultureInfo.InvariantCulture);
            dims += "x" + DisplaySettings.ScaleName(scale);
            return cleanTag.Length > 0 ? dims + " " + cleanTag : dims;
        }

        public string Format()
        {
            string nl = Environment.NewLine;
            return "# Annex configuration" + nl
                + "# Save to apply display settings and refresh presets. Use scale = \"auto\" or 100–500." + nl + nl
                + "[launcher]" + nl
                + "auto_start_desktop = " + (AutoStartDesktop ? "true" : "false") + nl + nl
                + "[display]" + nl
                + "width = " + Display.Width.ToString(CultureInfo.InvariantCulture) + nl
                + "height = " + Display.Height.ToString(CultureInfo.InvariantCulture) + nl
                + "scale = " + Display.TomlScale + nl
                + "# Example: 1920x1080x125 Full HD sets 125% scaling. Use xAuto for RDP defaults." + nl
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

        public static Config Read(string root)
        {
            string text = AtomicFile.TryReadAllText(FilePath(root), MaxFileBytes)
                ?? throw new IOException("Cannot read annex.toml (missing, locked or over 128 KiB).");
            return Config.Parse(text, requireDisplay: true);
        }

        public static string[] LoadRegisteredApps(string root)
        {
            string text = AtomicFile.TryReadAllText(FilePath(root), MaxFileBytes);
            return text == null ? Array.Empty<string>() : Config.ParseRegisteredApps(ConfigDocument.Parse(text));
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

        public static void SetAutoStartDesktop(string root, bool enabled)
        {
            string path = FilePath(root);
            FileLock.WithLock(path, () => {
                WriteValidated(path, ConfigDocument.SetValue(ReadOrDefault(path), "launcher", "auto_start_desktop", enabled ? "true" : "false"));
            });
        }

        public static void SetAddress(string root, ClientAddress choice)
        {
            string path = FilePath(root);
            FileLock.WithLock(path, () => {
                string updated = ConfigDocument.SetValue(ReadOrDefault(path), "streaming", "address", ConfigDocument.FormatString(choice.Key, false));
                if (choice.Key == "custom")
                    updated = ConfigDocument.SetValue(updated, "streaming", "custom_host", ConfigDocument.FormatString(choice.Host, false));
                WriteValidated(path, updated);
            });
        }

        public static void SetDisplay(string root, DisplaySettings display)
        {
            if (display == null) throw new ArgumentNullException(nameof(display));
            string path = FilePath(root);
            FileLock.WithLock(path, () => {
                string updated = ConfigDocument.SetValue(ReadOrDefault(path), "display", "width", display.Width.ToString(CultureInfo.InvariantCulture));
                updated = ConfigDocument.SetValue(updated, "display", "height", display.Height.ToString(CultureInfo.InvariantCulture));
                updated = ConfigDocument.SetValue(updated, "display", "scale", display.TomlScale);
                WriteValidated(path, updated);
            });
        }

        public static bool AddPreset(string root, int width, int height, int scale, string tag = "")
        {
            if (width < ResolutionPresets.MinDimension || width > ResolutionPresets.MaxDimension
                || height < ResolutionPresets.MinDimension || height > ResolutionPresets.MaxDimension)
                throw new ArgumentOutOfRangeException(nameof(width));
            string path = FilePath(root);
            return FileLock.WithLock(path, () => {
                string existing = ReadOrDefault(path);
                Config current = Config.Parse(existing);
                if (current.Presets.Any(p => p.Width == width && p.Height == height && p.Scale == scale)) return false;
                string entry = Config.FormatPresetEntry(width, height, tag, scale);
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
                var list = new List<string>(Config.ParseRegisteredApps(ConfigDocument.Parse(existing)));
                bool alreadyPresent = list.Contains(executablePath, StringComparer.OrdinalIgnoreCase);
                if (list.Count >= Config.MaxRegisteredApps && !alreadyPresent)
                    throw new IOException("The child app list is full (16). Remove an entry from annex.toml before adding another.");
                if (!alreadyPresent) {
                    list.Add(executablePath);
                    string updated = ConfigDocument.AppendArrayString(existing, "apps", "registered", ConfigDocument.FormatString(executablePath, true), list, true);
                    ConfigDocument.Parse(updated);
                    AtomicFile.WriteAllText(path, updated);
                }
                return list.ToArray();
            });
        }

        static void WriteValidated(string path, string text)
        {
            Config.Parse(text);
            AtomicFile.WriteAllText(path, text);
        }

        static string ReadOrDefault(string path) => !File.Exists(path) ? Config.Default().Format()
            : AtomicFile.TryReadAllText(path, MaxFileBytes) ?? throw new IOException("Cannot read annex.toml for editing.");
    }
}
