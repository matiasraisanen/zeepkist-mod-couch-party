# Undoing a wipe, a delete or a reset

Any PC that syncs can press **Start fresh**, **Delete** a player or **Reset** one, and the change
reaches every synced PC. There's no undo in the game. The server can undo it, and only someone with
a shell on the server can run that.

## What the server keeps

- **Every upload, for 30 days**, and the newest 100 even when they're older (`HISTORY_DAYS`, `HISTORY`).
- **The version from just before every Start fresh, Delete or Reset, kept forever**, in `data/history/kept/`.
  The file name says what happened and which PC's key did it, like
  `rev-000412-before-start-fresh-by-friends-pc.json`. `data/history/kept/log.jsonl` has a line for each one.
- The container's log also says it when it happens:
  `KEPT revision 412 for good: Start fresh (profiles too) by friends-pc (undo: python /app/server.py undo 412)`.

This only covers changes uploaded after the server got this version of `server.py`.

A PC can't excuse its own wipe. The server judges an upload against the list of undone actions it
already has, and refuses an upload that adds to that list or drops anything from it (`403`). If the server can't check
an upload at all, it keeps the version before it anyway, logged as "couldn't check it". That one
isn't undone with `undo`: put it back by hand (see the end of this page).

## Undoing one

Run these on the server, in the folder with `docker-compose.yml`, while the container is running.

1. **See what can be undone:**

   ```bash
   docker compose exec couchparty python /app/server.py kept
   ```

   ```
   before revision 412  2026-11-28T19:02:11+00:00  by friends-pc: Start fresh (profiles too)
       rev-000412-before-start-fresh-by-friends-pc.json
   before revision 430  2026-11-28T19:40:57+00:00  by friends-pc: delete Matias
       rev-000430-before-delete-by-friends-pc.json
   ```

2. **Undo the newest one first.** Name it by its "before revision" number:

   ```bash
   docker compose exec couchparty python /app/server.py undo 430
   ```

   Then the next one, if there's more to undo:

   ```bash
   docker compose exec couchparty python /app/server.py undo 412
   ```

   `undo` won't undo an older one while a newer one is still in force, because a newer Start fresh would
   wipe the restore again. If you want the older one undone and the newer one kept, add `--anyway`. Newer
   deletes and resets then stay.

3. **Let the PCs sync.** Each PC gets the restored data the next time it syncs: when the game starts, or
   with **F8 → Sync → Sync now**. Every PC needs **Couch Party 1.2.0 or newer**. An older one only
   downloads and asks to be updated, so it can't wipe the data again.

4. **Check** in **F8 → Leaderboard** and **Stats** that everyone and their times are back.

## What comes back

- Every player, stat and time from before the wipe, delete or reset.
- What was played since then is kept too: the server has it, or each PC's own copy brings it back when
  that PC syncs.
- Stats counted again since the wipe are added to the old ones. They don't replace them.
- A Steam player added again after a profile wipe is joined with their old profile. A typed-in name
  added again stays as a second profile with the same name, holding the times since. Delete that one
  if you don't want it, which also deletes those newer times.

Not covered:
- Player 1–4 picks and outfits are kept per PC. On PCs that got a profile wipe they're gone, so pick
  them again.
- A single time removed with **x**, and a map cleared on the Leaderboard tab, aren't kept or undone.

## How it works

`undo` puts the kept version back as the newest one, with the undone action's timestamp added to its
`Undone` list. When the mod merges, it ignores any Start fresh, delete or reset with one of those
timestamps (`Sync.Merge`), so a PC still holding the wiped data can't wipe the restore again. Where a
PC has counted stats or races since, its count from before is kept under a key of its own (for
example `home/before-20261128T190211`), so the two add up. The undo is a new version too, and the
version before it stays in `history/`.

The end-to-end test in `tests/CouchParty.Tests` runs all of this against the real server: a Start
fresh, a second one, a delete, each undone, and the PCs syncing afterwards.

## Rolling back to any version

Every version from the last 30 days is in `data/history/rev-*.json`. Putting one back by hand (copy it
over `couchparty.json`, raise `revision.txt` by one) works for mistakes that aren't a Start fresh,
Delete or Reset. For those, use `undo`: a hand copy gets wiped again by the first PC that syncs.
