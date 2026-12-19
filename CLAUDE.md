# Couch Party: notes for Claude

Couch Party is a BepInEx mod for **Zeepkist**, for **local split-screen multiplayer** (2 to 4 players
on one PC). It adds player profiles (Steam friends or custom names, outfits remembered), local
leaderboards per map, lifetime stats with a Hall of Fame, a "Tonight" view of the evening's session,
a 3D race view after each race,
backups, and optional sync between PCs through your own small server (`server/`).

## Conventions

- **Keep the README in step with the code.** Every stat is explained there for players who aren't
  developers (and aren't all native English speakers): plain, short sentences. When stat logic or
  timing changes, update the README in the same change.
- **Nothing personal in the repo:** no sync server addresses, keys, hostnames or anything that
  identifies someone's machine. The server address and key are set in the game (F8 > Sync) and live
  only in each PC's BepInEx config. The repo is public. In examples, comments and tests, use
  made-up player names (Alice, Bob, Carol), never real players' names or gamer tags.
- **Names:** "car-to-car hits" (not bumps or collisions); a hit has a **rammer**. An empty value is an
  en dash (`\u2013`, `NoValue` in `CouchUI`), except on the Tonight tab, where zeros stay.
- **UI:** after a click that changes what's drawn (tab, rows added/removed, a section opened), call
  `Redraw()` (`GUIUtility.ExitGUI`), never inside a try/catch, or IMGUI logs layout errors for that event.
  IMGUI scaled to a 1080p reference (`Screen.height / 1080`). It must work at 16:9 and on
  ultrawide. The F8 window is 1560 x 900 at reference size (4 columns of stats and Hall of Fame cards;
  3 or 2 when the screen is too narrow); the Stats tab should fit without
  scrolling at 16:9.
- **Personal setup:** contributors can keep their own notes (machines, deploy steps, workflow) in
  `CLAUDE.local.md`, which is gitignored.

## Build, test, package

```bash
dotnet build CouchParty.csproj -c Release
```

It needs `BepInEx.dll` and `0Harmony.dll` from `BepInEx\core`. `BepInExCoreDir` defaults to the
Windows Steam install (`...\Zeepkist\BepInEx\core`); override it with `-p:BepInExCoreDir=...` if the
game is elsewhere. It also builds on Linux with the .NET SDK: point `BepInExCoreDir` at a folder with
those two DLLs (copied from the game, or from the BepInEx 5.4.23 release). Everything else comes
from NuGet.

```bash
dotnet run --project tests/CouchParty.Tests -c Release
```

The tests (109 checks, plus python3 server/test_server.py) cover sync merging (including joining duplicate Steam profiles and PC names, and shared maps), old save files, Start fresh and the version guard. They must
print `ALL PASSED`.

```bash
python tools/memberrefs.py bin/Release/CouchParty.dll
```

Lists every field and method the DLL references directly in the game's `Zeepkist` assembly (needs
`pip install dnfile`). Only public members may appear: the game libs we compile against are
**stripped and publicized**, so code compiles against private members that then throw
`FieldAccessException` at runtime. Private members must go through `Access.Get/Set` (reflection).
Currently: `PlayerManager.get_Instance`, `ProgressionManager.get_Instance` and `GetFavoriteCosmetics`, `CosmeticsV16`'s
constructor, `IDsToCosmetics` and its part fields, `CosmeticItemBase.isErrorCosmetic`; for favourite maps `LevelManager.get_Instance` and
`TryGetLevel`, `LevelScriptableObject.Copy` and fields, `SelectNextLevelMenu`'s list fields, `card_pressToSelect` and `HoverButton`,
`AnimateWhitePanel.AnimateTheCircle`, `UIManager.CloseAll`, `GameMaster.setupScript` / `currentLevelMode`,
`SetupGame.GlobalLevel`, `PlayerManager.steamAchiever` (all public in the real DLL).

**Packaging a release:** `installer/release-assets.sh` (after a build) puts four files in `dist/release-<version>/`,
and a release needs all four: `CouchParty-<version>.zip` (`CouchParty.dll` and `README.md`), `CouchParty.dll` (what the
self-update downloads: `Updates.cs` looks for exactly that asset name), `install.ps1` (the one-line installer, linked
from the README as `releases/latest/download/install.ps1`) and `ZeepSDK.zip` (ZeepSDK and its libraries from the game
PC, with `installer/THIRD-PARTY-NOTICES.txt`; ZeepSDK is MIT, MoonSharp BSD-3, the System.* libraries MIT).

**Version bump** (two places): `Plugin.Version` in `src/Plugin.cs` and `<Version>` in
`CouchParty.csproj`.
Data from a newer mod version makes older versions download-only (see Sync), so every syncing PC
should run the same version.

## Code map

| File | What it does |
|---|---|
| `src/Plugin.cs` | Entry point, config entries, Harmony patching (each patch class on its own, so one failure doesn't stop the rest), race events from ZeepSDK `RacingApi` |
| `src/Patches.cs` | Harmony patches into the game (player select, names, spawns, deaths, results screen, split-screen outfits). A new patch class does nothing until it is added to `PatchEach` in `Plugin.cs` |
| `src/Stats.cs` | `StatsTracker`: live per-player tracking every frame (crashes, wheels, hits, knockouts, cats, air time, stunts, finishes), race moments, committing stats after a race. All timing constants are at the top |
| `src/Data.cs` | Saved data: `Profile`, `PlayerStats` (per PC, summed over PCs), leaderboards, `Store` |
| `src/Game.cs` | Reading the game: players, names, results, `RaceSummary`, time formatting |
| `src/CouchUI.cs` | All IMGUI: F8 window tabs (Players, Profiles, Leaderboard, Stats, Hall of Fame, Tonight, Backups, Sync, Unlock cosmetics), pre-race popup, new record popup, results screen panels (layout "B"), the favourites line next to Continue. The trophies are one list (`Trophies`): the Hall of Fame shows each one's top three of all time, Tonight's awards the evening's leader |
| `src/LiveRecords.cs` | "NEW MAP RECORD!" the moment someone crosses the line |
| `src/Session.cs` | Tonight: maps and runs this evening, "fastest on" counts, and every stat per player for the Stats tab's Tonight view (filled in `StatsTracker` next to the lifetime stats); resets after 6 h without racing; this PC only |
| `src/Sync.cs` | Sync with the server: download, merge, upload with If-Match, version guard |
| `src/SharedMaps.cs` | Maps shared through sync: the folders in `Levels` named in Sync / Shared map folders; the document lists each map ("folder/map") with its files' SHA-256, the files go to `/api/files/<sha256>` once; newer copy wins; every PC downloads every map. No deletes. Also the adventure levels' pictures (`SyncDoc.Pictures`, Sync / Adventure pictures): the whole folder `BepInEx/adventure-thumbnails` as one entry like a map's |
| `src/AdventureThumbs.cs` | Map pictures: our own pictures of the adventure levels (`BepInEx/adventure-thumbnails/<level UID>.jpg`, made by the track builder's tools, never in the repo) in place of the game's thumbnails, enlarged on the level browser; a Track Builder map's picture enlarged too, with its author line under it. Settings: `[Map pictures]`. Copied from the Cartographer on 2026-12-08; does nothing while a Cartographer that still has its own `AdventureThumbs` is installed |
| `src/Gifts.cs` | Unlock cosmetics: collects the adventure's gifts one set (the game's gift types 0 to 7) at a time or all at once, through the game's own unlock path, all by reflection; completing a set gives its Steam achievement, so the page warns. No popup, sound or message per gift. Its page is `CouchUI.DrawCosmeticsTab` (every button there ends in ":D", the user's wish). Copied from the Cartographer's `GiftCollector` on 2026-12-08 |
| `src/Updates.cs` | Self-update from the GitHub release: downloads `CouchParty.dll` as `CouchParty-<version>.dll` next to this one; BepInEx loads only the newest copy of a plugin, so it runs from the next start and then deletes the older copies |
| `src/Backups.cs` | Backups by count (30), never by age; a permanent one before each mod update |
| `src/Favourites.cs` | Favourite maps: the star on the map selection list, the key hint added to the game's "Press A to select!", Play favourites in random order, Continue going to the next favourite; saved in `ProfileData.FavouriteMaps` (this PC only). How the game's map list and Continue work is in its header comment |
| `src/Outfits.cs` | Remembering and applying outfits per profile; garage outfits (Who's playing > Outfit: a garage favourite copied into the profile, its extra parts added to the split-screen car; names given on this PC in `ProfileData.OutfitNames`, keyed by the whole outfit) |
| `src/SteamNames.cs` | Steam friends list for adding profiles |
| `src/Thumbnails.cs` | Pictures of outfits for the Outfit cards: a copy of one of the game's display cars (`SetupModelCar`) dressed with `DoCarSetup`, far below the map on its own layer, one picture per frame with its own camera and light, kept per outfit until the game closes. Copies 'Soapbox Model' (player select; looks like the car in a race); the main menu has only 'Soapbox Model Ghost' (browner, like the garage), whose pictures are redrawn once 'Soapbox Model' is loaded |
| `src/MapOverlay.cs` | The race view: after a local race the track in 3D over the results screen with every player's run (trails, crash and eject crosses, hit, obstacle and cat marks, uncollected gifts), ride-along and free camera on the sticks; also the corner minimap (off by default). Its own Harmony patches (nested classes, listed in `PatchEach`), its own detection of crashes, ejects and hits. Settings: `[Race view]` and `[Map]`. Copied from the Cartographer (the track builder's private mod) on 2026-12-08, where it was written and tuned; see below |
| `src/Map3D.cs` | The race view's picture: copies of the road pieces' meshes in a "map world" 40 km under the level on a free layer (not 31: `Thumbnails`), its own camera into a RenderTexture |
| `src/MapHelpers.cs` | What the race view reads from the game: road piece ids (`MapPieces`), surfaces (`Surfaces`), a material's colour (`MapColour`), gifts (`MapGifts`) |
| `src/Access.cs` | Reflection helpers for private game members |
| `src/Toolbar.cs` | ZeepSDK toolbar menu |
| `server/server.py` | Sync server, Python standard library only, meant to run in Docker behind a reverse proxy with HTTPS. Stores one JSON document, checks per-PC keys, optimistic locking with a revision number (ETag / If-Match), keeps 100 old versions, tells each PC its key's name (`X-CouchParty-PC` header). Knows nothing about the stat fields |
| `tests/CouchParty.Tests` | Test program for merging and save files |
| `tools/memberrefs.py` | The member scan above |
| `installer/install.ps1` | Windows installer: finds Zeepkist through Steam, installs BepInEx (from its GitHub release), ZeepSDK and Couch Party (from ours) unless there, sets up sync; `-Uninstall` removes exactly what it added (list in `BepInEx\couchparty-install.txt`). Run from the web (`irm ... \| iex`) or from a bundle with a `files\` folder. ASCII only (PowerShell 5.1) |
| `installer/make-bundle.sh` | An offline bundle for another PC, copied from the game PC: the same versions, plus the Cartographer, maps and the sync address (`SYNC_ADDRESS`, `MAP_FOLDERS`); the zip stays in `dist/` |
| `installer/release-assets.sh` | The files a GitHub release needs (see Packaging) |
| `tools/deploy.sh` | Build on Linux, copy the DLL to the game PC over SSH, fetch `LogOutput.log`. Host and paths come from environment variables, never the repo |

Saved data: `%AppData%\Zeepkist\Mods\com.skofdo.couchparty\`. Config:
`BepInEx\config\com.skofdo.couchparty.cfg`. Log: `BepInEx\LogOutput.log` (debug lines carry a
timestamp and the race time).

## How Zeepkist works (this drives the stat rules)

- **Soapboxes have no motor.** Gravity is the engine. Every car is always rolling downhill, there's
  no way to speed up, and braking means you can't catch up again. So "rear-end" hits aren't really
  different from other rams (that stat was dropped).
- **One crash and you're out.** A player's race ends when they crash or cross the finish line.
  **There are no respawns in local multiplayer.** Players crash on their own all the time (take too
  much risk and you don't finish), so not finishing is never someone else's fault by default.
- **Three ways out, all count as a crash:**
  - **Hard crash:** the character touches something. The soapbox has no roof, so landing upside
    down is a crash.
  - **Eject:** the player presses **Y** and jumps out of the car.
  - **Timeout:** the game auto-ejects a player who stays below a certain speed for about 10 seconds.
- **On foot finish:** ejecting throws the driver through the air as a rag doll that nobody can steer.
  If it happens to tumble over the finish line, that's a legit, valid run.
- **Checkpoints:** a time only counts if every checkpoint was passed; otherwise it's a shortcut finish.
- **Every map has a flat "ground" object** below the track (`GameMaster.groundFloor`). Falling onto it
  usually means you're out of the race in practice (you have to eject), but not always: on some maps
  you can drive back to the track, or eject and tumble over the finish line. So the ground floor never ends a
  race or decides a DNF by itself. Falls can be long, up to about 15 s, and can land cleanly. Speed,
  stunts and "back on track" must ignore the ground floor.
- **Maps are mostly 30 to 60 seconds long.**
- **The physics feel "airy":** jumps last long, so time-based thresholds (big jumps) may need to be
  generous.
- **Close racing:** players often rub against each other while fighting for a turn, and that often
  makes one of them crash. Light contact must count.
- **Walking cats** roam some maps and can be hit.
- **Player select:** players show as "Player N" with no way to rename them; that's why profiles
  exist. Cosmetics depend on the unlocks of the Steam account running the game.
- **Who it's built for:** a group on one couch that grinds one map many times, then moves on (a couple
  of dozen maps a night). What matters is the best time per map during the grind, plus some dirty
  play, not wins or race points. That's why the headline stat is map records held, and Tonight
  counts "fastest on" maps.
- Sideways finishes are almost impossible; front flips, backflips and spins do happen.

## Game internals we rely on

- **Libraries:** BepInEx 5.4.23 (net472), ZeepSDK 2.7.6 (`[BepInDependency("ZeepSDK")]`), Zeepkist.GameLibs
  18.10.2087 (stripped and publicized). Unity 2021.3.
- **PlayerManager:** `playersNames`, `playersActive`, `playerSoapbox/Hat/Color`, `currentMaster`,
  `objectsList` (wardrobe). Outfit item IDs aren't unique; use the complete ID.
- **GameMaster:** `playerResults` (`WinCompare.Result`: `playerNum`, `time`, `racepoints`),
  `PlayersReady` (`ReadyToReset`: `index`, `actuallyFinished`, `finished`, `cc`, `character`),
  `groundFloor`.
  - `finished` means the round is over for that player (also after dying).
  - `actuallyFinished` means they really crossed the line.
- **Outfits in split screen:** every car, Player 1's too, comes from
  `PlayerManager.CreateCosmeticsFromSplitscreenPlayers(slot)`: the player-select soapbox, hat and one colour for all five
  colour parts, nothing else. Only one player alone (`SetupCar.DoCarSetupSingleplayer`) gets the full garage outfit
  (`adventureCosmetics`). The garage's favourites are `ProgressionManager.Instance.GetFavoriteCosmetics()`
  (`CosmeticIDs`, complete ids, the same ids the profile stores); there is no editing a favourite in the game, only
  adding and removing. `CosmeticsV16.IDsToCosmetics` turns ids into items; missing ones are `isErrorCosmetic`.
  `SetupModelCar.DoCarSetup(cosmetics, doLights, isOnlineGhost, disableParticles)` dresses a display car (garage, player
  select) with a whole outfit; Couch Party uses a copy of one for outfit pictures (reflection, it may be private).
- **Map selection and Continue:** the map list is `SelectNextLevelMenu` (scene `SelectLevelScene`), 10 rows a page.
  `InterfaceWithLevelSelector.Update` writes "Press A to select!" (`card_pressToSelect`) every frame and reads only
  up/down/left/right/accept/cancel, so X and Y on a controller are free there.
  Continue on the results screen is `GameMaster.DoNextLevelThing(caller, retry: false)` (Retry and the pause menu's
  Reset pass `retry: true`), which loads `SelectLevelScene`. Details in `src/Favourites.cs`.
- **Telling crash types apart** (`DamageCharacterScript.KillCharacter`):
  - **Eject:** caller `ReadyToReset.cs`, forced, reason `Gameplay_Crashed`.
  - **Hard crash:** caller `DamageCharacterScript.cs`, not forced: the driver (who sticks out of the
    soapbox) hits something. Also seen: `DamageCarScript.cs`, not forced, probably the car itself
    breaking (seen after a 76 m fall). Both count as a hard crash.
  - **Timeout:** comes through `ReadyToReset.SetLocalTimeOutResults` first.
- **Contact checks:** `DamageCharacterScript.isdead` (character), `DamageWheel.isdead` (wheel broken
  off), `New_CustomWheel.isGrounded` and `.hit` (wheel raycast; its collider tells track vs ground floor).
- **Car body:** collisions are reported by a `CarCollisionReporter` component added to each car body
  (car-to-car, cats via `AnimalController`, track or ground floor contact).
- **Car orientation:** the car model's forward axis isn't assumed. `StatsTracker.DetectAxes` finds
  it at the start of every race (first moment the car rolls straight at 20 km/h+ on the track).

## Stat rules in short (details in the README)

- **Car-to-car hit:** at least about 11 km/h of impact, once per pair per second. The **rammer** is
  whoever was moving towards the other car faster. A car that was rammed a moment before and is pushed into
  a third car is still the rammer of that hit (decided 2026-12-08: no "who started it" rule).
- **Knockout:** only the rammed player is marked, with the rammer as the culprit.
  - **How long the mark lasts:** 3 s if they stay on their wheels; in the air, until they've been back on the
    real track for 1 s; at most 15 s.
  - **What counts:** a crash, eject or timeout while marked is the rammer's knockout, unless they
    still cross the finish on foot (held until the race ends). Not finishing is never a knockout. Crashing after ramming someone is just your own crash.
- **Wheels lost:** only while still racing. A crash can break off some wheels (more the harder it is);
  those, and any lost after an eject, don't count.
- **Wheels knocked off:** any wheel the rammed player loses while still marked.
- **Crash caused by a cat:** same timing as knockouts.
- **Top speed:** only with at least two wheels on the real track (body contact alone doesn't count), not in the
  first second after landing. New race bests from 150 km/h up are logged (wheels on track, falling speed).
  Booster track parts are not treated specially (decided 2026-11-24: not worth the complexity).
- **Air time:** no wheel and no car-body contact; hops under 0.3 s don't count. Big jump: 2 s or more (1 s was far too common), counted like a stunt (landed on the
  real track, no crash within 3 s). Longest jump too. Air time counts every jump.
- **Stunts:** rotation around the car's own axes during a jump.
  - **Sizes:** flips and rolls count from 300°; spins count in half turns with 45° slack.
  - **Counters:** 180s / 360s / 720s / 1080s; 540 goes with 360, 900 with 720.
  - **Biggest spin:** exact degrees (Spin doctor).
  - **What counts:** only a landing on the real track (not the ground floor), with no crash within
    3 s. Crossing the finish mid-air counts, only for a valid finish (held until the results).
- **Reverse finish:** valid finish moving at least 120° off the car's nose (not on foot).
- **Finishes group:** valid finishes with 3/2/1/0-wheel, on foot and reverse indented below,
  then shortcut finishes.

## Sync, in short

- **Merging is done in the mod** (`Sync.Merge`):
  - Runs are a union by id, minus deleted runs and cleared maps.
  - Maps are keyed by author and name (`LeaderboardData.KeyFor`, "alice/big loop"), not the game's level id
    (1.6.1): on 2026-12-12 every Track Builder map got two leaderboards, because the game on one PC remembered an old
    UID for each map (it keeps a map's id from when it first saw the folder; the track builder gives each version a new
    one) while the friend's PC read the real one. Older saves and documents are moved over on load and in `Sync.Merge`
    (`Rekey`): the same map under two keys in one leaderboard adds up race and finish counts (different races), two
    PCs' copies take the higher. A new version of a map under the same name keeps the old times (the user's wish: one
    set of leaderboards). Favourites still use the UID (this PC only).
  - Stats are kept per PC (newest wins per PC) and summed.
  - Profiles: last write wins. The same Steam ID on two profiles (added on two PCs before syncing) is
    joined into the earliest-created one; `JoinedProfiles` remembers old id -> kept id, and the old
    profile's stats move under keys `machine/oldId` so joining again never double counts.
  - Per-player Reset (`TimesResetAt`, `StatsResetAt`) and Delete (`DeletedProfiles`) win: older stats and
    runs from offline PCs are dropped when merging.
  - **Undo** (1.2.0, the user: Start fresh "should be reversible", friends "might misbehave"; only the
    server's owner undoes, no button): the server keeps the version before every Start fresh, Delete or
    Reset in `history/kept/` forever (and every version for `HISTORY_DAYS`, 30), and `server.py undo
    <rev>` puts it back with the action's timestamp in `Undone`; `Sync.Merge` treats a SeasonStart,
    ProfilesWipedAt, DeletedProfiles entry or StatsResetAt / TimesResetAt equal to one of those as never
    set. Guide: `server/RESTORE.md`; tested end to end against the real server in the C# tests.
  - There is no archiving (removed in 1.2.0, the
    user: "not sure if it is of any use"; re-adding a player brought their old profile back): an
    old file's `Archived` list is read into the profile list (`LegacyArchived`), an old sync
    document's `IsArchived` is ignored, and adding a player always makes a new profile (no
    re-linking of old times by name either).
  - PC names: each PC learns its key's name from the server and shares it in `MachineNames`; profiles
    store `Created` (earliest wins) and `CreatedOn` (machine id).
  - Seasons come from Start fresh.
  - Shared maps (1.6.0): `SyncDoc.Maps` and `SyncDoc.Pictures` (the adventure levels' pictures: the user, 2026-12-08, "this is just between my friends so what's in the sync is not public"; they are renders of the game's levels, so never in the repo or a release), not in the save file (`WithoutMaps` keeps a changed list from rewriting it).
    Files are sent before the document that names them, downloaded after, checked against their hash, and written
    with the list's time so the copy reads back as the same version. Names are checked (`SharedMaps.ValidKey`):
    a map can only land in `Levels/<folder>/<map>/`. File kinds too (`SharedMaps.AllowedFile`): only a map's own kinds
    (.zeeplevel, .zeepindex, pictures, .txt) and for the adventure pictures only .jpg are listed or written, so a sync key
    can't be used to drop programs onto other PCs.
- **Version guard:** every upload records `WrittenBy` (mod version). An older mod only downloads, and
  shows "update the mod on this PC", so it can't drop newer stat fields.
- **Server:** stores shared maps' files in `data/files/<sha256>` (checked on upload, never deleted). Keys are per PC (`python /app/server.py addkey|listkeys|removekey <name>` inside the
  container); see `server/README.md`.

## The race view (from the Cartographer, 2026-12-08)

The user decided on 2026-12-01 that the after-race 3D view belongs in Couch Party, with a switch to turn it off,
so a friend's PC gets it from one public mod. `MapOverlay.cs` and `Map3D.cs` are copies of the Cartographer's files
with these changes only: namespace, the helpers in `MapHelpers.cs`, player names straight from `Store.GetSlotProfile`,
no performance timers, layer 30 downwards. `MapOverlay.RaceViewOn` is read by the Cartographer (reflection), which
then keeps its own race view shut; `BotDriving()` reads `Cartographer.InputTape.Driving` the same way, so no race
view opens between the runs the Cartographer drives. **Road colours** (2026-12-08): the map's copies are coloured per vertex, and a road piece's tarmac shares every vertex
with its concrete body, so each sub-mesh must get vertices of its own (`Map3D.Matte`); otherwise the sub-mesh listed
last colours the top, and slopes and curves (which list the tarmac first) come out beige, "sand". Materials go with
sub-meshes in order for every level of detail; the Cartographer's matching of sub-meshes "by place" was a wrong guess
and is gone here (the Cartographer's own copy still has the bug).
Two cams: the **free cam** (what it opens with) and the **ride along cam** (Y; LB / RB another player's run, d-pad the
marks). The hint bar along its bottom shows the controller only, with icons that carry no brand's letters (face buttons
as four dots with the one meant lit, bumpers flat, triggers tall, both L / R), so one bar fits Xbox and Nintendo pads at
once; the keyboard keys work but are only in the README. **Lost wheels** (2026-12-08) are the first
mark that comes from `StatsTracker` (`MapOverlay.WheelLost`, called where the wheel is counted): a wheel's outline in five dashes
(`Map3D.Wheel`, D of `mockups/race-view-wheel-v4.png`). A whole tyre with a red minus (F) was tried in the game first: a wheel
mostly comes off where the car hit something, and on top of that hit's burst it was "a bit too much". The outline is
5.8 m across so an obstacle's burst (4 m) shows through its middle, and the ring takes the place of a hit mark the same
player was in up to half a second before (`Map3D.Hit`), so the two are one picture, not two side by side.
**Still to do:** it detects crashes, ejects, car-to-car hits
and cats itself, with the same rules as `StatsTracker` (11 km/h, once per pair per second, the rammer): take them
from `StatsTracker` too so the map and the stats can't disagree; its log lines are `LogInfo`, not `Plugin.Debug`.

## Timing

All race timing (air time, jumps, knockout marks, stunt landings, cats, moments, the debug log's race time) uses
game time (`Time.time`), which stops while the game is paused. Real time once turned a paused jump into a
164 s "big jump". UI timers (popups, flashes) and sync use real time. The log says `Game paused` / `Game resumed`.

## Tuning with the debug log

With **Advanced > Debug logging** on, `LogOutput.log` gets `[debug]` lines with a timestamp and the
race time: car-to-car hits (speeds, rammer), crashes and lost wheels (with how long after the last
ram), knockouts, mark cleared, every jump (time, distance, height, drop), rotation per jump, stunts
landed (air time, degrees per axis, best single jump of the race), car axes found, and the angle at the finish. The timing constants at the top of
`src/Stats.cs` were tuned from these lines; check them against real play before changing a rule.
