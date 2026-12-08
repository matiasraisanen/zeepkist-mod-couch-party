#!/usr/bin/env bash
# Makes the files a GitHub release needs, in dist/release-<version>/ (build the mod first):
#   CouchParty-<version>.zip   CouchParty.dll + README.md, for installing by hand
#   CouchParty.dll             what the mod's self-update downloads (Updates.cs)
#   install.ps1                the one-line installer (irm .../releases/latest/download/install.ps1 | iex)
#   ZeepSDK.zip                ZeepSDK and its libraries with their licenses, for install.ps1
# ZeepSDK comes from the game PC's copy (ZEEPKIST_HOST, default windows-pc), as the mod manager installed it.
# Then: gh release create v<version> dist/release-<version>/* --title "Couch Party <version>" --notes ...
set -euo pipefail

REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
HOST="${ZEEPKIST_HOST:-windows-pc}"
VERSION="$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' "$REPO/CouchParty.csproj")"
DLL="$REPO/bin/Release/CouchParty.dll"
OUT="$REPO/dist/release-$VERSION"

[[ -f "$DLL" ]] || { echo "No $DLL: build first." >&2; exit 1; }
grep -q "Version = \"$VERSION\"" "$REPO/src/Plugin.cs" || { echo "Plugin.Version isn't $VERSION (CouchParty.csproj)." >&2; exit 1; }
if grep -nP '[^\x00-\x7F]' "$REPO/installer/install.ps1"; then echo "install.ps1 must be ASCII only." >&2; exit 1; fi

rm -rf "$OUT"; mkdir -p "$OUT/zeepsdk"
cp "$DLL" "$OUT/CouchParty.dll"
(cd "$OUT" && cp "$REPO/README.md" . && zip -q "CouchParty-$VERSION.zip" CouchParty.dll README.md && rm README.md)
sed 's/\r\?$/\r/' "$REPO/installer/install.ps1" > "$OUT/install.ps1"

pc_ps() {
    local enc
    enc=$(printf '%s' "\$ProgressPreference='SilentlyContinue'; \$ErrorActionPreference='Stop'; $1" | iconv -t UTF-16LE | base64 -w0)
    ssh -o ConnectTimeout=8 -o LogLevel=ERROR "$HOST" "powershell -NoProfile -NonInteractive -EncodedCommand $enc" | tr -d '\r'
}
pc_ps "\$t = Join-Path \$HOME 'couchparty-zeepsdk'; if (Test-Path \$t) { Remove-Item \$t -Recurse -Force }; New-Item -ItemType Directory \$t | Out-Null
\$sdk = Get-ChildItem -LiteralPath 'C:\\Program Files (x86)\\Steam\\steamapps\\common\\Zeepkist\\BepInEx\\plugins' -Recurse -Filter ZeepSDK.dll | Select-Object -First 1
Copy-Item -Path (Join-Path \$sdk.DirectoryName '*.dll') \$t
'ZeepSDK ' + \$sdk.VersionInfo.FileVersion"
scp -q -o LogLevel=ERROR "$HOST:couchparty-zeepsdk/*.dll" "$OUT/zeepsdk/"
pc_ps "Remove-Item (Join-Path \$HOME 'couchparty-zeepsdk') -Recurse -Force" >/dev/null
cp "$REPO/installer/THIRD-PARTY-NOTICES.txt" "$OUT/zeepsdk/"
(cd "$OUT/zeepsdk" && zip -q ../ZeepSDK.zip ./*) && rm -r "$OUT/zeepsdk"
ls -la "$OUT"
