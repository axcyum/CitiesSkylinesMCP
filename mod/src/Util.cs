using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using ColossalFramework;
using UnityEngine;

namespace CitiesSkylinesMCP
{
    public static class Util
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // ------------------------------------------------------------------ state guards

        public static bool LevelLoaded =>
            McpRuntime.LevelLoaded && Singleton<LoadingManager>.exists && Singleton<LoadingManager>.instance.m_loadingComplete;

        public static void RequireLevel()
        {
            if (Singleton<LoadingManager>.exists && Singleton<LoadingManager>.instance.m_currentlyLoading)
                throw new McpError("The game is currently loading. Poll get_status until level_loaded is true.");
            if (!LevelLoaded)
                throw new McpError("No city is loaded (currently at: " + McpRuntime.ModeName + "). Use the 'game' tool (action load / new_game) first.");
        }

        public static void RequireGame()
        {
            RequireLevel();
            if (McpRuntime.ModeName != "Game")
                throw new McpError("This needs a running city, but the current mode is " + McpRuntime.ModeName);
        }

        // ------------------------------------------------------------------ enums

        static string Norm(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                if (c == '_' || c == '-' || c == ' ' || c == '.') continue;
                sb.Append(char.ToLowerInvariant(c));
            }
            return sb.ToString();
        }

        /// <summary>Case / underscore insensitive enum parsing. Flags can be combined with '|' or ','.</summary>
        public static object ParseEnum(Type enumType, string text)
        {
            if (text == null) throw new McpError("Missing value for " + enumType.Name);
            var parts = text.Split('|', ',');
            long acc = 0;
            bool any = false;
            foreach (var raw in parts)
            {
                var p = raw.Trim();
                if (p.Length == 0) continue;
                long num;
                if (long.TryParse(p, NumberStyles.Integer, Inv, out num)) { acc |= num; any = true; continue; }
                string n = Norm(p);
                bool found = false;
                foreach (var name in Enum.GetNames(enumType))
                {
                    if (Norm(name) == n)
                    {
                        acc |= Convert.ToInt64(Enum.Parse(enumType, name), Inv);
                        found = true;
                        break;
                    }
                }
                if (!found)
                {
                    var names = Enum.GetNames(enumType);
                    throw new McpError("Unknown " + enumType.Name + " '" + p + "'. Valid values: " + string.Join(", ", names.Length > 120 ? names.Take(120).ToArray() : names) + (names.Length > 120 ? ", ..." : ""));
                }
                any = true;
            }
            if (!any) throw new McpError("Empty value for " + enumType.Name);
            return Enum.ToObject(enumType, acc);
        }

        public static T ParseEnum<T>(string text) => (T)ParseEnum(typeof(T), text);

        public static string[] EnumNames<T>() => Enum.GetNames(typeof(T));

        // ------------------------------------------------------------------ prefabs

        public static string PrefabName(PrefabInfo p)
        {
            if ((object)p == null) return null;
            if (!string.IsNullOrEmpty(p.m_cachedName)) return p.m_cachedName;
            if (Threads.IsMainThread) { try { return p.name; } catch { } }
            return "?";
        }

        public static IEnumerable<T> LoadedPrefabs<T>() where T : PrefabInfo
        {
            int n = PrefabCollection<T>.LoadedCount();
            for (uint i = 0; i < n; i++)
            {
                var p = PrefabCollection<T>.GetLoaded(i);
                if ((object)p != null) yield return p;
            }
        }

        /// <summary>Finds a loaded prefab by exact name, case-insensitive name, localized title or unique substring.</summary>
        public static T FindPrefab<T>(string name) where T : PrefabInfo
        {
            if (string.IsNullOrEmpty(name)) throw new McpError("Missing prefab name");
            var all = LoadedPrefabs<T>().ToList();
            foreach (var p in all) if (PrefabName(p) == name) return p;
            foreach (var p in all) if (string.Equals(PrefabName(p), name, StringComparison.OrdinalIgnoreCase)) return p;
            if (Threads.IsMainThread)
            {
                foreach (var p in all)
                {
                    string title = null;
                    try { title = p.GetUncheckedLocalizedTitle(); } catch { }
                    if (title != null && string.Equals(title, name, StringComparison.OrdinalIgnoreCase)) return p;
                }
            }
            var matches = all.Where(p => (PrefabName(p) ?? "").IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (matches.Count == 1) return matches[0];
            string kind = typeof(T).Name;
            if (matches.Count > 1)
                throw new McpError("Ambiguous " + kind + " name '" + name + "'. Candidates: " + string.Join(", ", matches.Take(15).Select(p => PrefabName(p)).ToArray()) + (matches.Count > 15 ? ", ... (" + matches.Count + " total)" : "") + ". Use list_prefabs to get exact names.");
            throw new McpError("No loaded " + kind + " named '" + name + "'. Use list_prefabs to find names.");
        }

        // ------------------------------------------------------------------ geometry & numbers

        public static double R(double v, int digits = 2) => Math.Round(v, digits);
        public static double R(float v, int digits = 2) => Math.Round((double)v, digits);

        public static List<object> XZ(Vector3 v) => new List<object> { R(v.x, 1), R(v.z, 1) };
        public static List<object> XYZ(Vector3 v) => new List<object> { R(v.x, 1), R(v.y, 1), R(v.z, 1) };

        public static float TerrainHeight(float x, float z)
        {
            return Singleton<TerrainManager>.instance.SampleRawHeightSmooth(new Vector3(x, 0f, z));
        }

        public static Vector3 OnGround(Vector3 p)
        {
            p.y = TerrainHeight(p.x, p.z);
            return p;
        }

        public static float DegToRad(float d) => d * Mathf.Deg2Rad;
        public static float RadToDeg(float r)
        {
            float d = r * Mathf.Rad2Deg;
            d %= 360f;
            if (d < 0) d += 360f;
            return d;
        }

        public static string InstanceName(InstanceID id)
        {
            try
            {
                return Singleton<InstanceManager>.instance.GetName(id);
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>A 2D area on the map (x/z plane) given as circle, axis aligned rectangle or polygon.</summary>
    public sealed class Shape
    {
        public enum Kind { Circle, Rect, Polygon }
        public Kind Type;
        public Vector2 Center;
        public float Radius;
        public Vector2 Min, Max;
        public Vector2[] Poly;

        /// <summary>
        /// Accepts {"center":[x,z],"radius":r} or {"x":..,"z":..,"radius":r} (circle),
        /// {"min":[x,z],"max":[x,z]} or {"x1","z1","x2","z2"} (rectangle) or {"polygon":[[x,z],...]}.
        /// </summary>
        public static Shape From(Args a, string what = "area")
        {
            if (a == null) throw new McpError("Missing '" + what + "' (circle {center:[x,z],radius}, rect {min:[x,z],max:[x,z]} or {polygon:[[x,z],...]})");
            var s = new Shape();
            if (a.Has("polygon"))
            {
                var pts = a.List("polygon");
                if (pts.Count < 3) throw new McpError("polygon needs at least 3 points");
                s.Type = Kind.Polygon;
                s.Poly = pts.Select(p => { var v = Args.ToXZ(p, "polygon"); return new Vector2(v.x, v.z); }).ToArray();
                s.Min = new Vector2(s.Poly.Min(p => p.x), s.Poly.Min(p => p.y));
                s.Max = new Vector2(s.Poly.Max(p => p.x), s.Poly.Max(p => p.y));
                return s;
            }
            if (a.Has("radius"))
            {
                Vector3 c = a.Has("center") ? a.XZ("center") : new Vector3(a.ReqFloat("x"), 0f, a.ReqFloat("z"));
                s.Type = Kind.Circle;
                s.Center = new Vector2(c.x, c.z);
                s.Radius = a.ReqFloat("radius");
                s.Min = s.Center - new Vector2(s.Radius, s.Radius);
                s.Max = s.Center + new Vector2(s.Radius, s.Radius);
                return s;
            }
            if (a.Has("min") && a.Has("max"))
            {
                var mn = a.XZ("min");
                var mx = a.XZ("max");
                s.Type = Kind.Rect;
                s.Min = new Vector2(Mathf.Min(mn.x, mx.x), Mathf.Min(mn.z, mx.z));
                s.Max = new Vector2(Mathf.Max(mn.x, mx.x), Mathf.Max(mn.z, mx.z));
                return s;
            }
            if (a.Has("x1") && a.Has("z1") && a.Has("x2") && a.Has("z2"))
            {
                s.Type = Kind.Rect;
                float x1 = a.Float("x1"), z1 = a.Float("z1"), x2 = a.Float("x2"), z2 = a.Float("z2");
                s.Min = new Vector2(Mathf.Min(x1, x2), Mathf.Min(z1, z2));
                s.Max = new Vector2(Mathf.Max(x1, x2), Mathf.Max(z1, z2));
                return s;
            }
            throw new McpError("Invalid '" + what + "': use {center:[x,z],radius:r}, {min:[x,z],max:[x,z]} or {polygon:[[x,z],...]}");
        }

        public bool Contains(float x, float z)
        {
            if (x < Min.x || x > Max.x || z < Min.y || z > Max.y) return false;
            switch (Type)
            {
                case Kind.Circle:
                    float dx = x - Center.x, dz = z - Center.y;
                    return dx * dx + dz * dz <= Radius * Radius;
                case Kind.Rect:
                    return true;
                default:
                    bool inside = false;
                    for (int i = 0, j = Poly.Length - 1; i < Poly.Length; j = i++)
                    {
                        if ((Poly[i].y > z) != (Poly[j].y > z) &&
                            x < (Poly[j].x - Poly[i].x) * (z - Poly[i].y) / (Poly[j].y - Poly[i].y) + Poly[i].x)
                            inside = !inside;
                    }
                    return inside;
            }
        }

        public bool Contains(Vector3 p) => Contains(p.x, p.z);

        public override string ToString()
        {
            switch (Type)
            {
                case Kind.Circle: return "circle(" + Center.x + "," + Center.y + " r=" + Radius + ")";
                case Kind.Rect: return "rect(" + Min.x + "," + Min.y + " .. " + Max.x + "," + Max.y + ")";
                default: return "polygon(" + Poly.Length + " points)";
            }
        }
    }
}
