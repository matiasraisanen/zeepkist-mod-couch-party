using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CouchParty
{
    /// <summary>
    /// Favourite maps (the user, 2026-11-29: a star on the map selection screen "would be easier to pick between
    /// adventure levels", and "play favourites" in a random order where "continue" after a race goes to the next map).
    ///
    /// Saved on this PC only (ProfileData.FavouriteMaps, level UID -> name): workshop maps differ between PCs, and
    /// picking maps is each couch's own choice. Start fresh keeps them; backups include them (profiles.json).
    ///
    /// How the game works (read from Zeepkist.dll, 2026-11-29):
    /// - The map list is SelectNextLevelMenu (scene SelectLevelScene): 10 rows (fileList); row i on page p shows
    ///   currentDirectory.contents[p * 10 + i - 1]; row 0 of page 0 is "Up one folder". RedrawLevelSelectMenu sets
    ///   each row's icon, so a postfix puts our star on the favourites (Patch_SelectNextLevelMenu_Redraw).
    /// - "Press A to select!" (card_pressToSelect) is written every frame by InterfaceWithLevelSelector.Update (a
    ///   translated text with the accept button filled in); a postfix adds our line with the keys (Hint). The game
    ///   reads only up/down/left/right/accept/cancel there, so X and Y on a controller are free.
    /// - Starting a map: LevelManager.TryGetLevel(uid), copy it into the shared GlobalLevel asset (an adventure level
    ///   becomes IsAdventureLevel = false, UseAvonturenLevel = true), cover the screen, load "GameScene".
    /// - Continue on the results screen: GameMaster.DoNextLevelThing(retry: false) closes the UI, covers the screen,
    ///   destroys the level mode and loads "SelectLevelScene". While playing favourites, our prefix does the same
    ///   but loads the next favourite into GameScene (Patch_GameMaster_DoNextLevelThing). Retry is left alone.
    /// The run ends after the last favourite (Continue goes back to the map list as usual) or whenever any scene
    /// other than GameScene opens (map selection, main menu).
    /// </summary>
    internal static class Favourites
    {
        private const string MapScene = "SelectLevelScene";
        private const string GameScene = "GameScene";

        // ---------------- Saved favourites ----------------

        private static Dictionary<string, string> Saved
        {
            get
            {
                if (Store.Profiles.FavouriteMaps == null) Store.Profiles.FavouriteMaps = new Dictionary<string, string>();
                return Store.Profiles.FavouriteMaps;
            }
        }

        public static int Count => Saved.Count;

        public static bool Has(string uid) => !string.IsNullOrEmpty(uid) && Saved.ContainsKey(uid);

        public static void Toggle(string uid, string name)
        {
            if (string.IsNullOrEmpty(uid)) return;
            bool added = !Saved.Remove(uid);
            if (added) Saved[uid] = string.IsNullOrEmpty(name) ? uid : name;
            Save();
            _nextMissingCheck = 0f;
            Plugin.Log.LogInfo($"Favourite maps: {(added ? "added" : "removed")} '{name}' ({Saved.Count} now).");
            RedrawMenu();
        }

        private static void Save()
        {
            // This PC only: nothing for the sync server, so no upload either.
            Store.SuppressSync = true;
            try { Store.SaveProfiles(); }
            finally { Store.SuppressSync = false; }
        }

        private static LevelScriptableObject FindLevel(string uid)
        {
            if (string.IsNullOrEmpty(uid)) return null;
            try
            {
                var manager = LevelManager.Instance;
                LevelScriptableObject level = null;
                return manager != null && manager.TryGetLevel(uid, out level) ? level : null;
            }
            catch (Exception e)
            {
                Plugin.Debug($"Favourite maps: looking up level {uid} failed: {e.Message}");
                return null;
            }
        }

        /// <summary>Favourites that this PC doesn't have (a workshop map may be missing here), left out of the hint's count.</summary>
        public static int CountMissing()
        {
            if (Time.unscaledTime < _nextMissingCheck) return _missing;
            _nextMissingCheck = Time.unscaledTime + 2f;
            return _missing = Saved.Keys.Count(uid => FindLevel(uid) == null);
        }
        private static float _nextMissingCheck;
        private static int _missing;

        // ---------------- The map selection screen ----------------

        private static SelectNextLevelMenu _menu;
        private static float _nextMenuSearch;

        /// <summary>The game's map list, while the map selection screen is open.</summary>
        public static SelectNextLevelMenu Menu
        {
            get
            {
                if (SceneManager.GetActiveScene().name != MapScene) return null;
                if (_menu == null && Time.unscaledTime >= _nextMenuSearch)
                {
                    _nextMenuSearch = Time.unscaledTime + 0.5f;
                    _menu = UnityEngine.Object.FindObjectOfType<SelectNextLevelMenu>();
                }
                return _menu != null && _menu.isActiveAndEnabled ? _menu : null;
            }
        }

        /// <summary>The menu is starting a map (ours or the game's): no hint, ignore keys.</summary>
        public static bool Starting(SelectNextLevelMenu menu) => _loading || Access.Get(menu, "isStarting", false);

        /// <summary>The highlighted entry of the list if it is a map: its UID and name.</summary>
        public static bool Highlighted(SelectNextLevelMenu menu, out string uid, out string name)
        {
            uid = name = null;
            var entry = Entry(menu, menu.currentCard);
            if (entry == null || !entry.isLevel || string.IsNullOrEmpty(entry.UID)) return false;
            uid = entry.UID;
            var row = menu.currentCard >= 0 && menu.fileList != null && menu.currentCard < menu.fileList.Count ? menu.fileList[menu.currentCard] : null;
            name = FindLevel(uid)?.Name ?? row?.label?.text ?? uid;
            return true;
        }

        /// <summary>What row <paramref name="row"/> of the list shows (the game's own arithmetic), null for "Up one folder".</summary>
        private static DirectoryOrLevel Entry(SelectNextLevelMenu menu, int row)
        {
            var dir = menu?.currentDirectory;
            if (dir?.contents == null || (menu.currentPage == 0 && row == 0)) return null;
            int index = menu.currentPage * 10 + row - 1;
            return index >= 0 && index < dir.contents.Count ? dir.contents[index] : null;
        }

        /// <summary>After the game drew the list: a star in place of the icon of every favourite.</summary>
        public static void MarkRows(SelectNextLevelMenu menu)
        {
            if (menu?.fileList == null || Saved.Count == 0) return;
            for (int i = 0; i < menu.fileList.Count; i++)
            {
                var entry = Entry(menu, i);
                var icon = menu.fileList[i]?.icon;
                if (entry == null || !entry.isLevel || icon == null || !Has(entry.UID)) continue;
                icon.sprite = StarSprite;
                icon.enabled = true;
            }
        }

        /// <summary>Has the game draw the list again (after a favourite changed).</summary>
        private static void RedrawMenu()
        {
            var menu = Menu;
            if (menu == null) return;
            try { menu.HoverButton(menu.currentCard); }
            catch (Exception e) { Plugin.Debug($"Favourite maps: redrawing the list failed: {e.Message}"); }
        }

        /// <summary>Keys on the map selection screen (called every frame from CouchUI.Update).</summary>
        public static void MenuKeys()
        {
            NoteDevice();
            bool play = KeyDown(Plugin.PlayFavouritesKey.Value) || KeyDown(Plugin.PlayFavouritesPadButton.Value);
            bool toggle = KeyDown(Plugin.FavouriteKey.Value) || KeyDown(Plugin.FavouritePadButton.Value);
            if (!play && !toggle) return;
            var menu = Menu;
            if (menu == null || Starting(menu)) return;
            if (play) { Play(menu); return; }
            if (Highlighted(menu, out string uid, out string name)) Toggle(uid, name);
        }

        private static bool KeyDown(KeyCode key)
        {
            if (key == KeyCode.None) return false;
            try { return Input.GetKeyDown(key); }
            catch { return false; }
        }

        // The hint names controller buttons or keyboard keys, whichever was pressed last (a controller to begin with:
        // it's a couch). Stick and d-pad are axes, not buttons, but A to open a folder or pick a map counts.
        private static bool _keyboard;

        private static void NoteDevice()
        {
            try
            {
                if (!Input.anyKeyDown) return;
                for (var k = KeyCode.JoystickButton0; k <= KeyCode.JoystickButton19; k++)
                    if (Input.GetKeyDown(k)) { _keyboard = false; return; }
                if (Input.GetMouseButtonDown(0) || Input.GetMouseButtonDown(1) || Input.GetMouseButtonDown(2)) return;
                _keyboard = true;
            }
            catch { }
        }

        private static string KeyName(KeyCode pad, KeyCode key)
        {
            if (!_keyboard && pad != KeyCode.None) return PadButtonName(pad);
            return key != KeyCode.None ? key.ToString() : pad != KeyCode.None ? PadButtonName(pad) : null;
        }

        private static string PadButtonName(KeyCode k)
        {
            switch (k)
            {
                case KeyCode.JoystickButton0: return "A";
                case KeyCode.JoystickButton1: return "B";
                case KeyCode.JoystickButton2: return "X";
                case KeyCode.JoystickButton3: return "Y";
                case KeyCode.JoystickButton4: return "LB";
                case KeyCode.JoystickButton5: return "RB";
                case KeyCode.JoystickButton6: return "Back";
                case KeyCode.JoystickButton7: return "Start";
                default: return k.ToString();
            }
        }

        /// <summary>Our second line under the game's "Press A to select!" (the game writes that text every frame, so
        /// Patch_InterfaceWithLevelSelector_Update adds this after it): "Y: add to favourites   X: play your 3
        /// favourites". Null when there is nothing to say (a folder and no favourites).</summary>
        public static string Hint(SelectNextLevelMenu menu)
        {
            if (menu == null || Starting(menu)) return null;
            var parts = new List<string>(2);
            string toggleKey = KeyName(Plugin.FavouritePadButton.Value, Plugin.FavouriteKey.Value);
            if (toggleKey != null && Highlighted(menu, out string uid, out _))
                parts.Add($"{toggleKey}: {(Has(uid) ? "remove from" : "add to")} favourites");
            int playable = Count > 0 ? Count - CountMissing() : 0;
            string playKey = KeyName(Plugin.PlayFavouritesPadButton.Value, Plugin.PlayFavouritesKey.Value);
            if (playKey != null && playable > 0)
                parts.Add(playable == 1 ? $"{playKey}: play your favourite" : $"{playKey}: play your {playable} favourites");
            return parts.Count == 0 ? null : string.Join("      ", parts);
        }

        // ---------------- Playing favourites ----------------

        private static List<string> _queue;   // level UIDs in the shuffled order
        private static int _index;            // the map being played now
        private static bool _loading;         // between pressing Play / Continue and the map's scene opening

        public static bool Playing => _queue != null;

        /// <summary>For the results screen: which map this is (1-based) of how many, and what Continue does next.</summary>
        public static bool Progress(out int number, out int total, out string nextName)
        {
            number = total = 0;
            nextName = null;
            if (_queue == null) return false;
            number = _index + 1;
            total = _queue.Count;
            int next = NextIndex();
            nextName = next >= 0 ? NameOf(_queue[next]) : null;
            return true;
        }

        private static string NameOf(string uid) => FindLevel(uid)?.Name ?? (Saved.TryGetValue(uid, out var n) ? n : uid);

        /// <summary>The next map in the queue this PC has, or -1 after the last.</summary>
        private static int NextIndex()
        {
            for (int i = _index + 1; i < _queue.Count; i++)
                if (FindLevel(_queue[i]) != null) return i;
            return -1;
        }

        /// <summary>"Play favourites": every favourite this PC has, shuffled, starting with the first.</summary>
        public static void Play(SelectNextLevelMenu menu)
        {
            if (menu == null || Starting(menu)) return;
            var uids = Saved.Keys.Where(uid => FindLevel(uid) != null).ToList();
            if (uids.Count == 0)
            {
                Plugin.Log.LogInfo("Favourite maps: none to play.");
                return;
            }
            var random = new System.Random();
            for (int i = uids.Count - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                (uids[i], uids[j]) = (uids[j], uids[i]);
            }
            _queue = uids;
            _index = 0;
            Plugin.Log.LogInfo($"Favourite maps: playing {uids.Count} in random order, first '{NameOf(uids[0])}'.");
            Access.Set(menu, "isStarting", true); // like the game's own start: the list stops taking input
            Load(menu.GlobalLevel, FindLevel(uids[0]), null);
        }

        /// <summary>
        /// Continue on the results screen (GameMaster.DoNextLevelThing, retry false). True when we took over and the
        /// next favourite is loading; false lets the game go back to the map list (not playing favourites, online,
        /// or that was the last one).
        /// </summary>
        public static bool Continue(GameMaster gm)
        {
            if (_queue == null || _loading || Game.IsOnline) return false;
            int next = NextIndex();
            if (next < 0)
            {
                Plugin.Log.LogInfo("Favourite maps: that was the last one, back to the map list.");
                Stop();
                return false;
            }
            var global = gm?.setupScript?.GlobalLevel ?? Access.Get<LevelScriptableObject>(gm, "GlobalLevel");
            var level = FindLevel(_queue[next]);
            if (global == null || level == null)
            {
                Plugin.Log.LogWarning("Favourite maps: can't load the next map, back to the map list.");
                Stop();
                return false;
            }
            _index = next;
            Plugin.Log.LogInfo($"Favourite maps: next is '{level.Name}' ({_index + 1} of {_queue.Count}).");
            Load(global, level, gm);
            return true;
        }

        public static void Stop()
        {
            if (_queue != null) Plugin.Debug("Favourite maps: run over.");
            _queue = null;
            _loading = false;
        }

        /// <summary>A scene opened: the run is over anywhere but in a race.</summary>
        public static void OnSceneChanged(string scene)
        {
            _menu = null;
            _nextMenuSearch = 0f;
            _loading = false;
            if (scene != GameScene) Stop();
        }

        private static void Load(LevelScriptableObject global, LevelScriptableObject level, GameMaster gm)
        {
            if (global == null || level == null || CouchUI.Instance == null)
            {
                Plugin.Log.LogWarning("Favourite maps: can't start the map (game objects missing).");
                Stop();
                return;
            }
            _loading = true;
            CouchUI.Instance.StartCoroutine(LoadRoutine(global, level, gm));
        }

        private static IEnumerator LoadRoutine(LevelScriptableObject global, LevelScriptableObject level, GameMaster gm)
        {
            bool fromRace = gm != null;
            try
            {
                if (fromRace) UnityEngine.Object.FindObjectOfType<UIManager>()?.CloseAll();
                AnimateWhitePanel.AnimateTheCircle(true, 0.75f, 0f, true, false);
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Favourite maps: covering the screen failed: {e.Message}"); }

            yield return new WaitForSecondsRealtime(0.8f);

            try
            {
                if (fromRace)
                {
                    if (gm != null && gm.currentLevelMode != null) UnityEngine.Object.Destroy(gm.currentLevelMode.gameObject);
                    try { PlayerManager.Instance?.steamAchiever?.StopWorkshopPlaytimeTracking(); }
                    catch (Exception e) { Plugin.Debug("Favourite maps: stopping playtime tracking failed: " + e.Message); }
                }
                global.Copy(level);
                if (global.IsAdventureLevel)
                {
                    // What the game's own map list does with an adventure level played from it.
                    global.IsAdventureLevel = false;
                    global.UseAvonturenLevel = true;
                }
                SceneManager.LoadScene(GameScene);
            }
            catch (Exception e)
            {
                Plugin.Log.LogError($"Favourite maps: loading '{level?.Name}' failed: {e}");
                Stop();
                // Don't leave the screen covered: back to the map list.
                try { SceneManager.LoadScene(MapScene); } catch { /* nothing more to do */ }
            }
        }

        // ---------------- Star pictures ----------------

        private static Texture2D _star;
        private static Sprite _starSprite;

        /// <summary>Gold star with a dark shadow, 64 x 64.</summary>
        public static Texture2D Star => _star != null ? _star : _star = DrawStar();

        private static Sprite StarSprite
        {
            get
            {
                if (_starSprite == null)
                {
                    _starSprite = Sprite.Create(Star, new Rect(0, 0, Star.width, Star.height), new Vector2(0.5f, 0.5f), 100f);
                    _starSprite.name = "Couch Party favourite star";
                    _starSprite.hideFlags = HideFlags.HideAndDontSave;
                }
                return _starSprite;
            }
        }

        private static Texture2D DrawStar()
        {
            const int size = 64, samples = 4;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            var gold = new Color(1f, 0.9f, 0.2f, 1f);
            var shadow = new Color(0.25f, 0.02f, 0.02f, 0.75f);
            var pixels = new Color[size * size];
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float fill = 0, shade = 0;
                for (int sy = 0; sy < samples; sy++)
                for (int sx = 0; sx < samples; sx++)
                {
                    // Texture rows go bottom-up; the star points up. Centre (31, 33), outer radius 29.
                    float px = x + (sx + 0.5f) / samples, py = y + (sy + 0.5f) / samples;
                    bool inStar = InStar(px - 31f, py - 33f, 29f);
                    if (inStar) fill++;
                    else if (InStar(px - 33f, py - 31f, 29f)) shade++; // shadow 2 px down and right
                }
                fill /= samples * samples;
                shade /= samples * samples;
                var c = Color.Lerp(new Color(shadow.r, shadow.g, shadow.b, shadow.a * shade), gold, fill);
                c.a = Mathf.Max(fill, shadow.a * shade);
                pixels[y * size + x] = c;
            }
            tex.SetPixels(pixels);
            tex.Apply();
            return tex;
        }

        /// <summary>Is (x, y) inside a five-pointed star of outer radius r, pointing up?</summary>
        private static bool InStar(float x, float y, float r)
        {
            float inner = r * 0.45f;
            // Ten corners alternating outer and inner; even-odd point-in-polygon test.
            bool inside = false;
            for (int i = 0, j = 9; i < 10; j = i++)
            {
                float ai = Mathf.PI / 2f + i * Mathf.PI / 5f, aj = Mathf.PI / 2f + j * Mathf.PI / 5f;
                float ri = i % 2 == 0 ? r : inner, rj = j % 2 == 0 ? r : inner;
                float xi = Mathf.Cos(ai) * ri, yi = Mathf.Sin(ai) * ri, xj = Mathf.Cos(aj) * rj, yj = Mathf.Sin(aj) * rj;
                if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi) inside = !inside;
            }
            return inside;
        }
    }
}
