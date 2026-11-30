using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using ColossalFramework;

namespace CitiesSkylinesMCP
{
    /// <summary>
    /// Generic access to everything in the game: reflection based inspect / set / call,
    /// API search and execution of C# snippets compiled by the MCP bridge.
    /// </summary>
    public static class ReflectTools
    {
        const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.FlattenHierarchy;

        // ------------------------------------------------------------------ type lookup

        static readonly Dictionary<string, Type> typeCache = new Dictionary<string, Type>();

        static IEnumerable<Type> SafeTypes(Assembly asm)
        {
            try { return asm.GetTypes(); }
            catch (ReflectionTypeLoadException e) { return e.Types.Where(t => t != null); }
            catch { return new Type[0]; }
        }

        static int AssemblyRank(Assembly a)
        {
            string n = a.GetName().Name;
            switch (n)
            {
                case "Assembly-CSharp": return 0;
                case "ColossalManaged": return 1;
                case "ICities": return 2;
                case "UnityEngine": return 3;
                case "mscorlib": return 4;
                case "System": return 5;
                case "System.Core": return 6;
                default: return 10;
            }
        }

        public static Type FindType(string name)
        {
            lock (typeCache)
            {
                if (typeCache.TryGetValue(name, out var cached)) return cached;
            }
            Type found = null;
            var asms = AppDomain.CurrentDomain.GetAssemblies().OrderBy(AssemblyRank).ToList();
            foreach (var asm in asms)
            {
                var t = asm.GetType(name, false);
                if (t != null) { found = t; break; }
            }
            if (found == null)
            {
                string nested = name.Replace('+', '.');
                foreach (var asm in asms)
                {
                    foreach (var t in SafeTypes(asm))
                    {
                        if (t.Name == name || (t.FullName != null && t.FullName.Replace('+', '.') == nested)) { found = t; break; }
                    }
                    if (found != null) break;
                }
            }
            if (found != null) lock (typeCache) typeCache[name] = found;
            return found;
        }

        // ------------------------------------------------------------------ path evaluation

        sealed class Token
        {
            public string Name;      // member name (null for index)
            public bool Call;        // Name()
            public object Index;     // [..]
            public override string ToString() => Name != null ? Name + (Call ? "()" : "") : "[" + Index + "]";
        }

        static List<Token> Tokenize(string path)
        {
            var list = new List<Token>();
            int i = 0;
            while (i < path.Length)
            {
                char c = path[i];
                if (c == '.') { i++; continue; }
                if (c == '[')
                {
                    int end = path.IndexOf(']', i);
                    if (end < 0) throw new McpError("Unclosed '[' in path");
                    string inner = path.Substring(i + 1, end - i - 1).Trim();
                    object idx;
                    if (inner.Length >= 2 && (inner[0] == '"' || inner[0] == '\'')) idx = inner.Substring(1, inner.Length - 2);
                    else if (long.TryParse(inner, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) idx = l;
                    else idx = inner;
                    list.Add(new Token { Index = idx });
                    i = end + 1;
                    continue;
                }
                int start = i;
                while (i < path.Length && path[i] != '.' && path[i] != '[' && path[i] != '(') i++;
                var tok = new Token { Name = path.Substring(start, i - start).Trim() };
                if (i < path.Length && path[i] == '(')
                {
                    int close = path.IndexOf(')', i);
                    if (close != i + 1) throw new McpError("Only parameterless calls like Name() are allowed inside paths; use call_method for arguments");
                    tok.Call = true;
                    i = close + 1;
                }
                list.Add(tok);
            }
            return list;
        }

        /// <summary>Root of a path: either a static type or an object.</summary>
        sealed class Root
        {
            public Type StaticType;
            public object Value;
            public int Consumed;
        }

        static Root ResolveRoot(List<Token> tokens)
        {
            if (tokens.Count == 0) throw new McpError("Empty path");
            var first = tokens[0];
            if (first.Name == "$vars" || first.Name == "vars")
            {
                if (tokens.Count < 2) return new Root { Value = McpRuntime.Vars, Consumed = 1 };
                var key = tokens[1].Name ?? Convert.ToString(tokens[1].Index, CultureInfo.InvariantCulture);
                if (!McpRuntime.Vars.TryGetValue(key, out var v)) throw new McpError("No variable '" + key + "' in vars");
                return new Root { Value = v, Consumed = 2 };
            }
            // longest dotted prefix that names a type
            int maxNames = 0;
            while (maxNames < tokens.Count && tokens[maxNames].Name != null && !tokens[maxNames].Call) maxNames++;
            for (int k = maxNames; k >= 1; k--)
            {
                string name = string.Join(".", tokens.Take(k).Select(t => t.Name).ToArray());
                var t = FindType(name);
                if (t != null) return new Root { StaticType = t, Consumed = k };
            }
            throw new McpError("Could not resolve a type at the start of the path '" + string.Join(".", tokens.Select(t => t.ToString()).ToArray()) + "'. Use search_api to find type names.");
        }

        static object GetMember(object target, Type staticType, Token tok, out Type resultStatic)
        {
            resultStatic = null;
            if (tok.Index != null)
            {
                if (target == null) throw new McpError("Cannot index null");
                if (target is Array arr)
                {
                    long idx = Convert.ToInt64(tok.Index, CultureInfo.InvariantCulture);
                    if (idx < 0 || idx >= arr.Length) throw new McpError("Index " + idx + " out of range (length " + arr.Length + ")");
                    return arr.GetValue(idx);
                }
                if (target is IDictionary dict)
                {
                    object key = ConvertKey(dict, tok.Index);
                    if (!dict.Contains(key)) throw new McpError("Key '" + tok.Index + "' not found");
                    return dict[key];
                }
                if (target is IList list) return list[Convert.ToInt32(tok.Index, CultureInfo.InvariantCulture)];
                var indexer = target.GetType().GetProperty("Item");
                if (indexer != null) return indexer.GetValue(target, new[] { Args.ConvertTo(tok.Index, indexer.GetIndexParameters()[0].ParameterType) });
                throw new McpError(target.GetType().Name + " is not indexable");
            }
            var type = staticType ?? target?.GetType();
            if (type == null) throw new McpError("Cannot read '" + tok.Name + "' of null");
            var flags = (staticType != null ? BindingFlags.Static : BindingFlags.Instance) | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy;
            if (tok.Call)
            {
                var m = FindMethods(type, tok.Name, flags).FirstOrDefault(mi => mi.GetParameters().Length == 0);
                if (m == null) throw new McpError("No parameterless method " + type.Name + "." + tok.Name + "()");
                return Unwrap(() => m.Invoke(staticType != null ? null : target, null));
            }
            var f = FindField(type, tok.Name, flags);
            if (f != null) return f.GetValue(staticType != null ? null : target);
            var p = FindProperty(type, tok.Name, flags);
            if (p != null) return Unwrap(() => p.GetValue(staticType != null ? null : target, null));
            // nested type
            if (staticType != null)
            {
                var nested = staticType.GetNestedType(tok.Name, BindingFlags.Public | BindingFlags.NonPublic);
                if (nested != null) { resultStatic = nested; return null; }
            }
            throw new McpError("'" + type.FullName + "' has no " + (staticType != null ? "static" : "instance") + " field/property '" + tok.Name + "'");
        }

        static void SetMember(object target, Type staticType, Token tok, object value, bool convert)
        {
            if (tok.Index != null)
            {
                if (target is Array arr)
                {
                    long idx = Convert.ToInt64(tok.Index, CultureInfo.InvariantCulture);
                    arr.SetValue(convert ? Args.ConvertTo(value, arr.GetType().GetElementType()) : value, idx);
                    return;
                }
                if (target is IDictionary dict)
                {
                    var key = ConvertKey(dict, tok.Index);
                    var vt = dict.GetType().IsGenericType ? dict.GetType().GetGenericArguments()[1] : typeof(object);
                    dict[key] = convert ? Args.ConvertTo(value, vt) : value;
                    return;
                }
                if (target is IList list)
                {
                    var et = list.GetType().IsGenericType ? list.GetType().GetGenericArguments()[0] : typeof(object);
                    list[Convert.ToInt32(tok.Index, CultureInfo.InvariantCulture)] = convert ? Args.ConvertTo(value, et) : value;
                    return;
                }
                throw new McpError("Cannot assign by index on " + (target?.GetType().Name ?? "null"));
            }
            var type = staticType ?? target?.GetType();
            if (type == null) throw new McpError("Cannot set '" + tok.Name + "' on null");
            var flags = (staticType != null ? BindingFlags.Static : BindingFlags.Instance) | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy;
            var f = FindField(type, tok.Name, flags);
            if (f != null)
            {
                if (f.IsLiteral) throw new McpError(tok.Name + " is a constant");
                f.SetValue(staticType != null ? null : target, convert ? Args.ConvertTo(value, f.FieldType) : value);
                return;
            }
            var p = FindProperty(type, tok.Name, flags);
            if (p != null)
            {
                if (!p.CanWrite) throw new McpError(type.Name + "." + tok.Name + " is read-only");
                var v = convert ? Args.ConvertTo(value, p.PropertyType) : value;
                Unwrap(() => { p.SetValue(staticType != null ? null : target, v, null); return null; });
                return;
            }
            throw new McpError("'" + type.FullName + "' has no field/property '" + tok.Name + "'");
        }

        static object ConvertKey(IDictionary dict, object key)
        {
            var dt = dict.GetType();
            if (dt.IsGenericType) return Args.ConvertTo(key, dt.GetGenericArguments()[0]);
            return key;
        }

        static FieldInfo FindField(Type t, string name, BindingFlags flags)
        {
            for (var cur = t; cur != null; cur = cur.BaseType)
            {
                var f = cur.GetField(name, flags | BindingFlags.DeclaredOnly);
                if (f != null) return f;
            }
            return null;
        }

        static PropertyInfo FindProperty(Type t, string name, BindingFlags flags)
        {
            for (var cur = t; cur != null; cur = cur.BaseType)
            {
                foreach (var p in cur.GetProperties(flags | BindingFlags.DeclaredOnly))
                    if (p.Name == name && p.GetIndexParameters().Length == 0) return p;
            }
            return null;
        }

        static IEnumerable<MethodInfo> FindMethods(Type t, string name, BindingFlags flags)
        {
            var seen = new HashSet<string>();
            for (var cur = t; cur != null; cur = cur.BaseType)
            {
                foreach (var m in cur.GetMethods(flags | BindingFlags.DeclaredOnly))
                {
                    if (m.Name != name) continue;
                    if (seen.Add(m.ToString())) yield return m;
                }
            }
        }

        static object Unwrap(Func<object> f)
        {
            try { return f(); }
            catch (TargetInvocationException e) { throw e.InnerException ?? e; }
        }

        sealed class Evaluated
        {
            public List<object> Values = new List<object>();
            public List<Type> Statics = new List<Type>();
            public List<Token> Tokens;
            public object Final => Values[Values.Count - 1];
            public Type FinalStatic => Statics[Statics.Count - 1];
        }

        static Evaluated Evaluate(string path, int dropLast)
        {
            var tokens = Tokenize(path);
            var root = ResolveRoot(tokens);
            var ev = new Evaluated { Tokens = tokens.Skip(root.Consumed).ToList() };
            ev.Values.Add(root.Value);
            ev.Statics.Add(root.StaticType);
            for (int i = 0; i < ev.Tokens.Count - dropLast; i++)
            {
                var v = GetMember(ev.Values[i], ev.Statics[i], ev.Tokens[i], out var nestedStatic);
                ev.Values.Add(v);
                ev.Statics.Add(nestedStatic);
            }
            return ev;
        }

        static JsonOptions Opts(Args a, int defDepth)
        {
            var o = JsonOptions.Default;
            o.MaxDepth = Math.Max(0, a.Int("depth", defDepth));
            o.MaxItems = Math.Max(1, a.Int("max_items", 50));
            o.IncludeProperties = a.Bool("properties", true);
            o.IncludeNonPublic = a.Bool("private", false);
            return o;
        }

        static T OnThread<T>(Args a, Func<T> f, string def = "main")
        {
            string thread = (a.Str("thread", def) ?? def).ToLowerInvariant();
            int timeout = a.Int("timeout_ms", 30000);
            if (thread == "simulation" || thread == "sim") return Threads.Sim(f, timeout);
            if (thread == "any" || thread == "http") return f();
            return Threads.Main(f, timeout);
        }

        // ------------------------------------------------------------------ RPCs

        [Rpc("inspect")]
        static object Inspect(Args a)
        {
            string path = a.ReqStr("path");
            bool members = a.Bool("members", false);
            var opts = Opts(a, 1);
            string filter = a.Str("member_filter");
            return OnThread(a, () =>
            {
                var ev = Evaluate(path, 0);
                var value = ev.Final;
                var st = ev.FinalStatic;
                var r = new Dictionary<string, object> { ["path"] = path };
                Type type = st ?? value?.GetType();
                r["type"] = type != null ? type.FullName : "null";
                if (st == null) r["value"] = new JsonRaw(Json.Serialize(value, opts));
                if (members || st != null) r["members"] = ListMembers(type, st != null, filter);
                return (object)r;
            });
        }

        static object ListMembers(Type type, bool staticOnly, string filter)
        {
            if (type == null) return null;
            var flags = BindingFlags.Public | BindingFlags.NonPublic | (staticOnly ? BindingFlags.Static | BindingFlags.FlattenHierarchy : BindingFlags.Instance);
            Regex rx = string.IsNullOrEmpty(filter) ? null : new Regex(filter, RegexOptions.IgnoreCase);
            bool Ok(string n) => n.IndexOf('<') < 0 && (rx == null || rx.IsMatch(n));
            var fields = type.GetFields(flags).Where(f => Ok(f.Name) && f.Name.IndexOf('<') < 0)
                .Select(f => (f.IsPublic ? "" : "private ") + (f.IsLiteral ? "const " : "") + TypeName(f.FieldType) + " " + f.Name).Take(300).Cast<object>().ToList();
            var props = type.GetProperties(flags).Where(p => Ok(p.Name))
                .Select(p => TypeName(p.PropertyType) + " " + p.Name + (p.GetIndexParameters().Length > 0 ? "[" + string.Join(", ", p.GetIndexParameters().Select(x => TypeName(x.ParameterType)).ToArray()) + "]" : "") + " {" + (p.CanRead ? " get;" : "") + (p.CanWrite ? " set;" : "") + " }").Take(300).Cast<object>().ToList();
            var methods = type.GetMethods(flags).Where(m => !m.IsSpecialName && Ok(m.Name) && m.DeclaringType != typeof(object))
                .Select(m => Signature(m)).Distinct().Take(300).Cast<object>().ToList();
            var r = new Dictionary<string, object> { ["fields"] = fields, ["properties"] = props, ["methods"] = methods };
            if (type.IsEnum) r["enum_values"] = Enum.GetNames(type).Cast<object>().ToList();
            if (type.BaseType != null) r["base_type"] = type.BaseType.FullName;
            return r;
        }

        static string TypeName(Type t)
        {
            if (t.IsGenericType)
            {
                string n = t.Name;
                int tick = n.IndexOf('`');
                if (tick > 0) n = n.Substring(0, tick);
                return n + "<" + string.Join(", ", t.GetGenericArguments().Select(TypeName).ToArray()) + ">";
            }
            if (t.IsByRef) return "ref " + TypeName(t.GetElementType());
            if (t.IsArray) return TypeName(t.GetElementType()) + "[]";
            return t.IsNested ? t.DeclaringType.Name + "." + t.Name : t.Name;
        }

        static string Signature(MethodInfo m)
        {
            var ps = m.GetParameters().Select(p => (p.IsOut ? "out " : "") + TypeName(p.ParameterType).Replace("ref ", p.IsOut ? "" : "ref ") + " " + p.Name).ToArray();
            return (m.IsStatic ? "static " : "") + TypeName(m.ReturnType) + " " + m.Name + "(" + string.Join(", ", ps) + ")";
        }

        [Rpc("set_value")]
        static object SetValue(Args a)
        {
            string path = a.ReqStr("path");
            if (!a.Dict.ContainsKey("value")) throw new McpError("Missing 'value'");
            object value = a.Raw("value");
            string def = Util.LevelLoaded ? "simulation" : "main";
            return OnThread(a, () =>
            {
                var ev = Evaluate(path, 1);
                if (ev.Tokens.Count == 0) throw new McpError("Path must end with a member or index to assign");
                int n = ev.Tokens.Count;
                object parent = ev.Values[n - 1];
                Type parentStatic = ev.Statics[n - 1];
                object before = null;
                try { before = GetMember(parent, parentStatic, ev.Tokens[n - 1], out _); } catch { }
                SetMember(parent, parentStatic, ev.Tokens[n - 1], value, true);
                // write boxed structs back up the chain (e.g. m_buffer[12].m_flags)
                for (int i = n - 2; i >= 0; i--)
                {
                    var child = ev.Values[i + 1];
                    if (child == null || !child.GetType().IsValueType || ev.Statics[i + 1] != null) break;
                    SetMember(ev.Values[i], ev.Statics[i], ev.Tokens[i], child, false);
                }
                object after = null;
                try
                {
                    var ev2 = Evaluate(path, 0);
                    after = ev2.Final;
                }
                catch { }
                var o = JsonOptions.Default;
                o.MaxDepth = 1;
                return (object)new Dictionary<string, object> { ["path"] = path, ["before"] = new JsonRaw(Json.Serialize(before, o)), ["after"] = new JsonRaw(Json.Serialize(after, o)) };
            }, def);
        }

        [Rpc("call_method")]
        static object CallMethod(Args a)
        {
            string path = a.ReqStr("path");
            string method = a.ReqStr("method");
            var args = a.List("args") ?? new List<object>();
            var opts = Opts(a, 2);
            string def = Util.LevelLoaded ? "simulation" : "main";
            return OnThread(a, () =>
            {
                var ev = Evaluate(path, 0);
                object target = ev.Final;
                Type st = ev.FinalStatic;
                Type type = st ?? target?.GetType();
                if (type == null) throw new McpError("Target is null");
                var flags = (st != null ? BindingFlags.Static : BindingFlags.Instance | BindingFlags.Static) | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy;
                var candidates = FindMethods(type, method, flags).Where(m => m.GetParameters().Length == args.Count && !m.ContainsGenericParameters).ToList();
                if (candidates.Count == 0)
                {
                    var sigs = FindMethods(type, method, flags).Select(Signature).ToArray();
                    throw new McpError("No overload of " + type.Name + "." + method + " takes " + args.Count + " arguments." + (sigs.Length > 0 ? " Available: " + string.Join(" | ", sigs) : ""));
                }
                Exception lastConv = null;
                foreach (var m in candidates)
                {
                    var ps = m.GetParameters();
                    var conv = new object[ps.Length];
                    try
                    {
                        for (int i = 0; i < ps.Length; i++)
                        {
                            var pt = ps[i].ParameterType.IsByRef ? ps[i].ParameterType.GetElementType() : ps[i].ParameterType;
                            conv[i] = ps[i].IsOut && args[i] == null ? (pt.IsValueType ? Activator.CreateInstance(pt) : null) : Args.ConvertTo(args[i], pt);
                        }
                    }
                    catch (Exception e) { lastConv = e; continue; }
                    var res = Unwrap(() => m.Invoke(m.IsStatic ? null : target, conv));
                    var r = new Dictionary<string, object> { ["method"] = Signature(m), ["result"] = new JsonRaw(Json.Serialize(res, opts)) };
                    if (ps.Any(p => p.ParameterType.IsByRef))
                    {
                        var outs = new Dictionary<string, object>();
                        for (int i = 0; i < ps.Length; i++) if (ps[i].ParameterType.IsByRef) outs[ps[i].Name] = new JsonRaw(Json.Serialize(conv[i], opts));
                        r["out"] = outs;
                    }
                    if (res is IEnumerator en && a.Bool("drain_enumerator", true))
                    {
                        Threads.Drain(en);
                        r["enumerator_drained"] = true;
                    }
                    return (object)r;
                }
                throw new McpError("Could not convert arguments: " + lastConv?.Message);
            }, def);
        }

        [Rpc("search_api")]
        static object SearchApi(Args a)
        {
            string query = a.ReqStr("query");
            string typeName = a.Str("type");
            int limit = a.Int("limit", 60);
            var rx = new Regex(query, RegexOptions.IgnoreCase);
            var results = new List<object>();
            if (!string.IsNullOrEmpty(typeName))
            {
                var t = FindType(typeName) ?? throw new McpError("Type '" + typeName + "' not found");
                const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
                foreach (var f in t.GetFields(all)) if (rx.IsMatch(f.Name) && f.Name.IndexOf('<') < 0) results.Add((f.IsStatic ? "static " : "") + "field " + TypeName(f.FieldType) + " " + f.Name);
                foreach (var p in t.GetProperties(all)) if (rx.IsMatch(p.Name)) results.Add("property " + TypeName(p.PropertyType) + " " + p.Name);
                foreach (var m in t.GetMethods(all)) if (!m.IsSpecialName && rx.IsMatch(m.Name)) results.Add("method " + Signature(m));
                foreach (var n in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)) if (rx.IsMatch(n.Name)) results.Add("nested type " + n.FullName);
                return new Dictionary<string, object> { ["type"] = t.FullName, ["base_type"] = t.BaseType?.FullName, ["matches"] = results.Take(limit * 5).ToList() };
            }
            var names = new[] { "Assembly-CSharp", "ColossalManaged", "ICities", "UnityEngine" };
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies().Where(x => names.Contains(x.GetName().Name)).OrderBy(AssemblyRank))
            {
                foreach (var t in SafeTypes(asm))
                {
                    if (t.FullName == null || t.FullName.IndexOf('<') >= 0) continue;
                    if (rx.IsMatch(t.FullName))
                    {
                        results.Add(asm.GetName().Name + ": " + (t.IsEnum ? "enum " : t.IsValueType ? "struct " : t.IsInterface ? "interface " : "class ") + t.FullName.Replace('+', '.'));
                        if (results.Count >= limit) break;
                    }
                }
                if (results.Count >= limit) break;
            }
            return new Dictionary<string, object> { ["matches"] = results, ["hint"] = "Pass type=<name> to search members of one type, or use inspect with members=true." };
        }

        // ------------------------------------------------------------------ C# snippets

        static int snippetCount;

        [Rpc("exec_assembly")]
        static object ExecAssembly(Args a)
        {
            var bytes = Convert.FromBase64String(a.ReqStr("assembly"));
            string typeName = a.ReqStr("type");
            string methodName = a.Str("method", "__Run");
            string thread = (a.Str("thread", Util.LevelLoaded ? "simulation" : "main") ?? "main").ToLowerInvariant();
            int timeout = a.Int("timeout_ms", 30000);
            var opts = JsonOptions.Default;
            opts.MaxDepth = a.Int("depth", 3);
            opts.MaxItems = a.Int("max_items", 100);

            var asm = Assembly.Load(bytes);
            snippetCount++;
            var type = asm.GetType(typeName, true);
            var method = type.GetMethod(methodName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (method == null) throw new McpError("Entry method " + methodName + " not found");

            var output = new List<string>();
            Action<object> log = o =>
            {
                string s = o == null ? "null" : o is string str ? str : SafeJson(o);
                lock (output) { if (output.Count < 2000) output.Add(s); }
            };
            var sw = Stopwatch.StartNew();
            Func<object> run = () =>
            {
                try { return method.Invoke(null, new object[] { log, McpRuntime.Vars }); }
                catch (TargetInvocationException e) { throw e.InnerException ?? e; }
            };
            object result;
            if (thread == "simulation" || thread == "sim")
            {
                if (!Singleton<SimulationManager>.exists) throw new McpError("Simulation thread not available");
                result = Threads.Sim(run, timeout);
            }
            else if (thread == "any" || thread == "background") result = run();
            else result = Threads.Main(run, timeout);
            long ms = sw.ElapsedMilliseconds;
            string json = Threads.Main(() => Json.Serialize(result, opts));
            List<string> outCopy;
            lock (output) outCopy = new List<string>(output);
            return new Dictionary<string, object>
            {
                ["result"] = new JsonRaw(json),
                ["result_type"] = result == null ? null : (result.GetType().Name.StartsWith("<>", StringComparison.Ordinal) ? "anonymous" : TypeName(result.GetType())),
                ["output"] = outCopy,
                ["thread"] = thread,
                ["elapsed_ms"] = ms,
            };
        }

        static string SafeJson(object o)
        {
            try
            {
                var opts = JsonOptions.Default;
                opts.MaxDepth = 2;
                return Threads.IsMainThread ? Json.Serialize(o, opts) : o.ToString();
            }
            catch { return o.ToString(); }
        }
    }
}
