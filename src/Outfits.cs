using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using ZeepkistNetworking;

namespace CouchParty
{
    /// <summary>
    /// Remembers each profile's outfit (saved automatically when a race starts) and picks it again
    /// on the player-select screen when that player joins.
    ///
    /// Cosmetics are identified by their complete id (family + item). The player-select panel stores
    /// a position in its own list instead: index = page * boxesPerPage + box.
    /// </summary>
    internal static class Outfits
    {
        private class State
        {
            public float ActiveSince = -1f;
            public string AppliedProfileId;
        }

        /// <summary>Everything needed to drive one cosmetic category on a player-select panel.</summary>
        private class Category
        {
            public string What;              // for logs
            public string ManagerList;       // PlayerManager list holding each slot's current item
            public string IndexField, PageField, BoxField, BoxesField, PageChangedField; // panel fields
            public string DisplayIndex;      // wardrobe: complete id -> display position
            public string[] WardrobeLists;   // wardrobe lists/shelves that might match the panel's order
        }

        private static readonly Category Soapbox = new Category
        {
            What = "soapbox", ManagerList = "playersSoapbox",
            IndexField = "playerSoapbox", PageField = "playerSoapboxPage", BoxField = "playerSoapboxBox",
            BoxesField = "soapboxBoxes", PageChangedField = "didWeChangeSoapboxPage",
            DisplayIndex = "display_zeepkists_index",
            WardrobeLists = new[] { "display_zeepkists", "zeepkistList", "zeepkistShelfs", "everyZeepkist", "unlockedZeepkist" },
        };

        private static readonly Category Hat = new Category
        {
            What = "hat", ManagerList = "playersHat",
            IndexField = "playerHat", PageField = "playerHatPage", BoxField = "playerHatBox",
            BoxesField = "hatBoxes", PageChangedField = "didWeChangeHatPage",
            DisplayIndex = "display_hats_index",
            WardrobeLists = new[] { "display_hats", "hatList", "hatShelfs", "everyHat", "unlockedHat" },
        };

        private static readonly Category Color = new Category
        {
            What = "color", ManagerList = "playersColor",
            IndexField = "playerColor",
            DisplayIndex = "display_colors_index",
            WardrobeLists = new[] { "display_colors", "colorList", "colorShelfs", "everyColor", "unlockedColor" },
        };

        // Keyed by the player-select character panel's instance id.
        private static readonly Dictionary<int, State> States = new Dictionary<int, State>();
        private static readonly Dictionary<int, string> LastLogged = new Dictionary<int, string>();

        /// <summary>Wait this long after a player joins before preselecting, so the game's own join setup is done.</summary>
        private const float JoinSettleSeconds = 0.4f;

        /// <summary>Upper bound for the last-resort scan through panel positions.</summary>
        private const int MaxScan = 400;

        // ---------------- Autosave ----------------

        /// <summary>Copies what each profiled player is wearing into their profile.</summary>
        public static void AutosaveFromSlots()
        {
            if (Game.IsOnline) return;
            bool changed = false;
            for (int slot = 0; slot < Game.MaxSlots; slot++)
            {
                var profile = Store.GetSlotProfile(slot);
                if (profile == null || !Game.IsSlotActive(slot)) continue;
                if (!Game.TryReadSlotOutfit(slot, out var soapbox, out var hat, out var color)) continue;

                int s = Game.CompleteId(soapbox), h = Game.CompleteId(hat), c = Game.CompleteId(color);
                if (profile.SoapboxId == s && profile.HatId == h && profile.ColorId == c) continue;

                // A colour picked on the player-select screen colours arms and legs too, as the game does.
                if (profile.Garage != null && profile.ColorId != c)
                    profile.Garage.LeftArm = profile.Garage.RightArm = profile.Garage.LeftLeg = profile.Garage.RightLeg = c;

                profile.SoapboxId = s;
                profile.HatId = h;
                profile.ColorId = c;
                profile.SoapboxName = Game.CosmeticName(soapbox);
                profile.HatName = Game.CosmeticName(hat);
                profile.ColorName = Game.CosmeticName(color);
                profile.OutfitVersion = 2;
                changed = true;
                Plugin.Log.LogInfo($"Saved outfit for '{profile.Name}' (Player {slot + 1}): " +
                                   $"{profile.SoapboxName} [{s}], {profile.HatName} [{h}], {profile.ColorName} [{c}]");
            }
            if (changed) Store.SaveProfiles();
        }

        // ---------------- Garage outfits ----------------
        //
        // In split screen the game builds every car (Player 1's too) from the player-select screen's soapbox,
        // hat and one colour only (PlayerManager.CreateCosmeticsFromSplitscreenPlayers); only someone playing
        // alone gets their whole garage outfit. Who's playing > Outfit copies one of the garage's favourite
        // outfits into a profile, and AddGarageParts puts the parts the player-select screen has no choice for
        // (wheels, paraglider, glasses, horn, arm and leg colours) on that player's car.

        /// <summary>One favourite outfit from the game's garage.</summary>
        public class GarageChoice
        {
            public CosmeticIDs Ids;
            /// <summary>Compared with OutfitKey(profile) to tell who wears it.</summary>
            public string Key;
        }

        /// <summary>The garage's favourite outfits on this PC (the Steam account running the game), in the garage's order.</summary>
        public static List<GarageChoice> GarageFavourites()
        {
            var list = new List<GarageChoice>();
            var favourites = ProgressionManager.Instance?.GetFavoriteCosmetics();
            if (favourites == null) return list;
            foreach (var ids in favourites)
            {
                if (ids == null) continue;
                var cos = ToCosmetics(ids);
                list.Add(new GarageChoice
                {
                    Ids = ids,
                    Key = cos == null ? null : string.Join(",", new CosmeticItemBase[] { cos.zeepkist, cos.hat, cos.color_body, cos.frontwheels, cos.rearwheels, cos.paraglider,
                        cos.glasses, cos.horn, cos.color_leftArm, cos.color_rightArm, cos.color_leftLeg, cos.color_rightLeg }
                        .Select(c => Game.CompleteId(Usable(c)))),
                });
            }
            return list;
        }

        /// <summary>Copies a garage outfit into a profile: its own copy, later garage changes don't reach it.</summary>
        public static void LoadGarage(Profile profile, CosmeticIDs ids)
        {
            var cos = ToCosmetics(ids);
            if (profile == null || cos == null) return;
            profile.SoapboxId = Game.CompleteId(Usable(cos.zeepkist));
            profile.HatId = Game.CompleteId(Usable(cos.hat));
            profile.ColorId = Game.CompleteId(Usable(cos.color_body));
            profile.SoapboxName = Name(cos.zeepkist);
            profile.HatName = Name(cos.hat);
            profile.ColorName = Name(cos.color_body);
            profile.OutfitVersion = 2;
            profile.Garage = new GarageParts
            {
                FrontWheels = Game.CompleteId(Usable(cos.frontwheels)),
                RearWheels = Game.CompleteId(Usable(cos.rearwheels)),
                Paraglider = Game.CompleteId(Usable(cos.paraglider)),
                Glasses = Game.CompleteId(Usable(cos.glasses)),
                Horn = Game.CompleteId(Usable(cos.horn)),
                LeftArm = Game.CompleteId(Usable(cos.color_leftArm)),
                RightArm = Game.CompleteId(Usable(cos.color_rightArm)),
                LeftLeg = Game.CompleteId(Usable(cos.color_leftLeg)),
                RightLeg = Game.CompleteId(Usable(cos.color_rightLeg)),
                WheelsName = Name(cos.frontwheels),
                GlassesName = Name(cos.glasses),
                Loaded = DateTime.UtcNow,
                LoadedSoapbox = profile.SoapboxId,
                LoadedHat = profile.HatId,
                LoadedColor = profile.ColorId,
            };
            profile.Garage.LoadedKey = OutfitKey(profile);
            Store.SaveProfiles();
            Plugin.Log.LogInfo($"Loaded a garage outfit for '{profile.Name}': {DescribeOutfit(profile)}");

            // A player already in the game gets the soapbox, hat and colour now (the next race is built from
            // these lists), and the player-select screen picks them again so it shows the same.
            int slot = Array.IndexOf(Store.Profiles.SlotProfileIds, profile.Id);
            if (slot >= 0 && Game.IsSlotActive(slot))
            {
                var pm = PlayerManager.Instance;
                SetSlotItem(pm, "playersSoapbox", slot, Usable(cos.zeepkist));
                SetSlotItem(pm, "playersHat", slot, Usable(cos.hat));
                SetSlotItem(pm, "playersColor", slot, Usable(cos.color_body));
            }
            PickAgain(profile.Id);
        }

        /// <summary>Back to only the player-select soapbox, hat and colour.</summary>
        public static void ClearGarage(Profile profile)
        {
            if (profile?.Garage == null) return;
            profile.Garage = null;
            Store.SaveProfiles();
            Plugin.Log.LogInfo($"'{profile.Name}' is back to the player-select outfit only.");
        }

        /// <summary>The profile's whole outfit as one string, null without garage parts (see GarageChoice.Key).</summary>
        public static string OutfitKey(Profile p)
        {
            var g = p?.Garage;
            return g == null ? null : string.Join(",", new[] { p.SoapboxId, p.HatId, p.ColorId, g.FrontWheels, g.RearWheels, g.Paraglider,
                g.Glasses, g.Horn, g.LeftArm, g.RightArm, g.LeftLeg, g.RightLeg });
        }

        /// <summary>The name given to a garage outfit on this PC, or null.</summary>
        public static string OutfitName(string key)
        {
            var names = Store.Profiles.OutfitNames;
            return key != null && names != null && names.TryGetValue(key, out var name) && !string.IsNullOrWhiteSpace(name) ? name : null;
        }

        public static void SetOutfitName(string key, string name)
        {
            if (key == null) return;
            if (Store.Profiles.OutfitNames == null) Store.Profiles.OutfitNames = new Dictionary<string, string>();
            if (string.IsNullOrWhiteSpace(name)) Store.Profiles.OutfitNames.Remove(key);
            else Store.Profiles.OutfitNames[key] = name.Trim();
            Store.SaveProfiles();
        }

        /// <summary>What the Who's playing row shows: the garage outfit's name (and what was changed since on
        /// the player-select screen). Null without a named garage outfit (the Outfit cards show the rest).</summary>
        public static string OutfitLabel(Profile p)
        {
            var g = p?.Garage;
            string name = OutfitName(g?.LoadedKey);
            if (name == null) return null;
            var changed = new List<string>();
            if (p.SoapboxId != g.LoadedSoapbox) changed.Add("soapbox");
            if (p.HatId != g.LoadedHat) changed.Add("hat");
            if (p.ColorId != g.LoadedColor) changed.Add("colour");
            return changed.Count == 0 ? name
                : $"{name} ({(changed.Count == 1 ? changed[0] : string.Join(", ", changed.Take(changed.Count - 1)) + " and " + changed.Last())} changed)";
        }

        /// <summary>The profile's outfit in words. Null if nothing is saved yet.</summary>
        public static string DescribeOutfit(Profile p)
        {
            if (p == null || !p.HasOutfit) return null;
            return p.Garage != null
                ? Describe(p.SoapboxName, p.Garage.WheelsName, p.Garage.GlassesName, p.HatName, p.ColorName)
                : string.Join(", ", new[] { p.SoapboxName, p.HatName, p.ColorName }.Where(n => !string.IsNullOrEmpty(n)));
        }

        private static string Describe(string soapbox, string wheels, string glasses, string hat, string color) =>
            string.Join(", ", new[] { soapbox, wheels, glasses ?? "no glasses", hat, color }.Where(n => !string.IsNullOrEmpty(n)));

        /// <summary>Postfix of CreateCosmeticsFromSplitscreenPlayers: adds the profile's garage parts to the car
        /// the game built from the player-select screen. The soapbox, hat and body colour stay the screen's.</summary>
        public static void AddGarageParts(int slot, CosmeticsV16 cos)
        {
            try
            {
                if (cos == null || Game.IsOnline) return;
                var profile = Store.GetSlotProfile(slot);
                var g = profile?.Garage;
                if (g == null) return;

                var parts = ToCosmetics(new CosmeticIDs
                {
                    zeepkist = Game.CompleteId(cos.zeepkist), hat = Game.CompleteId(cos.hat),
                    color_body = Game.CompleteId(cos.color_body), color = Game.CompleteId(cos.color_body),
                    frontWheels = g.FrontWheels, rearWheels = g.RearWheels, paraglider = g.Paraglider,
                    glasses = g.Glasses, horn = g.Horn,
                    color_leftArm = g.LeftArm, color_rightArm = g.RightArm, color_leftLeg = g.LeftLeg, color_rightLeg = g.RightLeg,
                });
                if (parts == null) return;

                // Parts this PC's Steam account doesn't have stay as the game made them.
                cos.frontwheels = Usable(parts.frontwheels) ?? cos.frontwheels;
                cos.rearwheels = Usable(parts.rearwheels) ?? cos.rearwheels;
                cos.paraglider = Usable(parts.paraglider) ?? cos.paraglider;
                cos.glasses = Usable(parts.glasses) ?? cos.glasses;
                cos.horn = Usable(parts.horn) ?? cos.horn;
                // A colour changed on the player-select screen since the last save colours arms and legs too.
                if (Game.CompleteId(cos.color_body) == profile.ColorId)
                {
                    cos.color_leftArm = Usable(parts.color_leftArm) ?? cos.color_leftArm;
                    cos.color_rightArm = Usable(parts.color_rightArm) ?? cos.color_rightArm;
                    cos.color_leftLeg = Usable(parts.color_leftLeg) ?? cos.color_leftLeg;
                    cos.color_rightLeg = Usable(parts.color_rightLeg) ?? cos.color_rightLeg;
                }

                string applied = $"Garage outfit on Player {slot + 1} ('{profile.Name}'): wheels {Name(cos.frontwheels) ?? "-"} / {Name(cos.rearwheels) ?? "-"}, " +
                                 $"glasses {Name(cos.glasses) ?? "-"}, paraglider {Name(cos.paraglider) ?? "-"}, horn {Name(cos.horn) ?? "-"}, " +
                                 $"arms {Name(cos.color_leftArm) ?? "-"} / {Name(cos.color_rightArm) ?? "-"}, legs {Name(cos.color_leftLeg) ?? "-"} / {Name(cos.color_rightLeg) ?? "-"}";
                if (_lastApplied[slot & 3] != applied) Plugin.Debug(_lastApplied[slot & 3] = applied);
            }
            catch (Exception e)
            {
                if (!_garageFailLogged) Plugin.Log.LogWarning($"Adding garage outfit parts failed (Player {slot + 1}): {e}");
                _garageFailLogged = true;
            }
        }

        private static bool _garageFailLogged;
        private static readonly string[] _lastApplied = new string[Game.MaxSlots];   // log each player's garage parts once per change

        /// <summary>A garage favourite as cosmetics, for its picture. Null if the game can't read it.</summary>
        public static CosmeticsV16 GarageCosmetics(CosmeticIDs ids) => ids == null ? null : ToCosmetics(ids);

        /// <summary>Key of the profile's plain outfit (player-select soapbox, hat and colour), for its picture.</summary>
        public static string PlainKey(Profile p) => p != null && p.HasOutfit ? $"plain:{p.SoapboxId},{p.HatId},{p.ColorId}" : null;

        /// <summary>The profile's plain outfit as cosmetics: soapbox, hat and one colour for every colour part,
        /// as the game builds a split-screen car.</summary>
        public static CosmeticsV16 PlainCosmetics(Profile p) => p == null || !p.HasOutfit ? null : ToCosmetics(new CosmeticIDs
        {
            zeepkist = p.SoapboxId, hat = p.HatId, color = p.ColorId, color_body = p.ColorId,
            color_leftArm = p.ColorId, color_rightArm = p.ColorId, color_leftLeg = p.ColorId, color_rightLeg = p.ColorId,
        });

        /// <summary>The game's own conversion from ids to cosmetics. Null if it fails.</summary>
        private static CosmeticsV16 ToCosmetics(CosmeticIDs ids)
        {
            try
            {
                var cos = new CosmeticsV16();
                cos.IDsToCosmetics(ids);
                return cos;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Reading a garage outfit failed: {e.Message}");
                return null;
            }
        }

        /// <summary>Null for a missing or "error" cosmetic (not in the game, or not on this account).</summary>
        private static T Usable<T>(T item) where T : CosmeticItemBase =>
            (UnityEngine.Object)item != null && !item.isErrorCosmetic ? item : null;

        private static string Name(CosmeticItemBase item) => Game.CosmeticName(Usable(item));

        private static void SetSlotItem(object manager, string listName, int slot, object item)
        {
            var list = Access.List(manager, listName);
            if (item != null && list != null && slot < list.Count) list[slot] = item;
        }

        /// <summary>The player-select screen picks this profile's outfit again (after a Load).</summary>
        private static void PickAgain(string profileId)
        {
            foreach (var state in States.Values)
                if (state.AppliedProfileId == profileId) state.AppliedProfileId = null;
        }

        // ---------------- Preselect on the player-select screen ----------------

        public static void ResetPanel(object character)
        {
            if (character is UnityEngine.Object o) States.Remove(o.GetInstanceID());
        }

        /// <summary>Called every frame per player panel on the player-select screen.</summary>
        public static void Tick(object character, int slot, bool active, Profile profile)
        {
            if (!(character is UnityEngine.Object o)) return;
            int id = o.GetInstanceID();
            if (!States.TryGetValue(id, out var state)) States[id] = state = new State();

            if (!active)
            {
                state.ActiveSince = -1f;
                state.AppliedProfileId = null; // rejoining picks the outfit again
                return;
            }
            if (state.ActiveSince < 0) state.ActiveSince = Time.unscaledTime;
            if (Time.unscaledTime - state.ActiveSince < JoinSettleSeconds) return;
            if (profile == null || state.AppliedProfileId == profile.Id) return;

            state.AppliedProfileId = profile.Id; // one attempt per join/profile change
            if (profile.HasOutfit) Preselect(character, slot, profile);
        }

        /// <summary>True while we drive a panel ourselves (mutes the per-change selection log).</summary>
        private static bool _busy;

        private static void Preselect(object character, int slot, Profile profile)
        {
            _busy = true;
            try
            {
                var wardrobe = Access.Get<object>(Access.Get<object>(PlayerManager.Instance, "objectsList"), "wardrobe");

                string soapbox = TrySelect(character, slot, wardrobe, Soapbox, profile.SoapboxId);
                string hat = TrySelect(character, slot, wardrobe, Hat, profile.HatId);
                string color = TrySelect(character, slot, wardrobe, Color, profile.ColorId);

                Access.Set(character, "shouldWeUpdateTheModel", true);
                Plugin.Log.LogInfo($"Preselected outfit for '{profile.Name}' (Player {slot + 1}): soapbox {soapbox}, hat {hat}, color {color}");
            }
            catch (Exception e)
            {
                Plugin.Log.LogError($"Preselecting outfit failed: {e}");
            }
            finally
            {
                _busy = false;
            }
        }

        /// <summary>Selects one saved cosmetic on a panel. Returns a short status for the log.</summary>
        private static string TrySelect(object character, int slot, object wardrobe, Category cat, int savedId)
        {
            if (savedId < 0) return "none saved";
            if (Game.CompleteId(Game.SlotCosmetic(slot, cat.ManagerList)) == savedId) return "already selected";

            int oldIndex = Access.Get(character, cat.IndexField, 0);
            int oldPage = cat.PageField != null ? Access.Get(character, cat.PageField, 0) : 0;
            int oldBox = cat.BoxField != null ? Access.Get(character, cat.BoxField, 0) : 0;
            int perPage = cat.BoxesField != null ? Access.List(character, cat.BoxesField)?.Count ?? 0 : 0;

            // 1) The wardrobe's display-index table (complete id -> position on the player-select screen).
            var table = Access.Get<IDictionary>(wardrobe, cat.DisplayIndex);
            if (table != null && table.Contains(savedId) && table[savedId] is int shown && Apply(character, slot, cat, perPage, shown, savedId))
                return $"ok (display index {shown})";

            // 2) Positions in the wardrobe's lists.
            var tried = new HashSet<int>();
            foreach (var listName in cat.WardrobeLists)
            {
                int i = IndexOfCompleteId(Flatten(Access.Get<object>(wardrobe, listName)), savedId);
                if (i < 0 || !tried.Add(i)) continue;
                if (Apply(character, slot, cat, perPage, i, savedId)) return $"ok ({listName}[{i}])";
            }

            // 3) Last resort: step through the panel's positions until the game confirms the item.
            int lastId = int.MinValue, repeats = 0;
            for (int i = 0; i < MaxScan; i++)
            {
                if (tried.Contains(i)) continue;
                if (Apply(character, slot, cat, perPage, i, savedId)) return $"ok (scan {i})";
                // Past the end of the list the game keeps returning the same item: stop.
                int got = Game.CompleteId(Game.SlotCosmetic(slot, cat.ManagerList));
                repeats = got == lastId ? repeats + 1 : 0;
                lastId = got;
                if (repeats > 20) break;
            }

            // Nothing worked (e.g. not unlocked on this account): put the player's own selection back.
            Access.Set(character, cat.IndexField, oldIndex);
            if (cat.PageField != null) Access.Set(character, cat.PageField, oldPage);
            if (cat.BoxField != null) Access.Set(character, cat.BoxField, oldBox);
            if (cat.PageChangedField != null) Access.Set(character, cat.PageChangedField, true);
            Publish(character);
            return "NOT FOUND (locked or removed?)";
        }

        /// <summary>Puts a panel at a list position and returns true if the game then has the wanted item.</summary>
        private static bool Apply(object character, int slot, Category cat, int perPage, int index, int savedId)
        {
            Access.Set(character, cat.IndexField, index);
            if (perPage > 0)
            {
                Access.Set(character, cat.PageField, index / perPage);
                Access.Set(character, cat.BoxField, index % perPage);
                Access.Set(character, cat.PageChangedField, true);
            }
            try { Publish(character); }
            catch { return false; } // index out of range for the game
            return Game.CompleteId(Game.SlotCosmetic(slot, cat.ManagerList)) == savedId;
        }

        /// <summary>Turns a list, a dictionary (values) or a list of shelves (their cosmetics) into one sequence.</summary>
        private static IEnumerable<object> Flatten(object source)
        {
            if (source == null) yield break;
            IEnumerable items = source is IDictionary dict ? dict.Values : source as IEnumerable;
            if (items == null) yield break;
            foreach (var item in items)
            {
                // Only shelves have a "cosmetics" list; don't go looking for it on single items.
                var shelfItems = item is CosmeticShelf ? Access.Get<IEnumerable>(item, "cosmetics") : null;
                if (shelfItems != null && !(item is string))
                {
                    foreach (var inner in shelfItems) yield return inner;
                }
                else yield return item;
            }
        }

        private static int IndexOfCompleteId(IEnumerable<object> items, int id)
        {
            int i = 0;
            foreach (var item in items)
            {
                if (Game.CompleteId(item) == id) return i;
                i++;
            }
            return -1;
        }

        private static void Publish(object character) =>
            AccessTools.Method(character.GetType(), "PublishResults")?.Invoke(character, null);

        // ---------------- Diagnostics ----------------

        /// <summary>Logs a panel's raw selection values whenever they change.</summary>
        public static void LogSelection(object character, int slot)
        {
            if (_busy || !(character is UnityEngine.Object o) || !Plugin.DebugLogging.Value) return;
            string state =
                $"soapbox idx={Access.Get(character, "playerSoapbox", -1)} hat idx={Access.Get(character, "playerHat", -1)} color idx={Access.Get(character, "playerColor", -1)} " +
                $"=> {Describe(Game.SlotCosmetic(slot, "playersSoapbox"))} / {Describe(Game.SlotCosmetic(slot, "playersHat"))} / {Describe(Game.SlotCosmetic(slot, "playersColor"))}";
            int id = o.GetInstanceID();
            if (LastLogged.TryGetValue(id, out var last) && last == state) return;
            LastLogged[id] = state;
            Plugin.Debug($"Player {slot + 1} selection: {state}");
        }

        private static string Describe(object cosmetic) => $"{Game.CosmeticName(cosmetic) ?? "-"} [{Game.CompleteId(cosmetic)}]";
    }
}
