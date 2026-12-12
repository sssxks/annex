using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Annex.Core
{
    sealed class DisplaySettings
    {
        public int Width { get; private set; }
        public int Height { get; private set; }
        public int Scale { get; private set; }
        public double AspectRatio { get { return Height > 0 ? (double)Width / Height : 16.0 / 9.0; } }

        DisplaySettings(int width, int height, int scale)
        {
            Width = width;
            Height = height;
            Scale = scale;
        }

        public DisplaySettings WithResolution(int width, int height)
        {
            if (width < 200 || width > 8192 || height < 200 || height > 8192)
                throw new ArgumentOutOfRangeException(nameof(width));
            return new DisplaySettings(width, height, Scale);
        }

        public string Format()
        {
            string size = Width.ToString(CultureInfo.InvariantCulture) + "x" + Height.ToString(CultureInfo.InvariantCulture);
            return Scale > 0 ? size + "x" + Scale.ToString(CultureInfo.InvariantCulture) : size;
        }

        public static DisplaySettings Parse(string text)
        {
            DisplaySettings defaults = new DisplaySettings(1920, 1080, 0);
            if (text == null) return defaults;
            string[] parts = text.Trim().ToLowerInvariant().Split('x');
            int width, height, scale = 0;
            if ((parts.Length != 2 && parts.Length != 3) ||
                !int.TryParse(parts[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out width) ||
                !int.TryParse(parts[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out height) ||
                width < 200 || width > 8192 || height < 200 || height > 8192 ||
                (parts.Length == 3 &&
                    (!int.TryParse(parts[2].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out scale) ||
                     (scale != 0 && (scale < 100 || scale > 500)))))
                return defaults;
            return new DisplaySettings(width, height, scale);
        }
    }

    sealed class ResolutionPreset
    {
        public readonly int Width;
        public readonly int Height;
        public readonly string Tag;

        public ResolutionPreset(int width, int height, string tag = "")
        {
            Width = width;
            Height = height;
            Tag = (tag ?? "").Trim();
        }

        public string Label
        {
            get { return Width.ToString(CultureInfo.InvariantCulture) + " \u00D7 " + Height.ToString(CultureInfo.InvariantCulture); }
        }

        public string DisplayTag
        {
            get { return Tag.Length > 0 ? Tag : ResolutionPresets.FormatTag(Width, Height); }
        }
    }

    static class ResolutionPresets
    {
        public const int MinDimension = 200;
        public const int MaxDimension = 8192;
        public const int MaxCount = 20;

        public static ResolutionPreset[] Defaults()
        {
            return new[] {
                new ResolutionPreset(1280, 720, "720p"),
                new ResolutionPreset(1920, 1080, "1080p"),
                new ResolutionPreset(2560, 1440, "1440p")
            };
        }

        public static string FormatTag(int width, int height)
        {
            if (width == 1280 && height == 720) return "720p";
            if (width == 1920 && height == 1080) return "1080p";
            if (width == 2560 && height == 1440) return "1440p";
            if (width == 3840 && height == 2160) return "4K";
            return FormatAspectRatio(width, height);
        }

        public static string FormatAspectRatio(int width, int height)
        {
            if (width <= 0 || height <= 0) return "";
            int g = Gcd(width, height);
            int rw = width / g;
            int rh = height / g;
            if (rw == 8 && rh == 5) return "16:10";
            if (rw == 5 && rh == 8) return "10:16";
            if ((rw == 64 && rh == 27) || (rw == 43 && rh == 18)) return "21:9";
            if ((rw == 27 && rh == 64) || (rw == 18 && rh == 43)) return "9:21";
            if (rw <= 32 && rh <= 32)
                return rw.ToString(CultureInfo.InvariantCulture) + ":" + rh.ToString(CultureInfo.InvariantCulture);
            if (width >= height)
                return (width / (double)height).ToString("0.##", CultureInfo.InvariantCulture) + ":1";
            return "1:" + (height / (double)width).ToString("0.##", CultureInfo.InvariantCulture);
        }

        static int Gcd(int a, int b)
        {
            while (b != 0) {
                int t = a % b;
                a = b;
                b = t;
            }
            return a > 0 ? a : 1;
        }

        public static bool TryParseLine(string raw, out ResolutionPreset preset)
        {
            preset = null;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string line = raw.Trim();
            if (line.StartsWith("#", StringComparison.Ordinal) || line.StartsWith(";", StringComparison.Ordinal)) return false;
            int hash = line.IndexOf('#');
            if (hash >= 0) line = line.Substring(0, hash).Trim();
            if (line.Length == 0) return false;

            int i = 0;
            int wStart = i;
            while (i < line.Length && char.IsDigit(line[i])) i++;
            if (i == wStart) return false;
            int width;
            if (!int.TryParse(line.Substring(wStart, i - wStart), NumberStyles.None, CultureInfo.InvariantCulture, out width))
                return false;

            while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
            if (i >= line.Length) return false;
            char sep = line[i];
            if (sep != 'x' && sep != 'X' && sep != '\u00D7' && sep != '*' && sep != ',') return false;
            i++;

            while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
            int hStart = i;
            while (i < line.Length && char.IsDigit(line[i])) i++;
            if (i == hStart) return false;
            int height;
            if (!int.TryParse(line.Substring(hStart, i - hStart), NumberStyles.None, CultureInfo.InvariantCulture, out height))
                return false;

            if (width < MinDimension || width > MaxDimension || height < MinDimension || height > MaxDimension)
                return false;

            string tag = "";
            if (i < line.Length) {
                if (!char.IsWhiteSpace(line[i])) return false;
                tag = line.Substring(i).Trim();
                if (tag.Length > 24) tag = tag.Substring(0, 24).Trim();
            }
            preset = new ResolutionPreset(width, height, tag);
            return true;
        }

        public static ResolutionPreset[] Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return Defaults();
            var list = new List<ResolutionPreset>();
            var seen = new HashSet<long>();
            string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length && list.Count < MaxCount; i++) {
                ResolutionPreset item;
                if (!TryParseLine(lines[i], out item)) continue;
                long key = ((long)item.Width << 32) | (uint)item.Height;
                if (seen.Add(key)) list.Add(item);
            }
            return list.Count > 0 ? list.ToArray() : Defaults();
        }

        public static ResolutionPreset[] Load(string path)
        {
            try {
                if (string.IsNullOrEmpty(path) || !File.Exists(path) || new FileInfo(path).Length > 65536)
                    return Defaults();
                return Parse(File.ReadAllText(path, Encoding.UTF8));
            } catch (Exception) {
                return Defaults();
            }
        }

        public static string FormatDefaultFile()
        {
            var sb = new StringBuilder();
            sb.AppendLine("# Annex guest resolution presets (one per line: WIDTHxHEIGHT [optional label])");
            sb.AppendLine("# Edit and save this file — the Guest resolution menu reloads automatically.");
            sb.AppendLine("# Examples:");
            sb.AppendLine("#   2560x1600");
            sb.AppendLine("#   3440x1440 Ultrawide");
            sb.AppendLine("#   1080x1920 Portrait");
            foreach (ResolutionPreset p in Defaults()) {
                sb.Append(p.Width.ToString(CultureInfo.InvariantCulture))
                  .Append('x')
                  .Append(p.Height.ToString(CultureInfo.InvariantCulture));
                if (p.Tag.Length > 0) sb.Append(' ').Append(p.Tag);
                sb.AppendLine();
            }
            return sb.ToString();
        }

        public static void EnsureFile(string path)
        {
            if (string.IsNullOrEmpty(path) || File.Exists(path)) return;
            string dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, FormatDefaultFile(), new UTF8Encoding(false));
        }

        public static bool AppendIfMissing(string path, int width, int height, string tag = "")
        {
            if (width < MinDimension || width > MaxDimension || height < MinDimension || height > MaxDimension)
                throw new ArgumentOutOfRangeException(nameof(width));
            EnsureFile(path);
            string existing = File.ReadAllText(path, Encoding.UTF8);
            ResolutionPreset[] current = Parse(existing);
            for (int i = 0; i < current.Length; i++)
                if (current[i].Width == width && current[i].Height == height) return false;
            string cleanTag = (tag ?? "").Trim();
            if (cleanTag.Length > 24) cleanTag = cleanTag.Substring(0, 24).Trim();
            string entry = width.ToString(CultureInfo.InvariantCulture) + "x" + height.ToString(CultureInfo.InvariantCulture)
                + (cleanTag.Length > 0 ? " " + cleanTag : "");
            string prefix = existing.Length > 0 && !existing.EndsWith("\n", StringComparison.Ordinal) ? Environment.NewLine : "";
            File.WriteAllText(path, existing + prefix + entry + Environment.NewLine, new UTF8Encoding(false));
            return true;
        }
    }

    sealed class ChildSessionController
    {
        readonly Func<uint> getChildSession;
        readonly Action<uint> logoff;

        public ChildSessionController(Func<uint> getChildSession, Action<uint> logoff)
        {
            this.getChildSession = getChildSession;
            this.logoff = logoff;
        }

        public void EndSession(uint currentSession, uint consoleSession)
        {
            EndConfirmedSession(getChildSession(), currentSession, consoleSession);
        }

        public void EndConfirmedSession(uint approvedChild, uint currentSession, uint consoleSession)
        {
            uint child = getChildSession();
            if (child != approvedChild)
                throw new InvalidOperationException("The Annex desktop changed after confirmation. Review it before signing out.");
            // Never let the no-child sentinel mean WTS_CURRENT_SESSION to logoff.
            if (child == uint.MaxValue || child == 0 || child == currentSession || child == consoleSession)
                throw new InvalidOperationException("No Annex desktop belonging to this launcher is available to sign out.");
            logoff(child);
        }
    }

    sealed class RdpScaleSettings
    {
        readonly Func<string, object> getProperty;
        readonly Action<string, object> setProperty;
        object originalDesktopScale;
        object originalDeviceScale;
        bool captured;
        bool overridden;

        public RdpScaleSettings(Func<string, object> getProperty, Action<string, object> setProperty)
        {
            this.getProperty = getProperty;
            this.setProperty = setProperty;
        }

        public void Apply(int scale)
        {
            if (scale > 0)
            {
                if (!captured)
                {
                    originalDesktopScale = getProperty("DesktopScaleFactor");
                    originalDeviceScale = getProperty("DeviceScaleFactor");
                    captured = true;
                }
                // A COM setter can fail after the other property has already changed.
                overridden = true;
                setProperty("DesktopScaleFactor", (uint)scale);
                setProperty("DeviceScaleFactor", (uint)180);
            }
            else if (overridden)
            {
                setProperty("DesktopScaleFactor", originalDesktopScale);
                setProperty("DeviceScaleFactor", originalDeviceScale);
                overridden = false;
            }
        }
    }
}
