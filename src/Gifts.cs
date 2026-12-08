using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace CouchParty
{
    /// <summary>
    /// Unlock cosmetics: collects the adventure's gifts without driving to them, so every soapbox, hat, colour and
    /// wheel is there for the profiles' outfits (the user, 2026-12-08; cosmetics depend on the unlocks of the Steam
    /// account running the game, and a friend's account may have few). One gift set (the game's gift types 0 to 7)
    /// at a time, or all of them.
    ///
    /// Through the game's own path, as the Cartographer's F5 menu does it (copied from its GiftCollector, where it
    /// was tried in the game): a gift picked up in a level is unlocked later by
    /// PlayerManager.SaveProgressionIfTheresAnyWaiting, which calls CosmeticWardrobe.UnlockNewCosmeticStep1 per item,
    /// UnlockNewCosmeticStep2(true) and ProgressionManager.SaveProgression; this does the same at once. Then
    /// PlayerManager.CheckForMedalsAndGiftsAchievement, as a pickup that completes a set does: one Steam achievement
    /// per set (types 0 to 6; Gear Gifts have none) once all of its gifts are unlocked. That is why the page warns.
    ///
    /// What is left out on purpose: the game's popup and sound for each gift, and its message bubble (the user: "we
    /// probably dont want to display the in-game popup of each unlocked collectible"). The page says what was got.
    ///
    /// Everything in the game is reached by name (reflection): none of it is needed to compile, and a game update
    /// that renames something makes the page say so and nothing worse.
    /// </summary>
    internal static class Gifts
    {
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private const int Types = 8;

        /// <summary>One gift set: the game's name for it, how many of its gifts this account has, how many there are.</summary>
        public class Set
        {
            public int Type;
            public string Name;
            public int Have, Total;
            public bool Complete => Have >= Total;
            /// <summary>Completing it gives a Steam achievement (every set but the last, Gear Gifts).</summary>
            public bool Achievement => Type <= 6;
        }

        /// <summary>What the last click did, for the page.</summary>
        public static string LastResult { get; private set; }

        private static List<Set> _sets;
        private static float _setsAt = -10f;

        private static object Instance(Type t)
        {
            try { return t.GetProperty("Instance", Any)?.GetValue(null) ?? UnityEngine.Object.FindObjectOfType(t); }
            catch { return null; }
        }

        private static object Call(object obj, string name, params object[] args)
        {
            var m = obj?.GetType().GetMethods(Any).FirstOrDefault(x => x.Name == name && x.GetParameters().Length == args.Length);
            if (m == null) throw new MissingMethodException($"the game has no {obj?.GetType().Name ?? "?"}.{name}");
            return m.Invoke(m.IsStatic ? null : obj, args);
        }

        /// <summary>The game's gift manager (it lives on a persistent object).</summary>
        private static object Manager()
        {
            var all = Resources.FindObjectsOfTypeAll<GiftsManager>();
            return all.FirstOrDefault(g => g != null && g.gameObject.scene.IsValid()) ?? all.FirstOrDefault();
        }

        /// <summary>The game has its wardrobe and gifts loaded (not yet for a moment after it starts).</summary>
        public static bool Ready()
        {
            try { return Instance(typeof(CosmeticWardrobe)) != null && Manager() != null; }
            catch { return false; }
        }

        /// <summary>The gift sets with their counts; looked up once a second at most (the page asks every frame).</summary>
        public static List<Set> Sets()
        {
            if (_sets != null && Time.unscaledTime - _setsAt < 1f) return _sets;
            _setsAt = Time.unscaledTime;
            var list = new List<Set>();
            try
            {
                var gifts = Manager();
                for (int t = 0; gifts != null && t < Types; t++)
                    try
                    {
                        int total = (int)Call(gifts, "GetTotalAmountOfItems", t);
                        if (total <= 0) continue;
                        list.Add(new Set
                        {
                            Type = t,
                            Name = Call(gifts, "GetGiftTypeName", t) as string ?? $"Gift set {t + 1}",
                            Have = (int)Call(gifts, "GetUnlockedAmountOfItems", t),
                            Total = total,
                        });
                    }
                    catch { /* a type the game doesn't have */ }
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Unlock cosmetics: couldn't read the gift sets: {e.Message}"); }
            return _sets = list;
        }

        /// <summary>An item's name without the game's numbering: "7 - Bowler Lilac - HW 20" -> "Bowler Lilac - HW 20".</summary>
        private static string Pretty(Component item)
        {
            string n = item.gameObject.name ?? "";
            int dash = n.IndexOf(" - ", StringComparison.Ordinal);
            return (dash > 0 && dash <= 6 ? n.Substring(dash + 3) : n).Trim();
        }

        private static string KindWord(string kind, int n)
        {
            string w = kind == "zeepkist" ? "soapbox" : kind == "skin" ? "paint" : kind == "" ? "item" : kind;
            return n == 1 || w == "glasses" ? w : w == "soapbox" ? "soapboxes" : w + "s";
        }

        /// <summary>Collects every gift of one set that this account doesn't have (null: of every set).</summary>
        public static void Collect(int? type)
        {
            try { LastResult = CollectNow(type); }
            catch (Exception e)
            {
                var inner = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
                LastResult = "Collecting failed: " + inner.Message;
                Plugin.Log.LogWarning($"Unlock cosmetics: collecting failed: {inner}");
            }
            _setsAt = -10f;      // count again
            Plugin.Log.LogInfo("Unlock cosmetics: " + LastResult);
        }

        private static string CollectNow(int? type)
        {
            var gifts = Manager();
            var wardrobe = Instance(typeof(CosmeticWardrobe));
            var pm = Instance(typeof(ProgressionManager));
            var player = Instance(typeof(PlayerManager));
            if (gifts == null || wardrobe == null || pm == null) return "The game isn't ready yet. Try again from the main menu.";
            var isUnlocked = pm.GetType().GetMethod("IsCosmeticUnlocked", Any, null, new[] { typeof(CosmeticItemBase) }, null);
            bool Has(Component item) { try { return isUnlocked != null && (bool)isUnlocked.Invoke(pm, new object[] { item }); } catch { return false; } }

            // Every gift of the set(s) the player doesn't have, placed in a level or not (GetMissingGifts).
            var items = new List<Component>();
            for (int t = 0; t < Types; t++)
            {
                if (type != null && type.Value != t) continue;
                IList missing = null;
                try { missing = Call(gifts, "GetMissingGifts", t) as IList; } catch { /* a type the game doesn't have */ }
                if (missing == null) continue;
                foreach (var coll in missing)
                    if (Access.List(coll, "gifts") is IList its)
                        foreach (var o in its)
                            if (o is Component c && c != null && !items.Contains(c) && !Has(c)) items.Add(c);
            }
            if (items.Count == 0) return "Nothing new: these are all collected already.";

            var done = new List<Component>();
            foreach (var item in items)
                try { Call(wardrobe, "UnlockNewCosmeticStep1", item); done.Add(item); }
                catch (Exception e) { Plugin.Log.LogWarning($"Unlock cosmetics: unlocking {item.name} failed: {e.InnerException?.Message ?? e.Message}"); }
            if (done.Count == 0) return "Collecting failed: the game refused every item (see the log).";

            Call(wardrobe, "UnlockNewCosmeticStep2", true);
            Call(pm, "SaveProgression");
            // Gift blocks in the level being played: their checkmarks.
            foreach (var g in UnityEngine.Object.FindObjectsOfType<CosmeticGiftManager>())
                try { if (g != null) Call(g, "RedrawCosmeticGift"); } catch { }
            bool achievements = true;
            try { Call(player, "CheckForMedalsAndGiftsAchievement"); }
            catch (Exception e) { achievements = false; Plugin.Log.LogWarning($"Unlock cosmetics: the achievement check failed: {e.InnerException?.Message ?? e.Message}"); }

            var got = done.Where(Has).ToList();
            Plugin.Log.LogInfo($"Unlock cosmetics: got {string.Join(", ", got.Select(Pretty))}." + (achievements ? " Achievements checked." : ""));
            if (got.Count == 0) return "Collecting failed: the game took the items but doesn't list them as unlocked (see the log).";
            string kinds = string.Join(", ", got.GroupBy(i => Access.Get<object>(i, "itemType")?.ToString() ?? "")
                .OrderByDescending(g => g.Count()).Select(g => $"{g.Count()} {KindWord(g.Key, g.Count())}"));
            return $"Collected {got.Count} item{(got.Count == 1 ? "" : "s")}: {kinds}." +
                   (got.Count < items.Count ? $" {items.Count - got.Count} could not be unlocked (see the log)." : "");
        }
    }
}
