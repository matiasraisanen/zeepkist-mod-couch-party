using System;
using System.Collections.Generic;
using System.Linq;
using Steamworks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CouchParty
{
    /// <summary>All Couch Party on-screen UI, drawn with Unity's immediate-mode GUI.</summary>
    public class CouchUI : MonoBehaviour
    {
        public enum Tab { Players, Profiles, Leaderboard, Stats, Fame, Tonight, Backups, Sync, Cosmetics }

        public static CouchUI Instance { get; private set; }

        private const float BaseHeight = 1080f;
        private const int WindowId = 0x0C0C;

        // Main window
        private bool _open;
        private Tab _tab = Tab.Players;
        private Rect _windowRect = new Rect(60, 60, 1560, 900);

        /// <summary>Columns of stats / Hall of Fame cards that fit: 4 at full width, fewer on a small screen.</summary>
        private int Columns => _windowRect.width >= 1450 ? 4 : _windowRect.width >= 1050 ? 3 : 2;
        private Vector2 _scroll;

        // Players tab
        private int _pickingForSlot = -1;
        private int _outfitForSlot = -1;                       // Who's playing: whose Outfit... list is open
        private List<Outfits.GarageChoice> _garageList;        // the garage's favourites, read when that list opens
        private string _renamingOutfit;                        // OutfitKey of the garage outfit being named
        private string _outfitNameText;
        private bool _focusOutfitName;
        private const string OutfitNameControl = "cp_outfitname";

        // Profiles tab
        private string _newName = "";
        private bool _friendPicker;
        private string _friendSearch = "";
        private List<FriendEntry> _friends;
        private string _friendsError;
        private string _confirmDeleteId;
        private string _renamingId;
        private string _renameText;
        private bool _focusRename;

        // Leaderboard tab
        private string _expandedLevel;
        private string _confirmClearLevel;
        private string _confirmRemove;
        private List<Backups.Entry> _backupList;
        private string _confirmRestore;
        private string _flash;
        private float _flashUntil;
        private string _statsProfileId;
        private bool _lbAllRuns;        // Leaderboard tab: all runs instead of best per player
        private bool _statsTonight;     // Stats tab: tonight's stats instead of all time
        private bool _pickerOpen;       // Stats tab: the player list under the name is open
        private Rect _pickerRect;       // where the name button was drawn (last repaint)
        private bool _resultsAllRuns;   // results screen: same

        // Overlays
        private RaceSummary _results;
        private float _popupUntil;
        private string _popupLevelName;
        private List<BestTime> _popupRanked = new List<BestTime>();

        // "New map record!" popup
        private float _recordUntil;
        private string _recordName, _recordPrevName;
        private float _recordTime, _recordPrevTime;

        // Blocks the game's input while the mouse is over our window or we're typing (via ZeepSDK).
        private IDisposable _inputBlock;
        private bool _blockInput;
        private bool _typing;           // one of our text boxes has focus (last repaint)

        // Favourite maps: the game's results screen while it is open; the map selection scene's name.
        private RaceResultsUI _resultsScreen;
        private const string MapSelectScene = "SelectLevelScene";
        private const string SearchControl = "cp_search";

        // Styles
        private bool _stylesReady;
        private GUIStyle _title, _header, _label, _small, _row, _gold, _green, _greenCenter, _dim, _panel, _button, _tabOn, _tabOff, _field;
        // Profiles tab: colour-coded buttons (the same colour on the button and its confirmation), chips, stats link.
        private GUIStyle _btnReset, _btnDelete, _rowHover, _chip, _card, _thumbBack, _cardButton, _statsLink, _statsLinkHover;
        private GUIStyle _picker, _pickItem, _pickItemOn, _pickRaces;
        private GUIStyle _ovFav1, _ovFav2;
        private Texture2D _panelTex;

        // "Loaded" hint shown in the corner for a while after start-up.
        private float _hintUntil = -1f;
        private bool _announced;

        private void Awake()
        {
            Instance = this;
            Plugin.Log.LogInfo("Couch Party UI ready.");
        }

        private void Start()
        {
            SceneManager.activeSceneChanged += OnSceneChanged;
            _sceneName = SceneManager.GetActiveScene().name;
            try { _inputBlock = ZeepSDK.Controls.ControlsApi.DisableAllInput(() => _blockInput); }
            catch (Exception e) { Plugin.Log.LogWarning($"Input blocking not available (clicks may reach the game): {e.Message}"); }
        }

        private void OnDestroy()
        {
            SceneManager.activeSceneChanged -= OnSceneChanged;
            _inputBlock?.Dispose();
        }

        private static string _sceneName;

        private static void OnSceneChanged(Scene from, Scene to)
        {
            _sceneName = to.name;
            Favourites.OnSceneChanged(to.name);
            if (Instance != null) Instance._resultsScreen = null;
            if (_sceneName != "GameScene") Plugin.RoundStartTime = -1f;
            Plugin.Debug($"Scene: '{_sceneName}'");
        }

        /// <summary>Popups only make sense while actually racing, not in menus or the character creator.</summary>
        private static bool InGameScene => _sceneName == null || _sceneName == "GameScene";

        private bool PopupVisible => Time.unscaledTime < _popupUntil;

        // ---------------- Public API ----------------

        public void Open(Tab tab)
        {
            _tab = tab;
            _open = true;
        }

        public void ShowResults(RaceSummary summary)
        {
            _results = summary;
            _resultsAllRuns = false;
            _popupUntil = 0; // results replace the top-times popup
        }

        public void ShowRecord(string name, float time, string previousName, float previousTime)
        {
            _recordName = name;
            _recordTime = time;
            _recordPrevName = previousName;
            _recordPrevTime = previousTime;
            _recordUntil = Time.unscaledTime + Mathf.Max(2f, Plugin.PreRacePopupSeconds.Value);
        }

        public void HideResults() => _results = null;

        /// <summary>The game's results screen opened (or closed: null), for the favourites line next to Continue.</summary>
        public void SetResultsScreen(RaceResultsUI ui) => _resultsScreen = ui;

        public void ShowPreRace()
        {
            RefreshPopupData();
            _popupUntil = Time.unscaledTime + Mathf.Max(1f, Plugin.PreRacePopupSeconds.Value);
        }

        // ---------------- Unity ----------------

        private void Update()
        {
            // First frame the game's player manager exists (main menu): announce ourselves.
            if (!_announced && PlayerManager.Instance != null)
            {
                _announced = true;
                _hintUntil = Time.unscaledTime + 15f;
                try
                {
                    if (Store.LoadWarning != null) ZeepSDK.Messaging.MessengerApi.LogWarning("Couch Party: " + Store.LoadWarning, 10f);
                    else ZeepSDK.Messaging.MessengerApi.LogSuccess($"Couch Party loaded. Press {Plugin.ToggleWindowKey.Value}", 5f);
                }
                catch (Exception e) { Plugin.Debug("Messenger not available: " + e.Message); }
                Sync.SyncNow(this); // pull what other PCs added (does nothing if sync isn't set up)
                StartCoroutine(Updates.Check());
            }

            if (Input.GetKeyDown(Plugin.ToggleWindowKey.Value))
            {
                _open = !_open;
                _pickingForSlot = -1;
                ForgetRowState();
                _friendPicker = false;
            }

            if (InGameScene) StatsTracker.Tick();
            if (_open && _outfitForSlot >= 0) Thumbnails.Tick();
            Sync.Tick(this);

            // Map selection: favourite the highlighted map, play favourites (not while typing in our window).
            if (_sceneName == MapSelectScene && !_typing) Favourites.MenuKeys();

            // F9 switches views: on the Stats tab all time / tonight, on the results screen best per player / all runs.
            if (Input.GetKeyDown(Plugin.SwitchViewKey.Value))
            {
                if (_open && _tab == Tab.Stats) _statsTonight = !_statsTonight;
                else if (_results != null && InGameScene) _resultsAllRuns = !_resultsAllRuns;
            }
        }

        private void LateUpdate()
        {
            // The game hides the mouse while racing; we need it while our window is open.
            if (_open)
            {
                Cursor.visible = true;
                Cursor.lockState = CursorLockMode.None;
            }
        }

        private void OnGUI()
        {
            EnsureStyles();
            float scale = Screen.height / BaseHeight * Mathf.Clamp(Plugin.UiScale.Value, 0.5f, 3f);
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(scale, scale, 1f));
            float vw = Screen.width / scale, vh = Screen.height / scale;

            if (Time.unscaledTime < _hintUntil && !_open)
                GUI.Label(new Rect(16, vh - 44, 600, 36), $"Couch Party {Plugin.Version}: press {Plugin.ToggleWindowKey.Value}", _gold);

            bool inGame = InGameScene;
            if (!inGame) { _popupUntil = 0; _recordUntil = 0; _results = null; }

            if (_results != null)
            {
                DrawResults(vw, vh);
                try { DrawSidePanel(vw, vh); }
                catch (Exception e) { Plugin.Debug("Side panel failed: " + e.Message); }
            }
            if (_resultsScreen != null && inGame && Favourites.Playing)
            {
                try { DrawFavouritesLine(vw, vh, scale); }
                catch (Exception e) { Plugin.Debug("Favourites line failed: " + e.Message); }
            }
            if (Time.unscaledTime < _recordUntil) DrawRecord(vw);
            else if (_results == null && PopupVisible) DrawPreRace(vw);

            if (_open)
            {
                _windowRect.width = Mathf.Min(_windowRect.width, vw - 20);
                _windowRect.height = Mathf.Min(_windowRect.height, vh - 20);
                DrawOutline(_windowRect, 4f);
                _windowRect = GUI.Window(WindowId, _windowRect, DrawWindow, "", _panel);
                _windowRect.x = Mathf.Clamp(_windowRect.x, 0, vw - _windowRect.width);
                _windowRect.y = Mathf.Clamp(_windowRect.y, 0, vh - _windowRect.height);
            }

            // Keep clicks and key presses from reaching the game while the mouse is over our window or a text box has focus.
            if (Event.current.type == EventType.Repaint)
            {
                var mouse = new Vector2(Input.mousePosition.x / scale, (Screen.height - Input.mousePosition.y) / scale);
                string focused = GUI.GetNameOfFocusedControl();
                bool typing = focused == NewNameControl || focused == RenameControl || focused == SearchControl ||
                              focused == SyncUrlControl || focused == SyncKeyControl || focused == WipeControl ||
                              focused == OutfitNameControl;
                _typing = typing;
                _blockInput = _open && (_windowRect.Contains(mouse) || typing);
            }
        }

        // ---------------- Main window ----------------

        private void DrawWindow(int id)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("Couch Party", _title);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Unlock cosmetics", _tab == Tab.Cosmetics ? _tabOn : _button, GUILayout.Width(230)))
            {
                _tab = Tab.Cosmetics;
                _scroll = Vector2.zero;
                ForgetRowState();
                Redraw();
            }
            string syncLabel = Sync.Busy ? "Sync..." : Sync.LastError != null ? "Sync (!)" : "Sync";
            if (GUILayout.Button(syncLabel, _tab == Tab.Sync ? _tabOn : _button, GUILayout.Width(120))) { OpenSyncTab(); ForgetRowState(); Redraw(); }
            if (GUILayout.Button("Backups", _tab == Tab.Backups ? _tabOn : _button, GUILayout.Width(140)))
            {
                _tab = Tab.Backups;
                _backupList = null;
                _scroll = Vector2.zero;
                ForgetRowState();
                Redraw();
            }
            if (GUILayout.Button("Close", _button, GUILayout.Width(110))) { _open = false; ForgetRowState(); Redraw(); }
            GUILayout.EndHorizontal();
            if (Store.LoadWarning != null) GUILayout.Label(Store.LoadWarning, _gold);

            GUILayout.BeginHorizontal();
            TabButton("Who's playing", Tab.Players);
            TabButton("Profiles", Tab.Profiles);
            TabButton("Leaderboard", Tab.Leaderboard);
            TabButton("Stats", Tab.Stats);
            TabButton("Hall of Fame", Tab.Fame);
            TabButton("Tonight", Tab.Tonight);
            GUILayout.EndHorizontal();
            GUILayout.Space(8);

            // Vertical scrolling only: a horizontal bar would just mean a few pixels of rounding.
            _scroll = GUILayout.BeginScrollView(_scroll, false, false, GUIStyle.none, GUI.skin.verticalScrollbar);
            switch (_tab)
            {
                case Tab.Players: DrawPlayersTab(); break;
                case Tab.Profiles: DrawProfilesTab(); break;
                case Tab.Leaderboard: DrawLeaderboardTab(); break;
                case Tab.Stats: DrawStatsTab(); break;
                case Tab.Fame: DrawFameTab(); break;
                case Tab.Tonight: DrawTonightTab(); break;
                case Tab.Backups: DrawBackupsTab(); break;
                case Tab.Sync: DrawSyncTab(); break;
                case Tab.Cosmetics: DrawCosmeticsTab(); break;
            }
            GUILayout.EndScrollView();

            GUILayout.Label(_tab == Tab.Stats
                ? $"{Plugin.ToggleWindowKey.Value}: open/close this window   {Plugin.SwitchViewKey.Value}: switch all time / tonight"
                : $"{Plugin.ToggleWindowKey.Value}: open/close this window", _small);
            GUI.DragWindow(new Rect(0, 0, 10000, 50));
        }

        private void TabButton(string text, Tab tab)
        {
            if (GUILayout.Button(text, _tab == tab ? _tabOn : _tabOff))
            {
                _tab = tab;
                _scroll = Vector2.zero;
                _pickingForSlot = -1;
                _friendPicker = false;
                ForgetRowState();
                Redraw();
            }
        }

        /// <summary>
        /// After a click that changes what's drawn (another tab, a row added or removed), stop drawing this event.
        /// IMGUI would otherwise lay out the new controls against the old layout ("Getting control N's position in a
        /// group with only N controls"). The next frame draws everything fresh. Never call it inside a try/catch.
        /// </summary>
        private static void Redraw() => GUIUtility.ExitGUI();

        /// <summary>Open confirmations and the rename box belong to the screen they were opened on.</summary>
        private void ForgetRowState()
        {
            _confirmDeleteId = _confirmResetId = _renamingId = null;
            _confirmRestore = _confirmClearLevel = _confirmRemove = null;
            _confirmNewEvening = _confirmForget = _wipeOpen = _pickerOpen = false;
            _outfitForSlot = -1;
            _garageList = null;
            _renamingOutfit = null;
        }

        // ---------------- Players tab ----------------

        private void DrawPlayersTab()
        {
            for (int slot = 0; slot < Game.MaxSlots; slot++)
            {
                var profile = Store.GetSlotProfile(slot);
                bool active = Game.IsSlotActive(slot);

                GUILayout.BeginVertical(_row);
                GUILayout.BeginHorizontal();
                GUILayout.Label($"Player {slot + 1}", _header, GUILayout.Width(150));
                GUILayout.Label(profile?.Name ?? NoValue, profile != null ? _label : _dim, GUILayout.Width(220));
                // Fixed width, cut short with "…": a long outfit must not push the buttons out of the window.
                if (profile != null) GUILayout.Label(Fit(Outfits.OutfitLabel(profile) ?? "", _smallClip, 520), _smallClip, GUILayout.Width(520));
                GUILayout.FlexibleSpace();
                if (active) GUILayout.Label("in game", _green, GUILayout.Width(90));
                if (profile != null && GUILayout.Button("Outfit", _outfitForSlot == slot ? _tabOn : _button, GUILayout.Width(150)))
                {
                    _outfitForSlot = _outfitForSlot == slot ? -1 : slot;
                    _garageList = _outfitForSlot >= 0 ? Outfits.GarageFavourites() : null;
                    _pickingForSlot = -1;
                    Redraw();
                }
                if (GUILayout.Button("Choose profile", _pickingForSlot == slot ? _tabOn : _button, GUILayout.Width(190)))
                {
                    _pickingForSlot = _pickingForSlot == slot ? -1 : slot;
                    _outfitForSlot = -1;
                    Redraw();
                }
                GUILayout.EndHorizontal();

                if (_pickingForSlot == slot) DrawProfileChooser(slot);
                if (_outfitForSlot == slot && profile != null) DrawGarageOutfits(profile);
                GUILayout.EndVertical();
                GUILayout.Space(4);
            }
        }

        // Outfit cards: a picture of the outfit (Thumbnails), its name, Rename and Load / Wearing.
        private const float CardWidth = 206, CardGap = 8, CardInner = CardWidth - 12, ThumbHeight = 160, CardButton = 95;

        /// <summary>Who's playing > Outfit: the garage's favourite outfits and Plain as cards, each with Load, or Wearing for the one the player has on.</summary>
        private void DrawGarageOutfits(Profile profile)
        {
            const float indent = 150;
            int count = _garageList?.Count ?? 0;
            int perRow = Mathf.Max(2, (int)((_windowRect.width - 120 - indent) / (CardWidth + CardGap)));
            string wearing = Outfits.OutfitKey(profile);

            GUILayout.Space(6);
            if (count == 0)
            {
                GUILayout.BeginHorizontal(); GUILayout.Space(indent);
                GUILayout.Label("No garage favourites on this PC.", _dim);
                GUILayout.EndHorizontal();
                GUILayout.Space(4);
            }
            // The garage's outfits, then Plain.
            for (int start = 0; start <= count; start += perRow)
            {
                GUILayout.BeginHorizontal(); GUILayout.Space(indent);
                for (int i = start; i < Mathf.Min(start + perRow, count + 1); i++)
                {
                    if (i < count) DrawGarageCard(profile, _garageList[i], i, wearing);
                    else DrawPlainCard(profile);
                    GUILayout.Space(CardGap);
                }
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();
                GUILayout.Space(CardGap);
            }
        }

        private void DrawGarageCard(Profile profile, Outfits.GarageChoice choice, int i, string wearing)
        {
            bool renaming = choice.Key != null && _renamingOutfit == choice.Key;
            bool save = renaming && EnterPressedIn(OutfitNameControl);
            bool cancel = renaming && KeyPressedIn(OutfitNameControl, KeyCode.Escape);

            GUILayout.BeginVertical(_card, GUILayout.Width(CardWidth));
            DrawThumb(Thumbnails.Get(choice.Key, () => Outfits.GarageCosmetics(choice.Ids)));
            if (renaming)
            {
                GUI.SetNextControlName(OutfitNameControl);
                _outfitNameText = GUILayout.TextField(_outfitNameText ?? "", 32, _field, GUILayout.Width(CardInner));
                if (_focusOutfitName) { GUI.FocusControl(OutfitNameControl); _focusOutfitName = false; }
            }
            else
                GUILayout.Label(Fit(Outfits.OutfitName(choice.Key) ?? $"Outfit {i + 1}", _labelBold, CardInner), _labelBold, GUILayout.Width(CardInner));
            GUILayout.Space(4);
            GUILayout.BeginHorizontal();
            if (choice.Key != null && GUILayout.Button(renaming ? "Save" : "Rename", renaming ? _tabOn : _cardButton, GUILayout.Width(CardButton)))
            {
                if (renaming) save = true;
                else
                {
                    _renamingOutfit = choice.Key;
                    _outfitNameText = Outfits.OutfitName(choice.Key) ?? "";
                    _focusOutfitName = true;
                    Redraw();
                }
            }
            GUILayout.FlexibleSpace();
            if (LoadOrWearing(choice.Key != null && choice.Key == wearing)) { Outfits.LoadGarage(profile, choice.Ids); Redraw(); }
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();

            if (save) { Outfits.SetOutfitName(choice.Key, _outfitNameText); _renamingOutfit = null; Redraw(); }
            else if (cancel) { _renamingOutfit = null; Redraw(); }
        }

        private void DrawPlainCard(Profile profile)
        {
            GUILayout.BeginVertical(_card, GUILayout.Width(CardWidth));
            DrawThumb(Thumbnails.Get(Outfits.PlainKey(profile), () => Outfits.PlainCosmetics(profile)));
            GUILayout.Label("Plain", _labelBold, GUILayout.Width(CardInner));
            GUILayout.Space(4);
            GUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            if (LoadOrWearing(profile.Garage == null)) { Outfits.ClearGarage(profile); Redraw(); }
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();
        }

        /// <summary>The outfit's picture, or an empty dark box while it's being made (or if there's none).</summary>
        private void DrawThumb(Texture picture)
        {
            var rect = GUILayoutUtility.GetRect(CardInner, ThumbHeight, GUILayout.Width(CardInner), GUILayout.Height(ThumbHeight));
            if (Event.current.type != EventType.Repaint) return;
            _thumbBack.Draw(rect, false, false, false, false);
            if (picture != null) GUI.DrawTexture(rect, picture, ScaleMode.ScaleAndCrop, false);
        }

        /// <summary>A Load button, or a green "Wearing" in its place. True when Load is clicked.</summary>
        private bool LoadOrWearing(bool wearing)
        {
            if (!wearing) return GUILayout.Button("Load", _cardButton, GUILayout.Width(CardButton));
            GUILayout.Label("Wearing", _greenCenter, GUILayout.Width(CardButton));
            return false;
        }

        /// <summary>The text cut short with "…" so it fits in `width` (reference pixels) in this style.</summary>
        private static string Fit(string text, GUIStyle style, float width)
        {
            if (string.IsNullOrEmpty(text) || style.CalcSize(new GUIContent(text)).x <= width) return text;
            int lo = 0, hi = text.Length;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (style.CalcSize(new GUIContent(text.Substring(0, mid).TrimEnd() + "\u2026")).x <= width) lo = mid;
                else hi = mid - 1;
            }
            return text.Substring(0, lo).TrimEnd() + "\u2026";
        }

        private void DrawProfileChooser(int slot)
        {
            var profiles = Store.Profiles.Profiles.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
            if (profiles.Count == 0)
            {
                GUILayout.Label("No profiles yet. Create some in the Profiles tab.", _dim);
                if (GUILayout.Button("Go to Profiles", _button)) { _tab = Tab.Profiles; _pickingForSlot = -1; Redraw(); }
                return;
            }

            if (GUILayout.Button("(no profile)", _button)) { Store.AssignSlot(slot, null); _pickingForSlot = -1; Game.ApplyNames(); Redraw(); }
            foreach (var p in profiles)
            {
                int inSlot = Array.IndexOf(Store.Profiles.SlotProfileIds, p.Id);
                string label = inSlot >= 0 && inSlot != slot ? $"{p.Name}   (now Player {inSlot + 1})" : p.Name;
                if (GUILayout.Button(label, _button))
                {
                    Store.AssignSlot(slot, p);
                    _pickingForSlot = -1;
                    Game.ApplyNames();
                    Redraw();
                }
            }
        }

        // ---------------- Profiles tab ----------------

        private const string NewNameControl = "cp_new_name";
        private const string RenameControl = "cp_rename";

        /// <summary>True (and consumes the event) when Enter is pressed while the named text field has focus.</summary>
        private static bool EnterPressedIn(string control) => KeyPressedIn(control, KeyCode.Return) || KeyPressedIn(control, KeyCode.KeypadEnter);

        private static bool KeyPressedIn(string control, KeyCode key)
        {
            var e = Event.current;
            if (e.type != EventType.KeyDown || e.keyCode != key || GUI.GetNameOfFocusedControl() != control) return false;
            e.Use();
            return true;
        }

        private void DrawProfilesTab()
        {
            if (_friendPicker) { DrawFriendPicker(); return; }

            // Add a profile by name (Enter or button).
            bool add = EnterPressedIn(NewNameControl);
            GUILayout.BeginHorizontal();
            GUI.SetNextControlName(NewNameControl);
            _newName = GUILayout.TextField(_newName ?? "", 32, _field, GUILayout.MinWidth(300));
            GUI.enabled = !string.IsNullOrWhiteSpace(_newName);
            if (GUILayout.Button("Add name", _button, GUILayout.Width(150))) add = true;
            GUI.enabled = true;
            GUILayout.EndHorizontal();
            if (add && !string.IsNullOrWhiteSpace(_newName))
            {
                AddProfile(_newName.Trim(), 0);
                _newName = "";
                Redraw();
            }
            if (GUILayout.Button("Add from Steam friends...", _button)) { OpenFriendPicker(); Redraw(); }
            DrawFlash();
            GUILayout.Space(10);

            var profiles = Store.Profiles.Profiles.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
            if (profiles.Count == 0) GUILayout.Label("No profiles yet.", _dim);
            foreach (var p in profiles) DrawProfileRow(p);
        }

        private string _confirmResetId;
        /// <summary>Each profile row's area from the last repaint, for the hover look and clicking through to the stats.</summary>
        private readonly Dictionary<string, Rect> _profileRowRects = new Dictionary<string, Rect>();

        private void DrawProfileRow(Profile p)
        {
            bool busy = _renamingId == p.Id || _confirmDeleteId == p.Id || _confirmResetId == p.Id;
            bool hover = !busy && _profileRowRects.TryGetValue(p.Id, out var last) && last.Contains(Event.current.mousePosition);

            GUILayout.BeginVertical(hover ? _rowHover : _row);
            GUILayout.BeginHorizontal();
            if (_renamingId == p.Id) DrawRename(p);
            else
            {
                GUILayout.Label(p.Name, _header);
                if (p.SteamId != 0) GUILayout.Label("Steam", _chip, GUILayout.ExpandWidth(false));
                GUILayout.Label("Stats \u203a", hover ? _statsLinkHover : _statsLink);
                GUILayout.FlexibleSpace();
                if (_confirmResetId == p.Id)
                {
                    GUILayout.Label($"Reset {p.Name}? Their stats and {Count(Store.TimesOf(p.Id), "time")} go away on every PC.", _small, GUILayout.ExpandWidth(false));
                    if (GUILayout.Button("Reset for good", _btnReset, GUILayout.Width(170))) { Store.ResetProfile(p); _confirmResetId = null; }
                    if (GUILayout.Button("No", _button, GUILayout.Width(60))) _confirmResetId = null;
                }
                else if (_confirmDeleteId == p.Id)
                {
                    GUILayout.Label($"Delete {p.Name}? The profile, stats and {Count(Store.TimesOf(p.Id), "time")} go on every PC.", _small, GUILayout.ExpandWidth(false));
                    if (GUILayout.Button("Delete for good", _btnDelete, GUILayout.Width(180)))
                    {
                        Store.DeleteProfileForGood(p);
                        _confirmDeleteId = null;
                        Game.ApplyNames();
                        Redraw();
                    }
                    if (GUILayout.Button("No", _button, GUILayout.Width(60))) _confirmDeleteId = null;
                }
                else
                {
                    if (GUILayout.Button("Rename", _button, GUILayout.Width(110)))
                    {
                        _renamingId = p.Id;
                        _renameText = p.Name;
                        _focusRename = true;
                    }
                    if (GUILayout.Button("Reset", _btnReset, GUILayout.Width(90))) { _confirmResetId = p.Id; _confirmDeleteId = null; }
                    if (GUILayout.Button("Delete", _btnDelete, GUILayout.Width(100))) { _confirmDeleteId = p.Id; _confirmResetId = null; }
                }
            }
            GUILayout.EndHorizontal();

            // Chips: races, and when (and on which PC) it was added.
            GUILayout.BeginHorizontal();
            GUILayout.Label(Count(p.Stats?.Races ?? 0, "race"), _chip, GUILayout.ExpandWidth(false));
            string added = AddedText(p);
            if (added != null) GUILayout.Label(added, _chip, GUILayout.ExpandWidth(false));
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();

            // The whole row opens the player's stats (the buttons in it take their own clicks first).
            var rect = GUILayoutUtility.GetLastRect();
            var e = Event.current;
            if (e.type == EventType.Repaint) _profileRowRects[p.Id] = rect;
            if (!busy && e.type == EventType.MouseDown && e.button == 0 && rect.Contains(e.mousePosition))
            {
                _statsProfileId = p.Id;
                _statsTonight = false;
                _tab = Tab.Stats;
                _scroll = Vector2.zero;
                ForgetRowState();
                e.Use();
                Redraw();
            }
            GUILayout.Space(4);
        }

        private static string DateText(DateTime utc) =>
            utc.ToLocalTime().ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>"Added on living-room · 2 Nov 2026"; just the date when everything is from this PC; null if unknown.</summary>
        private static string AddedText(Profile p)
        {
            if (p.Created == default) return null;
            string when = DateText(p.Created);
            string pc = Store.MachineNameOf(p.CreatedOn);
            if (pc != null) return $"Added on {pc}  \u00b7  {when}";
            bool severalPcs = Sync.Configured || Store.Profiles.MachineNames.Count > 0 ||
                              Store.Profiles.Profiles.Any(x => x.CreatedOn != null && x.CreatedOn != Store.MachineId);
            if (!severalPcs || p.CreatedOn == null) return $"Added {when}";
            return $"Added on {(p.CreatedOn == Store.MachineId ? "this PC" : "another PC")}  \u00b7  {when}";
        }

        private void DrawRename(Profile p)
        {
            bool confirm = EnterPressedIn(RenameControl);
            bool cancel = KeyPressedIn(RenameControl, KeyCode.Escape);

            GUI.SetNextControlName(RenameControl);
            _renameText = GUILayout.TextField(_renameText ?? "", 32, _field, GUILayout.MinWidth(260));
            if (_focusRename)
            {
                GUI.FocusControl(RenameControl);
                _focusRename = false;
            }
            GUI.enabled = !string.IsNullOrWhiteSpace(_renameText);
            if (GUILayout.Button("Save", _button, GUILayout.Width(90))) confirm = true;
            GUI.enabled = true;
            if (GUILayout.Button("Cancel", _button, GUILayout.Width(100))) cancel = true;

            if (confirm && !string.IsNullOrWhiteSpace(_renameText))
            {
                Store.RenameProfile(p, _renameText.Trim());
                Game.ApplyNames();
                _renamingId = null;
            }
            else if (cancel) _renamingId = null;
        }

        private void AddProfile(string name, ulong steamId)
        {
            Store.AddProfile(name, steamId);
        }

        // ---------------- Sync page ----------------

        private const string SyncUrlControl = "cp_sync_url";
        private const string SyncKeyControl = "cp_sync_key";
        private string _syncUrlText, _syncKeyText;
        private bool _confirmForget;

        private bool _secretSelectAll;

        /// <summary>
        /// A text box that only ever draws '*', for the sync key. Unity's PasswordField showed the key in plain text,
        /// so this handles the keys itself: type, paste (Ctrl+V), Backspace, Ctrl+A then Backspace / typing / paste
        /// to replace it all, Enter or Esc to leave the box.
        /// </summary>
        private string SecretField(string controlName, string value, int maxLength)
        {
            GUI.SetNextControlName(controlName);
            Rect rect = GUILayoutUtility.GetRect(new GUIContent("*"), _field, GUILayout.ExpandWidth(true));
            int id = GUIUtility.GetControlID(FocusType.Keyboard, rect);
            bool focused = GUIUtility.keyboardControl == id;
            Event e = Event.current;

            switch (e.GetTypeForControl(id))
            {
                case EventType.MouseDown:
                    if (rect.Contains(e.mousePosition))
                    {
                        GUIUtility.keyboardControl = id;
                        _secretSelectAll = false;
                        e.Use();
                    }
                    else if (focused) GUIUtility.keyboardControl = 0;
                    break;

                case EventType.KeyDown:
                    if (!focused) break;
                    bool ctrl = e.control || e.command;
                    if (ctrl && e.keyCode == KeyCode.A) _secretSelectAll = true;
                    else if (ctrl && e.keyCode == KeyCode.V)
                    {
                        string pasted = new string((GUIUtility.systemCopyBuffer ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
                        value = (_secretSelectAll ? "" : value) + pasted;
                        _secretSelectAll = false;
                    }
                    else if (e.keyCode == KeyCode.Backspace || e.keyCode == KeyCode.Delete)
                    {
                        if (_secretSelectAll || ctrl) value = "";
                        else if (value.Length > 0) value = value.Substring(0, value.Length - 1);
                        _secretSelectAll = false;
                    }
                    else if (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter || e.keyCode == KeyCode.Escape)
                    {
                        GUIUtility.keyboardControl = 0;
                        _secretSelectAll = false;
                    }
                    else if (!ctrl && e.character != '\0' && !char.IsControl(e.character))
                    {
                        value = (_secretSelectAll ? "" : value) + e.character;
                        _secretSelectAll = false;
                    }
                    else if (e.keyCode == KeyCode.None || ctrl) { /* other shortcuts: swallow */ }
                    else break; // Tab, arrows: leave to IMGUI
                    if (value.Length > maxLength) value = value.Substring(0, maxLength);
                    GUI.changed = true;
                    e.Use();
                    break;

                case EventType.Repaint:
                    var shown = new GUIContent(new string('*', value.Length));
                    if (focused && _secretSelectAll && value.Length > 0)
                        _field.DrawWithTextSelection(rect, shown, id, 0, value.Length);
                    else
                    {
                        _field.Draw(rect, shown, id, focused);
                        if (focused) _field.DrawCursor(rect, shown, id, value.Length);
                    }
                    break;
            }
            return value;
        }

        private void OpenSyncTab()
        {
            _tab = Tab.Sync;
            _scroll = Vector2.zero;
            _syncUrlText = Plugin.SyncUrl.Value;
            _syncKeyText = Plugin.SyncKey.Value;
            _confirmForget = false;
        }

        private void DrawSyncTab()
        {
            GUILayout.Label("Share profiles, stats and leaderboards between PCs through your own Couch Party server. " +
                            "Every PC keeps its own copy and works offline; syncing merges the copies, so nothing is lost. " +
                            "Player 1-4 picks and outfits stay on each PC.", _small);
            GUILayout.Space(8);

            GUILayout.Label("Server address", _label);
            GUI.SetNextControlName(SyncUrlControl);
            _syncUrlText = GUILayout.TextField(_syncUrlText ?? "", 200, _field);
            GUILayout.Label("e.g. https://your-domain.example/couchparty", _small);
            GUILayout.Label("Key for this PC", _label);
            _syncKeyText = SecretField(SyncKeyControl, _syncKeyText ?? "", 200);
            GUILayout.Space(6);

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Save & sync", _button, GUILayout.Width(180)))
            {
                Plugin.SyncUrl.Value = (_syncUrlText ?? "").Trim();
                Plugin.SyncKey.Value = (_syncKeyText ?? "").Trim();
                Plugin.SyncEnabled.Value = true;
                Sync.SyncNow(this);
            }
            GUI.enabled = Sync.Configured && !Sync.Busy;
            if (GUILayout.Button("Sync now", _button, GUILayout.Width(150))) Sync.SyncNow(this);
            GUI.enabled = true;
            GUILayout.FlexibleSpace();
            GUILayout.Label("Sync", _label);
            if (GUILayout.Button("On", Plugin.SyncEnabled.Value ? _tabOn : _tabOff, GUILayout.Width(80)) && !Plugin.SyncEnabled.Value) { Plugin.SyncEnabled.Value = true; Redraw(); }
            if (GUILayout.Button("Off", !Plugin.SyncEnabled.Value ? _tabOn : _tabOff, GUILayout.Width(80)) && Plugin.SyncEnabled.Value) { Plugin.SyncEnabled.Value = false; Redraw(); }
            GUILayout.EndHorizontal();
            GUILayout.Space(8);

            // What's typed in the boxes is stored only by Save & sync, and the key shows as stars, so there
            // is no seeing whether the box still holds the saved one: say so while either box differs.
            bool urlChanged = (_syncUrlText ?? "").Trim() != (Plugin.SyncUrl.Value ?? "");
            bool keyChanged = (_syncKeyText ?? "").Trim() != (Plugin.SyncKey.Value ?? "");
            if (urlChanged || keyChanged)
            {
                bool both = urlChanged && keyChanged;
                GUILayout.Label("Not saved yet: " + (both ? "the server address and the key" : keyChanged ? "the key" : "the server address") +
                                $". Save & sync stores {(both ? "them" : "it")}; leaving this page drops the change.", _gold);
            }

            // Status
            if (Sync.Busy) GUILayout.Label("Syncing...", _gold);
            else if (Sync.LastError != null) GUILayout.Label("Last sync failed: " + Sync.LastError, _gold);
            else if (Sync.LastSync.HasValue) GUILayout.Label($"{Sync.LastResult} at {Game.Clock(Sync.LastSync.Value)}", _green);
            else if (!Sync.Configured) GUILayout.Label("Not set up on this PC.", _dim);
            else GUILayout.Label("Not synced yet this session.", _dim);
            GUILayout.Label("Syncs when the game starts and a few seconds after each race or profile change.", _small);

            GUILayout.Space(14);
            GUILayout.Label("Playing on someone else's PC? When you leave, forget the server and key here. " +
                            "The data already synced stays on this PC, but it won't sync any more.", _small);
            if (_confirmForget)
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Yes, forget server and key", _button, GUILayout.Width(330)))
                {
                    Plugin.SyncUrl.Value = "";
                    Plugin.SyncKey.Value = "";
                    _syncUrlText = _syncKeyText = "";
                    _confirmForget = false;
                }
                if (GUILayout.Button("No", _button, GUILayout.Width(60))) _confirmForget = false;
                GUILayout.EndHorizontal();
            }
            else if (GUILayout.Button("Forget on this PC", _button, GUILayout.Width(240))) _confirmForget = true;
        }

        // ---------------- Backups page ----------------

        // ---------------- Unlock cosmetics ----------------

        /// <summary>F8 > Unlock cosmetics (the user, 2026-12-08): the adventure's gift sets, each with how many of its gifts
        /// this Steam account has and a button that collects the rest, and one for all sets; a warning that a complete
        /// set also gives its Steam achievement. Every button ends in ":D" (the user's wish). No popup or sound per gift
        /// (Gifts): the line beside the last button says what was got.</summary>
        private void DrawCosmeticsTab()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("Unlock cosmetics", _groupHeader);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Back", _button, GUILayout.Width(100))) { _tab = Tab.Players; ForgetRowState(); Redraw(); }
            GUILayout.EndHorizontal();
            GUILayout.Label("Collects the adventure's gifts without driving to them, so every soapbox, hat, colour and wheel can be picked " +
                            "for the profiles' outfits. They are unlocked for the Steam account that is running the game on this PC.", _small);
            GUILayout.Space(8);
            GUILayout.Label("Careful: when a set is complete, the game also gives its Steam achievement to the Steam account that is " +
                            "running the game. An achievement can't be taken back.", _warn);
            GUILayout.Space(10);

            var sets = Gifts.Ready() ? Gifts.Sets() : new List<Gifts.Set>();
            if (sets.Count == 0)
            {
                GUILayout.Label("The game hasn't loaded its gifts yet. Try again in a moment, or from the main menu.", _dim);
                return;
            }
            bool click = false;
            int? which = null;
            foreach (var set in sets)
            {
                GUILayout.BeginVertical(_row);
                GUILayout.BeginHorizontal();
                GUILayout.Label(set.Name, _header, GUILayout.Width(300));
                ProgressBar($"{set.Have} / {set.Total}", set.Total > 0 ? (float)set.Have / set.Total : 0f, 520f);
                if (!set.Achievement) { GUILayout.Space(14); GUILayout.Label("no achievement", _dim); }
                GUILayout.FlexibleSpace();
                if (set.Complete) GUILayout.Label("All collected", _greenCenter, GUILayout.Width(230));
                else if (GUILayout.Button("Collect :D", _tabOn, GUILayout.Width(222))) { click = true; which = set.Type; }
                GUILayout.EndHorizontal();
                GUILayout.EndVertical();
                GUILayout.Space(4);
            }
            GUILayout.Space(8);
            GUILayout.BeginHorizontal();
            if (sets.Any(st => !st.Complete) && GUILayout.Button("Collect them all :D", _collectAll, GUILayout.Width(340))) { click = true; which = null; }
            string result = Gifts.LastResult;
            if (!string.IsNullOrEmpty(result))
            {
                GUILayout.Space(10);
                GUILayout.Label(result, result.StartsWith("Collected") ? _green : _gold);
            }
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            if (click)
            {
                Gifts.Collect(which);      // catches its own errors: Redraw must not run inside a try
                Redraw();
            }
        }

        private void DrawBackupsTab()
        {
            GUILayout.Label("Backups of your profiles, stats and leaderboards. One is made when you start the game, but only if " +
                            $"something changed since the last one. The newest {Plugin.MaxBackups.Value} are kept, however old they are; " +
                            "backups made before a mod update are kept forever.", _small);
            GUILayout.Space(6);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Backup now", _button, GUILayout.Width(180)))
            {
                try { Backups.BackupNow(); FlashProfiles("Backup created."); }
                catch (Exception e) { FlashProfiles("Backup failed: " + e.Message); }
                _backupList = null;
                Redraw();
            }
            if (GUILayout.Button("Open backup folder", _button, GUILayout.Width(240))) Backups.OpenFolder();
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Back", _button, GUILayout.Width(100))) { _tab = Tab.Players; ForgetRowState(); Redraw(); }
            GUILayout.EndHorizontal();
            if (!string.IsNullOrEmpty(Plugin.ExtraBackupFolder.Value))
                GUILayout.Label($"Also copied to: {Plugin.ExtraBackupFolder.Value}", _small);
            DrawFlash();
            DrawStartFresh();
            GUILayout.Space(8);

            if (_backupList == null)
            {
                try { _backupList = Backups.List(); }
                catch (Exception e) { _backupList = new List<Backups.Entry>(); FlashProfiles("Could not list backups: " + e.Message); }
            }
            if (_backupList.Count == 0) GUILayout.Label("No backups yet.", _dim);

            foreach (var b in _backupList)
            {
                GUILayout.BeginVertical(_row);
                GUILayout.BeginHorizontal();
                GUILayout.Label(Game.DateClock(b.Created), _header, GUILayout.Width(260));
                GUILayout.Label(b.Reason + (b.Keep ? "  (kept forever)" : ""), b.Keep ? _gold : _label);
                GUILayout.FlexibleSpace();
                if (_confirmRestore == b.Folder)
                {
                    if (GUILayout.Button("Really restore?", _button, GUILayout.Width(190)))
                    {
                        try { Backups.Restore(b); FlashProfiles($"Restored the backup from {Game.DateClock(b.Created)}. (Your previous data was backed up first.)"); }
                        catch (Exception e) { FlashProfiles("Restore failed: " + e.Message); }
                        _confirmRestore = null;
                        _backupList = null;
                        Redraw();
                    }
                    if (GUILayout.Button("No", _button, GUILayout.Width(60))) _confirmRestore = null;
                }
                else if (GUILayout.Button("Restore", _button, GUILayout.Width(120))) _confirmRestore = b.Folder;
                GUILayout.EndHorizontal();
                GUILayout.Label($"{b.Maps} maps  |  {b.Runs} runs  |  {b.Profiles} profiles  |  mod {b.ModVersion ?? "?"}", _small);
                GUILayout.EndVertical();
                GUILayout.Space(3);
            }
        }

        // ---------------- Start fresh ----------------

        private const string WipeControl = "cp_wipe";
        private bool _wipeOpen;
        private bool _wipeProfiles;
        private string _wipeText = "";

        private void DrawStartFresh()
        {
            GUILayout.Space(6);
            if (!_wipeOpen)
            {
                if (GUILayout.Button("Start fresh...", _button, GUILayout.Width(200))) { _wipeOpen = true; _wipeText = ""; _wipeProfiles = false; Redraw(); }
                return;
            }

            GUILayout.BeginVertical(_row);
            GUILayout.Label("Start fresh", _groupHeader);
            GUILayout.Label("Wipes the data on this PC and, through sync, on every synced PC (including ones that are offline " +
                            "right now: their old data is dropped the next time they sync). A backup that is kept forever is made first.", _small);
            GUILayout.Space(6);
            // The choice as two buttons, the picked one orange (a Toggle in the label style looks like plain text).
            GUILayout.BeginHorizontal();
            GUILayout.Label("What to wipe:", _label, GUILayout.Width(260));
            if (GUILayout.Button("Stats and leaderboards, keep profiles", !_wipeProfiles ? _tabOn : _tabOff, GUILayout.Width(440))) { _wipeProfiles = false; Redraw(); }
            if (GUILayout.Button("Everything, including profiles", _wipeProfiles ? _tabOn : _tabOff, GUILayout.Width(400))) { _wipeProfiles = true; Redraw(); }
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            GUILayout.Space(6);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Type WIPE to confirm:", _label, GUILayout.Width(260));
            GUI.SetNextControlName(WipeControl);
            _wipeText = GUILayout.TextField(_wipeText ?? "", 10, _field, GUILayout.Width(160));
            GUI.enabled = _wipeText == "WIPE";
            if (GUILayout.Button(_wipeProfiles ? "Wipe everything" : "Wipe stats & leaderboards", _button))
            {
                try
                {
                    Store.StartFresh(_wipeProfiles);
                    Sync.SyncNow(this);
                    FlashProfiles(_wipeProfiles ? "Everything wiped. A backup was kept." : "Stats and leaderboards wiped. A backup was kept.");
                }
                catch (Exception e) { FlashProfiles("Start fresh failed: " + e.Message); }
                _wipeOpen = false;
                _backupList = null;
                GUI.enabled = true;
                Redraw();
            }
            GUI.enabled = true;
            if (GUILayout.Button("Cancel", _button, GUILayout.Width(110))) { _wipeOpen = false; Redraw(); }
            GUILayout.EndHorizontal();
            GUILayout.Label("The server keeps its own history of old versions in data/history/; delete those files there if you want them gone too.", _small);
            GUILayout.EndVertical();
        }

        private void FlashProfiles(string message)
        {
            _flash = message;
            _flashUntil = Time.unscaledTime + 6f;
        }

        private void DrawFlash()
        {
            if (_flash != null && Time.unscaledTime < _flashUntil) GUILayout.Label(_flash, _gold);
        }


        private class FriendEntry
        {
            public string Name;      // the name they chose themselves
            public string Nickname;  // the nickname you gave them, if different
            public ulong Id;
            public bool IsYou;

            public bool Matches(string search) =>
                string.IsNullOrEmpty(search) ||
                Name.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0 ||
                (Nickname != null && Nickname.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private void OpenFriendPicker()
        {
            _friendPicker = true;
            _friendSearch = "";
            _friends = null;
            _friendsError = null;
            try
            {
                if (!SteamClient.IsValid) { _friendsError = "Steam isn't available right now."; return; }
                _friends = new List<FriendEntry>
                {
                    new FriendEntry { Name = SteamClient.Name, Id = SteamClient.SteamId.Value, IsYou = true }
                };
                foreach (var f in SteamFriends.GetFriends())
                {
                    string shown = f.Name;
                    string own = SteamNames.OwnName(f);
                    if (string.IsNullOrEmpty(own)) continue;
                    _friends.Add(new FriendEntry
                    {
                        Name = own,
                        Nickname = !string.IsNullOrEmpty(shown) && shown != own ? shown : null,
                        Id = f.Id.Value,
                    });
                }
                _friends = _friends.Take(1)
                    .Concat(_friends.Skip(1).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                    .ToList();
            }
            catch (Exception e)
            {
                _friendsError = "Couldn't read your Steam friends list.";
                Plugin.Log.LogError($"Reading Steam friends failed: {e}");
            }
        }

        private void DrawFriendPicker()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("Steam friends", _header);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Back", _button, GUILayout.Width(100))) { _friendPicker = false; Redraw(); }
            GUILayout.EndHorizontal();

            if (_friendsError != null) { GUILayout.Label(_friendsError, _dim); return; }
            if (_friends == null) return;

            GUILayout.BeginHorizontal();
            GUILayout.Label("Search:", _label, GUILayout.Width(100));
            GUI.SetNextControlName(SearchControl);
            _friendSearch = GUILayout.TextField(_friendSearch ?? "", 32, _field);
            GUILayout.EndHorizontal();
            GUILayout.Label("Profiles get the name your friend chose. Your nickname for them is shown in brackets.", _small);
            GUILayout.Space(6);

            var existing = new HashSet<ulong>(Store.Profiles.Profiles.Where(p => p.SteamId != 0).Select(p => p.SteamId));
            int shownCount = 0;
            foreach (var f in _friends)
            {
                if (!f.Matches(_friendSearch)) continue;
                shownCount++;
                bool added = existing.Contains(f.Id);
                string label = f.Name;
                if (f.IsYou) label += "   (you)";
                else if (f.Nickname != null) label += $"   ({f.Nickname})";
                if (added) label += "   - added";
                GUI.enabled = !added;
                if (GUILayout.Button(label, _button))
                {
                    AddProfile(f.Name, f.Id);
                    existing.Add(f.Id);
                }
                GUI.enabled = true;
            }
            if (shownCount == 0) GUILayout.Label("No matches.", _dim);
        }

        // ---------------- Stats tab ----------------

        private static int RecordsHeld(Profile p) =>
            Store.Leaderboard.Levels.Values.Count(l => l.Ranked().FirstOrDefault()?.ProfileId == p.Id);

        /// <summary>"1 flip", "3 flips".</summary>
        private static string Count(double v, string thing, string things = null) => $"{v:0} {(Math.Round(v) == 1 ? thing : things ?? thing + "s")}";

        private static string Km(double meters) => meters >= 1000 ? $"{meters / 1000:0.0} km" : $"{meters:0} m";

        private static string AirTime(double seconds) =>
            seconds >= 60 ? $"{(int)(seconds / 60)} min {seconds % 60:0} s" : $"{seconds:0.0} s";

        /// <summary>Maps that have a record at all (someone has a valid time there).</summary>
        private static int MapsWithRecords() => Store.Leaderboard.Levels.Values.Count(l => l.Best.Count > 0);

        private List<Profile> ProfilesWithStats() =>
            Store.Profiles.Profiles.Where(p => p.Stats != null && p.Stats.Races > 0)
                .OrderByDescending(p => RecordsHeld(p)).ThenByDescending(p => p.Stats.Races).ToList();

        private void DrawStatsTab()
        {
            // Every profile, also ones that haven't raced yet (they show zeros): the ones with races first.
            var profiles = ProfilesWithStats();
            profiles.AddRange(Store.Profiles.Profiles.Where(p => !profiles.Contains(p)).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase));
            if (profiles.Count == 0)
            {
                GUILayout.Label("No profiles yet. Add some in the Profiles tab; their stats build up as they race in local multiplayer.", _dim);
                return;
            }

            var selected = profiles.FirstOrDefault(p => p.Id == _statsProfileId) ?? profiles[0];

            // All time, or tonight (same evening as the Tonight tab: this PC only, new after hours without racing).
            bool tonight = _statsTonight;
            var st = tonight ? Session.StatsOrNull(selected.Id) ?? new PlayerStats() : selected.Stats;
            GUILayout.BeginVertical(_row);
            GUILayout.BeginHorizontal();
            // The player's name is the picker: click it for a list of everyone.
            if (GUILayout.Button(selected.Name + "  \u25BC", _picker)) { _pickerOpen = !_pickerOpen; Redraw(); }
            if (Event.current.type == EventType.Repaint) _pickerRect = GUILayoutUtility.GetLastRect();
            GUILayout.FlexibleSpace();
            GUILayout.Label(tonight ? $"{st.Races} races tonight" : $"{st.Races} races", _gold);
            GUILayout.Space(16);
            if (GUILayout.Button("All time", !tonight ? _tabOn : _tabOff, GUILayout.Width(130))) { _statsTonight = false; Redraw(); }
            if (GUILayout.Button("Tonight", tonight ? _tabOn : _tabOff, GUILayout.Width(130))) { _statsTonight = true; Redraw(); }
            GUILayout.EndHorizontal();
            // The headline: all time, how many maps this player has the #1 time on;
            // tonight, on how many of tonight's maps they have the fastest time of the evening.
            int held, maps;
            string headline;
            if (tonight)
            {
                held = Session.FastestOn(selected.Id);
                maps = Session.MapsTonight;
                headline = maps > 0 ? $"Fastest on {held} of {maps} map{(maps == 1 ? "" : "s")} tonight" : "No maps raced yet tonight";
            }
            else
            {
                held = RecordsHeld(selected);
                maps = MapsWithRecords();
                headline = maps > 0 ? $"Holds {held} of {maps} map records" : "No map records yet";
            }
            ProgressBar(headline, maps > 0 ? (float)held / maps : 0f);
            GUILayout.Space(8);

            // Groups of (label, value) rows, laid out in 3 columns on a wide window (fits 16:9 without scrolling), else 2.
            var racing = new (string, object)[] { ("Races", st.Races), ("Wins", st.Wins), ("DNFs", st.Dnfs) };
            // Every kind of finish in one place: valid finishes with their special cases indented, then shortcuts.
            var finishes = new (string, object)[] { ("Finishes", st.Finishes), ("   3-wheel", st.ThreeWheelFinishes), ("   2-wheel", st.TwoWheelFinishes), ("   1-wheel", st.OneWheelFinishes), ("   no-wheel", st.ZeroWheelFinishes), ("   on foot", st.OnFootFinishes), ("   reverse", st.ReverseFinishes), ("Shortcut finishes", st.ShortcutFinishes) };
            var records = new (string, object)[] { (tonight ? "Fastest on (maps)" : "Map records held", held), ("Records broken", st.RecordsBroken), ("Personal bests", st.PersonalBests), ("Time on the clock", Game.FormatDuration(st.FinishTimeSeconds)) };
            var carnage = new (string, object)[] { ("Crashes", st.Crashes), ("   hard crashes", st.HardCrashes), ("   ejects", st.Ejects), ("   timeouts", st.Timeouts), ("Wheels lost", st.WheelsLost) };
            var driving = new (string, object)[] { ("Distance driven", Km(st.DistanceMeters)), ("Distance per race", Km(st.Races > 0 ? st.DistanceMeters / st.Races : 0)), ("Top speed", $"{st.TopSpeedKmh:0} km/h"), ("Air time", AirTime(st.AirSeconds)), ("Longest jump", $"{st.LongestJumpSeconds:0.0} s") };
            var bumper = new (string, object)[] { ("Car-to-car hits", st.CarToCarHits), ("Rammed others", st.RammedOthers), ("Got rammed", st.GotRammed), ("Knockouts", st.Knockouts), ("Wheels knocked off", st.WheelsKnockedOff) };
            var cats = new (string, object)[] { ("Cats petted", st.CatsPetted), ("Crashes caused by cats", st.CatCrashes) };
            var stunts = new (string, object)[] { ("Big jumps (2 s+)", st.BigJumps), ("Front flips", st.FrontFlips), ("Backflips", st.Backflips), ("Most flips in one jump", st.MostFlipsInJump > 0 ? (object)st.MostFlipsInJump : NoValue), ("Barrel rolls", st.BarrelRolls), ("Most rolls in one jump", st.MostRollsInJump > 0 ? (object)st.MostRollsInJump : NoValue), ("180s", st.Spins180), ("360s", st.Spins360), ("720s", st.Spins720), ("1080s", st.Spins1080), ("Biggest spin", st.BiggestSpin > 0 ? $"{st.BiggestSpin}°" : NoValue) };

            var columns = Columns >= 4
                ? new[]
                {
                    new[] { ("Racing", racing), ("Finishes", finishes) },
                    new[] { ("Records", records), ("Carnage", carnage), ("Cats", cats) },
                    new[] { ("Driving", driving), ("Bumper cars", bumper) },
                    new[] { ("Stunts", stunts) },
                }
                : Columns == 3
                ? new[]
                {
                    new[] { ("Racing", racing), ("Finishes", finishes), ("Records", records) },
                    new[] { ("Carnage", carnage), ("Bumper cars", bumper), ("Cats", cats) },
                    new[] { ("Driving", driving), ("Stunts", stunts) },
                }
                : new[]
                {
                    new[] { ("Racing", racing), ("Finishes", finishes), ("Records", records), ("Carnage", carnage) },
                    new[] { ("Bumper cars", bumper), ("Cats", cats), ("Driving", driving), ("Stunts", stunts) },
                };
            // Room for the window's padding, the box around the stats and a scrollbar, so nothing spills sideways.
            float col = (_windowRect.width - 120 - (columns.Length - 1) * 20) / columns.Length;
            GUILayout.BeginHorizontal();
            for (int c = 0; c < columns.Length; c++)
            {
                if (c > 0) GUILayout.Space(20);
                GUILayout.BeginVertical(GUILayout.Width(col));
                for (int g = 0; g < columns[c].Length; g++)
                {
                    if (g > 0) GUILayout.Space(12); // a clear gap before each group header
                    StatGroup(columns[c][g].Item1);
                    foreach (var (label, value) in columns[c][g].Item2) StatRow(label, value);
                }
                GUILayout.EndVertical();
            }
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();
            // No reset button here: one player is reset on the Profiles tab, everyone with Start fresh (Backups).

            if (_pickerOpen) DrawPlayerPicker(profiles, selected, tonight);
        }

        /// <summary>
        /// The list under the player's name, drawn on top of the stats (which are only text, so clicks on the list
        /// can't reach anything underneath). Picking a name switches player; clicking anywhere else closes it.
        /// </summary>
        private void DrawPlayerPicker(List<Profile> profiles, Profile selected, bool tonight)
        {
            const float itemH = 44f, pad = 6f, width = 360f;
            var list = new Rect(_pickerRect.x, _pickerRect.yMax + 6f, width, profiles.Count * (itemH + 4f) + 2 * pad - 4f);
            var e = Event.current;
            if (e.type == EventType.MouseDown && !list.Contains(e.mousePosition) && !_pickerRect.Contains(e.mousePosition))
            {
                _pickerOpen = false;
                return;
            }
            DrawOutline(list, 3f);
            GUI.DrawTexture(list, _panelTex);
            for (int i = 0; i < profiles.Count; i++)
            {
                var p = profiles[i];
                var r = new Rect(list.x + pad, list.y + pad + i * (itemH + 4f), list.width - 2 * pad, itemH);
                if (GUI.Button(r, p.Name, p == selected ? _pickItemOn : _pickItem))
                {
                    _statsProfileId = p.Id;
                    _pickerOpen = false;
                    Redraw();
                }
                int races = tonight ? (Session.StatsOrNull(p.Id)?.Races ?? 0) : p.Stats.Races;
                string text = races > 0 ? $"{races} race{(races == 1 ? "" : "s")}{(tonight ? " tonight" : "")}" : tonight ? "no races tonight" : "no races yet";
                GUI.Label(new Rect(r.x, r.y, r.width - 16f, r.height), text, _pickRaces);
            }
        }

        private void StatGroup(string title)
        {
            GUILayout.Label(title, _groupHeader);
            var r = GUILayoutUtility.GetRect(1, 3, GUILayout.ExpandWidth(true));
            GUI.DrawTexture(r, _texAccent);
            GUILayout.Space(4);
        }

        private void StatRow(string label, object value)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, _label);
            GUILayout.FlexibleSpace();
            GUILayout.Label(value.ToString(), _statValue);
            GUILayout.EndHorizontal();
        }

        private void ProgressBar(string label, float fraction, float width = 0f)
        {
            var r = width > 0f ? GUILayoutUtility.GetRect(width, 34, GUILayout.Width(width)) : GUILayoutUtility.GetRect(1, 34, GUILayout.ExpandWidth(true));
            GUI.DrawTexture(r, _texBarBack);
            GUI.DrawTexture(new Rect(r.x, r.y, r.width * Mathf.Clamp01(fraction), r.height), _texAccent);
            ShadowLabel(new Rect(r.x + 12, r.y, r.width - 24, r.height), label, _barLabel);
        }

        // ---------------- Hall of Fame tab ----------------

        private void DrawFameTab()
        {
            var profiles = ProfilesWithStats();
            if (profiles.Count == 0)
            {
                GUILayout.Label("No stats yet. Race a few rounds first!", _dim);
                return;
            }

            // Record hoarder has no stat of its own: it is who holds the records right now.
            var categories = Trophies.Select(t => (t.title, t.about,
                value: t.value != null ? (Func<Profile, double>)(p => t.value(p.Stats)) : (p => RecordsHeld(p)), t.format)).ToList();

            int perRow = Columns;
            float col = (_windowRect.width - 95 - (perRow - 1) * 10) / perRow; // leaves room for the scrollbar
            for (int i = 0; i < categories.Count; i += perRow)
            {
                GUILayout.BeginHorizontal();
                for (int j = i; j < Mathf.Min(i + perRow, categories.Count); j++)
                {
                    var c = categories[j];
                    // Every card the same size: a two-line description and three place rows, filled or not.
                    GUILayout.BeginVertical(_row, GUILayout.Width(col), GUILayout.MinHeight(FameCardHeight));
                    GUILayout.Label(c.title, _groupHeader);
                    GUILayout.Label(c.about, _small, GUILayout.Height(FameAboutHeight));
                    var top = profiles.Select(p => (p, v: c.value(p))).Where(x => x.v > 0)
                        .OrderByDescending(x => x.v).Take(3).ToList();
                    for (int k = 0; k < 3; k++)
                    {
                        GUILayout.BeginHorizontal(GUILayout.Height(FameRowHeight));
                        if (k < top.Count)
                        {
                            GUILayout.Label(Medal(k), _medals[k], GUILayout.Width(44));
                            GUILayout.Label(top[k].p.Name, _medals[k]);
                            GUILayout.FlexibleSpace();
                            GUILayout.Label(c.format(top[k].v), _label);
                        }
                        else if (k == 0) GUILayout.Label("nobody yet", _dim);
                        GUILayout.EndHorizontal();
                    }
                    GUILayout.EndVertical();
                    if (j < Mathf.Min(i + perRow, categories.Count) - 1) GUILayout.Space(10);
                }
                GUILayout.EndHorizontal();
                GUILayout.Space(8);
            }
        }

        private const float FameAboutHeight = 44f; // two lines of the small font
        private const float FameRowHeight = 31f;
        private const float FameCardHeight = 196f;

        private static string Medal(int place) => place == 0 ? "1st" : place == 1 ? "2nd" : "3rd";

        // ---------------- Tonight tab ----------------

        private bool _confirmNewEvening;

        /// <summary>Every trophy, once: the Hall of Fame shows the top three of all time (`about` explains it,
        /// `format` writes the number), Tonight's awards the evening's leader (`tonight` writes the line under
        /// the name, which has to make sense without `about`). The user, 2026-12-08: "Tonight's awards should
        /// show the same as Hall of Fame shows. would be fun to track all from the day". `value` null: Record
        /// hoarder, which is who holds the records now (Hall of Fame) or is fastest on most maps tonight.</summary>
        private static readonly (string title, string about, Func<PlayerStats, double> value, Func<double, string> format, Func<double, string> tonight)[] Trophies =
        {
            ("Record hoarder", "Holds the #1 time on the most maps right now", null, v => Count(v, "map"), v => "fastest on " + Count(v, "map")),
            ("Most wins", "Most races won", s => s.Wins, v => Count(v, "win"), v => Count(v, "win")),
            ("Record breaker", "Broke an existing map record most often", s => s.RecordsBroken, v => Count(v, "record"), v => Count(v, "record") + " broken"),
            ("PB machine", "Beat their own best time most often", s => s.PersonalBests, v => Count(v, "PB"), v => Count(v, "PB")),
            ("Speed demon", "Highest top speed ever", s => s.TopSpeedKmh, v => $"{v:0} km/h", v => $"{v:0} km/h"),
            ("Road tripper", "Longest total distance driven", s => s.DistanceMeters, v => Km(v), v => Km(v)),
            ("Frequent flyer", "Most total time in the air", s => s.AirSeconds, v => AirTime(v), v => AirTime(v) + " in the air"),
            ("Moon landing", "Longest single jump (landed)", s => s.LongestJumpSeconds, v => $"{v:0.0} s", v => $"{v:0.0} s jump"),
            ("Acrobat", "Most flips landed (front flips and backflips, without crashing)", s => s.FrontFlips + s.Backflips, v => Count(v, "flip"), v => Count(v, "flip")),
            ("Tumble dryer", "Most flips in one jump (landed)", s => s.MostFlipsInJump, v => Count(v, "flip"), v => Count(v, "flip") + " in one jump"),
            ("Corkscrew", "Most barrel rolls landed (without crashing)", s => s.BarrelRolls, v => Count(v, "roll"), v => Count(v, "barrel roll")),
            ("Rotisserie", "Most barrel rolls in one jump (landed)", s => s.MostRollsInJump, v => Count(v, "roll"), v => Count(v, "roll") + " in one jump"),
            ("Spin doctor", "Biggest flat spin landed, in exact degrees", s => s.BiggestSpin, v => $"{v:0}\u00b0", v => $"{v:0}\u00b0 spin"),
            ("Moonwalker", "Most finishes crossing the line backwards", s => s.ReverseFinishes, v => Count(v, "reverse finish", "reverse finishes"), v => Count(v, "reverse finish", "reverse finishes")),
            ("Crash king", "Most hard crashes (actually hit something)", s => s.HardCrashes, v => Count(v, "crash", "crashes"), v => Count(v, "hard crash", "hard crashes")),
            ("Ejector seat", "Ejected the most", s => s.Ejects, v => Count(v, "eject"), v => Count(v, "eject")),
            ("Snail", "Timed out the most (too slow for 10 seconds)", s => s.Timeouts, v => Count(v, "timeout"), v => Count(v, "timeout")),
            ("Wheel donor", "Lost the most wheels", s => s.WheelsLost, v => Count(v, "wheel"), v => Count(v, "wheel") + " lost"),
            ("Limping home", "Most finishes with wheels missing", s => s.DamagedFinishes, v => Count(v, "finish", "finishes"), v => Count(v, "finish", "finishes") + " missing wheels"),
            // One trophy per number of wheels left (the user, 2026-12-08: "give the rest of the lost wheel finishes a hall of fame trophy too").
            ("Tricycle", "Most finishes on three wheels", s => s.ThreeWheelFinishes, v => Count(v, "finish", "finishes"), v => Count(v, "finish", "finishes") + " on three wheels"),
            ("Bicycle", "Most finishes on two wheels", s => s.TwoWheelFinishes, v => Count(v, "finish", "finishes"), v => Count(v, "finish", "finishes") + " on two wheels"),
            ("Unicycle", "Most finishes on one wheel", s => s.OneWheelFinishes, v => Count(v, "finish", "finishes"), v => Count(v, "finish", "finishes") + " on one wheel"),
            ("No-wheel hero", "Most finishes with no wheels left", s => s.ZeroWheelFinishes, v => Count(v, "finish", "finishes"), v => Count(v, "finish", "finishes") + " with no wheels"),
            ("Stuntman", "Most finishes on foot, after ejecting from the car", s => s.OnFootFinishes, v => Count(v, "on foot finish", "on foot finishes"), v => Count(v, "on foot finish", "on foot finishes")),
            ("Shortcut hunter", "Crossed the finish but missed checkpoints most often", s => s.ShortcutFinishes, v => Count(v, "shortcut finish", "shortcut finishes"), v => Count(v, "shortcut finish", "shortcut finishes")),
            ("Bumper car champ", "Rammed other racers the most", s => s.RammedOthers, v => Count(v, "ram"), v => "rammed others " + Count(v, "time")),
            ("Demolition derby", "Most knockouts: rammed another racer who then crashed soon after", s => s.Knockouts, v => Count(v, "knockout"), v => Count(v, "knockout")),
            ("Wheel snatcher", "Knocked the most wheels off other racers", s => s.WheelsKnockedOff, v => Count(v, "wheel"), v => Count(v, "wheel") + " knocked off"),
            ("Punching bag", "Got rammed by other racers the most", s => s.GotRammed, v => Count(v, "time"), v => "got rammed " + Count(v, "time")),
            ("Cat lover", "Petted the most cats (with their car)", s => s.CatsPetted, v => Count(v, "cat"), v => "petted " + Count(v, "cat")),
            ("Cat's revenge", "Crashed the most after hitting a cat", s => s.CatCrashes, v => Count(v, "crash", "crashes"), v => Count(v, "crash", "crashes") + " after a cat"),
        };

        /// <summary>Tonight's awards: who leads each trophy this evening. A card shows once someone has scored.</summary>
        private void DrawTonightAwards()
        {
            GUILayout.Label("Tonight's awards", _groupHeader);
            var stats = Session.Current.Stats;
            var cards = new List<(string title, string who, string text)>();
            foreach (var a in Trophies)
            {
                Func<KeyValuePair<string, PlayerStats>, double> value = kv => a.value != null ? a.value(kv.Value) : Session.FastestOn(kv.Key);
                double best = stats.Select(value).DefaultIfEmpty(0).Max();
                if (best <= 0) continue;
                // Ties: everyone on the top value.
                var names = stats.Where(kv => value(kv) == best).Select(kv => Session.NameOf(kv.Key)).OrderBy(n => n);
                cards.Add((a.title, string.Join(" & ", names), a.tonight(best)));
            }
            if (cards.Count == 0)
            {
                GUILayout.Label("Nobody has earned one yet tonight.", _dim);
                return;
            }

            int perRow = Columns >= 4 ? 6 : 4; // six across the full window: room for "Bumper car champ" and a line of text
            float cardW = (_windowRect.width - 78 - (perRow - 1) * 8) / perRow, textW = cardW - 22;
            for (int i = 0; i < cards.Count; i += perRow)
            {
                if (i > 0) GUILayout.Space(8);
                GUILayout.BeginHorizontal();
                for (int j = i; j < Math.Min(i + perRow, cards.Count); j++)
                {
                    if (j > i) GUILayout.Space(8);
                    GUILayout.BeginVertical(_row, GUILayout.Width(cardW));
                    GUILayout.Label(cards[j].title, _gold);
                    GUILayout.Label(Fit(cards[j].who, _header, textW), _header);          // a tie of four names is long
                    GUILayout.Label(Fit(cards[j].text, _smallClip, textW), _smallClip);
                    GUILayout.EndVertical();
                }
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();
            }
        }

        private void DrawTonightTab()
        {
            var data = Session.Current;
            int maps = Session.MapsTonight;
            GUILayout.Label($"Started {Game.Clock(data.Started)}  |  {maps} map{(maps == 1 ? "" : "s")}  |  {Session.RunsTonight} runs. " +
                            $"A new evening starts after {Plugin.SessionResetHours.Value} hours without racing.", _small);
            GUILayout.Space(6);

            // Standings
            GUILayout.Label("Standings", _groupHeader);
            var standings = Session.Standings();
            if (standings.Count == 0) GUILayout.Label("Nobody with a profile has raced yet tonight.", _dim);
            else
            {
                TonightRow(true, "", "Fastest on", "PBs", "Records", "Crashes", "Hits", "Races");
                for (int i = 0; i < standings.Count; i++)
                {
                    var s = standings[i];
                    TonightRow(false, s.Name, s.BestTimes.ToString(), s.Stats.PersonalBests.ToString(), s.Stats.Records.ToString(),
                               s.Stats.Crashes.ToString(), s.Stats.Hits.ToString(), s.Stats.Races.ToString(), i == 0 && s.BestTimes > 0);
                }
            }
            GUILayout.Space(12);

            DrawTonightAwards();
            GUILayout.Space(12);

            // Every map tonight, newest first
            GUILayout.Label("Tonight's maps", _groupHeader);
            var list = Session.MapsNewestFirst();
            if (list.Count == 0) GUILayout.Label("No maps raced yet tonight.", _dim);
            foreach (var (key, map) in list)
            {
                GUILayout.BeginHorizontal(_row);
                GUILayout.Label(map.LevelName ?? "Unknown map", _label, GUILayout.Width(_windowRect.width * 0.38f));
                if (map.Best.Count > 0)
                {
                    var best = map.Best.OrderBy(kv => kv.Value).First();
                    GUILayout.Label(Session.NameOf(best.Key), _gold, GUILayout.Width(_windowRect.width * 0.22f));
                    GUILayout.Label(Game.FormatTime(best.Value), _gold, GUILayout.Width(140));
                }
                else GUILayout.Label("no valid times", _dim, GUILayout.Width(_windowRect.width * 0.22f + 140));
                GUILayout.FlexibleSpace();
                GUILayout.Label($"{map.Runs} run{(map.Runs == 1 ? "" : "s")}", _small, GUILayout.Width(90));
                GUILayout.EndHorizontal();
            }

            GUILayout.Space(12);
            if (_confirmNewEvening)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label("Start a new evening? Tonight's standings and maps are cleared (records and stats are kept).", _label);
                if (GUILayout.Button("Yes", _button, GUILayout.Width(90))) { Session.Reset(); _confirmNewEvening = false; }
                if (GUILayout.Button("No", _button, GUILayout.Width(60))) _confirmNewEvening = false;
                GUILayout.EndHorizontal();
            }
            else if (GUILayout.Button("Start a new evening", _button, GUILayout.Width(260))) _confirmNewEvening = true;
        }

        private void TonightRow(bool header, string name, string a, string b, string c, string d, string e, string f, bool leader = false)
        {
            var style = header ? _small : leader ? _gold : _label;
            GUILayout.BeginHorizontal(header ? GUIStyle.none : _row);
            GUILayout.Label(name, style, GUILayout.Width(_windowRect.width * 0.28f));
            foreach (var v in new[] { a, b, c, d, e, f })
                GUILayout.Label(v, header ? _small : (leader && v == a ? _gold : _label), GUILayout.Width(_windowRect.width * 0.105f));
            GUILayout.EndHorizontal();
        }

        // ---------------- Leaderboard tab ----------------

        private void DrawLeaderboardTab()
        {
            var levels = Store.Leaderboard.Levels.OrderByDescending(kv => kv.Value.LastPlayed).ToList();
            if (levels.Count == 0)
            {
                GUILayout.Label("No local multiplayer races recorded yet. Times are saved for players who have a profile " +
                                "and pass every checkpoint.", _dim);
                return;
            }

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Best per player", !_lbAllRuns ? _tabOn : _tabOff)) { _lbAllRuns = false; Redraw(); }
            if (GUILayout.Button("All runs", _lbAllRuns ? _tabOn : _tabOff)) { _lbAllRuns = true; Redraw(); }
            GUILayout.EndHorizontal();
            GUILayout.Space(6);

            foreach (var kv in levels)
            {
                var rec = kv.Value;
                var ranked = rec.Ranked();
                bool expanded = _expandedLevel == kv.Key;

                GUILayout.BeginVertical(_row);
                GUILayout.BeginHorizontal();
                if (GUILayout.Button(expanded ? "-" : "+", _button, GUILayout.Width(44)))
                {
                    _expandedLevel = expanded ? null : kv.Key;
                    Redraw();
                }
                GUILayout.Label(rec.LevelName ?? "Unknown map", _header);
                GUILayout.FlexibleSpace();
                if (ranked.Count > 0)
                    GUILayout.Label($"{Store.DisplayName(ranked[0])}  {Game.FormatTime(ranked[0].Time)}", _gold);
                GUILayout.EndHorizontal();

                if (expanded)
                {
                    GUILayout.Label($"by {rec.Author}  |  {rec.RacesPlayed} races  |  last played {rec.LastPlayed:d}", _small);
                    if (_lbAllRuns) DrawRunList(kv.Key, rec);
                    else DrawBestList(kv.Key, rec, ranked);

                    GUILayout.BeginHorizontal();
                    GUILayout.FlexibleSpace();
                    if (_confirmClearLevel == kv.Key)
                    {
                        if (GUILayout.Button("Really clear this map?", _button, GUILayout.Width(260)))
                        {
                            Store.Leaderboard.ClearLevel(kv.Key);
                            Store.SaveLeaderboard();
                            _confirmClearLevel = null;
                            Redraw();
                        }
                        if (GUILayout.Button("No", _button, GUILayout.Width(60))) _confirmClearLevel = null;
                    }
                    else if (GUILayout.Button("Clear map", _button, GUILayout.Width(150))) _confirmClearLevel = kv.Key;
                    GUILayout.EndHorizontal();
                }
                GUILayout.EndVertical();
                GUILayout.Space(4);
            }
        }

        private void DrawBestList(string levelKey, LevelRecords rec, List<BestTime> ranked)
        {
            for (int i = 0; i < ranked.Count; i++)
            {
                var b = ranked[i];
                string key = levelKey + "|p|" + b.ProfileId;
                if (LeaderboardRow(i, Store.DisplayName(b), b.Time, b.Date, key, "Remove all their times?"))
                {
                    rec.RemovePlayer(b.ProfileId);
                    Store.SaveLeaderboard();
                    Redraw();
                }
            }
        }

        private void DrawRunList(string levelKey, LevelRecords rec)
        {
            var runs = rec.TopRuns();
            for (int i = 0; i < runs.Count; i++)
            {
                var r = runs[i];
                string key = levelKey + "|r|" + r.ProfileId + "|" + r.Time.ToString("R") + "|" + r.Date.Ticks;
                if (LeaderboardRow(i, Store.DisplayName(r), r.Time, r.Date, key, "Remove?"))
                {
                    rec.RemoveRun(r);
                    Store.SaveLeaderboard();
                    Redraw();
                }
            }
        }

        /// <summary>Draws one leaderboard row; returns true when its removal was confirmed.</summary>
        private bool LeaderboardRow(int i, string name, float time, DateTime date, string key, string confirmText)
        {
            bool removed = false;
            var style = i == 0 ? _gold : _label;
            GUILayout.BeginHorizontal();
            GUILayout.Label($"{i + 1}.", style, GUILayout.Width(50));
            GUILayout.Label(name, style, GUILayout.MinWidth(200));
            GUILayout.FlexibleSpace();
            GUILayout.Label(Game.FormatTime(time), style, GUILayout.Width(130));
            GUILayout.Label($"{date:d}", _small, GUILayout.Width(110));
            if (_confirmRemove == key)
            {
                if (GUILayout.Button(confirmText, _button)) { removed = true; _confirmRemove = null; }
                if (GUILayout.Button("No", _button, GUILayout.Width(56))) _confirmRemove = null;
            }
            else if (GUILayout.Button("x", _button, GUILayout.Width(40))) _confirmRemove = key;
            GUILayout.EndHorizontal();
            return removed;
        }

        // ---------------- Overlays ----------------

        // The game's results panel is laid out as fractions of the screen (measured on 16:9 and 21:9,
        // identical on both), so the "Race Results" column is found the same way on any screen shape.
        private const float GameColumnLeft = 0.100f;    // left edge of the "Race Results" column (of screen width)
        private const float GameColumnRight = 0.5785f;  // divider between "Race Results" and "Championship"
        private const float GameColumnTop = 0.2204f;    // below the header (of screen height)
        private const float GameColumnBottom = 0.7804f; // above the Retry / Continue bar

        private void DrawResults(float vw, float vh)
        {
            TryLoadGameFont();
            var area = Rect.MinMaxRect(vw * GameColumnLeft, vh * GameColumnTop, vw * GameColumnRight, vh * GameColumnBottom);
            GUI.DrawTexture(area, _texBody);

            // Left side = everything about this map: this race's results, the map's records, tonight's grind on it.
            var recordLine = _results.Lines.FirstOrDefault(l => l.NewMapRecord);
            bool showRecordBand = recordLine != null && _results.PreviousRecordTime < float.MaxValue;
            var grind = Session.MapStandings(_results.LevelKey, out int mapRuns);
            int lines = _results.Lines.Count;
            int available = _resultsAllRuns ? _results.AllRuns.Count : _results.AllTime.Count;

            const float titleH = 60, bannerH = 38, gapH = 10, recHeadH = 42, grindBandH = 36, grindHeadH = 20, minRow = 24, maxRow = 36;
            float fixedH = titleH + (showRecordBand ? bannerH : 0) + gapH + recHeadH + (grind.Count > 0 ? gapH + grindBandH + grindHeadH : 0);
            float space = area.height - fixedH;
            // As many records as fit (up to the setting), keeping rows readable.
            int top = Mathf.Min(Plugin.ResultsTopCount.Value, available);
            while (top > 1 && (lines + top + grind.Count) * minRow > space) top--;
            float rowH = Mathf.Clamp(space / Mathf.Max(1, lines + Mathf.Max(1, top) + grind.Count), minRow, maxRow);
            bool compact = rowH < 34;

            float y = area.y;
            var titleRect = new Rect(area.x, y, area.width, titleH);
            GUI.DrawTexture(titleRect, _texTitleBand);
            ShadowLabel(titleRect, "Race Results", _ovTitle);
            y += titleH;

            // ---- This race
            int pos = 0;
            for (int i = 0; i < lines; i++)
            {
                var line = _results.Lines[i];
                var row = new Rect(area.x, y, area.width, rowH);
                GUI.DrawTexture(row, i % 2 == 0 ? _texRowA : _texRowB);
                string rank = line.Finished ? $"#{++pos}" : "";
                string tag;
                GUIStyle tagStyle = _ovTagDim;
                if (line.NewMapRecord) { tag = "MAP RECORD!"; tagStyle = _ovTagGold; }
                else if (line.NewPersonalBest) { tag = $"NEW PB  -{line.PreviousBest - line.Time:0.000}"; tagStyle = _ovTagGreen; }
                else if (line.CrossedFinish && line.MissedCheckpoints) tag = $"missed checkpoint ({Mathf.Max(0, line.Checkpoints)}/{_results.TotalCheckpoints})";
                else if (line.Finished && !line.HasProfile) tag = "no profile";
                else if (line.Finished && line.GapToRecord < float.MaxValue) tag = $"+{line.GapToRecord:0.000} to record";
                else tag = "";
                DrawRow(row, rank, line.Name, line.CrossedFinish ? Game.FormatTime(line.Time) : "DNF", tag, tagStyle,
                    line.Finished ? (compact ? _ovTimeS : _ovTime) : _ovTimeDim, compact);
                y += rowH;
            }

            // "X beat Y's record by Z s"
            if (showRecordBand)
            {
                var band = new Rect(area.x, y, area.width, bannerH);
                GUI.DrawTexture(band, _texHeader);
                float gain = _results.PreviousRecordTime - recordLine.Time;
                string text = _results.PreviousRecordName == recordLine.Name
                    ? $"{recordLine.Name} beat their own record by {gain:0.000} s"
                    : $"{recordLine.Name} beat {_results.PreviousRecordName}'s {Game.FormatTime(_results.PreviousRecordTime)} by {gain:0.000} s";
                ShadowLabel(band, text, _ovBand);
                y += bannerH;
            }
            y += gapH;

            // ---- Map records: best per player (default) or all runs. Click the header or press F9 to switch.
            var sectionRect = new Rect(area.x, y, area.width, recHeadH);
            GUI.DrawTexture(sectionRect, _texTitleBand);
            string view = _resultsAllRuns ? "all runs" : "best per player";
            ShadowLabel(sectionRect, $"Map Records: {view}", _ovTitleMid);
            ShadowLabel(new Rect(sectionRect.x, sectionRect.y, sectionRect.width - 12, recHeadH), $"{Plugin.SwitchViewKey.Value}: switch", _ovTagDim);
            if (GUI.Button(sectionRect, GUIContent.none, GUIStyle.none)) _resultsAllRuns = !_resultsAllRuns;
            y += recHeadH;

            if (available == 0)
            {
                ShadowLabel(new Rect(area.x, y, area.width, rowH), "No valid times yet", _ovCenter);
                y += rowH;
            }
            for (int i = 0; i < Mathf.Min(top, available); i++)
            {
                var row = new Rect(area.x, y, area.width, rowH);
                GUI.DrawTexture(row, i % 2 == 0 ? _texRowB : _texRowA);
                string name; float time; bool fresh;
                if (_resultsAllRuns)
                {
                    var r = _results.AllRuns[i];
                    name = Store.DisplayName(r); time = r.Time;
                    fresh = (DateTime.Now - r.Date).TotalMinutes < 2;
                }
                else
                {
                    var b = _results.AllTime[i];
                    name = Store.DisplayName(b); time = b.Time;
                    fresh = (DateTime.Now - b.Date).TotalMinutes < 2;
                }
                DrawRow(row, $"{i + 1}.", name, Game.FormatTime(time), fresh ? "new!" : "", _ovTagGold,
                    compact ? _ovTimeS : (i == 0 ? _ovTime : _ovTimeSmall), compact);
                y += rowH;
            }

            // ---- This map tonight: the grind
            if (grind.Count == 0) return;
            y += gapH;
            y = Band(area, y, grindBandH, "This map tonight", $"{mapRuns} run{(mapRuns == 1 ? "" : "s")}", _ovSectionS);
            y = TableHeader(area, y, grindHeadH, new[] { "Best tonight", "Gap", "Runs", "Crashes" });
            for (int i = 0; i < grind.Count; i++)
            {
                var g = grind[i];
                var row = new Rect(area.x, y, area.width, rowH);
                if (row.yMax > area.yMax + 1) break;
                GUI.DrawTexture(row, i % 2 == 0 ? _texRowB : _texRowA);
                bool leader = i == 0 && g.Best < float.MaxValue;
                TableRow(row, g.Name, leader ? _ovSmallGold : _ovSmall,
                    Cell(g.Best < float.MaxValue ? Game.FormatTime(g.Best) : NoValue, leader),
                    Cell(g.Gap < float.MaxValue && g.Gap > 0 ? $"+{g.Gap:0.000}" : NoValue, false),
                    Cell(g.Runs.ToString(), false),
                    Cell(g.Crashes.ToString(), false));
                y += rowH;
            }
        }

        // ---------------- Results screen: right panel (replaces the game's Championship points) ----------------

        // The game's "Championship" column, as fractions of the screen (same on 16:9 and 21:9).
        private const float ChampLeft = 0.5815f;   // just right of the divider
        private const float ChampRight = 0.900f;   // right edge of the results panel

        private void DrawSidePanel(float vw, float vh)
        {
            var area = Rect.MinMaxRect(vw * ChampLeft, vh * GameColumnTop, vw * ChampRight, vh * GameColumnBottom);
            GUI.DrawTexture(area, _texBody);

            // Right side = this race and the evening.
            var highlights = _results.Highlights;
            var moments = _results.Moments;
            var standings = Session.Standings();

            const float bandH = 40, headH = 24, gapH = 10;
            float fixedH = bandH * 2 + headH * 2 + gapH;
            float units = highlights.Count + standings.Count + moments.Count * 0.8f;
            float rowH = Mathf.Clamp((area.height - fixedH) / Mathf.Max(1f, units), 22, 38);
            float y = area.y;

            // ---- This race
            y = Band(area, y, bandH, "This race", null, _ovSection);
            y = TableHeader(area, y, headH, new[] { "km/h", "Jump", "Hits", "KOs", "Wheels", "Cats" });
            float bestSpeed = highlights.Count > 0 ? highlights.Max(h => h.TopSpeed) : 0;
            float bestJump = highlights.Count > 0 ? highlights.Max(h => h.LongestJump) : 0;
            int bestHits = highlights.Count > 0 ? highlights.Max(h => h.Hits) : 0;
            int bestKos = highlights.Count > 0 ? highlights.Max(h => h.Knockouts) : 0;
            int mostWheels = highlights.Count > 0 ? highlights.Max(h => h.WheelsLost) : 0;
            int bestCats = highlights.Count > 0 ? highlights.Max(h => h.Cats) : 0;
            for (int i = 0; i < highlights.Count; i++)
            {
                var h = highlights[i];
                var row = new Rect(area.x, y, area.width, rowH);
                GUI.DrawTexture(row, i % 2 == 0 ? _texRowA : _texRowB);
                TableRow(row, h.Name, _ovSmall,
                    Cell(h.TopSpeed > 0 ? $"{h.TopSpeed:0}" : NoValue, h.TopSpeed > 0 && h.TopSpeed >= bestSpeed),
                    Cell(h.LongestJump >= 0.3f ? $"{h.LongestJump:0.0} s" : NoValue, h.LongestJump >= 0.3f && h.LongestJump >= bestJump),
                    Cell(h.Hits > 0 ? h.Hits.ToString() : NoValue, h.Hits > 0 && h.Hits >= bestHits),
                    Cell(h.Knockouts > 0 ? h.Knockouts.ToString() : NoValue, h.Knockouts > 0 && h.Knockouts >= bestKos),
                    Cell(h.WheelsLost > 0 ? $"-{h.WheelsLost}" : NoValue, h.WheelsLost > 0 && h.WheelsLost >= mostWheels), // "-2" = two wheels lost
                    Cell(h.Cats > 0 ? h.Cats.ToString() : NoValue, h.Cats > 0 && h.Cats >= bestCats));
                y += rowH;
            }
            foreach (var m in moments)
            {
                float mh = rowH * 0.8f;
                ShadowLabel(new Rect(area.x + 16, y, area.width - 32, mh), m, _ovMoment);
                y += mh;
            }
            y += gapH;

            // ---- Tonight: the evening's standings
            int maps = Session.MapsTonight;
            y = Band(area, y, bandH, "Tonight", $"{maps} map{(maps == 1 ? "" : "s")}, {Session.RunsTonight} runs", _ovSection);
            y = TableHeader(area, y, headH, new[] { "Fastest on", "PBs", "Records", "Crashes", "Hits" });
            for (int i = 0; i < standings.Count; i++)
            {
                var s = standings[i];
                var row = new Rect(area.x, y, area.width, rowH);
                if (row.yMax > area.yMax + 1) break;
                GUI.DrawTexture(row, i % 2 == 0 ? _texRowA : _texRowB);
                bool leader = i == 0 && s.BestTimes > 0;
                TableRow(row, s.Name, leader ? _ovSmallGold : _ovSmall,
                    Cell(s.BestTimes.ToString(), leader),
                    Cell(s.Stats.PersonalBests.ToString(), false),
                    Cell(s.Stats.Records.ToString(), false),
                    Cell(s.Stats.Crashes.ToString(), false),
                    Cell(s.Stats.Hits.ToString(), false));
                y += rowH;
            }
            if (standings.Count == 0) ShadowLabel(new Rect(area.x, y, area.width, rowH), "Nobody with a profile has raced yet tonight", _ovCenter);
        }

        private float Band(Rect area, float y, float h, string title, string side, GUIStyle titleStyle)
        {
            var band = new Rect(area.x, y, area.width, h);
            GUI.DrawTexture(band, _texTitleBand);
            ShadowLabel(band, title, titleStyle);
            if (side != null) ShadowLabel(new Rect(band.x, band.y, band.width - 12, h), side, _ovTagDim);
            return y + h;
        }

        /// <summary>En dash for "nothing here", so it can't be mistaken for a minus sign (e.g. "-2" wheels lost).</summary>
        private const string NoValue = "\u2013";

        private struct CellValue { public string Text; public bool Best; }
        private static CellValue Cell(string text, bool best) => new CellValue { Text = text, Best = best };

        // Name column takes ~32% of the width; the five value columns share the rest.
        private const float NameColumn = 0.32f;

        private float TableHeader(Rect area, float y, float h, string[] columns)
        {
            float colW = area.width * (1 - NameColumn) / columns.Length;
            for (int c = 0; c < columns.Length; c++)
                ShadowLabel(new Rect(area.x + area.width * NameColumn + c * colW, y, colW, h), columns[c], _ovColHead);
            return y + h;
        }

        private void TableRow(Rect row, string name, GUIStyle nameStyle, params CellValue[] cells)
        {
            ShadowLabel(new Rect(row.x + 16, row.y, row.width * NameColumn - 16, row.height), name, nameStyle);
            float colW = row.width * (1 - NameColumn) / cells.Length;
            for (int c = 0; c < cells.Length; c++)
                ShadowLabel(new Rect(row.x + row.width * NameColumn + c * colW, row.y, colW, row.height), cells[c].Text,
                    cells[c].Best ? _ovCellGold : _ovCell);
        }

        private void DrawRow(Rect row, string rank, string name, string time, string tag, GUIStyle tagStyle, GUIStyle timeStyle, bool compact = false)
        {
            float h = row.height;
            ShadowLabel(new Rect(row.x + 16, row.y, 70, h), rank, compact ? _ovRankS : _ovRank);
            ShadowLabel(new Rect(row.x + 90, row.y, row.width * 0.42f, h), name, compact ? _ovNameS : _ovName);
            ShadowLabel(new Rect(row.x + row.width * 0.47f, row.y, row.width * 0.22f, h), time, timeStyle);
            if (!string.IsNullOrEmpty(tag))
                ShadowLabel(new Rect(row.x + row.width * 0.70f, row.y, row.width * 0.29f, h), tag, tagStyle);
        }

        // ---------------- Favourite maps ----------------

        /// <summary>Where a piece of the game's own UI is on screen, in our reference units (1080 high).</summary>
        private static bool ScreenRect(Component c, float scale, out Rect rect)
        {
            rect = default;
            if (c == null || !(c.transform is RectTransform rt)) return false;
            var canvas = rt.GetComponentInParent<Canvas>()?.rootCanvas;
            var cam = canvas == null || canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera;
            var corners = new Vector3[4];
            rt.GetWorldCorners(corners);
            Vector2 a = RectTransformUtility.WorldToScreenPoint(cam, corners[0]), b = RectTransformUtility.WorldToScreenPoint(cam, corners[2]);
            // Screen points go bottom-up, IMGUI top-down.
            rect = Rect.MinMaxRect(Mathf.Min(a.x, b.x) / scale, (Screen.height - Mathf.Max(a.y, b.y)) / scale,
                Mathf.Max(a.x, b.x) / scale, (Screen.height - Mathf.Min(a.y, b.y)) / scale);
            return rect.width > 1 && rect.height > 1;
        }

        /// <summary>Results screen while playing favourites: which map this is and where Continue goes, next to Continue.</summary>
        private void DrawFavouritesLine(float vw, float vh, float scale)
        {
            if (!Favourites.Progress(out int number, out int total, out string next)) return;
            TryLoadGameFont();
            string line1 = $"Favourites: map {number} of {total}" + (next == null ? " (the last)" : "");
            string line2 = next != null ? $"Continue: {next}" : "Continue: back to map selection";

            const float lineH = 32f, starSize = 26f;
            Rect area;
            var button = Access.Get<Component>(_resultsScreen, "ContinueButton");
            if (ScreenRect(button, scale, out var b) && vw * ChampRight - b.xMax - 40f >= 300f)
                area = new Rect(b.xMax + 28f, b.center.y - lineH, vw * ChampRight - b.xMax - 40f, 2 * lineH);
            else
                area = new Rect(vw * 0.5f, vh * GameColumnTop - 2 * lineH - 24f, vw * (ChampRight - 0.5f) - 24f, 2 * lineH); // in the header

            GUI.DrawTexture(new Rect(area.x, area.y + (lineH - starSize) / 2, starSize, starSize), Favourites.Star);
            ShadowLabel(new Rect(area.x + starSize + 8, area.y, area.width - starSize - 8, lineH), line1, _ovFav1);
            ShadowLabel(new Rect(area.x, area.y + lineH, area.width, lineH), line2, _ovFav2);
        }

        /// <summary>A solid black frame just outside a rectangle (makes the F8 window stand out from the game).</summary>
        private void DrawOutline(Rect r, float t)
        {
            // Soft shadow down and to the right, so the window floats above the game.
            GUI.DrawTexture(new Rect(r.x + 10, r.y + 10, r.width + t, r.height + t), _texShadow);
            GUI.DrawTexture(new Rect(r.x - t, r.y - t, r.width + 2 * t, t), _texBlack);  // top
            GUI.DrawTexture(new Rect(r.x - t, r.yMax, r.width + 2 * t, t), _texBlack);   // bottom
            GUI.DrawTexture(new Rect(r.x - t, r.y, t, r.height), _texBlack);             // left
            GUI.DrawTexture(new Rect(r.xMax, r.y, t, r.height), _texBlack);              // right
        }

        private static void ShadowLabel(Rect rect, string text, GUIStyle style)
        {
            if (string.IsNullOrEmpty(text)) return;
            var color = style.normal.textColor;
            style.normal.textColor = new Color(0.25f, 0.02f, 0.02f, 0.75f * GUI.color.a);
            GUI.Label(new Rect(rect.x + 2, rect.y + 2, rect.width, rect.height), text, style);
            style.normal.textColor = color;
            GUI.Label(rect, text, style);
        }

        private void RefreshPopupData()
        {
            var gm = FindObjectOfType<GameMaster>();
            var records = Game.CurrentRecords(gm);
            _popupRanked = records?.Ranked() ?? new List<BestTime>();
            _popupLevelName = records?.LevelName ?? Game.CurrentLevelName(gm);
        }

        private void DrawPreRace(float vw)
        {
            TryLoadGameFont();
            var ranked = _popupRanked;
            int count = Mathf.Min(Plugin.PreRaceTopCount.Value, ranked.Count);
            const float width = 640, headerH = 60, rowH = 42;
            float height = headerH + Mathf.Max(1, count) * rowH;
            var rect = new Rect((vw - width) / 2, 36, width, height);

            // Fade out during the last second.
            float alpha = Mathf.Clamp01(_popupUntil - Time.unscaledTime);
            var old = GUI.color;
            GUI.color = new Color(1, 1, 1, alpha);

            var header = new Rect(rect.x, rect.y, rect.width, headerH);
            GUI.DrawTexture(header, _texHeader);
            ShadowLabel(new Rect(header.x + 20, header.y, header.width - 40, headerH), _popupLevelName, _ovHeaderLeft);
            ShadowLabel(new Rect(header.x + 20, header.y, header.width - 40, headerH), $"Top {Plugin.PreRaceTopCount.Value}", _ovHeaderRight);

            float y = header.yMax;
            if (count == 0)
            {
                var row = new Rect(rect.x, y, rect.width, rowH);
                GUI.DrawTexture(row, _texRowA);
                ShadowLabel(row, "No records yet. First finish sets the bar!", _ovCenter);
            }
            for (int i = 0; i < count; i++)
            {
                var b = ranked[i];
                var row = new Rect(rect.x, y, rect.width, rowH);
                GUI.DrawTexture(row, i % 2 == 0 ? _texRowA : _texRowB);
                DrawRow(row, $"#{i + 1}", Store.DisplayName(b), Game.FormatTime(b.Time), "", _ovTagDim, _ovTime);
                y += rowH;
            }
            GUI.color = old;
        }

        private void DrawRecord(float vw)
        {
            TryLoadGameFont();
            const float width = 640, headerH = 60, rowH = 42;
            bool hasPrevious = !string.IsNullOrEmpty(_recordPrevName) && _recordPrevTime < float.MaxValue;
            var rect = new Rect((vw - width) / 2, 36, width, headerH + rowH * (hasPrevious ? 2 : 1));

            var old = GUI.color;
            GUI.color = new Color(1, 1, 1, Mathf.Clamp01(_recordUntil - Time.unscaledTime));

            var header = new Rect(rect.x, rect.y, rect.width, headerH);
            GUI.DrawTexture(header, _texHeader);
            ShadowLabel(new Rect(header.x + 20, header.y, header.width - 40, headerH), "NEW MAP RECORD!", _ovHeaderRecord);

            var row = new Rect(rect.x, header.yMax, rect.width, rowH);
            GUI.DrawTexture(row, _texRowA);
            DrawRow(row, "#1", _recordName, Game.FormatTime(_recordTime), "", _ovTagDim, _ovTime);

            if (hasPrevious)
            {
                var prev = new Rect(rect.x, row.yMax, rect.width, rowH);
                GUI.DrawTexture(prev, _texRowB);
                float gain = _recordPrevTime - _recordTime;
                ShadowLabel(prev, $"beat {_recordPrevName} ({Game.FormatTime(_recordPrevTime)}) by {gain:0.000} s", _ovCenter);
            }
            GUI.color = old;
        }

        // ---------------- Styles ----------------

        // Colours taken from the game's results screen.
        private static readonly Color HeaderRed = new Color(0.545f, 0f, 0f, 1f);
        private static readonly Color WindowRed = new Color(0.38f, 0.04f, 0.04f, 1f);
        private static readonly Color Salmon = new Color(1f, 0.43f, 0.42f, 1f);
        private static readonly Color RowA = new Color(0.95f, 0.45f, 0.35f, 1f);
        private static readonly Color RowB = new Color(1f, 0.58f, 0.36f, 1f);
        private static readonly Color TimeYellow = new Color(1f, 0.9f, 0.2f, 1f);
        private static readonly Color ButtonMuted = new Color(0.69f, 0.33f, 0.33f, 1f);
        private static readonly Color ButtonOrange = new Color(1f, 0.55f, 0f, 1f);
        private static readonly Color ButtonReset = new Color(0.8f, 0.5f, 0.08f, 1f);
        private static readonly Color ButtonDelete = new Color(0.77f, 0.11f, 0.14f, 1f);

        private Texture2D _texBody, _texTitleBand, _texRowA, _texRowB, _texHeader, _texAccent, _texBarBack, _texBlack, _texShadow;
        private GUIStyle _labelBold, _smallClip;
        private GUIStyle _warn, _collectAll;
        private GUIStyle _groupHeader, _statValue, _barLabel, _ovBand, _ovSmall, _ovSmallGold, _ovCell, _ovCellGold, _ovColHead, _ovMoment,
            _ovRankS, _ovNameS, _ovTimeS, _ovTitleMid, _ovSectionS;
        private GUIStyle[] _medals;
        private GUIStyle _ovTitle, _ovSection, _ovRank, _ovName, _ovTime, _ovTimeSmall, _ovTimeDim, _ovTagGold, _ovTagGreen, _ovTagDim,
            _ovHeaderLeft, _ovHeaderRight, _ovHeaderRecord, _ovCenter;
        private Font _gameFont;
        private bool _gameFontTried;

        private static Texture2D Tex(Color c)
        {
            var t = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
            t.SetPixel(0, 0, c);
            t.Apply();
            return t;
        }

        /// <summary>Borrows the font of the game's results screen title, if it is available at runtime.</summary>
        private void TryLoadGameFont()
        {
            if (_gameFontTried) return;
            var ui = FindObjectOfType<RaceResultsUI>();
            if (ui == null) return; // try again later
            _gameFontTried = true;
            try
            {
                var title = Access.Get<TMPro.TMP_Text>(ui, "header_title");
                _gameFont = title?.font?.sourceFontFile;
            }
            catch { _gameFont = null; }
            Plugin.Debug(_gameFont != null ? $"Using game font '{_gameFont.name}' for overlays." : "Game font not available; using default font.");
            if (_gameFont != null)
                foreach (var s in new[] { _ovTitle, _ovSection, _ovRank, _ovName, _ovTime, _ovTimeSmall, _ovTimeDim, _ovTagGold, _ovTagGreen, _ovTagDim, _ovHeaderLeft, _ovHeaderRight, _ovHeaderRecord, _ovCenter, _ovBand,
                         _ovSmall, _ovSmallGold, _ovCell, _ovCellGold, _ovColHead, _ovMoment,
                         _ovRankS, _ovNameS, _ovTimeS, _ovTitleMid, _ovSectionS, _ovFav1, _ovFav2 })
                    s.font = _gameFont;
        }

        private void EnsureStyles()
        {
            if (_stylesReady && _panelTex != null) return;

            _panelTex = Tex(WindowRed);
            _texBody = Tex(new Color(0.93f, 0.42f, 0.32f, 1f));
            _texTitleBand = Tex(Salmon);
            _texRowA = Tex(RowA);
            _texRowB = Tex(RowB);
            _texHeader = Tex(HeaderRed);
            _texAccent = Tex(ButtonOrange);
            _texBarBack = Tex(new Color(0.2f, 0.02f, 0.02f, 1f));
            _texBlack = Tex(Color.black);
            _texShadow = Tex(new Color(0f, 0f, 0f, 0.45f));

            _panel = new GUIStyle(GUI.skin.box) { padding = new RectOffset(22, 22, 16, 16), border = new RectOffset(0, 0, 0, 0) };
            _panel.normal.background = _panelTex;

            _row = new GUIStyle { padding = new RectOffset(10, 10, 6, 6) };
            _row.normal.background = Tex(new Color(1f, 1f, 1f, 0.07f));
            _rowHover = new GUIStyle(_row);
            _rowHover.normal.background = Tex(new Color(1f, 1f, 1f, 0.15f));

            _label = new GUIStyle(GUI.skin.label) { fontSize = 22, wordWrap = false };
            _label.normal.textColor = Color.white;
            _title = new GUIStyle(_label) { fontSize = 30, fontStyle = FontStyle.Bold };
            _header = new GUIStyle(_label) { fontSize = 24, fontStyle = FontStyle.Bold };
            _small = new GUIStyle(_label) { fontSize = 17, wordWrap = true };
            _small.normal.textColor = new Color(1f, 0.85f, 0.8f);
            _dim = new GUIStyle(_label) { fontSize = 20 };
            _dim.normal.textColor = new Color(1f, 0.7f, 0.65f);
            _gold = new GUIStyle(_label) { fontStyle = FontStyle.Bold };
            _gold.normal.textColor = TimeYellow;
            _green = new GUIStyle(_label) { fontStyle = FontStyle.Bold };
            _green.normal.textColor = new Color(0.55f, 1f, 0.55f);
            _greenCenter = new GUIStyle(_green) { alignment = TextAnchor.MiddleCenter };
            _chip = new GUIStyle(_small) { wordWrap = false, padding = new RectOffset(10, 10, 3, 3), margin = new RectOffset(0, 8, 4, 2) };
            _chip.normal.background = Tex(new Color(0f, 0f, 0f, 0.28f));
            _card = new GUIStyle { padding = new RectOffset(6, 6, 6, 6) };
            _card.normal.background = _chip.normal.background;
            _thumbBack = new GUIStyle();
            _thumbBack.normal.background = Tex(new Color(0.17f, 0.02f, 0.02f, 1f)); // same as Thumbnails' background
            _statsLink = new GUIStyle(_dim) { fontSize = 18, fontStyle = FontStyle.Bold, margin = new RectOffset(10, 4, 4, 4) };
            _statsLinkHover = new GUIStyle(_statsLink);
            _statsLinkHover.normal.textColor = TimeYellow;
            _pickRaces = new GUIStyle(_small) { wordWrap = false, alignment = TextAnchor.MiddleRight, fontStyle = FontStyle.Bold };

            // Buttons like the game's: muted red, orange when hovered/selected.
            _button = new GUIStyle(GUI.skin.button)
            {
                fontSize = 20, fontStyle = FontStyle.Bold, padding = new RectOffset(12, 12, 6, 6),
                border = new RectOffset(0, 0, 0, 0), margin = new RectOffset(4, 4, 3, 3),
            };
            var muted = Tex(ButtonMuted);
            var orange = Tex(ButtonOrange);
            var pressed = Tex(new Color(0.85f, 0.45f, 0f, 1f));
            _button.normal.background = muted;
            _button.hover.background = orange;
            _button.active.background = pressed;
            _button.focused.background = muted;
            foreach (var st in new[] { _button.normal, _button.hover, _button.active, _button.focused }) st.textColor = Color.white;

            _tabOff = new GUIStyle(_button) { fontSize = 20 };
            _cardButton = new GUIStyle(_button) { fontSize = 18, padding = new RectOffset(6, 6, 5, 5) };
            _tabOn = new GUIStyle(_tabOff);
            _tabOn.normal = new GUIStyleState { background = orange, textColor = Color.white };
            _tabOn.hover = _tabOn.normal;
            // Unlock cosmetics: the warning, dark on yellow, and the big button.
            _warn = new GUIStyle(_label) { fontSize = 20, fontStyle = FontStyle.Bold, wordWrap = true, padding = new RectOffset(14, 14, 10, 10) };
            _warn.normal.background = Tex(TimeYellow);
            _warn.normal.textColor = new Color(0.16f, 0.02f, 0.02f);
            _collectAll = new GUIStyle(_tabOn) { fontSize = 24, padding = new RectOffset(12, 12, 10, 10) };
            GUIStyle Colored(Color c)
            {
                var st = new GUIStyle(_button);
                st.normal.background = st.focused.background = Tex(c);
                st.hover.background = Tex(Color.Lerp(c, Color.white, 0.18f)); // keeps its colour on hover (not orange)
                st.active.background = Tex(Color.Lerp(c, Color.black, 0.2f));
                return st;
            }
            _btnReset = Colored(ButtonReset);
            _btnDelete = Colored(ButtonDelete);
            // Stats tab: the player's name as a dropdown, and its list.
            _picker = new GUIStyle(_button) { fontSize = 30, alignment = TextAnchor.MiddleLeft, padding = new RectOffset(12, 16, 2, 2) };
            _picker.normal.background = _picker.focused.background = Tex(new Color(0f, 0f, 0f, 0.25f));
            _picker.hover.background = Tex(new Color(0f, 0f, 0f, 0.4f));
            _picker.active.background = Tex(new Color(0f, 0f, 0f, 0.5f));
            _pickItem = new GUIStyle(_button) { fontSize = 22, alignment = TextAnchor.MiddleLeft, padding = new RectOffset(16, 16, 4, 4) };
            _pickItemOn = new GUIStyle(_pickItem);
            _pickItemOn.normal.background = _pickItemOn.hover.background = _pickItemOn.focused.background = orange;

            _field = new GUIStyle(GUI.skin.textField) { fontSize = 22, padding = new RectOffset(8, 8, 6, 6), border = new RectOffset(0, 0, 0, 0) };
            var fieldTex = Tex(new Color(0.2f, 0.02f, 0.02f, 1f));
            var fieldFocus = Tex(new Color(0.28f, 0.04f, 0.04f, 1f));
            _field.normal.background = fieldTex;
            _field.hover.background = fieldTex;
            _field.focused.background = fieldFocus;
            foreach (var st in new[] { _field.normal, _field.hover, _field.focused, _field.active }) st.textColor = Color.white;

            // Overlay (results screen / popup) styles.
            var ov = new GUIStyle(GUI.skin.label) { fontSize = 26, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft, wordWrap = false, clipping = TextClipping.Clip };
            ov.normal.textColor = Color.white;
            _ovTitle = new GUIStyle(ov) { fontSize = 44, alignment = TextAnchor.MiddleCenter };
            _ovSection = new GUIStyle(ov) { fontSize = 28, alignment = TextAnchor.MiddleCenter };
            _ovRank = new GUIStyle(ov) { fontSize = 28 };
            _ovName = new GUIStyle(ov) { fontSize = 26 };
            _ovTime = new GUIStyle(ov) { fontSize = 26 };
            _ovTime.normal.textColor = TimeYellow;
            _ovTimeSmall = new GUIStyle(_ovTime) { fontSize = 24 };
            _ovTimeDim = new GUIStyle(_ovTime);
            _ovTimeDim.normal.textColor = new Color(1f, 0.85f, 0.75f);
            _ovTagGold = new GUIStyle(ov) { fontSize = 22, alignment = TextAnchor.MiddleRight };
            _ovTagGold.normal.textColor = TimeYellow;
            _ovTagGreen = new GUIStyle(_ovTagGold);
            _ovTagGreen.normal.textColor = Color.white;
            _ovTagDim = new GUIStyle(_ovTagGold) { fontSize = 18, fontStyle = FontStyle.Normal };
            _ovTagDim.normal.textColor = new Color(1f, 0.92f, 0.88f);
            _ovHeaderLeft = new GUIStyle(ov) { fontSize = 32 };
            _ovHeaderRight = new GUIStyle(ov) { fontSize = 30, alignment = TextAnchor.MiddleRight };
            _ovHeaderRight.normal.textColor = TimeYellow;
            _ovHeaderRecord = new GUIStyle(ov) { fontSize = 34, alignment = TextAnchor.MiddleCenter };
            _ovHeaderRecord.normal.textColor = TimeYellow;
            _ovCenter = new GUIStyle(ov) { fontSize = 24, alignment = TextAnchor.MiddleCenter };

            _groupHeader = new GUIStyle(_label) { fontSize = 24, fontStyle = FontStyle.Bold };
            _labelBold = new GUIStyle(_label) { fontStyle = FontStyle.Bold };
            _smallClip = new GUIStyle(_small) { wordWrap = false, clipping = TextClipping.Clip };
            _groupHeader.normal.textColor = TimeYellow;
            _statValue = new GUIStyle(_label) { fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleRight };
            _barLabel = new GUIStyle(_label) { fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft };
            var gold = new GUIStyle(_label) { fontStyle = FontStyle.Bold };
            gold.normal.textColor = TimeYellow;
            var silver = new GUIStyle(gold);
            silver.normal.textColor = new Color(0.88f, 0.9f, 0.95f);
            var bronze = new GUIStyle(gold);
            bronze.normal.textColor = new Color(0.95f, 0.65f, 0.4f);
            _medals = new[] { gold, silver, bronze };
            _ovBand = new GUIStyle(_ovCenter) { fontSize = 22 };
            _ovBand.normal.textColor = TimeYellow;

            // Side panel: a bit smaller than the game's text, still easy to read from the couch.
            _ovSmall = new GUIStyle(ov) { fontSize = 23 };
            _ovSmallGold = new GUIStyle(_ovSmall);
            _ovSmallGold.normal.textColor = TimeYellow;
            _ovCell = new GUIStyle(ov) { fontSize = 22, alignment = TextAnchor.MiddleCenter };
            _ovCellGold = new GUIStyle(_ovCell);
            _ovCellGold.normal.textColor = TimeYellow;
            _ovColHead = new GUIStyle(ov) { fontSize = 16, fontStyle = FontStyle.Normal, alignment = TextAnchor.MiddleCenter };
            _ovColHead.normal.textColor = new Color(1f, 0.92f, 0.88f);
            _ovMoment = new GUIStyle(ov) { fontSize = 20, fontStyle = FontStyle.Italic };
            // Compact left-side rows (results, records, grind share one column).
            _ovRankS = new GUIStyle(_ovRank) { fontSize = 22 };
            _ovNameS = new GUIStyle(_ovName) { fontSize = 22 };
            _ovTimeS = new GUIStyle(_ovTime) { fontSize = 22 };
            _ovTitleMid = new GUIStyle(ov) { fontSize = 30, alignment = TextAnchor.MiddleCenter };
            _ovSectionS = new GUIStyle(ov) { fontSize = 26, alignment = TextAnchor.MiddleCenter };
            _ovMoment.normal.textColor = new Color(1f, 0.95f, 0.8f);

            // Favourite maps: buttons with room for a star on the left; the results screen's line next to Continue.
            _ovFav1 = new GUIStyle(ov) { fontSize = 24 };
            _ovFav1.normal.textColor = TimeYellow;
            _ovFav2 = new GUIStyle(ov) { fontSize = 22 };

            _stylesReady = true;
        }
    }
}
