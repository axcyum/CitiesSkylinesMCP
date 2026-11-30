<#
  Builds the Cities: Skylines MCP mod and installs it into the game's local Mods folder.

  Usage:
    powershell -ExecutionPolicy Bypass -File build.ps1            # build + install
    powershell -ExecutionPolicy Bypass -File build.ps1 -NoInstall # build only

  Requirements: .NET SDK (any recent version, used only for its Roslyn C# compiler).
  The game itself must be installed (its Managed DLLs are referenced).
#>
param(
    [string]$GameDir = $(if ($env:CS1_GAME_DIR) { $env:CS1_GAME_DIR } else { "C:\Program Files (x86)\Steam\steamapps\common\Cities_Skylines" }),
    [switch]$NoInstall
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$managed = Join-Path $GameDir "Cities_Data\Managed"
if (-not (Test-Path (Join-Path $managed "Assembly-CSharp.dll"))) {
    throw "Cities: Skylines not found at '$GameDir'. Pass -GameDir or set CS1_GAME_DIR."
}

# Locate the newest Roslyn compiler shipped with the .NET SDK
$sdkRoot = Join-Path $env:ProgramFiles "dotnet\sdk"
$csc = Get-ChildItem $sdkRoot -Directory -ErrorAction SilentlyContinue |
    Where-Object { Test-Path (Join-Path $_.FullName "Roslyn\bincore\csc.dll") } |
    Sort-Object { try { [version]($_.Name -replace '-.*$', '') } catch { [version]"0.0" } } -Descending |
    Select-Object -First 1 |
    ForEach-Object { Join-Path $_.FullName "Roslyn\bincore\csc.dll" }
if (-not $csc) { throw "No .NET SDK with Roslyn found under $sdkRoot. Install the .NET SDK." }

$out = Join-Path $root "build"
New-Item -ItemType Directory -Force $out | Out-Null
Get-ChildItem $out -Filter "CitiesSkylinesMCP*.dll" -ErrorAction SilentlyContinue | Remove-Item -Force

# Unique assembly name per build. The game's Mono runtime hands back an already loaded assembly with
# the same simple name (even with another version), so a reload inside the running game would keep
# the old code. The file is still installed as CitiesSkylinesMCP.dll.
$now = Get-Date
$stamp = "{0}_{1}" -f [int]($now - [datetime]"2024-01-01").TotalDays, [int]($now.TimeOfDay.TotalSeconds)
$assemblyName = "CitiesSkylinesMCP_$stamp"
$dll = Join-Path $out "$assemblyName.dll"

$refs = "mscorlib", "System", "System.Core", "UnityEngine", "UnityEngine.UI", "Assembly-CSharp", "ColossalManaged", "ICities"
$sources = @(Get-ChildItem (Join-Path $root "mod\src") -Filter *.cs -Recurse | ForEach-Object { $_.FullName })

$version = "1.0.{0}.{1}" -f [int]($now - [datetime]"2024-01-01").TotalDays, [int]($now.TimeOfDay.TotalSeconds / 2)
$versionFile = Join-Path $out "AssemblyVersion.cs"
Set-Content -Path $versionFile -Value "[assembly: System.Reflection.AssemblyVersion(`"$version`")]" -Encoding UTF8
$sources += $versionFile

$rsp = Join-Path $out "csc.rsp"
$lines = @(
    "-nologo", "-nostdlib+", "-target:library", "-langversion:latest",
    "-optimize+", "-debug-", "-warn:4", "-nowarn:1701,1702,0618,0649,0169,0414",
    "-out:`"$dll`""
)
foreach ($r in $refs) { $lines += "-r:`"$(Join-Path $managed "$r.dll")`"" }
foreach ($s in $sources) { $lines += "`"$s`"" }
Set-Content -Path $rsp -Value $lines -Encoding UTF8

Write-Host "Compiling with $csc"
& dotnet $csc -noconfig "@$rsp"
if ($LASTEXITCODE -ne 0) { throw "Compilation failed" }
Write-Host "Built $dll (assembly $assemblyName, version $version)"

if (-not $NoInstall) {
    $modDir = Join-Path $env:LOCALAPPDATA "Colossal Order\Cities_Skylines\Addons\Mods\CitiesSkylinesMCP"
    New-Item -ItemType Directory -Force $modDir | Out-Null
    Copy-Item $dll (Join-Path $modDir "CitiesSkylinesMCP.dll") -Force
    Write-Host "Installed to $modDir"

    # If the game is running with the mod enabled, ask it to reload the new DLL right away.
    $conn = Join-Path $env:LOCALAPPDATA "Colossal Order\Cities_Skylines\CitiesSkylinesMCP\connection.json"
    if (Test-Path $conn) {
        try {
            $c = Get-Content $conn -Raw | ConvertFrom-Json
            [System.Net.ServicePointManager]::Expect100Continue = $false
            $r = Invoke-RestMethod -Uri "http://127.0.0.1:$($c.port)/rpc" -Method Post -ContentType "application/json" `
                -Headers @{ Authorization = "Bearer $($c.token)" } -Body '{"method":"reload_mod"}' -TimeoutSec 15
            if ($r.ok) { Write-Host "Running game is reloading the mod." }
            else { Write-Host "Game did not reload the mod: $($r.error.message) (restart the game to load the new version)" }
        } catch {
            Write-Host "Game not reachable; the new version loads on next start."
        }
    }
}
