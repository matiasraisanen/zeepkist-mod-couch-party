using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using UnityEngine;
using UnityEngine.Networking;

namespace CouchParty
{
    /// <summary>One map folder as synced: its files by name, each as the SHA-256 of its content.</summary>
    public class SharedMap
    {
        public Dictionary<string, string> Files { get; set; } = new Dictionary<string, string>();

        /// <summary>The newest of its files' times (UTC). The newer copy of a map wins.</summary>
        public DateTime Modified { get; set; }

        /// <summary>Machine id of the PC whose copy this is.</summary>
        public string By { get; set; }

        public long Bytes { get; set; }

        internal bool SameFiles(SharedMap other) =>
            other != null && Files.Count == other.Files.Count && Files.All(kv => other.Files.TryGetValue(kv.Key, out var h) && h == kv.Value);
    }

    /// <summary>
    /// Maps shared through the sync server. A PC shares the map folders named in Sync / Shared map folders
    /// (folders in the game's Levels folder, e.g. "Track Builder maps"); every PC downloads every shared map
    /// into a folder of the same name. A map is one folder of files (the .zeeplevel, its picture, the game's
    /// index file); the sync document lists them by "folder/map" with their files' hashes, and the files
    /// themselves go to the server once each (/api/files/&lt;sha256&gt;). The newer copy of a map wins.
    /// A map deleted on one PC is not deleted elsewhere (it comes back from the other PCs).
    ///
    /// The pictures of the adventure levels (AdventureThumbs: BepInEx/adventure-thumbnails/*.jpg) travel the same
    /// way, as one more entry beside the maps (SyncDoc.Pictures): the whole set is one "map" whose folder is that
    /// one. Setting: Sync / Adventure pictures.
    /// </summary>
    internal static class SharedMaps
    {
        private const long MaxFileBytes = 20L * 1024 * 1024; // the server's upload limit

        public static string LevelsRoot =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Zeepkist", "Levels");

        /// <summary>The folders this PC shares, from the config (separated by ';').</summary>
        public static List<string> SharedFolders =>
            (Plugin.SharedMapFolders?.Value ?? "").Split(';').Select(s => s.Trim()).Where(s => s.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // Hashes by path, size and time, so a sync doesn't read every map again.
        private static readonly Dictionary<string, (long size, long ticks, string hash)> _hashes =
            new Dictionary<string, (long, long, string)>(StringComparer.OrdinalIgnoreCase);

        public static string HashOf(byte[] data)
        {
            using (var sha = SHA256.Create())
                return string.Concat(sha.ComputeHash(data).Select(b => b.ToString("x2")));
        }

        private static string HashFile(FileInfo f)
        {
            if (_hashes.TryGetValue(f.FullName, out var c) && c.size == f.Length && c.ticks == f.LastWriteTimeUtc.Ticks) return c.hash;
            string hash;
            using (var sha = SHA256.Create())
            using (var s = f.OpenRead())
                hash = string.Concat(sha.ComputeHash(s).Select(b => b.ToString("x2")));
            _hashes[f.FullName] = (f.Length, f.LastWriteTimeUtc.Ticks, hash);
            return hash;
        }

        private static bool SyncedFile(FileInfo f) =>
            !f.Name.StartsWith(".") && !f.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && f.Length <= MaxFileBytes;

        /// <summary>A map folder on this PC as it would be listed (null if it has no level file).</summary>
        private static SharedMap Read(DirectoryInfo dir)
        {
            var files = dir.GetFiles().Where(f => SyncedFile(f) && AllowedFile(f.Name, picture: false)).ToList();
            if (!files.Any(f => f.Extension.Equals(".zeeplevel", StringComparison.OrdinalIgnoreCase))) return null;
            return new SharedMap
            {
                Files = files.ToDictionary(f => f.Name, f => HashFile(f)),
                Modified = files.Max(f => f.LastWriteTimeUtc),
                By = Store.MachineId,
                Bytes = files.Sum(f => f.Length),
            };
        }

        /// <summary>This PC's pictures of the adventure levels as one entry (null: none, or not shared).</summary>
        public static SharedMap ScanPictures()
        {
            if (!(Plugin.SharePictures?.Value ?? true)) return null;
            var dir = new DirectoryInfo(AdventureThumbs.Folder);
            if (!dir.Exists) return null;
            var files = dir.GetFiles("*.jpg").Where(f => SyncedFile(f) && AllowedFile(f.Name, picture: true)).ToList();
            if (files.Count == 0) return null;
            return new SharedMap
            {
                Files = files.ToDictionary(f => f.Name, f => HashFile(f)),
                Modified = files.Max(f => f.LastWriteTimeUtc),
                By = Store.MachineId,
                Bytes = files.Sum(f => f.Length),
            };
        }

        private const string PicturesName = "adventure pictures";

        /// <summary>Everything a document lists that is a folder of files: the maps, then the pictures. Where each
        /// belongs on this PC (null: a name that may not be written to disk).</summary>
        private static IEnumerable<(string key, SharedMap entry, string dir)> Entries(SyncDoc doc)
        {
            foreach (var kv in (doc?.Maps ?? new Dictionary<string, SharedMap>()).OrderBy(kv => kv.Key, StringComparer.Ordinal))
                yield return (kv.Key, kv.Value, ValidKey(kv.Key, out string folder, out string map) ? Path.Combine(LevelsRoot, folder, map) : null);
            if (doc?.Pictures != null) yield return (PicturesName, doc.Pictures, AdventureThumbs.Folder);
        }

        /// <summary>The maps in this PC's shared folders, by "folder/map".</summary>
        public static Dictionary<string, SharedMap> ScanShared()
        {
            var result = new Dictionary<string, SharedMap>();
            foreach (string folder in SharedFolders)
            {
                var dir = new DirectoryInfo(Path.Combine(LevelsRoot, folder));
                if (!dir.Exists || !ValidName(folder)) continue;
                foreach (var mapDir in dir.GetDirectories())
                {
                    try
                    {
                        var map = Read(mapDir);
                        if (map != null) result[dir.Name + "/" + mapDir.Name] = map;
                    }
                    catch (Exception e) { Plugin.Log.LogWarning($"Shared maps: couldn't read '{mapDir.FullName}': {e.Message}"); }
                }
            }
            return result;
        }

        /// <summary>Both lists of maps together; of two copies of a map the newer wins.</summary>
        public static Dictionary<string, SharedMap> Merge(Dictionary<string, SharedMap> a, Dictionary<string, SharedMap> b)
        {
            var result = new Dictionary<string, SharedMap>();
            foreach (var kv in (a ?? new Dictionary<string, SharedMap>()).Concat(b ?? new Dictionary<string, SharedMap>()))
            {
                result[kv.Key] = result.TryGetValue(kv.Key, out var have) ? Newer(have, kv.Value) : kv.Value;
            }
            return result;
        }

        /// <summary>Of two copies of a map (or of the pictures) the one to keep; either may be null.</summary>
        public static SharedMap Newer(SharedMap have, SharedMap m)
        {
            if (have == null || m == null) return have ?? m;
            // The same files: keep one copy whichever PC lists it, so the list doesn't flip between syncs.
            // Changed at the same moment but not the same files (a copy that lost a file): the fuller one.
            bool better = m.SameFiles(have)
                ? m.Modified < have.Modified || (m.Modified == have.Modified && string.CompareOrdinal(m.By, have.By) < 0)
                : m.Modified > have.Modified || (m.Modified == have.Modified &&
                    (m.Files.Count != have.Files.Count ? m.Files.Count > have.Files.Count : string.CompareOrdinal(Key(m), Key(have)) > 0));
            return better ? m : have;
        }

        private static string Key(SharedMap m) => string.Join(",", m.Files.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Value));

        /// <summary>"folder/map" and file names as they may be written to disk: plain names, nothing that climbs out,
        /// and nothing Windows reads as another name (a dot at the end, a device name like NUL or COM1).</summary>
        public static bool ValidName(string name) =>
            !string.IsNullOrWhiteSpace(name) && name != "." && name != ".." && name.Trim() == name && !name.EndsWith(".") &&
            name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && name.IndexOfAny(new[] { '/', '\\', ':' }) < 0 &&
            !Devices.Contains(name.Split('.')[0].Trim());

        private static readonly HashSet<string> Devices = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        };

        // What a map folder holds: the level, the game's index file, its picture, and the track builder's note.
        private static readonly string[] MapFileTypes = { ".zeeplevel", ".zeepindex", ".jpg", ".jpeg", ".png", ".txt" };

        /// <summary>
        /// Whether sync may carry this file: a valid name of a kind that belongs there (a map's files; for the
        /// adventure pictures only .jpg). What other PCs list is not trusted: without this, anyone with a sync key
        /// could put any file (a program, a shortcut) into every PC's Levels and BepInEx folders. Found by a
        /// security review of 1.6.0.
        /// </summary>
        public static bool AllowedFile(string name, bool picture)
        {
            if (!ValidName(name)) return false;
            string ext = Path.GetExtension(name);
            return picture ? ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                           : MapFileTypes.Any(t => ext.Equals(t, StringComparison.OrdinalIgnoreCase));
        }

        public static bool ValidKey(string key, out string folder, out string map)
        {
            folder = map = null;
            var parts = (key ?? "").Split('/');
            if (parts.Length != 2 || !ValidName(parts[0]) || !ValidName(parts[1])) return false;
            folder = parts[0];
            map = parts[1];
            return true;
        }

        private static bool ValidHash(string h) => h != null && h.Length == 64 && h.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));

        // ---------------- Transfer ----------------

        /// <summary>Outcome of a transfer step, for the sync coroutine.</summary>
        public class Result
        {
            public string Error;
            public int Count;
        }

        /// <summary>
        /// Sends the files of this PC's maps that the server doesn't have yet (not listed in <paramref name="remote"/>).
        /// Runs before the list goes up, so the list never names a file the server lacks.
        /// </summary>
        public static IEnumerator Upload(SyncDoc merged, SyncDoc remote, SyncDoc local, Result result)
        {
            var known = new HashSet<string>(Entries(remote).SelectMany(e => e.entry.Files.Values));
            var own = Entries(local).ToDictionary(e => e.key, e => e.entry);
            foreach (var (key, entry, dir) in Entries(merged))
            {
                if (!own.TryGetValue(key, out var mine) || !mine.SameFiles(entry)) continue; // the other PC's copy won
                if (dir == null) continue;
                var kv = new KeyValuePair<string, SharedMap>(key, entry);
                int before = result.Count;
                foreach (var file in kv.Value.Files)
                {
                    if (known.Contains(file.Value)) continue;
                    byte[] data;
                    try { data = File.ReadAllBytes(Path.Combine(dir, file.Key)); }
                    catch (Exception e) { result.Error = $"couldn't read map file '{kv.Key}/{file.Key}': {e.Message}"; yield break; }
                    if (HashOf(data) != file.Value) { result.Error = $"map '{kv.Key}' changed while syncing"; yield break; }
                    using (var put = Sync.FileRequest("PUT", file.Value, data))
                    {
                        yield return put.SendWebRequest();
                        if (put.result != UnityWebRequest.Result.Success)
                        {
                            result.Error = $"sending map '{kv.Key}' failed: {put.responseCode} {put.error}";
                            yield break;
                        }
                    }
                    known.Add(file.Value);
                    result.Count++;
                }
                if (result.Count > before) Plugin.Log.LogInfo($"Shared maps: sent '{kv.Key}' ({kv.Value.Bytes / 1024} KB).");
            }
        }

        /// <summary>Downloads every listed map whose files differ from this PC's copy.</summary>
        public static IEnumerator Download(SyncDoc merged, Result result)
        {
            bool maps = Plugin.DownloadMaps?.Value ?? true, pictures = Plugin.SharePictures?.Value ?? true;
            foreach (var (key, entry, dir) in Entries(merged))
            {
                if (!(ReferenceEquals(entry, merged.Pictures) ? pictures : maps)) continue;
                var kv = new KeyValuePair<string, SharedMap>(key, entry);
                if (dir == null)
                {
                    Plugin.Log.LogWarning($"Shared maps: skipped '{kv.Key}' (not a plain folder/map name).");
                    continue;
                }
                if (entry.Files.Keys.Any(n => !ValidName(n)) || entry.Files.Values.Any(h => !ValidHash(h)))
                {
                    Plugin.Log.LogWarning($"Shared maps: skipped '{kv.Key}' (a file name or hash isn't valid).");
                    continue;
                }
                var missing = new List<KeyValuePair<string, string>>();
                bool picture = ReferenceEquals(entry, merged.Pictures);
                try
                {
                    foreach (var file in entry.Files)
                    {
                        // Only the kinds of file that belong there are ever written; the rest of the map still comes.
                        if (!AllowedFile(file.Key, picture))
                        {
                            Plugin.Debug($"Shared maps: '{kv.Key}' lists '{file.Key}', which is not a kind of file sync carries: left out.");
                            continue;
                        }
                        var fi = new FileInfo(Path.Combine(dir, file.Key));
                        if (!fi.Exists || HashFile(fi) != file.Value) missing.Add(file);
                    }
                }
                catch (Exception e)
                {
                    Plugin.Log.LogWarning($"Shared maps: couldn't check '{kv.Key}': {e.Message}");
                    continue;
                }
                if (missing.Count == 0) continue;

                var got = new Dictionary<string, byte[]>();
                foreach (var file in missing)
                {
                    using (var get = Sync.FileRequest("GET", file.Value))
                    {
                        yield return get.SendWebRequest();
                        if (get.result != UnityWebRequest.Result.Success)
                        {
                            result.Error = $"downloading map '{kv.Key}' failed: {get.responseCode} {get.error}";
                            yield break;
                        }
                        var data = get.downloadHandler.data;
                        if (HashOf(data) != file.Value)
                        {
                            result.Error = $"map '{kv.Key}' arrived damaged";
                            yield break;
                        }
                        got[file.Key] = data;
                    }
                }
                try
                {
                    Directory.CreateDirectory(dir);
                    foreach (var file in got)
                    {
                        string path = Path.Combine(dir, file.Key);
                        File.WriteAllBytes(path + ".tmp", file.Value);
                        if (File.Exists(path)) File.Delete(path);
                        File.Move(path + ".tmp", path);
                        File.SetLastWriteTimeUtc(path, entry.Modified); // so this copy reads back as the same version
                    }
                    result.Count++;
                    Plugin.Log.LogInfo($"Shared maps: got '{kv.Key}' ({got.Count} file(s), {got.Values.Sum(d => d.Length) / 1024} KB).");
                }
                catch (Exception e) { Plugin.Log.LogWarning($"Shared maps: couldn't save '{kv.Key}': {e.Message}"); }
            }
        }
    }
}
