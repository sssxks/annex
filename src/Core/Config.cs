using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Annex.Core
{
    enum TomlValueKind { Integer, String, Boolean, StringArray, Other }

    sealed class TomlSection
    {
        public readonly string Name;
        public readonly int HeaderStart;
        public readonly int HeaderEnd;
        public int BodyEnd;

        public TomlSection(string name, int headerStart, int headerEnd, int bodyEnd)
        {
            Name = name;
            HeaderStart = headerStart;
            HeaderEnd = headerEnd;
            BodyEnd = bodyEnd;
        }
    }

    sealed class TomlEntry
    {
        public readonly string Section;
        public readonly string Key;
        public readonly int ValueStart;
        public readonly int ValueEnd;
        public readonly TomlValueKind Kind;
        public readonly long IntValue;
        public readonly string StringValue;
        public readonly bool BoolValue;
        public readonly string[] StringArrayValue;

        public TomlEntry(string section, string key, int valueStart, int valueEnd, TomlValueKind kind,
            long intValue, string stringValue, bool boolValue, string[] stringArrayValue)
        {
            Section = section;
            Key = key;
            ValueStart = valueStart;
            ValueEnd = valueEnd;
            Kind = kind;
            IntValue = intValue;
            StringValue = stringValue;
            BoolValue = boolValue;
            StringArrayValue = stringArrayValue;
        }
    }

    sealed class TomlDocument
    {
        public readonly List<TomlSection> Sections;
        public readonly Dictionary<string, TomlEntry> Entries;

        public TomlDocument(List<TomlSection> sections, Dictionary<string, TomlEntry> entries)
        {
            Sections = sections;
            Entries = entries;
        }

        internal static string LookupKey(string section, string key) { return (section ?? "") + "\0" + (key ?? ""); }

        public bool TryGetEntry(string section, string key, out TomlEntry entry)
        {
            return Entries.TryGetValue(LookupKey(section, key), out entry);
        }

        public bool TryGetInt(string section, string key, out int value)
        {
            value = 0;
            TomlEntry entry;
            if (!TryGetEntry(section, key, out entry) || entry.Kind != TomlValueKind.Integer) return false;
            if (entry.IntValue < int.MinValue || entry.IntValue > int.MaxValue) return false;
            value = (int)entry.IntValue;
            return true;
        }

        public bool TryGetStringArray(string section, string key, out string[] values)
        {
            values = null;
            TomlEntry entry;
            if (!TryGetEntry(section, key, out entry) || entry.Kind != TomlValueKind.StringArray) return false;
            values = entry.StringArrayValue;
            return true;
        }
    }

    // Focused TOML 1.0 parser and comment-preserving surgical updater for annex.toml.
    static class Toml
    {
        public static TomlDocument Parse(string text)
        {
            var sections = new List<TomlSection>();
            var entries = new Dictionary<string, TomlEntry>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(text)) return new TomlDocument(sections, entries);

            int len = text.Length;
            int pos = text[0] == '\uFEFF' ? 1 : 0;
            string currentSection = "";
            TomlSection activeSection = null;

            while (pos < len) {
                SkipSpaceAndComments(text, ref pos, includeNewlines: true);
                if (pos >= len) break;

                int lineStart = FindLineStart(text, pos);
                char ch = text[pos];
                if (ch == '[') {
                    if (activeSection != null) activeSection.BodyEnd = lineStart;
                    int headerStart = pos;
                    bool arrayOfTables = pos + 1 < len && text[pos + 1] == '[';
                    pos += arrayOfTables ? 2 : 1;
                    string sectionName = ReadSectionHeader(text, ref pos, arrayOfTables);
                    SkipRestOfLine(text, ref pos);
                    if (!arrayOfTables && sectionName != null) {
                        currentSection = sectionName;
                        activeSection = new TomlSection(sectionName, headerStart, pos, len);
                        sections.Add(activeSection);
                    } else {
                        // Array-of-tables or malformed header: isolate following keys from known sections.
                        currentSection = "\u0001";
                        activeSection = null;
                    }
                    continue;
                }

                string key;
                if (!TryReadKey(text, ref pos, out key)) {
                    SkipRestOfLine(text, ref pos);
                    continue;
                }
                SkipHorizontalSpace(text, ref pos);
                if (pos >= len || text[pos] != '=') {
                    SkipRestOfLine(text, ref pos);
                    continue;
                }
                pos++; // consume '='
                SkipHorizontalSpace(text, ref pos);
                if (pos >= len || text[pos] == '\r' || text[pos] == '\n' || text[pos] == '#') {
                    SkipRestOfLine(text, ref pos);
                    continue;
                }

                int valueStart = pos;
                TomlValueKind kind;
                long intVal;
                string strVal;
                bool boolVal;
                string[] arrVal;
                bool ok = TryReadValue(text, ref pos, 0, out kind, out intVal, out strVal, out boolVal, out arrVal);
                int valueEnd = pos;
                SkipRestOfLine(text, ref pos);
                if (ok && currentSection != "\u0001") {
                    entries[TomlDocument.LookupKey(currentSection, key)] =
                        new TomlEntry(currentSection, key, valueStart, valueEnd, kind, intVal, strVal, boolVal, arrVal);
                }
            }

            if (activeSection != null) activeSection.BodyEnd = len;
            return new TomlDocument(sections, entries);
        }

        public static string FormatString(string value, bool preferLiteral)
        {
            string text = value ?? "";
            if (preferLiteral && CanUseLiteralString(text))
                return "'" + text + "'";

            var sb = new StringBuilder(text.Length + 2);
            sb.Append('"');
            for (int i = 0; i < text.Length; i++) {
                char c = text[i];
                switch (c) {
                    case '\\': sb.Append(@"\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\b': sb.Append(@"\b"); break;
                    case '\f': sb.Append(@"\f"); break;
                    case '\n': sb.Append(@"\n"); break;
                    case '\r': sb.Append(@"\r"); break;
                    case '\t': sb.Append(@"\t"); break;
                    default:
                        if (c < 0x20 || c == 0x7F)
                            sb.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
                        else
                            sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        public static string FormatStringArray(IEnumerable<string> items, bool preferLiteral, string newline)
        {
            string nl = string.IsNullOrEmpty(newline) ? Environment.NewLine : newline;
            string[] array = items != null ? items.ToArray() : Array.Empty<string>();
            if (array.Length == 0) return "[]";
            var sb = new StringBuilder();
            sb.Append('[').Append(nl);
            for (int i = 0; i < array.Length; i++)
                sb.Append("  ").Append(FormatString(array[i], preferLiteral)).Append(',').Append(nl);
            sb.Append(']');
            return sb.ToString();
        }

        public static string DetectNewline(string text)
        {
            if (string.IsNullOrEmpty(text)) return Environment.NewLine;
            int lf = text.IndexOf('\n');
            if (lf < 0) return Environment.NewLine;
            return lf > 0 && text[lf - 1] == '\r' ? "\r\n" : "\n";
        }

        // Updates a single key's value span in place, preserving all comments, formatting, and unrelated keys.
        public static string SetValue(string source, string section, string key, string formattedValue)
        {
            string text = source ?? "";
            string nl = DetectNewline(text);
            TomlDocument doc = Parse(text);
            TomlEntry existing;
            if (doc.TryGetEntry(section, key, out existing))
                return text.Substring(0, existing.ValueStart) + formattedValue + text.Substring(existing.ValueEnd);

            TomlSection sec = null;
            for (int i = doc.Sections.Count - 1; i >= 0; i--) {
                if (string.Equals(doc.Sections[i].Name, section, StringComparison.Ordinal)) {
                    sec = doc.Sections[i];
                    break;
                }
            }

            string assignment = key + " = " + formattedValue + nl;
            if (sec != null) {
                int insertAt = TrimTrailingBlankLines(text, sec.HeaderEnd, sec.BodyEnd);
                string prefix = insertAt > 0 && text[insertAt - 1] != '\n' ? nl : "";
                return text.Substring(0, insertAt) + prefix + assignment + text.Substring(insertAt);
            }

            var sb = new StringBuilder(text);
            if (sb.Length > 0 && sb[sb.Length - 1] != '\n') sb.Append(nl);
            if (sb.Length > 0 && !EndsWithBlankLine(text)) sb.Append(nl);
            sb.Append('[').Append(section).Append(']').Append(nl);
            sb.Append(assignment);
            return sb.ToString();
        }

        // Appends a formatted string element to an existing TOML array in place, preserving comments inside the array.
        public static string AppendArrayString(string source, string section, string key, string formattedItem, IEnumerable<string> fallbackAllItems, bool preferLiteral)
        {
            string text = source ?? "";
            string nl = DetectNewline(text);
            TomlDocument doc = Parse(text);
            TomlEntry existing;
            if (!doc.TryGetEntry(section, key, out existing)
                || existing.Kind != TomlValueKind.StringArray
                || existing.ValueEnd - existing.ValueStart < 2
                || text[existing.ValueStart] != '['
                || text[existing.ValueEnd - 1] != ']') {
                return SetValue(text, section, key, FormatStringArray(fallbackAllItems, preferLiteral, nl));
            }

            int openIdx = existing.ValueStart;
            int closeIdx = existing.ValueEnd - 1;
            int lastTokenEnd;
            char lastTokenChar;
            string itemIndent;
            ScanArrayBody(text, openIdx + 1, closeIdx, out lastTokenEnd, out lastTokenChar, out itemIndent);

            if (lastTokenEnd < 0) {
                // Empty array (possibly with comments inside): keep comments if any, else emit clean multiline array.
                bool hasComment = text.IndexOf('#', openIdx + 1, closeIdx - openIdx - 1) >= 0;
                if (!hasComment)
                    return text.Substring(0, openIdx) + "[" + nl + "  " + formattedItem + "," + nl + "]" + text.Substring(closeIdx + 1);
                int closeLineStart = FindLineStart(text, closeIdx);
                string prefix = closeLineStart > openIdx + 1 && text[closeLineStart - 1] != '\n' ? nl : "";
                return text.Substring(0, closeLineStart) + prefix + "  " + formattedItem + "," + nl + text.Substring(closeLineStart);
            }

            bool isMultiline = text.IndexOf('\n', openIdx, closeIdx - openIdx) >= 0;
            if (!isMultiline) {
                string insertion = lastTokenChar == ',' ? " " + formattedItem : ", " + formattedItem;
                int at = lastTokenChar == ',' ? closeIdx : lastTokenEnd;
                return text.Substring(0, at) + insertion + text.Substring(at);
            }

            // Multiline array: add trailing comma to the previous element if missing, then insert new line before ']'.
            var sb = new StringBuilder(text);
            int shift = 0;
            if (lastTokenChar != ',') {
                sb.Insert(lastTokenEnd, ',');
                shift = 1;
            }
            int shiftedClose = closeIdx + shift;
            string indent = itemIndent.Length > 0 ? itemIndent : "  ";
            int lineStart = FindLineStart(sb.ToString(), shiftedClose);
            bool closeOnOwnLine = IsOnlyHorizontalSpace(sb, lineStart, shiftedClose);
            if (closeOnOwnLine) {
                sb.Insert(lineStart, indent + formattedItem + "," + nl);
            } else {
                sb.Insert(shiftedClose, nl + indent + formattedItem + "," + nl);
            }
            return sb.ToString();
        }

        static bool CanUseLiteralString(string text)
        {
            for (int i = 0; i < text.Length; i++) {
                char c = text[i];
                if (c == '\'' || c == '\r' || c == '\n' || c == 0x7F || (c < 0x20 && c != '\t'))
                    return false;
            }
            return true;
        }

        static int FindLineStart(string text, int index)
        {
            int i = index;
            while (i > 0 && text[i - 1] != '\n') i--;
            return i;
        }

        static bool IsOnlyHorizontalSpace(StringBuilder sb, int start, int end)
        {
            for (int i = start; i < end; i++) {
                char c = sb[i];
                if (c != ' ' && c != '\t') return false;
            }
            return true;
        }

        static int TrimTrailingBlankLines(string text, int minPos, int endPos)
        {
            int i = endPos;
            while (i > minPos) {
                int lineStart = i;
                while (lineStart > minPos && text[lineStart - 1] != '\n') lineStart--;
                bool blank = true;
                for (int k = lineStart; k < i; k++) {
                    char c = text[k];
                    if (c != ' ' && c != '\t' && c != '\r' && c != '\n') { blank = false; break; }
                }
                if (!blank) break;
                i = lineStart > minPos && text[lineStart - 1] == '\n' ? lineStart - 1 : lineStart;
                if (i > minPos && text[i - 1] == '\r') i--;
            }
            // Include the newline terminating the last non-blank line if present.
            if (i < endPos && text[i] == '\r') i++;
            if (i < endPos && text[i] == '\n') i++;
            return i;
        }

        static bool EndsWithBlankLine(string text)
        {
            int i = text.Length;
            int newlines = 0;
            while (i > 0) {
                char c = text[i - 1];
                if (c == '\n') { newlines++; if (newlines >= 2) return true; }
                else if (c != '\r' && c != ' ' && c != '\t') return false;
                i--;
            }
            return false;
        }

        static void ScanArrayBody(string text, int start, int end, out int lastTokenEnd, out char lastTokenChar, out string lastItemIndent)
        {
            lastTokenEnd = -1;
            lastTokenChar = '\0';
            lastItemIndent = "";
            int pos = start;
            while (pos < end) {
                char c = text[pos];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n') { pos++; continue; }
                if (c == '#') {
                    while (pos < end && text[pos] != '\n') pos++;
                    continue;
                }
                int tokenStart = pos;
                if (c == '"') {
                    string ignored;
                    if (!TryReadBasicString(text, ref pos, out ignored)) pos++;
                } else if (c == '\'') {
                    string ignored;
                    if (!TryReadLiteralString(text, ref pos, out ignored)) pos++;
                } else {
                    pos++;
                }
                if (pos > end) pos = end;
                lastTokenEnd = pos;
                lastTokenChar = text[pos - 1];
                if (c != ',') {
                    int ls = FindLineStart(text, tokenStart);
                    if (IsOnlyHorizontalSpaceString(text, ls, tokenStart))
                        lastItemIndent = text.Substring(ls, tokenStart - ls);
                }
            }
        }

        static bool IsOnlyHorizontalSpaceString(string text, int start, int end)
        {
            for (int i = start; i < end; i++) {
                char c = text[i];
                if (c != ' ' && c != '\t') return false;
            }
            return true;
        }

        static void SkipHorizontalSpace(string text, ref int pos)
        {
            while (pos < text.Length && (text[pos] == ' ' || text[pos] == '\t')) pos++;
        }

        static void SkipRestOfLine(string text, ref int pos)
        {
            while (pos < text.Length && text[pos] != '\n') pos++;
            if (pos < text.Length && text[pos] == '\n') pos++;
        }

        static void SkipSpaceAndComments(string text, ref int pos, bool includeNewlines)
        {
            int len = text.Length;
            while (pos < len) {
                char c = text[pos];
                if (c == ' ' || c == '\t' || (includeNewlines && (c == '\r' || c == '\n'))) {
                    pos++;
                } else if (c == '#') {
                    while (pos < len && text[pos] != '\n') pos++;
                } else {
                    break;
                }
            }
        }

        static string ReadSectionHeader(string text, ref int pos, bool doubleBracket)
        {
            int len = text.Length;
            var parts = new List<string>();
            while (pos < len) {
                SkipHorizontalSpace(text, ref pos);
                string part;
                if (!TryReadKey(text, ref pos, out part)) return null;
                parts.Add(part);
                SkipHorizontalSpace(text, ref pos);
                if (pos < len && text[pos] == '.') { pos++; continue; }
                if (pos < len && text[pos] == ']') {
                    pos++;
                    if (doubleBracket) {
                        if (pos >= len || text[pos] != ']') return null;
                        pos++;
                    }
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
            char c = text[pos];
            if (c == '"') return TryReadBasicString(text, ref pos, out key);
            if (c == '\'') return TryReadLiteralString(text, ref pos, out key);
            int start = pos;
            while (pos < text.Length && IsBareKeyChar(text[pos])) pos++;
            if (pos == start) return false;
            key = text.Substring(start, pos - start);
            return true;
        }

        static bool IsBareKeyChar(char c)
        {
            return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '-';
        }

        static bool TryReadValue(string text, ref int pos, int depth, out TomlValueKind kind,
            out long intVal, out string strVal, out bool boolVal, out string[] arrVal)
        {
            kind = TomlValueKind.Other;
            intVal = 0;
            strVal = null;
            boolVal = false;
            arrVal = null;
            if (depth > 8 || pos >= text.Length) return false;

            char c = text[pos];
            if (c == '"') {
                if (TryReadBasicString(text, ref pos, out strVal)) {
                    kind = TomlValueKind.String;
                    return true;
                }
                return false;
            }
            if (c == '\'') {
                if (TryReadLiteralString(text, ref pos, out strVal)) {
                    kind = TomlValueKind.String;
                    return true;
                }
                return false;
            }
            if (c == '[') {
                return TryReadArray(text, ref pos, depth + 1, out kind, out arrVal);
            }
            if (c == '{') {
                return TrySkipInlineTable(text, ref pos, depth + 1);
            }

            int start = pos;
            while (pos < text.Length) {
                char cur = text[pos];
                if (cur == ' ' || cur == '\t' || cur == '\r' || cur == '\n' || cur == '#' || cur == ',' || cur == ']' || cur == '}')
                    break;
                pos++;
            }
            if (pos == start) return false;
            string token = text.Substring(start, pos - start);
            if (string.Equals(token, "true", StringComparison.Ordinal)) {
                kind = TomlValueKind.Boolean;
                boolVal = true;
                return true;
            }
            if (string.Equals(token, "false", StringComparison.Ordinal)) {
                kind = TomlValueKind.Boolean;
                boolVal = false;
                return true;
            }
            if (TryParseTomlInteger(token, out intVal)) {
                kind = TomlValueKind.Integer;
                return true;
            }
            kind = TomlValueKind.Other;
            return true;
        }

        static bool TryReadBasicString(string text, ref int pos, out string value)
        {
            value = null;
            int len = text.Length;
            if (pos >= len || text[pos] != '"') return false;
            bool multiline = pos + 2 < len && text[pos + 1] == '"' && text[pos + 2] == '"';
            pos += multiline ? 3 : 1;
            if (multiline) {
                if (pos < len && text[pos] == '\r') pos++;
                if (pos < len && text[pos] == '\n') pos++;
            }

            var sb = new StringBuilder();
            while (pos < len) {
                char c = text[pos++];
                if (multiline) {
                    if (c == '"' && pos + 1 < len && text[pos] == '"' && text[pos + 1] == '"') {
                        pos += 2;
                        value = sb.ToString();
                        return true;
                    }
                } else {
                    if (c == '"') {
                        value = sb.ToString();
                        return true;
                    }
                    if (c == '\r' || c == '\n') return false;
                }
                if (c == '\\') {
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
                        case 'u':
                            if (!TryAppendUnicodeEscape(text, ref pos, 4, sb)) return false;
                            break;
                        case 'U':
                            if (!TryAppendUnicodeEscape(text, ref pos, 8, sb)) return false;
                            break;
                        case '\r':
                        case '\n':
                        case ' ':
                        case '\t':
                            if (!multiline) return false;
                            if (esc == ' ' || esc == '\t') {
                                while (pos < len && (text[pos] == ' ' || text[pos] == '\t')) pos++;
                                if (pos < len && text[pos] == '\r') pos++;
                                if (pos >= len || text[pos] != '\n') return false;
                                pos++;
                            } else if (esc == '\r' && pos < len && text[pos] == '\n') {
                                pos++;
                            }
                            while (pos < len && (text[pos] == ' ' || text[pos] == '\t' || text[pos] == '\r' || text[pos] == '\n')) pos++;
                            break;
                        default:
                            return false;
                    }
                } else {
                    sb.Append(c);
                }
            }
            return false;
        }

        static bool TryAppendUnicodeEscape(string text, ref int pos, int digits, StringBuilder sb)
        {
            if (pos + digits > text.Length) return false;
            int codePoint;
            if (!int.TryParse(text.Substring(pos, digits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out codePoint))
                return false;
            if (codePoint < 0 || codePoint > 0x10FFFF || (codePoint >= 0xD800 && codePoint <= 0xDFFF))
                return false;
            pos += digits;
            sb.Append(char.ConvertFromUtf32(codePoint));
            return true;
        }

        static bool TryReadLiteralString(string text, ref int pos, out string value)
        {
            value = null;
            int len = text.Length;
            if (pos >= len || text[pos] != '\'') return false;
            bool multiline = pos + 2 < len && text[pos + 1] == '\'' && text[pos + 2] == '\'';
            pos += multiline ? 3 : 1;
            if (multiline) {
                if (pos < len && text[pos] == '\r') pos++;
                if (pos < len && text[pos] == '\n') pos++;
            }
            int start = pos;
            while (pos < len) {
                char c = text[pos];
                if (multiline) {
                    if (c == '\'' && pos + 2 < len && text[pos + 1] == '\'' && text[pos + 2] == '\'') {
                        value = text.Substring(start, pos - start);
                        pos += 3;
                        return true;
                    }
                } else {
                    if (c == '\'') {
                        value = text.Substring(start, pos - start);
                        pos++;
                        return true;
                    }
                    if (c == '\r' || c == '\n') return false;
                }
                pos++;
            }
            return false;
        }

        static bool TryReadArray(string text, ref int pos, int depth, out TomlValueKind kind, out string[] values)
        {
            kind = TomlValueKind.Other;
            values = null;
            if (pos >= text.Length || text[pos] != '[') return false;
            pos++; // '['
            var strings = new List<string>();
            bool allStrings = true;
            while (pos < text.Length) {
                SkipSpaceAndComments(text, ref pos, includeNewlines: true);
                if (pos >= text.Length) return false;
                if (text[pos] == ']') {
                    pos++;
                    if (allStrings) {
                        kind = TomlValueKind.StringArray;
                        values = strings.ToArray();
                    }
                    return true;
                }
                TomlValueKind itemKind;
                long ignoredInt;
                string itemStr;
                bool ignoredBool;
                string[] ignoredArr;
                if (!TryReadValue(text, ref pos, depth, out itemKind, out ignoredInt, out itemStr, out ignoredBool, out ignoredArr))
                    return false;
                if (itemKind == TomlValueKind.String) strings.Add(itemStr);
                else allStrings = false;

                SkipSpaceAndComments(text, ref pos, includeNewlines: true);
                if (pos >= text.Length) return false;
                if (text[pos] == ',') { pos++; continue; }
                if (text[pos] == ']') {
                    pos++;
                    if (allStrings) {
                        kind = TomlValueKind.StringArray;
                        values = strings.ToArray();
                    }
                    return true;
                }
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
                string ignoredKey;
                if (!TryReadKey(text, ref pos, out ignoredKey)) return false;
                SkipHorizontalSpace(text, ref pos);
                if (pos >= text.Length || text[pos] != '=') return false;
                pos++;
                SkipHorizontalSpace(text, ref pos);
                TomlValueKind ignoredKind;
                long ignoredInt;
                string ignoredStr;
                bool ignoredBool;
                string[] ignoredArr;
                if (!TryReadValue(text, ref pos, depth + 1, out ignoredKind, out ignoredInt, out ignoredStr, out ignoredBool, out ignoredArr))
                    return false;
                SkipHorizontalSpace(text, ref pos);
                if (pos >= text.Length) return false;
                if (text[pos] == ',') { pos++; continue; }
                if (text[pos] == '}') { pos++; return true; }
                return false;
            }
            return false;
        }

        static bool TryParseTomlInteger(string token, out long value)
        {
            value = 0;
            if (string.IsNullOrEmpty(token)) return false;
            int start = 0;
            bool negative = false;
            if (token[0] == '+' || token[0] == '-') {
                negative = token[0] == '-';
                start = 1;
            }
            if (start >= token.Length) return false;
            var clean = new StringBuilder(token.Length);
            if (negative) clean.Append('-');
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

        public static Config Default()
        {
            return new Config(DisplaySettings.Parse(null), ResolutionPresets.Defaults(), Array.Empty<string>());
        }

        public static Config Parse(string tomlText)
        {
            if (string.IsNullOrWhiteSpace(tomlText)) return Default();
            TomlDocument doc = Toml.Parse(tomlText);

            DisplaySettings display = ParseDisplay(doc);
            ResolutionPreset[] presets = ParsePresets(doc);
            string[] apps = ParseRegisteredApps(doc);
            return new Config(display, presets, apps);
        }

        static DisplaySettings ParseDisplay(TomlDocument doc)
        {
            DisplaySettings defaults = DisplaySettings.Parse(null);
            TomlEntry widthEntry, heightEntry, scaleEntry;
            bool widthPresent = doc.TryGetEntry("display", "width", out widthEntry);
            bool heightPresent = doc.TryGetEntry("display", "height", out heightEntry);
            bool scalePresent = doc.TryGetEntry("display", "scale", out scaleEntry);
            if (!widthPresent && !heightPresent && !scalePresent) return defaults;

            int width, height, scale;
            bool hasWidth = doc.TryGetInt("display", "width", out width);
            bool hasHeight = doc.TryGetInt("display", "height", out height);
            bool hasScale = doc.TryGetInt("display", "scale", out scale);
            if ((widthPresent && !hasWidth) || (heightPresent && !hasHeight) || (scalePresent && !hasScale))
                return defaults;

            if (!hasWidth && !hasHeight) {
                width = defaults.Width;
                height = defaults.Height;
            } else if (!hasWidth || !hasHeight) {
                return defaults;
            }
            if (!hasScale) scale = 0;

            string formatted = width.ToString(CultureInfo.InvariantCulture) + "x" + height.ToString(CultureInfo.InvariantCulture)
                + (scale != 0 ? "x" + scale.ToString(CultureInfo.InvariantCulture) : "");
            return DisplaySettings.Parse(formatted);
        }

        static ResolutionPreset[] ParsePresets(TomlDocument doc)
        {
            string[] raw;
            if (!doc.TryGetStringArray("display", "presets", out raw) || raw == null || raw.Length == 0)
                return ResolutionPresets.Defaults();

            var list = new List<ResolutionPreset>();
            var seen = new HashSet<long>();
            for (int i = 0; i < raw.Length && list.Count < ResolutionPresets.MaxCount; i++) {
                ResolutionPreset item;
                if (!ResolutionPresets.TryParseLine(raw[i], out item)) continue;
                long key = ((long)item.Width << 32) | (uint)item.Height;
                if (seen.Add(key)) list.Add(item);
            }
            return list.Count > 0 ? list.ToArray() : ResolutionPresets.Defaults();
        }

        static string[] ParseRegisteredApps(TomlDocument doc)
        {
            string[] raw;
            if (!doc.TryGetStringArray("apps", "registered", out raw) || raw == null || raw.Length == 0)
                return Array.Empty<string>();

            return raw
                .Where(p => !string.IsNullOrWhiteSpace(p) && p.Length <= 2048)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(MaxRegisteredApps)
                .ToArray();
        }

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
            var sb = new StringBuilder();
            sb.Append("# Annex configuration").Append(nl);
            sb.Append("# Edit and save this file — resolution presets reload automatically.").Append(nl);
            sb.Append(nl);
            sb.Append("[display]").Append(nl);
            sb.Append("width = ").Append(Display.Width.ToString(CultureInfo.InvariantCulture)).Append(nl);
            sb.Append("height = ").Append(Display.Height.ToString(CultureInfo.InvariantCulture)).Append(nl);
            sb.Append("scale = ").Append(Display.Scale.ToString(CultureInfo.InvariantCulture)).Append(nl);
            sb.Append("presets = ").Append(Toml.FormatStringArray(
                Presets.Select(p => FormatPresetEntry(p.Width, p.Height, p.Tag)),
                preferLiteral: false,
                newline: nl)).Append(nl);
            sb.Append(nl);
            sb.Append("[apps]").Append(nl);
            sb.Append("# Use single quotes for Windows paths, e.g. 'C:\\Games\\game.exe'").Append(nl);
            sb.Append("registered = ").Append(Toml.FormatStringArray(
                RegisteredApps,
                preferLiteral: true,
                newline: nl)).Append(nl);
            return sb.ToString();
        }
    }

    static class ConfigStore
    {
        public const string FileName = "annex.toml";
        const int MaxFileBytes = 128 * 1024;
        const int MaxLegacyBytes = 65536;

        public static string FilePath(string root)
        {
            return Path.Combine(root, FileName);
        }

        public static Config Load(string root)
        {
            try {
                string path = FilePath(root);
                Config migrated = TryMigrateLegacy(root);
                if (migrated != null) return migrated;
                string text = AtomicFile.TryReadAllText(path, MaxFileBytes);
                return text != null ? Config.Parse(text) : Config.Default();
            } catch (Exception) {
                return Config.Default();
            }
        }

        public static string EnsureFile(string root)
        {
            string path = FilePath(root);
            FileLock.WithLock(path, delegate {
                if (File.Exists(path)) return;
                if (MigrateLegacyLocked(root) != null) return;
                AtomicFile.WriteAllText(path, Config.Default().Format());
            });
            return path;
        }

        public static void SetDisplay(string root, DisplaySettings display)
        {
            if (display == null) throw new ArgumentNullException(nameof(display));
            string path = FilePath(root);
            FileLock.WithLock(path, delegate {
                string existing = ReadOrInitializeLocked(root);
                string updated = Toml.SetValue(existing, "display", "width", display.Width.ToString(CultureInfo.InvariantCulture));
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
            return FileLock.WithLock(path, delegate {
                string existing = ReadOrInitializeLocked(root);
                Config current = Config.Parse(existing);
                for (int i = 0; i < current.Presets.Length; i++)
                    if (current.Presets[i].Width == width && current.Presets[i].Height == height) return false;

                string entry = Config.FormatPresetEntry(width, height, tag);
                IEnumerable<string> fallbackAll = current.Presets
                    .Select(p => Config.FormatPresetEntry(p.Width, p.Height, p.Tag))
                    .Concat(new[] { entry });
                string updated = Toml.AppendArrayString(existing, "display", "presets",
                    Toml.FormatString(entry, preferLiteral: false), fallbackAll, preferLiteral: false);
                AtomicFile.WriteAllText(path, updated);
                return true;
            });
        }

        public static string[] RegisterApp(string root, string executablePath)
        {
            if (string.IsNullOrWhiteSpace(executablePath))
                throw new ArgumentException("Executable path is required.", nameof(executablePath));

            string path = FilePath(root);
            return FileLock.WithLock(path, delegate {
                string existing = ReadOrInitializeLocked(root);
                Config current = Config.Parse(existing);
                var list = new List<string>(current.RegisteredApps);
                bool alreadyPresent = list.Contains(executablePath, StringComparer.OrdinalIgnoreCase);
                if (list.Count >= Config.MaxRegisteredApps && !alreadyPresent)
                    throw new IOException("The child app list is full (16). Remove an entry from annex.toml before adding another.");
                if (!alreadyPresent) {
                    list.Add(executablePath);
                    string updated = Toml.AppendArrayString(existing, "apps", "registered",
                        Toml.FormatString(executablePath, preferLiteral: true), list, preferLiteral: true);
                    AtomicFile.WriteAllText(path, updated);
                }
                return list.ToArray();
            });
        }

        static string ReadOrInitializeLocked(string root)
        {
            string path = FilePath(root);
            if (!File.Exists(path)) {
                Config migrated = MigrateLegacyLocked(root);
                if (migrated == null) return Config.Default().Format();
            }
            string text = AtomicFile.TryReadAllText(path, MaxFileBytes);
            return text ?? Config.Default().Format();
        }

        static Config TryMigrateLegacy(string root)
        {
            string path = FilePath(root);
            if (File.Exists(path)) return null;
            if (!HasLegacyFiles(root)) return null;
            try {
                return FileLock.WithLock(path, () => MigrateLegacyLocked(root));
            } catch (Exception) {
                return ReadLegacyInMemory(root);
            }
        }

        static bool HasLegacyFiles(string root)
        {
            return File.Exists(Path.Combine(root, "display.cfg"))
                || File.Exists(Path.Combine(root, "resolutions.cfg"))
                || File.Exists(Path.Combine(root, "child-apps.txt"));
        }

        static Config MigrateLegacyLocked(string root)
        {
            string path = FilePath(root);
            if (File.Exists(path) || !HasLegacyFiles(root)) return null;

            Config migrated = ReadLegacyInMemory(root);
            AtomicFile.WriteAllText(path, migrated.Format());
            DeleteQuietly(Path.Combine(root, "display.cfg"));
            DeleteQuietly(Path.Combine(root, "resolutions.cfg"));
            DeleteQuietly(Path.Combine(root, "child-apps.txt"));
            return migrated;
        }

        static Config ReadLegacyInMemory(string root)
        {
            DisplaySettings display = DisplaySettings.Parse(null);
            string displayText = AtomicFile.TryReadAllText(Path.Combine(root, "display.cfg"), MaxLegacyBytes);
            if (displayText != null) display = DisplaySettings.Parse(displayText);

            ResolutionPreset[] presets = ResolutionPresets.Defaults();
            string resText = AtomicFile.TryReadAllText(Path.Combine(root, "resolutions.cfg"), MaxLegacyBytes);
            if (resText != null) presets = ResolutionPresets.Parse(resText);

            string[] apps = ReadLegacyRegisteredApps(Path.Combine(root, "child-apps.txt"));
            return new Config(display, presets, apps);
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
                    if (!string.IsNullOrWhiteSpace(decoded) && decoded.Length <= 2048
                        && !list.Contains(decoded, StringComparer.OrdinalIgnoreCase))
                        list.Add(decoded);
                }
                return list.ToArray();
            } catch (Exception) {
                return Array.Empty<string>();
            }
        }

        static void DeleteQuietly(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
        }
    }
}
