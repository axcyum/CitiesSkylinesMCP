using System;
using System.Collections.Generic;
using System.Linq;
using ColossalFramework;
using ColossalFramework.Math;
using UnityEngine;

namespace CitiesSkylinesMCP
{
    /// <summary>Tools that change the world: networks, buildings, zoning, trees/props, terrain, bulldozing.</summary>
    public static class WorldTools
    {
        static bool NeedMoney(Args a) => !a.Bool("free", false) && McpRuntime.ModeName == "Game";

        /// <summary>Decodes the tool controller's collision bit masks into object lists (sim thread).</summary>
        static Dictionary<string, object> DescribeCollisions(ulong[] segs, ulong[] blds)
        {
            var r = new Dictionary<string, object>();
            var segList = new List<object>();
            var nm = Singleton<NetManager>.instance;
            for (int i = 0; i < segs.Length && segList.Count < 10; i++)
            {
                if (segs[i] == 0) continue;
                for (int b = 0; b < 64 && segList.Count < 10; b++)
                {
                    if ((segs[i] & (1UL << b)) == 0) continue;
                    int id = i * 64 + b;
                    segList.Add(new Dictionary<string, object> { ["id"] = id, ["prefab"] = Util.PrefabName(nm.m_segments.m_buffer[id].Info), ["middle"] = Util.XZ(nm.m_segments.m_buffer[id].m_middlePosition) });
                }
            }
            var bldList = new List<object>();
            var bm = Singleton<BuildingManager>.instance;
            for (int i = 0; i < blds.Length && bldList.Count < 10; i++)
            {
                if (blds[i] == 0) continue;
                for (int b = 0; b < 64 && bldList.Count < 10; b++)
                {
                    if ((blds[i] & (1UL << b)) == 0) continue;
                    int id = i * 64 + b;
                    bldList.Add(new Dictionary<string, object> { ["id"] = id, ["prefab"] = Util.PrefabName(bm.m_buildings.m_buffer[id].Info), ["pos"] = Util.XZ(bm.m_buildings.m_buffer[id].m_position) });
                }
            }
            if (segList.Count > 0) r["segments"] = segList;
            if (bldList.Count > 0) r["buildings"] = bldList;
            return r;
        }

        // ------------------------------------------------------------------ networks (roads, rails, pipes, power lines, paths ...)

        sealed class NetPoint
        {
            public Vector3 Pos;          // x/z used, y ignored
            public float Elevation;
            public ushort Node;          // explicit node id
            public bool HasControl;
            public Vector3 Control;
        }

        static NetPoint ParsePoint(object v, float defaultElevation)
        {
            var p = new NetPoint { Elevation = defaultElevation };
            if (v is Dictionary<string, object> d)
            {
                var a = new Args(d);
                if (a.Has("node")) { p.Node = (ushort)a.Int("node"); return p; }
                p.Pos = Args.ToXZ(v, "points");
                if (a.Has("elevation")) p.Elevation = a.Float("elevation");
                return p;
            }
            if (v is List<object> l)
            {
                p.Pos = Args.ToXZ(l, "points");
                if (l.Count >= 3 && l[2] != null) p.Elevation = (float)Args.ToDouble(l[2], "elevation");
                return p;
            }
            if (v is long || v is double)
            {
                p.Node = (ushort)Args.ToDouble(v, "node");
                return p;
            }
            throw new McpError("Each point must be [x, z], [x, z, elevation], {x, z, elevation} or {node: id}");
        }

        static bool CompatibleService(ItemClass a, ItemClass b)
        {
            if (a == null || b == null) return false;
            if ((a.m_layer & b.m_layer) == 0) return false;
            if (a.m_service == b.m_service) return true;
            bool GroundTransport(ItemClass c) => c.m_service == ItemClass.Service.Road || c.m_service == ItemClass.Service.Beautification || c.m_service == ItemClass.Service.PublicTransport;
            return GroundTransport(a) && GroundTransport(b);
        }

        /// <summary>
        /// Nearest compatible node. Connection nodes owned by buildings (water pumps, power plants, stations...)
        /// are found within a larger radius so a pipe/line/track drawn to a building connects to it.
        /// </summary>
        static ushort FindNode(Vector3 pos, float maxDist, NetInfo info)
        {
            var nodes = Singleton<NetManager>.instance.m_nodes.m_buffer;
            float ownedDist = Mathf.Max(maxDist, 48f);
            ushort best = 0, bestOwned = 0;
            float bestD = maxDist * maxDist, bestOwnedD = ownedDist * ownedDist;
            for (int i = 1; i < nodes.Length; i++)
            {
                if ((nodes[i].m_flags & NetNode.Flags.Created) == 0) continue;
                float dx = nodes[i].m_position.x - pos.x, dz = nodes[i].m_position.z - pos.z;
                float d = dx * dx + dz * dz;
                bool owned = (nodes[i].m_flags & NetNode.Flags.Untouchable) != 0;
                if (d > (owned ? bestOwnedD : bestD)) continue;
                var ni = nodes[i].Info;
                if ((object)ni == null || !CompatibleService(ni.m_class, info.m_class)) continue;
                if (owned) { bestOwnedD = d; bestOwned = (ushort)i; }
                else { bestD = d; best = (ushort)i; }
            }
            return best != 0 ? best : bestOwned;
        }

        static ushort FindSegment(Vector3 pos, float maxDist, NetInfo info, out Vector3 closest)
        {
            closest = pos;
            var nm = Singleton<NetManager>.instance;
            var segs = nm.m_segments.m_buffer;
            ushort best = 0;
            float bestD = maxDist * maxDist;
            var nodes = nm.m_nodes.m_buffer;
            for (int i = 1; i < segs.Length; i++)
            {
                if ((segs[i].m_flags & NetSegment.Flags.Created) == 0) continue;
                // rough bounds from the end points and middle (m_bounds is not maintained for every net type)
                Vector3 a = nodes[segs[i].m_startNode].m_position, c2 = nodes[segs[i].m_endNode].m_position, m = segs[i].m_middlePosition;
                float margin = maxDist + segs[i].m_averageLength * 0.25f;
                float minX = Mathf.Min(a.x, Mathf.Min(c2.x, m.x)) - margin, maxX = Mathf.Max(a.x, Mathf.Max(c2.x, m.x)) + margin;
                float minZ = Mathf.Min(a.z, Mathf.Min(c2.z, m.z)) - margin, maxZ = Mathf.Max(a.z, Mathf.Max(c2.z, m.z)) + margin;
                if (pos.x < minX || pos.x > maxX || pos.z < minZ || pos.z > maxZ) continue;
                var si = segs[i].Info;
                if ((object)si == null || !CompatibleService(si.m_class, info.m_class)) continue;
                Vector3 c = segs[i].GetClosestPosition(pos);
                float dx = c.x - pos.x, dz = c.z - pos.z;
                float d = dx * dx + dz * dz;
                if (d < bestD)
                {
                    bestD = d;
                    best = (ushort)i;
                    closest = c;
                }
            }
            return best;
        }

        static NetTool.ControlPoint MakeControlPoint(NetInfo info, NetPoint p, string snap, float snapDist, out string snappedTo)
        {
            snappedTo = null;
            var nm = Singleton<NetManager>.instance;
            var cp = default(NetTool.ControlPoint);
            cp.m_elevation = p.Elevation;
            if (p.Node != 0)
            {
                if ((nm.m_nodes.m_buffer[p.Node].m_flags & NetNode.Flags.Created) == 0) throw new McpError("Node " + p.Node + " does not exist");
                cp.m_node = p.Node;
                cp.m_position = nm.m_nodes.m_buffer[p.Node].m_position;
                cp.m_elevation = nm.m_nodes.m_buffer[p.Node].m_elevation;
                snappedTo = "node " + p.Node;
                return cp;
            }
            if (snap != "none" && snapDist > 0)
            {
                ushort node = FindNode(p.Pos, snapDist, info);
                if (node != 0)
                {
                    cp.m_node = node;
                    cp.m_position = nm.m_nodes.m_buffer[node].m_position;
                    cp.m_elevation = nm.m_nodes.m_buffer[node].m_elevation;
                    snappedTo = "node " + node;
                    return cp;
                }
                if (snap == "all")
                {
                    ushort seg = FindSegment(p.Pos, snapDist, info, out var closest);
                    if (seg != 0)
                    {
                        cp.m_segment = seg;
                        cp.m_position = closest;
                        snappedTo = "segment " + seg;
                        return cp;
                    }
                }
            }
            cp.m_position = new Vector3(p.Pos.x, 0f, p.Pos.z);
            cp.m_position.y = NetSegment.SampleTerrainHeight(info, cp.m_position, false, p.Elevation);
            return cp;
        }

        [Rpc("build_network")]
        static object BuildNetwork(Args a)
        {
            Util.RequireLevel();
            string prefabName = a.ReqStr("prefab");
            var rawPoints = a.List("points");
            if (rawPoints == null || rawPoints.Count < 2) throw new McpError("'points' needs at least 2 points");
            float elevation = a.Float("elevation", 0f);
            var points = rawPoints.Select(p => ParsePoint(p, elevation)).ToList();
            var controls = a.List("controls");
            if (controls != null)
            {
                for (int i = 0; i < controls.Count && i < points.Count - 1; i++)
                {
                    if (controls[i] == null) continue;
                    points[i].HasControl = true;
                    points[i].Control = Args.ToXZ(controls[i], "controls");
                }
            }
            string snap = (a.Str("snap", "all") ?? "all").ToLowerInvariant();
            if (snap == "true") snap = "all";
            if (snap == "false") snap = "none";
            float snapDist = a.Float("snap_distance", 12f);
            bool needMoney = NeedMoney(a);
            bool force = a.Bool("force", false);
            bool checkOnly = a.Bool("check_only", false);
            bool invert = a.Bool("invert", false);

            NetInfo info = Threads.Main(() => Util.FindPrefab<NetInfo>(prefabName));

            return Threads.Sim(() =>
            {
                var steps = new List<object>();
                var nodes = new List<object>();
                int segBefore = Singleton<NetManager>.instance.m_segmentCount;
                long totalCost = 0;
                ushort prevNode = 0;
                bool failed = false;
                var buffer = new FastList<NetTool.NodePosition>();
                for (int i = 0; i < points.Count - 1; i++)
                {
                    var p0 = points[i];
                    var p1 = points[i + 1];
                    string snap0, snap1;
                    NetTool.ControlPoint start = prevNode != 0 && !checkOnly
                        ? MakeControlPoint(info, new NetPoint { Node = prevNode }, "none", 0, out snap0)
                        : MakeControlPoint(info, p0, snap, snapDist, out snap0);
                    NetTool.ControlPoint end = MakeControlPoint(info, p1, snap, snapDist, out snap1);
                    if (start.m_node != 0 && start.m_node == end.m_node) throw new McpError("Points " + i + " and " + (i + 1) + " snap to the same node " + start.m_node + "; use snap='none' or move the points apart");

                    Vector3 midXZ = p0.HasControl ? p0.Control : (start.m_position + end.m_position) * 0.5f;
                    var middle = default(NetTool.ControlPoint);
                    middle.m_position = new Vector3(midXZ.x, 0f, midXZ.z);
                    middle.m_elevation = (start.m_elevation + end.m_elevation) * 0.5f;
                    middle.m_position.y = NetSegment.SampleTerrainHeight(info, middle.m_position, false, middle.m_elevation);
                    middle.m_direction = VectorUtils.NormalizeXZ(middle.m_position - start.m_position);
                    end.m_direction = VectorUtils.NormalizeXZ(end.m_position - middle.m_position);
                    start.m_direction = middle.m_direction;

                    var step = new Dictionary<string, object> { ["index"] = i, ["from"] = Util.XZ(start.m_position), ["to"] = Util.XZ(end.m_position) };
                    if (snap0 != null) step["start_snapped_to"] = snap0;
                    if (snap1 != null) step["end_snapped_to"] = snap1;

                    var tc = Singleton<ToolManager>.instance.m_properties;
                    tc.BeginColliding(out var collSegs, out var collBlds);
                    ToolBase.ToolErrors errors;
                    ushort firstNode, lastNode, segment;
                    int cost, productionRate;
                    Dictionary<string, object> collisions;
                    try
                    {
                        errors = NetTool.CreateNode(info, start, middle, end, buffer, 1000, true, true, false, true, needMoney, invert, false, 0,
                            out firstNode, out lastNode, out segment, out cost, out productionRate);
                        collisions = (errors & ToolBase.ToolErrors.ObjectCollision) != 0 ? DescribeCollisions(collSegs, collBlds) : null;
                    }
                    finally
                    {
                        tc.EndColliding();
                    }
                    step["cost"] = cost / 100.0;
                    int testCost = cost;
                    if (errors != ToolBase.ToolErrors.None)
                    {
                        step["errors"] = errors.ToString();
                        if (collisions != null && collisions.Count > 0) step["colliding"] = collisions;
                        if (!force || checkOnly)
                        {
                            step["built"] = false;
                            steps.Add(step);
                            failed = true;
                            if (!checkOnly) break;
                            continue;
                        }
                    }
                    if (checkOnly)
                    {
                        step["ok"] = errors == ToolBase.ToolErrors.None;
                        steps.Add(step);
                        continue;
                    }
                    NetTool.CreateNode(info, start, middle, end, buffer, 1000, false, false, false, true, needMoney, invert, false, 0,
                        out firstNode, out lastNode, out segment, out cost, out productionRate);
                    totalCost += testCost;
                    step["built"] = true;
                    step["start_node"] = firstNode;
                    step["end_node"] = lastNode;
                    step["last_segment"] = segment;
                    steps.Add(step);
                    if (nodes.Count == 0) nodes.Add((int)firstNode);
                    nodes.Add((int)lastNode);
                    prevNode = lastNode;
                    if (lastNode == 0) break;
                }
                var r = new Dictionary<string, object>
                {
                    ["prefab"] = Util.PrefabName(info),
                    ["ok"] = !failed,
                    ["steps"] = steps,
                };
                if (!checkOnly)
                {
                    r["nodes"] = nodes;
                    r["segments_created"] = Singleton<NetManager>.instance.m_segmentCount - segBefore;
                    r["total_cost"] = totalCost / 100.0;
                }
                if (failed && !checkOnly)
                    r["hint"] = "Construction stopped at the failing step. Common causes: ObjectCollision (something in the way: bulldoze it or pass force=true), TooShort, InvalidShape (too sharp angle), NotEnoughMoney (free=true), OutOfArea (unlock the tile), SlopeTooSteep/HeightTooHigh (use elevation).";
                return (object)r;
            }, 60000);
        }

        // ------------------------------------------------------------------ buildings

        [Rpc("place_building")]
        static object PlaceBuilding(Args a)
        {
            Util.RequireLevel();
            string name = a.ReqStr("prefab");
            Vector3 pos = a.XZ("position");
            float angleDeg = a.Float("angle", 0f);
            bool snapRoad = a.Bool("snap_to_road", false);
            bool? snapShoreArg = a.OptBool("snap_to_shore");
            float snapDist = a.Float("snap_distance", 48f);
            float elevation = a.Float("elevation", 0f);
            bool needMoney = NeedMoney(a);
            bool force = a.Bool("force", false);
            bool checkOnly = a.Bool("check_only", false);

            BuildingInfo info = Threads.Main(() => Util.FindPrefab<BuildingInfo>(name));
            if ((object)info.m_buildingAI != null && info.m_buildingAI.WorksAsNet())
                throw new McpError(Util.PrefabName(info) + " is a network-like asset (WorksAsNet) and cannot be placed with place_building. Use run_csharp.");

            return Threads.Sim(() =>
            {
                var sm = Singleton<SimulationManager>.instance;
                float angle = angleDeg * Mathf.Deg2Rad;
                Vector3 position = pos;
                var r = new Dictionary<string, object> { ["prefab"] = Util.PrefabName(info) };
                float waterHeight = 0f;
                bool shoreMode = info.m_placementMode == BuildingInfo.PlacementMode.Shoreline || info.m_placementMode == BuildingInfo.PlacementMode.ShorelineOrGround;
                bool snapShore = snapShoreArg ?? (info.m_placementMode == BuildingInfo.PlacementMode.Shoreline);
                if (snapShore && !snapRoad)
                {
                    if (!shoreMode) throw new McpError(Util.PrefabName(info) + " is not a shoreline building (placement " + info.m_placementMode + ")");
                    var refPos = new Vector3(pos.x, Util.TerrainHeight(pos.x, pos.z), pos.z);
                    if (!Singleton<TerrainManager>.instance.GetShorePos(refPos, Mathf.Max(snapDist, 50f), out var shorePos, out var shoreDir, out waterHeight))
                        throw new McpError("No shoreline found within " + Mathf.Max(snapDist, 50f) + " m (pass a position right next to water)");
                    position = shorePos + shoreDir.normalized * info.m_placementOffset;
                    angle = Mathf.Atan2(shoreDir.x, -shoreDir.z);
                    r["snapped_to_shore"] = true;
                }
                if (snapRoad)
                {
                    if (!BuildingTool.SnapToPath(new Vector3(pos.x, Util.TerrainHeight(pos.x, pos.z), pos.z), out var p, out var dir, snapDist, true))
                        throw new McpError("No road found within " + snapDist + " m of the position to snap to");
                    position = p - dir * (info.m_cellLength * 4f);
                    angle = Mathf.Atan2(-dir.x, dir.z);
                    r["snapped_to_road"] = true;
                }
                bool onShore = r.ContainsKey("snapped_to_shore");
                Building.SampleBuildingHeight(position, angle, info.m_cellWidth, info.m_cellLength, info, out float minY, out float maxY, out float buildingY);
                float shoreY = position.y;
                if (onShore)
                {
                    // same as the building tool's shoreline placement
                    minY = Mathf.Min(waterHeight, minY);
                    buildingY = Mathf.Max(position.y, buildingY);
                }
                position.y = buildingY;
                var connection = default(Segment3);
                var effectiveMode = onShore ? BuildingInfo.PlacementMode.Shoreline
                    : r.ContainsKey("snapped_to_road") ? BuildingInfo.PlacementMode.PathsideOrGround
                    : info.m_placementMode == BuildingInfo.PlacementMode.ShorelineOrGround || info.m_placementMode == BuildingInfo.PlacementMode.PathsideOrGround ? BuildingInfo.PlacementMode.OnGround
                    : info.m_placementMode;
                var errors = info.m_buildingAI.CheckBuildPosition(0, ref position, ref angle, waterHeight, elevation, ref connection, out int productionRate, out int constructionCost);
                var tc = Singleton<ToolManager>.instance.m_properties;
                tc.BeginColliding(out var collSeg, out var collBld);
                try
                {
                    errors |= BuildingTool.CheckSpace(info, effectiveMode, 0, position, minY, buildingY + info.m_collisionHeight, angle, info.m_cellWidth, info.m_cellLength, true, collSeg, collBld);
                    if ((errors & ToolBase.ToolErrors.ObjectCollision) != 0)
                    {
                        var coll = DescribeCollisions(collSeg, collBld);
                        if (coll.Count > 0) r["colliding"] = coll;
                    }
                }
                finally
                {
                    tc.EndColliding();
                }
                if (onShore)
                {
                    if (shoreY - minY > 128f) errors |= ToolBase.ToolErrors.HeightTooHigh;
                }
                else if (maxY - minY > info.m_maxHeightOffset) errors |= ToolBase.ToolErrors.SlopeTooSteep;
                if (needMoney && Singleton<EconomyManager>.instance.PeekResource(EconomyManager.Resource.Construction, constructionCost) != constructionCost)
                    errors |= ToolBase.ToolErrors.NotEnoughMoney;
                r["position"] = Util.XYZ(position);
                r["angle_deg"] = Util.R(Util.RadToDeg(angle), 1);
                r["cost"] = constructionCost / 100.0;
                r["errors"] = errors.ToString();
                if (checkOnly)
                {
                    r["ok"] = errors == ToolBase.ToolErrors.None;
                    return (object)r;
                }
                if (errors != ToolBase.ToolErrors.None && !force)
                {
                    r["built"] = false;
                    r["hint"] = "Placement rejected. ObjectCollision: something is in the way (bulldoze it or force=true clears replaceable objects). Buildings that need road access should face a road: use snap_to_road=true. OutOfArea: unlock the tile. Use force=true to ignore checks.";
                    return (object)r;
                }
                // Clear replaceable objects (trees, props, zoned buildings, ...) like the building tool does
                tc.BeginColliding(out collSeg, out collBld);
                try
                {
                    BuildingTool.CheckSpace(info, effectiveMode, 0, position, minY, buildingY + info.m_collisionHeight, angle, info.m_cellWidth, info.m_cellLength, false, collSeg, collBld);
                }
                finally
                {
                    tc.EndColliding();
                }
                if (needMoney) Singleton<EconomyManager>.instance.FetchResource(EconomyManager.Resource.Construction, constructionCost, info.m_class);
                ushort id = CreateBuildingWithSubs(info, position, angle, info.m_fixedHeight);
                if (id == 0) throw new McpError("BuildingManager.CreateBuilding failed (building limit reached?)");
                try { info.m_buildingAI.PlacementSucceeded(); } catch { }
                try { Singleton<CoverageManager>.instance.CoverageUpdated(info.m_class.m_service, info.m_class.m_subService, info.m_class.m_level); } catch { }
                r["built"] = true;
                r["id"] = (int)id;
                return (object)r;
            }, 60000);
        }

        static ushort CreateBuildingWithSubs(BuildingInfo info, Vector3 position, float angle, bool fixedHeight)
        {
            var sm = Singleton<SimulationManager>.instance;
            var bm = Singleton<BuildingManager>.instance;
            if (!bm.CreateBuilding(out ushort building, ref sm.m_randomizer, info, position, angle, 0, sm.m_currentBuildIndex)) return 0;
            if (fixedHeight) bm.m_buildings.m_buffer[building].m_flags |= Building.Flags.FixedHeight;
            sm.m_currentBuildIndex++;
            ushort root = building;
            if (info.m_subBuildings != null && info.m_subBuildings.Length != 0)
            {
                var matrix = default(Matrix4x4);
                matrix.SetTRS(position, Quaternion.AngleAxis(angle * Mathf.Rad2Deg, Vector3.down), Vector3.one);
                ushort parent = building;
                foreach (var sub in info.m_subBuildings)
                {
                    var subInfo = sub.m_buildingInfo;
                    if ((object)subInfo == null) continue;
                    Vector3 subPos = matrix.MultiplyPoint(sub.m_position);
                    float subAngle = sub.m_angle * Mathf.Deg2Rad + angle;
                    var conn = default(Segment3);
                    subInfo.m_buildingAI.CheckBuildPosition(0, ref subPos, ref subAngle, 0f, 0f, ref conn, out _, out _);
                    if (!bm.CreateBuilding(out ushort subId, ref sm.m_randomizer, subInfo, subPos, subAngle, 0, sm.m_currentBuildIndex)) continue;
                    if (sub.m_fixedHeight) bm.m_buildings.m_buffer[subId].m_flags |= Building.Flags.FixedHeight;
                    sm.m_currentBuildIndex++;
                    bm.m_buildings.m_buffer[parent].m_subBuilding = subId;
                    bm.m_buildings.m_buffer[subId].m_parentBuilding = parent;
                    bm.m_buildings.m_buffer[subId].m_flags |= Building.Flags.Untouchable;
                    parent = subId;
                }
            }
            return root;
        }

        [Rpc("modify_building")]
        static object ModifyBuilding(Args a)
        {
            Util.RequireLevel();
            ushort id = (ushort)a.ReqInt("id");
            return Threads.Sim(() =>
            {
                var bm = Singleton<BuildingManager>.instance;
                ref Building b = ref bm.m_buildings.m_buffer[id];
                if ((b.m_flags & Building.Flags.Created) == 0) throw new McpError("Building " + id + " does not exist");
                var info = b.Info;
                var done = new List<object>();
                if (a.Has("position") || a.Has("angle"))
                {
                    Vector3 p = a.Has("position") ? a.XZ("position") : b.m_position;
                    p.y = Util.TerrainHeight(p.x, p.z);
                    float ang = a.Has("angle") ? a.Float("angle") * Mathf.Deg2Rad : b.m_angle;
                    bm.RelocateBuilding(id, p, ang);
                    done.Add("relocated");
                }
                if (a.Has("historical") && info.m_buildingAI is PrivateBuildingAI pai)
                {
                    pai.SetHistorical(id, ref b, a.Bool("historical"));
                    done.Add("historical=" + a.Bool("historical"));
                }
                if (a.Has("active"))
                {
                    bool on = a.Bool("active");
                    if (info.m_buildingAI is PlayerBuildingAI)
                    {
                        info.m_buildingAI.SetProductionRate(id, ref b, (byte)(on ? 100 : 0));
                        if (on) b.m_flags |= Building.Flags.Active; else b.m_flags &= ~Building.Flags.Active;
                        done.Add("active=" + on);
                    }
                }
                if (a.Has("name"))
                {
                    Threads.Drain(bm.SetBuildingName(id, a.Str("name")));
                    done.Add("renamed");
                }
                if (a.Bool("upgrade", false))
                {
                    if (info.m_buildingAI is PrivateBuildingAI up && b.m_level < 4)
                    {
                        up.StartUpgrading(id, ref b);
                        done.Add("upgrade started (level " + (b.m_level + 1) + " -> " + (b.m_level + 2) + ")");
                    }
                    else done.Add("upgrade not possible (not a growable or already max level)");
                }
                return (object)new Dictionary<string, object> { ["id"] = (int)id, ["changes"] = done };
            });
        }

        // ------------------------------------------------------------------ bulldoze

        [Rpc("bulldoze")]
        static object Bulldoze(Args a)
        {
            Util.RequireLevel();
            string type = (a.Str("type", "area") ?? "area").ToLowerInvariant();
            var ids = a.List("ids");
            if (ids == null && a.Has("id")) ids = new List<object> { a.Raw("id") };
            int max = a.Int("max", 1000);
            bool force = a.Bool("force", false);

            return Threads.Sim(() =>
            {
                var counts = new Dictionary<string, object>();
                var bm = Singleton<BuildingManager>.instance;
                var nm = Singleton<NetManager>.instance;
                var tm = Singleton<TreeManager>.instance;
                var pm = Singleton<PropManager>.instance;
                var vm = Singleton<VehicleManager>.instance;

                if (type == "all_vehicles" || type == "vehicles_all")
                {
                    int n = 0;
                    var buf = vm.m_vehicles.m_buffer;
                    for (int i = 1; i < buf.Length; i++)
                        if ((buf[i].m_flags & Vehicle.Flags.Created) != 0) { vm.ReleaseVehicle((ushort)i); n++; }
                    counts["vehicles"] = n;
                    if (a.Bool("include_parked", true))
                    {
                        int p = 0;
                        var pbuf = vm.m_parkedVehicles.m_buffer;
                        for (int i = 1; i < pbuf.Length; i++)
                            if ((pbuf[i].m_flags & (ushort)VehicleParked.Flags.Created) != 0) { vm.ReleaseParkedVehicle((ushort)i); p++; }
                        counts["parked_vehicles"] = p;
                    }
                    return (object)new Dictionary<string, object> { ["removed"] = counts };
                }

                if (ids != null)
                {
                    int n = 0;
                    foreach (var o in ids)
                    {
                        long id = (long)Args.ToDouble(o, "ids");
                        switch (type)
                        {
                            case "building":
                            case "buildings":
                                if (id <= 0 || id >= bm.m_buildings.m_buffer.Length || (bm.m_buildings.m_buffer[id].m_flags & Building.Flags.Created) == 0) continue;
                                ushort root = (ushort)id;
                                int guard = 0;
                                while (bm.m_buildings.m_buffer[root].m_parentBuilding != 0 && guard++ < 100) root = bm.m_buildings.m_buffer[root].m_parentBuilding;
                                bm.ReleaseBuilding(root);
                                n++;
                                break;
                            case "segment":
                            case "segments":
                                if (id <= 0 || id >= nm.m_segments.m_buffer.Length || (nm.m_segments.m_buffer[id].m_flags & NetSegment.Flags.Created) == 0) continue;
                                if (!force && (nm.m_segments.m_buffer[id].m_flags & NetSegment.Flags.Untouchable) != 0) throw new McpError("Segment " + id + " belongs to a building (Untouchable). Bulldoze the building or pass force=true.");
                                nm.ReleaseSegment((ushort)id, false);
                                n++;
                                break;
                            case "node":
                            case "nodes":
                                if (id <= 0 || id >= nm.m_nodes.m_buffer.Length || (nm.m_nodes.m_buffer[id].m_flags & NetNode.Flags.Created) == 0) continue;
                                for (int k = 0; k < 8; k++)
                                {
                                    ushort s = nm.m_nodes.m_buffer[id].GetSegment(k);
                                    if (s != 0) nm.ReleaseSegment(s, false);
                                }
                                if ((nm.m_nodes.m_buffer[id].m_flags & NetNode.Flags.Created) != 0) nm.ReleaseNode((ushort)id);
                                n++;
                                break;
                            case "tree":
                            case "trees":
                                if (id <= 0 || id >= tm.m_trees.m_buffer.Length) continue;
                                tm.ReleaseTree((uint)id);
                                n++;
                                break;
                            case "prop":
                            case "props":
                                if (id <= 0 || id >= pm.m_props.m_buffer.Length) continue;
                                pm.ReleaseProp((ushort)id);
                                n++;
                                break;
                            case "vehicle":
                            case "vehicles":
                                if (id <= 0 || id >= vm.m_vehicles.m_buffer.Length) continue;
                                vm.ReleaseVehicle((ushort)id);
                                n++;
                                break;
                            default:
                                throw new McpError("Unknown type '" + type + "' for ids (building, segment, node, tree, prop, vehicle)");
                        }
                    }
                    counts[type] = n;
                    return (object)new Dictionary<string, object> { ["removed"] = counts };
                }

                // area mode
                if (!a.Has("area")) throw new McpError("Pass 'ids' (with type) or an 'area'");
                var shape = Shape.From(a.Obj("area"));
                var kinds = a.List("types")?.Select(o => o.ToString().ToLowerInvariant()).ToList() ?? new List<string> { "buildings", "segments", "trees", "props" };
                string prefab = a.Str("prefab");
                bool Match(PrefabInfo info) => string.IsNullOrEmpty(prefab) || (Util.PrefabName(info) ?? "").IndexOf(prefab, StringComparison.OrdinalIgnoreCase) >= 0;

                var bIds = new List<ushort>(); var sIds = new List<ushort>(); var tIds = new List<uint>(); var pIds = new List<ushort>();
                if (kinds.Contains("buildings"))
                {
                    var buf = bm.m_buildings.m_buffer;
                    for (int i = 1; i < buf.Length; i++)
                        if ((buf[i].m_flags & Building.Flags.Created) != 0 && buf[i].m_parentBuilding == 0 && shape.Contains(buf[i].m_position) && Match(buf[i].Info)) bIds.Add((ushort)i);
                }
                if (kinds.Contains("segments"))
                {
                    var buf = nm.m_segments.m_buffer;
                    for (int i = 1; i < buf.Length; i++)
                        if ((buf[i].m_flags & NetSegment.Flags.Created) != 0 && (force || (buf[i].m_flags & NetSegment.Flags.Untouchable) == 0) && shape.Contains(buf[i].m_middlePosition) && Match(buf[i].Info)) sIds.Add((ushort)i);
                }
                if (kinds.Contains("trees"))
                {
                    var buf = tm.m_trees.m_buffer;
                    for (uint i = 1; i < buf.Length; i++)
                        if ((buf[i].m_flags & (ushort)TreeInstance.Flags.Created) != 0 && shape.Contains(buf[i].Position) && Match(buf[i].Info)) tIds.Add(i);
                }
                if (kinds.Contains("props"))
                {
                    var buf = pm.m_props.m_buffer;
                    for (int i = 1; i < buf.Length; i++)
                        if ((buf[i].m_flags & (ushort)PropInstance.Flags.Created) != 0 && shape.Contains(buf[i].Position) && Match(buf[i].Info)) pIds.Add((ushort)i);
                }
                int total = bIds.Count + sIds.Count + tIds.Count + pIds.Count;
                if (total > max)
                    throw new McpError("Area contains " + total + " objects (buildings " + bIds.Count + ", segments " + sIds.Count + ", trees " + tIds.Count + ", props " + pIds.Count + ") which exceeds max=" + max + ". Pass a larger 'max' to confirm.");
                foreach (var id in bIds) if ((bm.m_buildings.m_buffer[id].m_flags & Building.Flags.Created) != 0) bm.ReleaseBuilding(id);
                foreach (var id in sIds) if ((nm.m_segments.m_buffer[id].m_flags & NetSegment.Flags.Created) != 0) nm.ReleaseSegment(id, false);
                foreach (var id in tIds) tm.ReleaseTree(id);
                foreach (var id in pIds) pm.ReleaseProp(id);
                counts["buildings"] = bIds.Count;
                counts["segments"] = sIds.Count;
                counts["trees"] = tIds.Count;
                counts["props"] = pIds.Count;
                return (object)new Dictionary<string, object> { ["area"] = shape.ToString(), ["removed"] = counts };
            }, 60000);
        }

        // ------------------------------------------------------------------ zoning

        [Rpc("zone")]
        static object Zone(Args a)
        {
            Util.RequireLevel();
            var zone = Util.ParseEnum<ItemClass.Zone>(NormalizeZone(a.ReqStr("zone")));
            bool overwrite = a.Bool("overwrite", true);
            Shape shape = a.Has("area") ? Shape.From(a.Obj("area")) : null;
            var segIds = a.List("segment_ids")?.Select(o => (ushort)Args.ToDouble(o, "segment_ids")).ToList();
            if (shape == null && segIds == null) throw new McpError("Pass 'area' and/or 'segment_ids'");
            int maxDepth = a.Int("depth", 8); // rows from the road (1..8)

            return Threads.Sim(() =>
            {
                var zm = Singleton<ZoneManager>.instance;
                var blocks = zm.m_blocks.m_buffer;
                int cells = 0, touched = 0;
                for (int b = 1; b < blocks.Length; b++)
                {
                    ref ZoneBlock data = ref blocks[b];
                    if ((data.m_flags & ZoneBlock.FLAG_CREATED) == 0) continue;
                    if (segIds != null && !segIds.Contains(data.m_segment)) continue;
                    Vector2 pos = VectorUtils.XZ(data.m_position);
                    if (shape != null && (pos.x < shape.Min.x - 46f || pos.x > shape.Max.x + 46f || pos.y < shape.Min.y - 46f || pos.y > shape.Max.y + 46f)) continue;
                    int rows = data.RowCount;
                    Vector2 colDir = new Vector2(Mathf.Cos(data.m_angle), Mathf.Sin(data.m_angle)) * 8f;
                    Vector2 rowDir = new Vector2(colDir.y, -colDir.x);
                    bool changed = false;
                    for (int z = 0; z < rows && z < maxDepth; z++)
                    {
                        for (int x = 0; x < 4; x++)
                        {
                            Vector2 p = pos + ((float)x - 3.5f) * colDir + ((float)z - 3.5f) * rowDir;
                            if (shape != null && !shape.Contains(p.x, p.y)) continue;
                            if (!overwrite && zone != ItemClass.Zone.Unzoned && data.GetZone(x, z) != ItemClass.Zone.Unzoned) continue;
                            if (data.SetZone(x, z, zone)) { changed = true; cells++; }
                        }
                    }
                    if (changed)
                    {
                        data.RefreshZoning((ushort)b);
                        touched++;
                    }
                }
                return (object)new Dictionary<string, object> { ["zone"] = zone.ToString(), ["cells_changed"] = cells, ["blocks_changed"] = touched, ["hint"] = cells == 0 ? "No zone cells found. Zone cells only exist along roads (up to 4 cells = 32 m deep on each side for most roads). Build roads first." : null };
            });
        }

        static string NormalizeZone(string z)
        {
            switch (z.ToLowerInvariant().Replace("-", "_").Replace(" ", "_"))
            {
                case "none": case "clear": case "dezone": case "remove": return "Unzoned";
                case "residential": case "res_low": case "low_residential": return "ResidentialLow";
                case "res_high": case "high_residential": return "ResidentialHigh";
                case "commercial": case "com_low": case "low_commercial": return "CommercialLow";
                case "com_high": case "high_commercial": return "CommercialHigh";
                case "industry": return "Industrial";
                case "offices": return "Office";
                default: return z;
            }
        }

        // ------------------------------------------------------------------ trees & props

        [Rpc("place_trees")]
        static object PlaceTrees(Args a)
        {
            Util.RequireLevel();
            var names = a.List("prefabs")?.Select(o => o.ToString()).ToList() ?? new List<string> { a.ReqStr("prefab") };
            var positions = new List<Vector3>();
            if (a.Has("positions"))
            {
                foreach (var p in a.List("positions")) positions.Add(Args.ToXZ(p, "positions"));
            }
            else
            {
                var shape = Shape.From(a.Obj("area"));
                int count = a.ReqInt("count");
                if (count > 20000) throw new McpError("count is limited to 20000 per call");
                float spacing = a.Float("min_spacing", 4f);
                var rnd = new System.Random(a.Int("seed", Environment.TickCount));
                int attempts = 0;
                var grid = new Dictionary<long, List<Vector3>>();
                float cell = Mathf.Max(spacing, 1f);
                while (positions.Count < count && attempts++ < count * 30)
                {
                    float x = shape.Min.x + (float)rnd.NextDouble() * (shape.Max.x - shape.Min.x);
                    float z = shape.Min.y + (float)rnd.NextDouble() * (shape.Max.y - shape.Min.y);
                    if (!shape.Contains(x, z)) continue;
                    long gx = (long)Mathf.Floor(x / cell), gz = (long)Mathf.Floor(z / cell);
                    bool ok = true;
                    for (long ix = gx - 1; ix <= gx + 1 && ok; ix++)
                        for (long iz = gz - 1; iz <= gz + 1 && ok; iz++)
                            if (grid.TryGetValue(ix * 100003 + iz, out var l))
                                foreach (var q in l)
                                    if ((q.x - x) * (q.x - x) + (q.z - z) * (q.z - z) < spacing * spacing) { ok = false; break; }
                    if (!ok) continue;
                    var v = new Vector3(x, 0, z);
                    long key = gx * 100003 + gz;
                    if (!grid.TryGetValue(key, out var cellList)) grid[key] = cellList = new List<Vector3>();
                    cellList.Add(v);
                    positions.Add(v);
                }
            }
            var infos = Threads.Main(() => names.Select(n => Util.FindPrefab<TreeInfo>(n)).ToList());
            bool avoidWater = a.Bool("avoid_water", true);
            return Threads.Sim(() =>
            {
                var tm = Singleton<TreeManager>.instance;
                var sm = Singleton<SimulationManager>.instance;
                var terrain = Singleton<TerrainManager>.instance;
                int created = 0, skipped = 0;
                uint first = 0;
                for (int i = 0; i < positions.Count; i++)
                {
                    var p = positions[i];
                    if (avoidWater && terrain.HasWater(VectorUtils.XZ(p))) { skipped++; continue; }
                    p.y = terrain.SampleDetailHeight(p);
                    var info = infos[sm.m_randomizer.Int32((uint)infos.Count)];
                    if (tm.CreateTree(out uint id, ref sm.m_randomizer, info, p, false))
                    {
                        if (first == 0) first = id;
                        created++;
                    }
                    else break;
                }
                return (object)new Dictionary<string, object> { ["created"] = created, ["skipped_water"] = skipped, ["requested"] = positions.Count, ["first_id"] = first, ["tree_count"] = tm.m_treeCount };
            }, 60000);
        }

        [Rpc("place_props")]
        static object PlaceProps(Args a)
        {
            Util.RequireLevel();
            string name = a.ReqStr("prefab");
            var items = a.List("positions");
            if (items == null || items.Count == 0) throw new McpError("'positions' must list [x, z] or [x, z, angle_deg]");
            var info = Threads.Main(() => Util.FindPrefab<PropInfo>(name));
            return Threads.Sim(() =>
            {
                var pm = Singleton<PropManager>.instance;
                var sm = Singleton<SimulationManager>.instance;
                var ids = new List<object>();
                foreach (var o in items)
                {
                    var p = Args.ToXZ(o, "positions");
                    float ang = 0f;
                    if (o is List<object> l && l.Count >= 3 && l[2] != null) ang = (float)Args.ToDouble(l[2], "angle") * Mathf.Deg2Rad;
                    p.y = Singleton<TerrainManager>.instance.SampleDetailHeight(p);
                    if (pm.CreateProp(out ushort id, ref sm.m_randomizer, info, p, ang, true)) ids.Add((int)id);
                }
                return (object)new Dictionary<string, object> { ["prefab"] = Util.PrefabName(info), ["created_ids"] = ids };
            });
        }

        // ------------------------------------------------------------------ terrain

        const int RawRes = TerrainManager.RAW_RESOLUTION; // 1080 cells, 1081 vertices
        const float RawCell = 16f;
        const float HalfSize = RawRes * RawCell * 0.5f; // 8640

        [Rpc("terrain")]
        static object Terrain(Args a)
        {
            Util.RequireLevel();
            string action = (a.Str("action", "sample") ?? "sample").ToLowerInvariant();
            if (action == "sample") return SampleTerrain(a);
            var shape = Shape.From(a.Obj("area"));
            float amount = a.Float("amount", 5f);
            float? height = a.OptFloat("height");
            bool soft = a.Bool("soft_edge", false);
            int iterations = Mathf.Clamp(a.Int("iterations", 2), 1, 20);

            return Threads.Sim(() =>
            {
                var tm = Singleton<TerrainManager>.instance;
                ushort[] raw = tm.RawHeights;
                ushort[] backup = tm.BackupHeights;
                int minX = Mathf.Clamp(Mathf.FloorToInt((shape.Min.x + HalfSize) / RawCell), 0, RawRes);
                int maxX = Mathf.Clamp(Mathf.CeilToInt((shape.Max.x + HalfSize) / RawCell), 0, RawRes);
                int minZ = Mathf.Clamp(Mathf.FloorToInt((shape.Min.y + HalfSize) / RawCell), 0, RawRes);
                int maxZ = Mathf.Clamp(Mathf.CeilToInt((shape.Max.y + HalfSize) / RawCell), 0, RawRes);
                float target = 0f;
                if (action == "flatten")
                {
                    if (height.HasValue) target = height.Value;
                    else
                    {
                        double sum = 0; int n = 0;
                        for (int z = minZ; z <= maxZ; z++)
                            for (int x = minX; x <= maxX; x++)
                                if (shape.Contains(x * RawCell - HalfSize, z * RawCell - HalfSize)) { sum += raw[z * (RawRes + 1) + x] / 64.0; n++; }
                        target = n > 0 ? (float)(sum / n) : 0f;
                    }
                }
                else if (action == "set")
                {
                    if (!height.HasValue) throw new McpError("action=set needs 'height' (meters above sea floor 0; typical sea level is ~40)");
                    target = height.Value;
                }
                else if (action != "raise" && action != "lower" && action != "smooth")
                {
                    throw new McpError("Unknown terrain action '" + action + "' (sample, raise, lower, set, flatten, smooth)");
                }

                int changed = 0;
                int w = maxX - minX + 1;
                var orig = new float[(maxZ - minZ + 1) * w];
                for (int z = minZ; z <= maxZ; z++)
                    for (int x = minX; x <= maxX; x++)
                        orig[(z - minZ) * w + x - minX] = raw[z * (RawRes + 1) + x] / 64f;

                float[] cur = (float[])orig.Clone();
                if (action == "smooth")
                {
                    for (int it = 0; it < iterations; it++)
                    {
                        var next = (float[])cur.Clone();
                        for (int z = minZ + 1; z < maxZ; z++)
                            for (int x = minX + 1; x < maxX; x++)
                            {
                                float s = 0;
                                for (int dz = -1; dz <= 1; dz++)
                                    for (int dx = -1; dx <= 1; dx++)
                                        s += cur[(z + dz - minZ) * w + x + dx - minX];
                                next[(z - minZ) * w + x - minX] = s / 9f;
                            }
                        cur = next;
                    }
                }

                for (int z = minZ; z <= maxZ; z++)
                {
                    for (int x = minX; x <= maxX; x++)
                    {
                        float wx = x * RawCell - HalfSize, wz = z * RawCell - HalfSize;
                        if (!shape.Contains(wx, wz)) continue;
                        int li = (z - minZ) * w + x - minX;
                        float h0 = orig[li];
                        float h;
                        switch (action)
                        {
                            case "raise": h = h0 + amount; break;
                            case "lower": h = h0 - amount; break;
                            case "smooth": h = cur[li]; break;
                            default: h = target; break;
                        }
                        if (soft && shape.Type == Shape.Kind.Circle)
                        {
                            float d = Vector2.Distance(new Vector2(wx, wz), shape.Center) / Mathf.Max(shape.Radius, 1f);
                            float weight = Mathf.SmoothStep(1f, 0f, Mathf.Clamp01((d - 0.5f) * 2f));
                            h = Mathf.Lerp(h0, h, weight);
                        }
                        ushort v = (ushort)Mathf.Clamp(Mathf.RoundToInt(h * 64f), 0, 65535);
                        int idx = z * (RawRes + 1) + x;
                        if (raw[idx] != v)
                        {
                            raw[idx] = v;
                            backup[idx] = v;
                            changed++;
                        }
                    }
                }
                if (changed > 0) TerrainModify.UpdateArea(minX - 2, minZ - 2, maxX + 2, maxZ + 2, true, false, false);
                return (object)new Dictionary<string, object> { ["action"] = action, ["area"] = shape.ToString(), ["vertices_changed"] = changed, ["target_height"] = action == "set" || action == "flatten" ? (object)Util.R(target, 2) : null };
            }, 60000);
        }

        static object SampleTerrain(Args a)
        {
            Shape shape = a.Has("area") ? Shape.From(a.Obj("area")) : null;
            if (shape == null && a.Has("points"))
            {
                var pts = a.List("points").Select(p => Args.ToXZ(p, "points")).ToList();
                return Threads.Main(() =>
                {
                    var tm = Singleton<TerrainManager>.instance;
                    return (object)pts.Select(p => (object)new Dictionary<string, object>
                    {
                        ["pos"] = Util.XZ(p),
                        ["height"] = Util.R(tm.SampleRawHeightSmooth(p), 2),
                        ["water_level"] = Util.R(tm.WaterLevel(VectorUtils.XZ(p)), 2),
                        ["has_water"] = tm.HasWater(VectorUtils.XZ(p)),
                    }).ToList();
                });
            }
            if (shape == null) throw new McpError("terrain sample needs 'area' or 'points'");
            float step = a.Float("step", 0f);
            float spanX = shape.Max.x - shape.Min.x, spanZ = shape.Max.y - shape.Min.y;
            if (step <= 0) step = Mathf.Max(16f, Mathf.Max(spanX, spanZ) / 24f);
            int nx = Mathf.FloorToInt(spanX / step) + 1, nz = Mathf.FloorToInt(spanZ / step) + 1;
            if (nx * nz > 4096) throw new McpError("Sample grid too large (" + nx + "x" + nz + "). Increase 'step'.");
            return Threads.Main(() =>
            {
                var tm = Singleton<TerrainManager>.instance;
                var heights = new List<object>();
                var water = new List<object>();
                float min = float.MaxValue, max = float.MinValue;
                int waterCells = 0;
                for (int iz = 0; iz < nz; iz++)
                {
                    var hr = new List<object>();
                    var wr = new List<object>();
                    for (int ix = 0; ix < nx; ix++)
                    {
                        float x = shape.Min.x + ix * step, z = shape.Min.y + iz * step;
                        var p = new Vector3(x, 0, z);
                        float h = tm.SampleRawHeightSmooth(p);
                        float wl = tm.WaterLevel(new Vector2(x, z));
                        float depth = Mathf.Max(0f, wl - h);
                        min = Mathf.Min(min, h); max = Mathf.Max(max, h);
                        if (depth > 0.5f) waterCells++;
                        hr.Add(Math.Round(h, 1));
                        wr.Add(Math.Round(depth, 1));
                    }
                    heights.Add(hr);
                    water.Add(wr);
                }
                return (object)new Dictionary<string, object>
                {
                    ["origin"] = new List<object> { shape.Min.x, shape.Min.y },
                    ["step"] = step,
                    ["columns_x"] = nx,
                    ["rows_z"] = nz,
                    ["min_height"] = Util.R(min, 1),
                    ["max_height"] = Util.R(max, 1),
                    ["water_cells"] = waterCells,
                    ["heights"] = heights,
                    ["water_depth"] = water,
                    ["layout"] = "heights[row_z][col_x]; x = origin[0] + col*step, z = origin[1] + row*step",
                };
            });
        }
    }
}
