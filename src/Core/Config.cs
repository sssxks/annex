using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Annex.Core
{
    enum TomlValueKind { Integer, String, StringArray, Other }

    sealed class TomlSection
    {
        public readonly string Name;
        public readonly int HeaderEnd;
        public int BodyEnd;

        public TomlSection(string name, int headerEnd, int bodyEnd) { Name = name; HeaderEnd = headerEnd; BodyEnd = bodyEnd; }
    }

    sealed class TomlEntry
    {
        public readonly int ValueStart, ValueEnd;
        public readonly TomlValueKind Kind;
        public readonly long IntValue;
        public readonly string[] StringArrayValue;

        public TomlEntry(int valueStart, int valueEnd, TomlValueKind kind, long intValue, string[] stringArrayValue)
        {
            ValueStart = valueStart; ValueEnd = valueEnd; Kind = kind; IntValue = intValue; StringArrayValue = stringArrayValue;
        }
    }

    sealed class TomlDocument
    {
        public readonly List<TomlSection> Sections;
        public readonly Dictionary<string, TomlEntry> Entries;

        public TomlDocument(List<TomlSection> sections, Dictionary<string, TomlEntry> entries) { Sections = sections; Entries = entries; }

        internal static string LookupKey(string section, string key) => (section ?? "") + "\0" + (key ?? "");
        public bool TryGetEntry(string section, string key, out TomlEntry entry) => Entries.TryGetValue(LookupKey(section, key), out entry);

        public bool TryGetInt(string section, string key, out int value)
        {
            value = 0;
            if (!TryGetEntry(section, key, out TomlEntry e) || e.Kind != TomlValueKind.Integer || e.IntValue < int.MinValue || e.IntValue > int.MaxValue)
                return false;
            value = (int)e.IntValue;
            return true;
        }

        public bool TryGetStringArray(string section, string key, out string[] values)
        {
            values = null;
            if (!TryGetEntry(section, key, out TomlEntry e) || e.Kind != TomlValueKind.StringArray) return false;
            values = e.StringArrayValue;
            return true;
        }
    }

    // Focused TOML 1.0 parser and comment-preserving surgical updater for annex.toml.
    static class Toml
    {
        struct ParsedValue
        {
            public TomlValueKind Kind;
            public long Int;
            public string Str;
            public string[] Arr;
        }

        public static TomlDocument Parse(string text)
        {
            var sections = new List<TomlSection>();
            var entries = new Dictionary<string, TomlEntry>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(text)) return new TomlDocument(sections, entries);

            int len = text.Length, pos = text[0] == '\uFEFF' ? 1 : 0;
            string currentSection = "";
            TomlSection activeSection = null;

            while (pos < len) {
                SkipSpaceAndComments(text, ref pos, includeNewlines: true);
                if (pos >= len) break;

                int lineStart = FindLineStart(text, pos);
                if (text[pos] == '[') {
                    if (activeSection != null) activeSection.BodyEnd = lineStart;
                    bool arrayOfTables = pos + 1 < len && text[pos + 1] == '[';
                    pos += arrayOfTables ? 2 : 1;
                    string name = ReadSectionHeader(text, ref pos, arrayOfTables);
                    SkipRestOfLine(text, ref pos);
                    if (!arrayOfTables && name != null) {
                        currentSection = name;
                        activeSection = new TomlSection(name, pos, len);
                        sections.Add(activeSection);
                    } else {
                        currentSection = "\u0001";
                        activeSection = null;
                    }
                    continue;
                }

                if (!TryReadKey(text, ref pos, out string key)) { SkipRestOfLine(text, ref pos); continue; }
                SkipHorizontalSpace(text, ref pos);
                if (pos >= len || text[pos] != '=') { SkipRestOfLine(text, ref pos); continue; }
                pos++;
                SkipHorizontalSpace(text, ref pos);
                if (pos >= len || text[pos] == '\r' || text[pos] == '\n' || text[pos] == '#') { SkipRestOfLine(text, ref pos); continue; }

                int valueStart = pos;
                bool ok = TryReadValue(text, ref pos, 0, out ParsedValue val);
                int valueEnd = pos;
                SkipRestOfLine(text, ref pos);
                if (ok && currentSection != "\u0001")
                    entries[TomlDocument.LookupKey(currentSection, key)] = new TomlEntry(valueStart, valueEnd, val.Kind, val.Int, val.Arr);
            }

            if (activeSection != null) activeSection.BodyEnd = len;
            return new TomlDocument(sections, entries);
        }

        public static string FormatString(string value, bool preferLiteral)
        {
            string text = value ?? "";
            if (preferLiteral && CanUseLiteralString(text)) return "'" + text + "'";

            var sb = new StringBuilder(text.Length + 2).Append('"');
            foreach (char c in text) {
                switch (c) {
                    case '\\': sb.Append(@"\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\b': sb.Append(@"\b"); break;
                    case '\f': sb.Append(@"\f"); break;
                    case '\n': sb.Append(@"\n"); break;
                    case '\r': sb.Append(@"\r"); break;
                    case '\t': sb.Append(@"\t"); break;
                    default:
                        if (c < 0x20 || c == 0x7F) sb.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }

        public static string FormatStringArray(IEnumerable<string> items, bool preferLiteral, string newline)
        {
            string nl = string.IsNullOrEmpty(newline) ? Environment.NewLine : newline;
            string[] array = items != null ? items.ToArray() : Array.Empty<string>();
            if (array.Length == 0) return "[]";
            var sb = new StringBuilder("[").Append(nl);
            foreach (string item in array) sb.Append("  ").Append(FormatString(item, preferLiteral)).Append(',').Append(nl);
            return sb.Append(']').ToString();
        }

        public static string DetectNewline(string text)
        {
            int lf = string.IsNullOrEmpty(text) ? -1 : text.IndexOf('\n');
            return lf < 0 ? Environment.NewLine : (lf > 0 && text[lf - 1] == '\r' ? "\r\n" : "\n");
        }

        public static string SetValue(string source, string section, string key, string formattedValue)
        {
            string text = source ?? "", nl = DetectNewline(text);
            TomlDocument doc = Parse(text);
            if (doc.TryGetEntry(section, key, out TomlEntry existing))
                return text.Substring(0, existing.ValueStart) + formattedValue + text.Substring(existing.ValueEnd);

            TomlSection sec = doc.Sections.LastOrDefault(s => string.Equals(s.Name, section, StringComparison.Ordinal));
            string assignment = key + " = " + formattedValue + nl;
            if (sec != null) {
                int insertAt = TrimTrailingBlankLines(text, sec.HeaderEnd, sec.BodyEnd);
                string prefix = insertAt > 0 && text[insertAt - 1] != '\n' ? nl : "";
                return text.Substring(0, insertAt) + prefix + assignment + text.Substring(insertAt);
            }

            var sb = new StringBuilder(text);
            if (sb.Length > 0 && sb[sb.Length - 1] != '\n') sb.Append(nl);
            if (sb.Length > 0 && !EndsWithBlankLine(text)) sb.Append(nl);
            return sb.Append('[').Append(section).Append(']').Append(nl).Append(assignment).ToString();
        }

        public static string AppendArrayString(string source, string section, string key, string formattedItem, IEnumerable<string> fallbackAllItems, bool preferLiteral)
        {
            string text = source ?? "", nl = DetectNewline(text);
            TomlDocument doc = Parse(text);
            if (!doc.TryGetEntry(section, key, out TomlEntry existing) || existing.Kind != TomlValueKind.StringArray
                || existing.ValueEnd - existing.ValueStart < 2 || text[existing.ValueStart] != '[' || text[existing.ValueEnd - 1] != ']')
                return SetValue(text, section, key, FormatStringArray(fallbackAllItems, preferLiteral, nl));

            int openIdx = existing.ValueStart, closeIdx = existing.ValueEnd - 1;
            ScanArrayBody(text, openIdx + 1, closeIdx, out int lastTokenEnd, out char lastTokenChar, out string itemIndent);

            if (lastTokenEnd < 0) {
                if (text.IndexOf('#', openIdx + 1, closeIdx - openIdx - 1) < 0)
                    return text.Substring(0, openIdx) + "[" + nl + "  " + formattedItem + "," + nl + "]" + text.Substring(closeIdx + 1);
                int closeLineStart = FindLineStart(text, closeIdx);
                string prefix = closeLineStart > openIdx + 1 && text[closeLineStart - 1] != '\n' ? nl : "";
                return text.Substring(0, closeLineStart) + prefix + "  " + formattedItem + "," + nl + text.Substring(closeLineStart);
            }

            if (text.IndexOf('\n', openIdx, closeIdx - openIdx) < 0) {
                int at = lastTokenChar == ',' ? closeIdx : lastTokenEnd;
                return text.Substring(0, at) + (lastTokenChar == ',' ? " " : ", ") + formattedItem + text.Substring(at);
            }

            var sb = new StringBuilder(text);
            int shiftedClose = closeIdx;
            if (lastTokenChar != ',') { sb.Insert(lastTokenEnd, ','); shiftedClose++; }
            string indent = itemIndent.Length > 0 ? itemIndent : "  ";
            int lineStart = shiftedClose;
            while (lineStart > 0 && sb[lineStart - 1] != '\n') lineStart--;
            bool closeOnOwnLine = true;
            for (int i = lineStart; i < shiftedClose; i++) if (sb[i] != ' ' && sb[i] != '\t') { closeOnOwnLine = false; break; }
            return (closeOnOwnLine
                ? sb.Insert(lineStart, indent + formattedItem + "," + nl)
                : sb.Insert(shiftedClose, nl + indent + formattedItem + "," + nl)).ToString();
        }

        static bool CanUseLiteralString(string text)
        {
            foreach (char c in text)
                if (c == '\'' || c == '\r' || c == '\n' || c == 0x7F || (c < 0x20 && c != '\t')) return false;
            return true;
        }

        static int FindLineStart(string text, int index) { while (index > 0 && text[index - 1] != '\n') index--; return index; }

        static bool IsOnlyHorizontalSpace(string text, int start, int end)
        {
            for (int i = start; i < end; i++) if (text[i] != ' ' && text[i] != '\t') return false;
            return true;
        }

        static int TrimTrailingBlankLines(string text, int minPos, int endPos)
        {
            int i = endPos;
            while (i > minPos) {
                int ls = i;
                while (ls > minPos && text[ls - 1] != '\n') ls--;
                bool blank = true;
                for (int k = ls; k < i; k++) if (text[k] != ' ' && text[k] != '\t' && text[k] != '\r' && text[k] != '\n') { blank = false; break; }
                if (!blank) break;
                i = ls > minPos && text[ls - 1] == '\n' ? ls - 1 : ls;
                if (i > minPos && text[i - 1] == '\r') i--;
            }
            if (i < endPos && text[i] == '\r') i++;
            if (i < endPos && text[i] == '\n') i++;
            return i;
        }

        static bool EndsWithBlankLine(string text)
        {
            int newlines = 0;
            for (int i = text.Length - 1; i >= 0; i--) {
                char c = text[i];
                if (c == '\n') { if (++newlines >= 2) return true; }
                else if (c != '\r' && c != ' ' && c != '\t') return false;
            }
            return false;
        }

        static void ScanArrayBody(string text, int start, int end, out int lastTokenEnd, out char lastTokenChar, out string lastItemIndent)
        {
            lastTokenEnd = -1; lastTokenChar = '\0'; lastItemIndent = "";
            int pos = start;
            while (pos < end) {
                char c = text[pos];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n') { pos++; continue; }
                if (c == '#') { while (pos < end && text[pos] != '\n') pos++; continue; }
                int tokenStart = pos;
                if (c == '"') { if (!TryReadBasicString(text, ref pos, out _)) pos++; }
                else if (c == '\'') { if (!TryReadLiteralString(text, ref pos, out _)) pos++; }
                else pos++;
                if (pos > end) pos = end;
                lastTokenEnd = pos;
                lastTokenChar = text[pos - 1];
                if (c != ',') {
                    int ls = FindLineStart(text, tokenStart);
                    if (IsOnlyHorizontalSpace(text, ls, tokenStart)) lastItemIndent = text.Substring(ls, tokenStart - ls);
                }
            }
        }

        static void SkipHorizontalSpace(string text, ref int pos) { while (pos < text.Length && (text[pos] == ' ' || text[pos] == '\t')) pos++; }
        static void SkipRestOfLine(string text, ref int pos) { while (pos < text.Length && text[pos] != '\n') pos++; if (pos < text.Length) pos++; }

        static void SkipSpaceAndComments(string text, ref int pos, bool includeNewlines)
        {
            while (pos < text.Length) {
                char c = text[pos];
                if (c == ' ' || c == '\t' || (includeNewlines && (c == '\r' || c == '\n'))) pos++;
                else if (c == '#') { while (pos < text.Length && text[pos] != '\n') pos++; }
                else break;
            }
        }

        static string ReadSectionHeader(string text, ref int pos, bool doubleBracket)
        {
            var parts = new List<string>();
            while (pos < text.Length) {
                SkipHorizontalSpace(text, ref pos);
                if (!TryReadKey(text, ref pos, out string part)) return null;
                parts.Add(part);
                SkipHorizontalSpace(text, ref pos);
                if (pos < text.Length && text[pos] == '.') { pos++; continue; }
                if (pos < text.Length && text[pos] == ']') {
                    pos++;
                    if (doubleBracket) { if (pos >= text.Length || text[pos] != ']') return null; pos++; }
                    return string.Join(".", parts);
                }
                return null;
            }
            return null;
        }

        static bool TryReadKey(string text, ref int pos, out string key)
        {
            key = null;
            if (pos >= text.Length) return false;
            if (text[pos] == '"') return TryReadBasicString(text, ref pos, out key);
            if (text[pos] == '\'') return TryReadLiteralString(text, ref pos, out key);
            int start = pos;
            while (pos < text.Length) {
                char c = text[pos];
                if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '-') pos++;
                else break;
            }
            if (pos == start) return false;
            key = text.Substring(start, pos - start);
            return true;
        }

        static bool TryReadValue(string text, ref int pos, int depth, out ParsedValue val)
        {
            val = new ParsedValue { Kind = TomlValueKind.Other };
            if (depth > 8 || pos >= text.Length) return false;

            char c = text[pos];
            if (c == '"') { val.Kind = TomlValueKind.String; return TryReadBasicString(text, ref pos, out val.Str); }
            if (c == '\'') { val.Kind = TomlValueKind.String; return TryReadLiteralString(text, ref pos, out val.Str); }
            if (c == '[') return TryReadArray(text, ref pos, depth + 1, out val);
            if (c == '{') return TrySkipInlineTable(text, ref pos, depth + 1);

            int start = pos;
            while (pos < text.Length && " \t\r\n#,]}".IndexOf(text[pos]) < 0) pos++;
            if (pos == start) return false;
            if (TryParseTomlInteger(text.Substring(start, pos - start), out val.Int)) val.Kind = TomlValueKind.Integer;
            return true;
        }

        static bool TryReadBasicString(string text, ref int pos, out string value)
        {
            value = null;
            int len = text.Length;
            if (pos >= len || text[pos] != '"') return false;
            bool multiline = pos + 2 < len && text[pos + 1] == '"' && text[pos + 2] == '"';
            pos += multiline ? 3 : 1;
            if (multiline) { if (pos < len && text[pos] == '\r') pos++; if (pos < len && text[pos] == '\n') pos++; }

            var sb = new StringBuilder();
            while (pos < len) {
                char c = text[pos++];
                if (multiline && c == '"' && pos + 1 < len && text[pos] == '"' && text[pos + 1] == '"') { pos += 2; value = sb.ToString(); return true; }
                if (!multiline) {
                    if (c == '"') { value = sb.ToString(); return true; }
                    if (c == '\r' || c == '\n') return false;
                }
                if (c != '\\') { sb.Append(c); continue; }
                if (pos >= len) return false;
                char esc = text[pos++];
                switch (esc) {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u': if (!TryAppendUnicodeEscape(text, ref pos, 4, sb)) return false; break;
                    case 'U': if (!TryAppendUnicodeEscape(text, ref pos, 8, sb)) return false; break;
                    case '\r':
                    case '\n':
                    case ' ':
                    case '\t':
                        if (!multiline) return false;
                        if (esc == ' ' || esc == '\t') {
                            SkipHorizontalSpace(text, ref pos);
                            if (pos < len && text[pos] == '\r') pos++;
                            if (pos >= len || text[pos] != '\n') return false;
                            pos++;
                        } else if (esc == '\r' && pos < len && text[pos] == '\n') pos++;
                        while (pos < len && " \t\r\n".IndexOf(text[pos]) >= 0) pos++;
                        break;
                    default: return false;
                }
            }
            return false;
        }

        static bool TryAppendUnicodeEscape(string text, ref int pos, int digits, StringBuilder sb)
        {
            if (pos + digits > text.Length
                || !int.TryParse(text.Substring(pos, digits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int cp)
                || cp < 0 || cp > 0x10FFFF || (cp >= 0xD800 && cp <= 0xDFFF))
                return false;
            pos += digits;
            sb.Append(char.ConvertFromUtf32(cp));
            return true;
        }

        static bool TryReadLiteralString(string text, ref int pos, out string value)
        {
            value = null;
            int len = text.Length;
            if (pos >= len || text[pos] != '\'') return false;
            bool multiline = pos + 2 < len && text[pos + 1] == '\'' && text[pos + 2] == '\'';
            pos += multiline ? 3 : 1;
            if (multiline) { if (pos < len && text[pos] == '\r') pos++; if (pos < len && text[pos] == '\n') pos++; }
            int start = pos;
            while (pos < len) {
                char c = text[pos];
                if (multiline && c == '\'' && pos + 2 < len && text[pos + 1] == '\'' && text[pos + 2] == '\'') {
                    value = text.Substring(start, pos - start); pos += 3; return true;
                }
                if (!multiline) {
                    if (c == '\'') { value = text.Substring(start, pos - start); pos++; return true; }
                    if (c == '\r' || c == '\n') return false;
                }
                pos++;
            }
            return false;
        }

        static bool TryReadArray(string text, ref int pos, int depth, out ParsedValue val)
        {
            val = new ParsedValue { Kind = TomlValueKind.Other };
            if (pos >= text.Length || text[pos] != '[') return false;
            pos++;
            var strings = new List<string>();
            bool allStrings = true;
            while (pos < text.Length) {
                SkipSpaceAndComments(text, ref pos, includeNewlines: true);
                if (pos >= text.Length) return false;
                if (text[pos] == ']') {
                    pos++;
                    if (allStrings) { val.Kind = TomlValueKind.StringArray; val.Arr = strings.ToArray(); }
                    return true;
                }
                if (!TryReadValue(text, ref pos, depth, out ParsedValue item)) return false;
                if (item.Kind == TomlValueKind.String) strings.Add(item.Str); else allStrings = false;
                SkipSpaceAndComments(text, ref pos, includeNewlines: true);
                if (pos < text.Length && text[pos] == ',') { pos++; continue; }
                if (pos < text.Length && text[pos] == ']') continue;
                return false;
            }
            return false;
        }

        static bool TrySkipInlineTable(string text, ref int pos, int depth)
        {
            if (depth > 8 || pos >= text.Length || text[pos] != '{') return false;
            pos++;
            while (pos < text.Length) {
                SkipHorizontalSpace(text, ref pos);
                if (pos >= text.Length) return false;
                if (text[pos] == '}') { pos++; return true; }
                if (!TryReadKey(text, ref pos, out _)) return false;
                SkipHorizontalSpace(text, ref pos);
                if (pos >= text.Length || text[pos] != '=') return false;
                pos++;
                SkipHorizontalSpace(text, ref pos);
                if (!TryReadValue(text, ref pos, depth + 1, out _)) return false;
                SkipHorizontalSpace(text, ref pos);
                if (pos < text.Length && text[pos] == ',') { pos++; continue; }
                if (pos < text.Length && text[pos] == '}') { pos++; return true; }
                return false;
            }
            return false;
        }

        static bool TryParseTomlInteger(string token, out long value)
        {
            value = 0;
            if (string.IsNullOrEmpty(token)) return false;
            int start = token[0] == '+' || token[0] == '-' ? 1 : 0;
            if (start >= token.Length) return false;
            var clean = new StringBuilder(token.Length);
            if (token[0] == '-') clean.Append('-');
            bool prevUnderscore = false;
            for (int i = start; i < token.Length; i++) {
                char c = token[i];
                if (c == '_') {
                    if (i == start || i == token.Length - 1 || prevUnderscore) return false;
                    prevUnderscore = true;
                    continue;
                }
                if (c < '0' || c > '9') return false;
                prevUnderscore = false;
                clean.Append(c);
            }
            return long.TryParse(clean.ToString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
        }
    }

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
            TomlDocument doc = Toml.Parse(tomlText);
            return new Config(ParseDisplay(doc), ParsePresets(doc), ParseRegisteredApps(doc));
        }

        static DisplaySettings ParseDisplay(TomlDocument doc)
        {
            DisplaySettings defaults = DisplaySettings.Parse(null);
            bool wp = doc.TryGetEntry("display", "width", out _), hp = doc.TryGetEntry("display", "height", out _), sp = doc.TryGetEntry("display", "scale", out _);
            if (!wp && !hp && !sp) return defaults;
            bool hw = doc.TryGetInt("display", "width", out int w), hh = doc.TryGetInt("display", "height", out int h), hs = doc.TryGetInt("display", "scale", out int s);
            if ((wp && !hw) || (hp && !hh) || (sp && !hs)) return defaults;
            if (!hw && !hh) { w = defaults.Width; h = defaults.Height; }
            else if (!hw || !hh) return defaults;
            if (!hs) s = 0;
            string formatted = w.ToString(CultureInfo.InvariantCulture) + "x" + h.ToString(CultureInfo.InvariantCulture)
                + (s != 0 ? "x" + s.ToString(CultureInfo.InvariantCulture) : "");
            return DisplaySettings.Parse(formatted);
        }

        static ResolutionPreset[] ParsePresets(TomlDocument doc)
        {
            if (!doc.TryGetStringArray("display", "presets", out string[] raw) || raw == null || raw.Length == 0)
                return ResolutionPresets.Defaults();
            var list = new List<ResolutionPreset>();
            var seen = new HashSet<long>();
            for (int i = 0; i < raw.Length && list.Count < ResolutionPresets.MaxCount; i++) {
                if (!ResolutionPresets.TryParseLine(raw[i], out ResolutionPreset item)) continue;
                if (seen.Add(((long)item.Width << 32) | (uint)item.Height)) list.Add(item);
            }
            return list.Count > 0 ? list.ToArray() : ResolutionPresets.Defaults();
        }

        static string[] ParseRegisteredApps(TomlDocument doc) =>
            !doc.TryGetStringArray("apps", "registered", out string[] raw) || raw == null || raw.Length == 0
                ? Array.Empty<string>()
                : raw.Where(p => !string.IsNullOrWhiteSpace(p) && p.Length <= 2048).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxRegisteredApps).ToArray();

        public static string FormatPresetEntry(int width, int height, string tag)
        {
            string cleanTag = (tag ?? "").Trim();
            if (cleanTag.Length > 24) cleanTag = cleanTag.Substring(0, 24).Trim();
            string dims = width.ToString(CultureInfo.InvariantCulture) + "x" + height.ToString(CultureInfo.InvariantCulture);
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
                + "presets = " + Toml.FormatStringArray(Presets.Select(p => FormatPresetEntry(p.Width, p.Height, p.Tag)), false, nl) + nl + nl
                + "[apps]" + nl
                + "# Use single quotes for Windows paths, e.g. 'C:\\Games\\game.exe'" + nl
                + "registered = " + Toml.FormatStringArray(RegisteredApps, true, nl) + nl;
        }
    }

    static class ConfigStore
    {
        public const string FileName = "annex.toml";
        const int MaxFileBytes = 128 * 1024;
        const int MaxLegacyBytes = 65536;

        public static string FilePath(string root) => Path.Combine(root, FileName);

        public static Config Load(string root)
        {
            try {
                Config migrated = TryMigrateLegacy(root);
                if (migrated != null) return migrated;
                string text = AtomicFile.TryReadAllText(FilePath(root), MaxFileBytes);
                return text != null ? Config.Parse(text) : Config.Default();
            } catch (Exception) { return Config.Default(); }
        }

        public static string EnsureFile(string root)
        {
            string path = FilePath(root);
            FileLock.WithLock(path, () => {
                if (!File.Exists(path) && MigrateLegacyLocked(root) == null)
                    AtomicFile.WriteAllText(path, Config.Default().Format());
            });
            return path;
        }

        public static void SetDisplay(string root, DisplaySettings display)
        {
            if (display == null) throw new ArgumentNullException(nameof(display));
            string path = FilePath(root);
            FileLock.WithLock(path, () => {
                string updated = Toml.SetValue(ReadOrInitializeLocked(root), "display", "width", display.Width.ToString(CultureInfo.InvariantCulture));
                updated = Toml.SetValue(updated, "display", "height", display.Height.ToString(CultureInfo.InvariantCulture));
                updated = Toml.SetValue(updated, "display", "scale", display.Scale.ToString(CultureInfo.InvariantCulture));
                AtomicFile.WriteAllText(path, updated);
            });
        }

        public static bool AddPreset(string root, int width, int height, string tag = "")
        {
            if (width < ResolutionPresets.MinDimension || width > ResolutionPresets.MaxDimension
                || height < ResolutionPresets.MinDimension || height > ResolutionPresets.MaxDimension)
                throw new ArgumentOutOfRangeException(nameof(width));
            string path = FilePath(root);
            return FileLock.WithLock(path, () => {
                string existing = ReadOrInitializeLocked(root);
                Config current = Config.Parse(existing);
                if (current.Presets.Any(p => p.Width == width && p.Height == height)) return false;
                string entry = Config.FormatPresetEntry(width, height, tag);
                IEnumerable<string> fallbackAll = current.Presets.Select(p => Config.FormatPresetEntry(p.Width, p.Height, p.Tag)).Concat(new[] { entry });
                AtomicFile.WriteAllText(path, Toml.AppendArrayString(existing, "display", "presets", Toml.FormatString(entry, false), fallbackAll, false));
                return true;
            });
        }

        public static string[] RegisterApp(string root, string executablePath)
        {
            if (string.IsNullOrWhiteSpace(executablePath)) throw new ArgumentException("Executable path is required.", nameof(executablePath));
            string path = FilePath(root);
            return FileLock.WithLock(path, () => {
                string existing = ReadOrInitializeLocked(root);
                var list = new List<string>(Config.Parse(existing).RegisteredApps);
                bool alreadyPresent = list.Contains(executablePath, StringComparer.OrdinalIgnoreCase);
                if (list.Count >= Config.MaxRegisteredApps && !alreadyPresent)
                    throw new IOException("The child app list is full (16). Remove an entry from annex.toml before adding another.");
                if (!alreadyPresent) {
                    list.Add(executablePath);
                    AtomicFile.WriteAllText(path, Toml.AppendArrayString(existing, "apps", "registered", Toml.FormatString(executablePath, true), list, true));
                }
                return list.ToArray();
            });
        }

        static string ReadOrInitializeLocked(string root)
        {
            string path = FilePath(root);
            if (!File.Exists(path) && MigrateLegacyLocked(root) == null) return Config.Default().Format();
            return AtomicFile.TryReadAllText(path, MaxFileBytes) ?? Config.Default().Format();
        }

        static bool HasLegacyFiles(string root) =>
            File.Exists(Path.Combine(root, "display.cfg"))
            || File.Exists(Path.Combine(root, "resolutions.cfg"))
            || File.Exists(Path.Combine(root, "child-apps.txt"));

        static Config TryMigrateLegacy(string root)
        {
            string path = FilePath(root);
            if (File.Exists(path) || !HasLegacyFiles(root)) return null;
            try { return FileLock.WithLock(path, () => MigrateLegacyLocked(root)); }
            catch (Exception) { return ReadLegacyInMemory(root); }
        }

        static Config MigrateLegacyLocked(string root)
        {
            string path = FilePath(root);
            if (File.Exists(path) || !HasLegacyFiles(root)) return null;
            Config migrated = ReadLegacyInMemory(root);
            AtomicFile.WriteAllText(path, migrated.Format());
            foreach (string name in new[] { "display.cfg", "resolutions.cfg", "child-apps.txt" })
                AtomicFile.DeleteQuietly(Path.Combine(root, name));
            return migrated;
        }

        static Config ReadLegacyInMemory(string root)
        {
            string displayText = AtomicFile.TryReadAllText(Path.Combine(root, "display.cfg"), MaxLegacyBytes);
            string resText = AtomicFile.TryReadAllText(Path.Combine(root, "resolutions.cfg"), MaxLegacyBytes);
            return new Config(
                displayText != null ? DisplaySettings.Parse(displayText) : DisplaySettings.Parse(null),
                resText != null ? ResolutionPresets.Parse(resText) : ResolutionPresets.Defaults(),
                ReadLegacyRegisteredApps(Path.Combine(root, "child-apps.txt")));
        }

        static string[] ReadLegacyRegisteredApps(string legacyPath)
        {
            try {
                string text = AtomicFile.TryReadAllText(legacyPath, MaxLegacyBytes);
                if (string.IsNullOrEmpty(text)) return Array.Empty<string>();
                var list = new List<string>();
                string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < lines.Length && list.Count < Config.MaxRegisteredApps; i++) {
                    string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(lines[i]));
                    if (!string.IsNullOrWhiteSpace(decoded) && decoded.Length <= 2048 && !list.Contains(decoded, StringComparer.OrdinalIgnoreCase))
                        list.Add(decoded);
                }
                return list.ToArray();
            } catch (Exception) { return Array.Empty<string>(); }
        }
    }
}
