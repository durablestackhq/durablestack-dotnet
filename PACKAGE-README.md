# DurableStack

DurableStack runs scheduled and background jobs in .NET on the database you already have (PostgreSQL, SQL Server, MySQL, or SQLite), with recurring schedules, retries, lease-fenced workers, and OpenTelemetry. No Redis or message broker.

## Quick start

```bash
dotnet add package DurableStack.Hosting
```

```csharp
using DurableStack.Hosting.DependencyInjection;

builder.Services.AddDurableStackPostgres(connectionString);
```

Define a job class (`IDurableJob` or `IDurableJob<TArgs>`). Public job classes are discovered automatically. Add `[RecurringJob("0 2 * * *", TimeZone = "America/Chicago")]` to put one on a recurring schedule, or enqueue jobs with `IDurableStackClient.EnqueueAsync<TJob>(...)`:

```csharp
[DurableJob(Name = "nightly-invoice-rollup")]
[RecurringJob("0 2 * * *", TimeZone = "America/Chicago")]
public sealed class NightlyInvoiceRollupJob : IDurableJob
{
    public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
        Task.CompletedTask; // your work here; honor cancellationToken
}
```

Full walkthrough: https://docs.durablestack.com/docs/v2/start-here/quick-start

Supported target frameworks: `net8.0`, `net9.0`, `net10.0`.

## Package selection

- Default quick start: `DurableStack.Hosting` (bundle-style package that brings hosting/DI + relational provider packages)
- Worker-host quick start: `DurableStack.Worker`
- Minimal/custom: `DurableStack.Core` + one provider package
- In-memory only: `DurableStack.Core` (in-memory support is built in)

Provider packages: `DurableStack.Postgres`, `DurableStack.MySql`, `DurableStack.SqlServer`, `DurableStack.Sqlite`.

## Reliability defaults

- Lease-based claiming with heartbeat lease extension for active runs
- Lease-fenced completion writes (stale workers cannot overwrite the current owner)
- Retry scheduling with terminal failure when attempts are exhausted
- Graceful shutdown drain window for in-flight runs

## Lease fencing (`v2.0.0`)

Every claim of a run, including a reclaim after an expired lease, gets a new lease token and a higher fencing token. Jobs receive them on `JobContext` (`LeaseToken`, `FencingToken`, `Attempt`, `RunId`) so they can fence their own side effects. If an attempt loses its lease, or cannot confirm a renewal before its local deadline, its `CancellationToken` is cancelled before another worker can take over. When upgrading from 1.x, stop all 1.x workers before starting 2.0 workers.

## Eventing and security defaults

- Hosted ingestion enables automatically when both `Eventing.TenantId` and `Eventing.ClientSecret` are configured
- `Eventing.IncludeErrorDetail` defaults to `false` (exception type is emitted, message/stack detail is redacted)
- `Eventing.IngestionApiBaseUrl` must be absolute; non-loopback endpoints must use `https`

## Runtime command control (`v1.2.x`)

When hosted eventing credentials are configured, runtime command sync is enabled by default.

Supported hosted commands:

- run schedule now
- pause schedule
- resume schedule
- update schedule cron and time zone

Useful options:

- `Eventing.RuntimeControlEnabled` (default `true`)
- `Eventing.RuntimeControlSyncIntervalSeconds`
- `Eventing.RuntimeControlSyncPath`
- `Eventing.RuntimeControlMaxReceiptUpload`
- `Eventing.RuntimeControlCommandLeaseDurationSeconds`

## Job registration defaults

- `AddDurableStack(...)` auto-discovers public `IDurableJob` and `IDurableJob<TArgs>` classes from the app assembly
- Default job name: class name
- Default max attempts: `3`
- Add `[RecurringJob("...")]` to schedule recurring jobs
- Without `[RecurringJob]`, jobs are enqueue-only

## Repository and docs

- Repository: https://github.com/durablestackhq/durablestack-dotnet
- Website: https://durablestack.com
- Docs: https://docs.durablestack.com/docs/v2/dotnet
- Compare with Hangfire, Quartz.NET and others: https://durablestack.com/alternatives
- Quickstart: https://docs.durablestack.com/docs/v2/start-here/quick-start
- Runtime command control: https://docs.durablestack.com/docs/v2/usage-guide/runtime-command-control
