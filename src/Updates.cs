using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace CouchParty
{
    /// <summary>
    /// Keeps Couch Party up to date from its GitHub releases. At start-up it asks GitHub for the latest release;
    /// if that is newer, it downloads the release's CouchParty.dll next to this one as CouchParty-&lt;version&gt;.dll.
    /// The game can't replace a DLL it has loaded, but BepInEx loads only the newest of two copies of a plugin
    /// ("Skipping ... because a newer version exists"), so the new one runs from the next start, and then
    /// deletes the older copies. If the download can't be done, a message names the release page.
    /// Syncing PCs must run the same version (Sync's version guard), so this keeps them together.
    /// </summary>
    internal static class Updates
    {
        public const string Repo = "matiasraisanen/zeepkist-mod-couch-party";
        public const string ReleasesPage = "https://github.com/" + Repo + "/releases/latest";
        private const string LatestApi = "https://api.github.com/repos/" + Repo + "/releases/latest";
        private const string AssetName = "CouchParty.dll";

        /// <summary>A newer release (its version), or null.</summary>
        public static string Available { get; private set; }
        public static string AvailablePage { get; private set; } = ReleasesPage;

        /// <summary>Downloaded: it runs from the next start.</summary>
        public static bool Downloaded { get; private set; }

        public static string Error { get; private set; }

        private static string OwnPath => Assembly.GetExecutingAssembly().Location;

        /// <summary>Four parts always: "1.6.0" and an assembly's 1.6.0.0 compare as equal.</summary>
        private static Version Full(Version v) => new Version(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));
        private static Version Mine => Full(new Version(Plugin.Version));

        /// <summary>Deletes older copies of Couch Party left in the plugins folder (this one has been chosen over them).</summary>
        public static void RemoveOldCopies()
        {
            try
            {
                string own = Path.GetFullPath(OwnPath);
                var mine = Mine;
                foreach (string path in Directory.GetFiles(Path.GetDirectoryName(own), "CouchParty*.dll"))
                {
                    if (string.Equals(Path.GetFullPath(path), own, StringComparison.OrdinalIgnoreCase)) continue;
                    Version theirs;
                    try { theirs = Full(AssemblyName.GetAssemblyName(path).Version); }
                    catch { continue; } // not an assembly: not ours to delete
                    if (theirs > mine) continue; // BepInEx would have loaded that one; leave it
                    try
                    {
                        File.Delete(path);
                        Plugin.Log.LogInfo($"Updates: removed the old copy {Path.GetFileName(path)} ({theirs}).");
                    }
                    catch (Exception e) { Plugin.Log.LogWarning($"Updates: couldn't remove the old copy {Path.GetFileName(path)}: {e.Message}"); }
                }
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Updates: couldn't look for old copies: {e.Message}"); }
        }

        public static IEnumerator Check()
        {
            if (!Plugin.CheckForUpdates.Value) yield break;
            yield return new WaitForSecondsRealtime(10f); // not during start-up
            string tag, page, dllUrl;
            using (var req = UnityWebRequest.Get(LatestApi))
            {
                req.SetRequestHeader("User-Agent", "CouchParty/" + Plugin.Version);
                req.SetRequestHeader("Accept", "application/vnd.github+json");
                req.timeout = 20;
                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success)
                {
                    Plugin.Log.LogWarning($"Updates: couldn't ask GitHub for the latest release: {req.responseCode} {req.error}");
                    yield break;
                }
                try
                {
                    var json = JObject.Parse(req.downloadHandler.text);
                    tag = ((string)json["tag_name"] ?? "").TrimStart('v', 'V');
                    page = (string)json["html_url"] ?? ReleasesPage;
                    dllUrl = json["assets"]?.Children()
                        .FirstOrDefault(a => string.Equals((string)a["name"], AssetName, StringComparison.OrdinalIgnoreCase))?["browser_download_url"]?.ToString();
                }
                catch (Exception e)
                {
                    Plugin.Log.LogWarning($"Updates: couldn't read GitHub's answer: {e.Message}");
                    yield break;
                }
            }
            if (!Sync.IsNewer(tag, Plugin.Version))
            {
                Plugin.Log.LogInfo($"Updates: {Plugin.Version} is the latest.");
                yield break;
            }
            Available = tag;
            AvailablePage = page;
            Plugin.Log.LogInfo($"Updates: Couch Party {tag} is out ({page}).");

            if (!Plugin.InstallUpdates.Value || dllUrl == null)
            {
                if (dllUrl == null) Error = "the release has no " + AssetName + " to download";
                Notify($"Couch Party {tag} is out: {ShortPage}");
                yield break;
            }
            string target = Path.Combine(Path.GetDirectoryName(OwnPath), $"CouchParty-{tag}.dll");
            using (var req = UnityWebRequest.Get(dllUrl))
            {
                req.SetRequestHeader("User-Agent", "CouchParty/" + Plugin.Version);
                req.timeout = 60;
                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success)
                {
                    Error = $"download failed: {req.responseCode} {req.error}";
                    Plugin.Log.LogWarning($"Updates: {Error}");
                    Notify($"Couch Party {tag} is out, but downloading it failed: {ShortPage}");
                    yield break;
                }
                try
                {
                    File.WriteAllBytes(target + ".tmp", req.downloadHandler.data);
                    var got = AssemblyName.GetAssemblyName(target + ".tmp");
                    if (got.Name != "CouchParty" || Full(got.Version) <= Mine)
                        throw new Exception($"the download is {got.Name} {got.Version}, not a newer Couch Party");
                    if (File.Exists(target)) File.Delete(target);
                    File.Move(target + ".tmp", target);
                    Downloaded = true;
                    Plugin.Log.LogInfo($"Updates: downloaded {tag} to {target}; it runs from the next start.");
                    Notify($"Couch Party {tag} downloaded. Restart the game to use it.", success: true);
                }
                catch (Exception e)
                {
                    try { File.Delete(target + ".tmp"); } catch { }
                    Error = e.Message;
                    Plugin.Log.LogWarning($"Updates: couldn't install {tag}: {e.Message}");
                    Notify($"Couch Party {tag} is out, but it couldn't be installed: {ShortPage}");
                }
            }
        }

        private const string ShortPage = "github.com/" + Repo + "/releases";

        private static void Notify(string text, bool success = false)
        {
            try
            {
                if (success) ZeepSDK.Messaging.MessengerApi.LogSuccess(text, 8f);
                else ZeepSDK.Messaging.MessengerApi.LogWarning(text, 8f);
            }
            catch { /* messenger not ready */ }
        }
    }
}
