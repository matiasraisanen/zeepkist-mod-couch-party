using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using ZeepSDK.Storage;

namespace CouchParty
{
    /// <summary>A saved player: a name, optionally linked to a Steam friend, plus a favourite outfit.</summary>
    public class Profile
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "New player";
        public ulong SteamId { get; set; }

        // Outfit, stored as the game's complete cosmetic ids (family + item), plus names for display.
        public int SoapboxId { get; set; } = -1;
        public int HatId { get; set; } = -1;
        public int ColorId { get; set; } = -1;
        public string SoapboxName { get; set; }
        public string HatName { get; set; }
        public string ColorName { get; set; }

        /// <summary>2 = ids are complete ids. Older saves used per-family ids, which aren't unique.</summary>
        public int OutfitVersion { get; set; }

        /// <summary>The rest of an outfit loaded from the game's garage favourites (Who's playing > Outfit),
        /// null = only the player-select soapbox, hat and colour. The profile's own copy: the soapbox, hat
        /// and body colour are the three ids above (the lobby edits those), this holds the parts the lobby
        /// has no choice for. Like the rest of the outfit it stays on this PC when syncing.</summary>
        public GarageParts Garage { get; set; }

        [JsonIgnore]
        public bool HasOutfit => SoapboxId >= 0 || HatId >= 0 || ColorId >= 0;

        /// <summary>When name / Steam link last changed (UTC). Newest wins when syncing.</summary>
        public DateTime Modified { get; set; }

        /// <summary>When the profile was first made (UTC). The earliest one wins when syncing.</summary>
        public DateTime Created { get; set; }
        /// <summary>Machine id of the PC that made it (null = not known, made before this was saved).</summary>
        public string CreatedOn { get; set; }

        /// <summary>Stats per machine (each PC only adds to its own entry); the totals are their sum.</summary>
        public Dictionary<string, PlayerStats> StatsByMachine { get; set; } = new Dictionary<string, PlayerStats>();

        /// <summary>Stats reset time (UTC, the Profiles tab's Reset or Start fresh): machine entries not updated since then are dropped.</summary>
        public DateTime StatsResetAt { get; set; }

        /// <summary>This player was reset (UTC): their leaderboard times from before then are dropped on every PC.</summary>
        public DateTime TimesResetAt { get; set; }

        /// <summary>This machine's stats entry: the one to add new numbers to.</summary>
        [JsonIgnore]
        public PlayerStats MyStats
        {
            get
            {
                if (StatsByMachine == null) StatsByMachine = new Dictionary<string, PlayerStats>();
                if (!StatsByMachine.TryGetValue(Store.MachineId, out var st) || st.Season < Store.SeasonStart)
                    StatsByMachine[Store.MachineId] = st = new PlayerStats { Season = Store.SeasonStart };
                return st;
            }
        }

        private PlayerStats _total;
        private int _totalGeneration = -1;

        /// <summary>Lifetime totals over all machines (cached until stats change).</summary>
        [JsonIgnore]
        public PlayerStats Stats
        {
            get
            {
                if (_total == null || _totalGeneration != Store.StatsGeneration)
                {
                    _total = PlayerStats.Sum(StatsByMachine?.Values ?? Enumerable.Empty<PlayerStats>());
                    _totalGeneration = Store.StatsGeneration;
                }
                return _total;
            }
        }

        /// <summary>Stats saved by versions before sync (one set per profile); moved into StatsByMachine on load.</summary>
        [JsonProperty("Stats", NullValueHandling = NullValueHandling.Ignore)]
        public PlayerStats LegacyStats { get => null; set => LoadedLegacyStats = value; }

        [JsonIgnore] public PlayerStats LoadedLegacyStats;

        public void ClearOutfit()
        {
            SoapboxId = HatId = ColorId = -1;
            SoapboxName = HatName = ColorName = null;
            Garage = null;
        }
    }

    /// <summary>Garage outfit parts the player-select screen can't choose, as complete cosmetic ids, plus
    /// names for display.</summary>
    public class GarageParts
    {
        public int FrontWheels { get; set; } = -1;
        public int RearWheels { get; set; } = -1;
        public int Paraglider { get; set; } = -1;
        public int Glasses { get; set; } = -1;
        public int Horn { get; set; } = -1;
        // Arm and leg colours. Changing the colour on the player-select screen sets them all to it, as the game does.
        public int LeftArm { get; set; } = -1;
        public int RightArm { get; set; } = -1;
        public int LeftLeg { get; set; } = -1;
        public int RightLeg { get; set; } = -1;
        public string WheelsName { get; set; }
        public string GlassesName { get; set; }
        /// <summary>The whole outfit as loaded (Outfits.OutfitKey): its name, and what was changed since on the player-select screen.</summary>
        public string LoadedKey { get; set; }
        public int LoadedSoapbox { get; set; } = -1;
        public int LoadedHat { get; set; } = -1;
        public int LoadedColor { get; set; } = -1;
        /// <summary>When it was loaded (UTC).</summary>
        public DateTime Loaded { get; set; }
    }

    /// <summary>Lifetime local-multiplayer stats for one profile.</summary>
    public class PlayerStats
    {
        public int Races { get; set; }
        public int Wins { get; set; }
        public int Finishes { get; set; }
        public int Dnfs { get; set; }
        public int ShortcutFinishes { get; set; } // crossed the finish but missed checkpoints
        public int PersonalBests { get; set; }
        public int RecordsBroken { get; set; }
        public int Crashes { get; set; }          // race ended early: hard crash, eject or timeout (the total)
        public int Ejects { get; set; }           // of those: pressed eject
        public int Timeouts { get; set; }         // of those: auto-ejected for being too slow

        /// <summary>Crashes that weren't ejects or timeouts: actually hit something.</summary>
        [JsonIgnore]
        public int HardCrashes => Math.Max(0, Crashes - Ejects - Timeouts);
        public int WheelsLost { get; set; }
        public double DistanceMeters { get; set; }
        public float TopSpeedKmh { get; set; }
        public double FinishTimeSeconds { get; set; } // sum of valid finish times

        // Valid finishes with wheels missing (a normal soapbox has 4).
        public int ThreeWheelFinishes { get; set; }
        public int TwoWheelFinishes { get; set; }
        public int OneWheelFinishes { get; set; }
        public int ZeroWheelFinishes { get; set; }

        /// <summary>Valid finishes where the character had already ejected/crashed and still crossed the line.</summary>
        public int OnFootFinishes { get; set; }

        // Bumper cars: collisions with other racers.
        public int CarToCarHits { get; set; }      // hits with another racer's car (you're both counted)
        public int RammedOthers { get; set; }      // of those: you drove into them
        public int GotRammed { get; set; }   // they drove into you
        public int Knockouts { get; set; }   // you rammed someone and they crashed soon after
        public int WheelsKnockedOff { get; set; } // you rammed someone and they lost a wheel before recovering
        public int CatsPetted { get; set; }        // walking cats hit by your car
        public int CatCrashes { get; set; }        // crashed after hitting a cat, before getting back on track

        // Air time: no wheel and no part of the car body touching anything (while racing).
        public double AirSeconds { get; set; }
        public float LongestJumpSeconds { get; set; }
        public int BigJumps { get; set; }          // 2 seconds or more in the air, landed

        // Stunts: full rotations in the air, landed without crashing.
        public int FrontFlips { get; set; }
        public int Backflips { get; set; }
        public int BarrelRolls { get; set; }
        public int MostFlipsInJump { get; set; }   // most flips in one jump (front or back), e.g. 3 = a triple
        public int MostRollsInJump { get; set; }   // most barrel rolls in one jump
        // Flat spins landed, by size: a 540 counts as a 360, a 900 as a 720, anything from 1080 up as a 1080.
        public int Spins180 { get; set; }
        public int Spins360 { get; set; }
        public int Spins720 { get; set; }
        public int Spins1080 { get; set; }
        public int BiggestSpin { get; set; }       // exact degrees of the biggest spin landed, e.g. 2245
        public int ReverseFinishes { get; set; }   // valid finishes crossing the line rear wheels first

        /// <summary>When this entry last changed (UTC).</summary>
        public DateTime Updated { get; set; }

        /// <summary>Season (Start fresh time, UTC) this entry belongs to; entries from older seasons are dropped.</summary>
        public DateTime Season { get; set; }

        [JsonIgnore]
        public int DamagedFinishes => ThreeWheelFinishes + TwoWheelFinishes + OneWheelFinishes + ZeroWheelFinishes;

        /// <summary>Adds up several machines' stats (counts are summed, records like top speed take the maximum).</summary>
        public static PlayerStats Sum(IEnumerable<PlayerStats> parts)
        {
            var t = new PlayerStats();
            foreach (var s in parts)
            {
                if (s == null) continue;
                t.Races += s.Races; t.Wins += s.Wins; t.Finishes += s.Finishes; t.Dnfs += s.Dnfs;
                t.ShortcutFinishes += s.ShortcutFinishes; t.PersonalBests += s.PersonalBests; t.RecordsBroken += s.RecordsBroken;
                t.Crashes += s.Crashes; t.Ejects += s.Ejects; t.Timeouts += s.Timeouts; t.WheelsLost += s.WheelsLost; t.DistanceMeters += s.DistanceMeters;
                t.TopSpeedKmh = Math.Max(t.TopSpeedKmh, s.TopSpeedKmh); t.FinishTimeSeconds += s.FinishTimeSeconds;
                t.ThreeWheelFinishes += s.ThreeWheelFinishes; t.TwoWheelFinishes += s.TwoWheelFinishes;
                t.OneWheelFinishes += s.OneWheelFinishes; t.ZeroWheelFinishes += s.ZeroWheelFinishes;
                t.OnFootFinishes += s.OnFootFinishes;
                t.CarToCarHits += s.CarToCarHits; t.RammedOthers += s.RammedOthers; t.GotRammed += s.GotRammed; t.Knockouts += s.Knockouts;
                t.WheelsKnockedOff += s.WheelsKnockedOff;
                t.CatsPetted += s.CatsPetted;
                t.CatCrashes += s.CatCrashes;
                t.AirSeconds += s.AirSeconds; t.LongestJumpSeconds = Math.Max(t.LongestJumpSeconds, s.LongestJumpSeconds);
                t.BigJumps += s.BigJumps;
                t.FrontFlips += s.FrontFlips; t.Backflips += s.Backflips; t.BarrelRolls += s.BarrelRolls;
                t.MostFlipsInJump = Math.Max(t.MostFlipsInJump, s.MostFlipsInJump); t.MostRollsInJump = Math.Max(t.MostRollsInJump, s.MostRollsInJump);
                t.Spins180 += s.Spins180; t.Spins360 += s.Spins360; t.Spins720 += s.Spins720; t.Spins1080 += s.Spins1080; t.BiggestSpin = Math.Max(t.BiggestSpin, s.BiggestSpin);
                t.ReverseFinishes += s.ReverseFinishes;
                if (s.Updated > t.Updated) t.Updated = s.Updated;
            }
            return t;
        }
    }

    public class ProfileData
    {
        public List<Profile> Profiles { get; set; } = new List<Profile>();

        /// <summary>Profile id assigned to Player 1..4 (null/empty = no profile).</summary>
        public string[] SlotProfileIds { get; set; } = new string[4];

        /// <summary>Names given to garage outfits (Who's playing > Outfit > Rename), keyed by
        /// Outfits.OutfitKey: tied to the parts, not the garage's list position. This PC only.</summary>
        public Dictionary<string, string> OutfitNames { get; set; } = new Dictionary<string, string>();

        /// <summary>Favourite maps (the star on the map selection screen): level UID -> map name. This PC only,
        /// never synced; Start fresh keeps them. See Favourites.</summary>
        public Dictionary<string, string> FavouriteMaps { get; set; } = new Dictionary<string, string>();

        /// <summary>
        /// Archived profiles from before 1.2.0, which dropped archiving: read so they come back to the list
        /// when the file is loaded, never written.
        /// </summary>
        [JsonProperty("Archived", NullValueHandling = NullValueHandling.Ignore)]
        public List<Profile> LegacyArchived { get => null; set => LoadedLegacyArchived = value; }
        [JsonIgnore] public List<Profile> LoadedLegacyArchived;

        /// <summary>Last "Start fresh" (UTC): stats and leaderboard data from before it are dropped, on every synced PC.</summary>
        public DateTime SeasonStart { get; set; }

        /// <summary>Last "Start fresh" that also wiped profiles (UTC): profiles not changed since then are dropped.</summary>
        public DateTime ProfilesWipedAt { get; set; }

        /// <summary>PC names (machine id -> its sync key's name), so "added on living-room" can be shown. Synced.</summary>
        public Dictionary<string, MachineName> MachineNames { get; set; } = new Dictionary<string, MachineName>();

        /// <summary>
        /// Profiles joined into another one (old id -> kept id): the same Steam friend added on two PCs before they
        /// synced. Remembered so a PC that still has the old profile joins it too. Synced.
        /// </summary>
        public Dictionary<string, string> JoinedProfiles { get; set; } = new Dictionary<string, string>();

        /// <summary>Profiles deleted for good (id -> when, UTC), so a PC that still has one doesn't bring it back. Synced.</summary>
        public Dictionary<string, DateTime> DeletedProfiles { get; set; } = new Dictionary<string, DateTime>();

        /// <summary>Wipes, deletes and resets undone on the server (their times; see SyncDoc.Undone). Synced.</summary>
        public List<DateTime> Undone { get; set; } = new List<DateTime>();
    }

    /// <summary>A PC's name: the name of its sync key on the server.</summary>
    public class MachineName
    {
        public string Name { get; set; }
        /// <summary>When this PC last saw a different name (UTC). The newest wins when syncing.</summary>
        public DateTime Updated { get; set; }
    }

    /// <summary>One profile's best time on one map.</summary>
    public class BestTime
    {
        public string ProfileId { get; set; }
        public string Name { get; set; }
        public float Time { get; set; }
        public DateTime Date { get; set; }
        public int Finishes { get; set; }
    }

    public class LevelRecords
    {
        public string LevelName { get; set; }
        public string Author { get; set; }
        public DateTime LastPlayed { get; set; }

        /// <summary>Races played on this map, per machine.</summary>
        public Dictionary<string, int> RacesByMachine { get; set; } = new Dictionary<string, int>();

        [JsonIgnore]
        public int RacesPlayed => RacesByMachine?.Values.Sum() ?? 0;

        /// <summary>Season the race counts belong to (they restart in a new season).</summary>
        public DateTime Season { get; set; }

        public void AddRace()
        {
            if (RacesByMachine == null || Season < Store.SeasonStart)
            {
                RacesByMachine = new Dictionary<string, int>();
                Season = Store.SeasonStart;
            }
            RacesByMachine.TryGetValue(Store.MachineId, out int n);
            RacesByMachine[Store.MachineId] = n + 1;
        }

        /// <summary>Saved by versions before sync; moved into RacesByMachine on load.</summary>
        [JsonProperty("RacesPlayed", NullValueHandling = NullValueHandling.Ignore)]
        public int? LegacyRacesPlayed { get => null; set => LoadedLegacyRaces = value; }
        [JsonIgnore] public int? LoadedLegacyRaces;

        public Dictionary<string, BestTime> Best { get; set; } = new Dictionary<string, BestTime>();

        /// <summary>Valid runs: each player's <see cref="RunsPerPlayer"/> fastest on this map.</summary>
        public List<RunRecord> Runs { get; set; } = new List<RunRecord>();

        public const int RunsPerPlayer = 10;

        /// <summary>One time per player, fastest first.</summary>
        public List<BestTime> Ranked() => Best.Values.OrderBy(b => b.Time).ToList();

        /// <summary>Fastest runs overall; a player can appear several times.</summary>
        public List<RunRecord> TopRuns() => Runs.OrderBy(r => r.Time).ToList();

        public void AddRun(RunRecord run)
        {
            Runs.Add(run);
            Runs = Trim(Runs);
        }

        /// <summary>
        /// Each player's <see cref="RunsPerPlayer"/> fastest runs, fastest first. Kept per player (not for the map
        /// as a whole), so a slower player's best time never drops off a busy map.
        /// </summary>
        public static List<RunRecord> Trim(IEnumerable<RunRecord> runs)
        {
            var ordered = runs.OrderBy(r => r.Time).ThenBy(r => r.Id, StringComparer.Ordinal).ToList();
            var keep = new HashSet<RunRecord>(ordered.GroupBy(r => r.ProfileId).SelectMany(g => g.Take(RunsPerPlayer)));
            return ordered.Where(keep.Contains).ToList();
        }

        /// <summary>Removes one run and recalculates that player's best from what's left.</summary>
        public void RemoveRun(RunRecord run)
        {
            Runs.Remove(run);
            Store.Leaderboard.ForgetRun(run.Id);
            var left = Runs.Where(r => r.ProfileId == run.ProfileId).OrderBy(r => r.Time).FirstOrDefault();
            if (left == null) Best.Remove(run.ProfileId);
            else if (Best.TryGetValue(run.ProfileId, out var best))
            {
                best.Time = left.Time;
                best.Date = left.Date;
            }
        }

        /// <summary>Removes a player's best and all their runs on this map.</summary>
        public void RemovePlayer(string profileId)
        {
            Best.Remove(profileId);
            foreach (var r in Runs.Where(r => r.ProfileId == profileId)) Store.Leaderboard.ForgetRun(r.Id);
            Runs.RemoveAll(r => r.ProfileId == profileId);
        }

        /// <summary>
        /// One map's records from two places as one. Two copies of the same record (two PCs' copies when syncing)
        /// take the higher race and finish counts, as each only counts up. <paramref name="twoKeys"/>: the same map
        /// saved under two keys (see <see cref="LeaderboardData.KeyFor"/>), whose counts are of different races, so
        /// they are added up. Runs are joined by id, minus removed ones and ones from before <paramref name="season"/>.
        /// </summary>
        public static LevelRecords Join(LevelRecords la, LevelRecords lb, DateTime season, ICollection<string> deletedRunIds, bool twoKeys = false)
        {
            var newer = la == null ? lb : lb == null ? la : lb.LastPlayed > la.LastPlayed ? lb : la;
            var level = new LevelRecords
            {
                LevelName = newer.LevelName,
                Author = newer.Author,
                LastPlayed = new[] { la?.LastPlayed ?? default, lb?.LastPlayed ?? default }.Max(),
                Season = season,
            };

            // Races per machine (this season only).
            foreach (var side in new[] { la, lb })
            {
                if (side?.RacesByMachine == null || side.Season < season) continue;
                foreach (var kv in side.RacesByMachine)
                {
                    level.RacesByMachine.TryGetValue(kv.Key, out var n);
                    level.RacesByMachine[kv.Key] = twoKeys ? n + kv.Value : Math.Max(n, kv.Value);
                }
            }

            // Runs: everything from both sides (this season), once, minus removed ones; each player's fastest few.
            level.Runs = Trim((la?.Runs ?? new List<RunRecord>()).Concat(lb?.Runs ?? new List<RunRecord>())
                .Where(r => r != null && !(deletedRunIds?.Contains(r.Id) ?? false) && r.Date.ToUniversalTime() >= season)
                .GroupBy(r => r.Id).Select(g => g.First()));
            // Finishes per player (the same on whichever PC merges).
            foreach (var side in new[] { la?.Best, lb?.Best })
                foreach (var kv in side ?? new Dictionary<string, BestTime>())
                {
                    if (kv.Value == null) continue;
                    if (!level.Best.TryGetValue(kv.Key, out var have))
                        level.Best[kv.Key] = new BestTime { ProfileId = kv.Value.ProfileId, Name = kv.Value.Name, Time = kv.Value.Time, Date = kv.Value.Date, Finishes = kv.Value.Finishes };
                    else have.Finishes = twoKeys ? have.Finishes + kv.Value.Finishes : Math.Max(have.Finishes, kv.Value.Finishes);
                }
            level.RebuildBest();
            return level;
        }

        /// <summary>Recomputes each player's best from the runs (after merging).</summary>
        public void RebuildBest()
        {
            var old = Best;
            Best = new Dictionary<string, BestTime>();
            foreach (var g in Runs.GroupBy(r => r.ProfileId))
            {
                var fastest = g.OrderBy(r => r.Time).First();
                Best[g.Key] = new BestTime
                {
                    ProfileId = g.Key, Name = fastest.Name, Time = fastest.Time, Date = fastest.Date,
                    Finishes = Math.Max(g.Count(), old.TryGetValue(g.Key, out var b) ? b.Finishes : 0),
                };
            }
        }
    }

    /// <summary>One valid finish on a map.</summary>
    public class RunRecord
    {
        /// <summary>Unique id, so the same run is recognised on every machine when syncing.</summary>
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Machine { get; set; }
        public string ProfileId { get; set; }
        public string Name { get; set; }
        public float Time { get; set; }
        public DateTime Date { get; set; }
    }

    public class LeaderboardData
    {
        public Dictionary<string, LevelRecords> Levels { get; set; } = new Dictionary<string, LevelRecords>();

        /// <summary>Runs removed by hand; remembered so syncing doesn't bring them back.</summary>
        public HashSet<string> DeletedRunIds { get; set; } = new HashSet<string>();

        /// <summary>Maps cleared by hand (UTC time); anything older than this doesn't come back when syncing.</summary>
        public Dictionary<string, DateTime> ClearedLevels { get; set; } = new Dictionary<string, DateTime>();

        public void ForgetRun(string runId)
        {
            if (!string.IsNullOrEmpty(runId)) DeletedRunIds.Add(runId);
        }

        /// <summary>
        /// The key a map's records are kept under: its author and name ("alice/big loop"), not the game's level id.
        /// The game can give one map another id on another PC (it remembers a map's id from when it first saw the
        /// map's folder, while the track builder gives every new version of a map a new id), which split one map's
        /// leaderboard in two (seen 2026-12-12). The adventure levels' names are fixed, so they work the same way.
        /// </summary>
        public static string KeyFor(string name, string author) =>
            (author ?? "").Trim().ToLowerInvariant() + "/" + (name ?? "").Trim().ToLowerInvariant();

        /// <summary>The key a saved map belongs under; a map without a name keeps the key it has.</summary>
        public static string KeyOf(string key, LevelRecords level) =>
            level == null || string.IsNullOrWhiteSpace(level.LevelName) || level.LevelName == Game.UnknownMap
                ? key : KeyFor(level.LevelName, level.Author);

        /// <summary>Old key -> new key of every map in these leaderboards that is saved under another key.</summary>
        public static Dictionary<string, string> NewKeys(params LeaderboardData[] boards)
        {
            var keys = new Dictionary<string, string>();
            foreach (var board in boards)
                foreach (var kv in board?.Levels ?? new Dictionary<string, LevelRecords>())
                {
                    string key = KeyOf(kv.Key, kv.Value);
                    if (key != kv.Key) keys[kv.Key] = key;
                }
            return keys;
        }

        /// <summary>
        /// Moves maps saved under the game's level id (1.6.0 and older) to <see cref="KeyFor"/>, joining a map saved
        /// under several keys. <paramref name="keys"/> (from <see cref="NewKeys"/>, of this and the other side when
        /// syncing) also moves a map cleared by hand under its old key. True if anything moved.
        /// </summary>
        public bool Rekey(DateTime season, Dictionary<string, string> keys = null)
        {
            keys = keys ?? NewKeys(this);
            if (keys.Count == 0) return false;
            bool changed = false;
            var levels = new Dictionary<string, LevelRecords>();
            foreach (var kv in Levels)
            {
                string key = KeyOf(kv.Key, kv.Value);
                changed |= key != kv.Key;
                levels[key] = levels.TryGetValue(key, out var have) ? LevelRecords.Join(have, kv.Value, season, DeletedRunIds, twoKeys: true) : kv.Value;
            }
            Levels = levels;
            var cleared = new Dictionary<string, DateTime>();
            foreach (var kv in ClearedLevels ?? new Dictionary<string, DateTime>())
            {
                string key = keys.TryGetValue(kv.Key, out var k) ? k : kv.Key;
                changed |= key != kv.Key;
                if (!cleared.TryGetValue(key, out var t) || kv.Value > t) cleared[key] = kv.Value;
            }
            ClearedLevels = cleared;
            return changed;
        }

        public void ClearLevel(string key)
        {
            if (Levels.TryGetValue(key, out var level))
                foreach (var r in level.Runs) ForgetRun(r.Id);
            Levels.Remove(key);
            ClearedLevels[key] = DateTime.UtcNow;
        }
    }

    /// <summary>Loads and saves everything through ZeepSDK storage (%AppData%\Zeepkist\Mods\&lt;mod id&gt;).</summary>
    public static class Store
    {
        private const string ProfilesFile = "profiles";
        private const string LeaderboardFile = "leaderboard";

        private static IModStorage _storage;

        public static ProfileData Profiles { get; private set; } = new ProfileData();
        public static LeaderboardData Leaderboard { get; private set; } = new LeaderboardData();

        /// <summary>Where ZeepSDK keeps this mod's files: %AppData%\Zeepkist\Mods\&lt;mod id&gt;.</summary>
        public static string DataDir => System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Zeepkist", "Mods", Plugin.Guid);

        public static string FilePath(string name) => System.IO.Path.Combine(DataDir, name + ".json");
        public static readonly string[] DataFiles = { ProfilesFile, LeaderboardFile };

        /// <summary>Set when a data file couldn't be read at start-up (shown in game).</summary>
        public static string LoadWarning { get; private set; }

        private static string _machineId;

        /// <summary>Random id of this PC (stored next to the data, never synced as a file).</summary>
        public static string MachineId
        {
            get
            {
                if (_machineId != null) return _machineId;
                string path = System.IO.Path.Combine(DataDir, "machine-id.txt");
                try
                {
                    if (System.IO.File.Exists(path)) _machineId = System.IO.File.ReadAllText(path).Trim();
                    if (string.IsNullOrEmpty(_machineId))
                    {
                        _machineId = Guid.NewGuid().ToString("N").Substring(0, 12);
                        System.IO.Directory.CreateDirectory(DataDir);
                        System.IO.File.WriteAllText(path, _machineId);
                    }
                }
                catch { _machineId = _machineId ?? "local"; }
                return _machineId;
            }
        }

        /// <summary>Start of the current season (last "Start fresh"), UTC.</summary>
        public static DateTime SeasonStart => Profiles?.SeasonStart ?? default;

        /// <summary>Bumped whenever stats change, so cached totals are recalculated.</summary>
        public static int StatsGeneration { get; private set; }
        public static void StatsChanged() => StatsGeneration++;

        /// <summary>While true, saving doesn't schedule a sync (used when applying synced data).</summary>
        internal static bool SuppressSync;

        public static void Load(IModStorage storage)
        {
            _storage = storage;
            // Back up the raw files before anything reads or writes them.
            try { Backups.OnStartup(); }
            catch (Exception e) { Plugin.Log.LogError($"Start-up backup failed: {e}"); }
            ReadAll();
        }

        /// <summary>(Re)reads both files, e.g. after restoring a backup.</summary>
        public static void ReadAll()
        {
            Profiles = TryLoad<ProfileData>(ProfilesFile) ?? new ProfileData();
            Leaderboard = TryLoad<LeaderboardData>(LeaderboardFile) ?? new LeaderboardData();

            if (Profiles.Profiles == null) Profiles.Profiles = new List<Profile>();
            if (Profiles.MachineNames == null) Profiles.MachineNames = new Dictionary<string, MachineName>();
            if (Profiles.JoinedProfiles == null) Profiles.JoinedProfiles = new Dictionary<string, string>();
            if (Profiles.DeletedProfiles == null) Profiles.DeletedProfiles = new Dictionary<string, DateTime>();
            if (Profiles.Undone == null) Profiles.Undone = new List<DateTime>();
            bool upgraded = false;
            // Archiving is gone (1.2.0): archived profiles are ordinary ones again.
            if (Profiles.LoadedLegacyArchived != null)
            {
                foreach (var p in Profiles.LoadedLegacyArchived)
                    if (p != null && !Profiles.Profiles.Any(x => x.Id == p.Id)) Profiles.Profiles.Add(p);
                upgraded |= Profiles.LoadedLegacyArchived.Count > 0;
                Profiles.LoadedLegacyArchived = null;
            }
            foreach (var p in Profiles.Profiles)
            {
                if (p.StatsByMachine == null) p.StatsByMachine = new Dictionary<string, PlayerStats>();
                // Stats from before sync belong to this machine.
                if (p.LoadedLegacyStats != null && !p.StatsByMachine.ContainsKey(MachineId))
                {
                    p.LoadedLegacyStats.Updated = DateTime.UtcNow;
                    p.StatsByMachine[MachineId] = p.LoadedLegacyStats;
                    upgraded = true;
                }
                p.LoadedLegacyStats = null;
                if (p.Modified == default) { p.Modified = DateTime.UtcNow; upgraded = true; }
                if (p.Created == default)
                {
                    // Made before creation dates were saved: use their first time on the leaderboard, if any.
                    // (Syncing keeps the earliest date, so PCs that guessed differently agree in the end.)
                    var first = Leaderboard.Levels.Values.SelectMany(l => l.Runs ?? new List<RunRecord>())
                        .Where(r => r.ProfileId == p.Id && r.Date != default).Select(r => r.Date.ToUniversalTime())
                        .DefaultIfEmpty(DateTime.UtcNow).Min();
                    p.Created = first;
                    upgraded = true;
                }
            }
            StatsChanged();
            if (Profiles.SlotProfileIds == null || Profiles.SlotProfileIds.Length != 4)
            {
                var fixedSlots = new string[4];
                if (Profiles.SlotProfileIds != null)
                    Array.Copy(Profiles.SlotProfileIds, fixedSlots, Math.Min(4, Profiles.SlotProfileIds.Length));
                Profiles.SlotProfileIds = fixedSlots;
            }
            if (Leaderboard.Levels == null) Leaderboard.Levels = new Dictionary<string, LevelRecords>();
            if (Leaderboard.DeletedRunIds == null) Leaderboard.DeletedRunIds = new HashSet<string>();
            if (Leaderboard.ClearedLevels == null) Leaderboard.ClearedLevels = new Dictionary<string, DateTime>();

            // Older saves only kept each player's best: start their run list from those.
            foreach (var level in Leaderboard.Levels.Values)
            {
                if (level.Runs == null) level.Runs = new List<RunRecord>();
                if (level.Best == null) level.Best = new Dictionary<string, BestTime>();
                if (level.RacesByMachine == null) level.RacesByMachine = new Dictionary<string, int>();
                if (level.Runs.Count == 0)
                    foreach (var b in level.Best.Values)
                        level.Runs.Add(new RunRecord { ProfileId = b.ProfileId, Name = b.Name, Time = b.Time, Date = b.Date });
                // Runs and race counts from before sync belong to this machine.
                foreach (var r in level.Runs)
                {
                    if (string.IsNullOrEmpty(r.Id)) { r.Id = Guid.NewGuid().ToString("N"); upgraded = true; }
                    if (string.IsNullOrEmpty(r.Machine)) { r.Machine = MachineId; upgraded = true; }
                }
                if (level.LoadedLegacyRaces.HasValue && !level.RacesByMachine.ContainsKey(MachineId))
                {
                    level.RacesByMachine[MachineId] = level.LoadedLegacyRaces.Value;
                    upgraded = true;
                }
                level.LoadedLegacyRaces = null;
            }
            // Maps saved under the game's level id (1.6.0 and older) go under their name and author.
            if (Leaderboard.Rekey(SeasonStart))
            {
                Plugin.Log.LogInfo($"Leaderboard: maps now kept by name and author, {Leaderboard.Levels.Count} maps.");
                upgraded = true;
            }
            if (upgraded)
            {
                SuppressSync = true;
                SaveProfiles();
                SaveLeaderboard();
                SuppressSync = false;
            }

            // Outfits saved by 0.2.0 used non-unique ids; forget them (they get re-saved at the next race).
            bool migrated = false;
            foreach (var p in Profiles.Profiles.Where(p => p.OutfitVersion < 2))
            {
                p.ClearOutfit();
                p.OutfitVersion = 2;
                migrated = true;
            }
            if (migrated) SaveProfiles();
        }

        private static T TryLoad<T>(string name) where T : class
        {
            string error;
            try
            {
                if (!_storage.JsonFileExists(name)) return null;
                var result = _storage.TryLoadFromJson<T>(name);
                if (result.IsSuccess && result.Value != null) return result.Value;
                error = result.Error ?? "empty file";
            }
            catch (Exception e)
            {
                error = e.Message;
            }

            // Never let a file we couldn't read be overwritten by an empty one: move it aside.
            string moved = Quarantine(name);
            Plugin.Log.LogError($"Could not read {name}.json ({error}). " +
                                (moved != null ? $"It was moved to {System.IO.Path.GetFileName(moved)}. " : "") +
                                "Restore a backup from the Couch Party window (F8 > Backups).");
            LoadWarning = $"Couldn't read {name}.json; it was set aside. Restore a backup from F8 > Backups.";
            return null;
        }

        private static string Quarantine(string name)
        {
            try
            {
                string path = FilePath(name);
                if (!System.IO.File.Exists(path)) return null;
                string target = System.IO.Path.Combine(DataDir, $"{name}.unreadable-{DateTime.Now:yyyy-MM-dd_HHmmss}.json");
                System.IO.File.Move(path, target);
                return target;
            }
            catch (Exception e)
            {
                Plugin.Log.LogError($"Could not move {name}.json aside: {e.Message}");
                return null;
            }
        }

        public static void SaveProfiles()
        {
            Save(ProfilesFile, Profiles);
            if (!SuppressSync) Sync.MarkDirty();
        }

        public static void SaveLeaderboard()
        {
            Save(LeaderboardFile, Leaderboard);
            if (!SuppressSync) Sync.MarkDirty();
        }

        /// <summary>This PC's name, as the sync server calls its key. Saved (and synced) when it changes.</summary>
        public static void SetMachineName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            name = name.Trim();
            if (Profiles.MachineNames.TryGetValue(MachineId, out var have) && have.Name == name) return;
            Profiles.MachineNames[MachineId] = new MachineName { Name = name, Updated = DateTime.UtcNow };
            SuppressSync = true; // we're in the middle of a sync, which takes it along
            SaveProfiles();
            SuppressSync = false;
            Plugin.Log.LogInfo($"Sync: this PC's key is called '{name}'.");
        }

        /// <summary>Name of the PC with this machine id, if any PC has synced with it.</summary>
        public static string MachineNameOf(string machineId) =>
            machineId != null && Profiles.MachineNames.TryGetValue(machineId, out var m) ? m?.Name : null;

        public static void RenameProfile(Profile p, string name)
        {
            p.Name = name;
            p.Modified = DateTime.UtcNow;
            SaveProfiles();
        }

        /// <summary>
        /// Starts a new season: wipes all stats and leaderboards (and with <paramref name="profilesToo"/> all profiles),
        /// on this PC and, through sync, on every other PC. A backup that is kept forever is made first.
        /// </summary>
        public static void StartFresh(bool profilesToo)
        {
            Backups.Create(profilesToo ? "before wiping everything" : "before start fresh", keep: true, force: true);
            var now = DateTime.UtcNow;
            Profiles.SeasonStart = now;
            foreach (var p in Profiles.Profiles)
            {
                p.StatsByMachine.Clear();
                p.StatsResetAt = now;
            }
            if (profilesToo)
            {
                Profiles.ProfilesWipedAt = now;
                Profiles.Profiles.Clear();
                for (int i = 0; i < 4; i++) Profiles.SlotProfileIds[i] = null;
            }
            Leaderboard = new LeaderboardData();
            StatsChanged();
            SaveProfiles();
            SaveLeaderboard();
            Game.ApplyNames();
            Plugin.Log.LogInfo(profilesToo ? "Started fresh: everything wiped." : "Started fresh: stats and leaderboards wiped.");
        }

        // ---------------- Sync document ----------------

        /// <summary>A copy of everything that syncs (profiles, stats, leaderboards).</summary>
        public static SyncDoc ToSyncDoc() => SyncDoc.Clone(new SyncDoc
        {
            Profiles = Profiles.Profiles.ToList(),
            Leaderboard = Leaderboard,
            SeasonStart = Profiles.SeasonStart,
            ProfilesWipedAt = Profiles.ProfilesWipedAt,
            MachineNames = Profiles.MachineNames,
            JoinedProfiles = Profiles.JoinedProfiles,
            DeletedProfiles = Profiles.DeletedProfiles,
            Undone = Profiles.Undone,
        });

        /// <summary>Takes merged data. Player 1-4 assignments and outfits stay as they are on this PC.</summary>
        public static void ApplySyncDoc(SyncDoc doc)
        {
            var joined = doc.JoinedProfiles ?? new Dictionary<string, string>();
            string Resolve(string id) => Sync.FinalId(joined, id);
            var local = Profiles.Profiles.ToDictionary(p => p.Id);
            foreach (var p in doc.Profiles)
            {
                // A profile joined into this one keeps lending its outfit (this PC may only have known that one).
                if (!local.TryGetValue(p.Id, out var mine))
                    mine = local.Values.FirstOrDefault(l => l.HasOutfit && Resolve(l.Id) == p.Id);
                if (mine != null)
                {
                    p.SoapboxId = mine.SoapboxId; p.HatId = mine.HatId; p.ColorId = mine.ColorId;
                    p.SoapboxName = mine.SoapboxName; p.HatName = mine.HatName; p.ColorName = mine.ColorName;
                    p.Garage = mine.Garage;
                    p.OutfitVersion = mine.OutfitVersion;
                }
                else
                {
                    p.ClearOutfit();
                    p.OutfitVersion = 2;
                }
            }
            Profiles.Profiles = doc.Profiles.ToList();
            Profiles.SeasonStart = doc.SeasonStart;
            Profiles.ProfilesWipedAt = doc.ProfilesWipedAt;
            Profiles.MachineNames = doc.MachineNames ?? new Dictionary<string, MachineName>();
            Profiles.JoinedProfiles = joined;
            Profiles.DeletedProfiles = doc.DeletedProfiles ?? new Dictionary<string, DateTime>();
            Profiles.Undone = doc.Undone ?? new List<DateTime>();
            foreach (var id in Profiles.DeletedProfiles.Keys) Session.ForgetProfile(id);
            for (int i = 0; i < 4; i++)
            {
                if (!string.IsNullOrEmpty(Profiles.SlotProfileIds[i])) Profiles.SlotProfileIds[i] = Resolve(Profiles.SlotProfileIds[i]);
                if (GetProfile(Profiles.SlotProfileIds[i]) == null) Profiles.SlotProfileIds[i] = null;
            }
            Session.RemapProfiles(Resolve);
            Leaderboard = doc.Leaderboard;
            StatsChanged();

            SuppressSync = true;
            SaveProfiles();
            SaveLeaderboard();
            SuppressSync = false;
            Game.ApplyNames();
        }

        private static void Save(string name, object data)
        {
            try { _storage?.SaveToJson(name, data); }
            catch (Exception e) { Plugin.Log.LogError($"Could not save {name}.json: {e}"); }
        }

        // ---- Profile helpers ----

        public static Profile GetProfile(string id) =>
            string.IsNullOrEmpty(id) ? null : Profiles.Profiles.FirstOrDefault(p => p.Id == id);

        /// <summary>Profile assigned to a 0-based slot (Player 1 = slot 0).</summary>
        public static Profile GetSlotProfile(int slot) =>
            slot < 0 || slot >= 4 ? null : GetProfile(Profiles.SlotProfileIds[slot]);

        public static void AssignSlot(int slot, Profile profile)
        {
            if (slot < 0 || slot >= 4) return;
            // A profile can only sit in one slot at a time.
            if (profile != null)
                for (int i = 0; i < 4; i++)
                    if (Profiles.SlotProfileIds[i] == profile.Id) Profiles.SlotProfileIds[i] = null;
            Profiles.SlotProfileIds[slot] = profile?.Id;
            SaveProfiles();
        }

        /// <summary>
        /// Reset one player: all their stats and all their leaderboard times go, on every synced PC (the profile
        /// itself stays). Times recorded before the reset don't come back from PCs that were offline.
        /// </summary>
        public static void ResetProfile(Profile profile)
        {
            var now = DateTime.UtcNow;
            profile.StatsByMachine.Clear();
            profile.StatsResetAt = now;
            profile.TimesResetAt = now;
            RemoveTimes(profile.Id);
            Session.ForgetProfile(profile.Id);
            StatsChanged();
            SaveProfiles();
            SaveLeaderboard();
        }

        /// <summary>Deletes a profile for good: the profile, its stats and its leaderboard times, on every synced PC.</summary>
        public static void DeleteProfileForGood(Profile profile)
        {
            Profiles.Profiles.RemoveAll(p => p.Id == profile.Id);
            Profiles.DeletedProfiles[profile.Id] = DateTime.UtcNow;
            for (int i = 0; i < 4; i++)
                if (Profiles.SlotProfileIds[i] == profile.Id) Profiles.SlotProfileIds[i] = null;
            RemoveTimes(profile.Id);
            Session.ForgetProfile(profile.Id);
            StatsChanged();
            SaveProfiles();
            SaveLeaderboard();
        }

        /// <summary>How many leaderboard times a profile has (for the delete / reset question).</summary>
        public static int TimesOf(string profileId) =>
            Leaderboard.Levels.Values.Sum(l => l.Runs.Count(r => r.ProfileId == profileId));

        private static void RemoveTimes(string profileId)
        {
            foreach (var level in Leaderboard.Levels.Values) level.RemovePlayer(profileId);
        }

        /// <summary>
        /// Adds a player: always a new profile, with no stats or times. A player deleted before starts from
        /// nothing (archiving, which brought old profiles back, went in 1.2.0).
        /// </summary>
        public static Profile AddProfile(string name, ulong steamId)
        {
            var profile = new Profile { Name = name, SteamId = steamId, OutfitVersion = 2, Modified = DateTime.UtcNow, Created = DateTime.UtcNow, CreatedOn = MachineId };
            Profiles.Profiles.Add(profile);
            SaveProfiles();
            return profile;
        }

        /// <summary>Name to show for a leaderboard entry: the profile's current name if it still exists.</summary>
        public static string DisplayName(BestTime entry) => GetProfile(entry.ProfileId)?.Name ?? entry.Name;
        public static string DisplayName(RunRecord run) => GetProfile(run.ProfileId)?.Name ?? run.Name;
    }
}
