using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.UI;

namespace CouchParty
{
    /// <summary>
    /// Shows our own pictures for the adventure's levels in place of the game's thumbnails (the
    /// user, 2026-11-27: the 3D map view's pictures "would be better").
    ///
    /// The pictures are files, BepInEx/adventure-thumbnails/&lt;level UID&gt;.jpg (tools/
    /// adventure_thumbs.py makes them, `deploy.sh adventure-thumbs` sends them; in the UID
    /// everything but letters, digits, - and _ is written as _). An adventure level is an
    /// AdventureLevelScriptableObject whose `Thumbsprite` is what the game draws: for every level
    /// with a picture, that sprite is swapped for ours, and the game's own is kept to put back
    /// when the setting Adventure / Own thumbnails is switched off. Nothing in the game's files
    /// is changed: the swap lasts as long as the game runs.
    ///
    /// On the level browser the game shows a level's thumbnail in a wide box with a line or two of
    /// text under it; a square picture sits small in the middle of that box (the user's
    /// screenshot, 2026-11-27). While one of our pictures is showing, its box is stretched down
    /// over that text to the bottom of the panel, the text under it hidden (the user: "it can
    /// cover the text beneath it because that text doesn't serve any purpose"), and everything
    /// is put back as it was when another kind of level is shown or the setting Adventure / Big
    /// thumbnails is off. The pictures are made in the stretched box's shape.
    ///
    /// The track builder's own maps get the same (the user, 2026-11-28: "for our custom maps we
    /// would want the map preview thumbnail to take up more space, like with adventure levels",
    /// over the time to beat and personal best, which "don't work in split screen anyways", but
    /// "we could, however, show the metadata on which track builder built it"). A level is one of
    /// the builder's when the panel's author line says "track builder v" (the level's
    /// collaborators field). Its picture is stretched down the same way, stopping short of a strip
    /// at the bottom of the panel, and the author line is moved into that strip. Setting:
    /// Builder maps / Big thumbnails.
    ///
    /// Copied from the Cartographer (the track builder's private mod) on 2026-12-08, so a friend's PC gets it from
    /// Couch Party alone: namespace, settings under [Map pictures], no performance timers, "in a race" told by the
    /// scene. While a Cartographer that still has its own copy is installed, this one does nothing (Yields).
    /// The pictures come to other PCs through sync (SharedMaps: SyncDoc.Pictures).
    /// </summary>
    public class AdventureThumbs : MonoBehaviour
    {
        ConfigEntry<bool> use, big, builder;
        string dir;
        float next;
        int files = -1;
        readonly Dictionary<UnityEngine.Object, Sprite> ours = new Dictionary<UnityEngine.Object, Sprite>();
        readonly Dictionary<UnityEngine.Object, Sprite> theirs = new Dictionary<UnityEngine.Object, Sprite>();

        public void Bind(ConfigFile config)
        {
            use = config.Bind("Map pictures", "Adventure pictures", true,
                "Show the pictures in BepInEx/adventure-thumbnails (one per adventure level, named by the level's UID) " +
                "in place of the game's own thumbnails of the adventure levels. The pictures come through sync from a PC that has them.");
            big = config.Bind("Map pictures", "Big adventure pictures", true,
                "On the level browser, stretch our picture of an adventure level over the text under it, down to the " +
                "bottom of the panel.");
            builder = config.Bind("Map pictures", "Big Track Builder pictures", true,
                "On the level browser, stretch the picture of a level made by the track builder (its author line says " +
                "'track builder v...') over the times under it, and show the author line under the picture.");
        }

        /// <summary>Where the pictures are: BepInEx/adventure-thumbnails (the Cartographer's folder, so both read the same).</summary>
        internal static string Folder => System.IO.Path.Combine(Paths.BepInExRootPath, "adventure-thumbnails");

        void Start()
        {
            dir = Folder;
        }

        /// <summary>In a level (racing, or its results screen): no level browser there, and looking through the
        /// game's assets and everything on screen can cost a frame.</summary>
        static bool InLevel()
        {
            try { return UnityEngine.SceneManagement.SceneManager.GetActiveScene().name == "GameScene"; }
            catch { return false; }
        }

        bool? yields;

        /// <summary>A Cartographer with its own adventure thumbnails is installed: it does this, we don't (two
        /// would swap each other's pictures out). Looked up a few seconds after the start, when every mod is loaded.</summary>
        bool Yields()
        {
            if (yields == null && Time.realtimeSinceStartup > 5f)
            {
                try
                {
                    yields = AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetType("Cartographer.AdventureThumbs", false) != null);
                    if (yields == true) Plugin.Log.LogInfo("Map pictures: the Cartographer shows the adventure pictures and enlarges them; Couch Party leaves that to it.");
                }
                catch { yields = false; }
            }
            return yields != false;      // not known yet: wait
        }

        void Update()
        {
            if (Time.unscaledTime < next) return;
            // Not while cars are racing: looking through the game's assets can cost a frame, and the
            // pictures only matter in the menus.
            if (InLevel() || Yields()) { next = Time.unscaledTime + 5f; return; }
            UpdateWork();
        }

        void UpdateWork()
        {
            // Often until every picture is in place (the levels load a while after the game
            // starts), then now and then, in case the game puts its own back.
            next = Time.unscaledTime + (files >= 0 && ours.Count >= files ? 20f : 4f);
            // Pictures still to load: one a frame. All 120 in one go froze the game for 4.3-4.8 s
            // at every start (the mod's own performance report, 2026-11-28).
            if (waiting.Count > 0)
            {
                try { LoadOne(); }
                catch (Exception e) { Plugin.Log.LogWarning($"Adventure thumbnails: {e.Message}"); waiting.Clear(); }
                if (waiting.Count > 0) next = 0f;
                return;
            }
            try { Sweep(); if (waiting.Count > 0) next = 0f; }
            catch (Exception e) { Plugin.Log.LogWarning($"Adventure thumbnails: {e.Message}"); next = Time.unscaledTime + 60f; }
        }

        // --- the picture on the level browser, enlarged ---------------------------------------

        Graphic shown;                       // the Image / RawImage drawing a thumbnail
        float nextFind;
        bool enlarged, described;
        RectTransform frame, panel;          // what is stretched, and the panel it may fill
        Vector2 aMin, aMax, pivot, pos, size;
        int sibling;
        LayoutElement layout; bool hadLayout, ignoredBefore;
        AspectRatioFitter fitter; bool fitterWas;
        bool preserveWas;
        readonly List<Graphic> hidden = new List<Graphic>();
        readonly Vector3[] corners = new Vector3[4];

        // The builder's own maps: told by the author line, which is kept and moved under the picture.
        const string Mark = "track builder v";
        const int Adventure = 1, Builders = 2;
        int kind;                            // what the enlarged picture is of
        Graphic credit;                      // the author line
        bool creditOk, creditMoved, describedOwn;
        float nextCredit;
        Vector3 creditPos, creditTo;
        readonly Vector3[] creditCorners = new Vector3[4];
        static readonly Dictionary<Type, System.Reflection.PropertyInfo> TextProps = new Dictionary<Type, System.Reflection.PropertyInfo>();

        static string TextOf(Graphic g)
        {
            if (g is Text t) return t.text;
            if (g is Image || g is RawImage) return null;
            var type = g.GetType();                      // TextMeshPro's texts: a `text` property
            if (!TextProps.TryGetValue(type, out var p))
                TextProps[type] = p = type.GetProperty("text", typeof(string));
            return p?.GetValue(g, null) as string;
        }

        static bool Marked(Graphic g)
        {
            string s = TextOf(g);
            return s != null && s.IndexOf(Mark, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>Is the level whose thumbnail `shown` draws still one of the builder's? Looked
        /// up a few times a second: the same picture and text objects show every level of the list.</summary>
        bool BuildersMap()
        {
            if (Time.unscaledTime < nextCredit) return creditOk;
            nextCredit = Time.unscaledTime + 0.15f;
            return creditOk = credit != null && credit.isActiveAndEnabled && Marked(credit);
        }

        // --- a builder's map: its picture as sharp as its file ----------------------------------
        // The game shows a level's picture smaller than its file (the user, on 0.9.33: "the
        // thumbnail is quite low-res"; his screenshot against the 1280 x 960 file). While a
        // builder's map is enlarged, the file itself (<level>_Thumbnail.jpg, found under the
        // game's Levels folder by the level's name as the panel shows it) is loaded and drawn
        // in place of the game's copy.
        readonly Dictionary<string, List<string>> pictureFiles = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Texture2D> sharpLoaded = new Dictionary<string, Texture2D>();
        float nextIndex, nextSharp;
        Texture2D sharp;
        bool saidSharp;
        const string Tail = "_Thumbnail.jpg";

        static string Plain(string s) =>
            s == null ? "" : System.Text.RegularExpressions.Regex.Replace(s, "<[^>]*>", "").Trim();

        void IndexPictures()
        {
            if (Time.unscaledTime < nextIndex) return;
            nextIndex = Time.unscaledTime + 30f;
            pictureFiles.Clear();
            string levels = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Zeepkist", "Levels");
            if (!Directory.Exists(levels)) return;
            foreach (var f in Directory.GetFiles(levels, "*" + Tail, SearchOption.AllDirectories))
            {
                string name = System.IO.Path.GetFileName(f);
                name = name.Substring(0, name.Length - Tail.Length);
                if (!pictureFiles.TryGetValue(name, out var list)) pictureFiles[name] = list = new List<string>();
                list.Add(f);
            }
        }

        /// <summary>The picture file of the level the panel shows, loaded; null when it can't be told.</summary>
        Texture2D SharpNow()
        {
            if (credit == null || credit.transform.parent == null) return null;
            IndexPictures();
            List<string> found = null;
            foreach (var g in credit.transform.parent.GetComponentsInChildren<Graphic>(false))
            {
                if (Picture(g) || g == credit) continue;
                string t = Plain(TextOf(g));
                if (t.Length > 0 && pictureFiles.TryGetValue(t, out found)) break;
            }
            if (found == null) return null;
            string file = found[0];
            if (found.Count > 1)
            {
                // Levels of one name in several folders: the folder whose name is on screen (the
                // list's heading).
                var onScreen = new HashSet<string>(FindObjectsOfType<Graphic>().Where(g => g.isActiveAndEnabled && !Picture(g))
                    .Select(g => Plain(TextOf(g))), StringComparer.OrdinalIgnoreCase);
                file = found.FirstOrDefault(f => onScreen.Contains(new DirectoryInfo(f).Parent?.Parent?.Name ?? "")) ?? file;
            }
            if (sharpLoaded.TryGetValue(file, out var tex) && tex != null) return tex;
            tex = new Texture2D(2, 2, TextureFormat.RGB24, false);
            if (!tex.LoadImage(File.ReadAllBytes(file), true)) { Destroy(tex); return null; }
            tex.name = "Couch Party level picture " + System.IO.Path.GetFileName(file);
            sharpLoaded[file] = tex;
            if (!saidSharp && shown is RawImage r0 && r0.texture != null)
            {
                saidSharp = true;
                Plugin.Log.LogInfo($"Builder maps: the game's picture is {r0.texture.width} x {r0.texture.height}; ours, from {file}, {tex.width} x {tex.height}.");
            }
            return tex;
        }

        void Sharpen()
        {
            if (!(shown is RawImage raw)) return;
            // Looked up again when the game has put another picture in (another level), and a few
            // times a second besides.
            bool changed = sharp == null || !ReferenceEquals(raw.texture, sharp);
            if (changed || Time.unscaledTime >= nextSharp)
            {
                nextSharp = Time.unscaledTime + 0.15f;
                sharp = SharpNow();
            }
            if (sharp != null && !ReferenceEquals(raw.texture, sharp)) raw.texture = sharp;
        }

        static bool Picture(Graphic g) => g is Image || g is RawImage;
        static float Area(Graphic g) => g.rectTransform.rect.width * g.rectTransform.rect.height;
        bool saidFound, saidNone;

        /// <summary>The author line of a builder's map among everything on screen, and from it the
        /// level's picture: the biggest picture called "...Thumbnail" (not its holder) under one of
        /// the line's nearest ancestors. Found from the text, not from a guess at where the game
        /// keeps things: the first version looked for the text two levels above the picture and
        /// never found it (the user's screenshot, 2026-11-28: "refuses to be bigger").</summary>
        bool FindBuildersMap(List<Graphic> all)
        {
            credit = all.FirstOrDefault(g => !Picture(g) && Marked(g));
            if (credit == null)
            {
                // Nothing says "track builder": if a level's picture is up all the same, say once
                // what texts are near it, to see why.
                var pic = saidNone ? null : all.FirstOrDefault(g => Picture(g) && g.name == "Level Thumbnail");
                if (pic != null)
                {
                    saidNone = true;
                    Transform root = pic.transform;
                    for (int i = 0; i < 4 && root.parent != null; i++) root = root.parent;
                    var texts = root.GetComponentsInChildren<Graphic>(false).Where(g => !Picture(g))
                        .Select(g => $"{g.GetType().Name} '{g.name}': \"{TextOf(g)}\"").Take(30);
                    Plugin.Log.LogInfo($"Builder maps: picture on '{Path(pic.transform)}', no author line with '{Mark}' on screen. Texts under '{root.name}': " + string.Join("; ", texts));
                }
                return false;
            }
            shown = null;
            Transform up = credit.transform.parent;
            string seen = "";
            for (int i = 0; i < 5 && up != null && shown == null; i++, up = up.parent)
            {
                var pics = up.GetComponentsInChildren<Graphic>(false)
                    .Where(g => Picture(g) && g.name.IndexOf("Thumbnail", StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                seen = string.Join(", ", pics.Select(g => g.name));
                shown = pics.Where(g => g.name.IndexOf("Holder", StringComparison.OrdinalIgnoreCase) < 0)
                    .OrderByDescending(g => g.name == "Level Thumbnail").ThenByDescending(Area).FirstOrDefault();
            }
            if (!saidFound)
            {
                saidFound = true;
                Plugin.Log.LogInfo($"Builder maps: author line on '{Path(credit.transform)}' (\"{TextOf(credit)}\"), picture " +
                                   (shown != null ? $"on '{Path(shown.transform)}'." : $"not found near it (pictures called Thumbnail there: {seen})."));
            }
            creditOk = shown != null;
            nextCredit = Time.unscaledTime + 0.15f;
            return creditOk;
        }

        bool Ours(Graphic g)
        {
            if (g is Image im) return im.sprite != null && ours.Values.Any(s => ReferenceEquals(s, im.sprite));
            if (g is RawImage raw) return raw.texture != null && ours.Values.Any(s => s != null && ReferenceEquals(s.texture, raw.texture));
            return false;
        }

        void LateUpdate()
        {
            if (!enlarged)
            {
                if (yields != false) return;
                if (Time.unscaledTime >= nextLook) { nextLook = Time.unscaledTime + 1f; inLevel = InLevel(); }
                if (inLevel) return;                              // no level browser in a level
            }
            try
            {
                bool wantAdv = (use == null || use.Value) && (big == null || big.Value) && ours.Count > 0;
                bool wantOwn = builder == null || builder.Value;
                int now = 0;
                if (shown != null && shown.isActiveAndEnabled)
                    now = wantAdv && Ours(shown) ? Adventure : wantOwn && BuildersMap() ? Builders : 0;
                if (now == 0 && (wantAdv || wantOwn) && Time.unscaledTime >= nextFind)
                {
                    nextFind = Time.unscaledTime + 0.3f;
                    if (enlarged) Restore();
                    var all = FindObjectsOfType<Graphic>().Where(g => g.isActiveAndEnabled).ToList();
                    shown = wantAdv ? all.Where(g => Picture(g) && Ours(g)).OrderByDescending(Area).FirstOrDefault() : null;
                    if (shown != null) now = Adventure;
                    else if (wantOwn && FindBuildersMap(all)) now = Builders;
                }
                if (now != 0 && enlarged && now != kind) Restore();
                if (now != 0)
                {
                    kind = now;
                    Enlarge();
                    if (kind == Builders && enlarged) Sharpen();
                }
                else if (enlarged) Restore();
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Thumbnails, enlarging: {e.Message}");
                if (kind == Builders) builder.Value = false; else big.Value = false;
            }
        }

        float nextLook;
        bool inLevel;

        static Rect World(RectTransform rt, Vector3[] c)
        {
            rt.GetWorldCorners(c);                       // bottom left, top left, top right, bottom right
            return Rect.MinMaxRect(c[0].x, c[0].y, c[2].x, c[2].y);
        }

        void Enlarge()
        {
            if (!enlarged)
            {
                // The frame: the picture, or the box round it when that is no taller than the
                // picture's own rectangle (a backdrop, a mask). The panel: the first thing above
                // the frame that is at least half as tall again.
                frame = shown.rectTransform;
                float h = World(frame, corners).height;
                while (frame.parent is RectTransform up && World(up, corners).height <= h * 1.05f) frame = up;
                panel = frame.parent as RectTransform;
                while (panel != null && World(panel, corners).height < h * 1.5f) panel = panel.parent as RectTransform;
                if (panel == null) { shown = null; return; }
                aMin = frame.anchorMin; aMax = frame.anchorMax; pivot = frame.pivot;
                pos = frame.anchoredPosition; size = frame.sizeDelta; sibling = frame.GetSiblingIndex();
                layout = frame.GetComponent<LayoutElement>();
                hadLayout = layout != null;
                ignoredBefore = hadLayout && layout.ignoreLayout;
                fitter = shown.GetComponent<AspectRatioFitter>();
                fitterWas = fitter != null && fitter.enabled;
                preserveWas = shown is Image im0 && im0.preserveAspect;

                Rect f = World(frame, corners), p = World(panel, corners);
                float margin = Mathf.Max(0f, f.xMin - p.xMin);
                // A builder's map keeps its author line: a strip for it under the picture.
                bool own = kind == Builders && credit != null;
                Rect c = own ? World(credit.rectTransform, creditCorners) : default;
                float strip = own ? c.height + margin * 0.25f : 0f;
                Rect target = Rect.MinMaxRect(f.xMin, p.yMin + margin + strip, f.xMax, f.yMax);
                if (own ? !describedOwn : !described)
                {
                    if (own) describedOwn = true; else described = true;
                    Plugin.Log.LogInfo($"Adventure thumbnails: enlarging '{Path(frame)}' ({f.width:0} x {f.height:0}) inside '{Path(panel)}' " +
                                       $"({p.width:0} x {p.height:0}) to {target.width:0} x {target.height:0}; picture on '{Path(shown.rectTransform)}' ({shown.GetType().Name}).");
                }
                if (target.height <= f.height * 1.05f) { shown = null; return; }      // nothing to gain

                // Text and pictures under the frame that the stretched frame would lie over: hidden.
                foreach (var g in panel.GetComponentsInChildren<Graphic>(false))
                {
                    if (g == shown || g == credit || !g.enabled || g.transform.IsChildOf(frame) || frame.IsChildOf(g.transform)) continue;
                    Rect r = World(g.rectTransform, corners);
                    // (under a builder's map the strip is cleared too: the personal best showed
                    // there beside the author line, the user's screenshot of 0.9.33)
                    if (r.center.y < f.yMin && r.center.y > (own ? p.yMin : target.yMin) && r.center.x > target.xMin && r.center.x < target.xMax)
                    {
                        g.enabled = false;
                        hidden.Add(g);
                    }
                }
                // Out of any layout group's hands, and in front of its siblings.
                if (layout == null) layout = frame.gameObject.AddComponent<LayoutElement>();
                layout.ignoreLayout = true;
                if (fitter != null) fitter.enabled = false;
                frame.SetAsLastSibling();
                var parent = frame.parent as RectTransform;
                Vector2 bl = parent.InverseTransformPoint(new Vector3(target.xMin, target.yMin, corners[0].z));
                Vector2 tr = parent.InverseTransformPoint(new Vector3(target.xMax, target.yMax, corners[0].z));
                frame.anchorMin = frame.anchorMax = frame.pivot = new Vector2(0.5f, 0.5f);
                frame.sizeDelta = tr - bl;
                frame.anchoredPosition = (bl + tr) / 2f - parent.rect.center;
                if (own)
                {
                    creditPos = credit.rectTransform.position;
                    // To the strip's left end: at the right the medal for the solo time covers it
                    // (the user's screenshot of 0.9.33; the line's text is set to the right of its
                    // own box, so it ends about mid-panel).
                    creditTo = creditPos + new Vector3(f.xMin - c.xMin, p.yMin + (margin + strip) / 2f - c.center.y, 0f);
                    creditMoved = true;
                }
                enlarged = true;
            }
            // (every frame: the game may lay the text out again when it shows another level)
            if (creditMoved && credit != null) credit.rectTransform.position = creditTo;
            // The picture fills the frame, whole and unstretched (set every frame: cheap, and the
            // game may set them again when it shows another level).
            if (shown.rectTransform != frame)
            {
                var rt = shown.rectTransform;
                rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one;
                rt.offsetMin = rt.offsetMax = Vector2.zero;
            }
            if (shown is Image im) im.preserveAspect = true;
        }

        void Restore()
        {
            enlarged = false;
            foreach (var g in hidden) if (g != null) g.enabled = true;
            hidden.Clear();
            if (creditMoved && credit != null) credit.rectTransform.position = creditPos;
            creditMoved = false;
            if (frame == null) return;
            frame.anchorMin = aMin; frame.anchorMax = aMax; frame.pivot = pivot;
            frame.sizeDelta = size; frame.anchoredPosition = pos;
            frame.SetSiblingIndex(sibling);
            if (layout != null)
            {
                if (hadLayout) layout.ignoreLayout = ignoredBefore; else Destroy(layout);
                layout = null;
            }
            if (fitter != null) fitter.enabled = fitterWas;
            if (shown is Image im) im.preserveAspect = preserveWas;
            frame = null;
        }

        static string Path(Transform t)
        {
            var names = new List<string>();
            for (int i = 0; t != null && i < 6; i++, t = t.parent) names.Add(t.name);
            names.Reverse();
            return string.Join("/", names);
        }

        static string Safe(string uid) =>
            new string((uid ?? "").Select(c => char.IsLetterOrDigit(c) && c < 128 || c == '-' || c == '_' ? c : '_').ToArray());

        readonly Queue<KeyValuePair<UnityEngine.Object, string>> waiting = new Queue<KeyValuePair<UnityEngine.Object, string>>();
        int loaded;

        void LoadOne()
        {
            var kv = waiting.Dequeue();
            var lvl = kv.Key;
            if (lvl != null && !(ours.TryGetValue(lvl, out var had) && had != null))
            {
                var tex = new Texture2D(2, 2, TextureFormat.RGB24, false);
                // true: the pixels are handed to the graphics card and not kept in memory as well.
                if (tex.LoadImage(File.ReadAllBytes(System.IO.Path.Combine(dir, kv.Value + ".jpg")), true))
                {
                    tex.name = "Couch Party thumbnail " + kv.Value;
                    var sprite = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f), 100f);
                    sprite.name = tex.name;
                    ours[lvl] = sprite;
                    theirs[lvl] = Access.Get<Sprite>(lvl, "Thumbsprite");
                    Access.Set(lvl, "Thumbsprite", sprite);
                    loaded++;
                }
                else Destroy(tex);
            }
            if (waiting.Count == 0 && loaded > 0)
            {
                Plugin.Log.LogInfo($"Adventure thumbnails: {loaded} set ({ours.Count} levels have their own picture now, pictures in {dir}).");
                loaded = 0;
            }
        }

        void Sweep()
        {
            bool on = use == null || use.Value;
            if (!on)
            {
                foreach (var kv in theirs)
                    if (kv.Key != null && ours.TryGetValue(kv.Key, out var mine) && ReferenceEquals(Access.Get<Sprite>(kv.Key, "Thumbsprite"), mine))
                        Access.Set(kv.Key, "Thumbsprite", kv.Value);
                return;
            }
            if (!Directory.Exists(dir)) { files = 0; return; }
            var have = new HashSet<string>(Directory.GetFiles(dir, "*.jpg").Select(f => System.IO.Path.GetFileNameWithoutExtension(f)),
                                           StringComparer.OrdinalIgnoreCase);
            if (have.Count == 0) { files = 0; return; }
            int matched = 0;
            foreach (var lvl in Resources.FindObjectsOfTypeAll<AdventureLevelScriptableObject>())
            {
                if (lvl == null) continue;
                string key = Safe(Access.Get<string>(lvl, "UID"));
                if (key.Length == 0 || !have.Contains(key)) continue;
                matched++;
                if (!ours.TryGetValue(lvl, out var sprite) || sprite == null)
                {
                    waiting.Enqueue(new KeyValuePair<UnityEngine.Object, string>(lvl, key));   // loaded one a frame
                    continue;
                }
                if (!ReferenceEquals(Access.Get<Sprite>(lvl, "Thumbsprite"), sprite))
                    Access.Set(lvl, "Thumbsprite", sprite);
            }
            // Count the levels found, not the files: several copies of a level share one picture.
            files = Math.Max(matched, 1) <= ours.Count ? ours.Count : matched;
        }
    }
}
