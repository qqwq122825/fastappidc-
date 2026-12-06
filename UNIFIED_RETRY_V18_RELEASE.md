# v2026.12.6.18 — unified account retry policy

Client build date: 2026-12-07 (Asia/Shanghai). Windows x64; self-contained EXE with internal .NET single-file bundle compression.

## One retry mechanism, not a503-only special case
- An existing Timeout outcome, or an Other error explicitly marked Retryable/recoverable/device-retirement by the verifier, uses the same bounded retry path. Explicit password-correct/incorrect, locked, not-activated, not-exists and two-factor verdicts remain final even if a contradictory retry hint is supplied.
- Existing retry EC/text mappings are unchanged: EC:-332000, EC:-22404, EC:-22405, APPLE_TRY_AGAIN and APPLE_ACTION_UNAVAILABLE remain retryable. Unknown/unmarked EC values are not newly added to this set.
- Recognized transport/stage failures (timeouts, socket/IO/HTTP/TLS failures and preparation failures after claim) follow the same policy: move to another available entry, retain the worker's own device and a still-usable public-header generation, and stop at the configured ordinary retry cap. An unexpected unrecognized software/format error is not silently converted into a retryable timeout.
- No account-error path forcibly rebinds public headers or appends a fresh-device end queue. The registrar's default Move method no longer secretly delegates to forced Rebind; a route-aware registrar must implement route movement explicitly (the Apple registrar already does).
- Unclaimed preparation may still retry until ready or stopped; it does not admit/classify an account. After claim, preparation failure uses that account's bounded budget rather than indefinitely decrementing its attempt index.
- Final retryable failure is Timeout with its original evidence, not a password verdict. Lack of an available replacement entry may end before the maximum number of verification rounds; it does not manufacture extra account attempts or missing-row placeholders.

## Retry count means additional rounds
The setting is not hardcoded to2. Setting0 permits the initial round only; setting2 permits at most3 rounds; setting5 permits at most6. Success or a definitive business verdict ends earlier. Each round may include multiple HTTP/protocol stages, each with its existing request budget. A logical account's retries do not consume additional logical device uses.

## Readiness and lifetime rules retained
- Actual public-header reuse exhaustion or age expiry still requires preparation, not because an error code forced it. Preparation does not consume a use; a new account is not claimed until the device-bound headers are ready. Pause/expiry and stop boundaries from v17 remain.
- The device's final logical account may finish its retries on the same exclusive lease. Once its final result exists, an exhausted identity is deleted using the existing lifetime/tombstone cleanup before another device is used for the next account. Deletion-failure/tombstone behavior is unchanged; this is not a claim of secure memory erasure.
- SRP/password/EC classification, header counting/cache implementation, device lifetime implementation, result SQLite schema and ordered output, checkpoint acknowledgements, UI, read-ahead cap and launcher/backend process architecture are unchanged.
- The legacy deferred schema/API remains for historical compatibility and explicit fresh-rental tests, but new account retry results no longer enqueue extra fresh-device attempts. Its old DeferredTimeoutLimit setting no longer extends the ordinary retry cap.
- True missing/unresponsive worker results retain the existing explicit ROW_NOT_RETURNED fallback. Historical placeholders are not rewritten. This release does not promise all stalls or Windows socket10048 conditions are eliminated.

## Verification scope
Updated old-policy test expectations to exact ordinary attempt caps, zero forced rebinds/fresh-device queue entries, retained original identity-file hashes and pool reuse. Kept privacy/SQL NULL/export assertions, explicit fresh-rental/cancellation checks and unknown-EC exclusions. A48-case offline matrix covers returned error codes, exceptions, definite verdicts, zero retries, unavailable replacement routes and the default Move contract. Existing header5/device10/pause/stop/terminal-ack boundaries and ordered-consumer diagnostics are rerun. These are synthetic/loopback tests, not third-party service acceptance.

## Deployment
Normally stop the previous task, wait for final save, close its processes, back up and preserve data/settings, then replace only the EXE. Do not run two versions against the same data directory. Cross-published on macOS; Windows live GUI/long-running high-concurrency acceptance was not performed. No running Windows process or user account data has been replaced.
