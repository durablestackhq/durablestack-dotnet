# DurableStack (.NET)

**Scheduled and background jobs for .NET that behave the same on one server or many, using the database you already have.**

DurableStack stores jobs and recurring schedules in PostgreSQL, SQL Server, MySQL, or SQLite. Workers claim due runs under a lease, and since 2.0 every claim carries a lease token and a fencing token, so a stalled or reclaimed attempt cannot complete a run that another worker has taken over. No Redis, RabbitMQ, or other broker required.

[![NuGet](https://img.shields.io/nuget/v/DurableStack.Hosting)](https://www.nuget.org/packages/DurableStack.Hosting)
[![NuGet downloads](https://img.shields.io/nuget/dt/DurableStack.Hosting)](https://www.nuget.org/packages/DurableStack.Hosting)
[![CI](https://github.com/durablestackhq/durablestack-dotnet/actions/workflows/ci.yml/badge.svg)](https://github.com/durablestackhq/durablestack-dotnet/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

[Website](https://durablestack.com) · [Documentation](https://docs.durablestack.com/docs/v2/dotnet) · [Quick start](https://docs.durablestack.com/docs/v2/start-here/quick-start) · [Compare with Hangfire, Quartz.NET and others](https://durablestack.com/alternatives)

## Why DurableStack?

- **Database-native execution** — Use your existing SQL Server, PostgreSQL, MySQL, or SQLite as the coordination layer.
- **Distributed-safe by default** — Lease-based claiming, heartbeats, and safe reclaim on failure.
- **Production observability** — OpenTelemetry integration + optional hosted dashboards at [app.durablestack.com](https://app.durablestack.com).
- **Multi-runtime** — .NET, [Node.js](https://www.npmjs.com/package/durablestack), and [Python](https://pypi.org/project/durablestack/) are available, with consistent contracts. See the [docs](https://docs.durablestack.com/docs/v2).

## Quick Start

```bash
dotnet add package DurableStack.Hosting
```

Register DurableStack with your database (PostgreSQL shown; SQL Server, MySQL and SQLite work the same way):

```csharp
using DurableStack.Hosting.DependencyInjection;

builder.Services.AddDurableStackPostgres(connectionString);
```

Define a job. Public `IDurableJob` / `IDurableJob<TArgs>` classes are discovered automatically; add `[RecurringJob]` to run one on a cron schedule:

```csharp
[DurableJob(Name = "send-welcome-email", MaxAttempts = 3)]
public sealed class SendWelcomeEmailJob(IEmailSender emailSender)
    : IDurableJob<SendWelcomeEmailArgs>
{
    public Task ExecuteAsync(
        SendWelcomeEmailArgs args,
        JobContext context,
        CancellationToken cancellationToken) =>
        emailSender.SendWelcomeAsync(args.Email, cancellationToken);
}
```

Enqueue it from anywhere you can inject `IDurableStackClient`:

```csharp
await durableClient.EnqueueAsync<SendWelcomeEmailJob>(
    new SendWelcomeEmailArgs { Email = "hello@example.com" },
    cancellationToken);
```

Or put a job on a recurring schedule (the expression uses cron syntax):

```csharp
[DurableJob(Name = "nightly-invoice-rollup", MaxAttempts = 3)]
[RecurringJob("0 2 * * *", TimeZone = "America/Chicago")]
public sealed class NightlyInvoiceRollupJob(ILogger<NightlyInvoiceRollupJob> logger) : IDurableJob
{
    public async Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        logger.LogInformation(
            "Invoice rollup for slot {Slot}. RunId={RunId} Attempt={Attempt} FencingToken={FencingToken}",
            context.ScheduledForUtc, context.RunId, context.Attempt, context.FencingToken);

        cancellationToken.ThrowIfCancellationRequested();
        await Task.CompletedTask;
    }
}
```

Run the same app on several instances against the same database. Each scheduled occurrence becomes one run, and one worker executes it.

Optional: connect the hosted dashboard by adding tenant credentials.

```csharp
builder.Services.AddDurableStackPostgres(connectionString, options =>
{
    options.Eventing.TenantId = "...";
    options.Eventing.ClientSecret = "...";
});
```

See the [full quick start](https://docs.durablestack.com/docs/v2/start-here/quick-start) in the documentation.

## Key Features

- Durable one-off, delayed, and recurring (cron) jobs with timezone support.
- Retry policies, terminal failure handling, and distributed worker coordination.
- Targets .NET `8`, `9`, and `10`.
- Multi-provider support (PostgreSQL, MySQL, SQL Server, SQLite, InMemory).
- OpenTelemetry + custom event sinks.
- Hosted observability platform (free tier available).
- Hosted runtime command control for recurring schedules (run now, pause/resume, cron updates).

## Lease fencing (`v2.0.0`)

Every claim of a run, including a reclaim after an expired lease, gets a new lease token and a higher fencing token. Jobs receive them on `JobContext` (`LeaseToken`, `FencingToken`, `Attempt`, `RunId`) so they can fence their own side effects. If an attempt loses its lease, or cannot confirm a renewal before its local deadline, its `CancellationToken` is cancelled before another worker can take over.

**Upgrading from 1.x:** stop all 1.x workers before upgrading to 2.0.0. Rolling upgrades are not supported, because 1.x workers do not issue or check lease tokens.

See [docs/lease-fencing.md](docs/lease-fencing.md) and the [CHANGELOG](CHANGELOG.md).

## Runtime Command Control (`v1.2.x`)

When hosted eventing credentials are configured, worker runtimes also sync runtime-control commands from the platform.

- Run schedule now
- Pause/resume schedule
- Update cron and time zone

See docs: [Runtime Command Control](https://docs.durablestack.com/docs/v2/usage-guide/runtime-command-control)

## When DurableStack is not the right choice

- You already run Hangfire successfully and its dashboard covers your operations.
- You need Quartz.NET-level calendars, triggers, or misfire policies.
- You need a high-throughput queue with Redis-style priorities, rate limiting, or flows.

The [comparison pages](https://durablestack.com/alternatives) cover these tradeoffs in detail, including when to stay put.

## Comparison

Side-by-side code and honest tradeoffs, including when to stay put: [Hangfire](https://durablestack.com/alternatives/hangfire) · [Quartz.NET](https://durablestack.com/alternatives/quartz) · [all comparisons](https://durablestack.com/alternatives)

Moving from Hangfire? See [Migrate from Hangfire](https://docs.durablestack.com/docs/v2/start-here/migrate-from-hangfire).

## Getting Started

- [Documentation](https://docs.durablestack.com)
- [App / Hosted Observability](https://app.durablestack.com)
- [NuGet packages](https://www.nuget.org/profiles/DurableStack)
- [Node.js](https://www.npmjs.com/package/durablestack) and [Python](https://pypi.org/project/durablestack/) runtimes

## Status

DurableStack for .NET is stable at 2.0.x and published on [NuGet](https://www.nuget.org/packages/DurableStack.Hosting). Upgrading from 1.x? Stop all 1.x workers before starting 2.0 workers; see the [CHANGELOG](CHANGELOG.md).

## Community & Support

- [GitHub Discussions](https://github.com/durablestackhq/durablestack-dotnet/discussions) — Ask questions and suggest features.
- [r/DurableStack](https://www.reddit.com/r/DurableStack/)
- Built in public — follow along and contribute!

---

**License**: MIT
**Contributing**: See [CONTRIBUTING.md](CONTRIBUTING.md)
