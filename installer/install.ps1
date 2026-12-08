# Installs Couch Party into Zeepkist, with BepInEx and ZeepSDK if the game doesn't have them yet, and sets up
# sync. Run it again to repair; -Uninstall takes out everything it put in.
#
# From the internet (PowerShell, no download by hand):
#   irm https://github.com/matiasraisanen/zeepkist-mod-couch-party/releases/latest/download/install.ps1 | iex
#   & ([scriptblock]::Create((irm https://github.com/matiasraisanen/zeepkist-mod-couch-party/releases/latest/download/install.ps1))) -Uninstall
# BepInEx comes from its GitHub release; ZeepSDK (MIT) and Couch Party from Couch Party's latest release.
#
# From a bundle (installer/make-bundle.sh: Install.cmd / Uninstall.cmd next to a files\ folder): the files are
# taken from there instead, and a bundle can also bring the Cartographer, its settings, maps and the sync address.
#
# Keep this file ASCII only: Windows PowerShell 5.1 reads a script without a BOM as ANSI.
param(
    [switch]$Uninstall,
    [string]$Address = "",     # the sync server's address; asked for when empty (a bundle brings it)
    [string]$GameDir = "",     # the Zeepkist folder; found through Steam when empty
    [string]$LevelsDir = "",   # the game's Levels folder; %APPDATA%\Zeepkist\Levels when empty
    [string]$Key = "",         # this PC's sync key; asked for when empty
    [switch]$KeepData          # uninstall: don't ask about Couch Party's saved stats, keep them
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$here = $PSScriptRoot
$files = $null
if ($here -and (Test-Path -LiteralPath (Join-Path $here 'files\plugins\CouchParty.dll'))) { $files = Join-Path $here 'files' }
$manifestRel = 'BepInEx\couchparty-install.txt'
$repo = 'matiasraisanen/zeepkist-mod-couch-party'
$bepinexZip = 'https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.5/BepInEx_win_x64_5.4.23.5.zip'
$uninstallHint = '& ([scriptblock]::Create((irm https://github.com/' + $repo + '/releases/latest/download/install.ps1))) -Uninstall'
$utf8 = New-Object System.Text.UTF8Encoding $false

function Say([string]$text, [string]$colour = 'Gray') { Write-Host $text -ForegroundColor $colour }
function Fail([string]$text) { Write-Host ''; Write-Host $text -ForegroundColor Red; exit 1 }

function Find-Zeepkist {
    $roots = @()
    foreach ($k in 'HKCU:\Software\Valve\Steam', 'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam', 'HKLM:\SOFTWARE\Valve\Steam') {
        $p = Get-ItemProperty $k -ErrorAction SilentlyContinue
        if ($p) { foreach ($v in @($p.SteamPath, $p.InstallPath)) { if ($v) { $roots += ($v -replace '/', '\') } } }
    }
    foreach ($d in Get-PSDrive -PSProvider FileSystem -ErrorAction SilentlyContinue) {
        $roots += (Join-Path $d.Root 'Program Files (x86)\Steam')
        $roots += (Join-Path $d.Root 'Steam')
        $roots += (Join-Path $d.Root 'SteamLibrary')
    }
    $libs = @()
    foreach ($r in ($roots | Select-Object -Unique)) {
        $libs += $r
        $vdf = Join-Path $r 'steamapps\libraryfolders.vdf'
        if (Test-Path -LiteralPath $vdf) {
            $text = [IO.File]::ReadAllText($vdf)
            foreach ($m in [regex]::Matches($text, '"path"\s+"([^"]+)"')) { $libs += ($m.Groups[1].Value -replace '\\\\', '\') }
        }
    }
    foreach ($l in ($libs | Select-Object -Unique)) {
        $d = Join-Path $l 'steamapps\common\Zeepkist'
        if (Test-Path -LiteralPath (Join-Path $d 'Zeepkist.exe')) { return $d }
    }
    return $null
}

function Get-GameDir {
    if ($GameDir) {
        if (-not (Test-Path -LiteralPath (Join-Path $GameDir 'Zeepkist.exe'))) { Fail "No Zeepkist.exe in $GameDir" }
        return (Resolve-Path -LiteralPath $GameDir).Path
    }
    $found = Find-Zeepkist
    if ($found) { return $found }
    Say "Couldn't find Zeepkist through Steam." Yellow
    Say "In Steam: right-click Zeepkist > Manage > Browse local files. Copy the folder's address from the top of that window, paste it here and press Enter:" Yellow
    while ($true) {
        $answer = (Read-Host).Trim().Trim('"')
        if ($answer -and (Test-Path -LiteralPath (Join-Path $answer 'Zeepkist.exe'))) { return (Resolve-Path -LiteralPath $answer).Path }
        Say "There's no Zeepkist.exe in that folder. Try again:" Yellow
    }
}

function Wait-GameClosed {
    while (Get-Process -Name 'Zeepkist' -ErrorAction SilentlyContinue) {
        Say 'Zeepkist is running. Close the game, then press Enter.' Yellow
        [void](Read-Host)
    }
}

# Sets key = value lines in one [section] of a BepInEx .cfg file, adding the section or the line when missing.
function Set-CfgValues([string]$path, [string]$section, [System.Collections.IDictionary]$values) {
    $lines = New-Object System.Collections.Generic.List[string]
    if (Test-Path -LiteralPath $path) { $lines.AddRange([string[]][IO.File]::ReadAllLines($path)) }
    $start = $lines.IndexOf("[$section]")
    if ($start -lt 0) {
        if ($lines.Count -gt 0) { $lines.Add('') }
        $lines.Add("[$section]")
        $start = $lines.Count - 1
    }
    foreach ($k in $values.Keys) {
        $end = $lines.Count
        for ($i = $start + 1; $i -lt $lines.Count; $i++) { if ($lines[$i].StartsWith('[')) { $end = $i; break } }
        $line = "$k = $($values[$k])"
        $done = $false
        for ($i = $start + 1; $i -lt $end; $i++) {
            if ($lines[$i] -match ('^' + [regex]::Escape($k) + '\s*=')) { $lines[$i] = $line; $done = $true; break }
        }
        if (-not $done) {
            $at = $end
            while ($at -gt $start + 1 -and $lines[$at - 1].Trim() -eq '') { $at-- }
            $lines.Insert($at, $line)
        }
    }
    [IO.File]::WriteAllLines($path, $lines, $utf8)
}

function Get-CfgValue([string]$path, [string]$section, [string]$key) {
    if (-not (Test-Path -LiteralPath $path)) { return '' }
    $in = $false
    foreach ($l in [IO.File]::ReadAllLines($path)) {
        if ($l.StartsWith('[')) { $in = ($l -eq "[$section]"); continue }
        if ($in -and $l -match ('^' + [regex]::Escape($key) + '\s*=\s*(.*)$')) { return $Matches[1].Trim() }
    }
    return ''
}

# What this script put on the PC, so Uninstall.cmd takes out exactly that.
$script:added = New-Object System.Collections.Generic.List[string]

function Copy-Tree([string]$src, [string]$dst) {
    $src = (Resolve-Path -LiteralPath $src).Path.TrimEnd('\')
    foreach ($f in Get-ChildItem -LiteralPath $src -Recurse -Force -File) {
        $target = Join-Path $dst $f.FullName.Substring($src.Length + 1)
        $dir = Split-Path -Parent $target
        if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
        if (-not (Test-Path -LiteralPath $target)) { $script:added.Add("file`t$target") }
        Copy-Item -LiteralPath $f.FullName -Destination $target -Force
    }
}

function New-Dir([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) {
        New-Item -ItemType Directory -Path $path -Force | Out-Null
        $script:added.Add("dir`t$path")
    }
}

# Downloads what a bundle would bring, laid out the same way: files\bepinex, files\zeepsdk, files\plugins.
function Get-WebFiles {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    $root = Join-Path ([IO.Path]::GetTempPath()) ('couchparty-install-' + [guid]::NewGuid().ToString('N'))
    $dl = Join-Path $root 'download'
    New-Item -ItemType Directory -Force -Path $dl, "$root\files\bepinex", "$root\files\zeepsdk", "$root\files\plugins" | Out-Null
    $latest = "https://github.com/$repo/releases/latest/download"
    Say 'Downloading BepInEx, ZeepSDK and Couch Party...'
    Invoke-WebRequest -UseBasicParsing -Uri $bepinexZip -OutFile "$dl\bepinex.zip"
    Invoke-WebRequest -UseBasicParsing -Uri "$latest/ZeepSDK.zip" -OutFile "$dl\zeepsdk.zip"
    Invoke-WebRequest -UseBasicParsing -Uri "$latest/CouchParty.dll" -OutFile "$root\files\plugins\CouchParty.dll"
    Expand-Archive -LiteralPath "$dl\bepinex.zip" -DestinationPath "$root\files\bepinex" -Force
    Expand-Archive -LiteralPath "$dl\zeepsdk.zip" -DestinationPath "$root\files\zeepsdk" -Force
    Remove-Item -LiteralPath "$root\files\bepinex\changelog.txt" -ErrorAction SilentlyContinue
    if (-not (Test-Path -LiteralPath "$root\files\zeepsdk\ZeepSDK.dll")) { Fail 'The ZeepSDK download has no ZeepSDK.dll.' }
    return $root
}

function Install {
    $temp = $null
    if ($files) {
        Get-ChildItem -LiteralPath $here -Recurse -File | Unblock-File -ErrorAction SilentlyContinue
    } elseif ($here -and (Test-Path -LiteralPath (Join-Path $here 'Install.cmd'))) {
        Fail "The installer's files aren't next to it. Extract the whole zip first (right-click it > Extract All), then run Install.cmd from the extracted folder."
    }

    $game = Get-GameDir
    Say "Zeepkist: $game"
    Wait-GameClosed
    if (-not $files) {
        $temp = Get-WebFiles
        $script:files = Join-Path $temp 'files'
    }
    try { Install-Files $game }
    finally { if ($temp) { Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue } }
}

function Install-Files([string]$game) {
    $plugins = Join-Path $game 'BepInEx\plugins'
    $config = Join-Path $game 'BepInEx\config'

    # BepInEx (the mod loader). Kept as it is if the game already has it.
    if ((Test-Path -LiteralPath (Join-Path $game 'BepInEx\core\BepInEx.dll')) -and (Test-Path -LiteralPath (Join-Path $game 'winhttp.dll'))) {
        Say 'BepInEx: already installed, kept.'
    } else {
        New-Dir (Join-Path $game 'BepInEx')
        Copy-Tree (Join-Path $files 'bepinex') $game
        Say 'BepInEx: installed.' Green
    }
    New-Dir $plugins
    New-Dir $config

    # ZeepSDK. A copy put in by Modkist is used if it's as new as ours; BepInEx loads the newest one.
    $ours = (Get-Item -LiteralPath (Join-Path $files 'zeepsdk\ZeepSDK.dll')).VersionInfo.FileVersion
    $theirs = Get-ChildItem -LiteralPath $plugins -Recurse -Filter 'ZeepSDK.dll' -ErrorAction SilentlyContinue |
        Where-Object { $_.DirectoryName -ne (Join-Path $plugins 'ZeepSDK') } | Select-Object -First 1
    if ($theirs -and ([version]$theirs.VersionInfo.FileVersion -ge [version]$ours)) {
        Say "ZeepSDK: $($theirs.VersionInfo.FileVersion) already installed, kept."
    } else {
        New-Dir (Join-Path $plugins 'ZeepSDK')
        Copy-Tree (Join-Path $files 'zeepsdk') (Join-Path $plugins 'ZeepSDK')
        Say "ZeepSDK: $ours installed." Green
    }

    # The mods. Couch Party may have updated itself to CouchParty-<version>.dll: those copies go, this one is current.
    Get-ChildItem -LiteralPath $plugins -Filter 'CouchParty-*.dll' -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
    Copy-Tree (Join-Path $files 'plugins') $plugins
    $cp = (Get-Item -LiteralPath (Join-Path $plugins 'CouchParty.dll')).VersionInfo.ProductVersion -replace '\+.*', ''
    Say "Couch Party ${cp}: installed." Green

    # Cartographer (only in a bundle): the race view as at home, without the track builder's logs and timing report.
    if (Test-Path -LiteralPath (Join-Path $files 'plugins\Cartographer.dll')) {
        $cartCfg = Join-Path $config 'zeepkist.cartographer.cfg'
        if (-not (Test-Path -LiteralPath $cartCfg)) {
            Copy-Item -LiteralPath (Join-Path $files 'config\zeepkist.cartographer.cfg') -Destination $cartCfg
            $script:added.Add("file`t$cartCfg")
        }
        Set-CfgValues $cartCfg 'Logging' ([ordered]@{ 'Drive logs' = 'false'; 'Input tapes' = 'false' })
        Set-CfgValues $cartCfg 'Performance' ([ordered]@{ 'Report' = 'false' })
        Say 'Cartographer (race view after a race): installed.' Green
    }

    # Sync: the server's address (a bundle brings it), and this PC's own key.
    $cpCfg = Join-Path $config 'com.skofdo.couchparty.cfg'
    if (-not (Test-Path -LiteralPath $cpCfg)) { $script:added.Add("file`t$cpCfg") }
    $address = $Address
    $addrFile = Join-Path $files 'sync-address.txt'
    if (-not $address -and (Test-Path -LiteralPath $addrFile)) { $address = ([IO.File]::ReadAllText($addrFile)).Trim() }
    $oldAddress = Get-CfgValue $cpCfg 'Sync' 'Server address'
    if (-not $address -and -not $Key) {
        Write-Host ''
        if ($oldAddress) { Say "Sync server: $oldAddress. Press Enter to keep it, or type another address and press Enter:" Cyan }
        else { Say 'Sync server address (e.g. https://your-server.example/couchparty), then Enter. Or just press Enter to set up sync later in the game (F8 > Sync):' Cyan }
        $address = (Read-Host).Trim()
    }
    if (-not $address) { $address = $oldAddress }
    $oldKey = Get-CfgValue $cpCfg 'Sync' 'Key'
    if (-not $address -and -not $oldKey) { $Key = '-' } # no server: don't ask for a key
    if (-not $Key) {
        Write-Host ''
        if ($oldKey) { Say 'Sync key: this PC has one already. Press Enter to keep it, or paste a new one and press Enter:' Cyan }
        else { Say "Sync key for this PC (the one you made for it): paste it and press Enter. Or just press Enter and set it later in the game (F8 > Sync)." Cyan }
        $secure = Read-Host -AsSecureString
        $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
        try { $Key = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr).Trim() }
        finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
    }
    if ($Key -eq '-') { $Key = '' }
    $sync = [ordered]@{ 'Enabled' = 'true' }
    if ($address) { $sync['Server address'] = $address }
    if ($Key) { $sync['Key'] = $Key }
    Set-CfgValues $cpCfg 'Sync' $sync
    if ($address -and ($Key -or $oldKey)) { Say 'Sync: set up. The maps the other PCs share come with the first sync.' Green }
    else { Say 'Sync: not set up yet. Set the address and key in the game: F8 > Sync.' Yellow }

    # Maps (only in a bundle; otherwise they come through sync): every folder in files\levels.
    $levelsFrom = Join-Path $files 'levels'
    if (Test-Path -LiteralPath $levelsFrom) {
        $levels = $LevelsDir
        if (-not $levels) { $levels = Join-Path $env:APPDATA 'Zeepkist\Levels' }
        New-Dir $levels
        foreach ($folder in Get-ChildItem -LiteralPath $levelsFrom -Directory) {
            New-Dir (Join-Path $levels $folder.Name)
            Copy-Tree $folder.FullName (Join-Path $levels $folder.Name)
            Say "Maps: $(@(Get-ChildItem -LiteralPath $folder.FullName -Directory).Count) in Levels\$($folder.Name)" Green
        }
    }

    # Remember what was added (a second install adds to the list).
    $manifest = Join-Path $game $manifestRel
    $old = @()
    if (Test-Path -LiteralPath $manifest) { $old = [IO.File]::ReadAllLines($manifest) }
    $all = @($old) + @($script:added) | Where-Object { $_ } | Select-Object -Unique
    [IO.File]::WriteAllLines($manifest, [string[]]$all, $utf8)

    Write-Host ''
    Say 'All done. Start Zeepkist from Steam; F8 opens Couch Party.' Green
    if ($here -and (Test-Path -LiteralPath (Join-Path $here 'Uninstall.cmd'))) { Say 'Uninstall.cmd in this folder takes it all out again.' }
    else { Say "To take it all out again, run this in PowerShell:`n  $uninstallHint" }
}

function Remove-Install {
    $game = Get-GameDir
    Say "Zeepkist: $game"
    $manifest = Join-Path $game $manifestRel
    if (-not (Test-Path -LiteralPath $manifest)) { Fail "Nothing to remove: this installer's list ($manifestRel) isn't in the game folder." }
    Wait-GameClosed

    $entries = [IO.File]::ReadAllLines($manifest) | Where-Object { $_ -match "`t" } | ForEach-Object {
        $kind, $path = $_ -split "`t", 2
        [pscustomobject]@{ Kind = $kind; Path = $path }
    }
    $dirs = @($entries | Where-Object Kind -eq 'dir' | Sort-Object { $_.Path.Length })
    $bepinexOurs = $dirs | Where-Object { $_.Path -eq (Join-Path $game 'BepInEx') }

    foreach ($e in $entries | Where-Object Kind -eq 'file') {
        if (Test-Path -LiteralPath $e.Path) { Remove-Item -LiteralPath $e.Path -Force }
    }
    # Copies Couch Party downloaded of itself when it updated.
    Get-ChildItem -LiteralPath (Join-Path $game 'BepInEx\plugins') -Filter 'CouchParty-*.dll' -ErrorAction SilentlyContinue | Remove-Item -Force
    if (-not $bepinexOurs) {
        # BepInEx was there before: take out only what the Cartographer and Couch Party wrote into it.
        foreach ($n in 'drive-inputs', 'drive-logs', 'cartographer.json', 'cartographer-perf.csv', 'play-runs.csv', 'play-sessions.html') {
            $p = Join-Path $game "BepInEx\$n"
            if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Recurse -Force }
        }
    }
    foreach ($d in $dirs) {
        if (Test-Path -LiteralPath $d.Path) { Remove-Item -LiteralPath $d.Path -Recurse -Force }
    }
    if (Test-Path -LiteralPath $manifest) { Remove-Item -LiteralPath $manifest -Force }
    Say 'Removed: Couch Party, and whatever else this installer added (BepInEx, ZeepSDK, the Cartographer, maps).' Green

    $data = Join-Path $env:APPDATA 'Zeepkist\Mods\com.skofdo.couchparty'
    if ((Test-Path -LiteralPath $data) -and -not $KeepData) {
        Write-Host ''
        Say "Couch Party's saved profiles and stats on this PC are in $data" Cyan
        Say '(Everything that was synced is also on the sync server.) Delete them too? Type y and press Enter, or just press Enter to keep them:' Cyan
        if ((Read-Host).Trim().ToLower() -eq 'y') {
            Remove-Item -LiteralPath $data -Recurse -Force
            Say 'Deleted.' Green
        } else {
            Say 'Kept.'
        }
    }
}

try {
    if ($Uninstall) { Remove-Install } else { Install }
} catch {
    Fail "Something went wrong: $($_.Exception.Message)"
}
