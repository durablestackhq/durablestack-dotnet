# Changelog

## [2.0.0] - 2026-12-07

Fixes a lease-fencing flaw that could run the same job twice at once.

### Fixed

- A run reclaimed after its lease expired could execute concurrently with the earlier
  attempt when the same worker process reclaimed it. Lease ownership was the worker name
  (`{host}-{pid}`), so both attempts passed every renewal and completion check. Each claim
  now issues a new lease token, and all lease writes are fenced on it.
- A lease renewal that failed or hung no longer leaves the job running past its lease. Each
  renewal call has a timeout, failures are retried with jittered backoff, and an independent
  local deadline cancels the attempt before the lease can be reclaimed.

### Added

- `JobContext.LeaseToken` (`Guid`) and `JobContext.FencingToken` (`long`), alongside
  `RunId` and `Attempt`, for fencing application side effects.
- `JobRunRecord.LeaseToken`, `JobRunRecord.FencingToken`, `JobRunRecord.ReclaimedExpiredLease`.
- `DurableStackOptions.LeaseRenewalInterval`, `LeaseRenewalTimeout`, `LeaseSafetyMargin`
  (and `...Seconds` aliases), `GetEffectiveLeaseRenewalInterval()`,
  `GetEffectiveLeaseRenewalTimeout()`, `GetEffectiveLeaseSafetyMargin()`, `ValidateLeaseSettings()`.
- `DurableStackLeaseLostException` and `DurableStackLeaseLossReason` (`LeaseLost`, `DeadlineExceeded`).
- `IDurableJobStore` overloads taking `Guid leaseToken`: `ExtendLeaseAsync`, `MarkSucceededAsync`, `MarkFailedAsync`.
- `LeaseHeartbeatJobRunner` constructor overload taking a `TimeProvider`.
- Warning/Error logs for renewal failures and stalls, lease loss, deadline cancellation, and reclaims.
- Metrics `durablestack.leases.renewal_failures`, `durablestack.leases.lost`, `durablestack.leases.reclaimed`.
- Schema version 5 on all providers: `lease_token` and `fencing_token` columns on the runs table.

### Breaking changes

- **Custom `IDurableJobStore` implementations** must implement the three new lease-token
  overloads and return `LeaseToken`/`FencingToken` from `ClaimDueRunsAsync`
  This is a source and binary breaking change for custom stores, which is why this is a
  major version. The built-in stores are updated; applications that only run jobs do not
  need code changes beyond the items under Upgrade.
- **Jobs are now cancelled on lease loss.** The job's `CancellationToken` fires when the lease
  is lost or the local deadline passes, and the attempt's outcome is not recorded. Jobs that
  ignored cancellation keep running but their result is discarded, as before.
- **Startup validation.** `AddDurableStack` throws `ArgumentOutOfRangeException` for
  inconsistent explicit lease timing. Default and proportional settings are unaffected.
- Lease renewal now runs every third of the lease (was every half, at least 250 ms).

### Upgrade

1. Update all `DurableStack.*` packages to 2.0.0 together. The schema migrates to version 5
   on startup; the new columns are additive.
2. Honour the `CancellationToken` in long-running jobs.
3. Use `context.FencingToken` or a `RunId`-based idempotency key for external writes. See
   `docs/lease-fencing.md`.
4. Send the `DurableStack.*` logging categories to your log sink at Warning or lower.
