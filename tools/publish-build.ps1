# Build the Steam Workshop (publish) version of AiTerra ("Ai terra") and check it.
# NOTE: keep this file ASCII-only. Windows PowerShell 5.1 reads BOM-less scripts as GBK.
# Adapted from Port145\tools\publish-build.ps1.
#
# Usage (from PowerShell):
#   & "<mod folder>\tools\publish-build.ps1"                 build + check, prints how to publish
#
# What it does:
#   0. Cross-platform source checks (Linux / macOS / Steam Deck players):
#        - Main.RunOnMainThread / Main.QueueMainThreadAction outside Infra\MainThread.cs (they do not catch exceptions;
#          one throw there crashes the whole game) -> use MainThread.Queue
#        - a string with a backslash given to Path. / File. / Directory. on the same line (not a separator off Windows)
#        - the offline-test compile constants (DAY2_LIVE_TEST, NAV_PLANT_LIVE_TEST) defined anywhere outside the csproj switch
#   1. Copies the mod source to a staging folder whose path does not contain the Windows user name
#      (tModLoader writes the source folder path into the .tmod "Info" file; the pdb keeps source paths).
#      tests\, docs\, scripts\, tools\, integrations\, Nav\Core\tests\, bin\, obj\, .env* are not copied.
#   2. Builds with -p:AiTerraPublish=true (PathMap + -tmlsavedirectory, see AiTerra.csproj) into a separate save dir.
#      It refuses the main save dir.
#   3. Lists the files inside the .tmod and checks:
#        - no image / audio files except our own icon (Re-Logic assets must not be shipped);
#        - Info / dll / pdb do not contain the user name or local paths;
#        - the dll has no offline-test fixtures (Day2LiveFixture, NavPlantLiveFixture);
#        - description.txt and LICENSE are packed (CC BY-NC-SA 4.0 notice; LICENSES/ holds the upstream MIT and wiki notices; includeSource=true ships code);
#        - no .env / scripts / tests files are packed.
#   4. Prints how to start tModLoader on that save dir and publish.
param(
	# Anywhere without the Windows user name in the path (the .tmod records the source path).
	[string]$PublishDir = (Join-Path $env:SystemDrive "AiTerraPublish"),
	# tModLoader install folder; empty = look it up from Steam (registry SteamPath + libraryfolders.vdf).
	[string]$TmlDir = ""
)
$ErrorActionPreference = "Stop"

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
if (-not $TmlDir) { $TmlDir = Find-TmlDir }
if (-not $TmlDir -or -not (Test-Path (Join-Path $TmlDir "tModLoader.dll"))) {
	throw "tModLoader not found. Pass its install folder: -TmlDir '<Steam library>\steamapps\common\tModLoader'"
}
$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet) { throw "dotnet (.NET 8 SDK) not found on PATH." }

$ModDir = Split-Path $PSScriptRoot -Parent
$ModName = Split-Path $ModDir -Leaf
if ($ModName -ne "AiTerra") { throw "Expected the mod folder to be named AiTerra (tModLoader requires folder = internal name), got '$ModName'." }
$userLeaf = Split-Path $env:USERPROFILE -Leaf
$gameDir = "$env:USERPROFILE\Documents\My Games\Terraria"
$StageRoot = Join-Path $PublishDir "ModSources"
$Stage = Join-Path $StageRoot $ModName
$failures = New-Object System.Collections.Generic.List[string]

function Normalize([string]$p) { return [IO.Path]::GetFullPath($p).TrimEnd('\').ToLowerInvariant() }

# ---- sanity ------------------------------------------------------------------------------------------------------
if ((Normalize $PublishDir) -eq (Normalize "$gameDir\tModLoader")) { throw "PublishDir must not be the main save dir." }
if ($PublishDir -match [regex]::Escape($userLeaf) -or $PublishDir -match '\\Users\\') {
	throw "PublishDir '$PublishDir' contains the user folder; pick a path without the Windows user name (the .tmod records the source path under it)."
}
if ((Normalize $StageRoot).StartsWith((Normalize $ModDir))) { throw "StageRoot must be outside the mod folder." }
$targets = Join-Path (Split-Path $ModDir -Parent) "tModLoader.targets"
if (-not (Test-Path $targets)) { throw "Missing $targets (tModLoader writes it into ModSources)." }

# ---- 0. cross-platform source checks -----------------------------------------------------------------------------
"[0/4] cross-platform source checks"
$skip = '^(bin|obj|tests|docs|scripts|tools|integrations|\.git)\\|^Nav\\Core\\tests\\|\\(bin|obj)_[^\\]*\\'
$srcFiles = Get-ChildItem $ModDir -Recurse -Filter *.cs | Where-Object { $_.FullName.Substring($ModDir.TrimEnd('\').Length + 1) -notmatch $skip }
$xp = New-Object System.Collections.Generic.List[string]
foreach ($f in $srcFiles) {
	$rel = $f.FullName.Substring($ModDir.TrimEnd('\').Length + 1)
	$lines = [IO.File]::ReadAllLines($f.FullName)
	for ($i = 0; $i -lt $lines.Length; $i++) {
		$l = $lines[$i]
		if ($l -match '^\s*//' -or $l -match '//\s*xplat-ok') { continue }
		if ($rel -ne 'Infra\MainThread.cs' -and $l -match 'Main\.(RunOnMainThread|QueueMainThreadAction)\(') { $xp.Add("${rel}:$($i+1) Main.$($Matches[1]) does not catch exceptions - use MainThread.Queue") }
		if ($l -match '\b(Path|File|Directory)\.[A-Za-z]+\(' -and $l -notmatch 'Regex' -and ($l -match '@"[^"]*\\[^"]*"' -or $l -match '"[^"]*\\\\[^"]*"')) { $xp.Add("${rel}:$($i+1) backslash inside a string given to Path/File/Directory - not a separator on Linux/macOS (use Path.Combine)") }
		if ($l -match '^\s*#define\s+(DAY2_LIVE_TEST|NAV_PLANT_LIVE_TEST)') { $xp.Add("${rel}:$($i+1) defines the offline-test constant $($Matches[1])") }
	}
}
if ($xp.Count -gt 0) { foreach ($x in $xp) { $failures.Add("cross-platform: $x") }; "      found $($xp.Count) problem(s), listed at the end" }
else { "      ok   no problems in $($srcFiles.Count) source files" }

# ---- 1. staging copy ---------------------------------------------------------------------------------------------
"[1/4] staging copy -> $Stage"
New-Item -ItemType Directory -Force $StageRoot | Out-Null
robocopy $ModDir $Stage /MIR /XD bin obj .vs .git docs tests scripts tools integrations (Join-Path $ModDir "Nav\Core\tests") /XF .env ".env.*" "*.bak*" /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw "robocopy failed ($LASTEXITCODE)" }
Get-ChildItem $Stage -Recurse -Directory | Where-Object { $_.Name -match '^(bin|obj)_' } | Remove-Item -Recurse -Force
Copy-Item $targets (Join-Path $StageRoot "tModLoader.targets") -Force

# ---- 2. build ----------------------------------------------------------------------------------------------------
"[2/4] building into $PublishDir"
New-Item -ItemType Directory -Force (Join-Path $PublishDir "Mods") | Out-Null
$tmod = Join-Path $PublishDir "Mods\$ModName.tmod"
Remove-Item $tmod -ErrorAction SilentlyContinue
Remove-Item (Join-Path $Stage "obj") -Recurse -Force -ErrorAction SilentlyContinue
$env:DOTNET_ROLL_FORWARD = "Major"
$env:ExtraBuildModFlags = "-tmlsavedirectory `"$PublishDir`""   # belt and braces: the csproj sets it too
$out = & $dotnet build (Join-Path $Stage "$ModName.csproj") -c Release -nologo -v:m "-p:AiTerraPublish=true" "-p:AiTerraSaveDir=$PublishDir" 2>&1
if ($LASTEXITCODE -ne 0 -or -not (Test-Path $tmod)) {
	$out | ForEach-Object { "$_" } | Where-Object { $_ -match "error" } | Select-Object -First 40 | ForEach-Object { "      $_" }
	throw "BUILD FAILED (exit $LASTEXITCODE)"
}
"      built $tmod ($([math]::Round((Get-Item $tmod).Length / 1MB, 2)) MB)"

# ---- 3. check the .tmod ------------------------------------------------------------------------------------------
"[3/4] checking the .tmod"
$fs = [IO.File]::OpenRead($tmod)
try {
	$br = New-Object IO.BinaryReader($fs)
	if ([Text.Encoding]::ASCII.GetString($br.ReadBytes(4)) -ne "TMOD") { throw "not a .tmod file" }
	$tmlVersion = $br.ReadString()
	$null = $br.ReadBytes(20); $null = $br.ReadBytes(256); $null = $br.ReadInt32()
	$modName = $br.ReadString(); $modVersion = $br.ReadString()
	$count = $br.ReadInt32()
	$entries = @()
	for ($i = 0; $i -lt $count; $i++) {
		$entries += [pscustomobject]@{ Name = $br.ReadString(); Length = $br.ReadInt32(); Compressed = $br.ReadInt32(); Offset = 0L }
	}
	$offset = $fs.Position
	foreach ($e in $entries) { $e.Offset = $offset; $offset += $e.Compressed }

	function Read-Entry($e) {
		$fs.Seek($e.Offset, [IO.SeekOrigin]::Begin) | Out-Null
		$raw = $br.ReadBytes($e.Compressed)
		if ($e.Length -eq $e.Compressed) { return $raw }
		$ms = New-Object IO.MemoryStream(, $raw)
		$ds = New-Object IO.Compression.DeflateStream($ms, [IO.Compression.CompressionMode]::Decompress)
		$outMs = New-Object IO.MemoryStream
		$ds.CopyTo($outMs); $ds.Dispose()
		return $outMs.ToArray()
	}

	"      $modName $modVersion (tML $tmlVersion), $count files:"
	$groups = $entries | Group-Object { $ext = [IO.Path]::GetExtension($_.Name).ToLowerInvariant(); if ($ext) { $ext } else { "(none)" } } | Sort-Object Count -Descending
	foreach ($g in $groups) { "        {0,-8} {1,4} files  {2,8:N0} KB" -f $g.Name, $g.Count, (($g.Group | Measure-Object Length -Sum).Sum / 1KB) }
	$listFile = Join-Path $StageRoot "tmod-file-list.txt"
	[IO.File]::WriteAllLines($listFile, ($entries | ForEach-Object { "{0}`t{1}" -f $_.Name, $_.Length }))
	"      full list: $listFile"

	# 3a. image / audio files (only our own icon is allowed)
	$mediaExt = @(".png", ".rawimg", ".xnb", ".jpg", ".jpeg", ".gif", ".bmp", ".wav", ".ogg", ".mp3", ".xwb", ".xsb", ".xgs")
	$allowed = @("icon.png", "icon.rawimg", "icon_small.png", "icon_small.rawimg")
	foreach ($m in ($entries | Where-Object { $mediaExt -contains [IO.Path]::GetExtension($_.Name).ToLowerInvariant() })) {
		if ($allowed -contains $m.Name) { "      ok   own icon: $($m.Name)" }
		else { $failures.Add("image/audio file packaged (check its origin): $($m.Name)") }
	}

	# 3b. whitelist: anything else (backups such as *.bak / *.claude-bak / *.prev-debug, scripts, .env) must not ship
	$okExt = @(".cs", ".json", ".hjson", ".png", ".rawimg", ".dll", ".pdb", ".txt")
	$okName = @("Info", "LICENSE")
	foreach ($e in $entries) {
		$ext = [IO.Path]::GetExtension($e.Name).ToLowerInvariant()
		if (($okName -notcontains $e.Name -and $okExt -notcontains $ext) -or $e.Name -match '(^|/)\.env' -or $e.Name -match '^(tests|scripts|docs|tools|integrations)/') { $failures.Add("must not be packaged: $($e.Name)") }
	}

	# 3c. user name / local paths in Info, dll, pdb
	foreach ($name in @("Info", "$ModName.dll", "$ModName.pdb")) {
		$needles = @($userLeaf, "\Users\", "My Games")
		if ($name -ne "Info") { $needles += @("ModSources", (Split-Path $ModDir -Parent)) }
		$e = $entries | Where-Object { $_.Name -eq $name } | Select-Object -First 1
		if (-not $e) { if ($name -ne "$ModName.pdb") { $failures.Add("missing $name in .tmod") }; continue }
		$bytes = Read-Entry $e
		$utf8 = [Text.Encoding]::UTF8.GetString($bytes)
		$utf16 = [Text.Encoding]::Unicode.GetString($bytes)
		$hits = @($needles | Where-Object { $utf8.IndexOf($_, [StringComparison]::OrdinalIgnoreCase) -ge 0 -or $utf16.IndexOf($_, [StringComparison]::OrdinalIgnoreCase) -ge 0 })
		if ($hits.Count -gt 0) { $failures.Add("$name contains: $($hits -join ', ')") } else { "      ok   $name has no user name / local path" }
		if ($name -eq "$ModName.dll") {
			$typeNames = $null
			try {
				$cecil = Get-ChildItem (Join-Path $TmlDir "Libraries\mono.cecil") -Recurse -Filter Mono.Cecil.dll -ErrorAction Stop |
					Where-Object { $_.FullName -match 'netstandard2' } | Select-Object -First 1
				Add-Type -Path $cecil.FullName
				$asmDef = [Mono.Cecil.AssemblyDefinition]::ReadAssembly((New-Object IO.MemoryStream(, $bytes)))
				$typeNames = @{}
				$queue = New-Object System.Collections.Generic.Queue[object]
				foreach ($t in $asmDef.MainModule.Types) { $queue.Enqueue($t) }
				while ($queue.Count -gt 0) { $t = $queue.Dequeue(); $typeNames[$t.Name] = $true; foreach ($nt in $t.NestedTypes) { $queue.Enqueue($nt) } }
				"      ok   read $($typeNames.Count) types from the dll with Mono.Cecil"
			}
			catch { "      (Mono.Cecil not usable: $($_.Exception.Message); falling back to a string search)" }
			foreach ($fixture in @("Day2LiveFixture", "NavPlantLiveFixture")) {
				$present = if ($typeNames) { $typeNames.ContainsKey($fixture) } else { $utf8.Contains([string][char]0 + $fixture + [char]0) }
				if ($present) { $failures.Add("dll contains the offline-test fixture $fixture") }
			}
		}
	}
	foreach ($need in @("description.txt", "LICENSE")) {
		if (-not ($entries | Where-Object { $_.Name -eq $need })) { $failures.Add("$need is not inside the .tmod") } else { "      ok   $need is packed" }
	}
}
finally { $fs.Dispose() }

Remove-Item (Join-Path $Stage "obj") -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item (Join-Path $Stage "bin") -Recurse -Force -ErrorAction SilentlyContinue

if ($failures.Count -gt 0) {
	$failed = "$tmod.check-failed"
	Move-Item $tmod $failed -Force
	"CHECK FAILED (renamed to $failed so it cannot be published):"
	$failures | ForEach-Object { "  - $_" }
	exit 1
}
"      all checks passed"

# a brand-new save dir stops at the first-launch language screen; reuse the main save dir's settings (read-only copy)
$cfg = Join-Path $PublishDir "config.json"
$mainCfg = "$gameDir\tModLoader\config.json"
if (-not (Test-Path $cfg) -and (Test-Path $mainCfg)) { Copy-Item $mainCfg $cfg; "      copied settings (config.json) from the main save dir" }

# ---- 4. how to publish -------------------------------------------------------------------------------------------
@"
[4/4] how to publish
  1. Keep Steam running. Close any tModLoader that uses this save dir.
  2. Start tModLoader on the publish save dir (the main save dir is not touched):
       Start-Process -FilePath "$TmlDir\dotnet\dotnet.exe" -ArgumentList 'tModLoader.dll','-tmlsavedirectory','"$PublishDir"' -WorkingDirectory "$TmlDir"
  3. Workshop > Develop Mods > $ModName > Publish. Do NOT click Build there (it would rebuild without the publish settings).
     The icon comes from $Stage (icon_workshop.png or icon.png), the description from description.txt in the .tmod,
     and the change notes from changelog.txt in $Stage if it exists.
  4. Publish as Private / Friends-only first, subscribe from another save dir to check it loads, then decide on Public.
"@
