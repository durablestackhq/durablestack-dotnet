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
- `JobRunRecord.ClaimIssuedTimestamp`, the monotonic timestamp taken just before the claim
  call. The local lease deadline is measured from it, so time spent between the claim and
  the start of the job (for example in a slow event sink) counts against the lease.
- `DurableStackProcessor` constructor overload taking a `TimeProvider`.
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
  overloads and return `LeaseToken`/`FencingToken` from `ClaimDueRunsAsync`.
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

1. **Stop all 1.x workers before upgrading to 2.0.0. Rolling upgrades are not supported.**
   A 1.x worker does not issue a new lease token when it claims a run, and its renew and
   completion writes check only the worker name, so a 1.x worker running alongside 2.x
   workers against the same tables can still run a job twice. Upgrade every worker, then
   start them again.
2. Update all `DurableStack.*` packages to 2.0.0 together. The schema migrates to version 5
   on startup; the new columns are additive.
3. Honour the `CancellationToken` in long-running jobs.
4. Use `context.FencingToken` or a `RunId`-based idempotency key for external writes. See
   `docs/lease-fencing.md`.
5. Send the `DurableStack.*` logging categories to your log sink at Warning or lower.
