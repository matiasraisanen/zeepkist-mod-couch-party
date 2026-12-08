using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.Rendering;

namespace CouchParty
{
    /// <summary>
    /// The track in 3D: copies of the road pieces' and terrain's visible meshes (parts switched off
    /// left out), of trees and other things standing on the road and of loose obstacles (following
    /// them as they move), no other scenery, in a "map world" far below the level, seen by a camera of its own. Drawn matte like
    /// the web viewer: each part in its material's colour (tint times texture average) with the
    /// viewer's soft light (sky, ground and a sun) baked into the copy, not the game's glossy
    /// materials. Two pictures of it:
    /// - the minimap: the camera high on one side, pointed down at the track, zoomed to fill a box;
    /// - the race view (after a race): the camera circling the track, every run of the session.
    /// Each player's run is a trail: coloured by speed on the minimap (current runs only), by player
    /// in the race view (the latest run; earlier ones, faded, when asked for), as wide as the
    /// soapbox; where two cross, the higher one is on top. Crash crosses and the marks where a car
    /// rammed another are part of the map world and belong to their run. Arrows and markers are
    /// drawn on top by the map (Project gives where a world point lands in a picture).
    /// </summary>
    internal sealed class Map3D
    {
        const float Below = -40000f;   // the map world sits this far under the level: no game camera sees it
        const float Fov = 30f;         // the map camera's vertical field of view (degrees): a little perspective
        const float FadeAlpha = 0.35f; // earlier runs: their trails, crash crosses and hit marks
        const float Lift = 0.5f;       // trails lie this far above the car's middle (m)
        const float LiftStep = 0.08f;  // and this far apart where two cars drove at the same height
        const float VMax = 200f;       // km/h at the red end of the speed colours
        const int MaxRuns = 80;
        // Pipes: their own colours at 50%, so runs inside show through (the user, 2026-11-27; they
        // were plain cyan glass at 22%, then solid, which hid the runs).
        const float PipeAlpha = 0.5f;        // earlier runs kept for the race view
        static readonly Regex EditorOnly = new Regex("^(ConnectorHub|Direction Gizmo)", RegexOptions.IgnoreCase);
        // Force fields (checkpoints, finish, rings, trigger blocks): drawn see-through, 33%.
        static readonly Regex Field = new Regex("^Checkpoint Glow", RegexOptions.IgnoreCase);
        static readonly Color[] SpeedRamp =
        {
            new Color32(40, 70, 190, 255), new Color32(40, 170, 200, 255), new Color32(70, 180, 80, 255),
            new Color32(235, 200, 50, 255), new Color32(220, 60, 40, 255),
        };
        // The web viewer's light: a hemisphere (white sky, grey-violet ground, 0.8) and a sun (0.55).
        static readonly Color Sky = Color.white, Ground = new Color32(0x5a, 0x5a, 0x62, 255);
        static readonly Vector3 Sun = new Vector3(0.4f, 1f, -0.25f).normalized;
        public static Color[] PlayerColours = { Color.white };

        GameObject world;
        Camera cam;
        RenderTexture miniRt, bigRt;
        int layer;
        Material lineMat, oldLineMat, fadeMat, matteMat, pipeMat, fieldMat, giftMat, beaconMat, crossMat, crossSideMat, outMat, outSideMat,
                 crossFadeMat, outFadeMat;
        public float Aspect { get; private set; } = 1f;       // the minimap's picture
        public Texture Mini => miniRt;
        public Texture Big => bigRt;
        public int Pieces { get; private set; }

        struct Pose { public Vector3 Pos; public Quaternion Rot; public float Aspect, Near, Far; }
        Pose mini, big;
        Vector3 centre;     // the track's middle and how far it reaches from there (race view)
        float radius;
        List<Vector3> fitPoints;          // some of the road's points, to fit the circling camera
        float orbitAspect = -1, orbitPitch = -1, orbitDist;

        class Trail
        {
            public int Player;
            public bool Old;    // an earlier run (race view only)
            public bool Foot;   // the driver thrown out of the car (after pressing Y), not the car
            public readonly List<Vector3> Points = new List<Vector3>();
            public readonly List<float> Speeds = new List<float>();
            public Mesh Mesh;
            public GameObject Go;
            public float Lift = Map3D.Lift;
            public GameObject Cross;    // where this run ended in a crash (or the driver left the car)
            public bool CrossOut;       // ... by choice (Y): green
            public readonly List<GameObject> Hits = new List<GameObject>();   // where this car rammed another
            public int MarksAs = -1;    // how the cross and hit marks were last set (see Marks)
        }
        readonly Dictionary<object, Trail> trails = new Dictionary<object, Trail>();
        readonly Dictionary<object, Trail> feet = new Dictionary<object, Trail>();     // rag dolls' ways
        readonly List<Trail> runs = new List<Trail>();
        bool byPlayer;      // trails coloured by player (race view) or by speed (minimap)
        bool showEarlier;
        float carWidth = 2f;

        /// <summary>Race view: earlier runs shown too (faded), or only the latest.</summary>
        public bool ShowEarlier
        {
            get => showEarlier;
            set { if (value == showEarlier) return; showEarlier = value; foreach (var t in runs) Rebuild(t); }
        }

        /// <summary>How wide the soapbox is (m): the trails are that wide, dark edges included.</summary>
        public float CarWidth
        {
            get => carWidth;
            set
            {
                if (Mathf.Abs(value - carWidth) < 0.01f) return;
                carWidth = value;
                foreach (var t in trails.Values.Concat(feet.Values).Concat(runs)) Rebuild(t);
            }
        }

        static Vector3 Down => new Vector3(0, Below, 0);

        /// <summary>Builds the map world from the road blocks; pipes are drawn in their own colours
        /// at 50% (PipeAlpha), so a run inside one still shows.</summary>
        /// <param name="heading">the minimap camera's place, degrees clockwise round the track from the
        /// south (0: from the south, north at the top; -45: south-east)</param>
        /// <param name="pitch">how steeply it looks down, degrees from level</param>
        /// <param name="loose">loose obstacles (cones, barriers, hay bales...): drawn as copies of their
        /// meshes that follow them (see FollowLoose), not fitted</param>
        public static Map3D Build(IEnumerable<(BlockProperties block, bool pipe)> road, float heading, float pitch,
                                  IEnumerable<BlockProperties> trees = null, IEnumerable<BlockProperties> terrain = null,
                                  IEnumerable<BlockProperties> loose = null)
        {
            var m = new Map3D();
            m.layer = FreeLayer();
            m.world = new GameObject("Couch Party map world");
            UnityEngine.Object.DontDestroyOnLoad(m.world);
            var shader = Shader.Find("Hidden/Internal-Colored");
            if (shader != null)
            {
                // Trails hide behind road like anything else (drawn over everything, they showed
                // through pieces); after the solid pieces, before the see-through pipes and fields.
                // The latest runs' trails write depth, so where two cross the higher one is on top
                // whoever drove it (without it the order was the same everywhere: the user,
                // 2026-12-05, "P1's trace is always on top of P2's"). Earlier runs, faded, are
                // drawn before them and write none.
                m.lineMat = Make(shader, true, true, CompareFunction.LessEqual, 2450);
                m.oldLineMat = Make(shader, true, false, CompareFunction.LessEqual, 2440);
                m.fadeMat = Make(shader, true, false, CompareFunction.LessEqual, 2446);
                m.fadeMat.color = new Color(1f, 1f, 1f, FadeAlpha);
                m.crossFadeMat = Make(shader, true, false, CompareFunction.LessEqual, 2445);
                m.crossFadeMat.color = new Color(235 / 255f, 30 / 255f, 30 / 255f, FadeAlpha);
                m.outFadeMat = Make(shader, true, false, CompareFunction.LessEqual, 2445);
                m.outFadeMat.color = new Color(FootGreen.r, FootGreen.g, FootGreen.b, FadeAlpha);
                m.pipeMat = Make(shader, true, false, CompareFunction.LessEqual, 3000);
                m.matteMat = Make(shader, false, true, CompareFunction.LessEqual, 2000);
                m.fieldMat = Make(shader, true, false, CompareFunction.LessEqual, 3000);
                m.fieldMat.color = new Color(0.62f, 0.89f, 0.62f, 0.33f);
                m.giftMat = Make(shader, false, true, CompareFunction.LessEqual, 2000);
                m.giftMat.color = new Color32(255, 200, 60, 255);
                m.crossMat = Make(shader, false, true, CompareFunction.LessEqual, 2000);
                m.crossMat.color = new Color32(235, 30, 30, 255);
                m.crossSideMat = Make(shader, false, true, CompareFunction.LessEqual, 2000);
                m.crossSideMat.color = new Color32(120, 8, 8, 255);
                m.outMat = Make(shader, false, true, CompareFunction.LessEqual, 2000);
                m.outMat.color = FootGreen;
                m.outSideMat = Make(shader, false, true, CompareFunction.LessEqual, 2000);
                m.outSideMat.color = new Color32(12, 95, 28, 255);
                m.beaconMat = Make(shader, true, false, CompareFunction.LessEqual, 3000);
                m.beaconMat.color = new Color(1f, 0.78f, 0.24f, 0.55f);
            }
            else Plugin.Log.LogWarning("Map 3D: no Hidden/Internal-Colored shader: game materials, no trails.");

            Bounds? all = null;
            var parts = new List<(bool pipe, Bounds bounds, List<Vector3> points)>();
            foreach (var (block, pipe) in road)
                foreach (var (cb, pts) in m.Copy(block, pipe))
                {
                    if (all is Bounds b) { b.Encapsulate(cb); all = b; }
                    else all = cb;
                    parts.Add((pipe, cb, pts));
                }
            // Terrain (grass, rock and hill blocks): drawn like road; fitted where it touches the
            // road (A-04's grass islands are the road between its pedways), not the hills around.
            var ground = new List<(Bounds bounds, List<Vector3> points)>();
            foreach (var block in terrain ?? Enumerable.Empty<BlockProperties>())
                foreach (var (cb, pts) in m.Copy(block))
                    ground.Add((cb, pts));
            // What the picture must hold: the points of every road part, and of the pipes joined to
            // the road (directly or through other pipes). Pipes standing apart (A-01's arches) are
            // scenery: drawn if they're in view, not fitted.
            var keep = parts.Select(x => !x.pipe).ToArray();
            for (bool grew = true; grew;)
            {
                grew = false;
                for (int i = 0; i < parts.Count; i++)
                {
                    if (keep[i]) continue;
                    var near = parts[i].bounds;
                    near.Expand(4f);
                    for (int j = 0; j < parts.Count && !keep[i]; j++)
                        if (keep[j] && near.Intersects(parts[j].bounds)) { keep[i] = true; grew = true; }
                }
            }
            var fit = new List<Vector3>();
            for (int i = 0; i < parts.Count; i++)
                if (keep[i]) fit.AddRange(parts[i].points);
            foreach (var (gb, pts) in ground)
            {
                var near = gb;
                near.Expand(1f);
                if (parts.Any(x => !x.pipe && near.Intersects(x.bounds)))
                {
                    fit.AddRange(pts);
                    if (all is Bounds b) { b.Encapsulate(gb); all = b; }
                }
            }
            // Trees standing on the road (obstacles): drawn, not fitted.
            foreach (var tree in trees ?? Enumerable.Empty<BlockProperties>()) m.Add(tree);
            if (all == null || fit.Count == 0) { m.Destroy(); return null; }
            // Loose obstacles: copied when first drawn (the game spawns the ones that move in play).
            foreach (var block in loose ?? Enumerable.Empty<BlockProperties>())
                if (block != null && !m.loose.ContainsKey(block)) m.loose[block] = new Loose();
            m.lostBelow = all.Value.min.y - 30f;

            m.cam = new GameObject("Couch Party map camera").AddComponent<Camera>();
            m.cam.transform.SetParent(m.world.transform, false);
            m.cam.enabled = false;               // rendered by hand
            m.cam.cullingMask = 1 << m.layer;
            m.cam.clearFlags = CameraClearFlags.SolidColor;
            m.cam.backgroundColor = new Color(43 / 255f, 47 / 255f, 54 / 255f, 1f);   // the panel's dim slate
            m.cam.orthographic = false;
            m.cam.fieldOfView = Fov;
            m.cam.allowHDR = false;
            m.cam.allowMSAA = true;
            m.Frame(all.Value, fit, heading, pitch);
            Plugin.Log.LogInfo($"Map 3D: {m.Pieces} parts on layer {m.layer}, aspect {m.Aspect:0.00}.");
            return m;
        }

        static Material Make(Shader shader, bool blend, bool zwrite, CompareFunction ztest, int queue)
        {
            var m = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            m.SetInt("_SrcBlend", (int)(blend ? BlendMode.SrcAlpha : BlendMode.One));
            m.SetInt("_DstBlend", (int)(blend ? BlendMode.OneMinusSrcAlpha : BlendMode.Zero));
            m.SetInt("_Cull", (int)CullMode.Off);
            m.SetInt("_ZWrite", zwrite ? 1 : 0);
            m.SetInt("_ZTest", (int)ztest);
            m.renderQueue = queue;
            return m;
        }

        readonly HashSet<BlockProperties> added = new HashSet<BlockProperties>();

        /// <summary>The level this map was made from is gone (left and loaded again: its blocks
        /// are destroyed, and the loose obstacles copied from them with them).</summary>
        public bool Stale => added.Count > 0 && added.Take(40).All(b => b == null);

        /// <summary>Adds a block (a tree on the road, or one a car hit) to the map; once.</summary>
        public void Add(BlockProperties block)
        {
            if (block != null && !added.Contains(block)) Copy(block).ToList();
        }

        /// <summary>A copy of a mesh in one piece, each vertex in its part's colour lit like the web
        /// viewer (light baked in, world-space normals); null if the mesh can't be read.</summary>
        static Mesh Matte(Mesh src, Material[] mats, Transform t, float alpha = 1f)
        {
            if (src == null || !src.isReadable) return null;
            var vertList = new List<Vector3>(src.vertices);
            if (vertList.Count == 0) return null;
            var normList = new List<Vector3>(src.normals ?? new Vector3[0]);
            if (normList.Count != vertList.Count)
            {
                var tmp = UnityEngine.Object.Instantiate(src);
                tmp.RecalculateNormals();
                normList = new List<Vector3>(tmp.normals);
                UnityEngine.Object.Destroy(tmp);
            }
            var grey = new Color(0.6f, 0.62f, 0.65f);
            var colList = new List<Color>(vertList.Count);
            var owner = new List<int>(vertList.Count);      // which sub-mesh a vertex belongs to; -1: none yet
            for (int i = 0; i < vertList.Count; i++) { colList.Add(grey); owner.Add(-1); }
            var tris = new List<int>();
            var grass = new List<bool>();      // per triangle: its material is grass
            for (int s = 0; s < src.subMeshCount; s++)
            {
                if (src.GetTopology(s) != MeshTopology.Triangles) continue;
                var idx = src.GetTriangles(s);
                var mat = mats != null && mats.Length > 0 ? mats[Mathf.Min(s, mats.Length - 1)] : null;
                var c = MapColour.Of(mat) ?? grey;
                // The colour is kept per vertex, and sub-meshes share vertices: every vertex of a road piece's tarmac
                // is also a vertex of its concrete body. So a vertex another sub-mesh has already taken gets a copy of
                // its own here. Without that the sub-mesh listed last coloured the shared ones, and every piece that
                // lists its tarmac first (slopes, curves: [tarmac, body]; flat road is [body, tarmac]) had a beige
                // top. This was the "sand" road of 2026-11-29, 12-05 and 12-08 ("some track pieces in sand surface
                // alhtough they are tarmac"), found from the block shape dumps on 2026-12-08; the two earlier fixes
                // (matching the sub-meshes of the shown mesh to the full-detail one's) never changed anything.
                Dictionary<int, int> copies = null;
                for (int k = 0; k < idx.Length; k++)
                {
                    int i = idx[k];
                    if (owner[i] == -1) owner[i] = s;
                    else if (owner[i] != s)
                    {
                        if (copies == null) copies = new Dictionary<int, int>();
                        if (!copies.TryGetValue(i, out int copy))
                        {
                            copies[i] = copy = vertList.Count;
                            vertList.Add(vertList[i]);
                            normList.Add(normList[i]);
                            colList.Add(grey);
                            owner.Add(s);
                        }
                        i = idx[k] = copy;
                    }
                    colList[i] = c;
                }
                tris.AddRange(idx);
                bool g = mat != null && mat.name.IndexOf("Grass", StringComparison.OrdinalIgnoreCase) >= 0;
                for (int i = 0; i < idx.Length / 3; i++) grass.Add(g);
            }
            var verts = vertList.ToArray();
            var normals = normList;
            var cols = colList.ToArray();
            var toWorldN = t.localToWorldMatrix.inverse.transpose;
            for (int i = 0; i < verts.Length; i++)
            {
                var n = toWorldN.MultiplyVector(normals[i]).normalized;
                var light = Color.Lerp(Ground, Sky, 0.5f * n.y + 0.5f) * 0.8f + Color.white * (0.55f * Mathf.Max(0f, Vector3.Dot(n, Sun)));
                var c = cols[i];
                cols[i] = new Color(Mathf.Min(1f, c.r * light.r), Mathf.Min(1f, c.g * light.g), Mathf.Min(1f, c.b * light.b), alpha);
            }
            var (fv, fc, ft) = Facets(verts, cols, tris, grass, t.localToWorldMatrix);
            var m = new Mesh { name = "Couch Party matte", indexFormat = fv.Count > 65000 ? IndexFormat.UInt32 : IndexFormat.UInt16 };
            m.SetVertices(fv);
            m.SetColors(fc);
            m.SetTriangles(ft, 0);
            m.RecalculateBounds();
            return m;
        }

        // Big steep faces (walls, cliffs) split into facets about this big, each a little lighter or
        // darker: one flat colour over a whole wall gave no sense of depth (the user, 2026-11-29, on
        // knot's walls by the finish: "the walls have no texture so the 3d perception is kinda lost
        // there"). Near facets look big and far ones small, as a texture would.
        const float Facet = 2.5f;          // m across
        const float FacetFrom = 8f;        // faces with an edge at least this long (m)
        const float FacetSteep = 0.7f;     // and steeper than this (|normal.y| below it); grass also
                                           // flat, facing up (the user, 2026-11-29: "we could give
                                           // grass the same treatment")
        const float FacetShade = 0.07f;    // up to 7% lighter or darker
        const int FacetMax = 64;           // facets along a face's longest edge, at most
        const int FacetVerts = 250000;     // vertices per copied mesh, at most

        /// <summary>The mesh's triangles, with the big steep ones (and big grass facing up)
        /// split into facets (each with its own three vertices, the colour at its middle, shaded by
        /// its place in the world); the others as they were.</summary>
        static (List<Vector3>, List<Color>, List<int>) Facets(Vector3[] verts, Color[] cols, List<int> tris, List<bool> grass, Matrix4x4 toWorld)
        {
            var v = new List<Vector3>(verts);
            var c = new List<Color>(cols);
            var outTris = new List<int>(tris.Count);
            for (int k = 0; k + 2 < tris.Count; k += 3)
            {
                int a = tris[k], b = tris[k + 1], d = tris[k + 2];
                Vector3 wa = toWorld.MultiplyPoint3x4(verts[a]), wb = toWorld.MultiplyPoint3x4(verts[b]), wd = toWorld.MultiplyPoint3x4(verts[d]);
                float edge = Mathf.Max((wb - wa).magnitude, Mathf.Max((wd - wb).magnitude, (wa - wd).magnitude));
                var normal = Vector3.Cross(wb - wa, wd - wa);
                int n = Mathf.Min(FacetMax, Mathf.CeilToInt(edge / Facet));
                if (edge < FacetFrom || normal.sqrMagnitude < 1e-8f || (Mathf.Abs(normal.normalized.y) > FacetSteep && !(grass[k / 3] && normal.y > 0f)) || v.Count + 3 * n * n > FacetVerts)
                {
                    outTris.Add(a); outTris.Add(b); outTris.Add(d);
                    continue;
                }
                Vector3 A = verts[a], AB = (verts[b] - verts[a]) / n, AD = (verts[d] - verts[a]) / n;
                void Add(int i0, int j0, int i1, int j1, int i2, int j2)
                {
                    Vector3 p0 = A + AB * i0 + AD * j0, p1 = A + AB * i1 + AD * j1, p2 = A + AB * i2 + AD * j2;
                    float u = (i0 + i1 + i2) / (3f * n), w = (j0 + j1 + j2) / (3f * n);
                    var col = cols[a] * (1f - u - w) + cols[b] * u + cols[d] * w;
                    float s = 1f + FacetShade * Noise(toWorld.MultiplyPoint3x4((p0 + p1 + p2) / 3f));
                    col = new Color(Mathf.Min(1f, col.r * s), Mathf.Min(1f, col.g * s), Mathf.Min(1f, col.b * s), col.a);
                    int at = v.Count;
                    v.Add(p0); v.Add(p1); v.Add(p2);
                    c.Add(col); c.Add(col); c.Add(col);
                    outTris.Add(at); outTris.Add(at + 1); outTris.Add(at + 2);
                }
                for (int i = 0; i < n; i++)
                    for (int j = 0; i + j < n; j++)
                    {
                        Add(i, j, i + 1, j, i, j + 1);                              // pointing like the face
                        if (i + j < n - 1) Add(i + 1, j, i + 1, j + 1, i, j + 1);   // and the one between
                    }
            }
            return (v, c, outTris);
        }

        /// <summary>A steady pseudo-random number in -1..1 for a place in the world (half-metre cells).</summary>
        static float Noise(Vector3 w)
        {
            unchecked
            {
                int h = (Mathf.FloorToInt(w.x * 2f) * 73856093) ^ (Mathf.FloorToInt(w.y * 2f) * 19349663) ^ (Mathf.FloorToInt(w.z * 2f) * 83492791);
                h ^= (int)((uint)h >> 13);
                h *= 0x5bd1e995;
                h ^= (int)((uint)h >> 15);
                return (h & 0xffff) / 32767.5f - 1f;
            }
        }

        /// <summary>The full-detail mesh of each part under these objects (CustomLOD swaps in
        /// coarser ones far away).</summary>
        static Dictionary<MeshFilter, Mesh> FullDetail(params Component[] roots)
        {
            var lod0 = new Dictionary<MeshFilter, Mesh>();
            foreach (var root in roots)
            {
                if (root == null) continue;
                foreach (var lod in root.GetComponentsInChildren<CustomLOD>(true))
                    if (Access.List(lod, "meshes") is IList list)
                        foreach (var o in list)
                        {
                            var f = Access.Get<MeshFilter>(o, "filter");
                            var mesh0 = Access.Get<Mesh>(o, "LOD_0");
                            if (f != null && mesh0 != null) lod0[f] = mesh0;
                        }
            }
            return lod0;
        }

        /// <summary>A copy of one visible part in the map world, under `parent` (the world, or an
        /// obstacle's holder; both at scale 1): matte, a force field's glass, or the game's own
        /// look if its mesh can't be read. Null if it isn't drawn.</summary>
        GameObject CopyPart(MeshFilter mf, MeshRenderer r, Mesh mesh, bool pipe, Transform parent)
        {
            bool field = Field.IsMatch(mf.gameObject.name);
            if (field && fieldMat == null) return null;
            var go = new GameObject(mf.gameObject.name) { layer = layer };
            go.transform.SetParent(parent, false);
            go.transform.position = mf.transform.position + Down;
            go.transform.rotation = mf.transform.rotation;
            go.transform.localScale = mf.transform.lossyScale;
            var copy = go.AddComponent<MeshRenderer>();
            // The materials go with the sub-meshes in order, whichever of the part's meshes is shown (the game's
            // CustomLOD swaps only the mesh).
            var mats = r.sharedMaterials;
            Mesh matte = null;
            if (field)
                copy.sharedMaterials = Enumerable.Repeat(fieldMat, Math.Max(1, mesh.subMeshCount)).ToArray();
            else if (matteMat != null && (matte = Matte(mesh, mats, go.transform, pipe && pipeMat != null ? PipeAlpha : 1f)) != null)
                copy.sharedMaterial = pipe && pipeMat != null ? pipeMat : matteMat;
            else copy.sharedMaterials = mats;   // unreadable mesh: the game's own look
            go.AddComponent<MeshFilter>().sharedMesh = matte ?? mesh;
            copy.shadowCastingMode = ShadowCastingMode.Off;
            copy.receiveShadows = false;
            copy.lightProbeUsage = LightProbeUsage.Off;
            copy.reflectionProbeUsage = ReflectionProbeUsage.Off;
            return go;
        }

        /// <summary>Copies a block's visible parts (switched on, full detail) into the map world;
        /// yields each copy's bounds and some of its points (for fitting the picture).</summary>
        IEnumerable<(Bounds, List<Vector3>)> Copy(BlockProperties block, bool pipe = false)
        {
            if (block == null) yield break;
            added.Add(block);
            var lod0 = FullDetail(block);
            // Only parts switched on (inactive ones are toggled off in the editor).
            foreach (var mf in block.GetComponentsInChildren<MeshFilter>(false))
            {
                var r = mf.GetComponent<MeshRenderer>();
                if (r == null || !r.enabled || EditorOnly.IsMatch(mf.gameObject.name)) continue;
                var mesh = lod0.TryGetValue(mf, out var full) ? full : mf.sharedMesh;
                if (mesh == null) continue;
                var go = CopyPart(mf, r, mesh, pipe, world.transform);
                if (go == null) continue;
                var copy = go.GetComponent<MeshRenderer>();
                Pieces++;
                // Points to fit: the mesh's own vertices (a few hundred), else its bounds' corners.
                var pts = new List<Vector3>();
                var cbx = copy.bounds;
                try
                {
                    if (mesh.isReadable)
                    {
                        var verts = mesh.vertices;
                        int step = Math.Max(1, verts.Length / 300);
                        var toWorld = go.transform.localToWorldMatrix;
                        for (int i = 0; i < verts.Length; i += step) pts.Add(toWorld.MultiplyPoint3x4(verts[i]));
                    }
                }
                catch { pts.Clear(); }
                if (pts.Count == 0)
                    for (int i = 0; i < 8; i++)
                        pts.Add(new Vector3((i & 1) == 0 ? cbx.min.x : cbx.max.x, (i & 2) == 0 ? cbx.min.y : cbx.max.y, (i & 4) == 0 ? cbx.min.z : cbx.max.z));
                yield return (cbx, pts);
            }
        }

        /// <summary>A loose obstacle's copies: one per object of it the game has in play, each
        /// following its object (the user, 2026-11-29: hay bales were orange dots that showed
        /// through the track; "we should rather render their 3d models").</summary>
        sealed class Loose
        {
            public float NextLook;
            public bool Template;   // no object of it was found in play: the block's own model, where it was placed
            public int Found;       // objects in play at the last look
            public readonly List<(Transform live, GameObject copy)> Copies = new List<(Transform, GameObject)>();
        }
        readonly Dictionary<BlockProperties, Loose> loose = new Dictionary<BlockProperties, Loose>();
        float lostBelow = float.NegativeInfinity;      // an obstacle under this fell off the map
        bool looseLogged;

        /// <summary>The objects of a loose obstacle that move in play. A physics block
        /// (`PlaceDynamicObject`) keeps its own dynamic object as an inactive template and spawns
        /// copies of it, out of the block, at every start and restart (`newGameObjects`; the drive
        /// logs' hits on them have no block). Otherwise: the block's own moving rigidbodies.</summary>
        public static List<Transform> LiveObjects(BlockProperties block)
        {
            var found = new List<Transform>();
            if (block == null) return found;
            void Take(object o)
            {
                var go = o as GameObject ?? (o as Component)?.gameObject;
                if (go != null && go.scene.IsValid() && go.activeInHierarchy && !found.Contains(go.transform)) found.Add(go.transform);
            }
            foreach (var pd in block.GetComponentsInChildren<PlaceDynamicObject>(true))
                if (Access.List(pd, "newGameObjects") is IList spawned)
                    foreach (var o in spawned) Take(o);
            if (found.Count == 0)
                foreach (var rb in block.GetComponentsInChildren<Rigidbody>(false))
                    if (!rb.isKinematic) Take(rb);
            return found;
        }

        /// <summary>Whether this loose obstacle is drawn in the map (it has a copy).</summary>
        public bool Draws(BlockProperties block) => block != null && loose.TryGetValue(block, out var l) && l.Copies.Count > 0;

        /// <summary>A copy of a loose obstacle's visible parts in a holder that stands where the
        /// object stands; null if nothing of it is drawn.</summary>
        GameObject CopyLoose(BlockProperties block, Transform live, bool template = false)
        {
            var holder = new GameObject("Couch Party obstacle") { layer = layer };
            holder.transform.SetParent(world.transform, false);
            holder.transform.SetPositionAndRotation(live.position + Down, live.rotation);
            var lod0 = FullDetail(live, block);
            int n = 0;
            // Parts whose renderer is on; if none is (the game may have switched them off, far
            // from every camera), the parts as they are.
            for (int pass = 0; pass < 2 && n == 0; pass++)
                foreach (var mf in live.GetComponentsInChildren<MeshFilter>(template))
                {
                    var r = mf.GetComponent<MeshRenderer>();
                    if (r == null || (pass == 0 && !r.enabled) || EditorOnly.IsMatch(mf.gameObject.name)) continue;
                    var mesh = lod0.TryGetValue(mf, out var full) ? full : mf.sharedMesh;
                    if (mesh != null && CopyPart(mf, r, mesh, false, holder.transform) != null) n++;
                }
            if (n > 0) return holder;
            UnityEngine.Object.Destroy(holder);
            return null;
        }

        static void DropCopy(GameObject copy)
        {
            if (copy == null) return;
            foreach (var f in copy.GetComponentsInChildren<MeshFilter>(true))
                if (f.sharedMesh != null && f.sharedMesh.name == "Couch Party matte") UnityEngine.Object.Destroy(f.sharedMesh);
            UnityEngine.Object.Destroy(copy);
        }

        /// <summary>Moves each obstacle's copies to where its objects are now (they move when hit),
        /// hides those that fell off the map, and copies objects the game spawned since (a restart
        /// replaces them). The light baked into a copy is that of the pose it was copied in.</summary>
        void FollowLoose()
        {
            int blocks = 0, objects = 0;
            foreach (var kv in loose)
            {
                var l = kv.Value;
                for (int i = l.Copies.Count - 1; i >= 0; i--)
                    if (l.Copies[i].live == null) { DropCopy(l.Copies[i].copy); l.Copies.RemoveAt(i); }
                if ((l.Template || l.Copies.All(c => !c.live.gameObject.activeInHierarchy)) && Time.unscaledTime >= l.NextLook)
                {
                    l.NextLook = Time.unscaledTime + (l.Template ? 2f : 0.5f);
                    var found = LiveObjects(kv.Key);
                    l.Found = found.Count;
                    foreach (var live in found)
                    {
                        if (l.Copies.Any(c => c.live == live)) continue;
                        var copy = CopyLoose(kv.Key, live);
                        if (copy == null) continue;
                        if (l.Template)
                        {
                            foreach (var (_, old) in l.Copies) DropCopy(old);
                            l.Copies.Clear();
                            l.Template = false;
                        }
                        l.Copies.Add((live, copy));
                    }
                    // Nothing of it in play that can be shown: the block's own model where it was
                    // placed, parts switched off included (the game keeps a physics block's
                    // object as a switched-off template). A-02, 2026-12-05: the rows of obstacles
                    // along the sand curve were orange dots, so they were known but had no copy.
                    if (l.Copies.Count == 0 && kv.Key != null)
                    {
                        var copy = CopyLoose(kv.Key, kv.Key.transform, template: true);
                        if (copy != null) { l.Copies.Add((kv.Key.transform, copy)); l.Template = true; }
                    }
                }
                foreach (var (live, copy) in l.Copies)
                {
                    bool on = live.gameObject.activeInHierarchy && live.position.y > lostBelow;
                    if (copy.activeSelf != on) copy.SetActive(on);
                    if (on) copy.transform.SetPositionAndRotation(live.position + Down, live.rotation);
                }
                if (l.Copies.Count > 0) { blocks++; objects += l.Copies.Count; }
            }
            if (!looseLogged && loose.Count > 0)
            {
                looseLogged = true;
                string Kinds(IEnumerable<BlockProperties> list) => string.Join(", ", list.Where(b => b != null)
                    .GroupBy(b => b.gameObject.name.Replace("(Clone)", "").Trim())
                    .OrderByDescending(g => g.Count()).Take(12).Select(g => $"{g.Count()} x {g.Key}"));
                var missing = loose.Where(kv => kv.Value.Copies.Count == 0).Select(kv => kv.Key).ToList();
                var placed = loose.Where(kv => kv.Value.Template).ToList();
                Plugin.Log.LogInfo($"Map 3D: {loose.Count} loose obstacles, {blocks} drawn ({objects} objects followed): {Kinds(loose.Keys)}." +
                                   (placed.Count > 0 ? $" Drawn where they were placed, not followed: {Kinds(placed.Select(kv => kv.Key))} " +
                                                       $"({placed.Count(kv => kv.Value.Found == 0)} with no object in play, {placed.Count(kv => kv.Value.Found > 0)} whose object had nothing to show)." : "") +
                                   (missing.Count > 0 ? $" Not drawn at all: {Kinds(missing)}." : ""));
            }
        }

        /// <summary>The minimap: the camera high on one side, looking down at the track; moved
        /// sideways to centre the picture and back just far enough that every point fits. Also
        /// works out the track's middle and reach for the race view's circling camera.</summary>
        void Frame(Bounds b, List<Vector3> points, float heading, float pitch)
        {
            var rot = Quaternion.Euler(Mathf.Clamp(pitch, 10f, 89f), heading, 0f);
            Vector3 right = rot * Vector3.right, up = rot * Vector3.up, fwd = rot * Vector3.forward;
            float x0 = float.MaxValue, x1 = float.MinValue, y0 = float.MaxValue, y1 = float.MinValue;
            foreach (var p in points)
            {
                var c = p - b.center;
                float x = Vector3.Dot(c, right), y = Vector3.Dot(c, up);
                x0 = Mathf.Min(x0, x); x1 = Mathf.Max(x1, x); y0 = Mathf.Min(y0, y); y1 = Mathf.Max(y1, y);
            }
            Aspect = Mathf.Clamp((x1 - x0 + 8f) / (y1 - y0 + 8f), 0.4f, 2.5f);
            var aim = b.center + right * ((x0 + x1) / 2) + up * ((y0 + y1) / 2);
            float tanV = Mathf.Tan(Fov * 0.5f * Mathf.Deg2Rad) * 0.96f, tanH = tanV * Aspect;
            float dist = 10f;
            foreach (var p in points)
            {
                var c = p - aim;
                float x = Vector3.Dot(c, right), y = Vector3.Dot(c, up), z = Vector3.Dot(c, fwd);
                dist = Mathf.Max(dist, Mathf.Abs(x) / tanH - z, Mathf.Abs(y) / tanV - z);
            }
            mini = new Pose { Pos = aim - fwd * dist, Rot = rot, Aspect = Aspect,
                              Near = Mathf.Max(1f, dist - b.extents.magnitude * 1.5f), Far = dist + b.extents.magnitude * 2f + 50f };
            var box = new Bounds(points[0], Vector3.zero);
            foreach (var p in points) box.Encapsulate(p);
            centre = box.center;
            radius = Mathf.Max(20f, points.Max(p => (p - centre).magnitude));
            int step = Math.Max(1, points.Count / 3000);
            fitPoints = new List<Vector3>();
            for (int i = 0; i < points.Count; i += step) fitPoints.Add(points[i]);
        }

        /// <summary>How far the race view's camera stands from what it looks at, and the track's reach.</summary>
        public float ViewDistance { get; private set; } = 100f;
        public float Radius => radius;

        /// <summary>The race view's camera this moment: circling the track's middle at `heading`,
        /// looking down at `pitch`, far enough that the whole track stays in a picture of this aspect, `zoom` times closer,
        /// looking at a point `pan` metres to the right of and above the middle as the camera sees it.</summary>
        public void Orbit(float heading, float pitch, float aspect, float zoom = 1f, Vector2 pan = default)
        {
            pitch = Mathf.Clamp(pitch, 10f, 89f);
            var rot = Quaternion.Euler(pitch, heading, 0f);
            // How far back the camera stands: the closest distance at which every point of the track
            // fits from all round the circle (worked out once per picture shape), so the zoom stays
            // steady while it turns (a zoom following the heading "breathed": the user didn't like it).
            if (Mathf.Abs(aspect - orbitAspect) > 0.01f || pitch != orbitPitch)
            {
                orbitAspect = aspect;
                orbitPitch = pitch;
                float tanV = Mathf.Tan(Fov * 0.5f * Mathf.Deg2Rad) * 0.98f, tanH = tanV * aspect;
                orbitDist = 10f;
                for (int h = 0; h < 36; h++)
                {
                    var r = Quaternion.Euler(pitch, h * 10f, 0f);
                    Vector3 right = r * Vector3.right, up = r * Vector3.up, fwd = r * Vector3.forward;
                    foreach (var p in fitPoints)
                    {
                        var c = p - centre;
                        float x = Vector3.Dot(c, right), y = Vector3.Dot(c, up), z = Vector3.Dot(c, fwd);
                        orbitDist = Mathf.Max(orbitDist, Mathf.Abs(x) / tanH - z, Mathf.Abs(y) / tanV - z);
                    }
                }
            }
            float dist = orbitDist / Mathf.Max(1f, zoom);
            ViewDistance = dist;
            var mid = centre + rot * new Vector3(pan.x, pan.y, 0f);
            big = new Pose { Pos = mid - rot * Vector3.forward * dist, Rot = rot, Aspect = aspect,
                             Near = Mathf.Max(1f, dist - radius * 1.5f), Far = dist + radius * 2f + 50f };
        }

        /// <summary>How far back the race view's camera stands to hold the whole track (after an Orbit).</summary>
        public float FitDistance => orbitDist;

        public const float NearestView = 25f;    // m: as close as the race view's camera comes to what it looks at

        /// <summary>The race view's camera riding along a run: looking at `point` (a place in the
        /// level) from `dist` metres, turned as Orbit turns it. Zoomed right out it looks at the
        /// track's middle, as Orbit does, and comes over to the point as it closes in (all the way
        /// by half the distance), so zooming in goes to the point.</summary>
        public void OrbitAt(Vector3 point, float heading, float pitch, float aspect, float dist)
        {
            Orbit(heading, pitch, aspect);                 // the fit distance for this picture
            pitch = Mathf.Clamp(pitch, 10f, 89f);
            var rot = Quaternion.Euler(pitch, heading, 0f);
            dist = Mathf.Clamp(dist, NearestView, orbitDist);
            float f = Mathf.Clamp01((orbitDist - dist) / Mathf.Max(1f, orbitDist * 0.5f));
            var mid = Vector3.Lerp(centre, point + Down, f * f * (3f - 2f * f));
            ViewDistance = dist;
            big = new Pose { Pos = mid - rot * Vector3.forward * dist, Rot = rot, Aspect = aspect,
                             Near = Mathf.Max(0.5f, dist - radius * 1.5f), Far = dist + radius * 2f + 50f };
        }

        /// <summary>A place on the player's current run: point number `index` of its trail (between
        /// two points for a fraction); null if the player has no run.</summary>
        public Vector3? PointAt(object player, float index)
        {
            if (player == null || !trails.TryGetValue(player, out var t) || t == null || t.Points.Count == 0) return null;
            index = Mathf.Clamp(index, 0f, t.Points.Count - 1);
            int i = Mathf.Min((int)index, t.Points.Count - 1), j = Mathf.Min(i + 1, t.Points.Count - 1);
            return Vector3.Lerp(t.Points[i], t.Points[j], index - i);
        }

        /// <summary>Where on the player's current run its marks are (the hits, hearts, lost wheels
        /// and the crash X): the numbers of the trail's points nearest each, in the run's order.</summary>
        public List<int> MarksAlong(object player)
        {
            var at = new List<int>();
            if (player == null || !trails.TryGetValue(player, out var t) || t == null || t.Points.Count == 0) return at;
            var things = t.Hits.Where(h => h != null).Select(h => h.transform.position - Down).ToList();
            if (t.Cross != null) things.Add(t.Cross.transform.position - Down);
            foreach (var p in things)
            {
                int best = 0;
                float bestD = float.MaxValue;
                for (int i = 0; i < t.Points.Count; i++)
                {
                    float d = (t.Points[i] - p).sqrMagnitude;
                    if (d < bestD) { bestD = d; best = i; }
                }
                at.Add(best);
            }
            at.Sort();
            return at;
        }

        GameObject focus;

        /// <summary>The ring that shows what the race view looks at while it rides along a run
        /// (null: none).</summary>
        public void Focus(Vector3? point)
        {
            if (point == null) { if (focus != null) focus.SetActive(false); return; }
            if (focus == null)
            {
                if (lineMat == null) return;
                focus = new GameObject("Couch Party focus") { layer = layer };
                focus.transform.SetParent(world.transform, false);
                var v = new List<Vector3>();
                var c = new List<Color>();
                var idx = new List<int>();
                void Band(float r0, float r1, float y, Color col)
                {
                    const int n = 40;
                    int b = v.Count;
                    for (int i = 0; i < n; i++)
                    {
                        float a = i * 2f * Mathf.PI / n;
                        v.Add(new Vector3(r0 * Mathf.Sin(a), y, r0 * Mathf.Cos(a))); c.Add(col);
                        v.Add(new Vector3(r1 * Mathf.Sin(a), y, r1 * Mathf.Cos(a))); c.Add(col);
                    }
                    for (int i = 0; i < n; i++)
                    {
                        int a0 = b + i * 2, a1 = a0 + 1, b0 = b + (i + 1) % n * 2, b1 = b0 + 1;
                        idx.Add(a0); idx.Add(b1); idx.Add(a1); idx.Add(a0); idx.Add(b0); idx.Add(b1);
                        idx.Add(a0); idx.Add(a1); idx.Add(b1); idx.Add(a0); idx.Add(b1); idx.Add(b0);    // both faces
                    }
                }
                Band(1.5f, 2.9f, 0f, new Color(0.08f, 0.08f, 0.1f, 0.9f));
                Band(1.8f, 2.6f, 0.06f, Color.white);
                var m = new Mesh { name = "Couch Party focus" };
                m.SetVertices(v);
                m.SetColors(c);
                m.SetTriangles(idx, 0);
                m.RecalculateBounds();
                focus.AddComponent<MeshFilter>().sharedMesh = m;
                var r = focus.AddComponent<MeshRenderer>();
                r.sharedMaterial = lineMat;
                r.shadowCastingMode = ShadowCastingMode.Off;
                r.receiveShadows = false;
            }
            focus.transform.position = point.Value + Down + Vector3.up * (Lift + 0.9f);
            focus.SetActive(true);
        }

        void Use(Pose p)
        {
            cam.transform.position = p.Pos;
            cam.transform.rotation = p.Rot;
            cam.aspect = p.Aspect;
            cam.nearClipPlane = p.Near;
            cam.farClipPlane = p.Far;
        }

        static int FreeLayer()
        {
            // Not 31: the outfit pictures (Thumbnails) use that one.
            for (int i = 30; i >= 8; i--)
                if (string.IsNullOrEmpty(LayerMask.LayerToName(i))) return i;
            return 30;
        }

        /// <summary>Where a point of the level lands in a picture (the minimap's or the race
        /// view's): x right, y up, 0..1; z below 0 when behind the camera.</summary>
        public Vector3 Project(Vector3 world, bool raceView = false)
        {
            if (cam == null) return new Vector3(-1, -1, -1);
            Use(raceView ? big : mini);
            return cam.WorldToViewportPoint(world + Down);
        }

        /// <summary>Whether a point of the level is hidden behind a piece drawn in the map, seen from
        /// the race view's camera (or the minimap's): a ray through the level's own colliders, from
        /// the camera's place in the level to just short of the point; cars and blocks the map
        /// doesn't draw don't count, nor does `own` (a marker's own block: a checkpoint's arch
        /// stands round its marker).</summary>
        public bool Hidden(Vector3 world, bool raceView = true, BlockProperties own = null)
        {
            if (cam == null) return false;
            var from = (raceView ? big : mini).Pos - Down;
            var d = world - from;
            float len = d.magnitude - 1.5f;
            if (len <= 0f) return false;
            foreach (var hit in Physics.RaycastAll(from, d.normalized, len, ~0, QueryTriggerInteraction.Ignore))
                if (hit.collider != null && hit.collider.GetComponentInParent<BlockProperties>() is BlockProperties b && b != own && added.Contains(b))
                    return true;
            return false;
        }

        /// <summary>Draws the minimap (or the race view) at this many pixels.</summary>
        public void Render(int width, int height, bool raceView = false)
        {
            if (cam == null || width < 8 || height < 8) return;
            ref var rt = ref (raceView ? ref bigRt : ref miniRt);
            if (rt == null || rt.width != width || rt.height != height)
            {
                if (rt != null) { cam.targetTexture = null; rt.Release(); UnityEngine.Object.Destroy(rt); }
                rt = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32) { antiAliasing = 4, name = "Couch Party map" };
                rt.Create();
            }
            ColourBy(raceView);
            FollowLoose();
            Use(raceView ? big : mini);
            cam.targetTexture = rt;
            bool fog = RenderSettings.fog;
            RenderSettings.fog = false;          // the level's fog would grey the map out
            try { cam.Render(); }
            finally { RenderSettings.fog = fog; cam.targetTexture = null; }
        }

        /// <summary>Adds a point to a player's run, with the speed there.</summary>
        public void Track(object player, int index, Vector3 pos, float kmh)
        {
            if (lineMat == null) return;
            if (!trails.TryGetValue(player, out var t) || t == null)
                trails[player] = t = NewTrail(index);
            if (t.Points.Count > 0 && (pos - t.Points[t.Points.Count - 1]).sqrMagnitude < 1f) return;    // every metre or so
            if (t.Points.Count > 0 && (pos - t.Points[t.Points.Count - 1]).sqrMagnitude > 60f * 60f)      // respawned
            {
                EndRun(player);
                trails[player] = t = NewTrail(index);
            }
            t.Points.Add(pos);
            t.Speeds.Add(kmh);
            if (t.Points.Count > 4000) { t.Points.RemoveAt(0); t.Speeds.RemoveAt(0); }
            Rebuild(t);
        }

        Trail NewTrail(int index)
        {
            var t = new Trail { Player = index, Mesh = new Mesh { name = "Couch Party trail" }, Go = new GameObject("Couch Party trail") { layer = layer } };
            t.Lift = Lift + LiftStep * (Mathf.Abs(index) % 8);     // until Rank says who was ahead
            t.Mesh.MarkDynamic();
            t.Go.transform.SetParent(world.transform, false);
            t.Go.AddComponent<MeshFilter>().sharedMesh = t.Mesh;
            var r = t.Go.AddComponent<MeshRenderer>();
            r.sharedMaterial = lineMat;
            r.shadowCastingMode = ShadowCastingMode.Off;
            r.receiveShadows = false;
            return t;
        }

        static readonly Color FootGreen = new Color32(40, 215, 70, 255);     // the X of a player who left the car
        static readonly Color FootGrey = new Color32(58, 60, 66, 255);       // the way the driver went from there

        /// <summary>Adds a point to the way a player's driver went after leaving the car (pressed Y):
        /// a thin dark grey line, from the green X on (the user, 2026-11-28: "show the trajectory of
        /// the ragdoll driver... since the ragdoll can still finish, we want to know where it went and
        /// if it crossed finish line"; green at first, then "or how about dark gray trace").</summary>
        public void TrackFoot(object player, int index, Vector3 pos)
        {
            if (lineMat == null) return;
            if (!feet.TryGetValue(player, out var t) || t == null)
            {
                feet[player] = t = NewTrail(index);
                t.Foot = true;
            }
            if (t.Points.Count > 0 && (pos - t.Points[t.Points.Count - 1]).sqrMagnitude < 0.25f) return;
            if (t.Points.Count > 3000) return;
            t.Points.Add(pos);
            t.Speeds.Add(0f);
            Rebuild(t);
        }

        /// <summary>A player's run is over (back at the start, or gone): it joins the earlier runs.</summary>
        public void EndRun(object player)
        {
            if (feet.TryGetValue(player, out var f) && f != null)
            {
                feet.Remove(player);
                if (f.Points.Count < 3) Drop(f);
                else { f.Old = true; f.Lift = Lift - LiftStep; runs.Add(f); Rebuild(f); }
            }
            if (!trails.TryGetValue(player, out var t) || t == null) return;
            trails.Remove(player); lastHitOf.Remove(player); lastWheelOf.Remove(player);
            if (t.Points.Count < 15) { Drop(t); return; }    // hardly moved: not a run
            t.Old = true;
            t.Lift = Lift - LiftStep;
            runs.Add(t);
            while (runs.Count > MaxRuns) { Drop(runs[0]); runs.RemoveAt(0); }
            Rebuild(t);
        }

        static void Drop(Trail t)
        {
            UnityEngine.Object.Destroy(t.Go);
            UnityEngine.Object.Destroy(t.Mesh);
            if (t.Cross != null) UnityEngine.Object.Destroy(t.Cross);
            foreach (var h in t.Hits) DropHit(h);
            t.Hits.Clear();
        }

        static void DropHit(GameObject hit)
        {
            if (hit == null) return;
            var f = hit.GetComponent<MeshFilter>();
            if (f != null && f.sharedMesh != null) UnityEngine.Object.Destroy(f.sharedMesh);
            UnityEngine.Object.Destroy(hit);
        }

        /// <summary>Which of the latest runs lies on top where two cars drove the same line at the
        /// same height: the first of `best` (the round's players, best first), then the next.
        /// Where the heights differ the higher trail is on top anyway.</summary>
        public void Rank(IList<object> best)
        {
            for (int i = 0; i < best.Count; i++)
            {
                float lift = Lift + LiftStep * (best.Count - 1 - i);
                if (trails.TryGetValue(best[i], out var t) && t != null) { t.Lift = lift; Rebuild(t); }
                if (feet.TryGetValue(best[i], out var f) && f != null) { f.Lift = lift; Rebuild(f); }
            }
        }

        /// <summary>How far a player's current run got, metres (about).</summary>
        public int Length(object player) => trails.TryGetValue(player, out var t) && t != null ? t.Points.Count : 0;

        /// <summary>The player's current run ended here: a crash X (green if the driver left the car
        /// by choice). It belongs to the run: faded and hidden with it once it's an earlier run.</summary>
        public void Cross(object player, int index, Vector3 pos, bool ejected)
        {
            if (crossMat == null || lineMat == null) return;
            if (!trails.TryGetValue(player, out var t) || t == null) trails[player] = t = NewTrail(index);
            if (t.Cross != null) return;
            t.Cross = AddCross(pos, ejected);
            t.CrossOut = ejected;
            t.MarksAs = -1;
            Rebuild(t);
        }

        /// <summary>Whether the player's current run has its crash X in the map world.</summary>
        public bool HasCross(object player) => trails.TryGetValue(player, out var t) && t != null && t.Cross != null;

        /// <summary>The player's car rammed another here: a small burst on the map, its middle in
        /// the rammer's colour (the user, 2026-12-05: "would be fun to know where someone rammed
        /// another car"). It belongs to the rammer's run, like the crash X.</summary>
        /// <param name="obstacle">the car hit a loose obstacle (a cone, a hay bale...), not a car:
        /// a smaller orange burst without the dot (the user, 2026-12-05: the map shows where the
        /// obstacles ended up, so "one more indicator for where the player crashed into an
        /// obstacle... a bit different than car hits, maybe smaller or different color")</param>
        /// <param name="cat">the car hit a cat (one of the game's animals): a pink heart (the user,
        /// 2026-12-05: "the trace should show hitting a cat, and this should be indicated by a pink
        /// heart"), lying flat like the other marks, its point to the south</param>
        /// <param name="wheel">not a hit: the car lost a wheel here while still racing (the user,
        /// 2026-12-08: "let's give lost wheels an icon on the after game map too"): a wheel's
        /// outline in dashes</param>
        /// <param name="other">a car-to-car hit's other player, the one who got rammed: a wheel
        /// they lose in it is ringed around this mark too</param>
        public void Hit(object player, Vector3 pos, bool obstacle = false, bool cat = false, bool wheel = false, object other = null)
        {
            if (lineMat == null || !trails.TryGetValue(player, out var t) || t == null || t.Hits.Count >= 80) return;
            var go = new GameObject("Couch Party hit") { layer = layer };
            go.transform.SetParent(world.transform, false);
            Vector3 at = pos + Down + Vector3.up * (Lift + 0.7f);
            // A wheel mostly comes off in a hit, and its ring belongs around that hit's mark, not
            // beside it (the user, 2026-12-08: the two "did not sit on each other perfectly": the hit
            // is marked where the cars or the obstacle touched, the wheel where the car's middle was
            // a frame later). So a ring takes the place of a hit the same player was in a moment
            // before, and lies a little lower, so a burst wider than the ring covers it cleanly.
            float now = Time.time;
            bool Fresh((GameObject go, float t) m, Vector3 here) =>
                m.go != null && now >= m.t && now - m.t <= SameMoment && (m.go.transform.position - here).sqrMagnitude <= SamePlace * SamePlace;
            if (wheel)
            {
                if (lastHitOf.TryGetValue(player, out var hit) && Fresh(hit, at)) at = hit.go.transform.position;
                at += Vector3.down * 0.1f;
                lastWheelOf[player] = (go, now);
            }
            else
            {
                // ... and the other way round, should the wheel be noticed first.
                foreach (var who in new[] { player, other })
                {
                    if (who == null) continue;
                    if (lastWheelOf.TryGetValue(who, out var ring) && Fresh(ring, at)) ring.go.transform.position = at + Vector3.down * 0.1f;
                    lastHitOf[who] = (go, now);
                }
            }
            go.transform.position = at;
            go.AddComponent<MeshFilter>().sharedMesh = wheel ? Wheel(WheelSize) : cat ? Heart(HeartSize, CatPink) : obstacle
                ? Burst(ObstacleBurstSize, 6, ObstacleOrange, null)
                : Burst(BurstSize, 8, Color.white, PlayerColours[Mathf.Abs(t.Player) % PlayerColours.Length]);
            var r = go.AddComponent<MeshRenderer>();
            r.sharedMaterial = lineMat;
            r.shadowCastingMode = ShadowCastingMode.Off;
            r.receiveShadows = false;
            t.Hits.Add(go);
            t.MarksAs = -1;
            Rebuild(t);
        }

        // Each player's latest hit mark and lost wheel ring, and how near in time (s) and place (m)
        // the two must be to count as one event. Marks that are gone (a new run) read as null.
        readonly Dictionary<object, (GameObject go, float t)> lastHitOf = new Dictionary<object, (GameObject, float)>(),
                                                               lastWheelOf = new Dictionary<object, (GameObject, float)>();
        const float SameMoment = 0.5f, SamePlace = 15f;

        const float BurstSize = 7f;     // m across, dark rim included (the crash X is 9)

        const float ObstacleBurstSize = 4f;
        static readonly Color ObstacleOrange = new Color32(255, 140, 30, 255);

        const float HeartSize = 5f;
        static readonly Color CatPink = new Color32(255, 105, 180, 255);

        const float WheelSize = 5.8f;
        static readonly Color WheelLight = new Color32(230, 232, 237, 255);

        /// <summary>A lost wheel's mark, lying flat, `size` m across: only a wheel's outline, five
        /// light dashes with a dark rim, the middle empty. A whole tyre with a red minus came first
        /// (the user chose it from six mockups, 2026-12-08), but a wheel mostly comes off where the
        /// car hit something, and on top of that hit's burst it was "a bit too much": so the outline,
        /// and wide enough (4.2 m inside) that an obstacle's burst (4 m) shows through it.</summary>
        static Mesh Wheel(float size)
        {
            var v = new List<Vector3>();
            var c = new List<Color>();
            var idx = new List<int>();
            void Dash(float mid, float half, float inner, float outer, float y, Color col)
            {
                const int n = 8;
                int at = v.Count;
                for (int i = 0; i <= n; i++)
                {
                    float a = (mid - half + 2f * half * i / n) * Mathf.Deg2Rad, sa = Mathf.Sin(a), ca = Mathf.Cos(a);
                    v.Add(new Vector3(outer * sa, y, outer * ca)); c.Add(col);
                    v.Add(new Vector3(inner * sa, y, inner * ca)); c.Add(col);
                }
                for (int i = 0; i < n; i++)
                {
                    int o = at + i * 2;     // outer, inner, the next outer, the next inner
                    idx.Add(o); idx.Add(o + 2); idx.Add(o + 3);
                    idx.Add(o); idx.Add(o + 3); idx.Add(o + 1);
                }
            }
            float R = size / 2;
            for (int i = 0; i < WheelDashes; i++)
            {
                float mid = 180f + i * 360f / WheelDashes;      // one dash to the south, a gap to the north
                Dash(mid, WheelDashHalf + WheelRimDeg, R * WheelRimInner, R, 0f, new Color(0.08f, 0.08f, 0.1f, 0.9f));
                Dash(mid, WheelDashHalf, R * WheelInner, R * WheelOuter, 0.05f, WheelLight);
            }
            var m = new Mesh { name = "Couch Party lost wheel" };
            m.SetVertices(v);
            m.SetColors(c);
            m.SetTriangles(idx, 0);
            m.RecalculateBounds();
            return m;
        }

        // The outline's measures, shared with the legend's picture (MapOverlay): five dashes of 40
        // degrees, the dark rim 3.4 degrees longer at each end; radii as parts of the whole.
        internal const int WheelDashes = 5;
        internal const float WheelDashHalf = 20f, WheelRimDeg = 3.4f, WheelRimInner = 0.724f, WheelInner = 0.776f, WheelOuter = 0.948f;

        /// <summary>A heart lying flat, `size` m across, its point towards -z (the south, where
        /// the race view starts from): a dark rim and `fill`.</summary>
        static Mesh Heart(float size, Color fill)
        {
            var v = new List<Vector3>();
            var c = new List<Color>();
            var idx = new List<int>();
            void Shape(float scale, float y, Color col)
            {
                const int n = 48;
                int at = v.Count;
                v.Add(new Vector3(0f, y, -2f * scale)); c.Add(col);       // a point every part of the outline is in sight of
                for (int i = 0; i < n; i++)
                {
                    float a = i * 2f * Mathf.PI / n, sa = Mathf.Sin(a);
                    float x = 16f * sa * sa * sa;
                    float z = 13f * Mathf.Cos(a) - 5f * Mathf.Cos(2 * a) - 2f * Mathf.Cos(3 * a) - Mathf.Cos(4 * a);
                    v.Add(new Vector3(x * scale, y, z * scale)); c.Add(col);
                }
                for (int i = 0; i < n; i++) { idx.Add(at); idx.Add(at + 1 + i); idx.Add(at + 1 + (i + 1) % n); }
            }
            float k = size / 32f;       // the curve is 32 across
            Shape(k, 0f, new Color(0.08f, 0.08f, 0.1f, 0.9f));
            Shape(k * 0.8f, 0.06f, fill);
            var m = new Mesh { name = "Couch Party cat" };
            m.SetVertices(v);
            m.SetColors(c);
            m.SetTriangles(idx, 0);
            m.RecalculateBounds();
            return m;
        }

        /// <summary>A burst lying flat, `size` m across with `points` points: a dark rim, `fill`,
        /// and a dot in `dot` if given.</summary>
        static Mesh Burst(float size, int points, Color fill, Color? dot)
        {
            var v = new List<Vector3>();
            var c = new List<Color>();
            var idx = new List<int>();
            void Star(float outer, float inner, int n, float y, Color col)
            {
                int at = v.Count;
                v.Add(new Vector3(0f, y, 0f)); c.Add(col);
                for (int i = 0; i < n * 2; i++)
                {
                    float a = i * Mathf.PI / n, r = i % 2 == 0 ? outer : inner;
                    v.Add(new Vector3(r * Mathf.Sin(a), y, r * Mathf.Cos(a))); c.Add(col);
                }
                for (int i = 0; i < n * 2; i++) { idx.Add(at); idx.Add(at + 1 + i); idx.Add(at + 1 + (i + 1) % (n * 2)); }
            }
            float R = size / 2;
            Star(R, R * 0.56f, points, 0f, new Color(0.08f, 0.08f, 0.1f, 0.9f));
            Star(R * 0.84f, R * 0.42f, points, 0.06f, fill);
            if (dot is Color d) Star(R * 0.34f, R * 0.34f * Mathf.Cos(Mathf.PI / 12), 12, 0.12f, d);     // a dot
            var m = new Mesh { name = "Couch Party hit" };
            m.SetVertices(v);
            m.SetColors(c);
            m.SetTriangles(idx, 0);
            m.RecalculateBounds();
            return m;
        }

        /// <summary>A trail's crash X and hit marks: in the race view only, with their run; an
        /// earlier run's are see-through like its trail (the user, 2026-12-05: "the previous run's
        /// crash X's should have the same transparency as the previous run's traces"), the X flat
        /// (only its face: the body's sides would show through each other).</summary>
        void Marks(Trail t, bool on)
        {
            int state = !on ? 0 : t.Old ? 2 : 1;
            if (state == t.MarksAs) return;
            t.MarksAs = state;
            if (t.Cross != null)
            {
                t.Cross.SetActive(on);
                foreach (var r in t.Cross.GetComponentsInChildren<MeshRenderer>(true))
                {
                    if (r.gameObject.name == "side") r.gameObject.SetActive(!t.Old);
                    else r.sharedMaterial = t.Old ? (t.CrossOut ? outFadeMat : crossFadeMat) : (t.CrossOut ? outMat : crossMat);
                }
            }
            foreach (var h in t.Hits)
            {
                if (h == null) continue;
                h.SetActive(on);
                h.GetComponent<MeshRenderer>().sharedMaterial = t.Old ? fadeMat : lineMat;
            }
        }

        /// <summary>Players no longer in the game: their runs join the earlier runs.</summary>
        public void Keep(ICollection<object> players)
        {
            foreach (var k in trails.Keys.Concat(feet.Keys).Where(k => !players.Contains(k)).Distinct().ToList()) EndRun(k);
        }

        void ColourBy(bool player)
        {
            if (player == byPlayer) return;
            byPlayer = player;
            foreach (var t in trails.Values) Rebuild(t);
            foreach (var t in feet.Values) Rebuild(t);
            foreach (var t in runs) Rebuild(t);
        }

        static Color SpeedColour(float kmh)
        {
            float t = Mathf.Clamp01(kmh / VMax) * (SpeedRamp.Length - 1);
            int i = Mathf.Min(SpeedRamp.Length - 2, Mathf.FloorToInt(t));
            return Color.Lerp(SpeedRamp[i], SpeedRamp[i + 1], t - i);
        }

        /// <summary>A flat ribbon along the trail's points, level across, in the map world. On the
        /// minimap only current runs, coloured by speed; in the race view every run in its player's
        /// colour, earlier runs faded and thinner.</summary>
        void Rebuild(Trail t)
        {
            t.Mesh.Clear();
            bool shown = t.Old ? byPlayer && showEarlier : true;
            t.Go.SetActive(shown);
            Marks(t, shown && byPlayer);
            int n = t.Points.Count;
            if (n < 2 || !shown) return;
            var line = t.Go.GetComponent<MeshRenderer>();
            var mat = t.Old ? oldLineMat : lineMat;
            if (line.sharedMaterial != mat) line.sharedMaterial = mat;
            var pc = PlayerColours[Mathf.Abs(t.Player) % PlayerColours.Length];
            // As wide as the soapbox, earlier runs too (the user, 2026-12-05; it was 2.2 m plus
            // edges, earlier runs thinner). Four vertices across: in the race view a dark edge
            // either side of the colour, inside that width, so a trail reads on any road, grass
            // or background.
            float total = t.Foot ? carWidth * 0.5f : carWidth;
            float edge = byPlayer ? total * 0.15f : 0f;
            float width = total - 2 * edge;
            var dark = new Color(0.08f, 0.08f, 0.1f, t.Old ? FadeAlpha : 0.9f);
            var v = new Vector3[n * 4];
            var c = new Color[n * 4];
            var idx = new int[(n - 1) * 18];
            for (int i = 0; i < n; i++)
            {
                var a = t.Points[Mathf.Max(0, i - 1)];
                var b = t.Points[Mathf.Min(n - 1, i + 1)];
                var dir = b - a;
                dir.y = 0;
                var across = dir.sqrMagnitude > 1e-4f ? Vector3.Cross(Vector3.up, dir.normalized) : Vector3.right;
                var p = t.Points[i] + Down + Vector3.up * t.Lift;
                float outer = width / 2 + edge, inner = width / 2;
                v[4 * i] = p - across * outer;
                v[4 * i + 1] = p - across * inner;
                v[4 * i + 2] = p + across * inner;
                v[4 * i + 3] = p + across * outer;
                var col = byPlayer ? new Color(pc.r, pc.g, pc.b, t.Old ? FadeAlpha : 1f) : SpeedColour(t.Speeds[i]);
                if (t.Foot) col = new Color(FootGrey.r, FootGrey.g, FootGrey.b, t.Old ? 0.5f : 1f);
                c[4 * i] = c[4 * i + 3] = byPlayer ? dark : col;
                c[4 * i + 1] = c[4 * i + 2] = col;
            }
            for (int i = 0; i < n - 1; i++)
                for (int s = 0; s < 3; s++)
                {
                    int k = 18 * i + 6 * s, a = 4 * i + s, b = a + 4;
                    idx[k] = a; idx[k + 1] = b; idx[k + 2] = a + 1;
                    idx[k + 3] = a + 1; idx[k + 4] = b; idx[k + 5] = b + 1;
                }
            t.Mesh.vertices = v;
            t.Mesh.colors = c;
            t.Mesh.triangles = idx;
            t.Mesh.RecalculateBounds();
        }

        /// <summary>A gift still to collect, as in the web viewer: a gold gem where it stands and a
        /// tall see-through gold beacon above it; both hide behind the track like anything else.
        /// Made hidden; the race view shows the ones still to collect.</summary>
        public GameObject AddGift(Vector3 pos)
        {
            if (giftMat == null) return null;
            var root = new GameObject("Couch Party gift") { layer = layer };
            root.transform.SetParent(world.transform, false);
            root.transform.position = pos + Down;
            GameObject Part(PrimitiveType shape, Material mat, Vector3 at, Vector3 scale, Quaternion rot)
            {
                var g = GameObject.CreatePrimitive(shape);
                var col = g.GetComponent<Collider>();
                if (col != null) UnityEngine.Object.Destroy(col);
                g.layer = layer;
                g.transform.SetParent(root.transform, false);
                g.transform.localPosition = at;
                g.transform.localRotation = rot;
                g.transform.localScale = scale;
                var r = g.GetComponent<MeshRenderer>();
                r.sharedMaterial = mat;
                r.shadowCastingMode = ShadowCastingMode.Off;
                r.receiveShadows = false;
                return g;
            }
            Part(PrimitiveType.Cube, giftMat, Vector3.zero, Vector3.one * 2.6f, Quaternion.Euler(45f, 0f, 45f));   // a gem
            Part(PrimitiveType.Cylinder, beaconMat, Vector3.up * 31f, new Vector3(0.6f, 30f, 0.6f), Quaternion.identity);   // 60 m
            root.SetActive(false);
            return root;
        }

        /// <summary>Where a car crashed: a red X standing on the track as a solid thing, 9 m across
        /// and 1.6 m high, its arms fixed to the world (the user, 2026-11-28: the cross "should also
        /// be horizontal and keep its orientation", then "should be a 3d icon, and maybe a bit
        /// smaller. make it 75% of current size": 12 m before). The materials here have no
        /// lighting, so the depth is drawn: dark red bars with a bright red face on top. It turns
        /// and grows with the view and hides behind the track like anything else.</summary>
        GameObject AddCross(Vector3 pos, bool ejected = false)
        {
            // Green where the player left the car by choice (Y), red for a crash.
            Material face = ejected ? outMat : crossMat, side = ejected ? outSideMat : crossSideMat;
            if (crossMat == null) return null;
            var root = new GameObject("Couch Party crash") { layer = layer };
            root.transform.SetParent(world.transform, false);
            root.transform.position = pos + Down;
            void Bar(string name, Material mat, float yaw, float y, Vector3 scale)
            {
                var g = GameObject.CreatePrimitive(PrimitiveType.Cube);
                g.name = name;
                var col = g.GetComponent<Collider>();
                if (col != null) UnityEngine.Object.Destroy(col);
                g.layer = layer;
                g.transform.SetParent(root.transform, false);
                g.transform.localPosition = Vector3.up * y;
                g.transform.localRotation = Quaternion.Euler(0f, yaw, 0f);
                g.transform.localScale = scale;
                var r = g.GetComponent<MeshRenderer>();
                r.sharedMaterial = mat;
                r.shadowCastingMode = ShadowCastingMode.Off;
                r.receiveShadows = false;
            }
            foreach (float yaw in new[] { 45f, -45f })
            {
                Bar("side", side, yaw, 0.8f, new Vector3(CrossSize, 1.6f, 1.7f));          // the body
                Bar("face", face, yaw, 1.65f, new Vector3(CrossSize - 0.3f, 0.12f, 1.4f));     // its face
            }
            return root;
        }

        const float CrossSize = 9f;

        public int Runs => runs.Count;

        public void Destroy()
        {
            foreach (var t in trails.Values.Concat(feet.Values).Concat(runs))
            {
                UnityEngine.Object.Destroy(t.Mesh);
                foreach (var h in t.Hits) DropHit(h);
            }
            feet.Clear();
            trails.Clear(); lastHitOf.Clear(); lastWheelOf.Clear();
            runs.Clear();
            foreach (var l in loose.Values)
                foreach (var (_, copy) in l.Copies) DropCopy(copy);
            loose.Clear();
            if (cam != null) cam.targetTexture = null;
            foreach (var rt in new[] { miniRt, bigRt })
                if (rt != null) { rt.Release(); UnityEngine.Object.Destroy(rt); }
            miniRt = bigRt = null;
            if (world != null) UnityEngine.Object.Destroy(world);
            foreach (var m in new[] { lineMat, oldLineMat, fadeMat, matteMat, pipeMat, fieldMat, giftMat, beaconMat, crossMat, crossSideMat,
                                      outMat, outSideMat, crossFadeMat, outFadeMat })
                if (m != null) UnityEngine.Object.Destroy(m);
        }
    }
}
