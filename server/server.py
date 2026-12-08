#!/usr/bin/env python3
"""Couch Party sync server.

A tiny storage server for the Couch Party Zeepkist mod. It keeps one JSON document (profiles,
stats, leaderboards, the list of shared maps) and lets PCs with a valid key download and upload it.
The shared maps' files are stored apart from it, each under the SHA-256 of its content
(GET / PUT /api/files/<sha256>), so the document stays small and a file is stored once. All merging happens
in the mod; the server only stores the newest version and refuses uploads based on an old one
(optimistic locking with ETag / If-Match), so two PCs syncing at once can't overwrite each other.

Standard library only. Commands:
    python server.py serve                 run the server
    python server.py addkey <name>         create a key for a PC (prints it once)
    python server.py removekey <name>      revoke a PC's key
    python server.py listkeys              list key names
    python server.py kept                  list the wipes, deletes and resets that can be undone
    python server.py undo <revision>       undo the one kept before <revision> (see RESTORE.md)

Settings (environment variables):
    DATA_DIR      where data, keys and history are kept      (default: ./data)
    PORT          port to listen on                            (default: 8787)
    HOST          address to listen on                         (default: 0.0.0.0)
    HISTORY       old versions always kept, newest first       (default: 100)
    HISTORY_DAYS  ... and every version younger than this      (default: 30)
    MAX_BODY      biggest accepted upload in bytes             (default: 20 MB)

Files: files/<sha256>, never changed (the name is the content's hash) and not deleted.

History: every upload is kept in history/ as rev-NNNNNN.json. A version goes only when it is
both older than the newest HISTORY and older than HISTORY_DAYS days. An upload that wipes
(Start fresh), deletes a player or resets one also keeps the version before it for good, in
history/kept/, with a line in history/kept/log.jsonl saying what happened and which PC did it.
"""

import fcntl
import hashlib
import hmac
import json
import os
import re
import secrets
import shutil
import sys
import threading
import time
from contextlib import contextmanager
from datetime import datetime, timezone
from urllib.parse import quote
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

DATA_DIR = os.environ.get("DATA_DIR", os.path.join(os.path.dirname(os.path.abspath(__file__)), "data"))
PORT = int(os.environ.get("PORT", "8787"))
HOST = os.environ.get("HOST", "0.0.0.0")
HISTORY = int(os.environ.get("HISTORY", "100"))
HISTORY_DAYS = float(os.environ.get("HISTORY_DAYS", "30"))
MAX_BODY = int(os.environ.get("MAX_BODY", str(20 * 1024 * 1024)))

DATA_FILE = os.path.join(DATA_DIR, "couchparty.json")
REV_FILE = os.path.join(DATA_DIR, "revision.txt")
KEYS_FILE = os.path.join(DATA_DIR, "keys.json")
HISTORY_DIR = os.path.join(DATA_DIR, "history")
KEPT_DIR = os.path.join(HISTORY_DIR, "kept")
KEPT_LOG = os.path.join(KEPT_DIR, "log.jsonl")
LOCK_FILE = os.path.join(DATA_DIR, ".write.lock")
FILES_DIR = os.path.join(DATA_DIR, "files")
FILE_NAME = re.compile(r"^[0-9a-f]{64}$")

# The first Couch Party version whose merge respects "Undone" (an undo written by this server).
# A restored document says it was written by at least this, so older mods only download it.
UNDO_MIN_VERSION = "1.2.0"

write_lock = threading.Lock()


@contextmanager
def data_lock():
    """One writer at a time: threads of the server, and the undo command in another process."""
    with write_lock:
        os.makedirs(DATA_DIR, exist_ok=True)
        with open(LOCK_FILE, "a") as f:
            fcntl.flock(f, fcntl.LOCK_EX)
            try:
                yield
            finally:
                fcntl.flock(f, fcntl.LOCK_UN)


# ---------------------------------------------------------------- storage

def read_revision():
    try:
        with open(REV_FILE, encoding="utf-8") as f:
            return int(f.read().strip() or "0")
    except FileNotFoundError:
        return 0


def atomic_write(path, data: bytes):
    tmp = path + ".tmp"
    with open(tmp, "wb") as f:
        f.write(data)
        f.flush()
        os.fsync(f.fileno())
    os.replace(tmp, path)


def save_version(body: bytes, revision: int):
    os.makedirs(HISTORY_DIR, exist_ok=True)
    atomic_write(DATA_FILE, body)
    atomic_write(REV_FILE, str(revision).encode())
    atomic_write(os.path.join(HISTORY_DIR, f"rev-{revision:06d}.json"), body)
    prune_history()


def prune_history():
    """Drops a version only when it is past the newest HISTORY and older than HISTORY_DAYS."""
    if HISTORY <= 0:
        return
    names = sorted(n for n in os.listdir(HISTORY_DIR) if n.startswith("rev-") and n.endswith(".json"))
    cutoff = time.time() - HISTORY_DAYS * 86400
    for name in names[:-HISTORY]:
        path = os.path.join(HISTORY_DIR, name)
        try:
            if HISTORY_DAYS <= 0 or os.path.getmtime(path) < cutoff:
                os.remove(path)
        except OSError:
            pass


# ---------------------------------------------------------------- wipes, deletes, resets

EPOCH = datetime(1, 1, 1, tzinfo=timezone.utc)


def when(value):
    """A date as the mod writes it (ISO 8601, up to 7 decimals, Z / offset / none) -> aware datetime."""
    if not value or not isinstance(value, str):
        return EPOCH
    try:
        t = datetime.fromisoformat(value.replace("Z", "+00:00"))
    except ValueError:
        return EPOCH
    return t if t.tzinfo else t.replace(tzinfo=timezone.utc)


def in_list(stamp, stamps):
    """Whether a timestamp is one of these (as times, not text: the mod may write them a little differently)."""
    t = when(stamp)
    return t != EPOCH and any(abs((when(s) - t).total_seconds()) < 0.001 for s in stamps)


def destructive_changes(old, new):
    """What an upload wipes compared with the version before it: Start fresh, deleted and reset players.
    Each with the mod's own timestamp ("stamp") of it, which is what an undo names. Only the server's own
    list of undone actions (in the version before) counts: an upload can't excuse itself."""
    actions = []
    undone = old.get("Undone") or []
    fresh = None
    if when(new.get("SeasonStart")) > when(old.get("SeasonStart")) and not in_list(new.get("SeasonStart"), undone):
        fresh = new["SeasonStart"]
        wiped = when(new.get("ProfilesWipedAt")) > when(old.get("ProfilesWipedAt"))
        actions.append({"kind": "start-fresh", "profiles": wiped, "stamp": fresh})
    old_profiles = {p.get("Id"): p for p in old.get("Profiles") or [] if isinstance(p, dict)}
    old_deleted = old.get("DeletedProfiles") or {}
    for pid, stamp in (new.get("DeletedProfiles") or {}).items():
        if pid in old_profiles and pid not in old_deleted and not in_list(stamp, undone):
            actions.append({"kind": "delete", "profile": pid, "name": old_profiles[pid].get("Name"), "stamp": stamp})
    for p in new.get("Profiles") or []:
        before = old_profiles.get(p.get("Id")) if isinstance(p, dict) else None
        if before is None:
            continue
        for field in ("TimesResetAt", "StatsResetAt"):
            stamp = p.get(field)
            if when(stamp) > when(before.get(field)) and not in_list(stamp, [fresh] if fresh else []) and not in_list(stamp, undone):
                actions.append({"kind": "reset", "profile": p["Id"], "name": p.get("Name"), "stamp": stamp})
                break
    return actions


def keep_before(old_body: bytes, old_revision: int, revision: int, who: str, actions):
    """Keeps the version before a destructive upload for good, and logs what the upload did."""
    os.makedirs(KEPT_DIR, exist_ok=True)
    kinds = "-".join(dict.fromkeys(a["kind"] for a in actions))
    pc = re.sub(r"[^A-Za-z0-9_.-]", "_", who or "unknown")
    name = f"rev-{old_revision:06d}-before-{kinds}-by-{pc}.json"
    atomic_write(os.path.join(KEPT_DIR, name), old_body)
    entry = {"before": old_revision, "after": revision, "by": who, "at": datetime.now(timezone.utc).isoformat(timespec="seconds"),
             "file": name, "actions": actions}
    with open(KEPT_LOG, "a", encoding="utf-8") as f:
        f.write(json.dumps(entry, ensure_ascii=False) + "\n")
    return entry


def read_kept_log():
    try:
        with open(KEPT_LOG, encoding="utf-8") as f:
            return [e for e in (json.loads(line) for line in f if line.strip()) if "before" in e and "actions" in e]
    except FileNotFoundError:
        return []


def read_current():
    if read_revision() == 0 or not os.path.exists(DATA_FILE):
        return {}
    with open(DATA_FILE, encoding="utf-8-sig") as f:
        return json.load(f)


def is_undone(entry, current):
    undone = current.get("Undone") or []
    return all(in_list(a["stamp"], undone) for a in entry["actions"] if a.get("stamp"))


def version_tuple(v):
    return tuple(int(n) for n in re.findall(r"\d+", v or ""))


def restore_document(kept, current, actions):
    """The version kept before a wipe / delete / reset, made to stick: it names the undone actions in
    "Undone" (the mod's merge then ignores their timestamps on every PC), keeps deletes made since, and
    where a PC has counted stats or races again since, moves its count from before under a key of its
    own so the two add up instead of the newer one replacing it."""
    doc = json.loads(json.dumps(kept))
    stamps = [a["stamp"] for a in actions]
    undone = list(dict.fromkeys((kept.get("Undone") or []) + (current.get("Undone") or []) + stamps))
    doc["Undone"] = undone
    deleted = dict(kept.get("DeletedProfiles") or {})
    for pid, stamp in (current.get("DeletedProfiles") or {}).items():
        if not in_list(stamp, undone) and when(stamp) > when(deleted.get(pid)):
            deleted[pid] = stamp
    doc["DeletedProfiles"] = deleted

    since = min(when(st) for st in stamps)
    tag = "before-" + since.strftime("%Y%m%dT%H%M%S")
    current_profiles = {p.get("Id"): p for p in current.get("Profiles") or [] if isinstance(p, dict)}
    for p in doc.get("Profiles") or []:
        now = current_profiles.get(p.get("Id"))
        if not now or not p.get("StatsByMachine"):
            continue
        counted_again = {k for k, v in (now.get("StatsByMachine") or {}).items() if v and when(v.get("Updated")) > since}
        p["StatsByMachine"] = {(f"{k}/{tag}" if k in counted_again and when((v or {}).get("Updated")) <= since else k): v
                               for k, v in p["StatsByMachine"].items()}
    current_levels = (current.get("Leaderboard") or {}).get("Levels") or {}
    for key, level in ((doc.get("Leaderboard") or {}).get("Levels") or {}).items():
        now = current_levels.get(key)
        if not now or when(now.get("Season")) < since or not level.get("RacesByMachine"):
            continue
        again = set(now.get("RacesByMachine") or {})
        level["RacesByMachine"] = {(f"{m}/{tag}" if m in again else m): n for m, n in level["RacesByMachine"].items()}

    if version_tuple(doc.get("WrittenBy")) < version_tuple(UNDO_MIN_VERSION):
        doc["WrittenBy"] = UNDO_MIN_VERSION
    return doc


def list_kept():
    entries = read_kept_log()
    if not entries:
        print("Nothing kept: no wipe, delete or reset has been uploaded since this server started keeping them.")
        return
    current = read_current()
    for e in entries:
        state = "  (undone)" if is_undone(e, current) else ""
        print(f"before revision {e['before']}  {e['at']}  by {printable(e['by'])}: {', '.join(describe(a) for a in e['actions'])}{state}")
        print(f"    {e['file']}")


def undo(before: int, anyway: bool):
    entries = read_kept_log()
    matches = [e for e in entries if e["before"] == before]
    if not matches:
        sys.exit(f"Nothing kept before revision {before}. See: python server.py kept")
    entry = matches[-1]
    if not any(a.get("stamp") for a in entry["actions"]):
        sys.exit(f"Revision {before} was kept because its upload couldn't be checked; there is nothing to undo "
                 f"automatically. The file is in history/kept/ (see RESTORE.md, Rolling back to any version).")
    with data_lock():
        current = read_current()
        if is_undone(entry, current):
            sys.exit("That one is undone already.")
        later = [e for e in entries if e["before"] > before and not is_undone(e, current)]
        if later and not anyway:
            print("Newer wipes, deletes or resets are still in force; a newer Start fresh would wipe this restore")
            print("again. Undo the newest first, or add --anyway (newer deletes stay deleted, newer resets stay).")
            for e in later:
                print(f"    before revision {e['before']}: {', '.join(describe(a) for a in e['actions'])} by {e['by']}")
            sys.exit(1)
        with open(os.path.join(KEPT_DIR, entry["file"]), encoding="utf-8-sig") as f:
            kept = json.load(f)
        doc = restore_document(kept, current, entry["actions"])
        body = json.dumps(doc, ensure_ascii=False, separators=(",", ":")).encode()
        revision = read_revision() + 1
        save_version(body, revision)
        with open(KEPT_LOG, "a", encoding="utf-8") as f:
            f.write(json.dumps({"undo": before, "revision": revision,
                                "at": datetime.now(timezone.utc).isoformat(timespec="seconds")}) + "\n")
    print(f"Restored the data from before revision {before} as revision {revision}, undoing: "
          f"{', '.join(describe(a) for a in entry['actions'])}.")
    print("Each PC gets it at its next sync (Couch Party 1.2.0 or newer); what was played since the wipe")
    print("comes back from each PC's own copy as it syncs.")


def printable(text):
    """A player's name for the log and the terminal: no control characters (they could fake log lines)."""
    return re.sub(r"[\x00-\x1f\x7f-\x9f]", "?", str(text))[:60]


def describe(action):
    if action.get("kind") == "start-fresh":
        return "Start fresh" + (" (profiles too)" if action.get("profiles") else " (stats and leaderboards)")
    if action.get("kind") == "unchecked":
        return "an upload that couldn't be checked"
    return f"{printable(action.get('kind'))} {printable(action.get('name') or action.get('profile'))}"


# ---------------------------------------------------------------- keys

def load_keys():
    try:
        with open(KEYS_FILE, encoding="utf-8") as f:
            keys = json.load(f)
        return {str(k): str(v) for k, v in keys.items()} if isinstance(keys, dict) else {}
    except FileNotFoundError:
        return {}


def save_keys(keys):
    os.makedirs(DATA_DIR, exist_ok=True)
    atomic_write(KEYS_FILE, json.dumps(keys, indent=2).encode())
    try:
        os.chmod(KEYS_FILE, 0o600)
    except OSError:
        pass


def key_name(token: str):
    """Name of the PC the key belongs to, or None. Compares in constant time."""
    found = None
    for name, key in load_keys().items():
        if hmac.compare_digest(token.encode(), key.encode()):
            found = name
    return found


# ---------------------------------------------------------------- HTTP

class Handler(BaseHTTPRequestHandler):
    pc_name = None  # name of the key that made this request (see authorize)
    file_hash = None  # /api/files/<sha256>: the hash (see route)
    server_version = "CouchPartySync/1"
    # HTTP/1.1 so "Expect: 100-continue" uploads get their go-ahead (Unity and Apache use it);
    # with HTTP/1.0 the client waits for the go-ahead while the server waits for the data.
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt, *args):
        sys.stdout.write("%s %s\n" % (time.strftime("%Y-%m-%d %H:%M:%S"), fmt % args))
        sys.stdout.flush()

    def send(self, code, body=b"", content_type="application/json", headers=None):
        self.send_response(code)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        for k, v in (headers or {}).items():
            self.send_header(k, v)
        if self.pc_name:
            # Tells the mod what this PC's key is called, so profiles can say "added on <name>".
            self.send_header("X-CouchParty-PC", quote(self.pc_name, safe=""))
        self.end_headers()
        if body and self.command != "HEAD":
            self.wfile.write(body)

    def error(self, code, message):
        self.send(code, json.dumps({"error": message}).encode())

    def route(self):
        self.pc_name = None  # set by authorize(); one connection can carry several requests
        # Works with or without a reverse-proxy prefix (e.g. /couchparty/api/data).
        path = self.path.split("?", 1)[0].rstrip("/")
        for name in ("/api/data", "/api/health"):
            if path.endswith(name):
                return name
        head, _, last = path.rpartition("/")
        if head.endswith("/api/files") and FILE_NAME.match(last):
            self.file_hash = last
            return "/api/files"
        return None

    def authorize(self):
        header = self.headers.get("Authorization", "")
        token = header[7:].strip() if header.lower().startswith("bearer ") else ""
        name = key_name(token) if token else None
        if name is None:
            time.sleep(1)  # slow down key guessing
            self.error(401, "unknown key")
        self.pc_name = name
        return name

    def read_body(self):
        """Request body, sent with Content-Length or in chunks. None if missing or too large."""
        if "chunked" in (self.headers.get("Transfer-Encoding") or "").lower():
            data = bytearray()
            while True:
                size = int(self.rfile.readline().split(b";")[0].strip() or b"0", 16)
                if size == 0:
                    self.rfile.readline()  # blank line after the last chunk
                    break
                data += self.rfile.read(size)
                self.rfile.readline()  # CRLF after each chunk
                if len(data) > MAX_BODY:
                    return None
            return bytes(data) or None
        length = int(self.headers.get("Content-Length", "0") or "0")
        if length <= 0 or length > MAX_BODY:
            return None
        return self.rfile.read(length)

    def do_GET(self):
        route = self.route()
        if route == "/api/health":
            return self.send(200, b'{"ok":true}')
        if route == "/api/files":
            return self.get_file()
        if route != "/api/data":
            return self.error(404, "not found")
        if self.authorize() is None:
            return
        revision = read_revision()
        if revision == 0 or not os.path.exists(DATA_FILE):
            return self.send(404, b'{"error":"no data yet"}', headers={"ETag": '"0"'})
        with open(DATA_FILE, "rb") as f:
            body = f.read()
        self.send(200, body, headers={"ETag": f'"{revision}"'})

    def get_file(self):
        if self.authorize() is None:
            return
        path = os.path.join(FILES_DIR, self.file_hash)
        if not os.path.exists(path):
            return self.error(404, "no such file")
        with open(path, "rb") as f:
            body = f.read()
        self.send(200, body, content_type="application/octet-stream")

    def put_file(self):
        """Stores a shared map's file under the SHA-256 of its content (checked)."""
        who = self.authorize()
        if who is None:
            return
        body = self.read_body()
        if body is None:
            return self.error(413, "body missing or too large")
        if hashlib.sha256(body).hexdigest() != self.file_hash:
            return self.error(400, "content doesn't match its hash")
        path = os.path.join(FILES_DIR, self.file_hash)
        if not os.path.exists(path):
            os.makedirs(FILES_DIR, exist_ok=True)
            tmp = f"{path}.{threading.get_ident()}.tmp"  # two PCs may send the same file at once
            with open(tmp, "wb") as f:
                f.write(body)
            os.replace(tmp, path)
            self.log_message("FILE by %s: %s (%d bytes)", who, self.file_hash[:12], len(body))
        self.send(200, b'{"ok":true}')

    def do_PUT(self):
        route = self.route()
        if route == "/api/files":
            return self.put_file()
        if route != "/api/data":
            return self.error(404, "not found")
        who = self.authorize()
        if who is None:
            return
        body = self.read_body()
        if body is None:
            return self.error(413, "body missing or too large")
        length = len(body)
        try:
            doc = json.loads(body)
            if not isinstance(doc, dict) or "Profiles" not in doc or "Leaderboard" not in doc:
                raise ValueError("not a Couch Party document")
        except ValueError as e:
            return self.error(400, f"invalid data: {e}")

        undone = doc.get("Undone") or []
        if not isinstance(undone, list):
            return self.error(400, "invalid data: Undone")

        if_match = (self.headers.get("If-Match") or "").strip().strip('"')
        if not if_match:
            return self.error(428, "If-Match header required")

        kept = None
        with data_lock():
            current = read_revision()
            if if_match != str(current):
                # Someone uploaded since this PC downloaded: it has to merge again.
                return self.send(412, b'{"error":"data changed, sync again"}', headers={"ETag": f'"{current}"'})
            revision = current + 1
            old_body = None
            if current > 0 and os.path.exists(DATA_FILE):
                with open(DATA_FILE, "rb") as f:
                    old_body = f.read()
            actions = []
            if old_body is not None:
                try:
                    old_doc = json.loads(old_body)
                    # Only `server.py undo` changes Undone; a PC carries it on unchanged (the mod's merge keeps
                    # every entry). An upload that adds to it or drops from it is refused.
                    have = old_doc.get("Undone") or []
                    if any(not in_list(u, have) for u in undone) or any(not in_list(u, undone) for u in have):
                        return self.error(403, "Undone can only be changed on the server")
                    actions = destructive_changes(old_doc, doc)
                except Exception as e:
                    # Couldn't tell: keep the version before for good, to be safe.
                    self.log_message("Could not check revision %d for wipes (%s): keeping the one before", revision, printable(e))
                    actions = [{"kind": "unchecked", "stamp": None}]
            elif undone:
                return self.error(403, "Undone can only be changed on the server")
            save_version(body, revision)
            if actions:
                kept = keep_before(old_body, current, revision, who, actions)
        self.log_message("PUT by %s: revision %d (%d bytes)", who, revision, length)
        if kept and kept["actions"][0]["kind"] == "unchecked":
            self.log_message("KEPT revision %d for good (couldn't check it)", kept["before"])
        elif kept:
            self.log_message("KEPT revision %d for good: %s by %s (undo: python /app/server.py undo %d)",
                             kept["before"], ", ".join(describe(a) for a in kept["actions"]), who, kept["before"])
        self.send(200, json.dumps({"revision": revision}).encode(), headers={"ETag": f'"{revision}"'})


# ---------------------------------------------------------------- commands

def main(argv):
    command = argv[1] if len(argv) > 1 else "serve"
    if command == "serve":
        os.makedirs(DATA_DIR, exist_ok=True)
        if not load_keys():
            print("No keys yet. Create one with: python server.py addkey <pc-name>")
        httpd = ThreadingHTTPServer((HOST, PORT), Handler)
        print(f"Couch Party sync server on {HOST}:{PORT}, data in {DATA_DIR}")
        httpd.serve_forever()
    elif command == "addkey" and len(argv) == 3:
        keys = load_keys()
        if argv[2] in keys:
            sys.exit(f"A key named '{argv[2]}' already exists (remove it first).")
        keys[argv[2]] = secrets.token_urlsafe(32)
        save_keys(keys)
        print(f"Key for '{argv[2]}' (enter it in the game: F8 > Sync):\n{keys[argv[2]]}")
    elif command == "removekey" and len(argv) == 3:
        keys = load_keys()
        if keys.pop(argv[2], None) is None:
            sys.exit(f"No key named '{argv[2]}'.")
        save_keys(keys)
        print(f"Removed key '{argv[2]}'.")
    elif command == "listkeys":
        for name in load_keys():
            print(name)
    elif command == "kept" and len(argv) == 2:
        list_kept()
    elif command == "undo" and len(argv) in (3, 4) and argv[2].isdigit() and argv[3:] in ([], ["--anyway"]):
        undo(int(argv[2]), anyway=len(argv) == 4)
    else:
        print(__doc__)
        sys.exit(1)


if __name__ == "__main__":
    main(sys.argv)
