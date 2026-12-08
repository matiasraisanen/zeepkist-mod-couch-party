using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using ZeepSDK.Racing;
using ZeepSDK.Storage;
using ZeepSDK.UI;

namespace CouchParty
{
    [BepInPlugin(Guid, Name, Version)]
    [BepInDependency("ZeepSDK")]
    public class Plugin : BaseUnityPlugin
    {
        public const string Guid = "com.skofdo.couchparty";
        public const string Name = "Couch Party";
        public const string Version = "1.6.0";

        internal static ManualLogSource Log;

        internal static ConfigEntry<KeyCode> ToggleWindowKey;
        internal static ConfigEntry<KeyCode> SwitchViewKey;
        internal static ConfigEntry<KeyCode> FavouriteKey;
        internal static ConfigEntry<KeyCode> FavouritePadButton;
        internal static ConfigEntry<KeyCode> PlayFavouritesKey;
        internal static ConfigEntry<KeyCode> PlayFavouritesPadButton;
        internal static ConfigEntry<bool> ShowNamesOnPlayerSelect;
        internal static ConfigEntry<float> PreRacePopupSeconds;
        internal static ConfigEntry<int> PreRaceTopCount;
        internal static ConfigEntry<int> ResultsTopCount;
        internal static ConfigEntry<float> UiScale;
        internal static ConfigEntry<int> PlayerNumberBase;
        internal static ConfigEntry<bool> DebugLogging;
        internal static ConfigEntry<int> MaxBackups;
        internal static ConfigEntry<int> SessionResetHours;
        internal static ConfigEntry<string> ExtraBackupFolder;
        internal static ConfigEntry<bool> SyncEnabled;
        internal static ConfigEntry<string> SyncUrl;
        internal static ConfigEntry<string> SyncKey;
        internal static ConfigEntry<string> SharedMapFolders;
        internal static ConfigEntry<bool> DownloadMaps;
        internal static ConfigEntry<bool> SharePictures;
        internal static ConfigEntry<bool> CheckForUpdates;
        internal static ConfigEntry<bool> InstallUpdates;

        /// <summary>Set once results for the current round are saved; cleared when a new round starts.</summary>
        internal static bool RecordedThisRound;

        private Harmony _harmony;
        private GameObject _host;

        private void Awake()
        {
            Log = Logger;
            Log.LogInfo($"{Name} {Version} starting...");

            ToggleWindowKey = Config.Bind("Keys", "Toggle window", KeyCode.F8, "Opens the Couch Party window (profiles and leaderboard).");
            SwitchViewKey = Config.Bind("Keys", "Switch view", KeyCode.F9, "Stats tab: all time / tonight. Results screen: best per player / all runs.");
            FavouriteKey = Config.Bind("Keys", "Favourite map", KeyCode.F, "Map selection: add the highlighted map to the favourites, or remove it.");
            FavouritePadButton = Config.Bind("Keys", "Favourite map (controller)", KeyCode.JoystickButton3,
                "Map selection: the same with a controller button (JoystickButton3 is Y on an Xbox controller). None = off.");
            PlayFavouritesKey = Config.Bind("Keys", "Play favourites", KeyCode.P, "Map selection: play the favourite maps in a random order.");
            PlayFavouritesPadButton = Config.Bind("Keys", "Play favourites (controller)", KeyCode.JoystickButton2,
                "Map selection: the same with a controller button (JoystickButton2 is X on an Xbox controller). None = off.");
            ShowNamesOnPlayerSelect = Config.Bind("General", "Names on player select", true, "Show profile names instead of 'Player N' on the player-select screen.");
            PreRacePopupSeconds = Config.Bind("Leaderboard", "Popup seconds", 5f, "How long the top-times and new-record popups stay on screen.");
            PreRaceTopCount = Config.Bind("Leaderboard", "Pre-race popup entries", 3,
                new ConfigDescription("How many top times the pre-race popup shows.", new AcceptableValueRange<int>(1, 20)));
            ResultsTopCount = Config.Bind("Leaderboard", "Results screen entries", 10,
                new ConfigDescription("How many top times the results screen panel shows.", new AcceptableValueRange<int>(1, 20)));
            UiScale = Config.Bind("General", "UI scale", 1f, "Extra size multiplier for Couch Party windows.");
            PlayerNumberBase = Config.Bind("Advanced", "Player number base", -1,
                new ConfigDescription("Whether the game's result player numbers start at 0 or 1. -1 = detect automatically.", new AcceptableValueRange<int>(-1, 1)));
            DebugLogging = Config.Bind("Advanced", "Debug logging", true, "Write extra details to the BepInEx log (useful while testing).");
            SessionResetHours = Config.Bind("Leaderboard", "New evening after hours", 6,
                new ConfigDescription("The 'Tonight' standings start over after this many hours without a race.", new AcceptableValueRange<int>(1, 48)));
            MaxBackups = Config.Bind("Backups", "Backups to keep", 30,
                new ConfigDescription("How many backups to keep (by count, not age). Backups made before a mod update are always kept.", new AcceptableValueRange<int>(5, 500)));
            SyncEnabled = Config.Bind("Sync", "Enabled", true, "Sync profiles, stats and leaderboards with your Couch Party server (needs an address and a key).");
            SyncUrl = Config.Bind("Sync", "Server address", "", "Address of your Couch Party server, e.g. https://your-domain.example/couchparty. Set it in the game: F8 > Sync.");
            SyncKey = Config.Bind("Sync", "Key", "", "This PC's key for the server. Set it in the game: F8 > Sync.");
            SharedMapFolders = Config.Bind("Sync", "Shared map folders", "",
                "Folders in the game's Levels folder whose maps this PC shares with the others, separated by ';', " +
                "e.g. Track Builder maps; My maps. Empty = share none.");
            DownloadMaps = Config.Bind("Sync", "Download maps", true, "Download the maps the other PCs share (into folders of the same names).");
            SharePictures = Config.Bind("Sync", "Adventure pictures", true,
                "Share this PC's pictures of the adventure levels (BepInEx/adventure-thumbnails, if it has any) with the others, " +
                "and download theirs. They replace the game's own thumbnails of those levels (see Map pictures).");
            CheckForUpdates = Config.Bind("Updates", "Check for updates", true, "Ask GitHub for a newer Couch Party when the game starts.");
            InstallUpdates = Config.Bind("Updates", "Install updates", true,
                "Download a newer Couch Party by itself; it runs from the next start. Off: only say that one is out.");
            ExtraBackupFolder = Config.Bind("Backups", "Extra backup folder", "",
                "Optional second folder that gets a copy of every backup, e.g. C:\\Users\\you\\OneDrive\\CouchParty. Empty = off.");

            // Each step runs on its own so one failure can't stop the rest (especially the UI) from starting.
            Step("remove old copies", Updates.RemoveOldCopies);
            Step("load saved data", () => Store.Load(StorageApi.CreateModStorage(this)));

            Step("create UI", () =>
            {
                // Own object that survives scene changes, independent of BepInEx's manager object.
                var host = new GameObject("CouchParty");
                DontDestroyOnLoad(host);
                host.hideFlags = HideFlags.HideAndDontSave;
                host.AddComponent<CouchUI>();
                _host = host;
            });

            // The race view: the track in 3D over the results after a race (MapOverlay, Map3D), and the minimap.
            Step("race view", () => _host.AddComponent<MapOverlay>().Bind(Config));
            Step("map pictures", () => _host.AddComponent<AdventureThumbs>().Bind(Config));

            Step("patch game", () =>
            {
                _harmony = new Harmony(Guid);
                PatchEach(
                    typeof(Patch_CreateCharacter_PublishResults),
                    typeof(Patch_CreateCharacter_Update),
                    typeof(Patch_CreateCharacter_OnEnable),
                    typeof(Patch_PlayerManager_UpdatePlayerNames),
                    typeof(Patch_PlayerManager_SplitscreenCosmetics),
                    typeof(Patch_GameMaster_SpawnPlayers),
                    typeof(Patch_ReadyToReset_TimeOut),
                    typeof(Patch_ReadyToReset_ExternalKill),
                    typeof(Patch_ReadyToReset_DeadResults),
                    typeof(Patch_DamageCharacter_Kill),
                    typeof(Patch_RaceResultsUI_OnOpen),
                    typeof(Patch_GameMaster_OpenResultScreen),
                    typeof(Patch_GameMaster_GetResults2),
                    typeof(Patch_RaceResultsUI_OnClose),
                    typeof(Patch_SelectNextLevelMenu_Redraw), typeof(Patch_InterfaceWithLevelSelector_Update),
                    typeof(Patch_GameMaster_DoNextLevelThing),
                    typeof(MapOverlay.Kills.PatchKill), typeof(MapOverlay.Kills.PatchTimeout),
                    typeof(MapOverlay.PatchResultsOpen), typeof(MapOverlay.PatchResultsClose));
            });

            Step("subscribe to race events", () =>
            {
                RacingApi.LevelLoaded += OnLevelLoaded;
                RacingApi.RoundStarted += OnRoundStarted;
                RacingApi.PlayerSpawned += OnPlayerSpawned;
                RacingApi.CrossedFinishLine += OnCrossedFinishLine;
                RacingApi.Quit += OnQuit;
            });

            Step("add toolbar menu", () => UIApi.AddToolbarDrawer(new Toolbar()));

            Log.LogInfo($"{Name} {Version} loaded. {Store.Profiles.Profiles.Count} profiles, {Store.Leaderboard.Levels.Count} maps with records.");
        }

        private static void Step(string what, Action action)
        {
            try { action(); }
            catch (Exception e) { Log.LogError($"Startup step '{what}' failed: {e}"); }
        }

        private void PatchEach(params Type[] patchClasses)
        {
            foreach (var type in patchClasses)
            {
                try { _harmony.CreateClassProcessor(type).Patch(); }
                catch (Exception e) { Log.LogError($"Patch {type.Name} failed, that feature won't work: {e.Message}"); }
            }
        }

        private void OnLevelLoaded()
        {
            RecordedThisRound = false;
            Debug($"Level loaded: '{Game.CurrentLevelName(null)}' players={Game.ActivePlayerCount()} online={Game.IsOnline}");
            if (!Game.IsLocalMultiplayer()) return;
            try { Outfits.AutosaveFromSlots(); }
            catch (Exception e) { Log.LogError($"Saving outfits failed: {e}"); }

        }

        private void OnRoundStarted()
        {
            RecordedThisRound = false;
            RoundStartTime = UnityEngine.Time.time; // game time: stops while paused, like the stats
            Debug("Round started.");
            StatsTracker.OnRoundStarted();
            CouchUI.Instance?.HideResults(); // in case the results screen closed without telling us (Retry)
            if (!Game.IsLocalMultiplayer()) return;
            LiveRecords.OnRoundStarted();
            CouchUI.Instance?.ShowPreRace();
        }

        private void OnQuit()
        {
            RoundStartTime = -1f;
            StatsTracker.OnQuit();
        }

        private void OnCrossedFinishLine(float time)
        {
            if (Game.IsLocalMultiplayer() && CouchUI.Instance != null)
                CouchUI.Instance.StartCoroutine(LiveRecords.CheckFinish(time));
        }

        private void OnPlayerSpawned() => Game.ApplyNames();

        private void OnDestroy()
        {
            RacingApi.LevelLoaded -= OnLevelLoaded;
            RacingApi.RoundStarted -= OnRoundStarted;
            RacingApi.PlayerSpawned -= OnPlayerSpawned;
            RacingApi.CrossedFinishLine -= OnCrossedFinishLine;
            RacingApi.Quit -= OnQuit;
            _harmony?.UnpatchSelf();
        }

        /// <summary>When the current round started (unscaled time), for race times in the log. Negative = no round.</summary>
        internal static float RoundStartTime = -1f;

        internal static void Debug(string message)
        {
            if (DebugLogging == null || !DebugLogging.Value) return;
            string race = RoundStartTime >= 0 ? $"race {UnityEngine.Time.time - RoundStartTime:0.00} s" : "no race";
            // (invariant: in a Finnish Windows ':' in a format comes out as '.', 20.27.08.872)
            Log.LogInfo($"[debug {DateTime.Now.ToString("HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture)} | {race}] {message}");
        }
    }
}
