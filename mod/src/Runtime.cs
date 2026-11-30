using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using ColossalFramework.IO;
using ICities;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace CitiesSkylinesMCP
{
    /// <summary>Process wide state of the MCP mod: HTTP server, dispatcher object, token, logging.</summary>
    public static class McpRuntime
    {
        public const string Version = "1.0.0";
        public const int DefaultPort = 21255;
        const int PortAttempts = 10;

        public static string DataDir { get; private set; }
        public static string Token { get; private set; }
        public static int Port => server != null ? server.Port : 0;
        public static bool Running => server != null;
        public static int MainThreadId { get; private set; }
        public static string ManagedDir { get; private set; }
        public static string UnityLogPath { get; private set; }
        public static string LastError { get; private set; }

        /// <summary>Variables shared between run_csharp invocations.</summary>
        public static readonly Dictionary<string, object> Vars = new Dictionary<string, object>();

        // Level state (maintained by LoadingHook)
        public static volatile bool LevelLoaded;
        public static LoadMode CurrentLoadMode;
        public static string ModeName = "MainMenu";

        static HttpServer server;
        static GameObject host;
        static readonly object logLock = new object();
        static string logFile;

        public static void Start()
        {
            try
            {
                if (server != null) return;
                MainThreadId = Thread.CurrentThread.ManagedThreadId;
                DataDir = Path.Combine(DataLocation.localApplicationData, "CitiesSkylinesMCP");
                Directory.CreateDirectory(DataDir);
                logFile = Path.Combine(DataDir, "mcp.log");
                RotateLog();
                ManagedDir = Path.Combine(Application.dataPath, "Managed");
                UnityLogPath = Path.Combine(Application.dataPath, "output_log.txt");
                Token = LoadOrCreateToken();

                if (host == null)
                {
                    host = new GameObject("CitiesSkylinesMCP");
                    UnityEngine.Object.DontDestroyOnLoad(host);
                    host.AddComponent<McpBehaviour>();
                }
                DetectLevelState();

                Rpc.Init();
                var srv = new HttpServer();
                int preferred = ReadPreferredPort();
                if (!srv.Start(preferred, PortAttempts))
                {
                    LastError = "Could not bind any port in " + preferred + "-" + (preferred + PortAttempts - 1);
                    LogImportant("ERROR " + LastError);
                    return;
                }
                server = srv;
                LastError = null;
                WriteConnectionFile();
                LogImportant("MCP server listening on http://127.0.0.1:" + server.Port + " (v" + Version + ")");
            }
            catch (Exception e)
            {
                LastError = e.Message;
                LogImportant("ERROR starting MCP server: " + e);
            }
        }

        public static void Stop()
        {
            try
            {
                if (server != null)
                {
                    server.Stop();
                    server = null;
                    LogImportant("MCP server stopped");
                }
                if (host != null)
                {
                    UnityEngine.Object.Destroy(host);
                    host = null;
                }
                var conn = ConnectionFilePath;
                if (conn != null && File.Exists(conn)) File.Delete(conn);
            }
            catch (Exception e)
            {
                LogImportant("ERROR stopping MCP server: " + e);
            }
        }

        public static void Restart()
        {
            Stop();
            Start();
        }

        public static string ConnectionFilePath => DataDir == null ? null : Path.Combine(DataDir, "connection.json");

        /// <summary>Used when the mod is (re)enabled while a level is already running (hot reload).</summary>
        static void DetectLevelState()
        {
            try
            {
                if (!ColossalFramework.Singleton<LoadingManager>.exists || !ColossalFramework.Singleton<LoadingManager>.instance.m_loadingComplete) return;
                if (!ColossalFramework.Singleton<ToolManager>.exists) return;
                var mode = ColossalFramework.Singleton<ToolManager>.instance.m_properties.m_mode;
                LevelLoaded = true;
                if ((mode & ItemClass.Availability.Game) != 0) { ModeName = "Game"; CurrentLoadMode = LoadMode.LoadGame; }
                else if ((mode & ItemClass.Availability.MapEditor) != 0) { ModeName = "MapEditor"; CurrentLoadMode = LoadMode.LoadMap; }
                else if ((mode & ItemClass.Availability.AssetEditor) != 0) { ModeName = "AssetEditor"; CurrentLoadMode = LoadMode.LoadAsset; }
                else if ((mode & ItemClass.Availability.ThemeEditor) != 0) { ModeName = "ThemeEditor"; CurrentLoadMode = LoadMode.LoadTheme; }
                else { ModeName = "ScenarioEditor"; CurrentLoadMode = LoadMode.LoadScenario; }
            }
            catch (Exception e)
            {
                Log("Level state detection failed: " + e.Message);
            }
        }

        static int ReadPreferredPort()
        {
            try
            {
                var cfg = Path.Combine(DataDir, "config.json");
                if (File.Exists(cfg))
                {
                    var o = Json.Parse(File.ReadAllText(cfg)) as Dictionary<string, object>;
                    if (o != null && o.ContainsKey("port")) return Convert.ToInt32(o["port"]);
                }
            }
            catch (Exception e)
            {
                Log("config.json ignored: " + e.Message);
            }
            return DefaultPort;
        }

        static string LoadOrCreateToken()
        {
            var path = Path.Combine(DataDir, "token.txt");
            if (File.Exists(path))
            {
                var t = File.ReadAllText(path).Trim();
                if (t.Length >= 32) return t;
            }
            var bytes = new byte[24];
            new RNGCryptoServiceProvider().GetBytes(bytes);
            var sb = new StringBuilder();
            foreach (var b in bytes) sb.Append(b.ToString("x2"));
            File.WriteAllText(path, sb.ToString());
            return sb.ToString();
        }

        static void WriteConnectionFile()
        {
            int pid = 0;
            try { pid = Process.GetCurrentProcess().Id; } catch { }
            var info = new Dictionary<string, object>
            {
                ["port"] = server.Port,
                ["token"] = Token,
                ["pid"] = pid,
                ["version"] = Version,
                ["gameVersion"] = BuildConfig.applicationVersion,
                ["managedDir"] = ManagedDir,
                ["gameDir"] = DataLocation.applicationBase,
                ["unityLog"] = UnityLogPath,
                ["started"] = DateTime.Now,
            };
            File.WriteAllText(ConnectionFilePath, Json.Serialize(info));
        }

        static void RotateLog()
        {
            try
            {
                if (File.Exists(logFile) && new FileInfo(logFile).Length > 4 * 1024 * 1024)
                {
                    var old = logFile + ".1";
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(logFile, old);
                }
            }
            catch { }
        }

        /// <summary>Writes to mcp.log only (request traffic etc.).</summary>
        public static void Log(string message) => Log(message, false);

        /// <summary>Writes to mcp.log and the game's output_log.txt.</summary>
        public static void LogImportant(string message) => Log(message, true);

        static void Log(string message, bool unity)
        {
            string line = DateTime.Now.ToString("HH:mm:ss.fff") + " " + message;
            if (unity || logFile == null)
            {
                try { Debug.Log("[CitiesSkylinesMCP] " + message); } catch { }
            }
            if (logFile == null) return;
            lock (logLock)
            {
                try { File.AppendAllText(logFile, line + "\r\n"); } catch { }
            }
        }
    }
}
