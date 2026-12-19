// Couch Party tests: sync merge rules, old save-file conversion, Start fresh (seasons) and the version guard.
// These are the parts where a bug would quietly lose or mix up shared data on every synced PC, and they're
// hard to test by playing (two PCs, one offline, a wipe in between...). Gameplay (crashes, bumps, cats, UI)
// needs the game and isn't covered here.
//
// Build the mod first (repo root):   dotnet build -c Release
// Then run:                          dotnet run --project tests/CouchParty.Tests -c Release
// Exit code = number of failed checks (0 = all passed).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CouchParty;
using Newtonsoft.Json;

int failures = 0;
void Check(string what, bool ok) { Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}"); if (!ok) failures++; }

// Sync.Merge is internal: call it through reflection.
var syncType = typeof(SyncDoc).Assembly.GetType("CouchParty.Sync");
var merge = syncType.GetMethod("Merge", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
SyncDoc Merge(SyncDoc a, SyncDoc b) => (SyncDoc)merge.Invoke(null, new object[] { a, b });
// Maps are kept by author and name. The docs below are set up with other keys (the game's level id, as 1.6.0
// saved them), so every merge also checks that old keys move over.
string K(string name) => LeaderboardData.KeyFor(name, null);

DateTime t0 = new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);

// ---- PC A: Alice with stats from machine A, two runs on map M
var a = new SyncDoc();
var sA = new Profile { Id = "p1", Name = "Alice", Modified = t0 };
sA.StatsByMachine["A"] = new PlayerStats { Races = 10, Wins = 4, Crashes = 7, TopSpeedKmh = 150, CatsPetted = 2, MostRollsInJump = 3, Updated = t0.AddHours(1) };
var mA = new Profile { Id = "p2", Name = "Carol", Modified = t0 };
a.Profiles.AddRange(new[] { sA, mA });
var levelA = new LevelRecords { LevelName = "test-map", LastPlayed = t0.AddHours(1).ToLocalTime() };
levelA.RacesByMachine["A"] = 5;
levelA.Runs.Add(new RunRecord { Id = "r1", ProfileId = "p1", Name = "Alice", Time = 30f, Machine = "A" });
levelA.Runs.Add(new RunRecord { Id = "r2", ProfileId = "p2", Name = "Carol", Time = 28f, Machine = "A" });
levelA.RebuildBest();
a.Leaderboard.Levels["M"] = levelA;

// ---- PC B (friend's): Alice renamed later, stats from machine B, one run of its own + r2 deleted there
var b = new SyncDoc();
var sB = new Profile { Id = "p1", Name = "Alice-renamed", Modified = t0.AddHours(2) };
sB.StatsByMachine["B"] = new PlayerStats { Races = 3, Wins = 1, Crashes = 2, TopSpeedKmh = 190, CatsPetted = 1, MostRollsInJump = 2, Updated = t0.AddHours(2) };
sB.StatsByMachine["A"] = new PlayerStats { Races = 8, Wins = 3, Updated = t0 }; // older copy of A's stats
var newcomer = new Profile { Id = "p3", Name = "Bob", Modified = t0 };
b.Profiles.AddRange(new[] { sB, newcomer });
var levelB = new LevelRecords { LevelName = "test-map", LastPlayed = t0.AddHours(3).ToLocalTime() };
levelB.RacesByMachine["B"] = 2;
levelB.RacesByMachine["A"] = 4; // older count from A
levelB.Runs.Add(new RunRecord { Id = "r1", ProfileId = "p1", Name = "Alice", Time = 30f, Machine = "A" });
levelB.Runs.Add(new RunRecord { Id = "r3", ProfileId = "p1", Name = "Alice", Time = 27f, Machine = "B" });
b.Leaderboard.Levels["M"] = levelB;
b.Leaderboard.DeletedRunIds.Add("r2");
// A map cleared on B after it was last played on A
var levelX = new LevelRecords { LevelName = "old", LastPlayed = t0.ToLocalTime() };
levelX.Runs.Add(new RunRecord { Id = "rx", ProfileId = "p1", Time = 50f });
a.Leaderboard.Levels["X"] = levelX;
b.Leaderboard.ClearedLevels["X"] = t0.AddHours(5);

var m = Merge(a, b);
var p1 = m.Profiles.Single(p => p.Id == "p1");
Check("profiles from both sides kept (3)", m.Profiles.Count == 3);
Check("newest rename wins", p1.Name == "Alice-renamed");
Check("per-machine stats: newer A entry kept", p1.StatsByMachine["A"].Races == 10);
Check("per-machine stats: B entry added", p1.StatsByMachine["B"].Races == 3);
var total = PlayerStats.Sum(p1.StatsByMachine.Values);
Check("totals summed (races 13, wins 5, crashes 9, cats 3)", total.Races == 13 && total.Wins == 5 && total.Crashes == 9 && total.CatsPetted == 3);
Check("top speed takes max (190)", Math.Abs(total.TopSpeedKmh - 190) < 0.01);
Check("most rolls in one jump takes max (3)", total.MostRollsInJump == 3);
var lm = m.Leaderboard.Levels[K("test-map")];
Check("runs: union minus deleted (r1, r3)", lm.Runs.Select(r => r.Id).OrderBy(x => x).SequenceEqual(new[] { "r1", "r3" }));
Check("deleted run stays deleted", m.Leaderboard.DeletedRunIds.Contains("r2") && !lm.Best.ContainsKey("p2"));
Check("best rebuilt from runs (Alice 27.0)", Math.Abs(lm.Best["p1"].Time - 27f) < 0.001);
Check("races per machine take max (A 5, B 2 => 7)", lm.RacesPlayed == 7);
Check("cleared map stays gone", !m.Leaderboard.Levels.ContainsKey(K("old")));

var m2 = Merge(b, a);
Check("merge is symmetric (same JSON both ways)", JsonConvert.SerializeObject(m2.Profiles.OrderBy(p => p.Id).Select(p => new { p.Id, p.Name, R = PlayerStats.Sum(p.StatsByMachine.Values).Races })) ==
                                                   JsonConvert.SerializeObject(m.Profiles.OrderBy(p => p.Id).Select(p => new { p.Id, p.Name, R = PlayerStats.Sum(p.StatsByMachine.Values).Races })));
var m3 = Merge(m, m);
Check("merging with itself changes nothing", m3.ToJson() == m.ToJson());

// Stats reset travels: reset on B after A's stats were updated
var c = SyncDoc.Clone(m);
c.Profiles.Single(p => p.Id == "p1").StatsByMachine.Clear();
c.Profiles.Single(p => p.Id == "p1").StatsResetAt = t0.AddHours(10);
var m4 = Merge(m, c);
Check("stats reset wins over older stats", m4.Profiles.Single(p => p.Id == "p1").StatsByMachine.Count == 0);

// Archiving is gone (1.2.0): a profile archived by an older version is an ordinary one
var archivedJson = "{\"Profiles\":[{\"Id\":\"a\",\"Name\":\"kept\"}],\"Archived\":[{\"Id\":\"b\",\"Name\":\"was archived\",\"IsArchived\":true}]}";
var oldProfiles = JsonConvert.DeserializeObject<ProfileData>(archivedJson);
Check("old profile file: archived list is read", oldProfiles.LoadedLegacyArchived?.Single().Id == "b");
Check("archived list not written back out", !JsonConvert.SerializeObject(oldProfiles).Contains("\"Archived\""));
var syncedArchived = JsonConvert.DeserializeObject<Profile>("{\"Id\":\"c\",\"Name\":\"x\",\"IsArchived\":true}");
Check("old sync data: IsArchived is ignored", !JsonConvert.SerializeObject(syncedArchived).Contains("IsArchived"));

// ---- Favourite maps: saved in profiles.json, this PC only
Check("old profile file: no favourite maps, an empty list", oldProfiles.FavouriteMaps != null && oldProfiles.FavouriteMaps.Count == 0);
oldProfiles.FavouriteMaps["uid-a01"] = "Level A-01";
var favBack = JsonConvert.DeserializeObject<ProfileData>(JsonConvert.SerializeObject(oldProfiles));
Check("favourite maps are saved and read back", favBack.FavouriteMaps.TryGetValue("uid-a01", out var favName) && favName == "Level A-01");
Check("favourite maps never go to the sync server", typeof(SyncDoc).GetProperty("FavouriteMaps") == null);

// ---- Old save format: legacy Stats / RacesPlayed fields are picked up when reading
var oldProfile = JsonConvert.DeserializeObject<Profile>("{\"Id\":\"x\",\"Name\":\"old\",\"Stats\":{\"Races\":12,\"Wins\":5}}");
Check("old profile file: stats read into LoadedLegacyStats", oldProfile.LoadedLegacyStats != null && oldProfile.LoadedLegacyStats.Races == 12);
var reser = JsonConvert.SerializeObject(oldProfile);
Check("legacy 'Stats' field not written back out", !reser.Contains("\"Stats\""));
var oldLevel = JsonConvert.DeserializeObject<LevelRecords>("{\"LevelName\":\"m\",\"RacesPlayed\":9}");
Check("old level file: RacesPlayed read into LoadedLegacyRaces", oldLevel.LoadedLegacyRaces == 9);
Check("legacy 'RacesPlayed' not written back out", !JsonConvert.SerializeObject(oldLevel).Contains("RacesPlayed"));

// ---- Start fresh (seasons)
var wipeAt = t0.AddDays(1);
var offline = SyncDoc.Clone(m);                 // a PC that was offline during the wipe, still has old data
var p1off = offline.Profiles.Single(p => p.Id == "p1");
p1off.StatsByMachine["C"] = new PlayerStats { Races = 50, Updated = wipeAt.AddHours(1) }; // old-season numbers, updated after the wipe
var lateRun = new RunRecord { Id = "late", ProfileId = "p1", Name = "Alice", Time = 40f, Date = wipeAt.AddHours(2).ToLocalTime() };
offline.Leaderboard.Levels[K("test-map")].Runs.Add(lateRun);  // raced after the wipe, while offline

var wiped = SyncDoc.Clone(m);                    // the PC that pressed Start fresh (keep profiles)
wiped.SeasonStart = wipeAt;
foreach (var p in wiped.Profiles) { p.StatsByMachine.Clear(); p.StatsResetAt = wipeAt; }
wiped.Leaderboard = new LeaderboardData();

var w = Merge(offline, wiped);
Check("start fresh: season travels", w.SeasonStart == wipeAt);
Check("start fresh: profiles kept", w.Profiles.Count == m.Profiles.Count);
Check("start fresh: old-season stats dropped, even if updated after the wipe", w.Profiles.All(p => p.StatsByMachine.Count == 0));
Check("start fresh: old runs dropped, run after the wipe kept",
      w.Leaderboard.Levels.TryGetValue(K("test-map"), out var wm) && wm.Runs.Select(r => r.Id).SequenceEqual(new[] { "late" }));
Check("start fresh: old race counts dropped", wm != null && wm.RacesPlayed == 0);
Check("start fresh: same result both ways", Merge(wiped, offline).ToJson() == w.ToJson());

// New-season stats survive later merges
var after = SyncDoc.Clone(w);
after.Profiles.Single(p => p.Id == "p1").StatsByMachine["A"] = new PlayerStats { Races = 2, Season = wipeAt, Updated = wipeAt.AddHours(3) };
Check("start fresh: new-season stats kept", Merge(after, offline).Profiles.Single(p => p.Id == "p1").StatsByMachine["A"].Races == 2);

// Wipe everything: profiles not touched since the wipe are dropped; one added later survives
var all = SyncDoc.Clone(wiped);
all.ProfilesWipedAt = wipeAt; all.Profiles.Clear();
var offline2 = SyncDoc.Clone(offline);
offline2.Profiles.Add(new Profile { Id = "new", Name = "added later", Modified = wipeAt.AddHours(5) });
var wa = Merge(offline2, all);
Check("wipe everything: old profiles dropped, later one kept", wa.Profiles.Select(p => p.Id).SequenceEqual(new[] { "new" }));

// ---- Version guard
var isNewer = syncType.GetMethod("IsNewer", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
bool Newer(string x, string y) => (bool)isNewer.Invoke(null, new object[] { x, y });
Check("version guard: 0.9.4 newer than 0.9.3", Newer("0.9.4", "0.9.3"));
Check("version guard: 1.0.0 newer than 0.10.0", Newer("1.0.0", "0.10.0") && !Newer("0.9.10", "0.10.0"));
Check("version guard: 0.10.0 newer than 0.9.9 (numeric, not text)", Newer("0.10.0", "0.9.9"));
Check("version guard: missing version counts as oldest", Newer("0.9.4", null) && !Newer(null, "0.9.4"));
Check("version guard: same version is not newer", !Newer("0.9.4", "0.9.4"));
var va = SyncDoc.Clone(m); va.WrittenBy = "0.9.4"; var vb = SyncDoc.Clone(m); vb.WrittenBy = "1.0.0";
Check("version guard: merge keeps the newest WrittenBy", Merge(va, vb).WrittenBy == "1.0.0" && Merge(vb, va).WrittenBy == "1.0.0");

// ---- Same Steam friend added on two PCs before they synced: joined into the older profile
var ja = new SyncDoc();
var bobA = new Profile { Id = "bobA", Name = "Bob", SteamId = 76561190000000042, Modified = t0, Created = t0, CreatedOn = "A" };
bobA.StatsByMachine["A"] = new PlayerStats { Races = 5, Wins = 2, Updated = t0.AddHours(1) };
ja.Profiles.Add(bobA);
var jlA = new LevelRecords { LevelName = "test-map", LastPlayed = t0.AddHours(1).ToLocalTime() };
jlA.Runs.Add(new RunRecord { Id = "jr1", ProfileId = "bobA", Name = "Bob", Time = 31f, Machine = "A", Date = t0 });
jlA.RebuildBest();
ja.Leaderboard.Levels["J"] = jlA;
ja.MachineNames["A"] = new MachineName { Name = "living-room", Updated = t0 };

var jb = new SyncDoc();
var bobB = new Profile { Id = "bobB", Name = "Bobby", SteamId = 76561190000000042, Modified = t0.AddHours(3), Created = t0.AddHours(2), CreatedOn = "B" };
bobB.StatsByMachine["B"] = new PlayerStats { Races = 3, Wins = 1, Updated = t0.AddHours(3) };
jb.Profiles.Add(bobB);
var jlB = new LevelRecords { LevelName = "test-map", LastPlayed = t0.AddHours(3).ToLocalTime() };
jlB.Runs.Add(new RunRecord { Id = "jr2", ProfileId = "bobB", Name = "Bobby", Time = 29f, Machine = "B", Date = t0.AddHours(3) });
jlB.RebuildBest();
jb.Leaderboard.Levels["J"] = jlB;
jb.MachineNames["B"] = new MachineName { Name = "cabin", Updated = t0 };

var jm = Merge(ja, jb);
var bob = jm.Profiles.SingleOrDefault(p => p.SteamId == 76561190000000042);
Check("join: one profile left, the older one (bobA)", jm.Profiles.Count(p => p.SteamId == 76561190000000042) == 1 && bob?.Id == "bobA");
Check("join: newest name wins, created where it was first made", bob?.Name == "Bobby" && bob.Created == t0 && bob.CreatedOn == "A");
Check("join: stats from both added up (8 races)", bob != null && PlayerStats.Sum(bob.StatsByMachine.Values).Races == 8);
Check("join: times moved over (best 29.0, both runs)", jm.Leaderboard.Levels[K("test-map")].Runs.All(r => r.ProfileId == "bobA") &&
      Math.Abs(jm.Leaderboard.Levels[K("test-map")].Best["bobA"].Time - 29f) < 0.001 && !jm.Leaderboard.Levels[K("test-map")].Best.ContainsKey("bobB"));
Check("join: same result both ways", JsonConvert.SerializeObject(Merge(jb, ja).Profiles.Select(p => new { p.Id, p.Name, R = PlayerStats.Sum(p.StatsByMachine.Values).Races })) ==
      JsonConvert.SerializeObject(jm.Profiles.Select(p => new { p.Id, p.Name, R = PlayerStats.Sum(p.StatsByMachine.Values).Races })));
Check("join: remembered (bobB -> bobA)", jm.JoinedProfiles.TryGetValue("bobB", out var into) && into == "bobA");

// A third PC still had the old profile and raced with it offline: joins in without counting anything twice.
var jc = new SyncDoc();
var bobC = new Profile { Id = "bobB", Name = "Bobby", SteamId = 76561190000000042, Modified = t0.AddHours(3), Created = t0.AddHours(2), CreatedOn = "B" };
bobC.StatsByMachine["B"] = new PlayerStats { Races = 3, Wins = 1, Updated = t0.AddHours(3) };
bobC.StatsByMachine["C"] = new PlayerStats { Races = 4, Updated = t0.AddHours(5) };
jc.Profiles.Add(bobC);
var jm2 = Merge(jm, jc);
var bob2 = jm2.Profiles.Single(p => p.SteamId == 76561190000000042);
Check("join again later: 12 races (B once, plus C's 4)", jm2.Profiles.Count(p => p.SteamId == 76561190000000042) == 1 && PlayerStats.Sum(bob2.StatsByMachine.Values).Races == 12);
Check("join: merging the result with itself changes nothing", Merge(jm2, jm2).ToJson() == jm2.ToJson());

// Typed-in names are never joined (two people can have the same name).
var na = new SyncDoc(); na.Profiles.Add(new Profile { Id = "n1", Name = "Carol", Modified = t0, Created = t0 });
var nb = new SyncDoc(); nb.Profiles.Add(new Profile { Id = "n2", Name = "Carol", Modified = t0, Created = t0 });
Check("join: same typed-in name stays two profiles", Merge(na, nb).Profiles.Count == 2);

// PC names: union; the newest name for a PC wins.
var pcA = new SyncDoc(); pcA.MachineNames["A"] = new MachineName { Name = "old-name", Updated = t0 };
var pcB = new SyncDoc(); pcB.MachineNames["A"] = new MachineName { Name = "living-room", Updated = t0.AddHours(1) };
pcB.MachineNames["B"] = new MachineName { Name = "cabin", Updated = t0 };
var pcm = Merge(pcA, pcB);
Check("PC names: newest wins, both PCs kept", pcm.MachineNames["A"].Name == "living-room" && pcm.MachineNames["B"].Name == "cabin" &&
      Merge(pcB, pcA).MachineNames["A"].Name == "living-room");

// Created: the earliest date wins (old profiles get a guessed date on each PC).
var ca = new SyncDoc(); ca.Profiles.Add(new Profile { Id = "c1", Name = "Dave", Modified = t0, Created = t0.AddDays(2) });
var cb = new SyncDoc(); cb.Profiles.Add(new Profile { Id = "c1", Name = "Dave", Modified = t0, Created = t0, CreatedOn = "B" });
Check("created: earliest date wins, with its PC", Merge(ca, cb).Profiles[0].Created == t0 && Merge(ca, cb).Profiles[0].CreatedOn == "B" &&
      Merge(cb, ca).Profiles[0].Created == t0);

// ---- Delete for good: gone on every PC, and an offline PC can't bring it back
var da = new SyncDoc();
da.DeletedProfiles["erin"] = t0.AddHours(4);
var db = new SyncDoc();
var erin = new Profile { Id = "erin", Name = "Erin", Modified = t0.AddHours(5), Created = t0 };
erin.StatsByMachine["B"] = new PlayerStats { Races = 7, Updated = t0.AddHours(5) };
db.Profiles.Add(erin);
var dl = new LevelRecords { LevelName = "test-map", LastPlayed = t0.AddHours(5).ToLocalTime() };
dl.Runs.Add(new RunRecord { Id = "er1", ProfileId = "erin", Name = "Erin", Time = 25f, Machine = "B", Date = t0.AddHours(5) });
dl.RebuildBest();
db.Leaderboard.Levels["D"] = dl;
var dm = Merge(da, db);
Check("delete: profile gone everywhere (even changed later offline)", !dm.Profiles.Any(p => p.Id == "erin") && !Merge(db, da).Profiles.Any(p => p.Id == "erin"));
Check("delete: their times gone, record freed", !dm.Leaderboard.Levels[K("test-map")].Runs.Any() && !dm.Leaderboard.Levels[K("test-map")].Best.ContainsKey("erin"));

// ---- Reset one player: their stats and their times from before the reset go; newer ones stay
var ra = new SyncDoc();
var fay = new Profile { Id = "fay", Name = "Fay", Modified = t0, Created = t0, StatsResetAt = t0.AddHours(3), TimesResetAt = t0.AddHours(3) };
ra.Profiles.Add(fay);
var rb = new SyncDoc();
var fayB = new Profile { Id = "fay", Name = "Fay", Modified = t0, Created = t0 };
fayB.StatsByMachine["B"] = new PlayerStats { Races = 9, Updated = t0.AddHours(1) };
rb.Profiles.Add(fayB);
var rl = new LevelRecords { LevelName = "test-map", LastPlayed = t0.AddHours(4).ToLocalTime() };
rl.Runs.Add(new RunRecord { Id = "fr1", ProfileId = "fay", Name = "Fay", Time = 22f, Machine = "B", Date = t0.AddHours(1) });
rl.Runs.Add(new RunRecord { Id = "fr2", ProfileId = "fay", Name = "Fay", Time = 26f, Machine = "B", Date = t0.AddHours(4) });
rl.RebuildBest();
rb.Leaderboard.Levels["R"] = rl;
var rm = Merge(ra, rb);
var fayM = rm.Profiles.Single(p => p.Id == "fay");
Check("reset: profile kept, old stats from an offline PC dropped", PlayerStats.Sum(fayM.StatsByMachine.Values).Races == 0);
Check("reset: times from before the reset gone, newer one kept (26.0)", rm.Leaderboard.Levels[K("test-map")].Runs.Select(r => r.Id).SequenceEqual(new[] { "fr2" }) &&
      Math.Abs(rm.Leaderboard.Levels[K("test-map")].Best["fay"].Time - 26f) < 0.001);
Check("reset: same result both ways", Merge(rb, ra).Leaderboard.Levels[K("test-map")].Runs.Select(r => r.Id).SequenceEqual(new[] { "fr2" }));

// ---- Times kept per player: each player's 10 fastest per map, so a slow player's best never drops off
var ka = new SyncDoc();
var kl = new LevelRecords { LevelName = "test-map", LastPlayed = t0.ToLocalTime() };
for (int i = 0; i < 15; i++) kl.Runs.Add(new RunRecord { Id = $"fast{i}", ProfileId = "p1", Name = "Alice", Time = 20f + i, Machine = "A", Date = t0 });
kl.Runs.Add(new RunRecord { Id = "slow", ProfileId = "p2", Name = "Carol", Time = 99f, Machine = "A", Date = t0 });
kl.RebuildBest();
kl.Best["p1"].Finishes = 40;
ka.Leaderboard.Levels["K"] = kl;
var kb = new SyncDoc();
var klb = new LevelRecords { LevelName = "test-map", LastPlayed = t0.ToLocalTime() };
klb.Runs.Add(new RunRecord { Id = "fast0", ProfileId = "p1", Name = "Alice", Time = 20f, Machine = "A", Date = t0 });
klb.RebuildBest();
klb.Best["p1"].Finishes = 55;
kb.Leaderboard.Levels["K"] = klb;
var km = Merge(ka, kb).Leaderboard.Levels[K("test-map")];
Check("runs: 10 per player kept, the slow player's best too", km.Runs.Count(r => r.ProfileId == "p1") == 10 && km.Best.ContainsKey("p2"));
Check("runs: finish count is the higher one, whichever PC merges", km.Best["p1"].Finishes == 55 && Merge(kb, ka).Leaderboard.Levels[K("test-map")].Best["p1"].Finishes == 55);

// ---- Undone on the server (server.py undo writes "Undone"): the merge ignores those wipes, deletes and resets
var ua = new SyncDoc();                                     // the server's copy from before, plus the undo
var gus = new Profile { Id = "gus", Name = "Gus", Modified = t0, Created = t0 };
gus.StatsByMachine["A"] = new PlayerStats { Races = 12, Updated = t0.AddHours(1) };
ua.Profiles.Add(gus);
var ul = new LevelRecords { LevelName = "test-map", LastPlayed = t0.AddHours(1).ToLocalTime() };
ul.Runs.Add(new RunRecord { Id = "g1", ProfileId = "gus", Name = "Gus", Time = 25f, Machine = "A", Date = t0.AddHours(1) });
ul.RacesByMachine["A"] = 12;
ul.RebuildBest();
ua.Leaderboard.Levels["U"] = ul;
DateTime wipe = t0.AddHours(5);
var uw = new SyncDoc { SeasonStart = wipe };                // a PC that pressed Start fresh (stats and times)
var gusW = new Profile { Id = "gus", Name = "Gus", Modified = t0, Created = t0, StatsResetAt = wipe };
uw.Profiles.Add(gusW);
var uwl = new LevelRecords { LevelName = "test-map", LastPlayed = wipe.AddHours(1).ToLocalTime(), Season = wipe };
uwl.Runs.Add(new RunRecord { Id = "g2", ProfileId = "gus", Name = "Gus", Time = 24f, Machine = "B", Date = wipe.AddHours(1) });
uwl.RebuildBest();
uw.Leaderboard.Levels["U"] = uwl;
Check("undo: without it, the wipe wins", !Merge(ua, uw).Leaderboard.Levels[K("test-map")].Runs.Any(r => r.Id == "g1"));
ua.Undone.Add(wipe);
foreach (var (what, um) in new[] { ("restored first", Merge(ua, uw)), ("wiped PC first", Merge(uw, ua)) })
{
    Check($"undo Start fresh ({what}): old runs back, the one since kept", um.Leaderboard.Levels[K("test-map")].Runs.Select(r => r.Id).OrderBy(x => x).SequenceEqual(new[] { "g1", "g2" }));
    Check($"undo Start fresh ({what}): stats from before back (12)", PlayerStats.Sum(um.Profiles.Single().StatsByMachine.Values).Races == 12);
    Check($"undo Start fresh ({what}): the season is the old one, the undo travels", um.SeasonStart == default && um.Undone.Count == 1);
}
var ud = SyncDoc.Clone(ua); ud.Undone.Clear();              // a PC that deleted Gus
DateTime del = t0.AddHours(6);
var udel = new SyncDoc(); udel.DeletedProfiles["gus"] = del;
var restoredDel = SyncDoc.Clone(ud); restoredDel.Undone.Add(del);
Check("undo: without it, the delete wins", !Merge(udel, ud).Profiles.Any());
var umd = Merge(udel, restoredDel);
Check("undo delete: the player and their times are back", umd.Profiles.Any(p => p.Id == "gus") && umd.Leaderboard.Levels[K("test-map")].Runs.Any(r => r.Id == "g1") && !umd.DeletedProfiles.Any());
DateTime reset = t0.AddHours(7);                            // a PC that reset Gus
var ur = SyncDoc.Clone(ud);
var gusR = ur.Profiles.Single(); gusR.StatsByMachine.Clear(); gusR.StatsResetAt = reset; gusR.TimesResetAt = reset;
ur.Leaderboard.Levels["U"].Runs.Clear(); ur.Leaderboard.Levels["U"].RebuildBest();
var restoredReset = SyncDoc.Clone(ud); restoredReset.Undone.Add(reset);
var umr = Merge(ur, restoredReset);
Check("undo reset: stats and times back", PlayerStats.Sum(umr.Profiles.Single().StatsByMachine.Values).Races == 12 &&
      umr.Leaderboard.Levels[K("test-map")].Runs.Any(r => r.Id == "g1") && umr.Profiles.Single().TimesResetAt == default);

// ---- One map, two level ids (seen 2026-12-12): the game on one PC remembered an old id for the map, the other
// PC read the real one, and the map had two leaderboards. Maps are kept by author and name now.
{
    LevelRecords Map(string at, string machine, int races, params (string id, string who, float time)[] runs)
    {
        var l = new LevelRecords { LevelName = "Big Loop", Author = "Alice", LastPlayed = DateTime.Parse(at).ToLocalTime() };
        l.RacesByMachine[machine] = races;
        foreach (var r in runs) l.Runs.Add(new RunRecord { Id = r.id, ProfileId = r.who, Name = r.who, Time = r.time, Machine = machine, Date = DateTime.Parse(at) });
        l.RebuildBest();
        return l;
    }
    string bigLoop = LeaderboardData.KeyFor("Big Loop", "Alice");
    Check("map key: author and name, any case or spaces", bigLoop == "alice/big loop" && LeaderboardData.KeyFor(" big loop ", "ALICE") == bigLoop);

    var home = new SyncDoc();   // what the server had: home's races under the old id, the friend's under the real one
    home.Leaderboard.Levels["oldId_alice"] = Map("2026-12-08T19:00:00Z", "A", 3, ("h1", "bob", 31f));
    home.Leaderboard.Levels["realId_alice"] = Map("2026-12-12T20:00:00Z", "B", 4, ("f1", "bob", 29f), ("f2", "carol", 30f));
    var one = Merge(home, new SyncDoc());
    Check("two ids: one leaderboard, under author and name", one.Leaderboard.Levels.Count == 1 && one.Leaderboard.Levels.ContainsKey(bigLoop));
    var big = one.Leaderboard.Levels[bigLoop];
    Check("two ids: every run kept, bests from all (Bob 29.0, Carol 30.0)", big.Runs.Count == 3 &&
          Math.Abs(big.Best["bob"].Time - 29f) < 0.001 && Math.Abs(big.Best["carol"].Time - 30f) < 0.001);
    Check("two ids: races of both kept (A 3, B 4)", big.RacesByMachine["A"] == 3 && big.RacesByMachine["B"] == 4);
    Check("two ids: finishes added up (Bob 2)", big.Best["bob"].Finishes == 2);

    var lb = new LeaderboardData();   // one PC with its own races under both ids: they are different races
    lb.Levels["oldId_alice"] = Map("2026-12-08T19:00:00Z", "A", 3);
    lb.Levels["realId_alice"] = Map("2026-12-12T20:00:00Z", "A", 2);
    Check("two ids on one PC: moved, races added up (5)", lb.Rekey(default) && lb.Levels.Count == 1 && lb.Levels[bigLoop].RacesPlayed == 5);
    Check("two ids on one PC: a second pass changes nothing", !lb.Rekey(default) && lb.Levels[bigLoop].RacesPlayed == 5);
    var later = new SyncDoc(); later.Leaderboard = lb;
    Check("two ids: an old copy of the same races doesn't count them twice (5)",
          Merge(later, home).Leaderboard.Levels[bigLoop].RacesByMachine["A"] == 5 && Merge(home, later).Leaderboard.Levels[bigLoop].RacesByMachine["A"] == 5);

    var cleared = new SyncDoc(); cleared.Leaderboard.ClearedLevels["oldId_alice"] = DateTime.Parse("2026-12-13T00:00:00Z").ToUniversalTime();
    Check("two ids: a map cleared under an old id stays cleared", !Merge(cleared, home).Leaderboard.Levels.ContainsKey(bigLoop) &&
          Merge(home, cleared).Leaderboard.ClearedLevels.ContainsKey(bigLoop));
    var noName = new SyncDoc(); noName.Leaderboard.Levels["someId"] = new LevelRecords { LastPlayed = DateTime.Now };
    noName.Leaderboard.Levels["someId"].RacesByMachine["A"] = 1;
    Check("a map without a name keeps its key", Merge(noName, new SyncDoc()).Leaderboard.Levels.ContainsKey("someId"));
}

// ---- The same, end to end: the real server (server/server.py) keeps the version before a wipe or delete,
//      `undo` restores it, and PCs syncing afterwards get everything back. Needs python3; skipped without it.
EndToEndUndo();

void EndToEndUndo()
{
    string repo = AppContext.BaseDirectory;
    while (repo != null && !System.IO.File.Exists(System.IO.Path.Combine(repo, "server", "server.py"))) repo = System.IO.Path.GetDirectoryName(repo);
    string serverPy = repo == null ? null : System.IO.Path.Combine(repo, "server", "server.py");
    string dataDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "couchparty-test-" + Guid.NewGuid().ToString("N"));
    string Py(params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("python3") { RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add(serverPy);
        foreach (var x in args) psi.ArgumentList.Add(x);
        psi.Environment["DATA_DIR"] = dataDir;
        using var pr = System.Diagnostics.Process.Start(psi);
        string o = pr.StandardOutput.ReadToEnd() + pr.StandardError.ReadToEnd();
        pr.WaitForExit();
        return o;
    }
    try { if (serverPy == null) throw new Exception(); Py("listkeys"); }   // throws when python3 isn't there
    catch { Console.WriteLine("SKIP  end-to-end undo (needs python3 and server/server.py)"); return; }

    var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); l.Start();
    int port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port; l.Stop();
    string KeyOf(string name) => Py("addkey", name).Trim().Split('\n').Last().Trim();
    string homeKey = KeyOf("home"), friendKey = KeyOf("friends-pc");
    var spsi = new System.Diagnostics.ProcessStartInfo("python3") { RedirectStandardOutput = true, RedirectStandardError = true };
    spsi.ArgumentList.Add(serverPy); spsi.ArgumentList.Add("serve");
    spsi.Environment["DATA_DIR"] = dataDir; spsi.Environment["PORT"] = port.ToString(); spsi.Environment["HOST"] = "127.0.0.1";
    var server = System.Diagnostics.Process.Start(spsi);
    var serverLog = new System.Text.StringBuilder();
    server.OutputDataReceived += (_, e) => { lock (serverLog) serverLog.AppendLine(e.Data); };
    server.BeginOutputReadLine(); server.BeginErrorReadLine();
    var http = new System.Net.Http.HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
    try
    {
        for (int i = 0; i < 50; i++)
        {
            try { if (http.GetAsync("/api/health").Result.IsSuccessStatusCode) break; } catch { }
            System.Threading.Thread.Sleep(100);
        }
        SyncDoc SyncPc(SyncDoc local, string key)   // what Sync.Run does: download, merge, upload
        {
            var get = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, "/api/data");
            get.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
            var res = http.SendAsync(get).Result;
            string etag = res.Headers.ETag?.Tag ?? "\"0\"";
            var merged = res.IsSuccessStatusCode ? Merge(local, SyncDoc.FromJson(res.Content.ReadAsStringAsync().Result)) : SyncDoc.Clone(local);
            merged.WrittenBy = "1.2.0";
            var put = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Put, "/api/data")
                { Content = new System.Net.Http.StringContent(merged.ToJson(), System.Text.Encoding.UTF8, "application/json") };
            put.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
            put.Headers.TryAddWithoutValidation("If-Match", etag);
            if (!http.SendAsync(put).Result.IsSuccessStatusCode) throw new Exception("upload refused");
            return merged;
        }
        int RacesOf(SyncDoc d, string steamName) =>
            d.Profiles.Where(p => p.Name == steamName).Sum(p => PlayerStats.Sum(p.StatsByMachine.Values).Races);

        // Before: me (Steam) and a friend, a map with a run each.
        DateTime t1 = DateTime.UtcNow.AddDays(-3);
        var before = new SyncDoc();
        var me = new Profile { Id = "me", Name = "Me", SteamId = 7, Modified = t1, Created = t1 };
        me.StatsByMachine["home"] = new PlayerStats { Races = 20, Updated = t1 };
        var fr = new Profile { Id = "fr", Name = "Friend", SteamId = 8, Modified = t1, Created = t1 };
        fr.StatsByMachine["friends-pc"] = new PlayerStats { Races = 5, Updated = t1 };
        before.Profiles.AddRange(new[] { me, fr });
        var lv = new LevelRecords { LevelName = "map", LastPlayed = t1.ToLocalTime() };
        lv.Runs.Add(new RunRecord { Id = "e1", ProfileId = "me", Name = "Me", Time = 30f, Machine = "home", Date = t1 });
        lv.Runs.Add(new RunRecord { Id = "e2", ProfileId = "fr", Name = "Friend", Time = 31f, Machine = "friends-pc", Date = t1 });
        lv.RacesByMachine["home"] = 20;
        lv.RebuildBest();
        before.Leaderboard.Levels["L"] = lv;
        var home = SyncPc(before, homeKey);
        var friend = SyncPc(SyncDoc.Clone(home), friendKey);

        // 1) The friend presses Start fresh with profiles; my PC syncs it, I add myself again and race once.
        DateTime T = DateTime.UtcNow.AddDays(-2);
        friend.SeasonStart = T; friend.ProfilesWipedAt = T;
        foreach (var p in friend.Profiles) { p.StatsByMachine.Clear(); p.StatsResetAt = T; }
        friend.Profiles.Clear(); friend.Leaderboard = new LeaderboardData();
        friend = SyncPc(friend, friendKey);
        home = SyncPc(home, homeKey);
        Check("e2e: the wipe reached my PC", !home.Profiles.Any());
        var me2 = new Profile { Id = "me2", Name = "Me", SteamId = 7, Modified = T.AddHours(1), Created = T.AddHours(1) };
        me2.StatsByMachine["home"] = new PlayerStats { Races = 2, Updated = T.AddHours(1), Season = T };
        home.Profiles.Add(me2);
        var lv2 = new LevelRecords { LevelName = "map", LastPlayed = T.AddHours(1).ToLocalTime(), Season = T };
        lv2.Runs.Add(new RunRecord { Id = "e3", ProfileId = "me2", Name = "Me", Time = 29f, Machine = "home", Date = T.AddHours(1) });
        lv2.RacesByMachine["home"] = 2;
        lv2.RebuildBest();
        home.Leaderboard.Levels["L"] = lv2;
        home = SyncPc(home, homeKey);

        string kept = Py("kept");
        Check("e2e: the server kept the version before the wipe, and says who did it", kept.Contains("before revision 2") && kept.Contains("Start fresh (profiles too)") && kept.Contains("by friends-pc"));
        string undo1 = Py("undo", "2");
        Check("e2e: undo Start fresh ran", undo1.Contains("Restored the data from before revision 2"));
        home = SyncPc(home, homeKey);
        friend = SyncPc(friend, friendKey);
        home = SyncPc(home, homeKey);
        foreach (var (who, d) in new[] { ("my PC", home), ("friend's PC", friend) })
        {
            Check($"e2e after undo ({who}): both players back, my two profiles joined into one", d.Profiles.Count == 2 && d.Profiles.Count(p => p.SteamId == 7) == 1);
            Check($"e2e after undo ({who}): runs from before and since (e1, e2, e3)", d.Leaderboard.Levels[K("map")].Runs.Select(r => r.Id).OrderBy(x => x).SequenceEqual(new[] { "e1", "e2", "e3" }));
            Check($"e2e after undo ({who}): my races add up (20 + 2), the friend's are back (5)", RacesOf(d, "Me") == 22 && RacesOf(d, "Friend") == 5);
        }
        string serverText; lock (serverLog) serverText = serverLog.ToString();
        Check("e2e: the server's log names the wipe and the PC", serverText.Contains("KEPT revision 2") && serverText.Contains("by friends-pc"));

        // 2) The friend presses Start fresh again (stats and times only); I race once more, then undo it.
        DateTime T2 = DateTime.UtcNow.AddDays(-1);
        friend.SeasonStart = T2;
        foreach (var p in friend.Profiles) { p.StatsByMachine.Clear(); p.StatsResetAt = T2; }
        friend.Leaderboard = new LeaderboardData();
        friend = SyncPc(friend, friendKey);
        home = SyncPc(home, homeKey);
        var meNow = home.Profiles.Single(p => p.SteamId == 7);
        meNow.StatsByMachine["home"] = new PlayerStats { Races = 1, Updated = T2.AddHours(1), Season = T2 };
        home = SyncPc(home, homeKey);
        var second = Py("kept").Split('\n').Last(x => x.StartsWith("before revision"));
        int rev2 = int.Parse(second.Split(' ')[2]);
        Check("e2e: the first undo can't run twice", Py("undo", "2").Contains("undone already"));
        Check("e2e: undo the second Start fresh", Py("undo", rev2.ToString()).Contains($"from before revision {rev2}"));
        home = SyncPc(home, homeKey);
        friend = SyncPc(friend, friendKey);
        Check("e2e after second undo: runs back (e1, e2, e3)", friend.Leaderboard.Levels[K("map")].Runs.Select(r => r.Id).OrderBy(x => x).SequenceEqual(new[] { "e1", "e2", "e3" }));
        Check("e2e after second undo: my races add up (22 + 1), counted under their own keys", RacesOf(friend, "Me") == 23 && RacesOf(home, "Me") == 23);

        // 3) The friend deletes me; undo brings me back with my times.
        string myId = friend.Profiles.Single(p => p.SteamId == 7).Id;
        friend.Profiles.RemoveAll(p => p.Id == myId);
        friend.DeletedProfiles[myId] = DateTime.UtcNow;
        foreach (var level in friend.Leaderboard.Levels.Values) { level.Runs.RemoveAll(r => r.ProfileId == myId); level.RebuildBest(); }
        friend = SyncPc(friend, friendKey);
        home = SyncPc(home, homeKey);
        Check("e2e: the delete reached my PC", !home.Profiles.Any(p => p.SteamId == 7));
        var third = Py("kept").Split('\n').Last(x => x.StartsWith("before revision"));
        Check("e2e: the server kept the version before the delete", third.Contains("delete Me") && third.Contains("by friends-pc"));
        Py("undo", third.Split(' ')[2]);
        home = SyncPc(home, homeKey);
        friend = SyncPc(friend, friendKey);
        Check("e2e after undoing the delete: I'm back with my races and times", RacesOf(friend, "Me") == 23 &&
              friend.Leaderboard.Levels[K("map")].Runs.Count(r => r.ProfileId == myId) == 2 && RacesOf(home, "Me") == 23);
    }
    catch (Exception e) { Check("e2e: ran without errors (" + e.Message + ")", false); }
    finally
    {
        try { server.Kill(); } catch { }
        try { System.IO.Directory.Delete(dataDir, true); } catch { }
    }
}

// ---- Shared maps: the newer copy of a map wins; the same files never flip between PCs
{
    SharedMap Map(DateTime when, string by, params string[] hashes) => new SharedMap
    {
        Modified = when, By = by,
        Files = hashes.Select((h, i) => (h, i)).ToDictionary(x => x.i == 0 ? "m.zeeplevel" : $"f{x.i}.jpg", x => x.h),
    };
    var ma = new SyncDoc(); var mb = new SyncDoc();
    ma.Maps["Track Builder maps/knot"] = Map(t0, "A", "aa", "bb");
    ma.Maps["Mine/one"] = Map(t0, "A", "11");
    mb.Maps["Track Builder maps/knot"] = Map(t0.AddHours(1), "B", "aa", "cc");   // edited later on B
    mb.Maps["Theirs/two"] = Map(t0, "B", "22");
    var mm = Merge(ma, mb);
    Check("maps: union of both PCs' maps", mm.Maps.Keys.OrderBy(k => k).SequenceEqual(new[] { "Mine/one", "Theirs/two", "Track Builder maps/knot" }));
    Check("maps: the newer copy wins", mm.Maps["Track Builder maps/knot"].Files["f1.jpg"] == "cc" && mm.Maps["Track Builder maps/knot"].By == "B");
    Check("maps: merge is the same both ways", JsonConvert.SerializeObject(Merge(mb, ma).Maps.OrderBy(k => k.Key)) == JsonConvert.SerializeObject(mm.Maps.OrderBy(k => k.Key)));
    var same1 = new SyncDoc(); same1.Maps["F/x"] = Map(t0, "B", "aa");
    var same2 = new SyncDoc(); same2.Maps["F/x"] = Map(t0, "A", "aa");
    Check("maps: the same files listed by two PCs settle on one entry", Merge(same1, same2).Maps["F/x"].By == "A" && Merge(same2, same1).Maps["F/x"].By == "A");
    var old = SyncDoc.FromJson("{\"Profiles\":[],\"Leaderboard\":{\"Levels\":{}}}");
    Check("maps: a document from before shared maps reads with none", old.Maps != null && old.Maps.Count == 0 && Merge(old, ma).Maps.Count == 2);

    // The adventure levels' pictures: one set, like one map.
    var pa = new SyncDoc { Pictures = Map(t0, "A", "p1", "p2") };
    var pc = new SyncDoc { Pictures = Map(t0.AddDays(1), "B", "p1", "p3") };   // drawn again later on B
    var pd = new SyncDoc { Pictures = Map(t0, "B", "p1") };                    // the same time, a file short
    Check("pictures: one PC's set reaches the others", Merge(pa, new SyncDoc()).Pictures?.Files.Count == 2 && Merge(new SyncDoc(), pa).Pictures?.By == "A");
    Check("pictures: the newer set wins, both ways", Merge(pa, pc).Pictures.By == "B" && Merge(pc, pa).Pictures.By == "B");
    Check("pictures: of two sets of the same time the fuller one stays", Merge(pa, pd).Pictures.Files.Count == 2 && Merge(pd, pa).Pictures.Files.Count == 2);
    Check("pictures: a document without any reads as none", old.Pictures == null && Merge(old, old).Pictures == null);

    var validKey = typeof(SyncDoc).Assembly.GetType("CouchParty.SharedMaps").GetMethod("ValidKey", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
    bool Valid(string key) { var args = new object[] { key, null, null }; return (bool)validKey.Invoke(null, args); }
    Check("maps: plain folder/map names are accepted", Valid("Track Builder maps/twist and shout") && Valid("Oma tekemät/sikkura"));
    Check("maps: names that could write outside the Levels folder are refused",
          !Valid("../x") && !Valid("a/..") && !Valid("a/b/c") && !Valid("a\\b/c") && !Valid("C:/x") && !Valid("/x") && !Valid("a/") && !Valid(" a/b"));
    Check("maps: names Windows reads as another name are refused", !Valid("a./b") && !Valid("a/b.") && !Valid("NUL/b") && !Valid("a/com1.txt") && Valid("a/console"));

    var allowedFile = typeof(SyncDoc).Assembly.GetType("CouchParty.SharedMaps").GetMethod("AllowedFile", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
    bool Allowed(string name, bool picture = false) => (bool)allowedFile.Invoke(null, new object[] { name, picture });
    Check("maps: a map's own kinds of file are carried",
          Allowed("air mail.zeeplevel") && Allowed("indexdata.zeepindex") && Allowed("air mail_Thumbnail.jpg") && Allowed("built-by.txt") && Allowed("PICTURE.PNG"));
    Check("maps: programs, scripts and shortcuts are never carried",
          !Allowed("mod.dll") && !Allowed("run.exe") && !Allowed("go.bat") && !Allowed("go.ps1") && !Allowed("link.lnk") && !Allowed("level.zeeplevel.exe") && !Allowed("noextension"));
    Check("pictures: only .jpg files are carried", Allowed("Level_A-12.jpg", true) && !Allowed("Level_A-12.png", true) && !Allowed("plugin.dll", true) && !Allowed("notes.txt", true));
}

Console.WriteLine(failures == 0 ? "\nALL PASSED" : $"\n{failures} FAILED");
return failures;
