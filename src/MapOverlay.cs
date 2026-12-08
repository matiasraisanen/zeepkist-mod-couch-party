using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace CouchParty
{
    /// <summary>
    /// A map of the level in a corner of the screen while it's being driven (editor test mode and
    /// local games, never online): the road only, seen from above with north (+z) up and coloured
    /// by height like the track builder's previews, start, finish, checkpoints, boosters and loose
    /// obstacles marked, and an arrow per player in that player's colour (the same colours as the
    /// 2D map tool). A crashed player gets an X where they crashed.
    ///
    /// The road is measured once when the level starts: rays straight down over every road piece
    /// (1 m apart, coarser on very big levels), only that piece's own colliders counted, so
    /// scenery never shows. Holes (gaps) stay empty. One map per screen, not per player.
    /// Each point's surface is read the way the wheels read it (Surfaces): grass, sand, ice and
    /// the other off-road paints are drawn in their own colours, road by height. Under start,
    /// finish and checkpoint arches and inside pipes the lowest surface is the one drawn.
    /// Style "3D" (the default) shows the road pieces in 3D instead (Map3D), with each player's
    /// current run as a trail coloured by speed. The minimap is off unless switched on.
    ///
    /// The race view: when the results screen opens after a local race, the track in 3D fills the
    /// results window, slowly circling, with the latest run of each player in the player's colour
    /// (X or E adds the earlier runs made on the level since it was loaded, faded), where cars
    /// rammed each other, the number of attempts and each player's runs, finishes and best time. RT zooms in and LT out, the left stick turns the view (which stops the circling) and the right stick moves it; A or B (the menu's accept and cancel, or their keys) close it; the
    /// results screen doesn't take those presses while it's open.
    /// </summary>
    public class MapOverlay : MonoBehaviour
    {
        static readonly Color32 Low = new Color32(70, 130, 200, 255), High = new Color32(220, 90, 60, 255);
        static readonly Color32 BoosterColour = new Color32(240, 120, 20, 255);
        static readonly Color Panel = new Color(250 / 255f, 250 / 255f, 247 / 255f, 0.9f);
        static readonly Color Ink = new Color(40 / 255f, 40 / 255f, 40 / 255f);
        // The players' colours, as in the 3D viewer (light on the dim panel).
        static readonly Color[] PlayerColours =
        {
            // Strong colours (P1's near-white was hard to see on grey road, the user): yellow, blue,
            // pink, green, purple, orange; the race view's trails also get a dark edge.
            new Color32(0xff, 0xd4, 0x00, 255), new Color32(0x3f, 0xa9, 0xff, 255), new Color32(0xff, 0x4f, 0xa0, 255),
            new Color32(0x4c, 0xe0, 0x6a, 255), new Color32(0xb3, 0x6b, 0xff, 255), new Color32(0xff, 0x8a, 0x1f, 255),
        };
        static readonly HashSet<int> Boosters = new HashSet<int> { 69, 1545, 2256 };
        // Surfaces other than road (by the game's particle type), in their own colours; road
        // (Tarmac, and Wood and Metal, which drive like it) is coloured by height.
        static readonly Dictionary<string, Color32> SurfaceColours = new Dictionary<string, Color32>
        {
            { "Grass", new Color32(105, 165, 75, 255) }, { "Sand", new Color32(220, 195, 135, 255) },
            { "Ice", new Color32(160, 210, 235, 255) }, { "Snow", new Color32(205, 220, 232, 255) },
            { "Mud", new Color32(125, 90, 60, 255) }, { "Soap", new Color32(235, 150, 205, 255) },
            { "Flesh", new Color32(205, 120, 120, 255) },
        };
        const int MaxPixels = 1024;    // the map texture's longer side at most

        ConfigEntry<bool> show;
        ConfigEntry<KeyboardShortcut> toggle;
        ConfigEntry<float> size;
        ConfigEntry<string> corner;
        ConfigEntry<string> style;
        ConfigEntry<float> heading, pitch;
        ConfigEntry<bool> raceView, earlier, ride;
        // Riding along a run (the race view's second way of looking): whose run, where on it
        // (a point number of its trail), how far the camera stands, and edges of the inputs.
        readonly List<object> rideRuns = new List<object>();
        int rideWho;
        float rideIndex, rideDist;
        ConfigEntry<float> turnSpeed;
        // The race view: open, since when, the results screen it covers, and the players' runs.
        bool raceOpen, waitRelease;
        float raceSince, raceZoom = 1f, raceHeading, racePitch;
        bool raceAuto = true;        // circling by itself, until the left stick takes over
        Vector2 racePan;             // the view moved sideways / up, metres
        static readonly Color CrashRed = new Color32(230, 30, 30, 255);
        static readonly Color LeftGreen = new Color32(40, 215, 70, 255);     // left the car by choice (Y)
        Behaviour resultsUi;
        Behaviour navigator;      // the results screen's button navigator, switched off while we're open
        bool navigatorWas;
        // Set by the patches on the results screen (as Couch Party does it).
        internal static Behaviour ResultsOpened;
        /// <summary>The results screen while it is on the screen (ResultsOpened is taken the frame it opens).</summary>
        internal static Behaviour ResultsUp;
        internal static bool ResultsClosed;
        class RunStats { public int Runs, Finished, OnFoot; public float Best = float.MaxValue; public bool Started, Done; }
        readonly SortedDictionary<int, RunStats> stats = new SortedDictionary<int, RunStats>();
        int attempts;        // rounds started on this level (everyone starts together: one attempt)
        bool roundOn;
        bool widthKnown;     // the soapbox has been measured for this map's trails
        readonly Dictionary<int, float> pairHit = new Dictionary<int, float>();   // car-to-car hits: last one per pair of players
        const float MinHitSpeed = 3f;      // m/s between the cars; gentler touches aren't marked (as Couch Party counts them)
        const float HitCooldown = 1f;      // one mark per pair per second
        Map3D map3d;
        float nextLive;
        HashSet<BlockProperties> treeSet = new HashSet<BlockProperties>();   // every tree in the level (hits)
        static readonly Color Panel3D = new Color(43 / 255f, 47 / 255f, 54 / 255f, 0.85f);

        enum Mark { Start, Finish, Checkpoint, Ring, Obstacle, Tree, Gift }

        class Marker
        {
            public Mark Kind;
            public Vector3 Pos;
            public Transform Follow;   // loose obstacles: drawn where they are now (the object the game spawned)
            public float NextLook;     // loose obstacles: when to look for that object again
            public BlockProperties Block;  // which block it is (start, finish, checkpoints, trees, loose obstacles)
            // gifts: which gift, what it is, and whether this player still has to collect it
            public int GiftType = -1, GiftIndex = -1;
            public string Label;
            public bool Missing;
            public Component GiftScript;
            public GameObject GiftObject;     // its gem and beacon in the 3D map
        }

        class Player
        {
            public Vector3? CrashedAt;
            public bool Ejected;              // out by choice (pressed Y), not a crash: a green X
            public List<Rigidbody> Doll;      // the thrown driver's parts, followed for its trace
            public int DollTries;
            public bool OnFoot;               // crossed the line out of the car
        }

        /// <summary>Who asked for each driver's death: the race code (ReadyToReset) when the player
        /// presses Y, the driver's own damage code in a crash (found for Couch Party: eject = caller
        /// 'ReadyToReset.cs', forced, reason Gameplay_Crashed; hard crash = 'DamageCharacterScript.cs',
        /// not forced). The game's slow-car timeout also comes from the race code, with its own
        /// results call first.</summary>
        internal static class Kills
        {
            static readonly Dictionary<object, string> why = new Dictionary<object, string>();
            static readonly HashSet<object> timedOut = new HashSet<object>();

            [HarmonyPatch(typeof(DamageCharacterScript), nameof(DamageCharacterScript.KillCharacter))]
            internal static class PatchKill
            {
                static void Prefix(object __instance, bool forceKill, string caller, DamageCharacterScript.DeathReasonEnum deathReason)
                {
                    try
                    {
                        if (__instance == null || why.ContainsKey(__instance) || Access.Get(__instance, "isdead", false)) return;
                        why[__instance] = $"{caller}|{forceKill}|{deathReason}";
                        Plugin.Log.LogInfo($"Race view: a driver is out: caller '{caller}', forced {forceKill}, reason {deathReason}.");
                    }
                    catch { }
                }
            }

            [HarmonyPatch(typeof(ReadyToReset), nameof(ReadyToReset.SetLocalTimeOutResults))]
            internal static class PatchTimeout
            {
                static void Prefix(object __instance) { try { timedOut.Add(__instance); } catch { } }
            }

            /// <summary>The player left the car by pressing Y (not a crash, not the game's timeout).</summary>
            public static bool Ejected(object player, object character)
            {
                if (character == null || timedOut.Contains(player)) return false;
                return why.TryGetValue(character, out var w) && w.StartsWith("ReadyToReset", StringComparison.OrdinalIgnoreCase)
                       && w.EndsWith("|Gameplay_Crashed");
            }

            public static bool TimedOut(object player) => timedOut.Contains(player);

            public static void Forget(object player, object character)
            {
                if (character != null) why.Remove(character);
                timedOut.Remove(player);
            }
        }

        /// <summary>The thrown driver as the physics has it: every moving rigidbody of the rag doll.
        /// The driver's own script names it (fields found in the game's library: ragdollTransform,
        /// deadRagdoll, ragdollCharacter, character_ragdoll...): the first of those that holds moving
        /// bodies is used, and `from` says which. Failing that, the parts named "Ragdoll ..." near
        /// the one FindDoll picks. Null until the rag doll exists.</summary>
        internal static List<Rigidbody> DollParts(object player, object character, Vector3 near, out string from)
        {
            from = "";
            foreach (var owner in new[] { character, player })
            {
                if (owner == null) continue;
                foreach (var f in owner.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (f.Name.IndexOf("ragdoll", StringComparison.OrdinalIgnoreCase) < 0 || f.Name.IndexOf("fake", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    object v;
                    try { v = f.GetValue(owner); } catch { continue; }
                    Transform t = v as Transform ?? (v as GameObject)?.transform ?? (v as Component)?.transform;
                    if (t == null || !t.gameObject.activeInHierarchy) continue;
                    var bodies = t.GetComponentsInChildren<Rigidbody>(false).Where(r => !r.isKinematic).ToList();
                    if (bodies.Count == 0) continue;
                    from = $"field {owner.GetType().Name}.{f.Name} = '{t.name}'";
                    return bodies;
                }
            }
            var one = FindDoll(player, character, near);
            if (one == null) return null;
            var same = one.root.GetComponentsInChildren<Rigidbody>(false)
                .Where(r => !r.isKinematic && r.name.StartsWith("Ragdoll ", StringComparison.OrdinalIgnoreCase) &&
                            (r.position - one.position).sqrMagnitude < 36f).ToList();
            from = $"parts named Ragdoll under '{one.root.name}'";
            return same.Count > 0 ? same : null;
        }

        /// <summary>The rag doll's centre of mass and its velocity.</summary>
        internal static Vector3 DollCentre(List<Rigidbody> parts, out Vector3 velocity)
        {
            Vector3 p = Vector3.zero, v = Vector3.zero; float m = 0f;
            foreach (var r in parts)
            {
                if (r == null) continue;
                p += r.worldCenterOfMass * r.mass; v += r.velocity * r.mass; m += r.mass;
            }
            velocity = m > 0 ? v / m : Vector3.zero;
            return m > 0 ? p / m : Vector3.zero;
        }

        /// <summary>The thrown driver's body: one of the rag doll's parts, rigidbodies named "Ragdoll
        /// Left Leg", "Ragdoll Right Arm" and so on (seen in drive logs). Under the driver or the
        /// player if they are there, else the nearest in the level, within 25 m of the car. Not
        /// "FakeRagdoll": that one stays with the car (0.9.29 followed it for player 1, twice, and
        /// drew the car's way; the user: "i think the game traces the car after self ejection").</summary>
        internal static Transform FindDoll(object player, object character, Vector3 near)
        {
            bool Is(Rigidbody r) => r != null && !r.isKinematic && r.name.StartsWith("Ragdoll ", StringComparison.OrdinalIgnoreCase);
            int Rank(Rigidbody r)
            {
                string n = r.name.ToLowerInvariant();
                return n.Contains("hip") || n.Contains("pelvis") || n.Contains("spine") || n.Contains("body") || n.Contains("torso") ? 0
                     : n.Contains("leg") ? 1 : 2;
            }
            foreach (var owner in new[] { character as Component, player as Component })
            {
                if (owner == null) continue;
                var mine = owner.GetComponentsInChildren<Rigidbody>(false).Where(Is).OrderBy(Rank).FirstOrDefault();
                if (mine != null) return mine.transform;
            }
            var any = FindObjectsOfType<Rigidbody>().Where(Is)
                .Where(r => (r.position - near).sqrMagnitude < 25f * 25f)
                .OrderBy(Rank).ThenBy(r => (r.position - near).sqrMagnitude).FirstOrDefault();
            return any != null ? any.transform : null;
        }

        // The map being shown: its texture and where it sits in the world.
        Texture2D map;
        float minX, minZ, metresPerPx;
        float minY;
        string mapKey;
        readonly List<Marker> markers = new List<Marker>();
        readonly Dictionary<object, Player> players = new Dictionary<object, Player>();

        object gm;
        bool building;
        float nextScan;
        Texture2D white, arrow, ring, dot, cross, star, heart, burst6, burst8, wheel;
        Texture2D disc, stickRing, pill, trigger, plus;      // the hint bar's controller icons
        readonly HashSet<string> seenMarks = new HashSet<string>();     // which hit marks this level's runs have: the legend names those
        PropertyInfo onlineProp;
        bool onlineLooked;

        public void Bind(ConfigFile config)
        {
            instance = this;
            show = config.Bind("Map", "Show minimap", false, "Show the map in a corner while driving (editor test mode and local games).");
            toggle = config.Bind("Map", "Toggle key", KeyboardShortcut.Empty,
                "Key that shows or hides the minimap. Empty: none.");
            raceView = config.Bind("Race view", "Show after a race", true,
                "After a local race, show the track in 3D over the results with every run of the session, slowly " +
                "circling, until A or B (or Enter / Esc) closes it.");
            earlier = config.Bind("Race view", "Earlier runs", false,
                "Show the earlier runs too, faded, not only the latest. X on a controller or E switches it while the race view is open.");
            ride = config.Bind("Race view", "Ride along cam", false,
                "Which camera the race view opens with. Off: the free cam (left stick turns the view, right stick moves it). " +
                "On: the ride along cam, which looks at a point on a run, marked with a ring: the left stick slides it along the run, " +
                "the right stick looks round it, RT / LT zoom to it, LB / RB take another player's run, the d-pad jumps to the run's marks. " +
                "Y on a controller or Q switches while the race view is open.");
            turnSpeed = config.Bind("Race view", "Turn speed", 6f,
                new ConfigDescription("How fast the race view circles the track, degrees a second.", new AcceptableValueRange<float>(0f, 45f)));
            size = config.Bind("Map", "Size", 0.38f,
                new ConfigDescription("The map's size as a fraction of the screen height.", new AcceptableValueRange<float>(0.15f, 0.9f)));
            corner = config.Bind("Map", "Corner", "TopRight",
                new ConfigDescription("Where on the screen the map sits.",
                    new AcceptableValueList<string>("TopRight", "TopLeft", "BottomRight", "BottomLeft")));
            style = config.Bind("Map", "Style", "3D",
                new ConfigDescription("3D: the road pieces as they look in the game, seen from the south, with each player's " +
                                      "run as a trail coloured by speed. 2D: drawn from above, coloured by height and surface.",
                    new AcceptableValueList<string>("3D", "2D")));
            heading = config.Bind("Map", "3D direction", -40f,
                new ConfigDescription("3D map: where the camera stands, degrees clockwise round the track from the south " +
                                      "(0: from the south, north at the top; -40: from the south-east; 90: from the west).",
                    new AcceptableValueRange<float>(-180f, 180f)));
            pitch = config.Bind("Map", "3D angle", 35f,
                new ConfigDescription("3D map: how steeply the camera looks down at the track, degrees (90: straight down).",
                    new AcceptableValueRange<float>(10f, 89f)));
        }

        bool Is3D => style != null && style.Value == "3D";
        bool Need3D => Is3D && show.Value || raceView.Value;

        /// <summary>The map's box on the screen for a picture of this aspect (width / height).</summary>
        Rect Box(float aspect)
        {
            float box = size.Value * Screen.height, margin = 12f;
            float mw = aspect >= 1 ? box : box * aspect, mh = aspect >= 1 ? box / aspect : box;
            string c = corner.Value ?? "TopRight";
            float rx = c.EndsWith("Left") ? margin : Screen.width - margin - mw;
            float ry = c.StartsWith("Top") ? margin : Screen.height - margin - mh;
            return new Rect(rx, ry, mw, mh);
        }

        void Start()
        {
            white = Solid(4, (x, y) => 1f);
            // An arrow pointing up (north), white so GUI.color tints it; dark edge for contrast.
            arrow = Solid(32, (x, y) =>
            {
                float u = (x + 0.5f) / 32f - 0.5f, v = (y + 0.5f) / 32f;   // v: 0 bottom, 1 tip
                float au = Mathf.Abs(u);
                // a triangle narrowing to the tip, with a notch cut into its back
                return au <= 0.45f * (1f - v) && v >= 0.30f - 0.6f * au ? 1f : 0f;
            });
            ring = Solid(32, (x, y) =>
            {
                float r = new Vector2(x + 0.5f - 16f, y + 0.5f - 16f).magnitude;
                return r <= 15f && r >= 10.5f ? 1f : 0f;
            });
            dot = Solid(16, (x, y) => new Vector2(x + 0.5f - 8f, y + 0.5f - 8f).magnitude <= 7.5f ? 1f : 0f);
            cross = Solid(32, (x, y) =>
            {
                float a = Mathf.Abs(x - y), b = Mathf.Abs(x - (31 - y));
                return (a <= 3.5f || b <= 3.5f) && x >= 2 && x <= 29 ? 1f : 0f;
            });
            // a five-pointed star, point up
            var pts = new Vector2[10];
            for (int i = 0; i < 10; i++)
            {
                float a = Mathf.PI / 2 + i * Mathf.PI / 5, r = i % 2 == 0 ? 15.5f : 6.5f;
                pts[i] = new Vector2(16f + r * Mathf.Cos(a), 16f + r * Mathf.Sin(a));
            }
            star = Solid(32, (x, y) =>
            {
                var q = new Vector2(x + 0.5f, y + 0.5f);
                bool inside = false;
                for (int i = 0, j = 9; i < 10; j = i++)
                    if ((pts[i].y > q.y) != (pts[j].y > q.y) &&
                        q.x < (pts[j].x - pts[i].x) * (q.y - pts[i].y) / (pts[j].y - pts[i].y) + pts[i].x)
                        inside = !inside;
                return inside ? 1f : 0f;
            });
            // The race view's hit marks, for its legend: a heart (a cat), bursts of 6 and 8 points
            // (an obstacle, another car).
            heart = Solid(32, (x, y) =>
            {
                float u = (x + 0.5f - 16f) / 12f, v = (y + 0.5f - 13.5f) / 12f, q = u * u + v * v - 1f;
                return q * q * q - u * u * v * v * v <= 0f ? 1f : 0f;
            });
            Texture2D Burst(int points)
            {
                var b = new Vector2[points * 2];
                for (int i = 0; i < b.Length; i++)
                {
                    float a = Mathf.PI / 2 + i * Mathf.PI / points, r = i % 2 == 0 ? 15.5f : 8.5f;
                    b[i] = new Vector2(16f + r * Mathf.Cos(a), 16f + r * Mathf.Sin(a));
                }
                return Solid(32, (x, y) =>
                {
                    var q = new Vector2(x + 0.5f, y + 0.5f);
                    bool inside = false;
                    for (int i = 0, j = b.Length - 1; i < b.Length; j = i++)
                        if ((b[i].y > q.y) != (b[j].y > q.y) &&
                            q.x < (b[j].x - b[i].x) * (q.y - b[i].y) / (b[j].y - b[i].y) + b[i].x)
                            inside = !inside;
                    return inside ? 1f : 0f;
                });
            }
            burst6 = Burst(6);
            burst8 = Burst(8);
            // A lost wheel, in its own colours (Map3D.Wheel): a wheel's outline in five dashes.
            wheel = Painted(66, (u, v) =>
            {
                float r = Mathf.Sqrt(u * u + v * v) / 0.97f, step = 360f / Map3D.WheelDashes;
                // how far round from the middle of the nearest dash (one is at the bottom)
                float off = Mathf.Abs(Mathf.Repeat(Mathf.Atan2(u, v) * Mathf.Rad2Deg - 180f + step / 2, step) - step / 2);
                if (r >= Map3D.WheelInner && r <= Map3D.WheelOuter && off <= Map3D.WheelDashHalf) return new Color32(230, 232, 237, 255);
                if (r >= Map3D.WheelRimInner && r <= 1f && off <= Map3D.WheelDashHalf + Map3D.WheelRimDeg) return new Color32(20, 20, 26, 255);
                return new Color32(0, 0, 0, 0);
            });
            // The hint bar's controller icons, three texture pixels to one at 1080p (u, v: 0 to 1, v up).
            disc = Shape(48, 48, (u, v) => new Vector2(u - 0.5f, v - 0.5f).magnitude <= 0.5f);
            stickRing = Shape(84, 84, (u, v) => { float r = new Vector2(u - 0.5f, v - 0.5f).magnitude * 28f; return r <= 14f && r >= 12f; });
            // a bumper: a flat pill, 38 x 18
            pill = Shape(114, 54, (u, v) =>
            {
                float px = Mathf.Abs(u - 0.5f) * 38f - (19f - 8f), py = Mathf.Abs(v - 0.5f) * 18f - (9f - 8f);
                return new Vector2(Mathf.Max(px, 0f), Mathf.Max(py, 0f)).magnitude <= 8f;
            });
            // a trigger: 26 x 28, square at the bottom, round at the top
            trigger = Shape(78, 84, (u, v) =>
            {
                float px = (u - 0.5f) * 26f, py = v * 28f;
                return py <= 16f || px * px / (13f * 13f) + (py - 16f) * (py - 16f) / (12f * 12f) <= 1f;
            });
            // a d-pad: a plus, its arms a third of its width
            plus = Shape(84, 84, (u, v) => Mathf.Abs(u - 0.5f) <= 0.16f || Mathf.Abs(v - 0.5f) <= 0.16f);
        }

        /// <summary>A white shape with smooth edges (nine samples a pixel), for GUI.color to tint.</summary>
        static Texture2D Shape(int w, int h, Func<float, float, bool> inside)
        {
            var t = new Texture2D(w, h, TextureFormat.RGBA32, false) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            var px = new Color32[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int n = 0;
                    for (int i = 0; i < 3; i++)
                        for (int j = 0; j < 3; j++)
                            if (inside((x + (i + 0.5f) / 3f) / w, (y + (j + 0.5f) / 3f) / h)) n++;
                    px[y * w + x] = new Color32(255, 255, 255, (byte)(255 * n / 9));
                }
            t.SetPixels32(px);
            t.Apply();
            return t;
        }

        /// <summary>A picture in its own colours, n x n: `at` gives the colour at (u, v), both
        /// -1 to 1 (v up); nine samples a pixel.</summary>
        static Texture2D Painted(int n, Func<float, float, Color> at)
        {
            var t = new Texture2D(n, n, TextureFormat.RGBA32, false) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            var px = new Color[n * n];
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    float r = 0, g = 0, b = 0, a = 0;
                    for (int i = 0; i < 3; i++)
                        for (int j = 0; j < 3; j++)
                        {
                            var c = at((x + (i + 0.5f) / 3f) / n * 2f - 1f, (y + (j + 0.5f) / 3f) / n * 2f - 1f);
                            r += c.r * c.a; g += c.g * c.a; b += c.b * c.a; a += c.a;
                        }
                    px[y * n + x] = a > 0f ? new Color(r / a, g / a, b / a, a / 9f) : new Color(0, 0, 0, 0);
                }
            t.SetPixels(px);
            t.Apply();
            return t;
        }

        static Texture2D Solid(int n, Func<int, int, float> alpha)
        {
            var t = new Texture2D(n, n, TextureFormat.RGBA32, false) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            var px = new Color32[n * n];
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                    px[y * n + x] = new Color32(255, 255, 255, (byte)(255 * Mathf.Clamp01(alpha(x, y))));
            t.SetPixels32(px);
            t.Apply();
            return t;
        }

        void Update()
        {
            try { if (toggle.Value.IsDown()) show.Value = !show.Value; } catch { }
            if (map3d != null && Time.unscaledTime >= nextLive) { nextLive = Time.unscaledTime + 0.1f; Live(); }
            try { Runs(); RaceView(); } catch (Exception e) { Plugin.Log.LogWarning($"Race view: {e.Message}"); CloseRaceView(); }
            if (Time.unscaledTime < nextScan) return;
            nextScan = Time.unscaledTime + 1f;
            try
            {
                var master = UnityEngine.Object.FindObjectOfType<GameMaster>();
                if (!ReferenceEquals(master, gm))
                {
                    gm = master;
                    players.Clear();
                    if (gm != null && !building) StartCoroutine(Build());
                }
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Map: {e.Message}"); }
        }

        /// <summary>The 3D map, ten times a second: each player's trail, and the picture drawn again.</summary>
        void Live()
        {
            try
            {
                if (gm == null || Online()) return;
                var list = Access.List(gm, "PlayersReady");
                if (list == null) return;
                var alive = new List<object>();
                foreach (var pl in list)
                {
                    if (pl == null || (pl is UnityEngine.Object uo && uo == null)) continue;
                    alive.Add(pl);
                    var car = Access.Get<Component>(pl, "cc");
                    var body = car == null ? null : Access.Get<Rigidbody>(car, "rb") ?? car.GetComponent<Rigidbody>() ?? car.GetComponentInParent<Rigidbody>();
                    // Back at the start: the run before is over (it joins the earlier runs); nothing
                    // is added after a crash.
                    if (body == null || !Access.Get(pl, "hasStarted", false)) { map3d.EndRun(pl); continue; }
                    bool dead = Access.Get(Access.Get<object>(pl, "character"), "isdead", false);
                    var contact = body.GetComponent<CarContact>() ?? body.gameObject.AddComponent<CarContact>();
                    contact.Player = pl;
                    contact.Index = Access.Get(pl, "index", 0);
                    contact.Racing = !dead;
                    contact.OnHit = CarHit;
                    if (!widthKnown) { widthKnown = true; map3d.CarWidth = CarWidth(body, car); }
                    // Where the crash happened, noted the moment it does (ten times a second), so the
                    // X ends the trail. Until 0.9.27 it was noted when the map was next drawn: with the
                    // minimap off that is when the race view opens, by which time the wreck had rolled
                    // on (the user's "air mail" crash, 2026-11-28: 328 m further, off the track).
                    if (!this.players.TryGetValue(pl, out var seen)) this.players[pl] = seen = new Player();
                    object character = Access.Get<object>(pl, "character");
                    bool crossed = Access.Get(pl, "actuallyFinished", false);
                    if (dead && !crossed && seen.CrashedAt == null)
                    {
                        seen.CrashedAt = body.position;
                        seen.Ejected = Kills.Ejected(pl, character);
                        seen.Doll = null; seen.DollTries = 0; seen.OnFoot = false;
                    }
                    else if (!dead)
                    {
                        if (seen.CrashedAt != null) Kills.Forget(pl, character);
                        seen.CrashedAt = null; seen.Ejected = false; seen.Doll = null; seen.OnFoot = false;
                    }
                    // Out by choice: the thrown driver is followed, until it lies still or crosses the
                    // line (it can: a run finished on foot counts).
                    if (seen.CrashedAt != null && seen.Ejected && !seen.OnFoot)
                    {
                        if (seen.Doll == null && seen.DollTries++ < 20)
                        {
                            seen.Doll = DollParts(pl, character, body.position, out string dollFrom);
                            if (seen.Doll != null) Plugin.Log.LogInfo($"Race view: player {Access.Get(pl, "index", 0) + 1} left the car; following {seen.Doll.Count} part(s) of the rag doll ({dollFrom}).");
                            else if (seen.DollTries == 20) Plugin.Log.LogInfo($"Race view: player {Access.Get(pl, "index", 0) + 1} left the car, but no rag doll was found to follow.");
                        }
                        if (seen.Doll != null) map3d.TrackFoot(pl, Access.Get(pl, "index", 0), DollCentre(seen.Doll, out _));
                        if (crossed)
                        {
                            seen.OnFoot = true;
                            int who = Access.Get(pl, "index", 0);
                            if (stats.TryGetValue(who, out var rs)) rs.OnFoot++;
                            Plugin.Log.LogInfo($"Race view: player {who + 1} crossed the line on foot.");
                        }
                    }
                    if (!dead) map3d.Track(pl, Access.Get(pl, "index", 0), body.position, body.velocity.magnitude * 3.6f);
                    // The crash X belongs to the run: it fades and hides with its trail later.
                    if (seen.CrashedAt is Vector3 crashAt) map3d.Cross(pl, Access.Get(pl, "index", 0), crashAt, seen.Ejected);
                    Touched(body.position);
                }
                map3d.Keep(alive);
                if (show.Value && Is3D && !raceOpen)
                {
                    var rect = Box(map3d.Aspect);
                    map3d.Render(Mathf.RoundToInt(rect.width), Mathf.RoundToInt(rect.height));
                }
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Map 3D: {e.Message}"); map3d?.Destroy(); map3d = null; }
        }

        /// <summary>Two cars touched (both report it): a mark on the map where it happened, on the
        /// rammer's run. The same rule as Couch Party's car-to-car hits: at least 3 m/s (about
        /// 11 km/h) between them, both still racing, once per pair per second; the rammer is
        /// whoever was moving towards the other car faster just before.</summary>
        void CarHit(CarContact me, Collision c)
        {
            try
            {
                if (map3d == null || c == null || me == null || me.Player == null) return;
                var otherBody = c.rigidbody != null ? c.rigidbody : c.collider != null ? c.collider.attachedRigidbody : null;
                var other = otherBody != null ? otherBody.GetComponent<CarContact>() : null;
                if (other == null && otherBody != null) { ObstacleHit(me, otherBody, c); return; }
                if (other == null || other == me || other.Player == null || other.Index == me.Index) return;
                if (!me.Racing || !other.Racing || c.relativeVelocity.magnitude < MinHitSpeed) return;
                int pair = Mathf.Min(me.Index, other.Index) * 100 + Mathf.Max(me.Index, other.Index);
                if (pairHit.TryGetValue(pair, out float last) && Time.time - last < HitCooldown && Time.time >= last) return;
                pairHit[pair] = Time.time;
                Vector3 a = me.transform.position, b = other.transform.position, dir = (b - a).normalized;
                float towardsOther = Vector3.Dot(me.Before, dir), towardsMe = Vector3.Dot(other.Before, -dir);
                var rammer = towardsOther >= towardsMe ? me : other;
                Vector3 at = c.contactCount > 0 ? c.GetContact(0).point : (a + b) / 2;
                map3d.Hit(rammer.Player, at, other: (rammer == me ? other : me).Player);
                seenMarks.Add("car");
                Plugin.Log.LogInfo($"Race view: player {rammer.Index + 1} rammed player {(rammer == me ? other : me).Index + 1} " +
                                   $"({c.relativeVelocity.magnitude * 3.6f:0} km/h between them).");
            }
            catch { }
        }

        /// <summary>A car lost a wheel while still racing: a wheel's outline on its run, where
        /// it happened. Called by `StatsTracker`, which counts the wheel at the same moment, so
        /// the map and the Wheels lost stat can't disagree (wheels that break off in the crash
        /// itself or after an eject are not counted, and get no mark).</summary>
        /// <param name="player">the game's entry for the player (`PlayersReady`), which the runs are kept by</param>
        internal static void WheelLost(object player, Vector3 at)
        {
            try
            {
                var me = instance;
                if (me == null || me.map3d == null || player == null) return;
                me.map3d.Hit(player, at, wheel: true);
                me.seenMarks.Add("wheel");
            }
            catch { }
        }

        readonly HashSet<Transform> looseLive = new HashSet<Transform>();   // the loose obstacles' objects in play
        float looseLooked = -10f;
        readonly Dictionary<long, float> obstacleHit = new Dictionary<long, float>();   // last mark per player and obstacle

        readonly Dictionary<int, Transform> animalOf = new Dictionary<int, Transform>();   // a body -> its animal (null: not one)
        readonly Dictionary<int, (float t, Vector3 at)> lastCat = new Dictionary<int, (float, Vector3)>();   // a player's last heart

        /// <summary>The car hit a cat (the Cats block's animals; the game's AnimalController and
        /// its kin sit on them, found by their type's name): a pink heart on its run, where it
        /// happened (the user, 2026-12-05). The car still racing, at least 3 m/s between them, once
        /// per cat per second. True if the thing was an animal, marked or not.</summary>
        bool CatHit(CarContact me, Rigidbody thing, Collision c)
        {
            int id = thing.GetInstanceID();
            if (!animalOf.TryGetValue(id, out var animal))
            {
                // The whole cat: the highest thing above this part that carries one of the game's
                // animal components (a cat's parts carry their own: 'Left Hind Leg' of 'Cat(Clone)'
                // and 'CatTop' of 'CatTop' were two "animals" at first, and one hit drew two hearts).
                animal = null;
                for (var t = thing.transform; t != null; t = t.parent)
                    foreach (var comp in t.GetComponents<Component>())
                        if (comp != null && comp.GetType().Name.StartsWith("Animal", StringComparison.Ordinal)) { animal = t; break; }
                if (animalOf.Count > 2000) animalOf.Clear();
                animalOf[id] = animal;
            }
            if (animal == null) return false;
            if (!me.Racing || c.relativeVelocity.magnitude < MinHitSpeed) return true;
            long key = ((long)me.Index << 32) | (uint)animal.GetInstanceID();
            if (obstacleHit.TryGetValue(key, out float last) && Time.time - last < HitCooldown && Time.time >= last) return true;
            obstacleHit[key] = Time.time;
            // ... and in case a cat's parts don't hang under one thing: one heart per player per
            // second within 8 m (the user: "i basically hit it once").
            Vector3 at = c.contactCount > 0 ? c.GetContact(0).point : thing.position;
            if (lastCat.TryGetValue(me.Index, out var was) && Time.time - was.t < HitCooldown && Time.time >= was.t
                && (was.at - at).sqrMagnitude < 64f) return true;
            lastCat[me.Index] = (Time.time, at);
            map3d.Hit(me.Player, at, cat: true);
            seenMarks.Add("cat");
            Plugin.Log.LogInfo($"Race view: player {me.Index + 1} hit a cat ('{thing.name}' of '{animal.name}', {c.relativeVelocity.magnitude * 3.6f:0} km/h between them).");
            return true;
        }

        /// <summary>The car drove into a loose obstacle (one of the map's, as the game has it in
        /// play now: not a wheel that came off, the driver or a cat): a small orange mark on its
        /// run, where it happened; the obstacle itself is drawn where it ended up. At least
        /// 3 m/s between them, the car still racing, once per obstacle per second.</summary>
        void ObstacleHit(CarContact me, Rigidbody thing, Collision c)
        {
            if (CatHit(me, thing, c)) return;
            if (!me.Racing || thing.isKinematic || c.relativeVelocity.magnitude < MinHitSpeed) return;
            bool Known()
            {
                for (var t = thing.transform; t != null; t = t.parent)
                    if (looseLive.Contains(t)) return true;
                return false;
            }
            if (!Known())
            {
                // The game spawns them anew at every restart: look again, at most twice a second.
                if (Time.unscaledTime - looseLooked < 0.5f) return;
                looseLooked = Time.unscaledTime;
                looseLive.Clear();
                foreach (var m in markers)
                    if (m.Kind == Mark.Obstacle)
                        foreach (var t in Map3D.LiveObjects(m.Block)) looseLive.Add(t);
                if (!Known()) return;
            }
            long key = ((long)me.Index << 32) | (uint)thing.GetInstanceID();
            if (obstacleHit.TryGetValue(key, out float last) && Time.time - last < HitCooldown && Time.time >= last) return;
            obstacleHit[key] = Time.time;
            map3d.Hit(me.Player, c.contactCount > 0 ? c.GetContact(0).point : thing.position, obstacle: true);
            seenMarks.Add("obstacle");
            Plugin.Log.LogInfo($"Race view: player {me.Index + 1} hit '{thing.name}' ({c.relativeVelocity.magnitude * 3.6f:0} km/h between them).");
        }

        /// <summary>How wide the soapbox is, metres: across its colliders and wheels, measured along
        /// the car's own sideways axis. 2 m if that gives nothing believable.</summary>
        static float CarWidth(Rigidbody body, Component car)
        {
            try
            {
                float lo = float.MaxValue, hi = float.MinValue;
                void Take(Vector3 world)
                {
                    float x = body.transform.InverseTransformPoint(world).x;
                    lo = Mathf.Min(lo, x); hi = Mathf.Max(hi, x);
                }
                void Box(Transform t, Bounds local)
                {
                    for (int i = 0; i < 8; i++)
                        Take(t.TransformPoint(local.center + Vector3.Scale(local.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1))));
                }
                foreach (var col in body.GetComponentsInChildren<Collider>(false))
                {
                    if (col == null || !col.enabled || col.isTrigger || col.attachedRigidbody != body) continue;
                    if (col is BoxCollider bc) Box(col.transform, new Bounds(bc.center, bc.size));
                    else if (col is SphereCollider sc) Box(col.transform, new Bounds(sc.center, Vector3.one * (2 * sc.radius)));
                    else if (col is CapsuleCollider cc)
                    {
                        var size = Vector3.one * (2 * cc.radius);
                        size[cc.direction] = Mathf.Max(cc.height, 2 * cc.radius);
                        Box(col.transform, new Bounds(cc.center, size));
                    }
                    else if (col is MeshCollider mc && mc.sharedMesh != null) Box(col.transform, mc.sharedMesh.bounds);
                }
                // The wheels (they may be rays, not colliders): where they sit, and a tyre's half width.
                foreach (var wheel in body.GetComponentsInChildren<New_CustomWheel>(false).Concat(car.GetComponentsInChildren<New_CustomWheel>(false)))
                {
                    if (wheel == null) continue;
                    Take(wheel.transform.position + body.transform.right * 0.15f);
                    Take(wheel.transform.position - body.transform.right * 0.15f);
                }
                float w = hi - lo;
                bool ok = w >= 1f && w <= 4f;
                Plugin.Log.LogInfo($"Race view: the soapbox measures {(hi > lo ? w : 0f):0.00} m across{(ok ? "" : ": not believable, 2 m used")}; the trails are that wide.");
                return ok ? w : 2f;
            }
            catch (Exception e) { Plugin.Log.LogInfo($"Race view: the soapbox couldn't be measured ({e.Message}); trails 2 m wide."); return 2f; }
        }

        /// <summary>Each player's runs on this level: started, finished, best time (the game's own
        /// timer). Every frame, so no start or finish is missed.</summary>
        void Runs()
        {
            if (gm == null) return;
            var list = Access.List(gm, "PlayersReady");
            if (list == null) return;
            bool any = false;
            foreach (var pl in list)
            {
                if (pl == null || (pl is UnityEngine.Object uo && uo == null)) continue;
                int index = Access.Get(pl, "index", 0);
                if (!stats.TryGetValue(index, out var st)) stats[index] = st = new RunStats();
                bool started = Access.Get(pl, "hasStarted", false);
                any |= started;
                bool finished = Access.Get(pl, "actuallyFinished", false);
                if (started && !st.Started) { st.Runs++; st.Done = false; }
                st.Started = started;
                if (started && finished && !st.Done)
                {
                    st.Done = true;
                    st.Finished++;
                    float t = Ticker(pl);
                    if (t > 0 && t < st.Best) st.Best = t;
                }
            }
            // An attempt: the round starts (every player's run in it is the same attempt; the
            // players' runs added up said 6 after 3 rounds of two players: the user, 2026-12-05).
            if (any && !roundOn) attempts++;
            roundOn = any;
        }

        static float Ticker(object player)
        {
            try
            {
                var ticker = Access.Get<object>(player, "ticker");
                var m = ticker?.GetType().GetMethod("GetTicker", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                return m?.Invoke(ticker, null) is float f ? f : -1f;
            }
            catch { return -1f; }
        }

        /// <summary>Opens the race view when the results screen opens after a local race (the
        /// patches below tell); closes it on accept or cancel, or when the results screen closes.
        /// While open, its picture is drawn here (every frame, circling).</summary>
        void RaceView()
        {
            if (ResultsClosed) { ResultsClosed = false; ResultsOpened = null; if (raceOpen) CloseRaceView(); }
            if (raceOpen)
            {
                if (gm == null || map3d == null || MenuPressed()) { CloseRaceView(); return; }
                // X (or E): the earlier runs on and off; kept for the next race view.
                bool flip = false;
                try { flip = Input.GetKeyDown(KeyCode.JoystickButton2) || Input.GetKeyDown(KeyCode.E); } catch { }
                if (flip) earlier.Value = !earlier.Value;
                map3d.ShowEarlier = earlier.Value;
                var rect = RaceRect();
                // Y (or Q): the other cam, for this viewing only. Until 2026-12-08 it was kept in the
                // setting, so one look through the ride along cam made every later race view open
                // with it (the user: "the cam did not default to free cam. it should").
                bool swap = false;
                try { swap = Input.GetKeyDown(KeyCode.JoystickButton3) || Input.GetKeyDown(KeyCode.Q); } catch { }
                if (swap) riding = !riding;
                if (riding && RideView(rect)) return;
                map3d.Focus(null);
                // RT zooms in, LT back out (any player's arms-up and brake controls), towards the
                // track's middle; never further out than the whole track, in to 25 m from what the
                // view looks at (8 times closer at most until 0.9.57: on a big map that was still
                // 100 m off; the user: "i cannot zoom close enough").
                raceZoom = Mathf.Clamp(raceZoom * Mathf.Exp(ZoomInput() * 1.5f * Time.unscaledDeltaTime), 1f,
                                       Mathf.Max(8f, map3d.FitDistance / Map3D.NearestView));
                // Left stick turns the view (and stops the circling for good), right stick moves it
                // left / right / up / down (the user, 2026-11-27).
                float dt = Time.unscaledDeltaTime;
                Sticks(out var turn, out var move);
                if (turn != Vector2.zero) raceAuto = false;
                // The camera circles anticlockwise, so the track turns clockwise as seen from above.
                if (raceAuto) raceHeading -= turnSpeed.Value * dt;
                raceHeading -= turn.x * 90f * dt;
                racePitch = Mathf.Clamp(racePitch + turn.y * 45f * dt, 10f, 89f);
                racePan += move * (map3d.ViewDistance * 0.5f * dt);
                racePan = Vector2.ClampMagnitude(racePan, map3d.Radius);
                map3d.Orbit(raceHeading, racePitch, rect.width / Mathf.Max(1f, rect.height), raceZoom, racePan);
                map3d.Render(Mathf.RoundToInt(rect.width), Mathf.RoundToInt(rect.height), raceView: true);
                return;
            }
            if (waitRelease)
            {
                // Hand the results screen its buttons back once the press that closed us is over.
                if (!MenuHeld())
                {
                    waitRelease = false;
                    if (resultsUi != null) resultsUi.enabled = true;
                    if (navigator != null) navigator.enabled = navigatorWas;
                    navigator = null;
                }
                return;
            }
            if (ResultsOpened == null) return;
            var opened = ResultsOpened;
            ResultsOpened = null;
            if (!raceView.Value || map3d == null || gm == null || map3d.Runs == 0 && stats.Count == 0 || Online() || BotDriving()) return;   // not between the runs of a batch
            resultsUi = opened;
            // Which of this level's gifts the player still has to collect (one picked up this
            // run is already counted); seasonal gifts switched off don't show.
            var gifts = MapGifts.Gifts();
            foreach (var m in markers.Where(m => m.Kind == Mark.Gift))
            {
                m.Missing = MapGifts.Unlocked(gifts, m.GiftType, m.GiftIndex) == false &&
                            !(m.GiftScript != null && Access.Get(m.GiftScript, "disabledForHoliday", false));
                if (m.Missing && m.GiftObject == null) m.GiftObject = map3d.AddGift(m.Pos);
                if (m.GiftObject != null) m.GiftObject.SetActive(m.Missing);
            }
            // Where two of this round's cars drove the same line at the same height, the one that
            // did better lies on top: finishers by time, then whoever got furthest.
            var order = new List<(object pl, float time, int length)>();
            foreach (var pl in Access.List(gm, "PlayersReady") ?? new List<object>())
            {
                if (pl == null || (pl is UnityEngine.Object uo && uo == null)) continue;
                float t = Access.Get(pl, "actuallyFinished", false) ? Ticker(pl) : -1f;
                order.Add((pl, t > 0 ? t : float.MaxValue, map3d.Length(pl)));
            }
            map3d.Rank(order.OrderBy(o => o.time).ThenByDescending(o => o.length).Select(o => o.pl).ToList());
            // Riding along: the best run first, at its end, the whole track in view.
            rideRuns.Clear();
            rideRuns.AddRange(order.OrderBy(o => o.time).ThenByDescending(o => o.length).Where(o => o.length > 0).Select(o => o.pl));
            rideWho = 0;
            rideIndex = rideRuns.Count > 0 ? map3d.Length(rideRuns[0]) - 1 : 0;
            rideDist = 0f;
            map3d.ShowEarlier = earlier.Value;
            raceOpen = true;
            riding = ride.Value;        // the cam it opens with: the setting (the free cam unless changed there)
            raceSince = Time.unscaledTime;
            raceZoom = 1f;
            raceHeading = heading.Value;
            racePitch = pitch.Value;
            raceAuto = true;
            racePan = Vector2.zero;
            resultsUi.enabled = false;    // its Update reads accept / retry: not while we're open
            // Its navigator (GenericNavigator, BaseUI.Navigator) moves between Retry and Continue
            // with the stick and presses them: off too (the controller still worked it underneath).
            navigator = Access.Get<Behaviour>(resultsUi, "Navigator");
            if (navigator != null) { navigatorWas = navigator.enabled; navigator.enabled = false; }
        }

        /// <summary>The race view riding along a run (the user, 2026-12-05, on the free view: on a
        /// big map "sometimes i cannot get close enough, but have to rotate to get it"; asked for
        /// "a more intuitive control scheme", the two "togglable by Y"). What it looks at is a
        /// point on a player's latest run, marked with a ring: the left stick slides it along the
        /// run (faster the further the camera stands), LB / RB take another player's run, the right
        /// stick looks round the point (and stops the circling), RT / LT zoom to it (to 25 m), the
        /// d-pad jumps to the run's marks. False if nobody has a run to ride.</summary>
        bool RideView(Rect rect)
        {
            rideRuns.RemoveAll(pl => pl == null || (pl is UnityEngine.Object uo && uo == null) || map3d.Length(pl) == 0);
            if (rideRuns.Count == 0) return false;
            float dt = Time.unscaledDeltaTime;
            float aspect = rect.width / Mathf.Max(1f, rect.height);
            Sticks(out var slide, out var look);
            // Another player's run: LB the one before, RB the next, at about the same place (the user,
            // 2026-12-08: "the stick up is not a good way to change cars. lets use LB/RB").
            bool lb = false, rb = false;
            try { lb = Input.GetKeyDown(KeyCode.JoystickButton4); rb = Input.GetKeyDown(KeyCode.JoystickButton5); } catch { }
            if ((lb || rb) && rideRuns.Count > 1)
            {
                var here = map3d.PointAt(rideRuns[rideWho], rideIndex);
                rideWho = ((rideWho + (rb ? 1 : -1)) % rideRuns.Count + rideRuns.Count) % rideRuns.Count;
                int n = map3d.Length(rideRuns[rideWho]), best = n - 1;
                float bestD = float.MaxValue;
                for (int i = 0; i < n && here != null; i += 3)
                {
                    float d = (map3d.PointAt(rideRuns[rideWho], i).Value - here.Value).sqrMagnitude;
                    if (d < bestD) { bestD = d; best = i; }
                }
                rideIndex = best;
            }
            var who = rideRuns[rideWho];
            int length = map3d.Length(who);
            // Along the run: its points are about a metre apart. Full stick: 0.9 of the camera's distance a second,
            // 20 m/s at least (1.5 and 30 until 1.6.0; the user, 2026-12-08: "a bit too fast").
            if (Mathf.Abs(slide.x) > 0f) rideIndex += slide.x * Mathf.Abs(slide.x) * Mathf.Max(20f, rideDist * 0.9f) * dt;
            // The d-pad: left (or down) the mark before, right (or up) the next one (hits, hearts, the crash X).
            var pad = DPad();
            int step = pad.x != 0 ? (int)pad.x : (int)pad.y;
            bool before = step < 0 && padWas == 0, next = step > 0 && padWas == 0;
            padWas = step;
            if (before || next)
            {
                var marks = map3d.MarksAlong(who);
                if (marks.Count > 0)
                {
                    int to = next ? marks.Where(m => m > rideIndex + 3f).DefaultIfEmpty(marks[0]).First()
                                  : marks.Where(m => m < rideIndex - 3f).DefaultIfEmpty(marks[marks.Count - 1]).Last();
                    rideIndex = to;
                    rideDist = Mathf.Min(rideDist, 90f);       // close enough to see it
                }
            }
            rideIndex = Mathf.Clamp(rideIndex, 0f, length - 1);
            if (look != Vector2.zero) raceAuto = false;
            if (raceAuto) raceHeading -= turnSpeed.Value * dt;
            raceHeading -= look.x * 90f * dt;
            racePitch = Mathf.Clamp(racePitch + look.y * 45f * dt, 10f, 89f);
            map3d.Orbit(raceHeading, racePitch, aspect);            // how far the whole track needs
            if (rideDist <= 0f) rideDist = map3d.FitDistance;
            rideDist = Mathf.Clamp(rideDist * Mathf.Exp(-ZoomInput() * 1.5f * dt), Map3D.NearestView, map3d.FitDistance);
            var point = map3d.PointAt(who, rideIndex);
            if (point == null) return false;
            map3d.Focus(point);
            map3d.OrbitAt(point.Value, raceHeading, racePitch, aspect, rideDist);
            map3d.Render(Mathf.RoundToInt(rect.width), Mathf.RoundToInt(rect.height), raceView: true);
            return true;
        }

        void CloseRaceView()
        {
            if (!raceOpen) return;
            raceOpen = false;
            map3d?.Focus(null);
            waitRelease = true;
            foreach (var m in markers)
                if (m.GiftObject != null) m.GiftObject.SetActive(false);    // the minimap doesn't show gifts
        }

        [HarmonyPatch(typeof(RaceResultsUI), nameof(RaceResultsUI.OnOpen))]
        internal static class PatchResultsOpen
        {
            static void Postfix(RaceResultsUI __instance) { ResultsOpened = __instance; ResultsUp = __instance; }
        }

        [HarmonyPatch(typeof(RaceResultsUI), nameof(RaceResultsUI.OnClose))]
        internal static class PatchResultsClose
        {
            static void Postfix() { ResultsClosed = true; ResultsUp = null; }
        }

        /// <summary>How hard anyone pulls arms-up (RT) minus brake (LT), -1..1.</summary>
        float ZoomInput()
        {
            float zin = 0f, zout = 0f;
            var list = Access.List(gm, "PlayersReady");
            if (list != null)
                foreach (var pl in list)
                {
                    if (pl == null || (pl is UnityEngine.Object uo && uo == null)) continue;
                    var car = Access.Get<Component>(pl, "cc");
                    if (car == null) continue;
                    zin = Mathf.Max(zin, Pull(Access.Get<object>(car, "ArmsUpAction2")));
                    zout = Mathf.Max(zout, Pull(Access.Get<object>(car, "BrakeAction2")));
                }
            return zin - zout;
        }

        /// <summary>The left and right sticks of whichever controller is pushed furthest, each
        /// -1..1 (x right, y up), zero inside the dead zone. Read from the controllers themselves:
        /// the game has no actions for a free camera on the results screen.</summary>
        static readonly HashSet<string> sticksLogged = new HashSet<string>();

        static void Sticks(out Vector2 left, out Vector2 right)
        {
            left = right = Vector2.zero;
            try
            {
                if (!Rewired.ReInput.isReady) return;
                foreach (var j in Rewired.ReInput.controllers.Joysticks)
                {
                    if (j == null || !j.isConnected) continue;
                    var axes = j.Axes;
                    // Once per controller: what its axes are called, for when a stick isn't found.
                    if (sticksLogged.Add(j.name ?? "?"))
                        Plugin.Log.LogInfo($"Race view: controller '{j.name}' axes: " +
                                           string.Join(" | ", axes.Select((a, i) => i + "=" + a.name)));
                    Vector2 l = Vector2.zero, r = Vector2.zero;
                    // The controller's gamepad layout names its two sticks whatever the raw axes
                    // are called (an XInput pad's are just "Axis 0" to "Axis 5": the user's).
                    bool foundL = false, foundR = false;
                    try
                    {
                        foreach (var tpl in j.Templates)
                        {
                            if (tpl == null) continue;
                            foreach (var el in tpl.elements)
                            {
                                if (!(el is Rewired.IControllerTemplateThumbStick stick)) continue;
                                string n = (el.descriptiveName ?? "").ToLowerInvariant();
                                if (n.Contains("left") && !foundL) { l = stick.value; foundL = true; }
                                else if (n.Contains("right") && !foundR) { r = stick.value; foundR = true; }
                            }
                        }
                    }
                    catch { }
                    // No layout: by position, the first four axes (left x, y, right x, y).
                    if (!foundL && axes.Count >= 2) l = new Vector2(axes[0].value, axes[1].value);
                    if (!foundR && axes.Count >= 4) r = new Vector2(axes[2].value, axes[3].value);
                    if (sticksLogged.Add((j.name ?? "?") + "/sticks"))
                        Plugin.Log.LogInfo($"Race view: controller '{j.name}': left stick {(foundL ? "from its layout" : "axes 0, 1")}, right stick {(foundR ? "from its layout" : "axes 2, 3")}.");
                    if (l.magnitude > left.magnitude) left = l;
                    if (r.magnitude > right.magnitude) right = r;
                }
            }
            catch { }
            if (left.magnitude < 0.2f) left = Vector2.zero;
            if (right.magnitude < 0.2f) right = Vector2.zero;
        }

        bool riding;        // the race view is in the ride along cam now (Y switches; every opening starts from the setting)
        int padWas;      // the d-pad's last direction, to act once per press

        /// <summary>The d-pad of whichever controller has it pressed, from the controller's gamepad layout:
        /// x -1 left, 1 right; y -1 down, 1 up.</summary>
        static Vector2 DPad()
        {
            var v = Vector2.zero;
            try
            {
                if (!Rewired.ReInput.isReady) return v;
                foreach (var j in Rewired.ReInput.controllers.Joysticks)
                {
                    if (j == null || !j.isConnected) continue;
                    foreach (var tpl in j.Templates)
                    {
                        if (tpl == null) continue;
                        foreach (var el in tpl.elements)
                        {
                            if (!(el is Rewired.IControllerTemplateDPad pad)) continue;
                            if (pad.left.value) v.x = -1; else if (pad.right.value) v.x = 1;
                            if (pad.down.value) v.y = -1; else if (pad.up.value) v.y = 1;
                        }
                    }
                }
            }
            catch { }
            return v;
        }

        static float Pull(object action)
        {
            if (action == null) return 0f;
            float a = Mathf.Abs(Access.Get(action, "axis", 0f));
            return Access.Get(action, "buttonHeld", false) ? Mathf.Max(a, 1f) : Mathf.Min(a, 1f);
        }

        object MenuInput => resultsUi != null ? Access.Get<object>(resultsUi, "Input") : null;

        static bool Group(object input, string name, string method)
        {
            try
            {
                var g = Access.Get<object>(input, name);
                var m = g?.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                return m != null && m.Invoke(g, null) is bool b && b;
            }
            catch { return false; }
        }

        /// <summary>Accept or cancel pressed this frame (A / B on a controller, their keys), or Enter / Esc.</summary>
        bool MenuPressed()
        {
            if (Time.unscaledTime - raceSince < 0.6f) return false;     // not the press that ended the race
            var input = MenuInput;
            if (Group(input, "AcceptInputAction", "IsAnyDown") || Group(input, "CancelInputAction", "IsAnyDown")) return true;
            try
            {
                return Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.Escape) || Input.GetKeyDown(KeyCode.KeypadEnter) ||
                       Input.GetKeyDown(KeyCode.JoystickButton0) || Input.GetKeyDown(KeyCode.JoystickButton1);
            }
            catch { return false; }
        }

        bool MenuHeld()
        {
            var input = MenuInput;
            if (Group(input, "AcceptInputAction", "IsAny") || Group(input, "CancelInputAction", "IsAny")) return true;
            try
            {
                return Input.GetKey(KeyCode.Return) || Input.GetKey(KeyCode.Escape) || Input.GetKey(KeyCode.KeypadEnter) ||
                       Input.GetKey(KeyCode.JoystickButton0) || Input.GetKey(KeyCode.JoystickButton1);
            }
            catch { return false; }
        }

        /// <summary>Where the race view goes: over the results window (its content panel), or the
        /// middle of the screen if that can't be found.</summary>
        Rect RaceRect()
        {
            try
            {
                var content = resultsUi != null ? Access.Get<RectTransform>(resultsUi, "resultContentRect") : null;
                if (content != null)
                {
                    var canvas = content.GetComponentInParent<Canvas>();
                    var c = canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay ? canvas.worldCamera : null;
                    Rect OnScreen(RectTransform t)
                    {
                        var w = new Vector3[4];
                        t.GetWorldCorners(w);
                        Vector2 a = RectTransformUtility.WorldToScreenPoint(c, w[0]), b = RectTransformUtility.WorldToScreenPoint(c, w[2]);
                        return new Rect(Mathf.Min(a.x, b.x), Screen.height - Mathf.Max(a.y, b.y), Mathf.Abs(b.x - a.x), Mathf.Abs(b.y - a.y));
                    }
                    var r = OnScreen(content);
                    if (r.width > Screen.width * 0.3f && r.height > Screen.height * 0.3f)
                    {
                        // Down over the Retry / Continue bar too: they can't be pressed while the
                        // race view is open, so they shouldn't show (the user).
                        foreach (var name in new[] { "RetryButton", "ContinueButton" })
                            if (Access.Get<Component>(resultsUi, name) is Component btn && btn != null && btn.transform is RectTransform bt)
                            {
                                var br = OnScreen(bt);
                                if (br.width > 0 && br.yMax > r.yMax) r.yMax = br.yMax;
                            }
                        return r;
                    }
                }
            }
            catch { }
            float mw = Screen.width * 0.8f, mh = Screen.height * 0.78f;
            return new Rect((Screen.width - mw) / 2, (Screen.height - mh) / 2, mw, mh);
        }

        readonly Collider[] touching = new Collider[32];

        /// <summary>A tree a car is touching goes on the map: it explains the car's line. Touching =
        /// any of the tree's colliders within 1.8 m of the car's middle: trees are solid all
        /// through, crown included (17 m across), so a car brushing the crown counts, not only
        /// one at the trunk. Trees with collision off can't be hit and never show.</summary>
        void Touched(Vector3 car)
        {
            if (treeSet.Count == 0) return;
            int n = Physics.OverlapSphereNonAlloc(car, 1.8f, touching, ~0, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < n; i++)
            {
                var tree = touching[i] != null ? touching[i].GetComponentInParent<BlockProperties>() : null;
                if (tree == null || !treeSet.Contains(tree) || markers.Any(m => m.Block == tree)) continue;
                markers.Add(new Marker { Kind = Mark.Tree, Pos = tree.transform.position, Block = tree });
                map3d?.Add(tree);
            }
        }

        /// <summary>Online play (connected to a game server): the map stays off.</summary>
        bool Online()
        {
            if (!onlineLooked)
            {
                onlineLooked = true;
                Type[] types;
                try { types = typeof(GameMaster).Assembly.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                var type = types.FirstOrDefault(t => t.Name == "ZeepkistNetwork");
                onlineProp = type?.GetProperty("IsConnectedToGame", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (onlineProp == null) Plugin.Log.LogWarning("Map: ZeepkistNetwork.IsConnectedToGame not found (game update?).");
            }
            try { return onlineProp != null && onlineProp.GetValue(null) is bool b && b; }
            catch { return false; }
        }

        IEnumerator Build()
        {
            building = true;
            var master = gm;
            // Let the level finish spawning: until the number of blocks has stood still for three
            // looks 0.3 s apart (10 s at most). Half a second flat was too short for a level of
            // 4800 blocks ("high side", 2026-12-05: the race view had all the grass, part of the
            // terrain blocks and none of the boulders, 2887 parts of about 4500; the blocks come
            // in the level file's order).
            yield return new WaitForSeconds(0.5f);
            {
                int last = -1, same = 0, looks = 0;
                float t0 = Time.realtimeSinceStartup;
                while (same < 2 && Time.realtimeSinceStartup - t0 < 10f)
                {
                    int now = UnityEngine.Object.FindObjectsOfType<BlockProperties>().Length;
                    same = now == last ? same + 1 : 0;
                    last = now;
                    looks++;
                    if (same < 2) yield return new WaitForSecondsRealtime(0.3f);
                    if (!ReferenceEquals(master, gm)) { building = false; yield break; }
                }
                if (looks > 3)
                    Plugin.Log.LogInfo($"Map: waited {Time.realtimeSinceStartup - t0:0.0} s for the level's blocks to stop coming ({last} in the end" +
                                       (same < 2 ? ", still coming: gave up" : "") + ").");
            }
            List<BlockProperties> blocks = null;
            HashSet<int> roadIds = null, terrainIds = null;
            try
            {
                blocks = UnityEngine.Object.FindObjectsOfType<BlockProperties>().Where(b => b != null && b.gameObject.activeInHierarchy).ToList();
                var list = Resources.FindObjectsOfTypeAll<BlockList>()
                    .OrderByDescending(l => (Access.Get<IList>(l, "blocks"))?.Count ?? 0).FirstOrDefault();
                roadIds = MapPieces.MapPieceIds(list);
                terrainIds = new HashSet<int>(MapPieces.FolderBlockIds(list, "New Terrain"));
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Map: reading the level failed: {e.Message}"); }
            if (blocks == null || roadIds == null || roadIds.Count == 0)
            {
                if (roadIds != null && roadIds.Count == 0) Plugin.Log.LogWarning("Map: no road pieces in the block list.");
                building = false;
                yield break;
            }

            var level = Access.Get<object>(master, "GlobalLevel");
            string key = (Access.Get<string>(level, "UID") ?? "") + "/" + blocks.Count;
            // The same level again (a restart): the map stands. Not when the level was left and
            // loaded anew: its blocks are other objects then, and the map's loose obstacles, which
            // follow the old ones, were gone from the race view (the user, 2026-12-05: "the obstacles
            // disappeared on the after game map again". Until 0.9.54 the count of blocks differed
            // from load to load, read too early, and the map happened to be made anew).
            if (key == mapKey && map != null && (map3d != null && !map3d.Stale || !Need3D)) { building = false; yield break; }
            if (key != mapKey) { stats.Clear(); attempts = 0; roundOn = false; pairHit.Clear(); obstacleHit.Clear(); looseLive.Clear(); seenMarks.Clear(); CloseRaceView(); }

            // What each block is: road to scan, or a marker.
            var road = new List<(BlockProperties b, Collider[] cols, Bounds bounds, bool booster, bool lowest)>();
            var marks = new List<Marker>();
            var trees = new List<BlockProperties>();
            var terrain = new List<BlockProperties>();
            var terrainBounds = new List<Bounds>();
            var loose = new List<BlockProperties>();
            var others = new List<(BlockProperties b, Bounds bounds)>();    // anything else solid: on the road or not?
            foreach (var b in blocks)
            {
                int id = Access.Get(b, "blockID", -1);
                string name = b.gameObject.name;
                // Only parts switched on: a barrier toggled off in the editor is an inactive object.
                var cols = b.GetComponentsInChildren<Collider>(false).Where(c => c != null && c.enabled && !c.isTrigger).ToArray();
                Bounds bounds = cols.Length > 0 ? cols[0].bounds : new Bounds(b.transform.position, Vector3.zero);
                foreach (var c in cols) bounds.Encapsulate(c.bounds);
                bool start = Access.Get(b, "isStart", false), finish = Access.Get(b, "isFinish", false);
                bool checkpoint = Access.Get(b, "isCheckpoint", false);
                bool isRing = name.IndexOf("Ring", StringComparison.OrdinalIgnoreCase) >= 0;
                if (start) marks.Add(new Marker { Kind = Mark.Start, Pos = bounds.center, Block = b });
                else if (finish) marks.Add(new Marker { Kind = Mark.Finish, Pos = bounds.center, Block = b });
                else if (checkpoint) marks.Add(new Marker { Kind = isRing ? Mark.Ring : Mark.Checkpoint, Pos = bounds.center, Block = b });
                if (isRing) continue;       // rings float over the road: a marker, not road
                if (roadIds.Contains(id))
                {
                    // Start, finish and checkpoint arches stand over the road, and a pipe's top
                    // over its floor: for those the lowest surface is the road.
                    bool lowest = start || finish || checkpoint || name.IndexOf("Pipe", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (cols.Length > 0) road.Add((b, cols, bounds, Boosters.Contains(id) || name.IndexOf("Booster", StringComparison.OrdinalIgnoreCase) >= 0, lowest));
                    continue;
                }
                if (Access.Get(b, "isTree", false)) { trees.Add(b); continue; }
                if (terrainIds != null && terrainIds.Contains(id)) { terrain.Add(b); terrainBounds.Add(bounds); continue; }
                // A gift placer (the adventure's collectibles): which gift; whether it's still to
                // be collected is asked when the race view opens.
                var giftScript = b.GetComponentInChildren<CosmeticGiftManager>(true);
                if (giftScript != null)
                {
                    int gt = Access.Get(giftScript, "giftType", -1), gi = Access.Get(giftScript, "giftIndex", -1);
                    var (item, typeName) = MapGifts.Describe(MapGifts.Gifts(), gt, gi);
                    marks.Add(new Marker { Kind = Mark.Gift, Pos = b.transform.position + Vector3.up * 1.5f, GiftType = gt, GiftIndex = gi,
                                           Label = string.IsNullOrEmpty(typeName) ? (string.IsNullOrEmpty(item) ? "gift" : item) : typeName,
                                           GiftScript = giftScript });
                    continue;
                }
                // Loose things on the road (cones, barriers, hay bales, fridges...): they move when hit.
                // In the 3D map their meshes (Map3D follows them); on the flat map a dot.
                // Loose = the game spawns its moving object in play (PlaceDynamicObject), or any of its
                // own bodies moves (until 0.9.50 only the first body found was asked).
                var rb = b.GetComponentsInChildren<Rigidbody>(true).FirstOrDefault(r => r != null && !r.isKinematic);
                var placer = b.GetComponentInChildren<PlaceDynamicObject>(true);
                if (rb != null || placer != null)
                {
                    marks.Add(new Marker { Kind = Mark.Obstacle, Pos = rb != null ? rb.transform.position : placer.transform.position, Block = b });
                    loose.Add(b);
                }
                // Anything else solid and no bigger than a road piece (a hay bale that doesn't move,
                // a concrete block, a sign): an obstacle if it stands on the road, scenery if not.
                else if (cols.Length > 0 && Mathf.Max(bounds.size.x, bounds.size.z) <= 20f) others.Add((b, bounds));
            }
            if (road.Count == 0) { building = false; yield break; }

            // The map's extent and scale.
            Bounds all = road[0].bounds;
            foreach (var r in road) all.Encapsulate(r.bounds);
            float pad = 12f;
            float x0 = Mathf.Floor(all.min.x - pad), z0 = Mathf.Floor(all.min.z - pad);
            float spanX = all.size.x + 2 * pad, spanZ = all.size.z + 2 * pad;
            float step = Mathf.Max(1f, Mathf.Ceil(Mathf.Max(spanX, spanZ) / MaxPixels));
            int w = Mathf.CeilToInt(spanX / step) + 1, h = Mathf.CeilToInt(spanZ / step) + 1;
            var height = new float[w * h];
            var kind = new byte[w * h];      // 0 nothing, 1 road, 2 booster
            var surface = new string[w * h]; // particle type of an off-road surface, else null
            var found = new Dictionary<string, int>();   // what surfaces there are, for the log
            for (int i = 0; i < height.Length; i++) height[i] = float.NegativeInfinity;

            // Rays straight down over each road piece; the highest surface of any piece wins (a
            // road crossing above another is drawn on top).
            int n = 0;
            foreach (var r in road)
            {
                var bb = r.bounds;
                int ix0 = Mathf.Max(0, Mathf.FloorToInt((bb.min.x - x0) / step)), ix1 = Mathf.Min(w - 1, Mathf.CeilToInt((bb.max.x - x0) / step));
                int iz0 = Mathf.Max(0, Mathf.FloorToInt((bb.min.z - z0) / step)), iz1 = Mathf.Min(h - 1, Mathf.CeilToInt((bb.max.z - z0) / step));
                float top = bb.max.y + 1f, bottom = bb.min.y - 1f;
                for (int iz = iz0; iz <= iz1; iz++)
                    for (int ix = ix0; ix <= ix1; ix++)
                    {
                        // The first surface down; for arches and pipes on down to the last one.
                        float from = top, y = float.NaN;
                        RaycastHit pick = default;
                        for (int layer = 0; layer < (r.lowest ? 8 : 1) && from > bottom; layer++)
                        {
                            var ray = new Ray(new Vector3(x0 + ix * step, from, z0 + iz * step), Vector3.down);
                            float best = float.PositiveInfinity;
                            foreach (var c in r.cols)
                                if (c != null && c.Raycast(ray, out var hit, from - bottom) && hit.distance < best) { best = hit.distance; pick = hit; }
                            if (float.IsInfinity(best)) break;
                            y = from - best;
                            from = y - 0.05f;
                        }
                        if (float.IsNaN(y)) continue;
                        int k = iz * w + ix;
                        if (y > height[k])
                        {
                            height[k] = y;
                            kind[k] = (byte)(r.booster ? 2 : 1);
                            var info = Surfaces.At(pick);
                            surface[k] = info.Particle != null && SurfaceColours.ContainsKey(info.Particle) ? info.Particle : null;
                            string what = $"{info.Id} {info.Name} ({info.Particle})";
                            found[what] = found.TryGetValue(what, out int seen) ? seen + 1 : 1;
                        }
                    }
                if (++n % 25 == 0) yield return null;     // spread the rays over frames
                if (!ReferenceEquals(master, gm)) { building = false; yield break; }   // level left meanwhile
            }

            // Colours: height from blue (low) to red (high); edges (next to nothing, or a step of
            // over a metre: barriers) darkened so the road's outline and walls read.
            float ymin = float.PositiveInfinity, ymax = float.NegativeInfinity;
            for (int i = 0; i < height.Length; i++)
                if (kind[i] != 0) { ymin = Mathf.Min(ymin, height[i]); ymax = Mathf.Max(ymax, height[i]); }
            var px = new Color32[w * h];
            for (int iz = 0; iz < h; iz++)
                for (int ix = 0; ix < w; ix++)
                {
                    int k = iz * w + ix;
                    if (kind[k] == 0) { px[k] = new Color32(0, 0, 0, 0); continue; }
                    float y = height[k];
                    Color32 c = kind[k] == 2 ? BoosterColour : Color32.Lerp(Low, High, (y - ymin) / Mathf.Max(ymax - ymin, 0.01f));
                    if (kind[k] == 1 && surface[k] != null) c = Color32.Lerp(SurfaceColours[surface[k]], c, 0.2f);
                    bool edge = false;
                    for (int d = 0; d < 4 && !edge; d++)
                    {
                        int jx = ix + (d == 0 ? 1 : d == 1 ? -1 : 0), jz = iz + (d == 2 ? 1 : d == 3 ? -1 : 0);
                        if (jx < 0 || jz < 0 || jx >= w || jz >= h) { edge = true; break; }
                        int j = jz * w + jx;
                        if (kind[j] == 0 || Mathf.Abs(height[j] - y) > 1f) edge = true;
                    }
                    if (edge) c = Color32.Lerp(c, new Color32(40, 40, 40, 255), 0.55f);
                    px[k] = c;
                }
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            tex.SetPixels32(px);
            tex.Apply();
            if (map != null) Destroy(map);
            map = tex;
            minX = x0; minZ = z0; metresPerPx = step; minY = ymin;
            mapKey = key;
            markers.Clear();
            markers.AddRange(marks);
            // Trees: those standing on the road are obstacles, shown; others only once a car hits
            // one (Live). On the road = a road collider crosses the tree: anywhere along its height
            // at the trunk (its centre or 1 m to a side), or through the crown's core (3 m out);
            // or any part of the tree is where a car drives over the scanned road (a crown
            // hanging over it). The tree models reach 6 m below their pivot (a buried trunk end,
            // for slopes).
            var roadSet = new HashSet<BlockProperties>(road.Select(r => r.b));
            // Terrain touching the road is driven on too (A-04's grass islands between its
            // pedways): trees standing on it are obstacles as well (A-04's giant tulips).
            for (int i = 0; i < terrain.Count; i++)
            {
                var near = terrainBounds[i];
                near.Expand(1f);
                if (road.Any(r => r.b.gameObject.name.IndexOf("Pipe", StringComparison.OrdinalIgnoreCase) < 0 && near.Intersects(r.bounds)))
                    roadSet.Add(terrain[i]);
            }
            var treesOnRoad = new List<BlockProperties>();
            var probe = new Collider[32];
            int t = 0;
            foreach (var tree in trees)
            {
                var foot = tree.transform.position;
                var tc = tree.GetComponentsInChildren<Collider>(false).Where(c => c != null && c.enabled && !c.isTrigger).ToList();
                if (tc.Count == 0) continue;            // collision off: no obstacle
                var tb = tc[0].bounds;
                foreach (var c in tc) tb.Encapsulate(c.bounds);
                float crown = tc.Count > 1 ? tc.Max(c => c.bounds.min.y) : tb.min.y + tb.size.y * 0.55f;
                bool on = false;
                foreach (var d in new[] { new Vector3(0, 0, 0), new Vector3(1, 0, 0), new Vector3(-1, 0, 0), new Vector3(0, 0, 1), new Vector3(0, 0, -1),
                                          new Vector3(3, 0, 0), new Vector3(-3, 0, 0), new Vector3(0, 0, 3), new Vector3(0, 0, -3) })
                {
                    float from = tb.max.y, to = d.sqrMagnitude > 2f ? crown : tb.min.y;
                    foreach (var hit in Physics.RaycastAll(new Vector3(foot.x + d.x, from + 0.5f, foot.z + d.z), Vector3.down, from + 0.5f - to, ~0, QueryTriggerInteraction.Ignore))
                        if (hit.collider != null && hit.collider.GetComponentInParent<BlockProperties>() is BlockProperties hb && roadSet.Contains(hb)) { on = true; break; }
                    if (on) break;
                }
                // Or any part of it (a crown hanging over the road, a trunk at the edge) where a car
                // drives: 0.4-2.4 m above the scanned road surface, every metre or two of road
                // under the tree.
                if (!on)
                {
                    int ix0 = Mathf.Max(0, Mathf.FloorToInt((tb.min.x - x0) / step)), ix1 = Mathf.Min(w - 1, Mathf.CeilToInt((tb.max.x - x0) / step));
                    int iz0 = Mathf.Max(0, Mathf.FloorToInt((tb.min.z - z0) / step)), iz1 = Mathf.Min(h - 1, Mathf.CeilToInt((tb.max.z - z0) / step));
                    int every = step < 2f ? 2 : 1;
                    for (int iz = iz0; iz <= iz1 && !on; iz += every)
                        for (int ix = ix0; ix <= ix1 && !on; ix += every)
                        {
                            int k = iz * w + ix;
                            if (kind[k] == 0 || height[k] + 2.4f < tb.min.y || height[k] > tb.max.y) continue;
                            var p = new Vector3(x0 + ix * step, height[k] + 1.4f, z0 + iz * step);
                            int n2 = Physics.OverlapSphereNonAlloc(p, 1f, probe, ~0, QueryTriggerInteraction.Ignore);
                            for (int i = 0; i < n2 && !on; i++)
                                if (probe[i] != null && probe[i].GetComponentInParent<BlockProperties>() == tree) on = true;
                        }
                }
                if (on)
                {
                    treesOnRoad.Add(tree);
                    markers.Add(new Marker { Kind = Mark.Tree, Pos = foot, Block = tree });
                }
                if (++t % 20 == 0)
                {
                    yield return null;      // spread over frames (A-01 has 258 trees)
                    if (!ReferenceEquals(master, gm)) { building = false; yield break; }
                }
            }
            treeSet = new HashSet<BlockProperties>(trees);
            if (trees.Count > 0) Plugin.Log.LogInfo($"Map: {trees.Count} trees, {treesOnRoad.Count} on the road.");
            // Other solid things: on the road if any part of one is where a car drives, 0.4-2.4 m
            // above the scanned road, as for the trees' crowns (the user, 2026-12-05: the race view
            // "does not seem to show hay bales (and other obstacles?)").
            int onRoad = 0;
            var onRoadKinds = new Dictionary<string, int>();
            t = 0;
            foreach (var (ob, obb) in others)
            {
                if (ob == null) continue;
                int ix0 = Mathf.Max(0, Mathf.FloorToInt((obb.min.x - x0) / step)), ix1 = Mathf.Min(w - 1, Mathf.CeilToInt((obb.max.x - x0) / step));
                int iz0 = Mathf.Max(0, Mathf.FloorToInt((obb.min.z - z0) / step)), iz1 = Mathf.Min(h - 1, Mathf.CeilToInt((obb.max.z - z0) / step));
                bool on = false;
                for (int iz = iz0; iz <= iz1 && !on; iz++)
                    for (int ix = ix0; ix <= ix1 && !on; ix++)
                    {
                        int k = iz * w + ix;
                        if (kind[k] == 0 || height[k] + 2.4f < obb.min.y || height[k] + 0.4f > obb.max.y) continue;
                        var p = new Vector3(x0 + ix * step, height[k] + 1.4f, z0 + iz * step);
                        int n2 = Physics.OverlapSphereNonAlloc(p, 1f, probe, ~0, QueryTriggerInteraction.Ignore);
                        for (int i = 0; i < n2 && !on; i++)
                            if (probe[i] != null && probe[i].GetComponentInParent<BlockProperties>() == ob) on = true;
                    }
                if (on)
                {
                    treesOnRoad.Add(ob);        // drawn like a tree on the road: a copy that stays put
                    onRoad++;
                    string what = ob.gameObject.name.Replace("(Clone)", "").Trim();
                    onRoadKinds[what] = onRoadKinds.TryGetValue(what, out int had) ? had + 1 : 1;
                }
                if (++t % 40 == 0)
                {
                    yield return null;
                    if (!ReferenceEquals(master, gm)) { building = false; yield break; }
                }
            }
            Plugin.Log.LogInfo($"Map: {loose.Count} loose obstacles; {others.Count} other solid things, {onRoad} standing on the road" +
                               (onRoad > 0 ? ": " + string.Join(", ", onRoadKinds.OrderByDescending(x => x.Value).Take(12).Select(x => $"{x.Value} x {x.Key}")) : "") + ".");
            // The 3D map: copies of the road pieces' meshes (see Map3D).
            map3d?.Destroy();
            map3d = null;
            widthKnown = false;
            if (Need3D)
            {
                Map3D.PlayerColours = PlayerColours;
                try
                {
                    map3d = Map3D.Build(road.Select(r => (r.b, r.b.gameObject.name.IndexOf("Pipe", StringComparison.OrdinalIgnoreCase) >= 0)),
                                        heading.Value, pitch.Value, treesOnRoad, terrain, loose);
                }
                catch (Exception e) { Plugin.Log.LogWarning($"Map 3D: {e.Message}"); }
            }
            Plugin.Log.LogInfo($"Map: {road.Count} road pieces, {w}x{h} px at {step} m, {marks.Count} markers. Surfaces (material ID, name, type: pixels): " +
                               string.Join("; ", found.OrderByDescending(f => f.Value).Select(f => $"{f.Key}: {f.Value}")));
            building = false;
        }

        GUIStyle title, line, barText, barName, barKey;

        void OnGUI()
        {
            // In front of other mods' screens: Couch Party draws its own results over the same
            // panel at the default depth, and drew over the race view (the user). Closing the
            // race view (A / B) shows theirs.
            GUI.depth = -10;
            if (Event.current.type != EventType.Repaint) return;
            if (map == null || gm == null || Online()) return;
            var players = Access.List(gm, "PlayersReady");
            if (players == null) return;
            if (raceOpen && map3d != null) { DrawRaceView(players); return; }
            if (show == null || !show.Value || players.Count == 0) return;

            // The panel: the map fitted into a square of `size` x screen height, in its corner.
            bool in3d = Is3D && map3d != null && map3d.Mini != null;
            var rect = Box(in3d ? map3d.Aspect : map.width / (float)map.height);
            var old = GUI.color;
            GUI.color = in3d ? Panel3D : Panel;
            GUI.DrawTexture(new Rect(rect.x - 6, rect.y - 6, rect.width + 12, rect.height + 12), white);
            GUI.color = Color.white;
            // The 3D picture drawn as it is (opaque): the game's shaders don't all write a usable alpha.
            if (in3d) GUI.DrawTexture(rect, map3d.Mini, ScaleMode.StretchToFill, false);
            else GUI.DrawTexture(rect, map);
            float scale = rect.width / (map.width * metresPerPx);
            Vector2 S(Vector3 p)
            {
                if (!in3d) return new Vector2(rect.x + (p.x - minX) * scale, rect.yMax - (p.z - minZ) * scale);
                var v = map3d.Project(p);
                return new Vector2(rect.x + v.x * rect.width, rect.yMax - v.y * rect.height);
            }
            DrawMarks(rect, S, players, !in3d);
            GUI.color = old;
        }

        /// <summary>The race view: the results window's area filled with the track in 3D, circling
        /// slowly, every run of the session on it, the players' runs and best times, how to close.</summary>
        void DrawRaceView(IList players)
        {
            GUI.depth = -100;     // over the results and other mods' overlays
            var rect = RaceRect();
            float k = Screen.height / 1080f;
            var old = GUI.color;
            GUI.color = Panel3D;
            GUI.DrawTexture(new Rect(rect.x - 8 * k, rect.y - 8 * k, rect.width + 16 * k, rect.height + 16 * k), white);
            GUI.color = Color.white;
            if (map3d.Big != null) GUI.DrawTexture(rect, map3d.Big, ScaleMode.StretchToFill, false);
            Vector2 S(Vector3 p)
            {
                var v = map3d.Project(p, raceView: true);
                if (v.z < 0) return new Vector2(-9999, -9999);
                return new Vector2(rect.x + v.x * rect.width, rect.yMax - v.y * rect.height);
            }
            DrawMarks(rect, S, players, false, k);

            // Who drove what: a line per player in their colour.
            if (title == null)
            {
                title = new GUIStyle(GUI.skin.label) { fontStyle = FontStyle.Bold };
                line = new GUIStyle(GUI.skin.label);
            }
            title.fontSize = Mathf.RoundToInt(28 * k);
            line.fontSize = Mathf.RoundToInt(20 * k);
            float x = rect.x + 20 * k, y = rect.y + 16 * k;
            GUI.color = new Color(0.9f, 0.91f, 0.93f);
            GUI.Label(new Rect(x, y, rect.width, 40 * k), $"Attempts: {Mathf.Max(1, attempts)}", title);
            y += 42 * k;
            foreach (var kv in stats)
            {
                if (kv.Value.Runs == 0) continue;
                var st = kv.Value;
                GUI.color = PlayerColours[Mathf.Abs(kv.Key) % PlayerColours.Length];
                GUI.DrawTexture(new Rect(x, y + 8 * k, 26 * k, 12 * k), white);
                GUI.color = new Color(0.9f, 0.91f, 0.93f);
                string best = st.Best < float.MaxValue ? $", best {FormatTime(st.Best)}" : "";
                GUI.Label(new Rect(x + 36 * k, y, rect.width, 30 * k),
                          $"{PlayerName(kv.Key)}: {st.Runs} run{(st.Runs == 1 ? "" : "s")}, {st.Finished} finished{(st.OnFoot > 0 ? $" ({st.OnFoot} on foot)" : "")}{best}", line);
                y += 30 * k;
            }
            // The gifts on this level the player hasn't collected yet (gold stars on the map).
            var missing = markers.Where(m => m.Kind == Mark.Gift && m.Missing).Select(m => m.Label).ToList();
            if (missing.Count > 0)
            {
                y += 8 * k;
                GUI.color = new Color32(255, 200, 60, 255);
                GUI.DrawTexture(new Rect(x + 2 * k, y + 3 * k, 22 * k, 22 * k), star);
                GUI.color = new Color(0.9f, 0.91f, 0.93f);
                GUI.Label(new Rect(x + 36 * k, y, rect.width - 56 * k, 30 * k),
                          $"{missing.Count} gift{(missing.Count == 1 ? "" : "s")} still to collect: {string.Join(", ", missing)}", line);
            }
            // What the marks on the runs mean (the user, 2026-12-05: "let's also give the after game
            // map a legend for the different hit indicators"): bottom left, only the kinds this
            // level's runs have.
            {
                var legend = new List<(Texture2D tex, Color col, string text)>();
                if (stats.Values.Any(st => st.Runs > st.Finished)) legend.Add((cross, new Color32(232, 48, 58, 255), "crashed"));
                if (seenMarks.Contains("car")) legend.Add((burst8, Color.white, "rammed another car"));
                if (seenMarks.Contains("obstacle")) legend.Add((burst6, new Color32(255, 140, 30, 255), "hit an obstacle"));
                if (seenMarks.Contains("cat")) legend.Add((heart, new Color32(255, 105, 180, 255), "petted a cat"));
                if (seenMarks.Contains("wheel")) legend.Add((wheel, Color.white, "lost a wheel"));
                float ly = rect.yMax - (BarHeight + 10) * k - legend.Count * 28 * k;      // above the hint bar
                if (legend.Count > 0)
                {
                    // A see-through grey panel behind the lines (the user, 2026-12-08: over grass or a
                    // pale road they were hard to read), as wide as the longest line.
                    float widest = 0f;
                    foreach (var l in legend) widest = Mathf.Max(widest, line.CalcSize(new GUIContent(l.text)).x);
                    GUI.color = LegendBack;
                    GUI.DrawTexture(new Rect(x - 8 * k, ly - 6 * k, widest + 58 * k, legend.Count * 28 * k + 12 * k), white);
                }
                foreach (var (tex, col, text) in legend)
                {
                    GUI.color = col;
                    GUI.DrawTexture(new Rect(x + 2 * k, ly + 3 * k, 22 * k, 22 * k), tex);
                    GUI.color = new Color(0.9f, 0.91f, 0.93f);
                    GUI.Label(new Rect(x + 36 * k, ly, rect.width / 2, 30 * k), text, line);
                    ly += 28 * k;
                }
            }
            DrawHintBar(rect, k);
            GUI.color = old;
        }

        const float BarHeight = 46f;     // the hint bar, at 1080p

        enum Key { StickL, StickR, TriggerL, TriggerR, BumperL, BumperR, DPad, Top, Left, Bottom }

        static readonly Color LegendBack = new Color32(27, 30, 35, 190);     // the hint bar's grey, see-through
        static readonly Color BarBack = new Color32(27, 30, 35, 255), KeyGrey = new Color32(201, 206, 214, 255),
                              KeyDim = new Color32(91, 98, 109, 255), KeyInk = new Color32(22, 24, 28, 255),
                              BarInk = new Color32(180, 188, 199, 255), TextInk = new Color(0.9f, 0.91f, 0.93f);

        static float KeyWidth(Key key)
        {
            switch (key)
            {
                case Key.TriggerL: case Key.TriggerR: return 26f;
                case Key.BumperL: case Key.BumperR: return 38f;
                case Key.Top: case Key.Left: case Key.Bottom: return 30f;
                default: return 28f;
            }
        }

        /// <summary>The bar along the race view's bottom: which cam this is (and whose run the ring rides on) on the left,
        /// what the controller does on the right. Icons, no letters of one brand (the user, 2026-12-08: no keyboard hints,
        /// "can we use icons", and a friend's pad has the Nintendo layout, where A / B and X / Y swap places): the face
        /// buttons are four dots with the one meant lit, bumpers are flat and triggers tall, both just L / R. The keys still
        /// work (Q, E, Enter / Esc); they are in the README.</summary>
        void DrawHintBar(Rect rect, float k)
        {
            if (barText == null)
            {
                var none = new RectOffset(0, 0, 0, 0);
                barText = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleLeft, wordWrap = false, padding = none, margin = none, clipping = TextClipping.Overflow };
                barName = new GUIStyle(barText) { fontStyle = FontStyle.Bold };
                barKey = new GUIStyle(barText) { fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
            }
            bool riding = this.riding && rideRuns.Count > 0;
            var hints = new List<(Key[] keys, string text)>();
            hints.Add((new[] { Key.StickL }, riding ? "Along the run" : "Turn"));
            hints.Add((new[] { Key.StickR }, riding ? "Look" : "Move"));
            hints.Add((new[] { Key.TriggerL, Key.TriggerR }, "Zoom"));
            if (riding && rideRuns.Count > 1) hints.Add((new[] { Key.BumperL, Key.BumperR }, "Other player"));
            if (riding) hints.Add((new[] { Key.DPad }, "Marks"));
            if (riding) hints.Add((new[] { Key.Top }, "Free cam"));
            else if (rideRuns.Count > 0) hints.Add((new[] { Key.Top }, "Ride along cam"));
            hints.Add((new[] { Key.Left }, earlier.Value ? "Latest run only" : "Earlier runs"));
            hints.Add((new[] { Key.Bottom }, "Close"));
            string cam = riding ? "Ride along cam" : "Free cam", rider = null;
            int riderIndex = 0;
            if (riding)
            {
                riderIndex = Access.Get(rideRuns[Mathf.Clamp(rideWho, 0, rideRuns.Count - 1)], "index", 0);
                rider = PlayerName(riderIndex);
            }

            // Everything at one size u; smaller than k if the bar is too narrow for it (four players, a narrow window).
            float Width(float u)
            {
                barText.fontSize = Mathf.RoundToInt(18 * u);
                barName.fontSize = Mathf.RoundToInt(20 * u);
                float w = 20 * u + barName.CalcSize(new GUIContent(cam)).x;
                if (rider != null) w += (16 + 26 + 10) * u + barText.CalcSize(new GUIContent(rider)).x * 20f / 18f;
                w += 30 * u;
                foreach (var (keys, text) in hints)
                    w += keys.Sum(q => KeyWidth(q)) * u + (keys.Length - 1) * 4 * u + 8 * u + barText.CalcSize(new GUIContent(text)).x + 22 * u;
                return w;
            }
            float size = k, need = Width(k);
            if (need > rect.width) { size = Mathf.Max(0.55f * k, k * rect.width / need * 0.98f); Width(size); }
            barKey.fontSize = Mathf.RoundToInt(13 * size);

            var bar = new Rect(rect.x, rect.yMax - BarHeight * k, rect.width, BarHeight * k);
            GUI.color = BarBack;
            GUI.DrawTexture(bar, white);
            float cy = bar.y + bar.height / 2f;

            // Left: the cam, and whose run.
            float x = bar.x + 20 * size;
            float w0 = barName.CalcSize(new GUIContent(cam)).x;
            GUI.color = TextInk;
            GUI.Label(new Rect(x, bar.y, w0, bar.height), cam, barName);
            x += w0 + 16 * size;
            if (rider != null)
            {
                GUI.color = PlayerColours[Mathf.Abs(riderIndex) % PlayerColours.Length];
                GUI.DrawTexture(new Rect(x, cy - 6 * size, 26 * size, 12 * size), white);
                GUI.color = TextInk;
                barText.fontSize = Mathf.RoundToInt(20 * size);
                GUI.Label(new Rect(x + 36 * size, bar.y, rect.width, bar.height), rider, barText);
                barText.fontSize = Mathf.RoundToInt(18 * size);
            }

            // Right: the hints, from the right edge.
            x = bar.xMax - 20 * size;
            for (int i = hints.Count - 1; i >= 0; i--)
            {
                var (keys, text) = hints[i];
                float tw = barText.CalcSize(new GUIContent(text)).x;
                x -= tw;
                GUI.color = BarInk;
                GUI.Label(new Rect(x, bar.y, tw, bar.height), text, barText);
                x -= 8 * size;
                for (int j = keys.Length - 1; j >= 0; j--)
                {
                    x -= KeyWidth(keys[j]) * size;
                    DrawKey(keys[j], x, cy, size);
                    x -= 4 * size;
                }
                x -= 18 * size;
            }
        }

        /// <summary>One controller icon, its left edge at x, centred on cy.</summary>
        void DrawKey(Key key, float x, float cy, float u)
        {
            void Letter(string t, Rect r) { GUI.color = KeyInk; GUI.Label(r, t, barKey); }
            switch (key)
            {
                case Key.StickL: case Key.StickR:
                {
                    GUI.color = KeyGrey;
                    GUI.DrawTexture(new Rect(x, cy - 14 * u, 28 * u, 28 * u), stickRing);
                    var cap = new Rect(x + 5 * u, cy - 9 * u, 18 * u, 18 * u);
                    GUI.DrawTexture(cap, disc);
                    Letter(key == Key.StickL ? "L" : "R", cap);
                    break;
                }
                case Key.TriggerL: case Key.TriggerR:
                {
                    GUI.color = KeyGrey;
                    GUI.DrawTexture(new Rect(x, cy - 14 * u, 26 * u, 28 * u), trigger);
                    Letter(key == Key.TriggerL ? "L" : "R", new Rect(x, cy - 6 * u, 26 * u, 20 * u));
                    break;
                }
                case Key.BumperL: case Key.BumperR:
                {
                    var r = new Rect(x, cy - 9 * u, 38 * u, 18 * u);
                    GUI.color = KeyGrey;
                    GUI.DrawTexture(r, pill);
                    Letter(key == Key.BumperL ? "L" : "R", r);
                    break;
                }
                case Key.DPad:
                    GUI.color = KeyGrey;
                    GUI.DrawTexture(new Rect(x, cy - 14 * u, 28 * u, 28 * u), plus);
                    break;
                default:
                {
                    // The four face buttons where they sit, the one meant lit.
                    float cx = x + 15 * u;
                    void Dot(float dx, float dy, bool on)
                    {
                        float r = (on ? 5.6f : 4.6f) * u;
                        GUI.color = on ? Color.white : KeyDim;
                        GUI.DrawTexture(new Rect(cx + dx * u - r, cy + dy * u - r, 2 * r, 2 * r), disc);
                    }
                    Dot(0, -8.5f, key == Key.Top);
                    Dot(-8.5f, 0, key == Key.Left);
                    Dot(8.5f, 0, false);
                    Dot(0, 8.5f, key == Key.Bottom);
                    break;
                }
            }
        }

        /// <summary>A player's name: their profile's, else "P1", "P2"...</summary>
        static string PlayerName(int index)
        {
            try
            {
                string name = Store.GetSlotProfile(index)?.Name;
                if (!string.IsNullOrWhiteSpace(name)) return name;
            }
            catch { }
            return $"P{index + 1}";
        }

        static PropertyInfo botDriving;
        static bool botLooked;

        /// <summary>The Cartographer (the track builder's mod, if installed) is driving the cars from its queue of
        /// tapes and routes: no race view between those runs. Its InputTape.Driving, read by reflection.</summary>
        static bool BotDriving()
        {
            try
            {
                if (!botLooked)
                {
                    botLooked = true;
                    botDriving = AppDomain.CurrentDomain.GetAssemblies()
                        .Select(x => x.GetType("Cartographer.InputTape", false)).FirstOrDefault(t => t != null)
                        ?.GetProperty("Driving", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                }
                return botDriving != null && (bool)botDriving.GetValue(null);
            }
            catch { return false; }
        }

        /// <summary>The race view is switched on here. The Cartographer reads this (by reflection) and leaves
        /// its own race view and map alone, so the two never show together.</summary>
        internal static bool RaceViewOn => instance != null && instance.raceView != null && instance.raceView.Value;
        static MapOverlay instance;

        static string FormatTime(float t)
        {
            int m = (int)(t / 60);
            return m > 0 ? $"{m}:{t - 60 * m:00.000}" : $"{t:0.000} s";
        }

        /// <summary>Start, finish, checkpoints, loose obstacles and trees (2D only), and each player: an
        /// arrow along their heading, an X where they crashed. Nothing outside the box.</summary>
        void DrawMarks(Rect rect, Func<Vector3, Vector2> S, IList players, bool flat, float k = 1f)
        {
            foreach (var m in markers)
            {
                Vector3 p = m.Pos;
                if (m.Kind == Mark.Obstacle && (m.Follow == null || !m.Follow.gameObject.activeInHierarchy) && Time.unscaledTime >= m.NextLook)
                {
                    m.NextLook = Time.unscaledTime + 0.5f;
                    m.Follow = Map3D.LiveObjects(m.Block).FirstOrDefault();
                }
                if (m.Follow != null)
                {
                    p = m.Follow.position;
                    if (p.y < minY - 30f) continue;      // fell off the map
                }
                Vector2 s = S(p);
                if (!rect.Contains(s)) continue;     // outside the map's box: not drawn
                // In the 3D pictures a marker behind a piece of the track is hidden, like the cars'
                // arrows (the user, 2026-12-05: the checkpoint and finish marks "get drawn through
                // the other track parts"); its own arch doesn't hide it.
                if (!flat && map3d != null && m.Kind != Mark.Gift && map3d.Hidden(p, raceOpen, m.Block)) continue;
                switch (m.Kind)
                {
                    case Mark.Start: Icon(dot, s, 12 * k, new Color32(40, 160, 70, 255)); break;
                    case Mark.Finish:
                        Icon(white, s, 12 * k, Ink);
                        Icon(white, s + new Vector2(-3, -3) * k, 6 * k, Color.white);
                        Icon(white, s + new Vector2(3, 3) * k, 6 * k, Color.white);
                        break;
                    case Mark.Checkpoint: Icon(ring, s, 14 * k, new Color32(30, 200, 90, 255)); break;
                    case Mark.Ring: Icon(ring, s, 16 * k, new Color32(30, 200, 90, 255)); break;
                    // In 3D the obstacle itself is drawn (and hides behind the track); a dot only on
                    // the flat map, or for one the 3D map couldn't copy.
                    case Mark.Obstacle: if (flat || map3d == null || !map3d.Draws(m.Block)) Icon(dot, s, 6 * k, new Color32(240, 150, 40, 255)); break;
                    case Mark.Tree: if (flat) Icon(dot, s, 9 * k, new Color32(48, 148, 14, 255)); break;
                    case Mark.Gift: break;      // drawn in the 3D map itself (gem and beacon), race view only
                }
            }

            var alive = new HashSet<object>();
            foreach (var pl in players)
            {
                if (pl == null || (pl is UnityEngine.Object uo && uo == null)) continue;
                alive.Add(pl);
                if (!this.players.TryGetValue(pl, out var st)) this.players[pl] = st = new Player();
                int index = Access.Get(pl, "index", 0);
                Color col = PlayerColours[Mathf.Abs(index) % PlayerColours.Length];
                var car = Access.Get<Component>(pl, "cc");
                if (car == null) continue;
                var body = Access.Get<Rigidbody>(car, "rb") ?? car.GetComponent<Rigidbody>() ?? car.GetComponentInParent<Rigidbody>();
                Transform t = body != null ? body.transform : car.transform;
                // The game marks the rider dead at the finish too: an X only for a crash.
                bool dead = Access.Get(Access.Get<object>(pl, "character"), "isdead", false) &&
                            !Access.Get(pl, "actuallyFinished", false);
                if (dead && st.CrashedAt == null) st.CrashedAt = t.position;
                // The X stays when the thrown driver goes on to cross the line: only a new run clears it.
                if (!Access.Get(Access.Get<object>(pl, "character"), "isdead", false)) st.CrashedAt = null;
                // The cross is red whoever crashed (the user, 2026-11-27).
                // In the race view it grows with the zoom, as the track does (the user, 2026-11-28: "it keeps
                // its size when I zoom in, and it shouldn't do that").
                // In the 3D pictures a cross or arrow behind a piece is hidden, like the trails
                // (drawn on top, the crash X showed through the track: the user).
                if (st.CrashedAt is Vector3 at)
                {
                    // Race view: an X lying on the track where it happened, part of the map world
                    // (Map3D.Cross, made in Live; it stays with its run). The minimap keeps the
                    // small picture.
                    bool lying = raceOpen && map3d != null && !flat && map3d.HasCross(pl);
                    if (!lying && rect.Contains(S(at)) && !(map3d != null && !flat && map3d.Hidden(at, raceOpen)))
                        Icon(cross, S(at), 16 * k * (raceOpen ? raceZoom : 1f), st.Ejected ? LeftGreen : CrashRed);
                    continue;
                }
                Vector2 s = S(t.position);
                if (!rect.Contains(s)) continue;     // driven out of the map's box: not drawn
                if (map3d != null && !flat && map3d.Hidden(t.position, raceOpen)) continue;
                // The heading as it looks on the map: where a point ahead of the car lands.
                Vector3 f = t.forward;
                f.y = 0;
                Vector2 ahead = S(t.position + f.normalized * 8f) - s;
                float angle = Mathf.Atan2(ahead.x, -ahead.y) * Mathf.Rad2Deg;   // clockwise from screen up
                var saved = GUI.matrix;
                GUIUtility.RotateAroundPivot(angle, s);
                Icon(arrow, s, 22 * k, Ink);         // a dark rim so light colours show on the road
                Icon(arrow, s, 17 * k, col);
                GUI.matrix = saved;
            }
            foreach (var key in this.players.Keys.Where(key => !alive.Contains(key)).ToList()) this.players.Remove(key);
        }

        static void Icon(Texture2D tex, Vector2 centre, float px, Color colour)
        {
            GUI.color = colour;
            GUI.DrawTexture(new Rect(centre.x - px / 2, centre.y - px / 2, px, px), tex);
        }
    }

    /// <summary>Sits on a car's rigidbody for the race view: tells the map when the car touches
    /// something (it picks out other cars), and keeps the car's velocity from before the physics
    /// step (when the collision is reported the hit has already changed it).</summary>
    public class CarContact : MonoBehaviour
    {
        internal object Player;
        internal int Index;
        internal bool Racing;
        internal Vector3 Before;
        internal Action<CarContact, Collision> OnHit;
        Rigidbody body;

        void Awake() { body = GetComponent<Rigidbody>(); }
        void FixedUpdate() { if (body != null) Before = body.velocity; }

        void OnCollisionEnter(Collision c)
        {
            try { OnHit?.Invoke(this, c); } catch { /* never break the car */ }
        }
    }
}
