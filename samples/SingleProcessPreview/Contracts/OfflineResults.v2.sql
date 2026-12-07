-- New offline task only: <task-directory>/results.sqlite. Never apply to an existing database. Existing v1 task files keep their original schema.
-- WAL persists; set synchronous=FULL and foreign_keys=ON on EVERY writing connection.
PRAGMA journal_mode=WAL;
PRAGMA synchronous=FULL;
PRAGMA foreign_keys=ON;
BEGIN IMMEDIATE;

CREATE TABLE results (
    line INTEGER PRIMARY KEY CHECK (line > 0),
    account TEXT CHECK (account IS NULL OR (
        typeof(account) = 'text' AND substr(account,1,4) = 'demo' AND length(account) BETWEEN 5 AND 12
        AND instr(account,char(0)) = 0 AND substr(account,5) NOT GLOB '*[^0-9]*')),
    password TEXT CHECK (password IS NULL OR (
        typeof(password) = 'text' AND substr(password,1,4) = 'mock' AND length(password) BETWEEN 5 AND 12
        AND instr(password,char(0)) = 0 AND substr(password,5) NOT GLOB '*[^0-9]*')),
    -- 0: no verification conclusion; 1..8: existing simulated outcomes.
    -- 9 Parsed, 10 Empty, 11 InvalidUtf8, 12 TooLong, 13 Skipped (local import labels).
    -- Keep source line numbers consecutive, including empty/malformed lines. Store no raw input.
    -- Parsed is final in a parse-only run. Do not checkpoint it as an intermediate state
    -- if this run will also produce a verification result for the same line.
    result INTEGER NOT NULL CHECK (typeof(result) = 'integer' AND result BETWEEN 0 AND 13),
    stage TEXT CHECK (stage IS NULL),
    http INTEGER CHECK (http IS NULL),
    ec INTEGER CHECK (ec IS NULL),
    hsc INTEGER CHECK (hsc IS NULL),
    au TEXT CHECK (au IS NULL),
    code TEXT CHECK (code IS NULL),
    simulated INTEGER NOT NULL DEFAULT 1 CHECK (simulated = 1),
    elapsed_ms INTEGER NOT NULL CHECK (typeof(elapsed_ms) = 'integer' AND elapsed_ms >= 0),
    srp_us INTEGER CHECK (srp_us IS NULL),
    timeout_count INTEGER NOT NULL CHECK (typeof(timeout_count) = 'integer' AND timeout_count >= 0),
    source_offset INTEGER NOT NULL CHECK (typeof(source_offset) = 'integer' AND source_offset >= 0),
    source_length INTEGER NOT NULL CHECK (typeof(source_length) = 'integer' AND (source_length > 0 OR (source_length = 0 AND result = 10))),
    device_used INTEGER NOT NULL CHECK (typeof(device_used) = 'integer' AND device_used >= 0),
    device_limit INTEGER NOT NULL CHECK (typeof(device_limit) = 'integer' AND device_limit >= device_used),
    error_offset INTEGER CHECK (error_offset IS NULL),
    -- Reason codes are separate from result IDs. 0 preserves v1 user-stopped rows;
    -- 20 means not verified and 21 means no result returned. Import labels need no reason code.
    reason_code INTEGER CHECK (
        (result >= 9 AND reason_code IS NULL) OR
        (typeof(reason_code) = 'integer' AND (
            (result = 0 AND reason_code IN (0,20,21)) OR
            (result BETWEEN 1 AND 8 AND reason_code = result) OR
            (result = 8 AND reason_code IN (9,10))))),
    proxy_id INTEGER CHECK (proxy_id IS NULL),
    device_id INTEGER CHECK (device_id IS NULL),
    debug_reason TEXT CHECK (debug_reason IS NULL),
    debug_timeout TEXT CHECK (debug_timeout IS NULL),
    apple_raw_reason TEXT CHECK (apple_raw_reason IS NULL),
    CHECK ((result IN (10,11,12) AND account IS NULL AND password IS NULL) OR
           (result NOT IN (10,11,12) AND account IS NOT NULL AND password IS NOT NULL)),
    CHECK (result < 9 OR (device_used = 0 AND timeout_count = 0))
);
CREATE INDEX results_by_status ON results(result,line);
CREATE INDEX results_by_account ON results(account,line);
-- Persist display counters independently: retries are not equivalent to timeout events.
CREATE TABLE result_view_counts (
    line INTEGER PRIMARY KEY REFERENCES results(line) ON DELETE CASCADE CHECK (line > 0),
    attempt_count INTEGER NOT NULL CHECK (typeof(attempt_count) = 'integer' AND attempt_count >= 0),
    entry_switch_count INTEGER NOT NULL CHECK (typeof(entry_switch_count) = 'integer' AND entry_switch_count >= 0)
);
-- Reserved, run-local row ordinals only. No credentials, actions or external work here.
CREATE TABLE deferred_retries (line INTEGER PRIMARY KEY CHECK (line > 0));

CREATE TABLE checkpoint (
    singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
    through_line INTEGER NOT NULL CHECK (typeof(through_line) = 'integer' AND through_line >= 0)
);
INSERT INTO checkpoint VALUES (1,0);

-- One writer. In the SAME transaction: plain INSERTs to results and result_view_counts with explicit line numbers, then
-- UPDATE checkpoint SET through_line=? WHERE singleton=1, then COMMIT. Only a successful
-- COMMIT publishes the new committed count; a WAL file checkpoint is unrelated to this cursor.
-- The check uses the integer primary-key range in just the new batch, never the entire table.
CREATE TRIGGER checkpoint_guard BEFORE UPDATE ON checkpoint
WHEN NEW.singleton <> 1 OR NEW.through_line < OLD.through_line
  OR NEW.through_line - OLD.through_line <> (
      SELECT count(*) FROM results WHERE line > OLD.through_line AND line <= NEW.through_line)
  OR NEW.through_line - OLD.through_line <> (
      SELECT count(*) FROM result_view_counts WHERE line > OLD.through_line AND line <= NEW.through_line)
BEGIN SELECT RAISE(ABORT,'checkpoint must advance over a complete prefix'); END;

-- Test before insertion: OR REPLACE can bypass DELETE triggers when recursive_triggers is off.
CREATE TRIGGER checkpoint_keep_insert BEFORE INSERT ON checkpoint
BEGIN SELECT RAISE(ABORT,'checkpoint already initialized'); END;
CREATE TRIGGER checkpoint_keep BEFORE DELETE ON checkpoint
BEGIN SELECT RAISE(ABORT,'checkpoint cannot be deleted'); END;
CREATE TRIGGER results_keep_insert BEFORE INSERT ON results
WHEN NEW.line <= (SELECT through_line FROM checkpoint WHERE singleton=1)
BEGIN SELECT RAISE(ABORT,'confirmed row is immutable'); END;
CREATE TRIGGER results_keep_update BEFORE UPDATE ON results
WHEN min(OLD.line, NEW.line) <= (SELECT through_line FROM checkpoint WHERE singleton=1)
BEGIN SELECT RAISE(ABORT,'confirmed row is immutable'); END;
CREATE TRIGGER results_keep_delete BEFORE DELETE ON results
WHEN OLD.line <= (SELECT through_line FROM checkpoint WHERE singleton=1)
BEGIN SELECT RAISE(ABORT,'confirmed row is immutable'); END;

CREATE TRIGGER counts_keep_insert BEFORE INSERT ON result_view_counts
WHEN NEW.line <= (SELECT through_line FROM checkpoint WHERE singleton=1)
BEGIN SELECT RAISE(ABORT,'confirmed counts are immutable'); END;
CREATE TRIGGER counts_keep_update BEFORE UPDATE ON result_view_counts
WHEN min(OLD.line, NEW.line) <= (SELECT through_line FROM checkpoint WHERE singleton=1)
BEGIN SELECT RAISE(ABORT,'confirmed counts are immutable'); END;
CREATE TRIGGER counts_keep_delete BEFORE DELETE ON result_view_counts
WHEN OLD.line <= (SELECT through_line FROM checkpoint WHERE singleton=1)
BEGIN SELECT RAISE(ABORT,'confirmed counts are immutable'); END;

-- Recovery/history/export must read ONLY this view, ORDER BY line where order is significant.
-- Tail rows are unconfirmed and may be discarded in a transaction before replaying synthetic input.
-- Never use INSERT OR REPLACE for the checkpoint or results.
CREATE VIEW checkpointed_results AS
    SELECT r.*, v.attempt_count, v.entry_switch_count FROM results AS r
    JOIN result_view_counts AS v ON v.line = r.line
    WHERE r.line <= (SELECT through_line FROM checkpoint WHERE singleton=1);
PRAGMA user_version=2;
COMMIT;
