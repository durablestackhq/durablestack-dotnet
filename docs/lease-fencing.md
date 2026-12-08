# Lease fencing and lease-loss cancellation

DurableStack runs each job under a lease. Every node polls the store and competes for due
runs with row locking (`FOR UPDATE SKIP LOCKED` / `READPAST`); there is no coordinating
node. A lease that is not renewed in time expires, and any worker, including the same
process, may reclaim the run as a new attempt.

Since 2.0.0 each claim carries a **lease token** and a **fencing token**, and an attempt that
loses its lease is cancelled.

## What job code receives

`JobContext` (the `context` argument of `ExecuteAsync`):

| Property       | Type   | Meaning |
|----------------|--------|---------|
| `RunId`        | `Guid` | Stable for the run across all attempts. |
| `Attempt`      | `int`  | 1-based attempt number. |
| `LeaseToken`   | `Guid` | New random value on **every** claim, including a reclaim by the same worker. Opaque; identifies this attempt exactly. |
| `FencingToken` | `long` | Incremented atomically on every claim and never reused. A higher value always means a later claim. |

The `CancellationToken` passed to `ExecuteAsync` is cancelled on host shutdown **and** when
this attempt loses its lease. Honour it.

`JobRunRecord` exposes the same `LeaseToken` and `FencingToken`, plus
`ReclaimedExpiredLease` on records returned by a claim.

## Fencing your own side effects

DurableStack fences its own writes (renew, succeed, fail) on the lease token: an older
attempt's writes affect nothing once a newer claim exists. Your side effects need the same
protection, because a cancelled attempt may still be mid-call when it is cancelled.

- **Idempotency key per item**: derive a key such as `{RunId}:{itemId}` and have the
  downstream system (or your own table, with a unique index) reject duplicates. Retried and
  reclaimed attempts then skip items that are already done.
- **Fencing token check**: store the highest `FencingToken` you have seen for the run (or
  per resource) and reject writes that carry a lower value.

```csharp
public async Task ExecuteAsync(MigrationPayload payload, JobContext context, CancellationToken ct)
{
    foreach (var item in await LoadPendingItemsAsync(ct))
    {
        ct.ThrowIfCancellationRequested();

        // Atomically: insert (run_id, item_id) if absent AND fencing_token >= stored max.
        if (!await _progress.TryBeginAsync(context.RunId, item.Id, context.FencingToken, ct))
        {
            continue; // already done, or a newer attempt owns this run
        }

        await _target.CreateAsync(item, idempotencyKey: $"{context.RunId}:{item.Id}", ct);
        await _progress.CompleteAsync(context.RunId, item.Id, context.FencingToken, ct);
    }
}
```

## When an attempt is cancelled

The lease renewal runner cancels the job's token immediately when:

1. **Lease lost**: a renewal reaches the store and finds the run no longer leased under this
   attempt's lease token (reclaimed, completed, or cancelled).
2. **Deadline exceeded**: no renewal has been confirmed before the local deadline
   `last confirmed renewal start + LeaseDuration - LeaseSafetyMargin`, measured on a
   monotonic clock. Before the first confirmed renewal, the anchor is the timestamp taken
   just before the claim call was issued, so time spent between the claim and the start of
   the job counts against the lease. The deadline is a separate timer, so a renewal call that hangs cannot
   postpone it. This cancels the attempt before another worker can reclaim the run.

The runner then throws `DurableStackLeaseLostException` (derives from
`OperationCanceledException`) with `Reason` = `LeaseLost` or `DeadlineExceeded`, `RunId`,
`Attempt` and `FencingToken`. The processor records no outcome for that attempt.

If the processor claims a run that an earlier attempt is still executing in the same
process, it cancels the earlier attempt at once and logs an error.

## Renewal timing

| Option | Default | Notes |
|--------|---------|-------|
| `LeaseDuration` | 30 s | Unchanged. |
| `LeaseRenewalInterval` | `LeaseDuration / 3` (10 s) | How often a running job renews. |
| `LeaseRenewalTimeout` | `interval / 2` (5 s) | Per-call limit; a slower call is abandoned and retried. |
| `LeaseSafetyMargin` | `max(interval, LeaseDuration / 4)` (10 s) | Local deadline = 20 s after the last confirmed renewal by default. |

Each has a `...Seconds` configuration alias (for example `DurableStack:LeaseRenewalIntervalSeconds`).

Failed or timed-out renewals are retried with exponential backoff starting at a tenth of
the interval, capped at half the interval, with ±20% jitter, until the local deadline.

`DurableStackOptions.ValidateLeaseSettings()` runs in `AddDurableStack` and in the
`LeaseHeartbeatJobRunner` constructor, and throws `ArgumentOutOfRangeException` unless:
all values are positive, `timeout <= interval`, `margin < lease`, and
`interval + timeout <= lease - margin`. The defaults always pass.

## Logging

All through `ILogger` (categories `DurableStack.Core.Execution.LeaseHeartbeatJobRunner` and
`DurableStack.Core.Execution.DurableStackProcessor`). Route these categories to your log
sink at Warning or lower so incidents are visible.

| Event | Level |
|-------|-------|
| Renewal call failed (exception) | Warning |
| Renewal call stalled (timeout) | Warning |
| Renewal recovered after failures | Information |
| Lease lost (renewal found it gone) | Error |
| Local deadline exceeded, attempt cancelled | Error |
| Claim reclaimed an expired lease (attempt N-1 -> N) | Warning |
| Run claimed while an earlier attempt still runs in this process | Error |
| Outcome discarded because the attempt no longer held the lease | Warning |

Messages include `RunId`, `JobName`, `Attempt` and `FencingToken`; lease tokens and
connection details are never logged.

Metrics: `durablestack.leases.renewal_failures`, `durablestack.leases.lost`,
`durablestack.leases.reclaimed` (alongside `durablestack.leases.extended`).

## Schema

Schema version 5 adds `lease_token` (nullable) and `fencing_token` (bigint, default 0) to the
runs table on every provider. It is applied by the normal startup migration. Existing rows
keep a null token until their next claim.

## Custom stores

`IDurableJobStore` gains lease-token overloads of `ExtendLeaseAsync`, `MarkSucceededAsync`
and `MarkFailedAsync`. A custom store must generate a new `LeaseToken` and increment
`FencingToken` in the same atomic claim update, and fence those three writes with
`WHERE id = @id AND status = 'leased' AND lease_token = @lease_token`. If a store returns runs
without a lease token, the runner falls back to worker-name renewal and logs a warning;
that fallback cannot detect a reclaim by the same process.

## Upgrading from 1.x

Stop all 1.x workers before upgrading to 2.0.0. Rolling upgrades are not supported: a 1.x
worker does not issue a new lease token when it claims a run, and its renew and completion
writes check only the worker name, so it can still run a job twice alongside 2.x workers
that share the same tables.
