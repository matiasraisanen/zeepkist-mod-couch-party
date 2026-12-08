"""Tests for the server's history and undo bookkeeping: python3 server/test_server.py
(The undo together with the mod's merge is tested end to end in tests/CouchParty.Tests.)"""

import json
import os
import subprocess
import threading
import urllib.error
import urllib.request
import sys
import tempfile
import time
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
os.environ["DATA_DIR"] = tempfile.mkdtemp(prefix="couchparty-server-test-")
os.environ["HISTORY"] = "3"
os.environ["HISTORY_DAYS"] = "30"
sys.path.insert(0, HERE)
import server  # noqa: E402


def doc(**extra):
    d = {"Profiles": [], "Leaderboard": {"Levels": {}}, "SeasonStart": "0001-01-01T00:00:00"}
    d.update(extra)
    return d


class History(unittest.TestCase):
    def test_old_versions_go_only_when_past_both_count_and_age(self):
        for rev in range(1, 7):
            server.save_version(b"{}", rev)
        names = sorted(os.listdir(server.HISTORY_DIR))
        self.assertIn("rev-000001.json", names)          # young: kept although past the newest 3
        old = time.time() - 40 * 86400
        for rev in (1, 2):
            os.utime(os.path.join(server.HISTORY_DIR, f"rev-{rev:06d}.json"), (old, old))
        server.save_version(b"{}", 7)
        names = sorted(n for n in os.listdir(server.HISTORY_DIR) if n.startswith("rev-"))
        self.assertEqual(names[0], "rev-000003.json")    # the two old ones went


class Destructive(unittest.TestCase):
    me = {"Id": "me", "Name": "Me"}
    fr = {"Id": "fr", "Name": "Friend"}

    def test_start_fresh_found_once_not_as_resets(self):
        t = "2026-11-28T18:00:00.1234567Z"
        new = doc(SeasonStart=t, ProfilesWipedAt=t, Profiles=[dict(self.me, StatsResetAt=t)])
        acts = server.destructive_changes(doc(Profiles=[self.me]), new)
        self.assertEqual([a["kind"] for a in acts], ["start-fresh"])
        self.assertTrue(acts[0]["profiles"])
        self.assertEqual(acts[0]["stamp"], t)

    def test_delete_and_reset_named(self):
        t = "2026-11-28T19:00:00Z"
        new = doc(Profiles=[dict(self.fr, TimesResetAt=t, StatsResetAt=t)], DeletedProfiles={"me": t})
        acts = server.destructive_changes(doc(Profiles=[self.me, self.fr]), new)
        self.assertEqual(sorted((a["kind"], a["name"]) for a in acts), [("delete", "Me"), ("reset", "Friend")])

    def test_undone_and_ordinary_uploads_are_not_destructive(self):
        t = "2026-11-28T18:00:00.1234567Z"
        self.assertEqual(server.destructive_changes(doc(Profiles=[self.me]), doc(Profiles=[self.me, self.fr])), [])
        # The mod may write an undone time a little differently: compared as times.
        undone = ["2026-11-28T18:00:00.1234567+00:00"]   # on the server already (written by undo)
        self.assertEqual(server.destructive_changes(doc(Undone=undone), doc(SeasonStart=t, Undone=undone)), [])


class Undo(unittest.TestCase):
    def test_older_undo_refused_while_a_newer_wipe_stands(self):
        os.makedirs(server.KEPT_DIR, exist_ok=True)
        with open(server.KEPT_LOG, "w", encoding="utf-8") as f:
            for before, stamp in ((10, "2026-11-01T00:00:00Z"), (20, "2026-11-02T00:00:00Z")):
                f.write(json.dumps({"before": before, "after": before + 1, "by": "x", "at": stamp, "file": "none.json",
                                    "actions": [{"kind": "start-fresh", "stamp": stamp}]}) + "\n")
        out = subprocess.run([sys.executable, os.path.join(HERE, "server.py"), "undo", "10"],
                             capture_output=True, text=True, env=os.environ)
        self.assertNotEqual(out.returncode, 0)
        self.assertIn("Undo the newest first", out.stdout)

    def test_restore_counts_apart_where_a_pc_counted_again(self):
        t = "2026-11-02T00:00:00Z"
        kept = doc(Profiles=[{"Id": "me", "StatsByMachine": {"home": {"Races": 20, "Updated": "2026-11-01T00:00:00Z"},
                                                             "gone": {"Races": 1, "Updated": "2026-11-01T00:00:00Z"}}}],
                   WrittenBy="1.1.1")
        current = doc(Profiles=[{"Id": "me", "StatsByMachine": {"home": {"Races": 2, "Updated": "2026-11-03T00:00:00Z"}}}],
                      DeletedProfiles={"other": "2026-11-04T00:00:00Z"})
        out = server.restore_document(kept, current, [{"kind": "start-fresh", "stamp": t}])
        self.assertEqual(sorted(out["Profiles"][0]["StatsByMachine"]), ["gone", "home/before-20261102T000000"])
        self.assertEqual(out["Undone"], [t])
        self.assertEqual(out["DeletedProfiles"], {"other": "2026-11-04T00:00:00Z"})
        self.assertEqual(out["WrittenBy"], server.UNDO_MIN_VERSION)


class Uploads(unittest.TestCase):
    def test_an_upload_cant_add_to_undone_or_hide_its_wipe(self):
        server.save_keys({"pc": "k"})
        httpd = server.ThreadingHTTPServer(("127.0.0.1", 0), server.Handler)
        threading.Thread(target=httpd.serve_forever, daemon=True).start()
        url = f"http://127.0.0.1:{httpd.server_address[1]}/api/data"

        def put(d):
            rev = server.read_revision()
            req = urllib.request.Request(url, data=json.dumps(d).encode(), method="PUT",
                                         headers={"Authorization": "Bearer k", "If-Match": f'"{rev}"'})
            try:
                with urllib.request.urlopen(req) as res:
                    return res.status
            except urllib.error.HTTPError as e:
                e.close()
                return e.code
        try:
            t = "2026-11-28T20:00:00Z"
            self.assertEqual(put(doc(Profiles=[{"Id": "me", "Name": "Me\nKEPT fake line"}])), 200)
            self.assertEqual(put(doc(SeasonStart=t, Undone=[t])), 403)      # excusing its own wipe
            before = server.read_revision()
            self.assertEqual(put(doc(SeasonStart=t)), 200)                  # the same wipe, plainly
            entry = server.read_kept_log()[-1]
            self.assertEqual((entry["before"], entry["actions"][0]["kind"]), (before, "start-fresh"))
            self.assertNotIn("\n", server.describe({"kind": "delete", "name": "Me\nKEPT fake line"}))
            # Once an undo is on the server, an upload can't drop it again.
            server.save_version(json.dumps(doc(Undone=[t])).encode(), server.read_revision() + 1)
            self.assertEqual(put(doc(SeasonStart=t)), 403)
            self.assertEqual(put(doc(SeasonStart=t, Undone=[t])), 200)
        finally:
            httpd.shutdown()


class Files(unittest.TestCase):
    def test_files_are_stored_by_their_hash(self):
        import hashlib
        server.save_keys({"pc": "k"})
        httpd = server.ThreadingHTTPServer(("127.0.0.1", 0), server.Handler)
        threading.Thread(target=httpd.serve_forever, daemon=True).start()
        base = f"http://127.0.0.1:{httpd.server_address[1]}/couchparty/api/files/"

        def call(method, name, data=None, key="k"):
            req = urllib.request.Request(base + name, data=data, method=method, headers={"Authorization": "Bearer " + key})
            try:
                with urllib.request.urlopen(req) as res:
                    return res.status, res.read()
            except urllib.error.HTTPError as e:
                e.close()
                return e.code, b""
        try:
            body = b"level data " * 1000
            h = hashlib.sha256(body).hexdigest()
            self.assertEqual(call("GET", h)[0], 404)
            self.assertEqual(call("PUT", h, b"something else")[0], 400)   # name must be the content's hash
            self.assertEqual(call("PUT", h, body, key="wrong")[0], 401)
            self.assertEqual(call("PUT", h, body)[0], 200)
            self.assertEqual(call("PUT", h, body)[0], 200)                # again: fine, stored once
            self.assertEqual(call("GET", h), (200, body))
            self.assertEqual(call("GET", h, key="wrong")[0], 401)
            self.assertEqual(call("GET", "../keys.json")[0], 404)
            self.assertEqual(call("GET", h[:-1] + "X")[0], 404)
        finally:
            httpd.shutdown()


if __name__ == "__main__":
    unittest.main()
