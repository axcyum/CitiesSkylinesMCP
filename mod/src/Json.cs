using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace CitiesSkylinesMCP
{
    /// <summary>Pre-serialized JSON fragment that is embedded verbatim.</summary>
    public sealed class JsonRaw
    {
        public readonly string Json;
        public JsonRaw(string json) { Json = json; }
        public override string ToString() => Json;
    }

    public sealed class JsonOptions
    {
        public int MaxDepth = 3;
        public int MaxItems = 100;
        public bool IncludeProperties = true;
        public bool IncludeNonPublic = false;

        public static JsonOptions Default => new JsonOptions();
    }

    /// <summary>Small dependency free JSON reader / writer that works on the game's .NET 3.5 profile.</summary>
    public static class Json
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // ------------------------------------------------------------------ parsing

        public static object Parse(string text)
        {
            if (text == null) throw new ArgumentNullException(nameof(text));
            var p = new Parser(text);
            p.SkipWs();
            object v = p.ParseValue();
            p.SkipWs();
            if (!p.End) throw new FormatException("Unexpected trailing characters in JSON at position " + p.Pos);
            return v;
        }

        sealed class Parser
        {
            readonly string s;
            int i;
            public Parser(string text) { s = text; }
            public bool End => i >= s.Length;
            public int Pos => i;

            public void SkipWs()
            {
                while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\r' || s[i] == '\n')) i++;
            }

            public object ParseValue()
            {
                if (End) throw new FormatException("Unexpected end of JSON");
                char c = s[i];
                switch (c)
                {
                    case '{': return ParseObject();
                    case '[': return ParseArray();
                    case '"': return ParseString();
                    case 't': Expect("true"); return true;
                    case 'f': Expect("false"); return false;
                    case 'n': Expect("null"); return null;
                    default:
                        if (c == '-' || (c >= '0' && c <= '9')) return ParseNumber();
                        throw new FormatException("Unexpected character '" + c + "' at position " + i);
                }
            }

            void Expect(string word)
            {
                if (string.CompareOrdinal(s, i, word, 0, word.Length) != 0) throw new FormatException("Invalid literal at position " + i);
                i += word.Length;
            }

            Dictionary<string, object> ParseObject()
            {
                var d = new Dictionary<string, object>();
                i++; // {
                SkipWs();
                if (i < s.Length && s[i] == '}') { i++; return d; }
                while (true)
                {
                    SkipWs();
                    if (End || s[i] != '"') throw new FormatException("Expected property name at position " + i);
                    string key = ParseString();
                    SkipWs();
                    if (End || s[i] != ':') throw new FormatException("Expected ':' at position " + i);
                    i++;
                    SkipWs();
                    d[key] = ParseValue();
                    SkipWs();
                    if (End) throw new FormatException("Unterminated object");
                    if (s[i] == ',') { i++; continue; }
                    if (s[i] == '}') { i++; return d; }
                    throw new FormatException("Expected ',' or '}' at position " + i);
                }
            }

            List<object> ParseArray()
            {
                var list = new List<object>();
                i++; // [
                SkipWs();
                if (i < s.Length && s[i] == ']') { i++; return list; }
                while (true)
                {
                    SkipWs();
                    list.Add(ParseValue());
                    SkipWs();
                    if (End) throw new FormatException("Unterminated array");
                    if (s[i] == ',') { i++; continue; }
                    if (s[i] == ']') { i++; return list; }
                    throw new FormatException("Expected ',' or ']' at position " + i);
                }
            }

            string ParseString()
            {
                i++; // opening quote
                var sb = new StringBuilder();
                while (true)
                {
                    if (End) throw new FormatException("Unterminated string");
                    char c = s[i++];
                    if (c == '"') break;
                    if (c != '\\') { sb.Append(c); continue; }
                    if (End) throw new FormatException("Unterminated escape");
                    char e = s[i++];
                    switch (e)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (i + 4 > s.Length) throw new FormatException("Bad unicode escape");
                            sb.Append((char)int.Parse(s.Substring(i, 4), NumberStyles.HexNumber, Inv));
                            i += 4;
                            break;
                        default: throw new FormatException("Bad escape \\" + e);
                    }
                }
                return sb.ToString();
            }

            object ParseNumber()
            {
                int start = i;
                if (s[i] == '-') i++;
                bool isFloat = false;
                while (i < s.Length)
                {
                    char c = s[i];
                    if (c >= '0' && c <= '9') { i++; continue; }
                    if (c == '.' || c == 'e' || c == 'E' || c == '+' || c == '-') { isFloat = true; i++; continue; }
                    break;
                }
                string num = s.Substring(start, i - start);
                if (!isFloat)
                {
                    long l;
                    if (long.TryParse(num, NumberStyles.AllowLeadingSign, Inv, out l)) return l;
                }
                return double.Parse(num, NumberStyles.Float, Inv);
            }
        }

        // ------------------------------------------------------------------ writing

        public static string Serialize(object value) => Serialize(value, JsonOptions.Default);

        public static string Serialize(object value, JsonOptions options)
        {
            var w = new Writer(options ?? JsonOptions.Default);
            w.Write(value, 0);
            return w.ToString();
        }

        public static string Quote(string s)
        {
            var sb = new StringBuilder(s.Length + 2);
            WriteString(sb, s);
            return sb.ToString();
        }

        static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (c < 0x20 || c == (char)0x2028 || c == (char)0x2029) sb.Append("\\u").Append(((int)c).ToString("x4", Inv));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        public static string FormatFloat(double d)
        {
            if (double.IsNaN(d) || double.IsInfinity(d)) return "null";
            return d.ToString("R", Inv);
        }

        public static string FormatFloat(float f)
        {
            if (float.IsNaN(f) || float.IsInfinity(f)) return "null";
            return f.ToString("R", Inv);
        }

        sealed class Writer
        {
            readonly StringBuilder sb = new StringBuilder(256);
            readonly JsonOptions o;
            readonly List<object> stack = new List<object>();

            public Writer(JsonOptions options) { o = options; }
            public override string ToString() => sb.ToString();

            public void Write(object v, int depth)
            {
                if (v == null) { sb.Append("null"); return; }
                if (v is JsonRaw raw) { sb.Append(raw.Json); return; }
                if (v is string str) { WriteString(sb, str); return; }
                if (v is bool b) { sb.Append(b ? "true" : "false"); return; }
                if (v is char ch) { WriteString(sb, ch.ToString()); return; }
                if (v is double d) { sb.Append(FormatFloat(d)); return; }
                if (v is float f) { sb.Append(FormatFloat(f)); return; }
                if (v is decimal m) { sb.Append(m.ToString(Inv)); return; }
                if (v is int || v is long || v is short || v is byte || v is sbyte || v is ushort || v is uint || v is ulong)
                {
                    sb.Append(Convert.ToString(v, Inv));
                    return;
                }
                if (v is IntPtr ip) { sb.Append(ip.ToInt64().ToString(Inv)); return; }
                if (v is Enum) { WriteString(sb, v.ToString()); return; }
                if (v is DateTime dt) { WriteString(sb, dt.ToString("yyyy-MM-dd'T'HH:mm:ss", Inv)); return; }
                if (v is TimeSpan ts) { WriteString(sb, ts.ToString()); return; }
                if (v is Guid g) { WriteString(sb, g.ToString()); return; }
                if (v is Type t) { WriteString(sb, t.FullName ?? t.Name); return; }
                if (v is Vector3 v3) { sb.Append("{\"x\":").Append(FormatFloat(v3.x)).Append(",\"y\":").Append(FormatFloat(v3.y)).Append(",\"z\":").Append(FormatFloat(v3.z)).Append('}'); return; }
                if (v is Vector2 v2) { sb.Append("{\"x\":").Append(FormatFloat(v2.x)).Append(",\"y\":").Append(FormatFloat(v2.y)).Append('}'); return; }
                if (v is Vector4 v4) { sb.Append("{\"x\":").Append(FormatFloat(v4.x)).Append(",\"y\":").Append(FormatFloat(v4.y)).Append(",\"z\":").Append(FormatFloat(v4.z)).Append(",\"w\":").Append(FormatFloat(v4.w)).Append('}'); return; }
                if (v is Quaternion q) { sb.Append("{\"x\":").Append(FormatFloat(q.x)).Append(",\"y\":").Append(FormatFloat(q.y)).Append(",\"z\":").Append(FormatFloat(q.z)).Append(",\"w\":").Append(FormatFloat(q.w)).Append(",\"euler\":"); Write(q.eulerAngles, depth + 1); sb.Append('}'); return; }
                if (v is Color c) { sb.Append("{\"r\":").Append(FormatFloat(c.r)).Append(",\"g\":").Append(FormatFloat(c.g)).Append(",\"b\":").Append(FormatFloat(c.b)).Append(",\"a\":").Append(FormatFloat(c.a)).Append('}'); return; }
                if (v is Color32 c32) { sb.Append("{\"r\":").Append(c32.r).Append(",\"g\":").Append(c32.g).Append(",\"b\":").Append(c32.b).Append(",\"a\":").Append(c32.a).Append('}'); return; }
                if (v is Rect r) { sb.Append("{\"x\":").Append(FormatFloat(r.x)).Append(",\"y\":").Append(FormatFloat(r.y)).Append(",\"width\":").Append(FormatFloat(r.width)).Append(",\"height\":").Append(FormatFloat(r.height)).Append('}'); return; }
                if (v is Bounds bo) { sb.Append("{\"center\":"); Write(bo.center, depth + 1); sb.Append(",\"size\":"); Write(bo.size, depth + 1); sb.Append('}'); return; }
                if (v is Matrix4x4 || v is Delegate || v is MemberInfo || v is Assembly || v is Module)
                {
                    WriteString(sb, v.ToString());
                    return;
                }
                if (v is Exception ex)
                {
                    sb.Append("{\"type\":"); WriteString(sb, ex.GetType().FullName); sb.Append(",\"message\":"); WriteString(sb, ex.Message); sb.Append('}');
                    return;
                }

                var type = v.GetType();
                bool isRef = !type.IsValueType;
                if (isRef)
                {
                    foreach (var s in stack)
                    {
                        if (ReferenceEquals(s, v)) { WriteString(sb, "<cycle " + type.Name + ">"); return; }
                    }
                }

                if (v is UnityEngine.Object uo && depth > 0)
                {
                    WriteUnityRef(uo);
                    return;
                }

                if (depth > o.MaxDepth)
                {
                    WriteString(sb, SafeToString(v));
                    return;
                }

                if (isRef) stack.Add(v);
                try
                {
                    if (v is IDictionary dict) { WriteDictionary(dict, depth); return; }
                    if (v is IEnumerable en) { WriteEnumerable(en, depth); return; }
                    WriteObject(v, type, depth);
                }
                finally
                {
                    if (isRef) stack.RemoveAt(stack.Count - 1);
                }
            }

            void WriteUnityRef(UnityEngine.Object uo)
            {
                sb.Append("{\"$type\":");
                WriteString(sb, uo.GetType().Name);
                string name = null;
                try { if (uo != null) name = uo.name; } catch { }
                sb.Append(",\"name\":");
                if (name == null) sb.Append("null"); else WriteString(sb, name);
                sb.Append('}');
            }

            void WriteDictionary(IDictionary dict, int depth)
            {
                sb.Append('{');
                int n = 0;
                foreach (DictionaryEntry e in dict)
                {
                    if (n >= o.MaxItems && depth > 0)
                    {
                        if (n > 0) sb.Append(',');
                        sb.Append("\"...\":"); WriteString(sb, (dict.Count - n) + " more entries");
                        break;
                    }
                    if (n++ > 0) sb.Append(',');
                    WriteString(sb, Convert.ToString(e.Key, Inv) ?? "null");
                    sb.Append(':');
                    Write(e.Value, depth + 1);
                }
                sb.Append('}');
            }

            void WriteEnumerable(IEnumerable en, int depth)
            {
                sb.Append('[');
                int n = 0;
                int total = -1;
                if (en is ICollection col) total = col.Count;
                foreach (var item in en)
                {
                    if (n >= o.MaxItems)
                    {
                        sb.Append(',');
                        WriteString(sb, total >= 0 ? "... " + (total - n) + " more items (" + total + " total)" : "... more items");
                        break;
                    }
                    if (n++ > 0) sb.Append(',');
                    Write(item, depth + 1);
                }
                sb.Append(']');
            }

            void WriteObject(object v, Type type, int depth)
            {
                sb.Append('{');
                int n = 0;
                bool anonymous = type.Name.StartsWith("<>", StringComparison.Ordinal);
                if ((depth == 0 && !anonymous) || v is UnityEngine.Object)
                {
                    sb.Append("\"$type\":");
                    WriteString(sb, type.FullName ?? type.Name);
                    n++;
                    if (v is UnityEngine.Object uo)
                    {
                        string name = null;
                        try { name = uo.name; } catch { }
                        if (name != null) { sb.Append(",\"$name\":"); WriteString(sb, name); }
                    }
                }
                var flags = BindingFlags.Instance | BindingFlags.Public;
                if (o.IncludeNonPublic) flags |= BindingFlags.NonPublic;
                foreach (var fi in type.GetFields(flags))
                {
                    if (fi.Name.IndexOf('<') >= 0) continue; // compiler generated
                    if (fi.IsDefined(typeof(NonSerializedAttribute), false) && fi.FieldType.IsSubclassOf(typeof(UnityEngine.Object)) && depth > 0) continue;
                    object fv;
                    try { fv = fi.GetValue(v); }
                    catch (Exception e) { fv = "<error: " + e.Message + ">"; }
                    if (n++ > 0) sb.Append(',');
                    WriteString(sb, fi.Name);
                    sb.Append(':');
                    Write(fv, depth + 1);
                }
                if (o.IncludeProperties)
                {
                    foreach (var pi in type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
                    {
                        if (!pi.CanRead || pi.GetIndexParameters().Length > 0) continue;
                        var decl = pi.DeclaringType;
                        if (decl != null && decl.Assembly == typeof(UnityEngine.Object).Assembly) continue; // skip Unity engine properties
                        if (pi.IsDefined(typeof(ObsoleteAttribute), true)) continue;
                        object pv;
                        try { pv = pi.GetValue(v, null); }
                        catch (Exception e) { pv = "<error: " + (e.InnerException ?? e).Message + ">"; }
                        if (n++ > 0) sb.Append(',');
                        WriteString(sb, pi.Name);
                        sb.Append(':');
                        Write(pv, depth + 1);
                    }
                }
                if (n == 0 && depth > 0)
                {
                    // Opaque object: give at least its textual representation.
                    sb.Append("\"$value\":");
                    WriteString(sb, SafeToString(v));
                }
                sb.Append('}');
            }

            static string SafeToString(object v)
            {
                try { return v.ToString(); } catch (Exception e) { return "<" + v.GetType().Name + ": " + e.Message + ">"; }
            }
        }
    }

    /// <summary>User facing error. The message is reported to the MCP client without a stack trace.</summary>
    public sealed class McpError : Exception
    {
        public McpError(string message) : base(message) { }
    }

    /// <summary>Typed accessor for JSON-RPC parameters.</summary>
    public sealed class Args
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        readonly Dictionary<string, object> d;

        public Args(Dictionary<string, object> dict) { d = dict ?? new Dictionary<string, object>(); }

        public Dictionary<string, object> Dict => d;
        public bool Has(string k) => d.ContainsKey(k) && d[k] != null;
        public object Raw(string k) => d.TryGetValue(k, out var v) ? v : null;

        public string Str(string k, string def = null)
        {
            var v = Raw(k);
            if (v == null) return def;
            return v is string s ? s : Convert.ToString(v, Inv);
        }

        public string ReqStr(string k)
        {
            var s = Str(k);
            if (string.IsNullOrEmpty(s)) throw new McpError("Missing required parameter '" + k + "'");
            return s;
        }

        public double Double(string k, double def = 0)
        {
            var v = Raw(k);
            if (v == null) return def;
            return ToDouble(v, k);
        }

        public double ReqDouble(string k)
        {
            if (!Has(k)) throw new McpError("Missing required parameter '" + k + "'");
            return ToDouble(Raw(k), k);
        }

        public float Float(string k, float def = 0) => (float)Double(k, def);
        public float ReqFloat(string k) => (float)ReqDouble(k);
        public int Int(string k, int def = 0) => (int)Math.Round(Double(k, def));
        public int ReqInt(string k) => (int)Math.Round(ReqDouble(k));
        public long Long(string k, long def = 0) => Has(k) ? (Raw(k) is long l ? l : (long)Math.Round(Double(k))) : def;

        public bool Bool(string k, bool def = false)
        {
            var v = Raw(k);
            if (v == null) return def;
            if (v is bool b) return b;
            if (v is string s) return s == "1" || s.Equals("true", StringComparison.OrdinalIgnoreCase) || s.Equals("yes", StringComparison.OrdinalIgnoreCase);
            return ToDouble(v, k) != 0;
        }

        public float? OptFloat(string k) => Has(k) ? (float?)Float(k) : null;
        public int? OptInt(string k) => Has(k) ? (int?)Int(k) : null;
        public bool? OptBool(string k) => Has(k) ? (bool?)Bool(k) : null;

        public List<object> List(string k)
        {
            var v = Raw(k);
            if (v == null) return null;
            if (v is List<object> l) return l;
            return new List<object> { v };
        }

        public Args Obj(string k)
        {
            var v = Raw(k);
            if (v == null) return null;
            if (v is Dictionary<string, object> dd) return new Args(dd);
            throw new McpError("Parameter '" + k + "' must be an object");
        }

        public static double ToDouble(object v, string name)
        {
            if (v is double d) return d;
            if (v is long l) return l;
            if (v is int i) return i;
            if (v is float f) return f;
            if (v is bool b) return b ? 1 : 0;
            if (v is string s && double.TryParse(s, NumberStyles.Float, Inv, out var r)) return r;
            throw new McpError("Parameter '" + name + "' must be a number");
        }

        /// <summary>Reads a 2D map position given as [x, z], {"x":..,"z":..} or [x, y, z] (when three numbers and treatAs3D).</summary>
        public static Vector3 ToXZ(object v, string name)
        {
            if (v is List<object> l)
            {
                if (l.Count < 2) throw new McpError("Parameter '" + name + "' must be [x, z]");
                return new Vector3((float)ToDouble(l[0], name), 0f, (float)ToDouble(l[1], name));
            }
            if (v is Dictionary<string, object> dd)
            {
                if (!dd.ContainsKey("x") || !dd.ContainsKey("z")) throw new McpError("Parameter '" + name + "' must have x and z");
                return new Vector3((float)ToDouble(dd["x"], name), dd.ContainsKey("y") && dd["y"] != null ? (float)ToDouble(dd["y"], name) : 0f, (float)ToDouble(dd["z"], name));
            }
            throw new McpError("Parameter '" + name + "' must be [x, z]");
        }

        public Vector3 XZ(string k)
        {
            if (!Has(k)) throw new McpError("Missing required parameter '" + k + "' ([x, z])");
            return ToXZ(Raw(k), k);
        }

        public static object ConvertTo(object value, Type target)
        {
            if (target == typeof(object)) return value;
            if (value == null)
            {
                if (target.IsValueType && Nullable.GetUnderlyingType(target) == null) throw new McpError("Cannot assign null to " + target.Name);
                return null;
            }
            var under = Nullable.GetUnderlyingType(target);
            if (under != null) target = under;
            if (target.IsInstanceOfType(value)) return value;
            if (target.IsEnum)
            {
                if (value is string es) return Util.ParseEnum(target, es);
                return Enum.ToObject(target, Convert.ChangeType(value, Enum.GetUnderlyingType(target), Inv));
            }
            if (target == typeof(string)) return value is string ? value : Json.Serialize(value);
            if (target == typeof(Vector3))
            {
                if (value is List<object> l && l.Count >= 3) return new Vector3((float)ToDouble(l[0], "x"), (float)ToDouble(l[1], "y"), (float)ToDouble(l[2], "z"));
                if (value is Dictionary<string, object> dd) return new Vector3(dd.ContainsKey("x") ? (float)ToDouble(dd["x"], "x") : 0f, dd.ContainsKey("y") ? (float)ToDouble(dd["y"], "y") : 0f, dd.ContainsKey("z") ? (float)ToDouble(dd["z"], "z") : 0f);
            }
            if (target == typeof(Vector2))
            {
                if (value is List<object> l && l.Count >= 2) return new Vector2((float)ToDouble(l[0], "x"), (float)ToDouble(l[1], "y"));
                if (value is Dictionary<string, object> dd) return new Vector2(dd.ContainsKey("x") ? (float)ToDouble(dd["x"], "x") : 0f, dd.ContainsKey("y") ? (float)ToDouble(dd["y"], "y") : 0f);
            }
            if (target == typeof(Color))
            {
                if (value is List<object> l && l.Count >= 3) return new Color((float)ToDouble(l[0], "r"), (float)ToDouble(l[1], "g"), (float)ToDouble(l[2], "b"), l.Count > 3 ? (float)ToDouble(l[3], "a") : 1f);
                if (value is Dictionary<string, object> dd) return new Color(dd.ContainsKey("r") ? (float)ToDouble(dd["r"], "r") : 0f, dd.ContainsKey("g") ? (float)ToDouble(dd["g"], "g") : 0f, dd.ContainsKey("b") ? (float)ToDouble(dd["b"], "b") : 0f, dd.ContainsKey("a") ? (float)ToDouble(dd["a"], "a") : 1f);
            }
            if (target == typeof(bool) && !(value is bool)) return ToDouble(value, "value") != 0;
            if (target.IsPrimitive || target == typeof(decimal))
            {
                if (value is string s2) return Convert.ChangeType(double.Parse(s2, NumberStyles.Float, Inv), target, Inv);
                if (value is bool bb) value = bb ? 1 : 0;
                if (target == typeof(float) || target == typeof(double) || target == typeof(decimal)) return Convert.ChangeType(value, target, Inv);
                return Convert.ChangeType(Math.Round(Convert.ToDouble(value, Inv)), target, Inv);
            }
            throw new McpError("Cannot convert " + value.GetType().Name + " to " + target.FullName);
        }
    }
}
