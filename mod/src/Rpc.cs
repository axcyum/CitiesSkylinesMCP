using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Text;

namespace CitiesSkylinesMCP
{
    /// <summary>Marks a static method "object Name(Args args)" as an RPC endpoint.</summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class RpcAttribute : Attribute
    {
        public readonly string Name;
        public RpcAttribute(string name) { Name = name; }
    }

    public static class Rpc
    {
        static Dictionary<string, MethodInfo> methods;

        public static IEnumerable<string> MethodNames => methods.Keys;

        public static void Init()
        {
            var found = new Dictionary<string, MethodInfo>();
            foreach (var type in typeof(Rpc).Assembly.GetTypes())
            {
                foreach (var m in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    var attrs = m.GetCustomAttributes(typeof(RpcAttribute), false);
                    if (attrs.Length == 0) continue;
                    var ps = m.GetParameters();
                    if (ps.Length != 1 || ps[0].ParameterType != typeof(Args) || m.ReturnType != typeof(object))
                    {
                        McpRuntime.Log("Ignoring RPC method with bad signature: " + type.Name + "." + m.Name);
                        continue;
                    }
                    found[((RpcAttribute)attrs[0]).Name] = m;
                }
            }
            methods = found;
        }

        /// <summary>Handles a raw JSON request {"method": "...", "params": {...}} and returns the JSON response.</summary>
        public static string HandleRequest(string json)
        {
            string name = null;
            var sw = Stopwatch.StartNew();
            try
            {
                var req = Json.Parse(json) as Dictionary<string, object>;
                if (req == null) throw new McpError("Request must be a JSON object");
                object m;
                req.TryGetValue("method", out m);
                name = m as string;
                if (string.IsNullOrEmpty(name)) throw new McpError("Missing 'method'");
                object p;
                req.TryGetValue("params", out p);
                var args = new Args(p as Dictionary<string, object>);
                MethodInfo mi;
                if (methods == null || !methods.TryGetValue(name, out mi)) throw new McpError("Unknown method '" + name + "'");

                object result;
                try
                {
                    result = mi.Invoke(null, new object[] { args });
                }
                catch (TargetInvocationException tie)
                {
                    throw tie.InnerException ?? tie;
                }
                var opts = JsonOptions.Default;
                opts.MaxDepth = 6;
                opts.MaxItems = 5000;
                string payload = Json.Serialize(result, opts);
                McpRuntime.Log("rpc " + name + " ok (" + sw.ElapsedMilliseconds + " ms, " + payload.Length + " bytes)");
                return "{\"ok\":true,\"result\":" + payload + "}";
            }
            catch (Exception e)
            {
                McpRuntime.Log("rpc " + (name ?? "?") + " failed (" + sw.ElapsedMilliseconds + " ms): " + e.Message);
                return "{\"ok\":false,\"error\":" + FormatError(e) + "}";
            }
        }

        public static string FormatError(Exception e)
        {
            var sb = new StringBuilder();
            sb.Append("{\"message\":").Append(Json.Quote(e.Message ?? e.GetType().Name));
            if (!(e is McpError))
            {
                var root = e;
                while ((root is TargetThreadException || root is TargetInvocationException) && root.InnerException != null) root = root.InnerException;
                sb.Append(",\"type\":").Append(Json.Quote(root.GetType().FullName));
                sb.Append(",\"detail\":").Append(Json.Quote(Truncate(root.ToString(), 4000)));
            }
            sb.Append('}');
            return sb.ToString();
        }

        static string Truncate(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + "...";
    }
}
