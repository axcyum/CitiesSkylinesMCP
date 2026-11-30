# Cities: Skylines MCP

Cities: Skylines（初代）を MCP (Model Context Protocol) 経由で AI エージェント（Claude Code など）から操作するためのサーバーです。
道路・建物・区画・地形・予算・政策・天候・災害・カメラ・セーブ/ロードまで専用ツールで扱え、それ以外のものもリフレクションとゲーム内 C# 実行で「全部」触れます。

```
Claude Code ──stdio──> bridge/server.mjs ──HTTP 127.0.0.1 + トークン──> ゲーム内Mod (CitiesSkylinesMCP.dll)
                         │                                              ├─ メインスレッド（Unity/UI/カメラ/スクショ）
                         └─ run_csharp: .NET SDKのRoslynでC#をコンパイル  └─ シミュレーションスレッド（ゲームデータ変更）
```

## 構成

| パス | 内容 |
| --- | --- |
| `mod/src/` | ゲーム内 Mod（C#、ゲームの .NET 3.5 / Mono 向け） |
| `bridge/server.mjs` | MCP サーバー本体（Node.js、依存パッケージなし） |
| `build.ps1` | Mod のビルドとインストール |

## 必要なもの

- Cities: Skylines（Steam 版、v1.21 で確認）
- .NET SDK（Mod ビルドと `run_csharp` のコンパイルに Roslyn を使用）
- Node.js 18 以上

## インストール

```powershell
# 1. Mod をビルドして %LOCALAPPDATA%\Colossal Order\Cities_Skylines\Addons\Mods\CitiesSkylinesMCP に配置
powershell -ExecutionPolicy Bypass -File build.ps1

# 2. Claude Code に MCP サーバーを登録（全プロジェクトで利用可）
claude mcp add --scope user cities-skylines -- node "<このフォルダ>\bridge\server.mjs"
```

ゲームを起動すると Mod はインストール後の初回だけ自動で有効になります。
無効になっている場合は「コンテンツマネージャー → MOD → Cities Skylines MCP」を有効にしてください（Mod 有効中は実績が解除されません。これはゲーム側の仕様です）。

Claude Desktop など他のクライアントでは、`command: node`、`args: ["<このフォルダ>\\bridge\\server.mjs"]` の stdio サーバーとして登録します。

## 使い方の流れ

1. `get_status` で接続確認（未接続なら `launch_game` でゲームを起動）
2. 街が読み込まれていなければ `game`（`list_saves` → `load`、または `list_maps` → `new_game`）
3. `screenshot` / `city_stats` / `query` で状況を見て、各ツールで操作

## ツール一覧

| 分類 | ツール |
| --- | --- |
| 状態・ゲーム | `get_status`, `launch_game`, `game`（セーブ一覧/ロード/新規/保存/メニューへ/終了）, `game_log` |
| 時間・経済 | `simulation`（一時停止・速度・時刻・昼夜）, `economy`（所持金・税率・予算・ローン） |
| 情報 | `city_stats`, `problems`, `list_prefabs`, `query`, `get_object` |
| 建設 | `build_network`（道路・線路・地下鉄・歩道・水道管・送電線など、交差点や分割も自動）, `place_building`, `modify_building`, `zone`, `place_trees`, `place_props`, `terrain`, `bulldoze` |
| 管理 | `districts`（地区作成・塗り・政策）, `unlock`（マイルストーン・タイル最大25）, `weather`, `disaster` |
| 表示 | `camera`, `screenshot`（画像を返す）, `info_view`（交通・電気などのオーバーレイ） |
| 何でも | `run_csharp`（ゲーム内で任意の C# を実行）, `inspect` / `set_value` / `call_method`（リフレクション）, `search_api`（ゲーム API 検索） |

### 座標系

- ワールド座標 x/z（メートル）、y が高さ。マップ中心が (0, 0)
- 5×5 タイル（1 タイル 1920 m）が x, z とも -4800〜4800。開始タイルは中央（-960〜960）
- 角度は度、金額は通貨単位（セントではない）

### run_csharp の例

```csharp
// 最後の式（; なし）の値が JSON で返る
NM.m_segmentCount

// 文も書ける。Log() で出力、Vars は呼び出し間で保持される
var b = BM.m_buildings.m_buffer;
int abandoned = 0;
for (int i = 1; i < b.Length; i++)
    if ((b[i].m_flags & Building.Flags.Abandoned) != 0) abandoned++;
Log("abandoned: " + abandoned);
return abandoned;
```

既定ではシミュレーションスレッドで実行されます（ゲームデータの変更に安全）。Unity オブジェクトや UI、カメラを触る場合は `thread: "main"`。

## セキュリティ

- Mod は `127.0.0.1` のみで待ち受け、`%LOCALAPPDATA%\Colossal Order\Cities_Skylines\CitiesSkylinesMCP\token.txt` のトークンが必要です
- ブラウザからのリクエスト（Origin ヘッダー付き）や不正な Host ヘッダーは拒否します
- `run_csharp` などはゲームプロセス内で任意のコードを実行できます。信頼できるクライアントだけを接続してください

## ファイルとログ

`%LOCALAPPDATA%\Colossal Order\Cities_Skylines\CitiesSkylinesMCP\`

| ファイル | 内容 |
| --- | --- |
| `connection.json` | 起動中のポートとトークン（ブリッジが読む） |
| `token.txt` | 認証トークン |
| `config.json` | 任意。`{"port": 21255}` で待ち受けポートを変更 |
| `mcp.log` | Mod のリクエストログ |
| `screenshots/` | スクリーンショット |

ゲーム本体のログは `Cities_Data\output_log.txt`（`game_log` ツールで読めます）。

## 開発

`build.ps1` を実行すると Mod の DLL が差し替わり、ゲームが起動中なら Mod に再読み込みを指示します（街を読み込み直す必要はありません）。
ゲーム標準のファイル監視による自動リロードは当てにならず、また Mono は同名アセンブリを使い回すため、ビルドごとにアセンブリ名を変えています（ファイル名は `CitiesSkylinesMCP.dll` のまま）。
ブリッジ（`server.mjs`）を変更した場合は Claude Code 側で `/mcp` から再接続してください。

## 既知の注意点

- 水道施設（取水・排水）は建物の接続ノードに水道管がつながって初めて稼働します。`get_object` の `connection_nodes` で位置を確認できます（`build_network` は 48 m 以内なら自動でつなぎます）
- 送電線は建物のすぐ横で終わらせると給電されます。建物に重ねると `ObjectCollision` になります
- ゲームウィンドウの外にマウスがあるとエッジスクロールでカメラが流れることがあります。`screenshot` のカメラ指定はこれを打ち消して撮影します
- `bulldoze` で node を消すと、そのノードにつながる全セグメントも消えます
