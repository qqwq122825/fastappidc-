"""Exercise the SQL embedded in the desktop adapter against real read-only SQLite connections."""
from pathlib import Path
import sqlite3
import tempfile
import unittest

HERE = Path(__file__).resolve().parent
DDL = (HERE.parent / 'SingleProcessPreview' / 'Contracts' / 'OfflineResults.v2.sql').read_text(encoding='utf-8')
TEMPLATE = (HERE / 'DesktopRows.sql').read_text(encoding='utf-8')


def query(account=None, category=None):
    body = '\n'.join(line for line in TEMPLATE.splitlines()
                     if not ((account is None and line.startswith('/*account*/')) or
                             ((category is None or account is not None) and line.startswith('/*category*/')) or
                             ((category is None or account is None) and line.startswith('/*both*/'))))
    return body, {k: v for k, v in [('account', account), ('category', category)] if v is not None}


def insert(c, i, account, category):
    missing = category in (10, 11, 12)
    c.execute('''INSERT INTO results(line, account, password, result, elapsed_ms,
        timeout_count, source_offset, source_length, device_used, device_limit, reason_code)
        VALUES(?,?,?,?,0,0,?,1,0,3,?)''',
        (i, None if missing else account, None if missing else 'mock0009', category, i, None if category >= 9 else category))
    c.execute('INSERT INTO result_view_counts VALUES (?,1,0)', (i,))


class DesktopQuery(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.path = Path(tmp.name) / 'results.sqlite'
        self.wr = sqlite3.connect(self.path, isolation_level=None)
        self.addCleanup(self.wr.close)
        self.wr.executescript(DDL)
        self.wr.execute('BEGIN IMMEDIATE')
        for i in range(1, 401):
            account = 'demo42' if i <= 250 else f'demo{i}'
            if i == 2: account = 'demo0001'
            if i == 1: account = 'demo1'
            category = 10 if i == 301 else 2 if i % 2 == 0 else 9
            insert(self.wr, i, account, category)
        self.wr.execute('UPDATE checkpoint SET through_line=400')
        self.wr.commit()
        self.rd = sqlite3.connect(self.path.as_uri() + '?mode=ro', uri=True, isolation_level=None)
        self.addCleanup(self.rd.close)

    def run_query(self, acct=None, cat=None):
        return self.rd.execute(*query(acct, cat)).fetchall()

    def test_recent_and_older_exact_match(self):
        self.assertEqual([r[0] for r in self.run_query()], list(range(400, 300, -1)))
        self.assertEqual([r[0] for r in self.run_query('demo0001')], [2])
        self.assertEqual([r[0] for r in self.run_query('demo1')], [1])
        self.assertEqual(self.run_query('demo0001', 9), [])
        for invalid in ['demo', 'demo%', '_', "demo1' OR 1=1 --", 'person@example.invalid']:
            self.assertEqual(self.run_query(invalid), [])
        repeated = self.run_query('demo42', 2)
        self.assertEqual(len(repeated), 100)
        self.assertEqual([r[0] for r in repeated], list(range(250, 50, -2)))
        self.assertEqual(self.run_query(None, 10)[0][1:3], (None, None))

    def test_unconfirmed_tail_and_uncommitted_write_invisible(self):
        # Added to disk, but the recovery prefix has not advanced yet.
        insert(self.wr, 401, 'demo0001', 9)
        self.assertEqual([r[0] for r in self.run_query('demo0001')], [2])
        self.wr.execute('BEGIN IMMEDIATE')
        self.wr.execute('UPDATE checkpoint SET through_line=401')
        self.assertEqual([r[0] for r in self.run_query('demo0001')], [2])
        self.wr.commit()
        self.assertEqual([r[0] for r in self.run_query('demo0001')], [401, 2])

    def test_indexed_queries_and_projection(self):
        for account, category, index in [('demo42', None, 'results_by_account'), (None, 2, 'results_by_status'),
                                          ('demo42', 2, 'results_by_account')]:
            sql, args = query(account, category)
            plan = ' '.join(str(r[-1]) for r in self.rd.execute('EXPLAIN QUERY PLAN ' + sql, args))
            self.assertIn(index, plan)
            self.assertNotIn('USE TEMP B-TREE', plan)
        cursor = self.rd.execute(*query())
        self.assertEqual([d[0] for d in cursor.description],
                         'line account password result elapsed_ms timeout_count entry_switch_count '
                         'attempt_count device_used device_limit reason_code'.split())


if __name__ == '__main__':
    unittest.main()
