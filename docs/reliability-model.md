# Reliability Model

DurableStack uses lease-based claiming and explicit run state transitions to provide distributed-safe execution.

## Job idempotency requirement

Job handlers should be idempotent, or protected by external deduplication keys in downstream systems.

Because retries and lease-expiry reclaim can re-run a job attempt, business-side effects must be safe to apply more than once.

Examples:

- use an idempotency key when calling external APIs
- guard writes with natural unique keys or upsert semantics
- check for "already completed" state before applying irreversible side effects

## Run execution model

- workers claim `pending` runs that are due, plus `leased` runs whose lease has expired
- a claim increments attempt and the fencing token, and issues a new lease token
- while a run is executing, the attempt renews its lease, fenced on its lease token
- if a renewal finds the lease gone, or no renewal is confirmed before the local deadline, the attempt's cancellation token is cancelled
- successful completion marks `succeeded` and clears lease (only for the attempt holding the current lease token)
- failure marks `pending` with retry schedule, or `failed` when attempts are exhausted

If a worker crashes or stops extending lease before completion, any worker (including the same process) can reclaim the run after lease expiry. Every node competes for due runs on each poll; there is no coordinating node.

See [Lease fencing and lease-loss cancellation](lease-fencing.md) for the lease token, fencing token, renewal timing, and how to fence your own side effects.

## LeaseDuration guidance

`DurableStackOptions.LeaseDuration` should be longer than expected transient pauses (GC, brief CPU contention, short network hiccups).

- set lease duration comfortably above normal runtime jitter
- lease renewal runs every `LeaseRenewalInterval` (default: a third of the lease) and retries failures until the local deadline (see [lease fencing](lease-fencing.md))
- for long-running jobs, use a lease duration that avoids frequent near-expiry windows

Practical starting point:

- start with `30s` for general workloads
- lower values (for example `5s`) are useful in demos to observe lease extension behavior

## Recurring run idempotency

Recurring schedules are materialized as concrete job runs with a slot identity.

- recurring runs set `schedule_slot_utc` to the exact slot timestamp
- one-off runs leave `schedule_slot_utc` null
- PostgreSQL enforces uniqueness on `(job_name, schedule_slot_utc)` when `schedule_slot_utc is not null`

This prevents duplicate recurring run materialization for the same job and slot under multi-worker concurrency.

## Recurring missed-slot behavior

`DurableStackOptions.Recurring.CatchUpPolicy` controls how missed recurring slots are handled.

- `SkipMissed` (default): schedule continues from the next future slot
- `CatchUp`: replay missed slots one per processing loop until caught up
