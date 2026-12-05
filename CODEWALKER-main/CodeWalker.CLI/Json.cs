using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace CodeWalker.Cli
{
    /// <summary>
    /// Минимальный, беззависимостный JSON-сериализатор для графов объектов
    /// (Dictionary&lt;string,object&gt;, списки, строки, числа, bool, null).
    /// Используется как стабильный контракт вывода для web-слоя.
    /// </summary>
    internal static class Json
    {
        public static string Serialize(object value, bool indent = true)
        {
            var sb = new StringBuilder();
            Write(sb, value, indent, 0);
            return sb.ToString();
        }

        private static void Write(StringBuilder sb, object v, bool indent, int depth)
        {
            switch (v)
            {
                case null:
                    sb.Append("null");
                    break;
                case string s:
                    WriteString(sb, s);
                    break;
                case bool b:
                    sb.Append(b ? "true" : "false");
                    break;
                case IDictionary<string, object> d:
                    WriteObject(sb, d, indent, depth);
                    break;
                case IEnumerable<object> e:
                    WriteArray(sb, e, indent, depth);
                    break;
                case float f:
                    sb.Append(f.ToString(CultureInfo.InvariantCulture));
                    break;
                case double db:
                    sb.Append(db.ToString(CultureInfo.InvariantCulture));
                    break;
                default:
                    // integral types (int/uint/long/ulong/etc.)
                    sb.Append(System.Convert.ToString(v, CultureInfo.InvariantCulture));
                    break;
            }
        }

        private static void WriteObject(StringBuilder sb, IDictionary<string, object> d, bool indent, int depth)
        {
            if (d.Count == 0) { sb.Append("{}"); return; }
            sb.Append('{');
            var first = true;
            foreach (var kv in d)
            {
                if (!first) sb.Append(',');
                first = false;
                NewLine(sb, indent, depth + 1);
                WriteString(sb, kv.Key);
                sb.Append(indent ? ": " : ":");
                Write(sb, kv.Value, indent, depth + 1);
            }
            NewLine(sb, indent, depth);
            sb.Append('}');
        }

        private static void WriteArray(StringBuilder sb, IEnumerable<object> e, bool indent, int depth)
        {
            using (var enumerator = e.GetEnumerator())
            {
                if (!enumerator.MoveNext())
                {
                    sb.Append("[]");
                    return;
                }

                sb.Append('[');
                var first = true;
                do
                {
                    if (!first) sb.Append(',');
                    first = false;
                    NewLine(sb, indent, depth + 1);
                    Write(sb, enumerator.Current, indent, depth + 1);
                }
                while (enumerator.MoveNext());

                NewLine(sb, indent, depth);
                sb.Append(']');
            }
        }

        private static void NewLine(StringBuilder sb, bool indent, int depth)
        {
            if (!indent) return;
            sb.Append('\n');
            sb.Append(' ', depth * 2);
        }

        private static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (var c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                        {
                            sb.Append("\\u");
                            sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(c);
                        }
                        break;
                }
            }
            sb.Append('"');
        }
    }
}
