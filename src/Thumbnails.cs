using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace CouchParty
{
    /// <summary>
    /// Small pictures of outfits for Who's playing > Outfit.
    ///
    /// The game dresses its display cars (garage, player select) with `SetupModelCar.DoCarSetup(CosmeticsV16, ...)`.
    /// We copy one of those cars far below the map, dress the copy, take one picture with a camera that sees
    /// only that copy (its own layer and light), and delete the copy. One picture per frame, in Update (not in
    /// OnGUI). Pictures are kept by outfit key until the game closes.
    /// </summary>
    internal static class Thumbnails
    {
        public const int Width = 400, Height = 330;     // pixels (drawn at 194 x 160 reference size, so sharp at 4K)

        private const int Layer = 31;                   // a layer the camera sees alone
        private const float FieldOfView = 25f;
        private const float Margin = 1.06f;             // room around the car: 1 = touching the picture's edges
        // Where the camera looks from, in the car's own axes: front, left (-right) and above.
        private const float ViewFront = 0.75f, ViewLeft = 0.6f, ViewUp = 0.35f;
        private const float KeyLight = 1.3f, FillLight = 0.6f;
        // The same light on every screen: the scene's sky light, reflections, light probes and sun are swapped
        // for these while the picture is taken (the main menu and player select light the car differently).
        private static readonly Color Ambient = new Color(0.42f, 0.42f, 0.45f);
        private static readonly Color Reflection = new Color(0.5f, 0.5f, 0.52f);
        private static readonly Vector3 Hidden = new Vector3(0f, -20000f, 0f);
        private static readonly Color Background = new Color(0.17f, 0.02f, 0.02f, 1f);

        private static readonly Dictionary<string, RenderTexture> Pictures = new Dictionary<string, RenderTexture>();
        private static readonly Dictionary<string, Func<CosmeticsV16>> Pending = new Dictionary<string, Func<CosmeticsV16>>();
        private static readonly HashSet<string> Failed = new HashSet<string>();
        // Which display car each picture came from (SourceRank). Only 'Soapbox Model' (0) looks like the car in a race;
        // a picture from another one (the main menu has only the Ghost, which looks browner) is redrawn once it's loaded.
        private static readonly Dictionary<string, int> PictureRank = new Dictionary<string, int>();
        private static int _renderedRank;
        private static SetupModelCar _source;
        private static readonly HashSet<int> Rejected = new HashSet<int>();   // display cars whose parts aren't all inside them
        private static bool _noSourceLogged, _tryAgain;
        private static float _nextSearch;
        private static bool _renderersLogged;

        /// <summary>The picture for this outfit, or null while it's being made (or if it can't be).
        /// The first call queues it; `outfit` builds the cosmetics when its turn comes.</summary>
        public static Texture Get(string key, Func<CosmeticsV16> outfit)
        {
            if (string.IsNullOrEmpty(key) || Failed.Contains(key)) return null;
            if (Pictures.TryGetValue(key, out var rt) && rt != null && rt.IsCreated())
            {
                // Keep showing it while a better one is made.
                if (PictureRank.TryGetValue(key, out int rank) && rank > 0 && !Pending.ContainsKey(key) && BestSourceLoaded())
                    Pending[key] = outfit;
                return rt;
            }
            if (!Pending.ContainsKey(key)) Pending[key] = outfit;
            return null;
        }

        /// <summary>Called every frame: makes one queued picture.</summary>
        public static void Tick()
        {
            if (Pending.Count == 0) return;
            var (key, outfit) = (Pending.Keys.First(), Pending.Values.First());
            Pending.Remove(key);
            try
            {
                _tryAgain = false;
                var cos = outfit();
                if (cos == null) { Failed.Add(key); return; }
                var rt = Render(cos);
                if (rt == null)
                {
                    if (_tryAgain) Pending[key] = outfit;   // that display car couldn't be used: the next one gets a go
                    else if (_source != null && !Pictures.ContainsKey(key)) Failed.Add(key);
                    // No display car on this screen: asked again while the list is open, found on another screen.
                    return;
                }
                if (Pictures.TryGetValue(key, out var old) && old != null) old.Release();
                Pictures[key] = rt;
                PictureRank[key] = _renderedRank;
            }
            catch (Exception e)
            {
                if (!Pictures.ContainsKey(key)) Failed.Add(key);
                Plugin.Log.LogWarning($"Outfit picture failed: {(e.InnerException ?? e).Message}");
            }
        }

        private static RenderTexture Render(CosmeticsV16 cos)
        {
            var source = FindSource();
            if (source == null) return null;
            _renderedRank = SourceRank(source.gameObject.name);

            // An inactive holder keeps the copy asleep (no Awake) until it's in place.
            var holder = new GameObject("CouchParty outfit picture");
            holder.SetActive(false);
            holder.transform.position = Hidden;
            GameObject cameraObject = null, lightObject = null;
            bool fog = RenderSettings.fog;
            var ambientProbe = RenderSettings.ambientProbe;
            var reflectionMode = RenderSettings.defaultReflectionMode;
            var customReflection = RenderSettings.customReflection;
            float reflectionIntensity = RenderSettings.reflectionIntensity;
            var sceneLights = new List<(Light light, int mask)>();
            try
            {
                var copy = UnityEngine.Object.Instantiate(source.gameObject, holder.transform);
                copy.transform.localPosition = Vector3.zero;
                copy.transform.localRotation = Quaternion.identity;
                var car = copy.GetComponent<SetupModelCar>();
                if (car == null || !OnlyOwnParts(car))
                {
                    Rejected.Add(source.GetInstanceID());
                    _source = null;
                    _tryAgain = true;
                    _nextSearch = 0f;   // try the next display car right away
                    return null;
                }
                Access.Set(car, "displayErrorCosmetics", false);
                holder.SetActive(true);

                // DoCarSetup(cosmetics, doLights, isOnlineGhost, disableParticles)
                AccessTools.Method(typeof(SetupModelCar), "DoCarSetup").Invoke(car, new object[] { cos, false, false, true });
                SetLayer(copy, Layer);

                var renderers = copy.GetComponentsInChildren<Renderer>()
                    .Where(r => r.enabled && r.gameObject.activeInHierarchy && !(r is ParticleSystemRenderer)).ToList();
                // The online ghost's horn indicator ('Visible Horn', an orange horn icon next to the car) isn't part of the outfit.
                foreach (var horn in renderers.Where(x => InHorn(x.transform, copy.transform))) horn.enabled = false;
                if (!_renderersLogged)
                {
                    _renderersLogged = true;
                    Plugin.Debug("Outfit picture parts: " + string.Join(", ", renderers.Select(x => Path(x.transform, copy.transform) + (x.enabled ? "" : " (hidden)"))));
                }
                renderers.RemoveAll(x => !x.enabled);
                if (renderers.Count == 0)
                {
                    // Nothing visible on this display car (e.g. 'CameraMan Model'): try the next one.
                    Plugin.Debug($"Outfit pictures: the display car '{source.gameObject.name}' shows nothing; trying another.");
                    Rejected.Add(source.GetInstanceID());
                    _source = null;
                    _renderersLogged = false;
                    _tryAgain = true;
                    _nextSearch = 0f;   // try the next display car right away
                    return null;
                }

                var t = copy.transform;
                var from = (t.forward * ViewFront - t.right * ViewLeft + t.up * ViewUp).normalized;
                var look = Quaternion.LookRotation(-from, t.up);
                var (aim, distance) = Frame(renderers, look);

                lightObject = new GameObject("CouchParty outfit picture light");
                lightObject.transform.SetParent(holder.transform, false);
                var light = lightObject.AddComponent<Light>();
                light.type = LightType.Directional;
                light.intensity = KeyLight;
                light.shadows = LightShadows.None;
                light.cullingMask = 1 << Layer;
                lightObject.transform.rotation = Quaternion.LookRotation(-(from + t.up * 0.8f).normalized, t.up);
                // A softer light from the other side, so the shaded side isn't black.
                var fillObject = new GameObject("CouchParty outfit picture fill light");
                fillObject.transform.SetParent(holder.transform, false);
                var fill = fillObject.AddComponent<Light>();
                fill.type = LightType.Directional;
                fill.intensity = FillLight;
                fill.shadows = LightShadows.None;
                fill.cullingMask = 1 << Layer;
                fillObject.transform.rotation = Quaternion.LookRotation(-(t.right * ViewLeft + t.forward * 0.3f + t.up * 0.2f).normalized, t.up);

                cameraObject = new GameObject("CouchParty outfit picture camera");
                cameraObject.transform.SetParent(holder.transform, false);
                var cam = cameraObject.AddComponent<Camera>();
                cam.enabled = false;
                cam.cullingMask = 1 << Layer;
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = Background;
                cam.fieldOfView = FieldOfView;
                cam.nearClipPlane = Mathf.Max(0.01f, distance * 0.05f);
                cam.farClipPlane = distance * 4f;
                cameraObject.transform.position = aim + from * distance;
                cameraObject.transform.rotation = look;

                var rt = new RenderTexture(Width, Height, 24, RenderTextureFormat.ARGB32) { antiAliasing = 4, name = "CouchParty outfit picture" };
                rt.Create();
                cam.targetTexture = rt;
                foreach (var r in renderers)
                {
                    r.lightProbeUsage = LightProbeUsage.Off;          // the scene's probes are far away and differ per scene
                    r.reflectionProbeUsage = ReflectionProbeUsage.Off;
                }
                foreach (var other in UnityEngine.Object.FindObjectsOfType<Light>())
                {
                    if (other == light || other == fill || (other.cullingMask & (1 << Layer)) == 0) continue;
                    sceneLights.Add((other, other.cullingMask));
                    other.cullingMask &= ~(1 << Layer);
                }
                var sky = new SphericalHarmonicsL2();
                sky.AddAmbientLight(Ambient);
                RenderSettings.ambientProbe = sky;
                RenderSettings.defaultReflectionMode = DefaultReflectionMode.Custom;
                RenderSettings.customReflection = NeutralReflection();
                RenderSettings.reflectionIntensity = 1f;
                RenderSettings.fog = false;
                cam.Render();
                cam.targetTexture = null;
                return rt;
            }
            finally
            {
                RenderSettings.fog = fog;
                RenderSettings.ambientProbe = ambientProbe;
                RenderSettings.defaultReflectionMode = reflectionMode;
                RenderSettings.customReflection = customReflection;
                RenderSettings.reflectionIntensity = reflectionIntensity;
                foreach (var (other, mask) in sceneLights) if (other != null) other.cullingMask = mask;
                holder.SetActive(false);
                UnityEngine.Object.Destroy(holder);
            }
        }

        private static Cubemap _neutralReflection;

        /// <summary>A plain grey surrounding for shiny paint to reflect, the same on every screen.</summary>
        private static Cubemap NeutralReflection()
        {
            if (_neutralReflection != null) return _neutralReflection;
            const int size = 8;
            _neutralReflection = new Cubemap(size, TextureFormat.RGBA32, false) { name = "CouchParty outfit picture reflection" };
            var pixels = Enumerable.Repeat(Reflection, size * size).ToArray();
            foreach (CubemapFace face in new[] { CubemapFace.PositiveX, CubemapFace.NegativeX, CubemapFace.PositiveY,
                                                 CubemapFace.NegativeY, CubemapFace.PositiveZ, CubemapFace.NegativeZ })
                _neutralReflection.SetPixels(pixels, face);
            _neutralReflection.Apply();
            return _neutralReflection;
        }

        /// <summary>Where the camera aims and how far back it stands so every part (wheels, driver, hat) fits the
        /// picture with a little room: the corners of each part's box, as the camera sees them.</summary>
        private static (Vector3 aim, float distance) Frame(List<Renderer> parts, Quaternion look)
        {
            var corners = new List<Vector3>();
            foreach (var r in parts)
            {
                var b = r.bounds;
                for (int i = 0; i < 8; i++)
                    corners.Add(b.center + Vector3.Scale(b.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1)));
            }
            Vector3 right = look * Vector3.right, up = look * Vector3.up, back = look * Vector3.back;
            var center = corners.Aggregate(Vector3.zero, (a, c) => a + c) / corners.Count;

            // Centre the car in the picture (side to side and up and down, as the camera sees it).
            float minX = corners.Min(c => Vector3.Dot(c - center, right)), maxX = corners.Max(c => Vector3.Dot(c - center, right));
            float minY = corners.Min(c => Vector3.Dot(c - center, up)), maxY = corners.Max(c => Vector3.Dot(c - center, up));
            var aim = center + right * ((minX + maxX) / 2) + up * ((minY + maxY) / 2);

            // Back off until every corner is inside both the width and the height of the view.
            float tanV = Mathf.Tan(FieldOfView * 0.5f * Mathf.Deg2Rad), tanH = tanV * Width / Height;
            float distance = 0f;
            foreach (var c in corners)
            {
                var v = c - aim;
                float z = Vector3.Dot(v, back);
                distance = Mathf.Max(distance, z + Mathf.Abs(Vector3.Dot(v, right)) / tanH, z + Mathf.Abs(Vector3.Dot(v, up)) / tanV);
            }
            return (aim, distance * Margin);
        }

        /// <summary>A display car to copy: a prefab if one is loaded (clean state), else one in the scene.</summary>
        /// <summary>True when 'Soapbox Model' is the display car to copy (looked for at most every 2 s).</summary>
        private static bool BestSourceLoaded()
        {
            var source = FindSource();
            return source != null && SourceRank(source.gameObject.name) == 0;
        }

        private static SetupModelCar FindSource()
        {
            // 'Soapbox Model' is kept; anything else is looked over again every 2 s in case it has been loaded since.
            if (_source != null && (SourceRank(_source.gameObject.name) == 0 || Time.unscaledTime < _nextSearch)) return _source;
            if (Time.unscaledTime < _nextSearch) return null;
            _nextSearch = Time.unscaledTime + 2f;   // searching every loaded object is slow: not every frame
            var found = Resources.FindObjectsOfTypeAll<SetupModelCar>()
                .Where(c => c != null && !Rejected.Contains(c.GetInstanceID()) && !c.gameObject.name.StartsWith("CouchParty"))
                .OrderBy(c => SourceRank(c.gameObject.name))
                .ThenBy(c => c.gameObject.scene.IsValid() ? 1 : 0)
                .FirstOrDefault();
            if (found == _source) return _source;
            _source = found;
            if (_source == null && !_noSourceLogged)
            {
                _noSourceLogged = true;
                Plugin.Log.LogInfo("No display car found for outfit pictures on this screen.");
            }
            else if (_source != null) Plugin.Debug($"Outfit pictures copy the display car '{_source.gameObject.name}' ({(_source.gameObject.scene.IsValid() ? "in the scene" : "prefab")}); " +
                "found: " + string.Join(", ", Resources.FindObjectsOfTypeAll<SetupModelCar>().Select(c => $"'{c.gameObject.name}'{(c.gameObject.scene.IsValid() ? "" : " (prefab)")}").Distinct()));
            return _source;
        }

        /// <summary>Which display car to copy first. Seen in the game: on player select 'Soapbox Model' (prefab and
        /// in the scene); in the main menu only 'Soapbox Model Showoff' (and '... With Physics'), which show nothing
        /// when copied; everywhere 'Soapbox Model Ghost' (online ghost: works; its horn icon 'Visible Horn' is hidden; wheels under 'New v16 Wheels') and
        /// 'CameraMan Model' (nothing to show).</summary>
        private static int SourceRank(string name)
        {
            if (name == "Soapbox Model") return 0;
            if (name == "Soapbox Model Ghost") return 1;   // the only one in the main menu that shows a car
            if (name.StartsWith("Soapbox Model")) return 2;
            return 3;
        }

        /// <summary>True if every part the car's script points at is inside the copy, so dressing it can't
        /// change the original.</summary>
        private static bool OnlyOwnParts(SetupModelCar car)
        {
            var root = car.transform;
            foreach (var field in AccessTools.GetDeclaredFields(typeof(SetupModelCar)))
            {
                if (field.IsStatic) continue;
                Transform part = field.GetValue(car) switch
                {
                    GameObject go when go != null => go.transform,
                    Component c when c != null => c.transform,
                    _ => null,
                };
                if (part != null && !part.IsChildOf(root))
                {
                    Plugin.Log.LogWarning($"Outfit pictures: the display car '{car.name}' has its {field.Name} outside it; trying another.");
                    return false;
                }
            }
            return true;
        }

        /// <summary>True if this object or a parent below `stop` has "horn" in its name.</summary>
        private static bool InHorn(Transform t, Transform stop)
        {
            for (; t != null && t != stop; t = t.parent)
                if (t.name.IndexOf("horn", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        private static string Path(Transform t, Transform root)
        {
            var names = new List<string>();
            for (; t != null && t != root; t = t.parent) names.Add(t.name);
            names.Reverse();
            return string.Join("/", names);
        }

        private static void SetLayer(GameObject go, int layer)
        {
            go.layer = layer;
            foreach (Transform child in go.transform) SetLayer(child.gameObject, layer);
        }
    }
}
