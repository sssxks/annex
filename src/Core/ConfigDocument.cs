using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Tomlyn.Parsing;
using Tomlyn.Syntax;

namespace Annex.Core
{
    // Keep the original text outside the edited tokens, including comments and whitespace.
    sealed class ConfigDocument
    {
        static readonly Dictionary<string, string[]> keys = new Dictionary<string, string[]>(StringComparer.Ordinal) {
            ["launcher"] = new[] { "auto_start_desktop" },
            ["display"] = new[] { "width", "height", "scale", "presets" },
            ["apps"] = new[] { "registered" },
            ["streaming"] = new[] { "address", "custom_host" },
            ["sing_box"] = new[] { "api_url" }
        };

        readonly DocumentSyntax document;

        ConfigDocument(DocumentSyntax document) { this.document = document; }

        public static ConfigDocument Parse(string text)
        {
            DocumentSyntax doc = SyntaxParser.Parse(text, "annex.toml");
            if (doc.HasErrors) throw new InvalidDataException(doc.Diagnostics.ToString());
            foreach (var item in doc.KeyValues) Validate(null, item.Key);
            foreach (var table in doc.Tables) {
                string section = Name(table.Name.Key);
                if (table is not TableSyntax || table.Name.DotKeys.ChildrenCount != 0 || !keys.ContainsKey(section))
                    throw new InvalidDataException($"Unknown table {table.Name} in annex.toml.");
                foreach (var item in table.Items) Validate(section, item.Key);
            }
            return new ConfigDocument(doc);
        }

        static void Validate(string section, KeySyntax key)
        {
            string name = Name(key.Key);
            int dots = key.DotKeys.ChildrenCount;
            if (section == null && dots == 1) {
                section = name;
                name = Name(key.DotKeys.First().Key);
            } else if (section == null || dots != 0) {
                string prefix = section == null ? "" : section + ".";
                throw new InvalidDataException($"Unknown key {prefix}{key} in annex.toml.");
            }
            if (!keys.TryGetValue(section, out var allowed) || !allowed.Contains(name, StringComparer.Ordinal))
                throw new InvalidDataException($"Unknown key {section}.{name} in annex.toml.");
        }

        static string Name(BareKeyOrStringValueSyntax key) =>
            key is BareKeySyntax bare ? bare.Key.Text : ((StringValueSyntax)key).Value;

        TableSyntax Table(string section) => document.Tables.OfType<TableSyntax>()
            .FirstOrDefault(t => t.Name.DotKeys.ChildrenCount == 0 && Name(t.Name.Key) == section);

        public ValueSyntax Value(string section, string key) =>
            Table(section)?.Items.FirstOrDefault(i => i.Key.DotKeys.ChildrenCount == 0 && Name(i.Key.Key) == key)?.Value
            ?? document.KeyValues.FirstOrDefault(i => i.Key.DotKeys.ChildrenCount == 1 && Name(i.Key.Key) == section
                && Name(i.Key.DotKeys.First().Key) == key)?.Value;

        public IEnumerable<string> Strings(string section, string key) =>
            Value(section, key) is ArraySyntax array
                ? array.Items.Select(i => i.Value).OfType<StringValueSyntax>().Select(s => s.Value)
                : Enumerable.Empty<string>();

        public static string FormatString(string text, bool preferLiteral)
        {
            if (preferLiteral && !text.Any(c => c == '\'' || char.IsControl(c))) return "'" + text + "'";
            return new StringValueSyntax(text).Token.Text;
        }

        public static string FormatStringArray(IEnumerable<string> items, bool preferLiteral, string newline)
        {
            var sb = new StringBuilder("[");
            foreach (string item in items) sb.Append(newline).Append("  ").Append(FormatString(item, preferLiteral)).Append(',');
            if (sb.Length > 1) sb.Append(newline);
            return sb.Append(']').ToString();
        }

        static string Newline(string text) => text.Contains("\r\n") ? "\r\n" : "\n";

        public static string SetValue(string text, string section, string key, string formatted)
        {
            ConfigDocument doc = Parse(text);
            ValueSyntax value = doc.Value(section, key);
            if (value != null)
                return text.Substring(0, value.Span.Start.Offset) + formatted + text.Substring(value.Span.End.Offset + 1);

            string nl = Newline(text);
            string assignment = key + " = " + formatted + nl;
            TableSyntax table = doc.Table(section);
            if (table != null) {
                int end = table.Items.LastOrDefault()?.Value.Span.End.Offset ?? table.CloseBracket.Span.End.Offset;
                int lf = text.IndexOf('\n', end);
                return lf < 0 ? text + nl + assignment : text.Insert(lf + 1, assignment);
            }
            if (doc.document.KeyValues.Any(i => i.Key.DotKeys.ChildrenCount > 0 && Name(i.Key.Key) == section))
                return section + "." + assignment + text;
            return text + (text.Length > 0 ? nl : "") + "[" + section + "]" + nl + assignment;
        }

        public static string AppendArrayString(string text, string section, string key, string formatted,
            IEnumerable<string> fallback, bool preferLiteral)
        {
            string nl = Newline(text);
            if (Parse(text).Value(section, key) is not ArraySyntax array)
                return SetValue(text, section, key, FormatStringArray(fallback, preferLiteral, nl));

            int close = array.CloseBracket.Span.Start.Offset;
            int line = text.LastIndexOf('\n', close) + 1;
            ArrayItemSyntax last = array.Items.LastOrDefault();
            if (line <= array.OpenBracket.Span.Start.Offset)
                return text.Insert(close, (last == null ? "" : last.Comma == null ? ", " : " ") + formatted);

            string indent = "  ";
            if (last != null) {
                int start = last.Value.Span.Start.Offset;
                int from = text.LastIndexOf('\n', start) + 1;
                string prefix = text.Substring(from, start - from);
                if (string.IsNullOrWhiteSpace(prefix)) indent = prefix;
            }
            string updated = string.IsNullOrWhiteSpace(text.Substring(line, close - line))
                ? text.Insert(line, indent + formatted + "," + nl)
                : text.Insert(close, nl + indent + formatted + "," + nl);
            return last != null && last.Comma == null ? updated.Insert(last.Value.Span.End.Offset + 1, ",") : updated;
        }
    }
}
