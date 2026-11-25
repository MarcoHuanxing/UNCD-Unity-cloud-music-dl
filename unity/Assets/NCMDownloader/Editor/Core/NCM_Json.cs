using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace NCMDownloader
{
    /// <summary>
    /// Zero-dependency RFC 8259 JSON parser and serializer for Unity Editor plugins.
    /// </summary>
    public static class NCMJson
    {
        public static object Parse(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            using (var reader = new StringReader(json))
                return ParseValue(reader);
        }

        public static Dictionary<string, object> ParseObject(string json)
        {
            return Parse(json) as Dictionary<string, object>;
        }

        public static string Stringify(object obj, bool pretty = false, int indentSize = 4)
        {
            var sb = new StringBuilder(256);
            WriteValue(obj, sb, pretty, indentSize, 0);
            return sb.ToString();
        }

        public static Dictionary<string, object> AsDict(object v) => v as Dictionary<string, object>;
        public static List<object> AsList(object v) => v as List<object>;

        public static object GetPath(object root, params string[] keys)
        {
            object cur = root;
            if (keys == null) return cur;
            for (int i = 0; i < keys.Length; i++)
            {
                var d = cur as Dictionary<string, object>;
                if (d == null || !d.TryGetValue(keys[i], out cur))
                    return null;
            }
            return cur;
        }

        public static string GetString(object root, params string[] keys)
        {
            object v = GetPath(root, keys);
            if (v == null) return string.Empty;
            if (v is string s) return s;
            if (v is IConvertible c) return c.ToString(CultureInfo.InvariantCulture);
            return string.Empty;
        }

        public static long GetLong(object root, params string[] keys)
        {
            object v = GetPath(root, keys);
            if (v == null) return 0L;
            if (v is long l) return l;
            if (v is int i) return i;
            if (v is double d) return (long)d;
            if (v is string s && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
                return parsed;
            return 0L;
        }

        public static int GetInt(object root, params string[] keys) => (int)GetLong(root, keys);

        public static bool GetBool(object root, params string[] keys)
        {
            object v = GetPath(root, keys);
            if (v is bool b) return b;
            if (v is long l) return l != 0;
            if (v is string s && bool.TryParse(s, out bool parsed)) return parsed;
            return false;
        }

        // -----------------------------------------------------------------
        // Parser
        // -----------------------------------------------------------------

        private static void EatWhitespace(StringReader r)
        {
            while (r.Peek() != -1 && char.IsWhiteSpace((char)r.Peek()))
                r.Read();
        }

        private static object ParseValue(StringReader r)
        {
            EatWhitespace(r);
            int p = r.Peek();
            if (p == -1) return null;

            char c = (char)p;
            switch (c)
            {
                case '{': return ParseObjectInternal(r);
                case '[': return ParseArrayInternal(r);
                case '"': return ParseStringInternal(r);
                case 't': ConsumeLiteral(r, "true"); return true;
                case 'f': ConsumeLiteral(r, "false"); return false;
                case 'n': ConsumeLiteral(r, "null"); return null;
                default:
                    if (c == '-' || (c >= '0' && c <= '9'))
                        return ParseNumberInternal(r);
                    throw new FormatException("Unexpected JSON character: " + c);
            }
        }

        private static Dictionary<string, object> ParseObjectInternal(StringReader r)
        {
            var dict = new Dictionary<string, object>(StringComparer.Ordinal);
            r.Read(); // '{'
            while (true)
            {
                EatWhitespace(r);
                int p = r.Peek();
                if (p == -1) throw new FormatException("Unterminated JSON object.");
                if ((char)p == '}') { r.Read(); return dict; }
                if ((char)p == ',') { r.Read(); continue; }

                string key = ParseStringInternal(r);
                EatWhitespace(r);
                if (r.Read() != ':') throw new FormatException("Expected ':' in JSON object.");
                dict[key] = ParseValue(r);
            }
        }

        private static List<object> ParseArrayInternal(StringReader r)
        {
            var list = new List<object>();
            r.Read(); // '['
            while (true)
            {
                EatWhitespace(r);
                int p = r.Peek();
                if (p == -1) throw new FormatException("Unterminated JSON array.");
                if ((char)p == ']') { r.Read(); return list; }
                if ((char)p == ',') { r.Read(); continue; }
                list.Add(ParseValue(r));
            }
        }

        private static string ParseStringInternal(StringReader r)
        {
            if (r.Read() != '"') throw new FormatException("Expected '\"' in JSON string.");
            var sb = new StringBuilder();
            while (true)
            {
                int ch = r.Read();
                if (ch == -1) throw new FormatException("Unterminated JSON string.");
                char c = (char)ch;
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }

                int esc = r.Read();
                if (esc == -1) throw new FormatException("Unterminated JSON escape.");
                switch ((char)esc)
                {
                    case '"':  sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/':  sb.Append('/'); break;
                    case 'b':  sb.Append('\b'); break;
                    case 'f':  sb.Append('\f'); break;
                    case 'n':  sb.Append('\n'); break;
                    case 'r':  sb.Append('\r'); break;
                    case 't':  sb.Append('\t'); break;
                    case 'u':
                        char[] hex = new char[4];
                        for (int i = 0; i < 4; i++)
                        {
                            int hc = r.Read();
                            if (hc == -1) throw new FormatException("Invalid \\u escape.");
                            hex[i] = (char)hc;
                        }
                        int code = Convert.ToInt32(new string(hex), 16);
                        sb.Append((char)code);
                        break;
                    default:
                        sb.Append((char)esc);
                        break;
                }
            }
        }

        private static object ParseNumberInternal(StringReader r)
        {
            var sb = new StringBuilder();
            bool isFloat = false;
            while (r.Peek() != -1)
            {
                char c = (char)r.Peek();
                if ((c >= '0' && c <= '9') || c == '-' || c == '+')
                {
                    sb.Append(c);
                    r.Read();
                }
                else if (c == '.' || c == 'e' || c == 'E')
                {
                    isFloat = true;
                    sb.Append(c);
                    r.Read();
                }
                else break;
            }
            string raw = sb.ToString();
            if (!isFloat && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
                return l;
            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                return d;
            throw new FormatException("Invalid JSON number: " + raw);
        }

        private static void ConsumeLiteral(StringReader r, string literal)
        {
            for (int i = 0; i < literal.Length; i++)
            {
                if (r.Read() != literal[i])
                    throw new FormatException("Invalid JSON literal, expected " + literal);
            }
        }

        // -----------------------------------------------------------------
        // Serializer
        // -----------------------------------------------------------------

        private static void WriteValue(object v, StringBuilder sb, bool pretty, int indentSize, int depth)
        {
            if (v == null) { sb.Append("null"); return; }
            if (v is bool b) { sb.Append(b ? "true" : "false"); return; }
            if (v is string s) { WriteString(s, sb); return; }
            if (v is int || v is long || v is uint || v is ulong || v is short || v is byte)
            {
                sb.Append(Convert.ToString(v, CultureInfo.InvariantCulture));
                return;
            }
            if (v is float f)
            {
                sb.Append(float.IsNaN(f) || float.IsInfinity(f) ? "0" : f.ToString("R", CultureInfo.InvariantCulture));
                return;
            }
            if (v is double d)
            {
                sb.Append(double.IsNaN(d) || double.IsInfinity(d) ? "0" : d.ToString("R", CultureInfo.InvariantCulture));
                return;
            }
            if (v is IDictionary dict)
            {
                WriteDict(dict, sb, pretty, indentSize, depth);
                return;
            }
            if (v is IList list)
            {
                WriteList(list, sb, pretty, indentSize, depth);
                return;
            }
            WriteString(v.ToString(), sb);
        }

        private static void WriteDict(IDictionary dict, StringBuilder sb, bool pretty, int indentSize, int depth)
        {
            sb.Append('{');
            bool first = true;
            foreach (DictionaryEntry entry in dict)
            {
                if (!first) sb.Append(',');
                first = false;
                if (pretty)
                {
                    sb.Append('\n');
                    sb.Append(' ', (depth + 1) * indentSize);
                }
                WriteString(Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty, sb);
                sb.Append(pretty ? ": " : ":");
                WriteValue(entry.Value, sb, pretty, indentSize, depth + 1);
            }
            if (pretty && !first)
            {
                sb.Append('\n');
                sb.Append(' ', depth * indentSize);
            }
            sb.Append('}');
        }

        private static void WriteList(IList list, StringBuilder sb, bool pretty, int indentSize, int depth)
        {
            sb.Append('[');
            for (int i = 0; i < list.Count; i++)
            {
                if (i > 0) sb.Append(',');
                if (pretty)
                {
                    sb.Append('\n');
                    sb.Append(' ', (depth + 1) * indentSize);
                }
                WriteValue(list[i], sb, pretty, indentSize, depth + 1);
            }
            if (pretty && list.Count > 0)
            {
                sb.Append('\n');
                sb.Append(' ', depth * indentSize);
            }
            sb.Append(']');
        }

        private static void WriteString(string s, StringBuilder sb)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"':  sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                            sb.AppendFormat(CultureInfo.InvariantCulture, "\\u{0:x4}", (int)c);
                        else
                            sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }
    }
}
