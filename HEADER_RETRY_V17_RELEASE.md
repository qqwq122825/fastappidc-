# v2026.12.6.17 — header admission, HTTP503 routing and sticky last-use devices

Client build date: 2026-12-07 (Asia/Shanghai). Windows x64, self-contained single EXE, internal .NET bundle compression.

## Requested rules
1. Account-verification HTTP503 is a retryable Timeout with `RecoveryAction.ReplaceIp`, not a password verdict. Retry only with another available proxy entry; do not force header rebinding or device replacement because of503. Preserve the existing header generation while valid and below its configured reuse count. Exhaustion returns Timeout with the503 evidence and does not start an additional deferred fresh-device queue. A bounded route-acquisition failure retains the known503 Timeout rather than falling into Other or ROW_NOT_RETURNED. An already-deferred row encountering503 stops that deferred loop.
2. Device-bound header reuse/age readiness is checked before admitting a new account. Refresh failure retries within the current worker without claiming a new row. Successful preparation does not consume a header/device use. A RAM-only check at the admission boundary handles headers that expire across pause/resume. Public-header provider503 during unclaimed preparation is NOT a classified account result.
3. A device limit such as10 counts logical accounts, not physical verification attempts. Its last account may continue its own retries on that same exclusive lease. After its final result (success or retry exhaustion), the exhausted device is deleted using the existing lifetime/tombstone cleanup, then a new device and initial public headers are prepared before another account is claimed. No device is borrowed from another worker for this exception.

## Important boundaries
- A503 does not itself invalidate public headers; actual reuse-limit exhaustion or age expiry still requires a refresh. Header reuse counts verification attempts, so it is not necessarily equal to the number of distinct accounts. In-progress-account retries may still need a refresh when that real limit is reached; the worker retains that same account until its final result.
- No change to SRP proofs, password/business verdict mapping, device lifetime counters/deletion implementation, non503 timeout/deferred policy, original physical row order, read-ahead cap, launcher/backend process architecture or displayed category names. The original true-missing-result placeholder fallback is retained; existing historical placeholders are not rewritten.
- The preclaim header hook applies to device-bound cached headers. The existing no-device/custom-header-source mode remains compatible and is not advertised as device-bound preparation.
- Existing deletion failure handling is retained: durable retirement/tombstones prevent exhausted identity reuse; physical cleanup failure is not claimed as successful file removal.

## Regression-discovered checkpoint correction
A v16 race could place a Running history checkpoint ahead of terminal metadata. Metadata and history now each have one independently ordered/coalescing writer using the same snapshot/version. A save is acknowledged only after BOTH succeed. Terminal public state/admission remains blocked until both acknowledgements; terminal metadata itself need not wait behind an old history SQLite transaction. Both queues drain during lifecycle cleanup; observer fields distinguish concurrent metadata/history activity. No test assertion was weakened for this race.

## Test contract changes, explicitly requested policy
- One existing HTTP503 recovery assertion changed from ReplaceIpAndDevice to ReplaceIp.
- One generic deferred-business-timeout fixture changed its synthetic HTTP503 literal to HTTP200/APPLE_TRY_AGAIN, preserving all existing deferred-queue assertions. Dedicated new503 cases assert the opposite policy: no extra fresh-device queue or forced header refresh.
- New tests cover header quota5, failed refresh/no sixth claim, preparation stop, pause/expiry, cached-header route moves, retry counts0/2, unavailable replacement routes, last logical device use10 (success and exhaustion), and terminal acknowledgement behind an existing history wait.

## Deployment
Normally stop the old task, wait for final save and close its processes. Back up and preserve data/settings, replace only the EXE, and never run two versions against the same data directory. This build is cross-published and offline-tested on macOS; Windows live GUI/long-running high-concurrency acceptance is not performed here. No running Windows process or user account data has been replaced.
