"""Run with Python 3 and its bundled SQLite. Uses only newly created temp directories."""
from contextlib import closing
from pathlib import Path
import os
import sqlite3
import subprocess
import sys
import tempfile
import unittest

SCHEMA = Path(__file__).with_name("OfflineResults.v1.sql")
LEGACY = ("stage", "http", "ec", "hsc", "au", "code", "srp_us", "error_offset", "proxy_id",
          "device_id", "debug_reason", "debug_timeout", "apple_raw_reason")
COLUMNS = ("line account password result stage http ec hsc au code simulated elapsed_ms srp_us "
           "timeout_count source_offset source_length device_used device_limit error_offset "
           "reason_code proxy_id device_id debug_reason debug_timeout apple_raw_reason").split()


def db(path, *, create=False):
    conn = sqlite3.connect(path, isolation_level=None)
    conn.execute("PRAGMA synchronous=FULL")
    conn.execute("PRAGMA foreign_keys=ON")
    if create:
        conn.executescript(SCHEMA.read_text(encoding="utf-8"))
    return conn


def insert(c, number, result=1, *, counts=(1, 0), **overrides):
    vals = dict(line=number, account="demo001", password="mock002", result=result, elapsed_ms=4000,
                timeout_count=0, source_offset=(number - 1) * 20, source_length=20, device_used=1,
                device_limit=3, reason_code=result)
    vals.update(overrides)
    c.execute(f"INSERT INTO results({','.join(vals)}) VALUES({','.join('?' for _ in vals)})",
              tuple(vals.values()))
    if counts is not None:
        c.execute("INSERT INTO result_view_counts VALUES (?,?,?)", (number, *counts))


def point(c, through):
    c.execute("UPDATE checkpoint SET through_line=? WHERE singleton=1", (through,))


def trusted(c):
    return c.execute("SELECT line,result,timeout_count FROM checkpointed_results ORDER BY line").fetchall()


def crash_in_tx(path):
    c = db(path)
    c.execute("BEGIN IMMEDIATE")
    insert(c, 2)
    point(c, 2)
    os._exit(77)  # Deliberately bypass connection cleanup while both changes are uncommitted.


class OfflineResults(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        task = Path(self.temp.name) / "synthetic-task-a"
        task.mkdir()
        self.path = task / "results.sqlite"
        with closing(db(self.path, create=True)):
            pass

    def test_schema_and_labels(self):
        with closing(db(self.path)) as c:
            self.assertEqual(c.execute("PRAGMA journal_mode").fetchone(), ("wal",))
            self.assertEqual(c.execute("PRAGMA synchronous").fetchone(), (2,))
            self.assertEqual(c.execute("PRAGMA user_version").fetchone(), (1,))
            fields = c.execute("PRAGMA table_info(results)").fetchall()
            self.assertEqual([f[1] for f in fields], COLUMNS)
            self.assertEqual([f[1] for f in fields if f[5]], ["line"])
            for name, expected in [("results_by_status", ["result", "line"]), ("results_by_account", ["account", "line"])]:
                self.assertEqual([r[2] for r in c.execute(f"PRAGMA index_info({name})")], expected)
            self.assertEqual([f[1] for f in c.execute("PRAGMA table_info(deferred_retries)")], ["line"])
            insert(c, 1, account="demo12345678", password="mock0")
            for bad in [dict(account="unknown"), dict(password="abc"), dict(password="mock"),
                        dict(account="demo123456789"), dict(account="demo１"), dict(password="mock1\x00tail"),
                        dict(simulated=0), dict(reason_code=96), dict(line=0), dict(device_used=4)]:
                with self.subTest(bad=bad), self.assertRaises(sqlite3.IntegrityError):
                    insert(c, 2, **bad)
            for column in LEGACY:
                with self.subTest(column=column), self.assertRaises(sqlite3.IntegrityError):
                    insert(c, 2, **{column: "unavailable"})
            self.assertEqual(c.execute("SELECT count(*) FROM results").fetchone(), (1,))

    def test_crash_unconfirmed_tail_and_replay(self):
        with closing(db(self.path)) as c:
            c.execute("BEGIN IMMEDIATE")
            insert(c, 1)
            point(c, 1)
            c.commit()
        proc = subprocess.run([sys.executable, str(Path(__file__).resolve()), "--crash", str(self.path)],
                              timeout=15, check=False)
        self.assertEqual(proc.returncode, 77)
        with closing(db(self.path)) as c:
            self.assertEqual(c.execute("SELECT through_line FROM checkpoint").fetchone(), (1,))
            self.assertEqual(c.execute("SELECT count(*) FROM results").fetchone(), (1,))
            insert(c, 3, result=8)  # Intentionally simulate a written-but-unconfirmed tail with a gap.
            with self.assertRaises(sqlite3.IntegrityError):
                point(c, 3)
        with closing(db(self.path)) as c:
            self.assertEqual(trusted(c), [(1, 1, 0)])
            self.assertEqual(c.execute("SELECT count(*) FROM results").fetchone(), (2,))
            c.execute("BEGIN IMMEDIATE")
            c.execute("DELETE FROM results WHERE line > (SELECT through_line FROM checkpoint)")
            insert(c, 2, result=0, device_used=0, counts=(0, 0))  # user stopped with no outcome
            insert(c, 3, result=7, timeout_count=2, counts=(3, 0))  # concluded timeout, separate from stopped
            point(c, 3)
            c.commit()
            self.assertEqual(trusted(c), [(1, 1, 0), (2, 0, 0), (3, 7, 2)])
            for stmt in ["UPDATE checkpoint SET through_line=1", "UPDATE results SET device_used=1 WHERE line=2",
                         "DELETE FROM results WHERE line=1"]:
                with self.assertRaises(sqlite3.IntegrityError):
                    c.execute(stmt)
            self.assertEqual(c.execute("PRAGMA integrity_check").fetchone(), ("ok",))

    def test_complete_metrics_and_immutable_prefix(self):
        with closing(db(self.path)) as c:
            c.execute("PRAGMA recursive_triggers=OFF")
            self.assertEqual(c.execute("PRAGMA foreign_keys").fetchone(), (1,))
            self.assertEqual(c.execute("PRAGMA recursive_triggers").fetchone(), (0,))
            c.execute("BEGIN IMMEDIATE")
            insert(c, 1, counts=None)
            with self.assertRaises(sqlite3.IntegrityError):
                point(c, 1)  # A result without its display counts cannot advance the recovery cursor.
            c.execute("INSERT INTO result_view_counts VALUES(1,4,0)")
            point(c, 1)
            c.commit()
            for stmt in ["INSERT OR REPLACE INTO checkpoint VALUES (1,0)",
                         "INSERT OR REPLACE INTO results SELECT * FROM results WHERE line=1",
                         "INSERT OR REPLACE INTO result_view_counts VALUES (1,99,88)",
                         "UPDATE result_view_counts SET attempt_count=5 WHERE line=1",
                         "DELETE FROM result_view_counts WHERE line=1",
                         "INSERT INTO result_view_counts VALUES(2,1,0)"]:
                with self.subTest(stmt=stmt), self.assertRaises(sqlite3.IntegrityError):
                    c.execute(stmt)
            self.assertEqual(c.execute("SELECT through_line FROM checkpoint").fetchone(), (1,))
            self.assertEqual(c.execute("SELECT attempt_count,entry_switch_count,timeout_count "
                                       "FROM checkpointed_results").fetchall(), [(4, 0, 0)])

    def test_independent_task(self):
        other = Path(self.temp.name) / "synthetic-task-b" / "results.sqlite"
        other.parent.mkdir()
        with closing(db(self.path)) as one, closing(db(other, create=True)) as two:
            one.execute("BEGIN IMMEDIATE")
            insert(one, 1)
            point(one, 1)
            one.commit()
            self.assertEqual(trusted(one), [(1, 1, 0)])
            self.assertEqual(trusted(two), [])


if __name__ == "__main__":
    if len(sys.argv) == 3 and sys.argv[1] == "--crash":
        crash_in_tx(sys.argv[2])
    unittest.main()
