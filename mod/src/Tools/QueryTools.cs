using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ColossalFramework;
using UnityEngine;

namespace CitiesSkylinesMCP
{
    /// <summary>Read-only queries: prefabs, objects in the world, problems.</summary>
    public static class QueryTools
    {
        // ------------------------------------------------------------------ helpers

        static readonly Dictionary<Type, FieldInfo> unlockFields = new Dictionary<Type, FieldInfo>();

        static bool? IsUnlocked(PrefabInfo p)
        {
            if (!Util.LevelLoaded || !Singleton<UnlockManager>.exists) return null;
            var t = p.GetType();
            FieldInfo f;
            lock (unlockFields)
            {
                if (!unlockFields.TryGetValue(t, out f))
                {
                    f = t.GetField("m_UnlockMilestone", BindingFlags.Instance | BindingFlags.Public);
                    unlockFields[t] = f;
                }
            }
            if (f == null) return null;
            var ms = f.GetValue(p) as MilestoneInfo;
            if ((object)ms == null) return true;
            return Singleton<UnlockManager>.instance.Unlocked(ms);
        }

        static string Title(PrefabInfo p)
        {
            // The "unchecked" variant does not spam the game log for prefabs without a localized title.
            try { return p.GetUncheckedLocalizedTitle(); } catch { return null; }
        }

        public static List<object> ProblemNames(Notification.ProblemStruct ps)
        {
            var list = new List<object>();
            if (ps.IsNone) return list;
            var p1 = (Notification.Problem1)ps;
            var p2 = (Notification.Problem2)ps;
            foreach (Notification.Problem1 v in Enum.GetValues(typeof(Notification.Problem1)))
            {
                ulong bits = (ulong)v;
                if (bits == 0 || (bits & (bits - 1)) != 0) continue;
                if (((ulong)p1 & bits) != 0) list.Add(v.ToString());
            }
            foreach (Notification.Problem2 v in Enum.GetValues(typeof(Notification.Problem2)))
            {
                ulong bits = (ulong)v;
                if (bits == 0 || (bits & (bits - 1)) != 0) continue;
                if (((ulong)p2 & bits) != 0) list.Add(v.ToString());
            }
            return list;
        }

        /// <summary>Counts building problems over the whole city (call on the main thread).</summary>
        public static Dictionary<string, object> ProblemSummary(int samplesPerProblem)
        {
            var counts = new Dictionary<string, int>();
            var samples = new Dictionary<string, List<object>>();
            var buffer = Singleton<BuildingManager>.instance.m_buildings.m_buffer;
            for (int i = 1; i < buffer.Length; i++)
            {
                if ((buffer[i].m_flags & Building.Flags.Created) == 0 || buffer[i].m_problems.IsNone) continue;
                foreach (string name in ProblemNames(buffer[i].m_problems))
                {
                    counts[name] = counts.TryGetValue(name, out var c) ? c + 1 : 1;
                    if (samplesPerProblem <= 0) continue;
                    if (!samples.TryGetValue(name, out var l)) samples[name] = l = new List<object>();
                    if (l.Count < samplesPerProblem) l.Add(new Dictionary<string, object> { ["id"] = i, ["pos"] = Util.XZ(buffer[i].m_position) });
                }
            }
            var r = new Dictionary<string, object>();
            foreach (var kv in counts.OrderByDescending(k => k.Value))
            {
                if (samplesPerProblem > 0) r[kv.Key] = new Dictionary<string, object> { ["count"] = kv.Value, ["samples"] = samples[kv.Key] };
                else r[kv.Key] = kv.Value;
            }
            return r;
        }

        // ------------------------------------------------------------------ prefabs

        [Rpc("list_prefabs")]
        static object ListPrefabs(Args a)
        {
            string kind = (a.Str("type", "building") ?? "building").ToLowerInvariant();
            string filter = a.Str("filter");
            string service = a.Str("service");
            bool unlockedOnly = a.Bool("unlocked_only", false);
            int limit = a.Int("limit", 100);
            int offset = a.Int("offset", 0);
            bool? growable = a.OptBool("growable");

            return Threads.Main(() =>
            {
                IEnumerable<PrefabInfo> source;
                switch (kind)
                {
                    case "building": case "buildings": source = Util.LoadedPrefabs<BuildingInfo>().Cast<PrefabInfo>(); break;
                    case "net": case "nets": case "road": case "roads": case "network": source = Util.LoadedPrefabs<NetInfo>().Cast<PrefabInfo>(); break;
                    case "tree": case "trees": source = Util.LoadedPrefabs<TreeInfo>().Cast<PrefabInfo>(); break;
                    case "prop": case "props": source = Util.LoadedPrefabs<PropInfo>().Cast<PrefabInfo>(); break;
                    case "vehicle": case "vehicles": source = Util.LoadedPrefabs<VehicleInfo>().Cast<PrefabInfo>(); break;
                    case "citizen": case "citizens": source = Util.LoadedPrefabs<CitizenInfo>().Cast<PrefabInfo>(); break;
                    case "disaster": case "disasters": source = Util.LoadedPrefabs<DisasterInfo>().Cast<PrefabInfo>(); break;
                    case "transport": source = Util.LoadedPrefabs<TransportInfo>().Cast<PrefabInfo>(); break;
                    case "event": case "events": source = Util.LoadedPrefabs<EventInfo>().Cast<PrefabInfo>(); break;
                    default: throw new McpError("Unknown prefab type '" + kind + "' (building, net, tree, prop, vehicle, citizen, disaster, transport, event)");
                }
                var items = new List<object>();
                int matched = 0;
                foreach (var p in source)
                {
                    var cls = GetClass(p);
                    if (!string.IsNullOrEmpty(service) && (cls == null ||
                        (cls.m_service.ToString().IndexOf(service, StringComparison.OrdinalIgnoreCase) < 0 &&
                         cls.m_subService.ToString().IndexOf(service, StringComparison.OrdinalIgnoreCase) < 0))) continue;
                    if (growable.HasValue && p is BuildingInfo gbi && (gbi.m_buildingAI is PrivateBuildingAI) != growable.Value) continue;
                    string name = Util.PrefabName(p);
                    string title = null;
                    if (!string.IsNullOrEmpty(filter) && (name ?? "").IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        title = Title(p);
                        if ((title ?? "").IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    }
                    var unlocked = IsUnlocked(p);
                    if (unlockedOnly && unlocked == false) continue;
                    matched++;
                    if (matched <= offset || items.Count >= limit) continue;
                    items.Add(DescribePrefab(p, name, title ?? Title(p), unlocked));
                }
                return (object)new Dictionary<string, object> { ["type"] = kind, ["total_matches"] = matched, ["offset"] = offset, ["items"] = items };
            });
        }

        static ItemClass GetClass(PrefabInfo p)
        {
            switch (p)
            {
                case BuildingInfo b: return b.m_class;
                case NetInfo n: return n.m_class;
                case VehicleInfo v: return v.m_class;
                case TransportInfo t: return t.m_class;
                case PropInfo pr: return pr.m_class;
                case TreeInfo tr: return tr.m_class;
                case CitizenInfo c: return c.m_class;
                default: return null;
            }
        }

        static Dictionary<string, object> DescribePrefab(PrefabInfo p, string name, string title, bool? unlocked)
        {
            var d = new Dictionary<string, object> { ["name"] = name };
            if (!string.IsNullOrEmpty(title) && title != name) d["title"] = title;
            var cls = GetClass(p);
            if (cls != null)
            {
                d["service"] = cls.m_service.ToString();
                if (cls.m_subService != ItemClass.SubService.None) d["sub_service"] = cls.m_subService.ToString();
                if (cls.m_level != ItemClass.Level.None) d["level"] = cls.m_level.ToString();
            }
            if (unlocked.HasValue) d["unlocked"] = unlocked.Value;
            if (p.m_isCustomContent) d["custom"] = true;
            switch (p)
            {
                case BuildingInfo b:
                    d["size"] = new List<object> { b.m_cellWidth, b.m_cellLength };
                    d["placement"] = b.m_placementMode.ToString();
                    if ((object)b.m_buildingAI != null)
                    {
                        d["ai"] = b.m_buildingAI.GetType().Name;
                        try { d["cost"] = b.m_buildingAI.GetConstructionCost() / 100.0; } catch { }
                        try { d["upkeep"] = b.m_buildingAI.GetMaintenanceCost() / 100.0; } catch { }
                        d["growable"] = b.m_buildingAI is PrivateBuildingAI;
                    }
                    break;
                case NetInfo n:
                    d["half_width"] = Util.R(n.m_halfWidth, 1);
                    if ((object)n.m_netAI != null)
                    {
                        d["ai"] = n.m_netAI.GetType().Name;
                        try { d["cost_per_unit"] = n.m_netAI.GetConstructionCost() / 100.0; } catch { }
                    }
                    d["lanes"] = n.m_lanes != null ? n.m_lanes.Length : 0;
                    break;
                case VehicleInfo v:
                    if ((object)v.m_vehicleAI != null) d["ai"] = v.m_vehicleAI.GetType().Name;
                    break;
                case DisasterInfo di:
                    if ((object)di.m_disasterAI != null) d["ai"] = di.m_disasterAI.GetType().Name;
                    break;
            }
            return d;
        }

        // ------------------------------------------------------------------ object queries

        [Rpc("query")]
        static object Query(Args a)
        {
            Util.RequireLevel();
            string type = (a.ReqStr("type") ?? "").ToLowerInvariant();
            Shape area = a.Has("area") ? Shape.From(a.Obj("area")) : null;
            string prefab = a.Str("prefab");
            int limit = a.Int("limit", 50);
            int offset = a.Int("offset", 0);
            string service = a.Str("service");
            bool problemsOnly = a.Bool("with_problems", false);

            return Threads.Main(() =>
            {
                var items = new List<object>();
                int matched = 0;
                bool Take() { matched++; return matched > offset && items.Count < limit; }
                bool PrefabOk(PrefabInfo info)
                {
                    if (string.IsNullOrEmpty(prefab)) return true;
                    return (Util.PrefabName(info) ?? "").IndexOf(prefab, StringComparison.OrdinalIgnoreCase) >= 0;
                }
                bool ServiceOk(ItemClass cls)
                {
                    if (string.IsNullOrEmpty(service)) return true;
                    if (cls == null) return false;
                    return cls.m_service.ToString().IndexOf(service, StringComparison.OrdinalIgnoreCase) >= 0 ||
                           cls.m_subService.ToString().IndexOf(service, StringComparison.OrdinalIgnoreCase) >= 0;
                }

                switch (type)
                {
                    case "building":
                    case "buildings":
                    {
                        var buf = Singleton<BuildingManager>.instance.m_buildings.m_buffer;
                        for (int i = 1; i < buf.Length; i++)
                        {
                            if ((buf[i].m_flags & Building.Flags.Created) == 0) continue;
                            if (area != null && !area.Contains(buf[i].m_position)) continue;
                            var info = buf[i].Info;
                            if ((object)info == null || !PrefabOk(info) || !ServiceOk(info.m_class)) continue;
                            if (problemsOnly && buf[i].m_problems.IsNone) continue;
                            if (a.Has("parent_only") && a.Bool("parent_only") && buf[i].m_parentBuilding != 0) continue;
                            if (Take()) items.Add(BuildingSummary((ushort)i));
                        }
                        break;
                    }
                    case "segment":
                    case "segments":
                    case "roads":
                    {
                        var nm = Singleton<NetManager>.instance;
                        var buf = nm.m_segments.m_buffer;
                        for (int i = 1; i < buf.Length; i++)
                        {
                            if ((buf[i].m_flags & NetSegment.Flags.Created) == 0) continue;
                            if (area != null && !area.Contains(buf[i].m_middlePosition) &&
                                !area.Contains(nm.m_nodes.m_buffer[buf[i].m_startNode].m_position) &&
                                !area.Contains(nm.m_nodes.m_buffer[buf[i].m_endNode].m_position)) continue;
                            var info = buf[i].Info;
                            if ((object)info == null || !PrefabOk(info) || !ServiceOk(info.m_class)) continue;
                            if (Take()) items.Add(SegmentSummary((ushort)i));
                        }
                        break;
                    }
                    case "node":
                    case "nodes":
                    {
                        var buf = Singleton<NetManager>.instance.m_nodes.m_buffer;
                        for (int i = 1; i < buf.Length; i++)
                        {
                            if ((buf[i].m_flags & NetNode.Flags.Created) == 0) continue;
                            if (area != null && !area.Contains(buf[i].m_position)) continue;
                            var info = buf[i].Info;
                            if ((object)info == null || !PrefabOk(info) || !ServiceOk(info.m_class)) continue;
                            if (Take()) items.Add(NodeSummary((ushort)i));
                        }
                        break;
                    }
                    case "vehicle":
                    case "vehicles":
                    {
                        var buf = Singleton<VehicleManager>.instance.m_vehicles.m_buffer;
                        for (int i = 1; i < buf.Length; i++)
                        {
                            if ((buf[i].m_flags & Vehicle.Flags.Created) == 0) continue;
                            var pos = buf[i].GetLastFramePosition();
                            if (area != null && !area.Contains(pos)) continue;
                            var info = buf[i].Info;
                            if ((object)info == null || !PrefabOk(info) || !ServiceOk(info.m_class)) continue;
                            if (Take()) items.Add(new Dictionary<string, object> { ["id"] = i, ["prefab"] = Util.PrefabName(info), ["pos"] = Util.XZ(pos), ["flags"] = buf[i].m_flags.ToString(), ["source_building"] = buf[i].m_sourceBuilding, ["target_building"] = buf[i].m_targetBuilding, ["transport_line"] = buf[i].m_transportLine });
                        }
                        break;
                    }
                    case "transport_line":
                    case "transport_lines":
                    case "lines":
                    {
                        var tm = Singleton<TransportManager>.instance;
                        var buf = tm.m_lines.m_buffer;
                        for (int i = 1; i < buf.Length; i++)
                        {
                            if ((buf[i].m_flags & TransportLine.Flags.Created) == 0) continue;
                            var info = buf[i].Info;
                            if (!PrefabOk(info)) continue;
                            if (Take())
                            {
                                var id = default(InstanceID);
                                id.TransportLine = (ushort)i;
                                items.Add(new Dictionary<string, object>
                                {
                                    ["id"] = i,
                                    ["name"] = Util.InstanceName(id),
                                    ["number"] = buf[i].m_lineNumber,
                                    ["type"] = (object)info != null ? info.m_transportType.ToString() : null,
                                    ["stops"] = buf[i].CountStops((ushort)i),
                                    ["vehicles"] = buf[i].CountVehicles((ushort)i),
                                    ["ticket_price"] = buf[i].m_ticketPrice / 100.0,
                                    ["budget"] = buf[i].m_budget,
                                    ["flags"] = buf[i].m_flags.ToString(),
                                    ["passengers_last_week"] = buf[i].m_passengers.m_residentPassengers.m_averageCount + buf[i].m_passengers.m_touristPassengers.m_averageCount,
                                });
                            }
                        }
                        break;
                    }
                    case "tree":
                    case "trees":
                    {
                        var buf = Singleton<TreeManager>.instance.m_trees.m_buffer;
                        for (uint i = 1; i < buf.Length; i++)
                        {
                            if ((buf[i].m_flags & (ushort)TreeInstance.Flags.Created) == 0) continue;
                            var pos = buf[i].Position;
                            if (area != null && !area.Contains(pos)) continue;
                            var info = buf[i].Info;
                            if ((object)info == null || !PrefabOk(info)) continue;
                            if (Take()) items.Add(new Dictionary<string, object> { ["id"] = i, ["prefab"] = Util.PrefabName(info), ["pos"] = Util.XZ(pos) });
                        }
                        break;
                    }
                    case "prop":
                    case "props":
                    {
                        var buf = Singleton<PropManager>.instance.m_props.m_buffer;
                        for (int i = 1; i < buf.Length; i++)
                        {
                            if ((buf[i].m_flags & (ushort)PropInstance.Flags.Created) == 0) continue;
                            var pos = buf[i].Position;
                            if (area != null && !area.Contains(pos)) continue;
                            var info = buf[i].Info;
                            if ((object)info == null || !PrefabOk(info)) continue;
                            if (Take()) items.Add(new Dictionary<string, object> { ["id"] = i, ["prefab"] = Util.PrefabName(info), ["pos"] = Util.XZ(pos), ["angle_deg"] = Util.R(Util.RadToDeg(buf[i].Angle), 1) });
                        }
                        break;
                    }
                    case "district":
                    case "districts":
                        return MetaTools.ListDistricts();
                    default:
                        throw new McpError("Unknown query type '" + type + "' (buildings, segments, nodes, vehicles, transport_lines, trees, props, districts)");
                }
                return (object)new Dictionary<string, object> { ["type"] = type, ["total_matches"] = matched, ["offset"] = offset, ["returned"] = items.Count, ["items"] = items };
            });
        }

        public static Dictionary<string, object> BuildingSummary(ushort id)
        {
            ref Building b = ref Singleton<BuildingManager>.instance.m_buildings.m_buffer[id];
            var info = b.Info;
            var d = new Dictionary<string, object>
            {
                ["id"] = (int)id,
                ["prefab"] = Util.PrefabName(info),
                ["pos"] = Util.XZ(b.m_position),
                ["angle_deg"] = Util.R(Util.RadToDeg(b.m_angle), 1),
                ["size"] = new List<object> { b.Width, b.Length },
            };
            if ((object)info != null)
            {
                d["service"] = info.m_class.m_service.ToString();
                if (info.m_class.m_subService != ItemClass.SubService.None) d["sub_service"] = info.m_class.m_subService.ToString();
            }
            var iid = default(InstanceID);
            iid.Building = id;
            if ((b.m_flags & Building.Flags.CustomName) != 0) d["name"] = Util.InstanceName(iid);
            if (b.m_level != 0) d["level"] = b.m_level + 1;
            if (!b.m_problems.IsNone) d["problems"] = ProblemNames(b.m_problems);
            if (b.m_parentBuilding != 0) d["parent"] = b.m_parentBuilding;
            var flags = new List<object>();
            foreach (var f in new[] { Building.Flags.Abandoned, Building.Flags.BurnedDown, Building.Flags.Collapsed, Building.Flags.Historical, Building.Flags.Upgrading, Building.Flags.Evacuating, Building.Flags.Flooded })
                if ((b.m_flags & f) != 0) flags.Add(f.ToString());
            if ((b.m_flags & Building.Flags.Active) == 0) flags.Add("Inactive");
            if ((b.m_flags & Building.Flags.Completed) == 0) flags.Add("UnderConstruction");
            if (flags.Count > 0) d["state"] = flags;
            return d;
        }

        public static Dictionary<string, object> SegmentSummary(ushort id)
        {
            var nm = Singleton<NetManager>.instance;
            ref NetSegment s = ref nm.m_segments.m_buffer[id];
            var info = s.Info;
            var d = new Dictionary<string, object>
            {
                ["id"] = (int)id,
                ["prefab"] = Util.PrefabName(info),
                ["start_node"] = s.m_startNode,
                ["end_node"] = s.m_endNode,
                ["start"] = Util.XZ(nm.m_nodes.m_buffer[s.m_startNode].m_position),
                ["end"] = Util.XZ(nm.m_nodes.m_buffer[s.m_endNode].m_position),
                ["middle"] = Util.XZ(s.m_middlePosition),
                ["length"] = Util.R(s.m_averageLength, 1),
                ["traffic_density"] = s.m_trafficDensity,
            };
            var iid = default(InstanceID);
            iid.NetSegment = id;
            if ((s.m_flags & NetSegment.Flags.CustomName) != 0) d["name"] = Util.InstanceName(iid);
            if ((s.m_flags & NetSegment.Flags.Invert) != 0) d["inverted"] = true;
            if (!s.m_problems.IsNone) d["problems"] = ProblemNames(s.m_problems);
            return d;
        }

        public static Dictionary<string, object> NodeSummary(ushort id)
        {
            ref NetNode n = ref Singleton<NetManager>.instance.m_nodes.m_buffer[id];
            var segs = new List<object>();
            for (int k = 0; k < 8; k++)
            {
                ushort s = n.GetSegment(k);
                if (s != 0) segs.Add((int)s);
            }
            return new Dictionary<string, object>
            {
                ["id"] = (int)id,
                ["prefab"] = Util.PrefabName(n.Info),
                ["pos"] = Util.XYZ(n.m_position),
                ["segments"] = segs,
                ["flags"] = n.m_flags.ToString(),
            };
        }

        // ------------------------------------------------------------------ single object

        [Rpc("get_object")]
        static object GetObject(Args a)
        {
            Util.RequireLevel();
            string type = a.ReqStr("type").ToLowerInvariant();
            long id = a.Long("id");
            bool raw = a.Bool("raw", false);
            return Threads.Main(() =>
            {
                object summary;
                object data;
                switch (type)
                {
                    case "building":
                    {
                        var buf = Singleton<BuildingManager>.instance.m_buildings.m_buffer;
                        Check(id, buf.Length, (buf[id].m_flags & Building.Flags.Created) != 0, type);
                        var s = BuildingSummary((ushort)id);
                        var info = buf[id].Info;
                        if ((object)info != null && (object)info.m_buildingAI != null)
                        {
                            s["ai"] = info.m_buildingAI.GetType().Name;
                            try { s["status"] = info.m_buildingAI.GetLocalizedStatus((ushort)id, ref buf[id]); } catch { }
                        }
                        s["citizen_count"] = buf[id].m_citizenCount;
                        s["happiness"] = buf[id].m_happiness;
                        s["health"] = buf[id].m_health;
                        s["district"] = Singleton<DistrictManager>.instance.GetDistrict(buf[id].m_position);
                        s["sub_building"] = buf[id].m_subBuilding;
                        s["access_segment"] = buf[id].m_accessSegment;
                        var netNodes = new List<object>();
                        var nodeBuf = Singleton<NetManager>.instance.m_nodes.m_buffer;
                        ushort nn = buf[id].m_netNode;
                        for (int guard = 0; nn != 0 && guard < 64; guard++)
                        {
                            netNodes.Add(new Dictionary<string, object> { ["id"] = (int)nn, ["prefab"] = Util.PrefabName(nodeBuf[nn].Info), ["pos"] = Util.XZ(nodeBuf[nn].m_position), ["connected_segments"] = nodeBuf[nn].CountSegments() });
                            nn = nodeBuf[nn].m_nextBuildingNode;
                        }
                        if (netNodes.Count > 0) s["connection_nodes"] = netNodes;
                        summary = s;
                        data = buf[id];
                        break;
                    }
                    case "segment":
                    {
                        var buf = Singleton<NetManager>.instance.m_segments.m_buffer;
                        Check(id, buf.Length, (buf[id].m_flags & NetSegment.Flags.Created) != 0, type);
                        var s = SegmentSummary((ushort)id);
                        s["flags"] = buf[id].m_flags.ToString();
                        summary = s;
                        data = buf[id];
                        break;
                    }
                    case "node":
                    {
                        var buf = Singleton<NetManager>.instance.m_nodes.m_buffer;
                        Check(id, buf.Length, (buf[id].m_flags & NetNode.Flags.Created) != 0, type);
                        summary = NodeSummary((ushort)id);
                        data = buf[id];
                        break;
                    }
                    case "vehicle":
                    {
                        var buf = Singleton<VehicleManager>.instance.m_vehicles.m_buffer;
                        Check(id, buf.Length, (buf[id].m_flags & Vehicle.Flags.Created) != 0, type);
                        var info = buf[id].Info;
                        summary = new Dictionary<string, object> { ["id"] = id, ["prefab"] = Util.PrefabName(info), ["pos"] = Util.XZ(buf[id].GetLastFramePosition()), ["flags"] = buf[id].m_flags.ToString() };
                        data = buf[id];
                        break;
                    }
                    case "citizen":
                    {
                        var buf = Singleton<CitizenManager>.instance.m_citizens.m_buffer;
                        Check(id, buf.Length, (buf[id].m_flags & Citizen.Flags.Created) != 0, type);
                        var iid = default(InstanceID);
                        iid.Citizen = (uint)id;
                        summary = new Dictionary<string, object>
                        {
                            ["id"] = id,
                            ["name"] = Util.InstanceName(iid),
                            ["age"] = buf[id].Age,
                            ["home"] = buf[id].m_homeBuilding,
                            ["work"] = buf[id].m_workBuilding,
                            ["visiting"] = buf[id].m_visitBuilding,
                            ["vehicle"] = buf[id].m_vehicle,
                            ["education"] = buf[id].EducationLevel.ToString(),
                            ["health"] = buf[id].m_health,
                            ["wellbeing"] = buf[id].m_wellbeing,
                            ["flags"] = buf[id].m_flags.ToString(),
                        };
                        data = buf[id];
                        break;
                    }
                    case "transport_line":
                    {
                        var buf = Singleton<TransportManager>.instance.m_lines.m_buffer;
                        Check(id, buf.Length, (buf[id].m_flags & TransportLine.Flags.Created) != 0, type);
                        summary = new Dictionary<string, object> { ["id"] = id, ["stops"] = buf[id].CountStops((ushort)id), ["vehicles"] = buf[id].CountVehicles((ushort)id) };
                        data = buf[id];
                        break;
                    }
                    case "district":
                    {
                        var buf = Singleton<DistrictManager>.instance.m_districts.m_buffer;
                        Check(id, buf.Length, id == 0 || (buf[id].m_flags & District.Flags.Created) != 0, type);
                        summary = new Dictionary<string, object> { ["id"] = id, ["name"] = id == 0 ? "City" : Singleton<DistrictManager>.instance.GetDistrictName((int)id), ["population"] = buf[id].m_populationData.m_finalCount };
                        data = buf[id];
                        break;
                    }
                    default:
                        throw new McpError("Unknown type '" + type + "' (building, segment, node, vehicle, citizen, transport_line, district)");
                }
                var r = new Dictionary<string, object> { ["summary"] = summary };
                if (raw)
                {
                    var opts = JsonOptions.Default;
                    opts.MaxDepth = a.Int("depth", 1);
                    opts.IncludeProperties = false;
                    r["raw"] = new JsonRaw(Json.Serialize(data, opts));
                }
                return (object)r;
            });
        }

        static void Check(long id, int length, bool created, string type)
        {
            if (id <= 0 && type != "district" || id >= length) throw new McpError(type + " id " + id + " is out of range");
            if (!created) throw new McpError(type + " " + id + " does not exist");
        }

        [Rpc("problems")]
        static object Problems(Args a)
        {
            Util.RequireLevel();
            int samples = a.Int("samples", 5);
            return Threads.Main(() => (object)ProblemSummary(samples));
        }
    }
}
