#!/usr/bin/env bash
# Makes dist/CouchParty-friend-pc.zip: everything another PC needs for a couch party, with a one-click
# installer (Install.cmd), for a PC that can't download from GitHub or before a version is released. The
# files are copied from the game PC you play on, so the other PC gets the very same versions (syncing PCs
# must run the same Couch Party):
#   BepInEx core and doorstop, ZeepSDK, CouchParty.dll, the maps in the Levels folders named in MAP_FOLDERS,
#   the sync server's address (never a key: each PC has its own), and with CARTOGRAPHER=1 the Cartographer
#   (the track builder's mod, not public) with its settings.
# Without a bundle, install.ps1 downloads BepInEx, ZeepSDK and Couch Party itself and maps come through sync.
#
# The zip holds the sync server's address: it stays in dist/ (gitignored). Don't publish it.
#
#   ZEEPKIST_HOST   SSH host of the game PC (default windows-pc)
#   ZEEPKIST_DIR    Zeepkist folder there, Windows style (default: the Steam default)
#   SYNC_ADDRESS    the address the other PC should use (default: the one in the game PC's settings)
#   MAP_FOLDERS     Levels folders to bring, separated by ';' (default: Track Builder maps)
#   CARTOGRAPHER    1 = bring the Cartographer too (default: no; Couch Party has the race view since 1.6.0)
set -euo pipefail

HOST="${ZEEPKIST_HOST:-windows-pc}"
ZEEPKIST_DIR="${ZEEPKIST_DIR:-C:\\Program Files (x86)\\Steam\\steamapps\\common\\Zeepkist}"
MAP_FOLDERS="${MAP_FOLDERS:-Track Builder maps}"
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$HERE/.." && pwd)"
OUT="$REPO/dist/friend-pc"
ZIP="$REPO/dist/CouchParty-friend-pc.zip"
ssh_opts=(-o ConnectTimeout=8 -o LogLevel=ERROR)

if grep -nP '[^\x00-\x7F]' "$HERE/install.ps1"; then
    echo "install.ps1 must be ASCII only (Windows PowerShell reads it as ANSI)." >&2
    exit 1
fi

pc_ps() {
    local enc
    enc=$(printf '%s' "\$ProgressPreference='SilentlyContinue'; \$ErrorActionPreference='Stop'; $1" | iconv -t UTF-16LE | base64 -w0)
    ssh "${ssh_opts[@]}" "$HOST" "powershell -NoProfile -NonInteractive -EncodedCommand $enc" | tr -d '\r'
}

echo "Collecting the files on $HOST..."
pc_ps "
\$z = '$ZEEPKIST_DIR'
\$s = Join-Path \$env:TEMP 'couchparty-bundle'
if (Test-Path \$s) { Remove-Item \$s -Recurse -Force }
New-Item -ItemType Directory -Force -Path \"\$s\bepinex\BepInEx\", \"\$s\zeepsdk\", \"\$s\plugins\", \"\$s\config\", \"\$s\levels\" | Out-Null
foreach (\$f in 'winhttp.dll', 'doorstop_config.ini', '.doorstop_version') { Copy-Item -LiteralPath (Join-Path \$z \$f) \"\$s\bepinex\" }
Copy-Item -LiteralPath \"\$z\BepInEx\core\" \"\$s\bepinex\BepInEx\core\" -Recurse
\$sdk = Get-ChildItem -LiteralPath \"\$z\BepInEx\plugins\" -Recurse -Filter ZeepSDK.dll | Select-Object -First 1
Copy-Item -Path (Join-Path \$sdk.DirectoryName '*') \"\$s\zeepsdk\" -Recurse
Copy-Item -LiteralPath \"\$z\BepInEx\plugins\CouchParty.dll\" \"\$s\plugins\"
if ('${CARTOGRAPHER:-0}' -eq '1') {
    Copy-Item -LiteralPath \"\$z\BepInEx\plugins\Cartographer.dll\" \"\$s\plugins\"
    Copy-Item -LiteralPath \"\$z\BepInEx\config\zeepkist.cartographer.cfg\" \"\$s\config\"
}
foreach (\$m in '$MAP_FOLDERS'.Split(';') | ForEach-Object { \$_.Trim() } | Where-Object { \$_ }) {
    Copy-Item -LiteralPath (Join-Path \$env:APPDATA \"Zeepkist\Levels\\\$m\") \"\$s\levels\" -Recurse
}
\$addr = (Select-String -LiteralPath \"\$z\BepInEx\config\com.skofdo.couchparty.cfg\" -Pattern '^Server address\s*=\s*(.*)$').Matches[0].Groups[1].Value.Trim()
[IO.File]::WriteAllText(\"\$s\sync-address.txt\", \$addr)
\$zip = Join-Path \$env:TEMP 'couchparty-bundle.zip'
if (Test-Path \$zip) { Remove-Item \$zip -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory(\$s, \$zip)
Remove-Item \$s -Recurse -Force
\"CouchParty \$((Get-Item \"\$z\BepInEx\plugins\CouchParty.dll\").VersionInfo.ProductVersion -replace '\+.*')\"
if ('${CARTOGRAPHER:-0}' -eq '1') { \"Cartographer \$((Get-Content \"\$z\BepInEx\cartographer.json\" | ConvertFrom-Json).version)\" }
\"ZeepSDK \$(\$sdk.VersionInfo.FileVersion), BepInEx \$((Get-Item \"\$z\BepInEx\core\BepInEx.dll\").VersionInfo.FileVersion)\"
"

rm -rf "$OUT" "$ZIP"
mkdir -p "$OUT/files"
scp -q "${ssh_opts[@]}" "$HOST:couchparty-bundle.zip" "$OUT/pc.zip" 2>/dev/null \
    || scp -q "${ssh_opts[@]}" "$HOST:AppData/Local/Temp/couchparty-bundle.zip" "$OUT/pc.zip"
pc_ps "Remove-Item (Join-Path \$env:TEMP 'couchparty-bundle.zip') -Force" >/dev/null
# .NET Framework's ZipFile writes Windows separators into entry names.
python3 - "$OUT/pc.zip" "$OUT/files" <<'PY'
import sys, zipfile, os
with zipfile.ZipFile(sys.argv[1]) as z:
    for i in z.infolist():
        name = i.filename.replace('\\', '/')
        dest = os.path.join(sys.argv[2], name)
        if name.endswith('/'):
            os.makedirs(dest, exist_ok=True)
            continue
        os.makedirs(os.path.dirname(dest), exist_ok=True)
        with z.open(i) as src, open(dest, 'wb') as out:
            out.write(src.read())
PY
rm "$OUT/pc.zip"
[[ -n "${SYNC_ADDRESS:-}" ]] && printf '%s' "$SYNC_ADDRESS" > "$OUT/files/sync-address.txt"
[[ -s "$OUT/files/sync-address.txt" ]] || echo "Warning: no sync server address found on $HOST; the other PC sets it in F8 > Sync." >&2

for f in install.ps1 Install.cmd Uninstall.cmd README.txt; do
    sed 's/\r\?$/\r/' "$HERE/$f" > "$OUT/$f"
done
(cd "$OUT/.." && zip -qr "$ZIP" "$(basename "$OUT")")
echo "Made $ZIP ($(du -h "$ZIP" | cut -f1)), sync: $(cat "$OUT/files/sync-address.txt")"
for d in "$OUT/files/levels"/*/; do echo "  $(basename "$d"): $(ls "$d" | wc -l) maps"; done
