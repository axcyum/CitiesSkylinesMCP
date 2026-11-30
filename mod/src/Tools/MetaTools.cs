using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using ColossalFramework;
using ColossalFramework.IO;
using ColossalFramework.Math;
using ColossalFramework.Packaging;
using ColossalFramework.UI;
using ICities;
using UnityEngine;

namespace CitiesSkylinesMCP
{
    /// <summary>Districts &amp; policies, unlocking, weather, disasters, info views, camera, screenshots, save / load.</summary>
    public static class MetaTools
    {
        // ------------------------------------------------------------------ districts & policies

        const int DistrictRes = 512;
        const float DistrictCell = 19.2f;

        public static object ListDistricts()
        {
            var dm = Singleton<DistrictManager>.instance;
            var list = new List<object>();
            var buf = dm.m_districts.m_buffer;
            for (int i = 0; i < buf.Length; i++)
            {
                if (i != 0 && (buf[i].m_flags & District.Flags.Created) == 0) continue;
                list.Add(new Dictionary<string, object>
                {
                    ["id"] = i,
                    ["name"] = i == 0 ? "(whole city)" : dm.GetDistrictName(i),
                    ["population"] = buf[i].m_populationData.m_finalCount,
                    ["name_location"] = i == 0 ? null : Util.XZ(buf[i].m_nameLocation),
                    ["policies"] = PoliciesOf(dm, (byte)i),
                });
            }
            return new Dictionary<string, object> { ["districts"] = list };
        }

        static List<object> PoliciesOf(DistrictManager dm, byte district)
        {
            var list = new List<object>();
            foreach (DistrictPolicies.Policies p in Enum.GetValues(typeof(DistrictPolicies.Policies)))
            {
                try
                {
                    bool set = district == 0 ? dm.IsCityPolicySet(p) : dm.IsDistrictPolicySet(p, district);
                    if (set) list.Add(p.ToString());
                }
                catch { }
            }
            return list;
        }

        static void PaintCells(Shape shape, byte district, out int cells, out int minX, out int minZ, out int maxX, out int maxZ)
        {
            var dm = Singleton<DistrictManager>.instance;
            minX = Mathf.Clamp(Mathf.FloorToInt(shape.Min.x / DistrictCell + DistrictRes / 2), 0, DistrictRes - 1);
            maxX = Mathf.Clamp(Mathf.CeilToInt(shape.Max.x / DistrictCell + DistrictRes / 2), 0, DistrictRes - 1);
            minZ = Mathf.Clamp(Mathf.FloorToInt(shape.Min.y / DistrictCell + DistrictRes / 2), 0, DistrictRes - 1);
            maxZ = Mathf.Clamp(Mathf.CeilToInt(shape.Max.y / DistrictCell + DistrictRes / 2), 0, DistrictRes - 1);
            cells = 0;
            for (int z = minZ; z <= maxZ; z++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    float wx = (x - DistrictRes / 2 + 0.5f) * DistrictCell;
                    float wz = (z - DistrictRes / 2 + 0.5f) * DistrictCell;
                    if (!shape.Contains(wx, wz)) continue;
                    var cell = new DistrictManager.Cell { m_district1 = district, m_alpha1 = 255 };
                    dm.ModifyCell(x, z, cell);
                    cells++;
                }
            }
        }

        [Rpc("districts")]
        static object Districts(Args a)
        {
            Util.RequireLevel();
            string action = (a.Str("action", "list") ?? "list").ToLowerInvariant();
            switch (action)
            {
                case "list":
                    return Threads.Main(() => ListDistricts());
                case "list_policies":
                    return Threads.Main(() =>
                    {
                        var all = new List<object>();
                        foreach (DistrictPolicies.Policies p in Enum.GetValues(typeof(DistrictPolicies.Policies)))
                        {
                            bool unlocked = false;
                            try { unlocked = ToolsModifierControl.IsUnlocked(p); } catch { }
                            all.Add(new Dictionary<string, object> { ["name"] = p.ToString(), ["unlocked"] = unlocked });
                        }
                        return (object)new Dictionary<string, object> { ["policies"] = all };
                    });
                case "create":
                case "paint":
                case "erase":
                {
                    var shape = Shape.From(a.Obj("area"));
                    string name = a.Str("name");
                    int existing = a.Int("district", 0);
                    return Threads.Sim(() =>
                    {
                        var dm = Singleton<DistrictManager>.instance;
                        byte d;
                        if (action == "erase") d = 0;
                        else if (action == "create")
                        {
                            if (!dm.CreateDistrict(out d)) throw new McpError("Could not create a district (limit 127 reached?)");
                        }
                        else
                        {
                            d = (byte)existing;
                            if (d == 0 || (dm.m_districts.m_buffer[d].m_flags & District.Flags.Created) == 0) throw new McpError("paint needs an existing 'district' id");
                        }
                        PaintCells(shape, d, out int cells, out int minX, out int minZ, out int maxX, out int maxZ);
                        dm.AreaModified(minX, minZ, maxX, maxZ, true);
                        // release districts that lost all their cells
                        for (int i = 1; i < 128; i++)
                            if (dm.m_districts.m_buffer[i].m_flags != District.Flags.None && dm.m_districts.m_buffer[i].m_totalAlpha == 0)
                                dm.ReleaseDistrict((byte)i);
                        if (d != 0 && !string.IsNullOrEmpty(name)) Threads.Drain(dm.SetDistrictName(d, name));
                        dm.NamesModified();
                        return (object)new Dictionary<string, object> { ["district"] = (int)d, ["cells_painted"] = cells, ["name"] = d != 0 ? dm.GetDistrictName(d) : null };
                    });
                }
                case "rename":
                {
                    byte d = (byte)a.ReqInt("district");
                    string name = a.ReqStr("name");
                    return Threads.Sim(() =>
                    {
                        var dm = Singleton<DistrictManager>.instance;
                        Threads.Drain(dm.SetDistrictName(d, name));
                        return (object)new Dictionary<string, object> { ["district"] = (int)d, ["name"] = dm.GetDistrictName(d) };
                    });
                }
                case "delete":
                {
                    byte d = (byte)a.ReqInt("district");
                    if (d == 0) throw new McpError("District 0 is the whole city and cannot be deleted");
                    return Threads.Sim(() =>
                    {
                        var dm = Singleton<DistrictManager>.instance;
                        int cells = 0;
                        for (int z = 0; z < DistrictRes; z++)
                            for (int x = 0; x < DistrictRes; x++)
                            {
                                var c = dm.m_districtGrid[z * DistrictRes + x];
                                if (c.m_district1 == d || c.m_district2 == d || c.m_district3 == d || c.m_district4 == d)
                                {
                                    dm.ModifyCell(x, z, new DistrictManager.Cell { m_district1 = 0, m_alpha1 = 255 });
                                    cells++;
                                }
                            }
                        dm.AreaModified(0, 0, DistrictRes - 1, DistrictRes - 1, true);
                        if ((dm.m_districts.m_buffer[d].m_flags & District.Flags.Created) != 0) dm.ReleaseDistrict(d);
                        dm.NamesModified();
                        return (object)new Dictionary<string, object> { ["deleted"] = (int)d, ["cells_cleared"] = cells };
                    });
                }
                case "set_policy":
                case "unset_policy":
                {
                    var policy = Util.ParseEnum<DistrictPolicies.Policies>(a.ReqStr("policy"));
                    byte d = (byte)a.Int("district", 0);
                    bool set = action == "set_policy";
                    return Threads.Sim(() =>
                    {
                        var dm = Singleton<DistrictManager>.instance;
                        if (d == 0)
                        {
                            if (set) dm.SetCityPolicy(policy); else dm.UnsetCityPolicy(policy);
                        }
                        else
                        {
                            if (set) dm.SetDistrictPolicy(policy, d); else dm.UnsetDistrictPolicy(policy, d);
                        }
                        return (object)new Dictionary<string, object> { ["district"] = (int)d, ["policy"] = policy.ToString(), ["active_policies"] = PoliciesOf(dm, d) };
                    });
                }
                default:
                    throw new McpError("Unknown districts action '" + action + "' (list, list_policies, create, paint, erase, rename, delete, set_policy, unset_policy)");
            }
        }

        // ------------------------------------------------------------------ unlocking

        [Rpc("unlock")]
        static object Unlock(Args a)
        {
            Util.RequireGame();
            string milestones = (a.Str("milestones", "none") ?? "none").ToLowerInvariant();
            object tiles = a.Raw("tiles");
            int? maxTiles = a.OptInt("max_tiles");
            return Threads.Sim(() =>
            {
                var r = new Dictionary<string, object>();
                var um = Singleton<UnlockManager>.instance;
                if (milestones == "progression" || milestones == "all")
                {
                    um.UnlockAllProgressionMilestones();
                    r["progression_milestones"] = "unlocked";
                }
                if (milestones == "all")
                {
                    um.UnlockAllMonumentMilestones();
                    um.UnlockAllWonderMilestones();
                    r["monument_and_wonder_milestones"] = "unlocked";
                }
                var gam = Singleton<GameAreaManager>.instance;
                if (maxTiles.HasValue)
                {
                    gam.m_maxAreaCount = Mathf.Clamp(maxTiles.Value, 1, 25);
                    r["max_tiles"] = gam.MaxAreaCount;
                }
                if (tiles != null)
                {
                    var unlocked = new List<object>();
                    if (tiles is List<object> list)
                    {
                        foreach (var t in list)
                        {
                            var l = t as List<object>;
                            if (l == null || l.Count < 2) throw new McpError("tiles must be a count, \"all\" or a list of [col, row] (0..4) pairs");
                            int x = (int)Args.ToDouble(l[0], "tiles"), z = (int)Args.ToDouble(l[1], "tiles");
                            if (gam.CanUnlock(x, z) && gam.UnlockArea(z * 5 + x)) unlocked.Add(new List<object> { x, z });
                        }
                    }
                    else
                    {
                        int want = tiles is string s && s.ToLowerInvariant() == "all" ? 25 : (int)Args.ToDouble(tiles, "tiles");
                        for (int n = 0; n < want; n++)
                        {
                            int bestX = -1, bestZ = -1;
                            float bestD = float.MaxValue;
                            for (int z = 0; z < 5; z++)
                                for (int x = 0; x < 5; x++)
                                {
                                    if (!gam.CanUnlock(x, z)) continue;
                                    float d = (x - 2) * (x - 2) + (z - 2) * (z - 2);
                                    if (d < bestD) { bestD = d; bestX = x; bestZ = z; }
                                }
                            if (bestX < 0) break;
                            if (!gam.UnlockArea(bestZ * 5 + bestX)) break;
                            unlocked.Add(new List<object> { bestX, bestZ });
                        }
                    }
                    r["tiles_unlocked_now"] = unlocked;
                    r["tiles_total"] = gam.m_areaCount;
                    r["tiles_max"] = gam.MaxAreaCount;
                    if (unlocked.Count == 0) r["hint"] = "No tile could be unlocked. Tiles must be adjacent to an owned tile, the count must be below max_tiles (default 9, up to 25 with max_tiles=25) and the matching milestone must be reached (unlock milestones='progression').";
                }
                var grid = new List<object>();
                for (int z = 0; z < 5; z++)
                {
                    var row = new List<object>();
                    for (int x = 0; x < 5; x++) row.Add(gam.IsUnlocked(x, z) ? 1 : 0);
                    grid.Add(row);
                }
                r["tile_grid"] = grid;
                r["tile_grid_layout"] = "tile_grid[row][col]; tile (col,row) covers x in [(col-2.5)*1920, (col-1.5)*1920], z in [(row-2.5)*1920, (row-1.5)*1920]; centre tile is (2,2)";
                return (object)r;
            });
        }

        // ------------------------------------------------------------------ weather

        [Rpc("weather")]
        static object Weather(Args a)
        {
            Util.RequireLevel();
            return Threads.Sim(() =>
            {
                var wm = Singleton<WeatherManager>.instance;
                if (a.Has("enabled")) wm.m_enableWeather = a.Bool("enabled");
                if (a.Has("rain")) { wm.m_targetRain = wm.m_currentRain = Mathf.Clamp01(a.Float("rain")); }
                if (a.Has("fog")) { wm.m_targetFog = wm.m_currentFog = Mathf.Clamp01(a.Float("fog")); }
                if (a.Has("cloud")) { wm.m_targetCloud = wm.m_currentCloud = Mathf.Clamp01(a.Float("cloud")); }
                if (a.Has("temperature")) { wm.m_targetTemperature = wm.m_currentTemperature = a.Float("temperature"); }
                if (a.Has("northern_lights")) { wm.m_targetNorthernLights = wm.m_currentNorthernLights = Mathf.Clamp01(a.Float("northern_lights")); }
                if (a.Has("rainbow")) { wm.m_targetRainbow = wm.m_currentRainbow = Mathf.Clamp01(a.Float("rainbow")); }
                if (a.Has("rain") || a.Has("fog") || a.Has("cloud")) wm.m_forceWeatherOn = 1f;
                if (a.Bool("lightning", false)) wm.QueueLightningStrike(0u);
                return (object)new Dictionary<string, object>
                {
                    ["weather_enabled"] = wm.m_enableWeather,
                    ["rain"] = Util.R(wm.m_currentRain, 2),
                    ["fog"] = Util.R(wm.m_currentFog, 2),
                    ["cloud"] = Util.R(wm.m_currentCloud, 2),
                    ["temperature"] = Util.R(wm.m_currentTemperature, 1),
                    ["northern_lights"] = Util.R(wm.m_currentNorthernLights, 2),
                    ["rainbow"] = Util.R(wm.m_currentRainbow, 2),
                    ["note"] = "The weather simulation may change rain/fog again later unless weather is disabled.",
                };
            });
        }

        // ------------------------------------------------------------------ disasters

        [Rpc("disaster")]
        static object Disaster(Args a)
        {
            Util.RequireLevel();
            string action = (a.Str("action", "trigger") ?? "trigger").ToLowerInvariant();
            if (action == "list")
            {
                return Threads.Main(() => (object)Util.LoadedPrefabs<DisasterInfo>()
                    .Select(d => (object)new Dictionary<string, object> { ["name"] = Util.PrefabName(d), ["ai"] = (object)d.m_disasterAI != null ? d.m_disasterAI.GetType().Name : null }).ToList());
            }
            if (action == "active")
            {
                return Threads.Main(() =>
                {
                    var dm = Singleton<DisasterManager>.instance;
                    var list = new List<object>();
                    for (int i = 1; i < dm.m_disasters.m_size; i++)
                    {
                        var d = dm.m_disasters.m_buffer[i];
                        if ((d.m_flags & DisasterData.Flags.Created) == 0) continue;
                        list.Add(new Dictionary<string, object> { ["id"] = i, ["type"] = Util.PrefabName(d.Info), ["pos"] = Util.XZ(d.m_targetPosition), ["intensity"] = d.m_intensity, ["flags"] = d.m_flags.ToString() });
                    }
                    return (object)list;
                });
            }
            if (action != "trigger") throw new McpError("Unknown disaster action (list, active, trigger)");
            if (!Singleton<LoadingManager>.instance.SupportsExpansion(Expansion.NaturalDisasters))
                throw new McpError("Disasters need the Natural Disasters DLC");
            string type = a.ReqStr("type");
            Vector3 pos = a.XZ("position");
            int intensity = Mathf.Clamp(a.Int("intensity", 55), 1, 100);
            float angle = a.Float("angle", 0f) * Mathf.Deg2Rad;
            var info = Threads.Main(() => Util.FindPrefab<DisasterInfo>(type));
            return Threads.Sim(() =>
            {
                var dm = Singleton<DisasterManager>.instance;
                if (!dm.CreateDisaster(out ushort id, info)) throw new McpError("Could not create disaster (limit?)");
                Vector3 target = Util.OnGround(pos);
                if (McpRuntime.ModeName == "Game") info.m_disasterAI.ClampDisasterTarget(ref target);
                dm.m_disasters.m_buffer[id].m_targetPosition = target;
                dm.m_disasters.m_buffer[id].m_angle = angle;
                dm.m_disasters.m_buffer[id].m_flags |= DisasterData.Flags.SelfTrigger;
                dm.m_disasters.m_buffer[id].m_intensity = (byte)intensity;
                info.m_disasterAI.StartNow(id, ref dm.m_disasters.m_buffer[id]);
                info.m_lastSpawnFrame = Singleton<SimulationManager>.instance.m_currentFrameIndex;
                return (object)new Dictionary<string, object> { ["id"] = (int)id, ["type"] = Util.PrefabName(info), ["target"] = Util.XZ(target), ["intensity"] = intensity };
            });
        }

        // ------------------------------------------------------------------ info views

        [Rpc("info_view")]
        static object InfoView(Args a)
        {
            Util.RequireLevel();
            string modeName = a.Str("mode", "None");
            var mode = Util.ParseEnum<InfoManager.InfoMode>(modeName);
            var sub = a.Has("sub_mode") ? Util.ParseEnum<InfoManager.SubInfoMode>(a.Str("sub_mode")) : InfoManager.SubInfoMode.Default;
            Threads.Main(() => Singleton<InfoManager>.instance.SetCurrentMode(mode, sub));
            Thread.Sleep(150); // the info manager applies the mode on the next frames
            return Threads.Main(() =>
            {
                return (object)new Dictionary<string, object>
                {
                    ["mode"] = Singleton<InfoManager>.instance.CurrentMode.ToString(),
                    ["sub_mode"] = Singleton<InfoManager>.instance.CurrentSubMode.ToString(),
                };
            });
        }

        // ------------------------------------------------------------------ camera & screenshots

        static CameraController Cam()
        {
            var c = ToolsModifierControl.cameraController;
            if (c == null) c = UnityEngine.Object.FindObjectOfType<CameraController>();
            if (c == null) throw new McpError("Camera controller not found");
            return c;
        }

        static Dictionary<string, object> CameraState(CameraController c)
        {
            return new Dictionary<string, object>
            {
                ["target"] = Util.XZ(c.m_targetPosition),
                ["distance"] = Util.R(c.m_targetSize, 1),
                ["yaw_deg"] = Util.R(c.m_targetAngle.x, 1),
                ["pitch_deg"] = Util.R(c.m_targetAngle.y, 1),
                ["max_distance"] = c.m_maxDistance,
                ["camera_world_position"] = Util.XYZ(c.transform.position),
            };
        }

        static Vector3? ObjectPosition(Args t)
        {
            string type = t.ReqStr("type").ToLowerInvariant();
            int id = t.ReqInt("id");
            switch (type)
            {
                case "building": return Singleton<BuildingManager>.instance.m_buildings.m_buffer[id].m_position;
                case "segment": return Singleton<NetManager>.instance.m_segments.m_buffer[id].m_middlePosition;
                case "node": return Singleton<NetManager>.instance.m_nodes.m_buffer[id].m_position;
                case "vehicle": return Singleton<VehicleManager>.instance.m_vehicles.m_buffer[id].GetLastFramePosition();
                case "district": return Singleton<DistrictManager>.instance.m_districts.m_buffer[id].m_nameLocation;
                default: throw new McpError("Unknown target type (building, segment, node, vehicle, district)");
            }
        }

        static readonly string[] CameraVelocityFields = { "m_velocity", "m_angleVelocity", "m_zoomVelocity" };

        /// <summary>Stops camera momentum (e.g. from edge scrolling when the mouse rests at the window border).</summary>
        static void StopCameraMotion(CameraController c)
        {
            foreach (var name in CameraVelocityFields)
            {
                var f = typeof(CameraController).GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                if (f == null) continue;
                if (f.FieldType == typeof(Vector3)) f.SetValue(c, Vector3.zero);
                else if (f.FieldType == typeof(Vector2)) f.SetValue(c, Vector2.zero);
                else if (f.FieldType == typeof(float)) f.SetValue(c, 0f);
            }
        }

        /// <summary>Applies camera parameters. Must run on the main thread.</summary>
        static void ApplyCamera(Args a, bool forceInstant = false)
        {
            var c = Cam();
            if (a.Has("max_distance")) c.m_maxDistance = Mathf.Clamp(a.Float("max_distance"), 100f, 12000f);
            Vector3? pos = null;
            if (a.Has("position")) pos = a.XZ("position");
            if (a.Has("follow")) pos = ObjectPosition(a.Obj("follow"));
            if (pos.HasValue)
            {
                var p = pos.Value;
                c.m_targetPosition = new Vector3(p.x, Util.TerrainHeight(p.x, p.z), p.z);
            }
            if (a.Has("distance")) c.m_targetSize = Mathf.Clamp(a.Float("distance"), c.m_minDistance, c.m_maxDistance);
            var angle = c.m_targetAngle;
            if (a.Has("yaw")) angle.x = a.Float("yaw");
            if (a.Has("pitch")) angle.y = Mathf.Clamp(a.Float("pitch"), -10f, 90f);
            c.m_targetAngle = angle;
            if (forceInstant || a.Bool("instant", false))
            {
                c.m_currentPosition = c.m_targetPosition;
                c.m_currentSize = c.m_targetSize;
                c.m_currentAngle = c.m_targetAngle;
                StopCameraMotion(c);
            }
        }

        [Rpc("camera")]
        static object CameraTool(Args a)
        {
            Util.RequireLevel();
            return Threads.Main(() =>
            {
                ApplyCamera(a);
                return (object)CameraState(Cam());
            });
        }

        [Rpc("screenshot")]
        static object Screenshot(Args a)
        {
            int maxWidth = Mathf.Clamp(a.Int("max_width", 1280), 160, 3840);
            int quality = Mathf.Clamp(a.Int("quality", 75), 10, 100);
            bool png = (a.Str("format", "jpg") ?? "jpg").ToLowerInvariant() == "png";
            bool hideUi = a.Bool("hide_ui", false);
            int delayMs = Mathf.Clamp(a.Int("delay_ms", 0), 0, 20000);
            string savePath = a.Str("save_path");
            Args cam = a.Obj("camera");

            if (cam != null) Util.RequireLevel();
            if (delayMs > 0) Thread.Sleep(delayMs);

            // Camera moves for screenshots are instant and re-applied for a few frames, so edge scrolling
            // (mouse resting at the window border while the game is in the background) cannot drift the view.
            Action reapply = cam == null ? (Action)null : () => ApplyCamera(cam, true);
            if (hideUi && !Util.LevelLoaded) hideUi = false;
            var result = (object[])Threads.Coroutine(job => Capture(job, maxWidth, quality, png, hideUi, reapply), 30000);
            var bytes = (byte[])result[0];
            int w = (int)result[1], h = (int)result[2];
            string mime = png ? "image/png" : "image/jpeg";
            if (string.IsNullOrEmpty(savePath))
            {
                var dir = Path.Combine(McpRuntime.DataDir, "screenshots");
                Directory.CreateDirectory(dir);
                savePath = Path.Combine(dir, "shot_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + (png ? ".png" : ".jpg"));
            }
            try { File.WriteAllBytes(savePath, bytes); } catch (Exception e) { savePath = "(not saved: " + e.Message + ")"; }
            var r = new Dictionary<string, object>
            {
                ["width"] = w,
                ["height"] = h,
                ["bytes"] = bytes.Length,
                ["saved_to"] = savePath,
                ["_images"] = new List<object> { new Dictionary<string, object> { ["data"] = Convert.ToBase64String(bytes), ["mimeType"] = mime } },
            };
            if (Util.LevelLoaded) r["camera"] = Threads.Main(() => (object)CameraState(Cam()));
            return r;
        }

        static IEnumerator Capture(Job job, int maxWidth, int quality, bool png, bool hideUi, Action reapplyCamera)
        {
            // hide_ui uses the game's free camera mode, which hides the UI, notifications, borders and names.
            CameraController camCtl = hideUi ? Cam() : null;
            bool prevFree = camCtl != null && camCtl.m_freeCamera;
            if (camCtl != null) camCtl.m_freeCamera = true;
            int settleFrames = reapplyCamera != null || hideUi ? 4 : 0;
            for (int i = 0; i < settleFrames; i++)
            {
                if (reapplyCamera != null)
                {
                    try { reapplyCamera(); }
                    catch (Exception e) { job.Fail(e); if (camCtl != null) camCtl.m_freeCamera = prevFree; yield break; }
                }
                yield return null;
            }
            if (reapplyCamera != null) reapplyCamera();
            yield return new WaitForEndOfFrame();
            Texture2D shot = null, small = null;
            try
            {
                int sw = Screen.width, sh = Screen.height;
                shot = new Texture2D(sw, sh, TextureFormat.RGB24, false);
                shot.ReadPixels(new Rect(0, 0, sw, sh), 0, 0);
                shot.Apply();
                Texture2D final = shot;
                if (sw > maxWidth)
                {
                    int tw = maxWidth;
                    int th = Mathf.Max(1, Mathf.RoundToInt(sh * (tw / (float)sw)));
                    var rt = RenderTexture.GetTemporary(tw, th, 0);
                    var prev = RenderTexture.active;
                    Graphics.Blit(shot, rt);
                    RenderTexture.active = rt;
                    small = new Texture2D(tw, th, TextureFormat.RGB24, false);
                    small.ReadPixels(new Rect(0, 0, tw, th), 0, 0);
                    small.Apply();
                    RenderTexture.active = prev;
                    RenderTexture.ReleaseTemporary(rt);
                    final = small;
                }
                byte[] bytes = png ? final.EncodeToPNG() : final.EncodeToJPG(quality);
                job.Complete(new object[] { bytes, final.width, final.height });
            }
            catch (Exception e)
            {
                job.Fail(e);
            }
            finally
            {
                if (shot != null) UnityEngine.Object.Destroy(shot);
                if (small != null) UnityEngine.Object.Destroy(small);
                if (camCtl != null) camCtl.m_freeCamera = prevFree;
            }
        }

        // ------------------------------------------------------------------ saves, maps, loading

        static IEnumerable<KeyValuePair<Package.Asset, SaveGameMetaData>> Saves()
        {
            foreach (var asset in PackageManager.FilterAssets(UserAssetType.SaveGameMetaData))
            {
                if (asset == null || !asset.isEnabled) continue;
                SaveGameMetaData meta = null;
                try { meta = asset.Instantiate<SaveGameMetaData>(); } catch { }
                if (meta != null) yield return new KeyValuePair<Package.Asset, SaveGameMetaData>(asset, meta);
            }
        }

        static IEnumerable<KeyValuePair<Package.Asset, MapMetaData>> Maps()
        {
            foreach (var asset in PackageManager.FilterAssets(UserAssetType.MapMetaData))
            {
                if (asset == null || !asset.isEnabled) continue;
                MapMetaData meta = null;
                try { meta = asset.Instantiate<MapMetaData>(); } catch { }
                if (meta != null && meta.isPublished) yield return new KeyValuePair<Package.Asset, MapMetaData>(asset, meta);
            }
        }

        [Rpc("game")]
        static object Game(Args a)
        {
            string action = (a.ReqStr("action") ?? "").ToLowerInvariant();
            switch (action)
            {
                case "list_saves":
                    return Threads.Main(() => (object)Saves()
                        .OrderByDescending(kv => kv.Value.timeStamp)
                        .Select(kv => (object)new Dictionary<string, object>
                        {
                            ["name"] = kv.Key.name,
                            ["city_name"] = kv.Value.cityName,
                            ["saved"] = kv.Value.timeStamp.ToString("yyyy-MM-dd HH:mm"),
                            ["population"] = kv.Value.population,
                            ["cash"] = kv.Value.cash,
                            ["environment"] = kv.Value.environment,
                            ["path"] = kv.Key.package != null ? kv.Key.package.packagePath : null,
                        }).ToList());
                case "list_maps":
                    return Threads.Main(() => (object)Maps()
                        .Select(kv => (object)new Dictionary<string, object>
                        {
                            ["name"] = kv.Value.mapName,
                            ["asset"] = kv.Key.name,
                            ["environment"] = kv.Value.environment,
                            ["builtin"] = kv.Key.package != null && kv.Value.IsBuiltinMap(kv.Key.package.packagePath),
                            ["buildable_area_percent"] = kv.Value.buildableArea,
                            ["highway_connections"] = kv.Value.incomingRoads + "/" + kv.Value.outgoingRoads,
                            ["train_connections"] = kv.Value.incomingTrainTracks,
                            ["ship_connections"] = kv.Value.incomingShipPath,
                            ["plane_connections"] = kv.Value.incomingPlanePath,
                        }).OrderBy(o => (string)((Dictionary<string, object>)o)["name"]).ToList());
                case "load":
                {
                    string name = a.ReqStr("name");
                    return Threads.Main(() =>
                    {
                        var lm = Singleton<LoadingManager>.instance;
                        if (lm.m_currentlyLoading) throw new McpError("Already loading");
                        if (SavePanel.isSaving) throw new McpError("A save is in progress");
                        var saves = Saves().ToList();
                        var hit = saves.FirstOrDefault(kv => string.Equals(kv.Key.name, name, StringComparison.OrdinalIgnoreCase));
                        if (hit.Key == null) hit = saves.FirstOrDefault(kv => string.Equals(kv.Value.cityName, name, StringComparison.OrdinalIgnoreCase));
                        if (hit.Key == null && name == "latest") hit = saves.OrderByDescending(kv => kv.Value.timeStamp).FirstOrDefault();
                        if (hit.Key == null) throw new McpError("Save '" + name + "' not found. Use action=list_saves.");
                        var meta = hit.Value;
                        var sim = new SimulationMetaData
                        {
                            m_CityName = meta.cityName,
                            m_updateMode = SimulationManager.UpdateMode.LoadGame,
                        };
                        if (hit.Key.package != null && hit.Key.package.GetPublishedFileID() != ColossalFramework.PlatformServices.PublishedFileId.invalid)
                            sim.m_disableAchievements = SimulationMetaData.MetaBool.True;
                        if (meta.mapThemeRef != null)
                        {
                            var theme = PackageManager.FindAssetByName(meta.mapThemeRef, UserAssetType.MapThemeMetaData);
                            if (theme != null)
                            {
                                sim.m_MapThemeMetaData = theme.Instantiate<MapThemeMetaData>();
                                sim.m_MapThemeMetaData.SetSelfRef(theme);
                            }
                        }
                        SavePanel.lastLoadedName = hit.Key.name;
                        lm.LoadLevel(meta.assetRef, "Game", "InGame", sim);
                        return (object)new Dictionary<string, object> { ["loading"] = hit.Key.name, ["city_name"] = meta.cityName, ["hint"] = "Loading takes a while; poll get_status until level_loaded is true." };
                    });
                }
                case "new_game":
                {
                    string mapName = a.ReqStr("map");
                    string cityName = a.Str("city_name", "MCP City");
                    bool invert = a.Bool("left_hand_traffic", false);
                    return Threads.Main(() =>
                    {
                        var lm = Singleton<LoadingManager>.instance;
                        if (lm.m_currentlyLoading) throw new McpError("Already loading");
                        var maps = Maps().ToList();
                        var hit = maps.FirstOrDefault(kv => string.Equals(kv.Value.mapName, mapName, StringComparison.OrdinalIgnoreCase));
                        if (hit.Key == null) hit = maps.FirstOrDefault(kv => string.Equals(kv.Key.name, mapName, StringComparison.OrdinalIgnoreCase));
                        if (hit.Key == null)
                        {
                            var partial = maps.Where(kv => kv.Value.mapName.IndexOf(mapName, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                            if (partial.Count == 1) hit = partial[0];
                        }
                        if (hit.Key == null) throw new McpError("Map '" + mapName + "' not found. Use action=list_maps.");
                        var meta = hit.Value;
                        var sim = new SimulationMetaData
                        {
                            m_CityName = cityName,
                            m_gameInstanceIdentifier = Guid.NewGuid().ToString(),
                            m_invertTraffic = invert ? SimulationMetaData.MetaBool.True : SimulationMetaData.MetaBool.False,
                            m_disableAchievements = SimulationMetaData.MetaBool.False,
                            m_startingDateTime = DateTime.Now,
                            m_currentDateTime = DateTime.Now,
                            m_newGameAppVersion = DataLocation.productVersion,
                            m_updateMode = SimulationManager.UpdateMode.NewGameFromMap,
                            m_MapName = meta.mapName,
                        };
                        if (meta.mapThemeRef != null)
                        {
                            var theme = PackageManager.FindAssetByName(meta.mapThemeRef, UserAssetType.MapThemeMetaData);
                            if (theme != null)
                            {
                                sim.m_MapThemeMetaData = theme.Instantiate<MapThemeMetaData>();
                                sim.m_MapThemeMetaData.SetSelfRef(theme);
                            }
                        }
                        lm.LoadLevel(meta.assetRef, "Game", "InGame", sim);
                        return (object)new Dictionary<string, object> { ["starting_new_game_on"] = meta.mapName, ["city_name"] = cityName, ["hint"] = "Loading takes a while; poll get_status until level_loaded is true." };
                    });
                }
                case "save":
                {
                    Util.RequireGame();
                    string name = a.ReqStr("name");
                    foreach (char ch in Path.GetInvalidFileNameChars())
                        if (name.IndexOf(ch) >= 0) throw new McpError("Invalid character in save name");
                    bool started = Threads.Main(() =>
                    {
                        var panel = UIView.library.Get<SavePanel>("SavePanel");
                        if (panel == null) throw new McpError("SavePanel not available");
                        return panel.SaveGame(name);
                    });
                    if (!started) throw new McpError("Save could not start (another save in progress?)");
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    Thread.Sleep(300);
                    while (Threads.Main(() => SavePanel.isSaving) && sw.ElapsedMilliseconds < 120000) Thread.Sleep(250);
                    return new Dictionary<string, object> { ["saved"] = name, ["seconds"] = Util.R(sw.ElapsedMilliseconds / 1000.0, 1), ["folder"] = DataLocation.saveLocation };
                }
                case "main_menu":
                    return Threads.Main(() =>
                    {
                        Singleton<LoadingManager>.instance.UnloadLevel();
                        return (object)new Dictionary<string, object> { ["unloading"] = true };
                    });
                case "quit":
                    if (!a.Bool("confirm", false)) throw new McpError("Pass confirm=true to quit the game (unsaved progress is lost)");
                    return Threads.Main(() =>
                    {
                        Singleton<LoadingManager>.instance.QuitApplication();
                        return (object)new Dictionary<string, object> { ["quitting"] = true };
                    });
                default:
                    throw new McpError("Unknown game action '" + action + "' (list_saves, list_maps, load, new_game, save, main_menu, quit)");
            }
        }
    }
}
