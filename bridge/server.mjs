#!/usr/bin/env node
// Cities: Skylines MCP bridge.
// A dependency-free MCP (Model Context Protocol) server over stdio. Tool calls are forwarded to the
// "Cities Skylines MCP" mod running inside the game (HTTP on 127.0.0.1, token authenticated).
// C# snippets for run_csharp are compiled here with the .NET SDK's Roslyn compiler and executed in-game.

import { createInterface } from 'node:readline';
import { readFileSync, writeFileSync, existsSync, mkdirSync, readdirSync, rmSync, statSync, openSync, readSync, closeSync } from 'node:fs';
import { join } from 'node:path';
import { execFile, spawn } from 'node:child_process';
import { tmpdir } from 'node:os';

const SERVER_INFO = { name: 'cities-skylines', title: 'Cities: Skylines', version: '1.0.0' };
const PROTOCOLS = ['2025-11-25', '2025-06-18', '2025-03-26', '2024-11-05'];
const LOCALAPPDATA = process.env.LOCALAPPDATA || join(process.env.USERPROFILE || '', 'AppData', 'Local');
const DATA_DIR = join(LOCALAPPDATA, 'Colossal Order', 'Cities_Skylines', 'CitiesSkylinesMCP');
const CONN_FILE = join(DATA_DIR, 'connection.json');
const DEFAULT_GAME_DIR = process.env.CS1_GAME_DIR || 'C:\\Program Files (x86)\\Steam\\steamapps\\common\\Cities_Skylines';
const STEAM_APP_ID = '255710';

const log = (...a) => process.stderr.write('[cities-skylines-mcp] ' + a.join(' ') + '\n');

// ---------------------------------------------------------------- connection to the mod

function readConnection() {
  if (!existsSync(CONN_FILE)) return null;
  try { return JSON.parse(readFileSync(CONN_FILE, 'utf8')); } catch { return null; }
}

class GameUnavailable extends Error {}
class ToolError extends Error {}

const NOT_RUNNING_HINT =
  'Cities: Skylines is not reachable. Start the game (tool launch_game) and make sure the mod "Cities Skylines MCP" ' +
  'is enabled in Content Manager > Mods (needed once). The mod listens on 127.0.0.1 and writes ' + CONN_FILE + '.';

async function rpc(method, params = {}, timeoutMs = 120000) {
  const conn = readConnection();
  if (!conn) throw new GameUnavailable(NOT_RUNNING_HINT);
  const ctrl = new AbortController();
  const timer = setTimeout(() => ctrl.abort(), timeoutMs);
  let res;
  try {
    res = await fetch(`http://127.0.0.1:${conn.port}/rpc`, {
      method: 'POST',
      headers: { 'content-type': 'application/json', authorization: `Bearer ${conn.token}` },
      body: JSON.stringify({ method, params }),
      signal: ctrl.signal,
    });
  } catch (e) {
    if (e.name === 'AbortError') throw new ToolError(`The game did not answer within ${timeoutMs / 1000}s (method ${method}).`);
    throw new GameUnavailable(NOT_RUNNING_HINT + ` (connect error: ${e.cause?.code || e.message})`);
  } finally {
    clearTimeout(timer);
  }
  const text = await res.text();
  let body;
  try { body = JSON.parse(text); } catch { throw new ToolError(`Invalid response from game (HTTP ${res.status}): ${text.slice(0, 300)}`); }
  if (!body.ok) {
    const err = body.error || {};
    let msg = err.message || 'Unknown error';
    if (err.type) msg += `\n[${err.type}]`;
    if (err.detail) msg += `\n${err.detail}`;
    throw new ToolError(msg);
  }
  return body.result;
}

// ---------------------------------------------------------------- result formatting

function toContent(result) {
  const content = [];
  if (result && typeof result === 'object' && !Array.isArray(result) && Array.isArray(result._images)) {
    const { _images, ...rest } = result;
    content.push({ type: 'text', text: JSON.stringify(rest) });
    for (const img of _images) content.push({ type: 'image', data: img.data, mimeType: img.mimeType || 'image/jpeg' });
    return content;
  }
  content.push({ type: 'text', text: typeof result === 'string' ? result : JSON.stringify(result) });
  return content;
}

// ---------------------------------------------------------------- C# snippet compilation

let compilerCache = null;

function findCompiler() {
  if (compilerCache) return compilerCache;
  const pf = process.env.ProgramFiles || 'C:\\Program Files';
  const sdkRoot = join(pf, 'dotnet', 'sdk');
  const dotnet = join(pf, 'dotnet', 'dotnet.exe');
  if (existsSync(sdkRoot) && existsSync(dotnet)) {
    const versions = readdirSync(sdkRoot)
      .filter((v) => existsSync(join(sdkRoot, v, 'Roslyn', 'bincore', 'csc.dll')))
      .sort((a, b) => {
        const pa = a.split(/[.-]/).map((x) => parseInt(x, 10) || 0), pb = b.split(/[.-]/).map((x) => parseInt(x, 10) || 0);
        for (let i = 0; i < Math.max(pa.length, pb.length); i++) if ((pa[i] || 0) !== (pb[i] || 0)) return (pb[i] || 0) - (pa[i] || 0);
        return 0;
      });
    if (versions.length) {
      compilerCache = { kind: 'roslyn', exe: dotnet, pre: [join(sdkRoot, versions[0], 'Roslyn', 'bincore', 'csc.dll')], lang: 'latest' };
      return compilerCache;
    }
  }
  const fw = join(process.env.WINDIR || 'C:\\Windows', 'Microsoft.NET', 'Framework64', 'v4.0.30319', 'csc.exe');
  if (existsSync(fw)) {
    compilerCache = { kind: 'netfx', exe: fw, pre: [], lang: '5' };
    return compilerCache;
  }
  throw new ToolError('No C# compiler found. Install the .NET SDK (https://dotnet.microsoft.com/download).');
}

const SNIPPET_USINGS = [
  'System', 'System.Collections', 'System.Collections.Generic', 'System.Linq', 'System.Reflection', 'System.Text',
  'UnityEngine', 'ColossalFramework', 'ColossalFramework.Math', 'ColossalFramework.UI', 'ColossalFramework.Globalization',
  'ColossalFramework.Plugins', 'ColossalFramework.IO', 'ICities',
];

// C# 5 compatible so it also works with the .NET Framework fallback compiler.
const SNIPPET_HELPERS = `
    static Action<object> __log;
    public static IDictionary<string, object> Vars;
    static void Log(object o) { __log(o); }
    static void Log(string format, params object[] args) { __log(string.Format(format, args)); }
    static T Prefab<T>(string name) where T : PrefabInfo {
        int n = PrefabCollection<T>.LoadedCount();
        for (uint i = 0; i < n; i++) { T p = PrefabCollection<T>.GetLoaded(i); if ((object)p != null && p.m_cachedName == name) return p; }
        throw new Exception(typeof(T).Name + " '" + name + "' not found");
    }
    static float TerrainY(float x, float z) { return Singleton<TerrainManager>.instance.SampleRawHeightSmooth(new Vector3(x, 0f, z)); }
    static BuildingManager BM { get { return Singleton<BuildingManager>.instance; } }
    static NetManager NM { get { return Singleton<NetManager>.instance; } }
    static SimulationManager SM { get { return Singleton<SimulationManager>.instance; } }
    static EconomyManager EM { get { return Singleton<EconomyManager>.instance; } }
    static ZoneManager ZM { get { return Singleton<ZoneManager>.instance; } }
    static DistrictManager DM { get { return Singleton<DistrictManager>.instance; } }
    static TerrainManager TM { get { return Singleton<TerrainManager>.instance; } }
    static TreeManager TreeM { get { return Singleton<TreeManager>.instance; } }
    static PropManager PM { get { return Singleton<PropManager>.instance; } }
    static VehicleManager VM { get { return Singleton<VehicleManager>.instance; } }
    static CitizenManager CM { get { return Singleton<CitizenManager>.instance; } }
    static TransportManager TrM { get { return Singleton<TransportManager>.instance; } }
    static WaterManager WM { get { return Singleton<WaterManager>.instance; } }
    static GameAreaManager GAM { get { return Singleton<GameAreaManager>.instance; } }
`;

/** Positions just after top-level ';' and '}' (outside strings/comments/brackets). */
function topLevelEnds(code) {
  let depth = 0, lastSemi = -1, lastBrace = -1;
  for (let i = 0; i < code.length; i++) {
    const c = code[i], n = code[i + 1];
    if (c === '/' && n === '/') { while (i < code.length && code[i] !== '\n') i++; continue; }
    if (c === '/' && n === '*') { i += 2; while (i < code.length && !(code[i] === '*' && code[i + 1] === '/')) i++; i++; continue; }
    if ((c === '@' && n === '"') || (c === '$' && n === '@' && code[i + 2] === '"')) {
      i += c === '$' ? 3 : 2;
      while (i < code.length) { if (code[i] === '"') { if (code[i + 1] === '"') { i += 2; continue; } break; } i++; }
      continue;
    }
    if (c === '"') { i++; while (i < code.length && code[i] !== '"') { if (code[i] === '\\') i++; i++; } continue; }
    if (c === "'") { i++; while (i < code.length && code[i] !== "'") { if (code[i] === '\\') i++; i++; } continue; }
    if (c === '(' || c === '[' || c === '{') depth++;
    else if (c === ')' || c === ']') depth--;
    else if (c === '}') { depth--; if (depth === 0) lastBrace = i + 1; }
    else if (c === ';' && depth === 0) lastSemi = i + 1;
  }
  return { lastSemi, lastBrace };
}

const STATEMENT_START = /^\s*(if|for|foreach|while|do|switch|try|using|lock|return|throw|var|\{)\b/;

/**
 * Turns the user's code into method bodies to try in order: the value of a trailing expression is returned
 * (REPL style); otherwise the code runs as statements.
 */
function buildBodies(code) {
  const trimmed = code.replace(/\s+$/, '');
  if (trimmed.endsWith(';')) return { bodies: [trimmed + '\nreturn null;'], preferFirstErrors: false };
  const { lastSemi, lastBrace } = topLevelEnds(trimmed);
  const bodies = [];
  const asExpr = (cut) => {
    const head = cut > 0 ? trimmed.slice(0, cut) : '';
    const tail = cut > 0 ? trimmed.slice(cut) : trimmed;
    if (tail.trim() && !STATEMENT_START.test(tail)) bodies.push(head + ' return (object)(' + tail + '\n);');
  };
  asExpr(lastSemi);                                   // "...; expr"  (also "new { ... }" at the end)
  if (lastBrace > lastSemi && lastBrace < trimmed.length) asExpr(lastBrace); // "if (..) { .. } expr"
  bodies.push(trimmed + '\nreturn null;');            // code ending in a block statement
  bodies.push(trimmed + ';\nreturn null;');           // trailing void call without ';'
  const tail = lastSemi > 0 ? trimmed.slice(lastSemi) : trimmed;
  return { bodies: [...new Set(bodies)], preferFirstErrors: !STATEMENT_START.test(tail) };
}

let snippetCounter = 0;

function runProcess(exe, args) {
  return new Promise((resolve) => {
    execFile(exe, args, { windowsHide: true, maxBuffer: 16 * 1024 * 1024, timeout: 120000 }, (err, stdout, stderr) => {
      resolve({ code: err ? (typeof err.code === 'number' ? err.code : 1) : 0, stdout: String(stdout || ''), stderr: String(stderr || '') });
    });
  });
}

// ---------------------------------------------------------------- local helpers

function tailFile(path, maxLines, filter) {
  if (!existsSync(path)) throw new ToolError(`Log file not found: ${path}`);
  const size = statSync(path).size;
  const readBytes = Math.min(size, 4 * 1024 * 1024);
  const fd = openSync(path, 'r');
  const buf = Buffer.alloc(readBytes);
  readSync(fd, buf, 0, readBytes, size - readBytes);
  closeSync(fd);
  let lines = buf.toString('utf8').split(/\r?\n/);
  if (filter) {
    const rx = new RegExp(filter, 'i');
    lines = lines.filter((l) => rx.test(l));
  }
  return lines.slice(-maxLines).join('\n');
}

function isGameProcessRunning() {
  return new Promise((resolve) => {
    execFile('tasklist', ['/FI', 'IMAGENAME eq Cities.exe', '/NH'], { windowsHide: true }, (err, stdout) => {
      resolve(!err && /Cities\.exe/i.test(String(stdout)));
    });
  });
}

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

async function waitForLevel(timeoutMs) {
  const start = Date.now();
  let last = null;
  await sleep(1500);
  while (Date.now() - start < timeoutMs) {
    try {
      last = await rpc('status', {}, 15000);
      if (last.level_loaded && !last.loading) return { done: true, status: last, seconds: Math.round((Date.now() - start) / 1000) };
    } catch (e) {
      if (!(e instanceof GameUnavailable) && !(e instanceof ToolError)) throw e;
    }
    await sleep(2000);
  }
  return { done: false, status: last, note: 'Still loading; poll get_status.' };
}

// ---------------------------------------------------------------- tool definitions

const XZ = { type: 'array', items: { type: 'number' }, minItems: 2, maxItems: 2, description: '[x, z] world coordinates in metres' };
const AREA = {
  type: 'object',
  description: 'Map area. Circle {center:[x,z], radius}, rectangle {min:[x,z], max:[x,z]} or polygon {polygon:[[x,z],...]}',
  properties: {
    center: XZ,
    radius: { type: 'number' },
    min: XZ,
    max: XZ,
    polygon: { type: 'array', items: XZ },
  },
};
const THREAD = { type: 'string', enum: ['main', 'simulation'], description: 'Thread to run on. simulation = safe for changing game data (default when a city is loaded); main = Unity/UI objects.' };
const CAMERA_PROPS = {
  position: { ...XZ, description: 'Point the camera looks at [x, z]' },
  follow: { type: 'object', description: 'Look at an object instead: {type: building|segment|node|vehicle|district, id}', properties: { type: { type: 'string' }, id: { type: 'integer' } } },
  distance: { type: 'number', description: 'Zoom distance in metres (40..max_distance, default max 3000; ~250 street, ~1000 neighbourhood, ~3000 whole start tile)' },
  yaw: { type: 'number', description: 'Horizontal rotation in degrees' },
  pitch: { type: 'number', description: 'Tilt in degrees: 90 = straight top-down, ~30 = normal perspective' },
  instant: { type: 'boolean', description: 'Jump immediately instead of gliding' },
  max_distance: { type: 'number', description: 'Raise the zoom-out limit (e.g. 8000 for whole-map overviews)' },
};

const tools = [
  {
    name: 'get_status',
    description: 'Check the connection and game state: mode (MainMenu/Loading/Game/MapEditor...), city & map name, in-game date, time of day, paused/speed, money, population, tile count, object counts and owned DLC. Call this first.',
    inputSchema: { type: 'object', properties: {} },
    annotations: { readOnlyHint: true },
    async run() {
      try {
        const status = await rpc('status', {}, 15000);
        return { connected: true, ...status };
      } catch (e) {
        if (e instanceof GameUnavailable) {
          return { connected: false, game_process_running: await isGameProcessRunning(), hint: NOT_RUNNING_HINT };
        }
        throw e;
      }
    },
  },
  {
    name: 'launch_game',
    description: 'Start Cities: Skylines. method=direct (default) runs Cities.exe directly (Steam must be running; skips the Paradox launcher); method=steam goes through Steam and the launcher (user must press Play). Then poll get_status until connected (main menu takes ~1-2 min).',
    inputSchema: {
      type: 'object',
      properties: {
        method: { type: 'string', enum: ['direct', 'steam'] },
        args: { type: 'array', items: { type: 'string' }, description: 'Extra game arguments, e.g. ["-continuelastsave"] to load the latest save directly, ["-noWorkshop"], ["-windowed"]' },
      },
    },
    async run({ method = 'direct', args = [] }) {
      if (await isGameProcessRunning()) return { started: false, note: 'Cities.exe is already running.' };
      const conn = readConnection();
      const gameDir = conn?.gameDir && existsSync(join(conn.gameDir, 'Cities.exe')) ? conn.gameDir : DEFAULT_GAME_DIR;
      const exe = join(gameDir, 'Cities.exe');
      if (method === 'direct' && existsSync(exe)) {
        const child = spawn(exe, args, {
          cwd: gameDir, detached: true, stdio: 'ignore',
          env: { ...process.env, SteamAppId: STEAM_APP_ID, SteamGameId: STEAM_APP_ID },
        });
        child.unref();
        return { started: true, via: exe, args, next: 'Poll get_status every ~15 s until connected; the main menu takes ~1-2 minutes.' };
      }
      const url = args.length ? `steam://run/${STEAM_APP_ID}//${args.join(' ')}/` : `steam://rungameid/${STEAM_APP_ID}`;
      spawn('cmd.exe', ['/c', 'start', '""', url], { detached: true, stdio: 'ignore', windowsHide: true }).unref();
      return { started: true, via: url, next: 'Poll get_status every ~15 s. If the Paradox launcher opens, the user has to press Play.' };
    },
  },
  {
    name: 'game',
    description: 'Saves and loading: list_saves, list_maps, load (name or "latest"), new_game (map + city_name), save (name), main_menu, quit (confirm=true). load/new_game wait until the city is ready unless wait=false.',
    inputSchema: {
      type: 'object',
      properties: {
        action: { type: 'string', enum: ['list_saves', 'list_maps', 'load', 'new_game', 'save', 'main_menu', 'quit'] },
        name: { type: 'string', description: 'Save name (load/save)' },
        map: { type: 'string', description: 'Map name for new_game (see list_maps)' },
        city_name: { type: 'string' },
        left_hand_traffic: { type: 'boolean' },
        wait: { type: 'boolean', description: 'For load/new_game: wait until loaded (default true, up to 5 min)' },
        confirm: { type: 'boolean' },
      },
      required: ['action'],
    },
    async run(a) {
      const result = await rpc('game', a, 60000);
      if ((a.action === 'load' || a.action === 'new_game') && a.wait !== false) {
        const w = await waitForLevel(300000);
        return { ...result, ...w };
      }
      return result;
    },
  },
  {
    name: 'simulation',
    description: 'Pause/resume, simulation speed (1-3), time of day (0-24 h) and the day/night cycle. Returns the current state.',
    inputSchema: {
      type: 'object',
      properties: {
        paused: { type: 'boolean' },
        speed: { type: 'integer', minimum: 1, maximum: 3, description: 'Setting a speed also unpauses' },
        time_of_day: { type: 'number', minimum: 0, maximum: 24 },
        day_night_cycle: { type: 'boolean' },
      },
    },
    rpc: 'simulation',
  },
  {
    name: 'economy',
    description: 'Money, taxes, budgets, loans. Actions: get, set_money(amount), add_money(amount), set_tax(target, rate 1-29), set_budget(service[, sub_service], budget 50-150, time day|night|both), take_loan(bank 0-2[, offer]), pay_loan(bank). Amounts are in currency units (not cents).',
    inputSchema: {
      type: 'object',
      properties: {
        action: { type: 'string', enum: ['get', 'set_money', 'add_money', 'set_tax', 'set_budget', 'take_loan', 'pay_loan'] },
        amount: { type: 'number' },
        target: { type: 'string', enum: ['residential', 'residential_low', 'residential_high', 'commercial', 'commercial_low', 'commercial_high', 'industrial', 'office'] },
        rate: { type: 'integer' },
        service: { type: 'string', description: 'ItemClass.Service name, e.g. Electricity, Water, Garbage, HealthCare, FireDepartment, PoliceDepartment, Education, Beautification, PublicTransport, Road' },
        sub_service: { type: 'string', description: 'e.g. PublicTransportBus, PublicTransportMetro' },
        budget: { type: 'integer' },
        time: { type: 'string', enum: ['day', 'night', 'both'] },
        bank: { type: 'integer' },
        offer: { type: 'integer' },
      },
    },
    rpc: 'economy',
  },
  {
    name: 'city_stats',
    description: 'City statistics: population, households, jobs/unemployment, R/C/W demand, happiness, crime, land value, utilities capacity vs consumption (electricity, water, sewage, heating, garbage), healthcare, deathcare, police, education, zoned building counts, traffic flow and a summary of building problems.',
    inputSchema: { type: 'object', properties: { include_problems: { type: 'boolean' } } },
    annotations: { readOnlyHint: true },
    rpc: 'city_stats',
  },
  {
    name: 'problems',
    description: 'Count building notification problems across the city (Electricity, Water, Garbage, Crime, Fire, NoRoad, Death, Sick, ...) with sample building ids and positions.',
    inputSchema: { type: 'object', properties: { samples: { type: 'integer', description: 'Sample buildings per problem (default 5)' } } },
    annotations: { readOnlyHint: true },
    rpc: 'problems',
  },
  {
    name: 'list_prefabs',
    description: 'List loaded prefabs (asset types) with exact names to use in other tools. Buildings include size, placement mode, cost, AI type, growable flag and unlock state; nets (roads, tracks, pipes, power lines, paths) include width and cost.',
    inputSchema: {
      type: 'object',
      properties: {
        type: { type: 'string', enum: ['building', 'net', 'tree', 'prop', 'vehicle', 'citizen', 'disaster', 'transport', 'event'] },
        filter: { type: 'string', description: 'Substring of name or localized title, e.g. "Road", "Police", "Water Pipe"' },
        service: { type: 'string', description: 'Filter by service/sub-service substring, e.g. Electricity, HealthCare, PublicTransportBus' },
        growable: { type: 'boolean', description: 'Buildings only: true = zoned growables, false = ploppables' },
        unlocked_only: { type: 'boolean' },
        limit: { type: 'integer' },
        offset: { type: 'integer' },
      },
      required: ['type'],
    },
    annotations: { readOnlyHint: true },
    rpc: 'list_prefabs',
  },
  {
    name: 'query',
    description: 'Find objects in the world: buildings, segments (roads etc.), nodes, vehicles, transport_lines, trees, props, districts. Filter by area, prefab substring, service, with_problems. Returns ids, prefab names, positions and key state.',
    inputSchema: {
      type: 'object',
      properties: {
        type: { type: 'string', enum: ['buildings', 'segments', 'nodes', 'vehicles', 'transport_lines', 'trees', 'props', 'districts'] },
        area: AREA,
        prefab: { type: 'string' },
        service: { type: 'string' },
        with_problems: { type: 'boolean' },
        parent_only: { type: 'boolean', description: 'buildings: skip sub-buildings' },
        limit: { type: 'integer', description: 'default 50' },
        offset: { type: 'integer' },
      },
      required: ['type'],
    },
    annotations: { readOnlyHint: true },
    rpc: 'query',
  },
  {
    name: 'get_object',
    description: 'Detailed info about one object (building, segment, node, vehicle, citizen, transport_line, district). raw=true also dumps the underlying game struct.',
    inputSchema: {
      type: 'object',
      properties: {
        type: { type: 'string', enum: ['building', 'segment', 'node', 'vehicle', 'citizen', 'transport_line', 'district'] },
        id: { type: 'integer' },
        raw: { type: 'boolean' },
        depth: { type: 'integer' },
      },
      required: ['type', 'id'],
    },
    annotations: { readOnlyHint: true },
    rpc: 'get_object',
  },
  {
    name: 'build_network',
    description: 'Build roads, highways, train/metro/tram tracks, pedestrian paths, water pipes, power lines, canals... exactly like the in-game tool (intersections, splitting, zoning blocks, elevation/bridges/tunnels). Consecutive points are connected; endpoints snap to existing nodes/segments within snap_distance and to building connection nodes (water pumps, outlets, stations; see get_object building -> connection_nodes) within 48 m. Water buildings only work when a pipe is connected to their connection node; power reaches a building when a power line ends right next to it (or through adjacent powered buildings). Use controls for curves. Failed steps report errors (ObjectCollision with the colliding objects, TooShort, InvalidShape, SlopeTooSteep, NotEnoughMoney, OutOfArea...).',
    inputSchema: {
      type: 'object',
      properties: {
        prefab: { type: 'string', description: 'Net prefab name, e.g. "Basic Road", "Medium Road", "Large Road", "Highway", "Oneway Road", "Train Track", "Metro Track", "Pedestrian Pavement", "Water Pipe", "Power Line" (see list_prefabs type=net)' },
        points: { type: 'array', description: 'At least 2 points: [x, z], [x, z, elevation] or {node: id} to start/end exactly at an existing node', items: {} },
        controls: { type: 'array', description: 'Optional curve control point per step (index i bends the step points[i]->points[i+1]); [x, z] or null. The control is where the start and end tangents meet.', items: {} },
        elevation: { type: 'number', description: 'Default height above ground in metres (positive = elevated/bridge, negative = tunnel, e.g. -12 for metro)' },
        snap: { type: 'string', enum: ['all', 'nodes', 'none'], description: 'Snap endpoints to existing nodes and segments (all, default), nodes only, or none' },
        snap_distance: { type: 'number', description: 'default 12 m' },
        free: { type: 'boolean', description: 'Do not charge construction cost' },
        force: { type: 'boolean', description: 'Build even if the placement check reports errors' },
        check_only: { type: 'boolean', description: 'Only validate and report cost/errors' },
        invert: { type: 'boolean', description: 'Reverse direction (one-way roads)' },
      },
      required: ['prefab', 'points'],
    },
    rpc: 'build_network',
  },
  {
    name: 'place_building',
    description: 'Place any building (service buildings, landmarks, parks, growables, ...). snap_to_road=true aligns it to face the nearest road like the in-game tool (needed for road access). snap_to_shore=true puts shoreline buildings (Water Intake, Water Outlet, harbours; placement Shoreline/ShorelineOrGround) on the nearest shore. Runs the game placement checks (errors list colliding objects); force=true ignores them, check_only=true only validates.',
    inputSchema: {
      type: 'object',
      properties: {
        prefab: { type: 'string', description: 'Building prefab name (list_prefabs type=building)' },
        position: XZ,
        angle: { type: 'number', description: 'Rotation in degrees (ignored when snapping)' },
        snap_to_road: { type: 'boolean' },
        snap_to_shore: { type: 'boolean', description: 'For shoreline buildings: pass a position close to the water' },
        snap_distance: { type: 'number', description: 'default 48 m' },
        elevation: { type: 'number' },
        free: { type: 'boolean' },
        force: { type: 'boolean' },
        check_only: { type: 'boolean' },
      },
      required: ['prefab', 'position'],
    },
    rpc: 'place_building',
  },
  {
    name: 'modify_building',
    description: 'Change an existing building: move/rotate (position, angle), rename, historical on/off (growables), active on/off (service buildings), upgrade=true (growable level up).',
    inputSchema: {
      type: 'object',
      properties: {
        id: { type: 'integer' },
        position: XZ,
        angle: { type: 'number' },
        name: { type: 'string' },
        historical: { type: 'boolean' },
        active: { type: 'boolean' },
        upgrade: { type: 'boolean' },
      },
      required: ['id'],
    },
    rpc: 'modify_building',
  },
  {
    name: 'bulldoze',
    description: 'Remove objects by ids (type building|segment|node|tree|prop|vehicle; removing a node also removes every segment attached to it) or everything of the given types inside an area (type=area, types default buildings+segments+trees+props). type=all_vehicles clears all moving (and parked) vehicles to reset traffic. Area deletions above max (default 1000) are refused.',
    inputSchema: {
      type: 'object',
      properties: {
        type: { type: 'string', enum: ['area', 'building', 'segment', 'node', 'tree', 'prop', 'vehicle', 'all_vehicles'] },
        ids: { type: 'array', items: { type: 'integer' } },
        area: AREA,
        types: { type: 'array', items: { type: 'string', enum: ['buildings', 'segments', 'trees', 'props'] } },
        prefab: { type: 'string', description: 'Only objects whose prefab name contains this' },
        max: { type: 'integer' },
        force: { type: 'boolean', description: 'Also remove building-owned (Untouchable) segments' },
        include_parked: { type: 'boolean' },
      },
      required: ['type'],
    },
    annotations: { destructiveHint: true },
    rpc: 'bulldoze',
  },
  {
    name: 'zone',
    description: 'Paint zoning on the zone cells that roads create (only along roads, up to 4 cells/32 m deep per side). zone: residential_low, residential_high, commercial_low, commercial_high, industrial, office, unzoned (also CommercialLeisure etc. ItemClass.Zone names). Select cells by area and/or the roads (segment_ids) they belong to.',
    inputSchema: {
      type: 'object',
      properties: {
        zone: { type: 'string' },
        area: AREA,
        segment_ids: { type: 'array', items: { type: 'integer' } },
        overwrite: { type: 'boolean', description: 'Replace existing zoning (default true)' },
        depth: { type: 'integer', description: 'Max cell rows from the road (1-8)' },
      },
      required: ['zone'],
    },
    rpc: 'zone',
  },
  {
    name: 'place_trees',
    description: 'Plant trees at explicit positions or scatter `count` trees randomly inside an area (min_spacing metres apart, skipping water).',
    inputSchema: {
      type: 'object',
      properties: {
        prefab: { type: 'string', description: 'Tree prefab (list_prefabs type=tree)' },
        prefabs: { type: 'array', items: { type: 'string' }, description: 'Mix of tree prefabs chosen randomly' },
        positions: { type: 'array', items: XZ },
        area: AREA,
        count: { type: 'integer' },
        min_spacing: { type: 'number' },
        seed: { type: 'integer' },
        avoid_water: { type: 'boolean' },
      },
    },
    rpc: 'place_trees',
  },
  {
    name: 'place_props',
    description: 'Place props (decorations, signs, lights, ...) at positions [x, z] or [x, z, angle_deg].',
    inputSchema: {
      type: 'object',
      properties: { prefab: { type: 'string' }, positions: { type: 'array', items: { type: 'array', items: { type: 'number' } } } },
      required: ['prefab', 'positions'],
    },
    rpc: 'place_props',
  },
  {
    name: 'terrain',
    description: 'Terrain: sample heights/water depth on a grid (action=sample with area[, step] or points) or reshape: raise/lower (amount m), set/flatten (height m; flatten without height = average), smooth (iterations). soft_edge blends circle edges. Terrain changes are free and instant.',
    inputSchema: {
      type: 'object',
      properties: {
        action: { type: 'string', enum: ['sample', 'raise', 'lower', 'set', 'flatten', 'smooth'] },
        area: AREA,
        points: { type: 'array', items: XZ },
        step: { type: 'number' },
        amount: { type: 'number' },
        height: { type: 'number' },
        soft_edge: { type: 'boolean' },
        iterations: { type: 'integer' },
      },
      required: ['action'],
    },
    rpc: 'terrain',
  },
  {
    name: 'districts',
    description: 'Districts and policies. Actions: list, list_policies, create (area[, name]), paint (district, area), erase (area), rename (district, name), delete (district), set_policy / unset_policy (policy name, district; district 0 = whole city). Policy names are DistrictPolicies.Policies values (e.g. SmokeDetectors, Recycling, PowerSaving, WaterSaving, HighTechHousing, BigBusiness, HeavyTrafficBan, FreePublicTransport).',
    inputSchema: {
      type: 'object',
      properties: {
        action: { type: 'string', enum: ['list', 'list_policies', 'create', 'paint', 'erase', 'rename', 'delete', 'set_policy', 'unset_policy'] },
        area: AREA,
        district: { type: 'integer' },
        name: { type: 'string' },
        policy: { type: 'string' },
      },
      required: ['action'],
    },
    rpc: 'districts',
  },
  {
    name: 'unlock',
    description: 'Unlock progression: milestones=progression (all buildings/services/zones/policies of the milestone tree) or all (also monuments & wonders); tiles = number, "all" or [[col,row],...] (5x5 grid, centre (2,2)); max_tiles raises the tile limit (vanilla 9, up to 25). Returns the tile grid.',
    inputSchema: {
      type: 'object',
      properties: {
        milestones: { type: 'string', enum: ['none', 'progression', 'all'] },
        tiles: { description: 'Number of tiles to buy, "all", or list of [col,row]' },
        max_tiles: { type: 'integer', minimum: 1, maximum: 25 },
      },
    },
    rpc: 'unlock',
  },
  {
    name: 'weather',
    description: 'Set weather instantly: rain, fog, cloud, northern_lights, rainbow (0-1), temperature (°C), lightning=true for a strike, enabled to toggle the weather simulation.',
    inputSchema: {
      type: 'object',
      properties: {
        rain: { type: 'number' }, fog: { type: 'number' }, cloud: { type: 'number' }, temperature: { type: 'number' },
        northern_lights: { type: 'number' }, rainbow: { type: 'number' }, lightning: { type: 'boolean' }, enabled: { type: 'boolean' },
      },
    },
    rpc: 'weather',
  },
  {
    name: 'disaster',
    description: 'Natural Disasters DLC: list disaster types, list active disasters, or trigger one (type e.g. "Earthquake", "Tornado", "Meteor", "Tsunami", "Sinkhole", "Forest Fire", "Thunderstorm", "Structure Collapse", "Structure Fire") at a position with intensity 1-100.',
    inputSchema: {
      type: 'object',
      properties: {
        action: { type: 'string', enum: ['list', 'active', 'trigger'] },
        type: { type: 'string' },
        position: XZ,
        intensity: { type: 'integer' },
        angle: { type: 'number' },
      },
    },
    annotations: { destructiveHint: true },
    rpc: 'disaster',
  },
  {
    name: 'info_view',
    description: 'Switch the info view overlay (then take a screenshot to see it): None, Traffic, Electricity, Water, Heating, Garbage, Pollution, NoisePollution, LandValue, Health, Education, CrimeRate, FireSafety, Happiness, Density, Transport, Districts, BuildingLevel, Wind, TerrainHeight, NaturalResources, Underground, TrafficRoutes, Tourism, Post, Industry, ...',
    inputSchema: { type: 'object', properties: { mode: { type: 'string' }, sub_mode: { type: 'string' } }, required: ['mode'] },
    rpc: 'info_view',
  },
  {
    name: 'camera',
    description: 'Move the game camera (target point, distance, yaw, pitch) or follow an object. Returns the camera state.',
    inputSchema: { type: 'object', properties: CAMERA_PROPS },
    rpc: 'camera',
  },
  {
    name: 'screenshot',
    description: 'Capture the game screen and return it as an image (also saved to disk). Optionally move the camera first (camera param, applied instantly, e.g. {position:[0,0], distance:1500, pitch:90} for a top-down view or {follow:{type:"building",id:123}, distance:250, pitch:35}). hide_ui=true uses the free-camera mode (no UI, notifications, names, borders).',
    inputSchema: {
      type: 'object',
      properties: {
        camera: { type: 'object', properties: CAMERA_PROPS },
        hide_ui: { type: 'boolean' },
        max_width: { type: 'integer', description: 'Downscale to this width (default 1280)' },
        quality: { type: 'integer', description: 'JPEG quality (default 75)' },
        format: { type: 'string', enum: ['jpg', 'png'] },
        delay_ms: { type: 'integer', description: 'Wait before capturing, e.g. to let the simulation run (default 0)' },
        save_path: { type: 'string' },
      },
    },
    annotations: { readOnlyHint: true },
    rpc: 'screenshot',
    timeoutMs: 60000,
  },
  {
    name: 'run_csharp',
    description:
      'Execute C# inside the running game with full access to the game API (C# latest via the .NET SDK compiler, .NET 3.5 BCL: no async/Tuple/dynamic). ' +
      'Write statements; the value of a final expression (no trailing ;) or a `return x;` is returned as JSON. ' +
      'Helpers: Log(obj) for output, Vars (dictionary persisted between calls), Prefab<T>(name), TerrainY(x,z), and managers BM, NM, SM, EM, ZM, DM, TM, TreeM, PM, VM, CM, TrM, WM, GAM (= Singleton<XManager>.instance). ' +
      'Default thread is the simulation thread (safe for changing game data); use thread="main" for Unity objects/UI/camera. Use members for extra methods/classes and usings for namespaces.',
    inputSchema: {
      type: 'object',
      properties: {
        code: { type: 'string', description: 'C# statements / expression, e.g. "return NM.m_segmentCount;" or "BM.m_buildingCount"' },
        members: { type: 'string', description: 'Extra static members (methods, fields, nested classes) placed in the snippet class' },
        usings: { type: 'array', items: { type: 'string' } },
        thread: THREAD,
        timeout_ms: { type: 'integer' },
        depth: { type: 'integer', description: 'JSON depth for the returned value (default 3)' },
        references: { type: 'array', items: { type: 'string' }, description: 'Extra DLL paths to reference (e.g. other mods)' },
      },
      required: ['code'],
    },
    async run(a) {
      const conn = readConnection();
      if (!conn) throw new GameUnavailable(NOT_RUNNING_HINT);
      const t0 = Date.now();
      const { bytes, type } = await compileSnippet(a, conn);
      const compileMs = Date.now() - t0;
      const params = { assembly: bytes.toString('base64'), type, method: '__Run', timeout_ms: a.timeout_ms ?? 30000, depth: a.depth ?? 3 };
      if (a.thread) params.thread = a.thread;
      const result = await rpc('exec_assembly', params, (a.timeout_ms ?? 30000) + 30000);
      return { ...result, compile_ms: compileMs };
    },
  },
  {
    name: 'inspect',
    description: 'Read any game value by reflection path, e.g. "EconomyManager.instance.m_taxMultiplier", "NetManager.instance.m_segments.m_buffer[123]", "ZoneManager.instance.m_actualResidentialDemand", "$vars.name". A bare type name lists its static members; members=true lists the members of the value\'s type.',
    inputSchema: {
      type: 'object',
      properties: {
        path: { type: 'string' },
        depth: { type: 'integer', description: 'Object depth (default 1)' },
        members: { type: 'boolean' },
        member_filter: { type: 'string', description: 'Regex to filter listed members' },
        private: { type: 'boolean', description: 'Include non-public fields in the value dump' },
        max_items: { type: 'integer' },
        thread: THREAD,
      },
      required: ['path'],
    },
    annotations: { readOnlyHint: true },
    rpc: 'inspect',
  },
  {
    name: 'set_value',
    description: 'Write any field/property by reflection path (structs inside arrays are written back automatically), e.g. path "BuildingManager.instance.m_buildings.m_buffer[42].m_happiness" value 100. Enums accept names, Vector3 accepts [x,y,z].',
    inputSchema: { type: 'object', properties: { path: { type: 'string' }, value: { description: 'New value (any JSON)' }, thread: THREAD }, required: ['path', 'value'] },
    rpc: 'set_value',
  },
  {
    name: 'call_method',
    description: 'Call any method by reflection on the object/type at path, e.g. path "SimulationManager.instance" method "AddAction"... or path "UnlockManager.instance" method "UnlockAllProgressionMilestones". Arguments are converted from JSON; IEnumerator results are run to completion.',
    inputSchema: {
      type: 'object',
      properties: { path: { type: 'string' }, method: { type: 'string' }, args: { type: 'array', items: {} }, thread: THREAD, depth: { type: 'integer' } },
      required: ['path', 'method'],
    },
    rpc: 'call_method',
  },
  {
    name: 'search_api',
    description: 'Search the game API by regex: type names (Assembly-CSharp, ColossalManaged, ICities, UnityEngine) or, with type=<name>, the fields/properties/methods of one type with signatures. Use before run_csharp/inspect.',
    inputSchema: { type: 'object', properties: { query: { type: 'string' }, type: { type: 'string' }, limit: { type: 'integer' } }, required: ['query'] },
    annotations: { readOnlyHint: true },
    rpc: 'search_api',
  },
  {
    name: 'game_log',
    description: 'Read the tail of the game log (Unity output_log.txt, includes exceptions) or the MCP mod log. Works even when the game hangs.',
    inputSchema: {
      type: 'object',
      properties: {
        source: { type: 'string', enum: ['unity', 'mcp'] },
        lines: { type: 'integer', description: 'default 80' },
        filter: { type: 'string', description: 'Regex filter, e.g. "Exception|Error"' },
      },
    },
    annotations: { readOnlyHint: true },
    async run({ source = 'unity', lines = 80, filter }) {
      const conn = readConnection();
      const path = source === 'mcp' ? join(DATA_DIR, 'mcp.log') : (conn?.unityLog || join(DEFAULT_GAME_DIR, 'Cities_Data', 'output_log.txt'));
      return `${path}\n` + tailFile(path, lines, filter);
    },
  },
];

async function compileSnippet({ code, members = '', usings = [], references = [] }, conn) {
  const compiler = findCompiler();
  const managed = conn.managedDir;
  if (!managed || !existsSync(join(managed, 'Assembly-CSharp.dll'))) throw new ToolError(`Game Managed folder not found (${managed}).`);
  const workDir = join(tmpdir(), 'cities-skylines-mcp');
  mkdirSync(workDir, { recursive: true });
  try {
    for (const f of readdirSync(workDir)) {
      const p = join(workDir, f);
      if (Date.now() - statSync(p).mtimeMs > 3600_000) rmSync(p, { force: true });
    }
  } catch {}
  const refs = ['mscorlib', 'System', 'System.Core', 'UnityEngine', 'UnityEngine.UI', 'Assembly-CSharp', 'ColossalManaged', 'ICities', 'Assembly-CSharp-firstpass']
    .map((r) => join(managed, r + '.dll')).filter(existsSync).concat(references);
  const usingLines = [...new Set([...SNIPPET_USINGS, ...usings])].map((u) => `using ${u.replace(/^using\s+|;$/g, '')};`).join('\n');
  const attemptErrors = [];
  const { bodies, preferFirstErrors } = buildBodies(code);
  for (let k = 0; k < bodies.length; k++) {
    const body = bodies[k];
    // "return (object)(voidCall())" fails with CS0030 on 'void': jump straight to the "call;" variant.
    if (k > 0 && k < bodies.length - 1 && attemptErrors.length && /CS0030.*'void'/.test(attemptErrors[0])) continue;
    const cls = `McpSnippet_${Date.now().toString(36)}_${++snippetCounter}`;
    const src = `${usingLines}\n\npublic static class ${cls}\n{\n${SNIPPET_HELPERS}\n#line 1 "members.cs"\n${members}\n#line default\n    public static object __Run(Action<object> log, IDictionary<string, object> vars)\n    {\n        __log = log; Vars = vars;\n#line 1 "snippet.cs"\n${body}\n#line default\n    }\n}\n`;
    const srcPath = join(workDir, `${cls}.cs`);
    const outPath = join(workDir, `${cls}.dll`);
    const rspPath = join(workDir, `${cls}.rsp`);
    writeFileSync(srcPath, src, 'utf8');
    const args = ['-nologo', '-nostdlib+', '-target:library', `-langversion:${compiler.lang}`, '-unsafe+', '-optimize-', '-debug-',
      '-nowarn:0162,1701,1702,0618,0649,0169,0414,0219,8019', `-out:"${outPath}"`, ...refs.map((r) => `-r:"${r}"`), `"${srcPath}"`];
    writeFileSync(rspPath, args.join('\n'), 'utf8');
    const res = await runProcess(compiler.exe, [...compiler.pre, '-noconfig', `@${rspPath}`]);
    const ok = res.code === 0 && existsSync(outPath);
    const bytes = ok ? readFileSync(outPath) : null;
    for (const p of [srcPath, outPath, rspPath]) rmSync(p, { force: true });
    if (ok) return { bytes, type: cls };
    attemptErrors.push((res.stdout + res.stderr).split(/\r?\n/).filter((l) => /error/i.test(l))
      .map((l) => l.replace(/^.*[\\/](snippet|members)\.cs/, '$1.cs').trim()).join('\n') || (res.stdout + res.stderr).trim());
  }
  // Report the errors of the most plausible interpretation: the trailing-expression attempt when the code
  // looks like it ends in an expression (unless that expression is a void call), else the last attempt.
  let errors = attemptErrors[attemptErrors.length - 1];
  if (preferFirstErrors && attemptErrors.length > 1 && !/CS0030.*'void'/.test(attemptErrors[0])) errors = attemptErrors[0];
  throw new ToolError('C# compilation failed (' + compiler.kind + ' compiler):\n' + errors);
}

const toolMap = new Map(tools.map((t) => [t.name, t]));

// ---------------------------------------------------------------- MCP / JSON-RPC

const INSTRUCTIONS = `Live control of Cities: Skylines (CS1) through an in-game mod.
- Start with get_status. If not connected: launch_game (user may need to press Play in the Paradox launcher) and the mod "Cities Skylines MCP" must be enabled once in Content Manager > Mods. With no city loaded: game list_saves/load or list_maps/new_game (waits until loaded).
- Coordinates: world x/z in metres, y up. Map centre (0,0); 5x5 tile grid of 1920 m tiles spans -4800..4800; the starting tile is the centre one (x,z in -960..960). Sea level is usually ~40 m (terrain sample shows heights and water depth). Angles in degrees, money in currency units.
- Look before and after acting: screenshot (with camera {position, distance, pitch:90} for a map view) and info_view overlays; query/get_object/city_stats/problems for data.
- Building: list_prefabs gives exact names. build_network builds and auto-connects roads/tracks/pipes/power lines; zoning exists only along roads (zone); place_building with snap_to_road=true for services. New cities often need unlock (milestones/tiles) and economy add_money.
- Anything else: run_csharp runs C# in the game; inspect/set_value/call_method/search_api reach every field and method by reflection.`;

function send(msg) {
  process.stdout.write(JSON.stringify(msg) + '\n');
}

async function handle(msg) {
  const { id, method, params } = msg;
  const isRequest = id !== undefined && id !== null;
  try {
    switch (method) {
      case 'initialize': {
        const requested = params?.protocolVersion;
        const protocolVersion = PROTOCOLS.includes(requested) ? requested : PROTOCOLS[0];
        return isRequest && send({
          jsonrpc: '2.0', id,
          result: { protocolVersion, capabilities: { tools: { listChanged: false } }, serverInfo: SERVER_INFO, instructions: INSTRUCTIONS },
        });
      }
      case 'notifications/initialized':
      case 'notifications/cancelled':
      case 'notifications/roots/list_changed':
        return;
      case 'ping':
        return isRequest && send({ jsonrpc: '2.0', id, result: {} });
      case 'tools/list':
        return isRequest && send({
          jsonrpc: '2.0', id,
          result: { tools: tools.map(({ name, description, inputSchema, annotations }) => ({ name, description, inputSchema, ...(annotations ? { annotations } : {}) })) },
        });
      case 'tools/call': {
        const name = params?.name;
        const args = params?.arguments || {};
        const tool = toolMap.get(name);
        if (!tool) return send({ jsonrpc: '2.0', id, error: { code: -32602, message: `Unknown tool: ${name}` } });
        try {
          const result = tool.run ? await tool.run(args) : await rpc(tool.rpc, args, tool.timeoutMs || 120000);
          return send({ jsonrpc: '2.0', id, result: { content: toContent(result), isError: false } });
        } catch (e) {
          const text = e instanceof GameUnavailable || e instanceof ToolError ? e.message : `${e.name}: ${e.message}`;
          if (!(e instanceof GameUnavailable || e instanceof ToolError)) log('tool error', name, e.stack || e);
          return send({ jsonrpc: '2.0', id, result: { content: [{ type: 'text', text }], isError: true } });
        }
      }
      case 'resources/list':
        return isRequest && send({ jsonrpc: '2.0', id, result: { resources: [] } });
      case 'prompts/list':
        return isRequest && send({ jsonrpc: '2.0', id, result: { prompts: [] } });
      default:
        if (isRequest) send({ jsonrpc: '2.0', id, error: { code: -32601, message: `Method not found: ${method}` } });
    }
  } catch (e) {
    log('handler crash', e.stack || e);
    if (isRequest) send({ jsonrpc: '2.0', id, error: { code: -32603, message: String(e.message || e) } });
  }
}

const rl = createInterface({ input: process.stdin, crlfDelay: Infinity });
rl.on('line', (line) => {
  if (!line.trim()) return;
  let msg;
  try { msg = JSON.parse(line); } catch {
    return send({ jsonrpc: '2.0', id: null, error: { code: -32700, message: 'Parse error' } });
  }
  if (Array.isArray(msg)) msg.forEach((m) => handle(m));
  else handle(msg);
});
rl.on('close', () => process.exit(0));
process.on('uncaughtException', (e) => log('uncaught', e.stack || e));
process.on('unhandledRejection', (e) => log('unhandled', e?.stack || e));
