using System;
using System.IO;
using ColossalFramework;
using ColossalFramework.IO;
using ColossalFramework.Plugins;
using ColossalFramework.UI;
using ICities;
using UnityEngine;

namespace CitiesSkylinesMCP
{
    public class CitiesSkylinesMcpMod : IUserMod
    {
        public CitiesSkylinesMcpMod()
        {
            // The game instantiates every mod class (even disabled ones). Use that to enable this mod
            // once right after installation, so the user does not have to tick it in the Content Manager.
            AutoEnabler.Schedule();
        }

        public string Name => "Cities Skylines MCP";

        public string Description => "Lets AI agents (Claude etc.) control the game through the Model Context Protocol. Local only (127.0.0.1).";

        public void OnEnabled()
        {
            McpRuntime.Start();
        }

        public void OnDisabled()
        {
            McpRuntime.Stop();
        }

        public void OnSettingsUI(UIHelperBase helper)
        {
            var group = helper.AddGroup("Cities Skylines MCP v" + McpRuntime.Version);
            string status = McpRuntime.Running
                ? "Listening on http://127.0.0.1:" + McpRuntime.Port
                : "Not running" + (McpRuntime.LastError != null ? " (" + McpRuntime.LastError + ")" : "");
            group.AddTextfield("Status", status, _ => { }, _ => { });
            group.AddTextfield("Data folder (token / connection info)", McpRuntime.DataDir ?? "", _ => { }, _ => { });
            group.AddButton("Restart MCP server", () =>
            {
                McpRuntime.Restart();
                Debug.Log("[CitiesSkylinesMCP] restarted, port " + McpRuntime.Port);
            });
        }
    }

    /// <summary>
    /// Enables the mod exactly once after the first installation (marker file in the data folder).
    /// Afterwards the user's choice in the Content Manager is respected.
    /// </summary>
    public class AutoEnabler : MonoBehaviour
    {
        static bool scheduled;
        int frames;

        static string MarkerPath => Path.Combine(Path.Combine(DataLocation.localApplicationData, "CitiesSkylinesMCP"), "auto-enabled.txt");

        public static void Schedule()
        {
            if (scheduled) return;
            scheduled = true;
            try
            {
                if (File.Exists(MarkerPath)) return;
                var go = new GameObject("CitiesSkylinesMCP-AutoEnable");
                DontDestroyOnLoad(go);
                go.AddComponent<AutoEnabler>();
            }
            catch (Exception e)
            {
                Debug.LogWarning("[CitiesSkylinesMCP] auto-enable scheduling failed: " + e.Message);
            }
        }

        void Update()
        {
            if (++frames < 3) return; // let the plugin manager finish loading
            try
            {
                var asm = typeof(AutoEnabler).Assembly;
                foreach (var plugin in Singleton<PluginManager>.instance.GetPluginsInfo())
                {
                    if (!plugin.ContainsAssembly(asm)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(MarkerPath));
                    File.WriteAllText(MarkerPath, "Auto-enabled on " + DateTime.Now.ToString("s") + ". Delete this file to auto-enable again after reinstalling.");
                    if (!plugin.isEnabled)
                    {
                        plugin.isEnabled = true;
                        Debug.Log("[CitiesSkylinesMCP] Enabled automatically after installation.");
                    }
                    break;
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[CitiesSkylinesMCP] auto-enable failed: " + e.Message);
            }
            Destroy(gameObject);
        }
    }

    /// <summary>Unloads and loads this mod again a few frames later (after the HTTP response went out).</summary>
    public class ModReloader : MonoBehaviour
    {
        public string ModPath;
        int frames;

        void Update()
        {
            if (++frames < 5) return;
            try
            {
                var pm = Singleton<PluginManager>.instance;
                var t = typeof(PluginManager);
                const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                t.GetMethod("OnPluginFolderRemoved", flags).Invoke(pm, new object[] { ModPath });
                t.GetMethod("OnPluginAdded", flags).Invoke(pm, new object[] { ModPath });
                Debug.Log("[CitiesSkylinesMCP] Mod reloaded from " + ModPath);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
            Destroy(gameObject);
        }
    }

    /// <summary>Tracks whether a city / map / asset is loaded.</summary>
    public class LoadingHook : LoadingExtensionBase
    {
        public override void OnLevelLoaded(LoadMode mode)
        {
            McpRuntime.CurrentLoadMode = mode;
            McpRuntime.ModeName = DescribeMode(mode);
            McpRuntime.LevelLoaded = true;
            McpRuntime.Log("Level loaded: " + mode);
        }

        public override void OnLevelUnloading()
        {
            McpRuntime.LevelLoaded = false;
            McpRuntime.ModeName = "MainMenu";
            McpRuntime.Log("Level unloading");
        }

        static string DescribeMode(LoadMode mode)
        {
            switch (mode)
            {
                case LoadMode.NewGame:
                case LoadMode.LoadGame:
                case LoadMode.NewGameFromScenario:
                    return "Game";
                case LoadMode.NewMap:
                case LoadMode.LoadMap:
                    return "MapEditor";
                case LoadMode.NewAsset:
                case LoadMode.LoadAsset:
                    return "AssetEditor";
                case LoadMode.NewTheme:
                case LoadMode.LoadTheme:
                    return "ThemeEditor";
                default:
                    return "ScenarioEditor";
            }
        }
    }
}
