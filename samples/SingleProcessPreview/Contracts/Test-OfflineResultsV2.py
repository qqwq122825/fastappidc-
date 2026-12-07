"""SQLite v2 storage contract checks for local synthetic import and result classifications."""
from contextlib import closing
from pathlib import Path
import sqlite3
import tempfile
import unittest


HERE = Path(__file__).resolve().parent
DDL = (HERE / "OfflineResults.v2.sql").read_text(encoding="utf-8")


def put(c, line, result, *, save_counts=True, **overrides):
    parsed = 9 <= result <= 13
    no_pair = result in (10, 11, 12)
    fields = dict(line=line, result=result, account=None if no_pair else "demo1",
                  password=None if no_pair else "mock2", reason_code=None if parsed else result,
                  elapsed_ms=0, timeout_count=0, source_offset=line - 1,
                  source_length=0 if result == 10 else 1, device_used=0 if parsed else 1,
                  device_limit=0 if parsed else 3)
    fields.update(overrides)
    c.execute(f"INSERT INTO results({','.join(fields)}) VALUES({','.join('?' for _ in fields)})",
              tuple(fields.values()))
    if save_counts:
        c.execute("INSERT INTO result_view_counts VALUES(?,?,0)", (line, int(not parsed)))


def advance(c, line):
    c.execute("UPDATE checkpoint SET through_line=? WHERE singleton=1", (line,))


class ImportCategories(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.path = Path(directory.name) / "results.sqlite"
        self.c = sqlite3.connect(self.path, isolation_level=None)
        self.addCleanup(self.c.close)
        self.c.executescript(DDL)

    def test_compatible_structure(self):
        with closing(sqlite3.connect(":memory:")) as old:
            old.executescript((HERE / "OfflineResults.v1.sql").read_text(encoding="utf-8"))
            self.assertEqual(old.execute("PRAGMA user_version").fetchone(), (1,))
            for kind in ["trigger", "index", "view"]:
                query = "SELECT name,sql FROM sqlite_master WHERE type=? ORDER BY name"
                self.assertEqual(old.execute(query, (kind,)).fetchall(), self.c.execute(query, (kind,)).fetchall())
            names = "SELECT name FROM pragma_table_info('results') ORDER BY cid"
            self.assertEqual(old.execute(names).fetchall(), self.c.execute(names).fetchall())
        self.assertEqual(self.c.execute("PRAGMA user_version").fetchone(), (2,))
        self.assertEqual(self.c.execute("PRAGMA journal_mode").fetchone(), ("wal",))
        self.assertEqual(self.c.execute("PRAGMA synchronous").fetchone(), (2,))

    def test_categories_and_placeholder_reasons(self):
        c = self.c
        c.execute("BEGIN IMMEDIATE")
        for i in range(1, 14):
            put(c, i, i)
        for line, reason in enumerate((0, 20, 21), 14):
            put(c, line, 0, reason_code=reason)
        put(c, 17, 9, account="demo0001", password="mock0002")
        put(c, 18, 8, reason_code=9)
        put(c, 19, 8, reason_code=10)
        advance(c, 19)
        c.commit()
        self.assertEqual(c.execute("SELECT result FROM checkpointed_results WHERE line<=13 ORDER BY line").fetchall(),
                         [(i,) for i in range(1, 14)])
        self.assertEqual(c.execute("SELECT DISTINCT reason_code,device_used,attempt_count FROM checkpointed_results "
                                   "WHERE result BETWEEN 9 AND 13").fetchall(), [(None, 0, 0)])
        self.assertEqual(c.execute("SELECT reason_code FROM checkpointed_results WHERE result=0 ORDER BY line").fetchall(),
                         [(0,), (20,), (21,)])

    def test_credential_nullability_matrix(self):
        combinations = [(None, None), ("demo001", None), (None, "mock002"), ("demo001", "mock002")]
        for category in range(14):
            expected = (None, None) if category in (10, 11, 12) else ("demo001", "mock002")
            for i, pair in enumerate(combinations):
                # Distinct lines ensure a prior successful insert cannot cause a spurious PK failure.
                line = 4 * category + i + 1
                with self.subTest(result=category, pair=pair):
                    if pair == expected:
                        put(self.c, line, category, account=pair[0], password=pair[1])
                        self.assertEqual(self.c.execute("SELECT account,password FROM results WHERE line=?",
                                                        (line,)).fetchone(), expected)
                    else:
                        with self.assertRaises(sqlite3.IntegrityError):
                            put(self.c, line, category, account=pair[0], password=pair[1])
        self.assertEqual(self.c.execute("SELECT count(*) FROM results").fetchone(), (14,))

    def test_reject_invalid_content_and_combinations(self):
        c = self.c
        fields = ["stage", "http", "ec", "hsc", "au", "code", "srp_us", "error_offset", "proxy_id",
                  "device_id", "debug_reason", "debug_timeout", "apple_raw_reason"]
        for category in range(14):
            bad = [dict(simulated=0), dict(account="synthetic-other", password="mock123"),
                   dict(account="demo123", password="different"), dict(account=None, password="mock123"),
                   dict(account=b"\xff", password=b"\x00"), dict(source_length=-1),
                   *({k: 1} for k in fields)]
            if category != 10:
                bad.append(dict(source_length=0))
            if category < 9:
                bad.extend([dict(account=None, password=None), dict(reason_code=None)])
            else:
                bad.extend([dict(reason_code=0), dict(reason_code=category), dict(device_used=1, device_limit=2),
                            dict(timeout_count=1)])
            if category == 0:
                bad.append(dict(reason_code=1))
            for kwargs in bad:
                with self.subTest(category=category, kwargs=kwargs), self.assertRaises(sqlite3.IntegrityError):
                    put(c, 1, category, **kwargs)
        for bad in (-1, 14, 100):
            with self.assertRaises(sqlite3.IntegrityError):
                put(c, 1, bad)

    def test_malformed_lines_close_prefix_and_rollback(self):
        c = self.c
        put(c, 1, 9)
        put(c, 3, 11)
        with self.assertRaises(sqlite3.IntegrityError):
            advance(c, 3)
        put(c, 2, 10, save_counts=False)
        with self.assertRaises(sqlite3.IntegrityError):
            advance(c, 3)
        c.execute("INSERT INTO result_view_counts VALUES(2,0,0)")
        advance(c, 3)
        with self.assertRaisesRegex(sqlite3.IntegrityError, "confirmed row is immutable"):
            c.execute("UPDATE results SET result=13 WHERE line=1")
        c.execute("BEGIN IMMEDIATE")
        put(c, 4, 12)
        advance(c, 4)
        c.rollback()
        with closing(sqlite3.connect(self.path)) as reader:
            self.assertEqual(reader.execute("SELECT through_line FROM checkpoint").fetchone(), (3,))
            self.assertEqual(reader.execute("SELECT line,result,source_length FROM checkpointed_results "
                                            "ORDER BY line").fetchall(), [(1, 9, 1), (2, 10, 0), (3, 11, 1)])


if __name__ == "__main__":
    unittest.main()
