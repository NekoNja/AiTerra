# One-command same-PC multiplayer for Ai terra (Windows): 1 dedicated server + N AI clients (+ optionally your own window).
# Keep this file ASCII-only: Windows PowerShell 5.1 reads BOM-less scripts as GBK.
#
# Quick start (PowerShell, from anywhere):
#   & "<ModSources>\AiTerra\tools\mp\start-mp.ps1"                      server + 2 AI clients, new world "AiTerraWorld"
#   & "<ModSources>\AiTerra\tools\mp\start-mp.ps1" -Human               ... plus a window for you (AI off in that window)
#   & "<ModSources>\AiTerra\tools\mp\start-mp.ps1" -Status              who is running, HTTP ports
#   & "<ModSources>\AiTerra\tools\mp\start-mp.ps1" -Save                save the world now
#   & "<ModSources>\AiTerra\tools\mp\start-mp.ps1" -Stop                save the world, AI clients save + quit, stop the server
#
# What it does:
#   - Every game process gets its own save folder under -Root (Server, AI1, AI2, ..., Human), so they never fight over
#     files. The mods enabled in -SourceDir (your normal tModLoader folder) are copied into each one, with AiTerra enabled.
#   - AI client k listens on HTTP port HttpBase+k-1 (17878, 17879, ...) via AITERRA_HTTP_PORT, has "AI client" (AiClient)
#     switched on, and joins the server automatically. Its character file is <Root>\AIk\Players\ai<k>.plr; if it does not
#     exist the mod creates a new classic character named after -AiNames (AITERRA_NEW_PLAYER).
#   - Your window (-Human) has AiClient off. It uses -HumanPlayer (path to one of your .plr files) or creates -HumanName.
#   - AI windows are muted (sound/music/ambient 0) unless -KeepSound.
#   - Each client also gets its own AITERRA_BOT_PORT (the mod's low-level bridge defaults to 7777, the server's port).
#   - The server creates the world if <Root>\Server\Worlds\<World>.wld is missing (size/difficulty/seed below), saves it
#     every 10 minutes while someone is online, and on -Save / -Stop.
param(
	[switch]$Stop,
	[switch]$Save,
	[switch]$Status,
	[switch]$Force,                      # -Stop: also kill your own window (-Human) without saving your character
	[string]$Root = "",                  # default: <Documents>\My Games\Terraria\AiTerra-MP
	[string]$SourceDir = "",             # default: <Documents>\My Games\Terraria\tModLoader (mods are copied from its Mods folder)
	[string]$TmlDir = "",                # tModLoader install folder; empty = find it through Steam
	[string]$World = "AiTerraWorld",
	[ValidateRange(1, 3)][int]$WorldSize = 2,      # new world only: 1 small, 2 medium, 3 large
	[ValidateRange(0, 3)][int]$Difficulty = 0,     # new world only: 0 classic, 1 expert, 2 master, 3 journey
	[string]$Seed = "",                  # new world only
	[ValidateRange(1, 4)][int]$AiCount = 2,
	[string[]]$AiNames = @("AI-1", "AI-2", "AI-3", "AI-4"),
	[switch]$Human,
	[string]$HumanName = "Player",
	[string]$HumanPlayer = "",           # full path of an existing .plr to play with (e.g. from <SourceDir>\Players)
	[int]$ServerPort = 7777,
	[int]$HttpBase = 17878,
	[int]$BotBase = 7781,
	[switch]$KeepSound,
	[int]$JoinTimeout = 240              # seconds to wait for the AI clients to be in the world
)
$ErrorActionPreference = "Stop"
$docs = [Environment]::GetFolderPath("MyDocuments")
if (-not $Root) { $Root = Join-Path $docs "My Games\Terraria\AiTerra-MP" }
if (-not $SourceDir) { $SourceDir = Join-Path $docs "My Games\Terraria\tModLoader" }
$Root = [IO.Path]::GetFullPath($Root)
$srv = Join-Path $Root "Server"
$lastFile = Join-Path $Root "mp-last.json"
$utf8 = New-Object Text.UTF8Encoding $false
$marker = "-aiterramp"

function Find-TmlDir {
	$steam = $null
	try { $steam = (Get-ItemProperty "HKCU:\Software\Valve\Steam" -ErrorAction Stop).SteamPath } catch { }
	if (-not $steam) { return $null }
	$libs = @($steam)
	$vdf = Join-Path $steam "steamapps\libraryfolders.vdf"
	if (Test-Path $vdf) {
		foreach ($m in [regex]::Matches((Get-Content $vdf -Raw), '"path"\s+"([^"]+)"')) { $libs += ($m.Groups[1].Value -replace '\\\\', '\') }
	}
	foreach ($lib in $libs) {
		$d = Join-Path $lib "steamapps\common\tModLoader"
		if (Test-Path (Join-Path $d "tModLoader.dll")) { return $d }
	}
	return $null
}
function Listening($port) { [bool](Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue) }
# our processes: dotnet running tModLoader.dll with the marker and a save folder under $Root
function MpProcs {
	Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" |
		Where-Object { $_.CommandLine -match [regex]::Escape($marker) -and $_.CommandLine -like "*$Root*" }
}
function ReadLast { if (Test-Path $lastFile) { [IO.File]::ReadAllText($lastFile, [Text.Encoding]::UTF8) | ConvertFrom-Json } else { $null } }

function SaveWorld {
	if (-not (MpProcs | Where-Object { $_.CommandLine -match " -server" })) { "no server running"; return }
	$done = Join-Path $srv "tb_save.done"
	Remove-Item $done -ErrorAction SilentlyContinue
	[IO.File]::WriteAllText((Join-Path $srv "tb_save.request"), "save", $utf8)
	for ($i = 0; $i -lt 60; $i++) {
		Start-Sleep -Seconds 1
		if (Test-Path $done) { "world saved: $([IO.File]::ReadAllText($done, [Text.Encoding]::UTF8))"; return }
	}
	"save: no answer in 60 s (world NOT confirmed saved)"
}

# ---- -Status / -Save / -Stop ------------------------------------------------------------------------------------------
if ($Status) {
	$procs = @(MpProcs)
	if (-not $procs.Count) { "nothing running under $Root"; return }
	foreach ($p in $procs) {
		$kind = if ($p.CommandLine -match " -server") { "server" } elseif ($p.CommandLine -match '-tmlsavedirectory\s+"?([^"]+)"?') { Split-Path $Matches[1] -Leaf } else { "client" }
		"pid $($p.ProcessId)  $kind"
	}
	$last = ReadLast
	if ($last) {
		"server: 127.0.0.1:$($last.ServerPort)  world: $($last.World)"
		foreach ($a in $last.Ai) {
			$state = if (Listening ([int]$a.Http)) { "listening" } else { "not listening" }
			"$($a.Dir): http://127.0.0.1:$($a.Http)  ($state)  character: $($a.Name)"
		}
	}
	return
}
if ($Save) { SaveWorld | Out-Host; return }
if ($Stop) {
	$last = ReadLast
	$human = MpProcs | Where-Object { $_.CommandLine -like "*$(Join-Path $Root 'Human')*" } | Select-Object -First 1
	if ($human -and -not $Force) {
		"your own window (pid $($human.ProcessId)) is still open: save & quit in that window first, then run -Stop again."
		"(-Stop -Force kills it WITHOUT saving your character)"
		return
	}
	SaveWorld | Out-Host
	if ($last) {
		foreach ($a in $last.Ai) {
			if (Listening ([int]$a.Http)) {
				try { Invoke-WebRequest -UseBasicParsing -Method Post -Uri "http://127.0.0.1:$($a.Http)/quit" -Body "{}" -TimeoutSec 5 | Out-Null; "$($a.Dir): quit sent (saves its character)" } catch { }
			}
		}
	}
	for ($i = 0; $i -lt 30; $i++) { Start-Sleep -Seconds 1; if (-not (MpProcs | Where-Object { $_.CommandLine -notmatch " -server" })) { break } }
	MpProcs | ForEach-Object { Stop-Process -Id $_.ProcessId -Force; "stopped pid $($_.ProcessId)" }
	return
}

# ---- start -------------------------------------------------------------------------------------------------------------
if (-not $TmlDir) { $TmlDir = Find-TmlDir }
if (-not $TmlDir -or -not (Test-Path (Join-Path $TmlDir "tModLoader.dll"))) {
	throw "tModLoader not found through Steam. Pass its install folder: -TmlDir '<Steam library>\steamapps\common\tModLoader'"
}
$dotnet = Join-Path $TmlDir "dotnet\dotnet.exe"
if (-not (Test-Path $dotnet)) { $dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source }
if (-not $dotnet) { throw "no dotnet found (tModLoader normally ships one in $TmlDir\dotnet; start tModLoader once from Steam)" }
if (-not (Test-Path (Join-Path $SourceDir "Mods\enabled.json"))) {
	throw "$SourceDir\Mods\enabled.json not found. Start tModLoader once and enable Ai terra, or pass -SourceDir <your tModLoader save folder>."
}
if ($AiNames.Count -lt $AiCount) { throw "-AiNames has $($AiNames.Count) names but -AiCount is $AiCount" }
if ($HumanPlayer -and -not (Test-Path $HumanPlayer)) { throw "-HumanPlayer file not found: $HumanPlayer" }

$running = @(MpProcs)
if ($running.Count) { "already running under $Root (use -Stop first or -Status):"; $running | ForEach-Object { "  pid $($_.ProcessId)" }; return }
$ports = @($ServerPort)
for ($k = 1; $k -le $AiCount; $k++) { $ports += @(($HttpBase + $k - 1), ($BotBase + $k - 1)) }
if ($Human) { $ports += @(($HttpBase + $AiCount), ($BotBase + $AiCount)) }
foreach ($p in $ports) { if (Listening $p) { throw "port $p is already in use (another game or program). Pick other ports: -ServerPort / -HttpBase / -BotBase" } }

# mods: copy the enabled list and the local .tmod files (Workshop mods are found from any save folder)
$srcMods = Join-Path $SourceDir "Mods"
$enabled = @([regex]::Matches([IO.File]::ReadAllText((Join-Path $srcMods "enabled.json")), '"([^"]+)"') | ForEach-Object { $_.Groups[1].Value })
if ($enabled -notcontains "AiTerra") { $enabled += "AiTerra" }
if (-not (Test-Path (Join-Path $srcMods "AiTerra.tmod"))) { "note: no AiTerra.tmod in $srcMods - assuming Ai terra is installed from the Steam Workshop" }
function PrepareDir($dir, [bool]$aiClient, [bool]$mute) {
	foreach ($sub in "Mods", "ModConfigs", "Players", "Worlds") { New-Item -ItemType Directory -Force (Join-Path $dir $sub) | Out-Null }
	$list = "[`r`n" + (($enabled | ForEach-Object { "  `"$_`"" }) -join ",`r`n") + "`r`n]"
	[IO.File]::WriteAllText((Join-Path $dir "Mods\enabled.json"), $list, $utf8)
	foreach ($m in $enabled) {
		$t = Join-Path $srcMods "$m.tmod"
		if (Test-Path $t) { Copy-Item $t (Join-Path $dir "Mods\$m.tmod") -Force }
	}
	# game settings (language, controls): copy yours once, then mute AI windows
	$cfg = Join-Path $dir "config.json"
	if (-not (Test-Path $cfg) -and (Test-Path (Join-Path $SourceDir "config.json"))) { Copy-Item (Join-Path $SourceDir "config.json") $cfg }
	if ($mute -and (Test-Path $cfg)) {
		$t = [IO.File]::ReadAllText($cfg, [Text.Encoding]::UTF8)
		$t = [regex]::Replace($t, '"(VolumeSound|VolumeAmbient|VolumeMusic)"\s*:\s*[0-9.eE+-]+', '"$1": 0.0')
		[IO.File]::WriteAllText($cfg, $t, $utf8)
	}
	# Ai terra settings: start from yours, then set AiClient for this window
	$mc = Join-Path $dir "ModConfigs\AiTerra_Config.json"
	$srcMc = Join-Path $SourceDir "ModConfigs\AiTerra_Config.json"
	if (-not (Test-Path $mc) -and (Test-Path $srcMc)) { Copy-Item $srcMc $mc }
	$val = if ($aiClient) { "true" } else { "false" }
	if (Test-Path $mc) {
		$t = [IO.File]::ReadAllText($mc, [Text.Encoding]::UTF8)
		if ($t -match '"AiClient"\s*:') { $t = [regex]::Replace($t, '"AiClient"\s*:\s*(true|false)', "`"AiClient`": $val") }
		else { $t = ([regex]'^\s*\{').Replace($t, "{`r`n  `"AiClient`": $val,", 1) }
		[IO.File]::WriteAllText($mc, $t, $utf8)
	}
	else { [IO.File]::WriteAllText($mc, "{`r`n  `"AiClient`": $val`r`n}", $utf8) }
}

# 1. server
PrepareDir $srv $false $true
$wld = Join-Path $srv "Worlds\$World.wld"
$sargs = @("tModLoader.dll", "-server", $marker, "1", "-tmlsavedirectory", "`"$srv`"", "-world", "`"$wld`"", "-port", "$ServerPort", "-players", "8", "-noupnp")
if (-not (Test-Path $wld)) {
	# the dedicated server ignores -difficulty on the command line; it is only read from a config file
	$cfg = Join-Path $srv "serverconfig-create.txt"
	$lines = "world=$wld`r`nautocreate=$WorldSize`r`nworldname=$World`r`ndifficulty=$Difficulty`r`n"
	if ($Seed) { $lines += "seed=$Seed`r`n" }
	[IO.File]::WriteAllText($cfg, $lines, $utf8)
	$sargs += @("-config", "`"$cfg`"")
	"world $World not found -> creating it (size $WorldSize, difficulty $Difficulty), this takes a few minutes"
}
$s = Start-Process $dotnet -WorkingDirectory $TmlDir -PassThru -ArgumentList $sargs
"server pid $($s.Id), waiting for port $ServerPort ..."
$ok = $false
for ($i = 0; $i -lt 300; $i++) {
	Start-Sleep -Seconds 2
	if (Listening $ServerPort) { $ok = $true; break }
	if ($s.HasExited) { break }
}
if (-not $ok) { throw "the server did not open port $ServerPort (look at its console window; log: $TmlDir\tModLoader-Logs\server.log)" }
"server up: 127.0.0.1:$ServerPort, world $wld"

# 2. clients (environment variables are inherited by the started process)
function StartClient($dir, $plr, $newName, $http, $bot) {
	$env:AITERRA_HTTP_PORT = "$http"
	$env:AITERRA_BOT_PORT = "$bot"
	if ($newName) { $env:AITERRA_NEW_PLAYER = $newName } else { Remove-Item Env:AITERRA_NEW_PLAYER -ErrorAction SilentlyContinue }
	$a = @("tModLoader.dll", $marker, "1", "-tmlsavedirectory", "`"$dir`"", "-join", "127.0.0.1", "-port", "$ServerPort", "-player", "`"$plr`"")
	$p = Start-Process $dotnet -WorkingDirectory $TmlDir -PassThru -ArgumentList $a
	Remove-Item Env:AITERRA_HTTP_PORT, Env:AITERRA_BOT_PORT, Env:AITERRA_NEW_PLAYER -ErrorAction SilentlyContinue
	return $p
}
$ai = @()
for ($k = 1; $k -le $AiCount; $k++) {
	$dir = Join-Path $Root "AI$k"
	PrepareDir $dir $true (-not $KeepSound)
	$plr = Join-Path $dir "Players\ai$k.plr"
	$name = $AiNames[$k - 1]
	$http = $HttpBase + $k - 1
	$p = StartClient $dir $plr $name $http ($BotBase + $k - 1)
	"AI$k pid $($p.Id): character '$name' ($plr), HTTP http://127.0.0.1:$http"
	$ai += [pscustomobject]@{ Dir = "AI$k"; Name = $name; Http = $http; Bot = $BotBase + $k - 1; Player = $plr }
	Start-Sleep -Seconds 5
}
if ($Human) {
	$dir = Join-Path $Root "Human"
	PrepareDir $dir $false $false
	$plr = if ($HumanPlayer) { [IO.Path]::GetFullPath($HumanPlayer) } else { Join-Path $dir "Players\human.plr" }
	$newName = if ($HumanPlayer) { "" } else { $HumanName }
	$p = StartClient $dir $plr $newName ($HttpBase + $AiCount) ($BotBase + $AiCount)
	"your window pid $($p.Id): character $plr (AI is off in this window)"
}
$o = [ordered]@{ World = $World; ServerPort = $ServerPort; Ai = $ai; Human = [bool]$Human }
[IO.File]::WriteAllText($lastFile, ($o | ConvertTo-Json -Depth 4), $utf8)

# 3. -join fails silently (the window just stays on the menu): poll each AI's /team until its feet leave the menu
"waiting for the AI clients to enter the world (loading mods takes a while) ..."
$inWorld = @{}
$deadline = (Get-Date).AddSeconds($JoinTimeout)
while ($inWorld.Count -lt $ai.Count -and (Get-Date) -lt $deadline) {
	foreach ($a in $ai) {
		if ($inWorld.ContainsKey($a.Dir)) { continue }
		try {
			$t = Invoke-RestMethod -Uri "http://127.0.0.1:$($a.Http)/team" -TimeoutSec 2
			$f = $t.me.feet
			if ($f -and $f[0] -gt 10 -and $f[1] -gt 10) { $inWorld[$a.Dir] = $true; "$($a.Dir) ($($a.Name)) is in the world at ($($f[0]),$($f[1])), http://127.0.0.1:$($a.Http)" }
		} catch { }
	}
	if ($inWorld.Count -lt $ai.Count) { Start-Sleep -Seconds 3 }
}
foreach ($a in $ai) {
	if (-not $inWorld.ContainsKey($a.Dir)) { "WARNING: $($a.Dir) is not in the world after $JoinTimeout s. In its window: Multiplayer > Join via IP > 127.0.0.1, port $ServerPort. Log: $TmlDir\tModLoader-Logs" }
}
""
"ready. Give each AI agent its own address:"
foreach ($a in $ai) { "  $($a.Name): http://127.0.0.1:$($a.Http)" }
"stop everything (saves the world and the AI characters): & `"$PSCommandPath`" -Stop"
