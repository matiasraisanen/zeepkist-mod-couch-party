using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

// What the race view (MapOverlay, Map3D) needs to read the game: which blocks are road, what surface a
// point is, a material's colour, the adventure's gifts. Copied from the Cartographer, the track builder's
// mod, where the race view was written; that mod has the full versions (dumps for the builder).
namespace CouchParty
{
    /// <summary>Which of the game's blocks are road pieces and terrain (from the editor's folder tree).</summary>
    internal static class MapPieces
    {
        /// <summary>Block IDs in the editor's Roads folders (the folder tree, as in the block dump).</summary>
        internal static List<int> RoadBlockIds(object list)
        {
            var ids = new List<int>();
            var root = Access.Get<Component>(list, "globalBlocksFolder");
            if (Access.List(root, "folders") is IList top)
                foreach (var f in top.OfType<Component>())
                    if (f.gameObject.name.IndexOf("Road", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        f.gameObject.name.IndexOf("Wallride", StringComparison.OrdinalIgnoreCase) >= 0)
                        Collect(f, ids, 0);
            return ids.Distinct().OrderBy(i => i).ToList();
        }

        /// <summary>
        /// Every piece a car drives on, for the map and the scans: the editor's Road and Wallride
        /// folders, the Tubes (pipes are driven through), start / finish / checkpoint / booster
        /// pieces wherever they are filed, and retired road and wallride pieces that are in no
        /// folder any more but still in old levels (the adventure's "17 - Wallride -old").
        /// </summary>
        internal static HashSet<int> MapPieceIds(object list)
        {
            var ids = new HashSet<int>(RoadBlockIds(list));
            var root = Access.Get<Component>(list, "globalBlocksFolder");
            var inFolders = new List<int>();
            if (root != null) Collect(root, inFolders, 0);
            var folderSet = new HashSet<int>(inFolders);
            if (Access.List(root, "folders") is IList top)
                foreach (var f in top.OfType<Component>())
                    if (f != null && f.gameObject.name.IndexOf("Tube", StringComparison.OrdinalIgnoreCase) >= 0)
                    { var tubes = new List<int>(); Collect(f, tubes, 0); ids.UnionWith(tubes); }
            if (Access.List(list, "blocks") is IList catalog)
                for (int id = 0; id < catalog.Count; id++)
                {
                    if (!(catalog[id] is Component prefab) || prefab == null) continue;
                    if (Access.Get(prefab, "isStart", false) || Access.Get(prefab, "isFinish", false) ||
                        (Access.Get(prefab, "isCheckpoint", false) && prefab.gameObject.name.IndexOf("Ring", StringComparison.OrdinalIgnoreCase) < 0))
                    { ids.Add(id); continue; }
                    if (folderSet.Contains(id)) continue;
                    // prefab names read "17 - Wallride -old", "41 - RdCrv 2 Bnk To Slp Dn ((Old))"
                    string pn = prefab.gameObject.name;
                    if (pn.IndexOf("Wallride", StringComparison.OrdinalIgnoreCase) >= 0 || pn.Contains(" - Rd") || pn.Contains(" - Road") ||
                        pn.Contains(" - Pipe") || pn.StartsWith("Rd") || pn.StartsWith("Road"))
                        ids.Add(id);
                }
            return ids;
        }

        /// <summary>Block IDs under the editor's top-level folders whose names contain `name`.</summary>
        internal static List<int> FolderBlockIds(object list, params string[] names)
        {
            var ids = new List<int>();
            var root = Access.Get<Component>(list, "globalBlocksFolder");
            if (Access.List(root, "folders") is IList top)
                foreach (var f in top.OfType<Component>())
                    if (f != null && names.Any(n => f.gameObject.name.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0))
                        Collect(f, ids, 0);
            return ids.Distinct().ToList();
        }

        internal static void Collect(Component folder, List<int> ids, int depth)
        {
            if (folder == null || depth > 10) return;
            if (Access.List(folder, "blocks") is IList bl)
                foreach (var b in bl.OfType<Component>())
                    if (Access.Get(b, "blockID", -1) is int id && id >= 0) ids.Add(id);
            if (Access.List(folder, "folders") is IList sub)
                foreach (var f in sub.OfType<Component>()) Collect(f, ids, depth + 1);
        }
    }

    /// <summary>The adventure's collectible gifts: which ones the player still has to find.</summary>
    internal static class MapGifts
    {
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        /// <summary>The game's gift manager (it lives on a persistent object).</summary>
        internal static object Gifts()
        {
            var all = Resources.FindObjectsOfTypeAll<GiftsManager>();
            return all.FirstOrDefault(g => g != null && g.gameObject.scene.IsValid()) ?? all.FirstOrDefault();
        }

        /// <summary>Has this player got the gift already? null when the game won't say.</summary>
        internal static bool? Unlocked(object gifts, int type, int index)
        {
            try
            {
                var m = gifts?.GetType().GetMethod("IsGiftAlreadyUnlocked", Any);
                return m == null ? (bool?)null : (bool)m.Invoke(m.IsStatic ? null : gifts, new object[] { type, index });
            }
            catch { return null; }
        }

        /// <summary>The cosmetic a gift gives, and the gift type's name.</summary>
        internal static (string item, string typeName) Describe(object gifts, int type, int index)
        {
            string item = "", name = "";
            try
            {
                var first = gifts?.GetType().GetMethod("GetFirstGiftItem", Any);
                if (first?.Invoke(first.IsStatic ? null : gifts, new object[] { type, index }) is Component c && c != null) item = c.gameObject.name;
            }
            catch { }
            try
            {
                var tn = gifts?.GetType().GetMethod("GetGiftTypeName", Any);
                name = tn?.Invoke(tn.IsStatic ? null : gifts, new object[] { type }) as string ?? "";
            }
            catch { }
            return (item, name);
        }
    }

    /// <summary>
    /// What surface something is (road, grass, sand, ice...), the way the car's wheels find it:
    /// the hit collider's renderer, the material of the sub-mesh the hit triangle belongs to, and
    /// the game's MaterialHolder for that material (MaterialManager.GetMaterialHolderFromMaterial):
    /// materialID (the number a level file stores per painted part, "pN"), its name, and its
    /// particle type (Tarmac, Grass, Sand, Ice, Snow, Wood, Metal, Mud, Flesh, Soap).
    /// </summary>
    internal static class Surfaces
    {
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        public struct Info
        {
            public int Id;            // materialID; -1 when the game has no holder for the material
            public string Name;       // the holder's name (or the material's)
            public string Particle;   // SurfaceParticleType, e.g. "Grass"; "" when unknown
        }

        static readonly Dictionary<Material, Info> Known = new Dictionary<Material, Info>();
        static readonly List<Material> Buffer = new List<Material>();
        static object manager;
        static MethodInfo holderOf;
        static bool reported;

        static object Manager()
        {
            if (manager is UnityEngine.Object o && o != null) return manager;
            manager = typeof(MaterialManager).GetField("Instance", AnyStatic)?.GetValue(null) as UnityEngine.Object;
            if (manager == null) manager = UnityEngine.Object.FindObjectOfType<MaterialManager>();
            // GetMaterialHolderFromMaterial is static in the game.
            if (manager != null && holderOf == null)
                holderOf = typeof(MaterialManager).GetMethod("GetMaterialHolderFromMaterial", Any | AnyStatic);
            if ((manager == null || holderOf == null) && !reported)
            {
                reported = true;
                Plugin.Log.LogWarning($"Surfaces: MaterialManager {(manager != null)}, lookup {(holderOf != null)}: surfaces by material name only.");
            }
            return manager;
        }

        public static Info Of(Material m)
        {
            if (m == null) return new Info { Id = -1, Name = "", Particle = "" };
            if (Known.TryGetValue(m, out var info)) return info;
            object holder = null;
            try
            {
                var mgr = Manager();
                if (mgr != null && holderOf != null) holder = holderOf.Invoke(holderOf.IsStatic ? null : mgr, new object[] { m });
            }
            catch (Exception e)
            {
                if (!reported) { reported = true; Plugin.Log.LogWarning($"Surfaces: lookup failed: {(e.InnerException ?? e).Message}"); }
            }
            info = FromHolder(holder);
            // The game's error holder, or no answer: match the material against the holders
            // ourselves (the same material, or the same name: "3P - Leaves" is "11 - Leaves").
            if (info.Id < 0 || info.Name == "" || ReferenceEquals(holder, Access.Get<object>(Manager(), "errorMaterialHolder")))
            {
                var byList = ByList(m);
                if (byList != null) info = FromHolder(byList);
            }
            if (info.Id < 0) info.Name = m.name.Replace(" (Instance)", "");
            Known[m] = info;
            return info;
        }

        static Dictionary<string, object> byName;

        static string Bare(string name)
        {
            name = name.Replace(" (Instance)", "").Trim();
            int dash = name.IndexOf(" - ", StringComparison.Ordinal);
            return (dash >= 0 && dash <= 4 ? name.Substring(dash + 3) : name).Trim().ToLowerInvariant();
        }

        static object ByList(Material m)
        {
            var list = Access.List(Manager(), "holderList");
            if (list == null) return null;
            if (byName == null)
            {
                byName = new Dictionary<string, object>();
                foreach (var h in list)
                {
                    if (!(h is UnityEngine.Object ho) || ho == null) continue;
                    var hm = Access.Get<Material>(h, "material");
                    if (hm == m) return h;
                    byName[Bare(ho.name)] = h;
                    if (hm != null && !byName.ContainsKey(Bare(hm.name))) byName[Bare(hm.name)] = h;
                }
            }
            foreach (var h in list)
                if (h != null && Access.Get<Material>(h, "material") == m) return h;
            return byName.TryGetValue(Bare(m.name), out var found) ? found : null;
        }

        public static Info FromHolder(object holder)
        {
            if (!(holder is UnityEngine.Object h) || h == null) return new Info { Id = -1, Name = "", Particle = "" };
            return new Info
            {
                Id = Access.Get(holder, "materialID", -1),
                Name = h.name,
                Particle = Access.Get<object>(holder, "particle")?.ToString() ?? "",
            };
        }

        /// <summary>The material under a ray hit, as the wheels see it.</summary>
        public static Material MaterialAt(RaycastHit hit)
        {
            var col = hit.collider;
            if (col == null) return null;
            var rend = col.GetComponent<Renderer>();
            if (rend == null) return null;
            rend.GetSharedMaterials(Buffer);
            if (Buffer.Count == 0) return null;
            int sub = 0;
            if (col is MeshCollider mc && mc.sharedMesh != null && hit.triangleIndex >= 0)
                sub = SubMeshOf(mc.sharedMesh, hit.triangleIndex);
            return Buffer[Mathf.Clamp(sub, 0, Buffer.Count - 1)];
        }

        public static Info At(RaycastHit hit) => Of(MaterialAt(hit));

        /// <summary>Which sub-mesh a triangle (index into the whole mesh) belongs to.</summary>
        public static int SubMeshOf(Mesh mesh, int triangle)
        {
            int index = triangle * 3;
            try
            {
                for (int i = 0; i < mesh.subMeshCount; i++)
                {
                    var d = mesh.GetSubMesh(i);
                    if (d.topology == MeshTopology.Triangles && index >= d.indexStart && index < d.indexStart + d.indexCount) return i;
                }
            }
            catch { }
            return 0;
        }
    }

    /// <summary>A material's colour as it roughly looks.</summary>
    internal static class MapColour
    {
        /// <summary>A material's colour as it roughly looks (tint times texture average); null if neither.</summary>
        public static Color? Of(Material m)
        {
            if (m == null) return null;
            try
            {
                Color? tint = null;
                foreach (var prop in new[] { "_Color", "_BaseColor", "_MainColor", "_Tint" })
                    if (m.HasProperty(prop)) { tint = m.GetColor(prop); break; }
                Texture tex = null;
                foreach (var prop in new[] { "_MainTex", "_BaseMap", "_Albedo", "_BaseColorMap" })
                    if (m.HasProperty(prop) && m.GetTexture(prop) is Texture t && t != null) { tex = t; break; }
                Color? avg = Average(tex);
                if (tint == null && avg == null) return null;
                var c = (tint ?? Color.white) * (avg ?? Color.white);
                c.a = 1f;
                return c;
            }
            catch { return null; }
        }

        static readonly Dictionary<Texture, Color> Averages = new Dictionary<Texture, Color>();

        static Color? Average(Texture tex)
        {
            if (tex == null || !(tex is Texture2D)) return null;
            if (Averages.TryGetValue(tex, out var known)) return known;
            var prev = RenderTexture.active;
            RenderTexture cur = null;
            Texture2D px = null;
            try
            {
                // Halving step by step: each bilinear blit averages 2 x 2 pixels.
                cur = RenderTexture.GetTemporary(Mathf.Max(1, tex.width / 2), Mathf.Max(1, tex.height / 2), 0, RenderTextureFormat.ARGB32);
                Graphics.Blit(tex, cur);
                while (cur.width > 1 || cur.height > 1)
                {
                    var next = RenderTexture.GetTemporary(Mathf.Max(1, cur.width / 2), Mathf.Max(1, cur.height / 2), 0, RenderTextureFormat.ARGB32);
                    Graphics.Blit(cur, next);
                    RenderTexture.ReleaseTemporary(cur);
                    cur = next;
                }
                RenderTexture.active = cur;
                px = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                px.ReadPixels(new Rect(0, 0, 1, 1), 0, 0);
                px.Apply();
                var c = px.GetPixel(0, 0);
                Averages[tex] = c;
                return c;
            }
            catch { return null; }
            finally
            {
                RenderTexture.active = prev;
                if (cur != null) RenderTexture.ReleaseTemporary(cur);
                if (px != null) UnityEngine.Object.Destroy(px);
            }
        }
    }
}
