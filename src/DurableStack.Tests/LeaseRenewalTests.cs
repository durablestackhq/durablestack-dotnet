using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DurableStack.Core;
using DurableStack.Core.Abstractions;
using DurableStack.Core.Events;
using DurableStack.Core.Execution;
using DurableStack.Core.Models;
using DurableStack.Core.Options;
using DurableStack.Hosting.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace DurableStack.Tests;

/// <summary>
/// Lease renewal behaviour under failure: lease loss and the local deadline cancel the job,
/// stalled renewals cannot postpone the deadline, transient failures are retried, and every
/// path logs at Warning/Error. Uses a scripted store and fake time, so it is deterministic.
/// </summary>
public sealed class LeaseRenewalTests
{
    // Lease 600 ms -> renewal interval 200 ms, call timeout 100 ms,
    // safety margin max(200, 150) = 200 ms, local deadline 400 ms after the last confirmation.
    private static readonly TimeSpan Lease = TimeSpan.FromMilliseconds(600);

    [Fact]
    public void Default_lease_settings_follow_the_documented_ratios()
    {
        var options = new DurableStackOptions();
        Assert.Equal(TimeSpan.FromSeconds(30), options.LeaseDuration);
        Assert.Equal(TimeSpan.FromSeconds(10), options.GetEffectiveLeaseRenewalInterval());
        Assert.Equal(TimeSpan.FromSeconds(5), options.GetEffectiveLeaseRenewalTimeout());
        Assert.Equal(TimeSpan.FromSeconds(10), options.GetEffectiveLeaseSafetyMargin());
        options.ValidateLeaseSettings();

        var tiny = new DurableStackOptions { LeaseDuration = TimeSpan.FromMilliseconds(300) };
        tiny.ValidateLeaseSettings();
    }

    [Theory]
    [InlineData(30.0, 30.0, null, null)] // interval == lease
    [InlineData(30.0, 10.0, 11.0, null)] // timeout > interval
    [InlineData(30.0, null, null, 30.0)] // margin == lease
    [InlineData(30.0, 16.0, 5.0, 10.0)] // interval + timeout > lease - margin
    [InlineData(30.0, 0.0, null, null)] // zero interval
    [InlineData(30.0, null, null, -1.0)] // negative margin
    public void ValidateLeaseSettings_rejects_inconsistent_timing(double lease, double? interval, double? timeout, double? margin)
    {
        var options = new DurableStackOptions
        {
            LeaseDuration = TimeSpan.FromSeconds(lease),
            LeaseRenewalIntervalSeconds = interval,
            LeaseRenewalTimeoutSeconds = timeout,
            LeaseSafetyMarginSeconds = margin,
        };

        Assert.Throws<ArgumentOutOfRangeException>(() => options.ValidateLeaseSettings());
    }

    [Fact]
    public void AddDurableStack_fails_fast_on_invalid_lease_settings()
    {
        var services = new ServiceCollection();
        Assert.Throws<ArgumentOutOfRangeException>(() => services.AddDurableStack(options =>
        {
            options.LeaseDuration = TimeSpan.FromSeconds(30);
            options.LeaseRenewalInterval = TimeSpan.FromSeconds(40);
        }));
    }

    [Fact]
    public async Task Renewal_that_finds_the_lease_gone_cancels_the_job_immediately()
    {
        var time = new FakeTimeProvider();
        var logger = new ListLogger<LeaseHeartbeatJobRunner>();
        var store = new ScriptedLeaseStore((_, _) => Task.FromResult(false));
        var job = new CancellableJob();
        var runner = new LeaseHeartbeatJobRunner(job, store, Options(), logger, time);

        var runTask = runner.RunAsync(LeasedRun(), CancellationToken.None);
        await AdvanceUntilAsync(time, () => job.CancelledAt is not null || runTask.IsCompleted, TimeSpan.FromMilliseconds(300));

        var ex = await Assert.ThrowsAsync<DurableStackLeaseLostException>(() => runTask);
        Assert.Equal(DurableStackLeaseLossReason.LeaseLost, ex.Reason);
        Assert.Equal(7, ex.FencingToken);
        Assert.Equal(1, store.Calls);
        Assert.True(store.UsedLeaseToken);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("lease lost", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Renewal_failures_cancel_the_job_at_the_local_deadline_before_the_lease_expires()
    {
        var time = new FakeTimeProvider();
        var logger = new ListLogger<LeaseHeartbeatJobRunner>();
        var store = new ScriptedLeaseStore((_, _) => throw new InvalidOperationException("database unavailable"));
        var job = new CancellableJob(time);
        var runner = new LeaseHeartbeatJobRunner(job, store, Options(), logger, time);
        var claimedAt = time.GetTimestamp();

        var runTask = runner.RunAsync(LeasedRun(), CancellationToken.None);
        await AdvanceUntilAsync(time, () => job.CancelledAt is not null, TimeSpan.FromSeconds(2));

        AssertCancelled(job, runTask, store, logger);
        var cancelledAfter = time.GetElapsedTime(claimedAt, job.CancelledAt!.Value);
        Assert.True(cancelledAfter >= TimeSpan.FromMilliseconds(400), $"cancelled too early: {cancelledAfter}");
        Assert.True(cancelledAfter < Lease, $"cancelled after the lease could be reclaimed: {cancelledAfter}");

        var ex = await Assert.ThrowsAsync<DurableStackLeaseLostException>(() => runTask);
        Assert.Equal(DurableStackLeaseLossReason.DeadlineExceeded, ex.Reason);
        Assert.True(store.Calls >= 2, "renewal should have been retried");
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Exception is InvalidOperationException);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("not confirmed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Stalled_renewal_cannot_postpone_the_local_deadline()
    {
        var time = new FakeTimeProvider();
        var logger = new ListLogger<LeaseHeartbeatJobRunner>();
        var never = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // The call ignores its cancellation token and never returns: a hung DB round trip.
        var store = new ScriptedLeaseStore((_, _) => never.Task);
        var job = new CancellableJob(time);
        var runner = new LeaseHeartbeatJobRunner(job, store, Options(), logger, time);
        var claimedAt = time.GetTimestamp();

        var runTask = runner.RunAsync(LeasedRun(), CancellationToken.None);
        await AdvanceUntilAsync(time, () => job.CancelledAt is not null, TimeSpan.FromSeconds(2));

        AssertCancelled(job, runTask, store, logger);
        var cancelledAfter = time.GetElapsedTime(claimedAt, job.CancelledAt!.Value);
        Assert.True(cancelledAfter >= TimeSpan.FromMilliseconds(400), $"cancelled too early: {cancelledAfter}");
        Assert.True(cancelledAfter < Lease, $"cancelled after the lease could be reclaimed: {cancelledAfter}");

        var ex = await Assert.ThrowsAsync<DurableStackLeaseLostException>(() => runTask.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(DurableStackLeaseLossReason.DeadlineExceeded, ex.Reason);
        Assert.True(store.Calls >= 1);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("stalled", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task Transient_renewal_failure_is_retried_and_the_job_keeps_running()
    {
        var time = new FakeTimeProvider();
        var logger = new ListLogger<LeaseHeartbeatJobRunner>();
        var store = new ScriptedLeaseStore((call, _) => call == 1
            ? throw new InvalidOperationException("transient")
            : Task.FromResult(true));
        var job = new CancellableJob(time);
        var runner = new LeaseHeartbeatJobRunner(job, store, Options(), logger, time);

        var runTask = runner.RunAsync(LeasedRun(), CancellationToken.None);

        // Run well past several deadlines; confirmed renewals must keep pushing it out.
        await AdvanceUntilAsync(time, () => false, TimeSpan.FromMilliseconds(1500));
        Assert.Null(job.CancelledAt);
        Assert.True(store.Calls >= 4, $"expected repeated renewals, saw {store.Calls}");

        job.Complete();
        await runTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Exception is InvalidOperationException);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("recovered", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task Same_process_reclaim_cancels_the_earlier_attempt_and_hands_out_new_tokens()
    {
        // Reproduces the incident shape with the in-memory store: one worker process, a lease
        // that lapses while the job is still running, and the same worker reclaiming it.
        var store = new InMemoryJobStore();
        var registry = new DurableStackJobRegistry(new[]
        {
            new DurableJobRegistration { JobName = "migrate", JobType = typeof(RecordingJob), MaxAttempts = 5 },
        });
        var options = new DurableStackOptions
        {
            WorkerName = "single-instance",
            ClaimBatchSize = 10,
            LeaseDuration = TimeSpan.FromMilliseconds(50),
            RetryDelay = TimeSpan.FromSeconds(30),
        };
        options.Eventing.TenantId = "tenant-alpha";
        options.Eventing.ServiceName = "durable-stack-tests";

        var job = new RecordingJob();
        var services = new ServiceCollection();
        services.AddSingleton(job);
        using var provider = services.BuildServiceProvider();
        var logger = new ListLogger<DurableStackProcessor>();

        // No renewal wrapper here: the lease is allowed to lapse so the reclaim happens.
        var runner = new DefaultDurableJobRunner(provider, provider.GetRequiredService<IServiceScopeFactory>(), registry, options);
        var processor = new DurableStackProcessor(store, registry, runner, new NoOpScheduler(), options, Array.Empty<IDurableStackEventSink>(), new DurableStackEventFactory(options), logger);

        var runId = await store.EnqueueAsync("migrate", nameof(RecordingJob), null, DateTimeOffset.UtcNow, 5, CancellationToken.None);
        await processor.ProcessOnceAsync(CancellationToken.None);
        var first = await job.Contexts.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        await Task.Delay(120);
        await processor.ProcessOnceAsync(CancellationToken.None);
        var second = await job.Contexts.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(runId, first.Context.RunId);
        Assert.Equal(runId, second.Context.RunId);
        Assert.Equal(1, first.Context.Attempt);
        Assert.Equal(2, second.Context.Attempt);
        Assert.NotEqual(Guid.Empty, first.Context.LeaseToken);
        Assert.NotEqual(first.Context.LeaseToken, second.Context.LeaseToken);
        Assert.True(second.Context.FencingToken > first.Context.FencingToken);

        // The earlier attempt was cancelled as soon as the same process re-claimed the run.
        Assert.True(first.Token.IsCancellationRequested);
        Assert.False(second.Token.IsCancellationRequested);

        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("reclaimed an expired lease", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("still executing", StringComparison.OrdinalIgnoreCase));

        job.Release.TrySetResult();
        await processor.DrainInFlightRunsAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        var run = await store.GetRunAsync(runId, CancellationToken.None);
        Assert.Equal("succeeded", run!.Status);
        Assert.Equal(2, run.Attempt);
    }

    private static void AssertCancelled(CancellableJob job, Task runTask, ScriptedLeaseStore store, ListLogger<LeaseHeartbeatJobRunner> logger)
    {
        Assert.True(
            job.CancelledAt is not null,
            $"job was not cancelled; runTask={runTask.Status} ({runTask.Exception?.GetBaseException().Message}), renewal calls={store.Calls}, logs=[{string.Join(" | ", logger.Entries.Select(e => $"{e.Level}: {e.Message}"))}]");
    }

    private static DurableStackOptions Options() => new()
    {
        WorkerName = "test-worker",
        LeaseDuration = Lease,
    };

    private static JobRunRecord LeasedRun() => new()
    {
        Id = Guid.NewGuid(),
        JobName = "renewal-test",
        Status = "leased",
        Attempt = 2,
        MaxAttempts = 5,
        LeaseToken = Guid.NewGuid(),
        FencingToken = 7,
    };

    /// <summary>
    /// Advances fake time in small steps, yielding real time between steps so background
    /// loops can register their next timer, until <paramref name="done"/> or the budget runs out.
    /// </summary>
    private static async Task AdvanceUntilAsync(FakeTimeProvider time, Func<bool> done, TimeSpan budget)
    {
        var step = TimeSpan.FromMilliseconds(10);
        for (var elapsed = TimeSpan.Zero; elapsed < budget && !done(); elapsed += step)
        {
            await Task.Delay(2);
            time.Advance(step);
        }

        for (var i = 0; i < 50 && !done(); i++)
        {
            await Task.Delay(2);
        }
    }

    private sealed class CancellableJob : IDurableJobRunner
    {
        private readonly TimeProvider? _time;
        private readonly TaskCompletionSource _complete = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellableJob(TimeProvider? time = null)
        {
            _time = time;
        }

        private long _cancelledAt = -1;

        public long? CancelledAt
        {
            get
            {
                var value = Interlocked.Read(ref _cancelledAt);
                return value < 0 ? null : value;
            }
        }

        public void Complete() => _complete.TrySetResult();

        private void Record() => Interlocked.CompareExchange(ref _cancelledAt, (_time ?? TimeProvider.System).GetTimestamp(), -1);

        public async Task RunAsync(JobRunRecord run, CancellationToken cancellationToken)
        {
            // Not disposed on purpose: cancellation callbacks run in reverse registration
            // order, and disposing this registration from an inline continuation of the
            // WaitAsync below would unregister it before it runs.
            _ = cancellationToken.Register(Record);
            try
            {
                await _complete.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Record();
                throw;
            }
        }
    }

    private sealed class RecordingJob : IDurableJob
    {
        public System.Threading.Channels.Channel<(JobContext Context, CancellationToken Token)> Contexts { get; } =
            System.Threading.Channels.Channel.CreateUnbounded<(JobContext, CancellationToken)>();

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
        {
            await Contexts.Writer.WriteAsync((context, cancellationToken));
            await Release.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class NoOpScheduler : IRecurringJobScheduler
    {
        public Task<int> MaterializeDueRunsAsync(CancellationToken cancellationToken) => Task.FromResult(0);
    }

    internal sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

    internal sealed class ListLogger<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<LogEntry> _entries = new();

        public IReadOnlyList<LogEntry> Entries => _entries.ToArray();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            _entries.Enqueue(new LogEntry(logLevel, formatter(state, exception), exception));
        }
    }

    /// <summary>Store whose token-fenced lease renewal is scripted; everything else is unsupported.</summary>
    private sealed class ScriptedLeaseStore : IDurableJobStore
    {
        private readonly Func<int, CancellationToken, Task<bool>> _renew;
        private int _calls;

        public ScriptedLeaseStore(Func<int, CancellationToken, Task<bool>> renew)
        {
            _renew = renew;
        }

        public int Calls => Volatile.Read(ref _calls);

        public bool UsedLeaseToken { get; private set; }

        public Task<bool> ExtendLeaseAsync(Guid runId, Guid leaseToken, TimeSpan leaseDuration, CancellationToken cancellationToken)
        {
            UsedLeaseToken = true;
            return _renew(Interlocked.Increment(ref _calls), cancellationToken);
        }

        public Task<bool> ExtendLeaseAsync(Guid runId, string workerName, TimeSpan leaseDuration, CancellationToken cancellationToken) => throw new NotSupportedException("worker-name renewal must not be used when a lease token is present");
        public Task<Guid> EnqueueAsync(string jobName, string jobType, string? payloadJson, DateTimeOffset scheduledForUtc, int maxAttempts, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<JobRunRecord>> ClaimDueRunsAsync(string workerName, int batchSize, TimeSpan leaseDuration, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> MarkSucceededAsync(Guid runId, string workerName, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> MarkSucceededAsync(Guid runId, Guid leaseToken, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> CancelRunAsync(Guid runId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> MarkFailedAsync(Guid runId, string workerName, Exception exception, bool retry, DateTimeOffset? retryAtUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> MarkFailedAsync(Guid runId, Guid leaseToken, Exception exception, bool retry, DateTimeOffset? retryAtUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<JobRunRecord?> GetRunAsync(Guid runId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<JobRunRecord>> GetRecentRunsAsync(int take, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<JobRunRecord>> GetRunsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<JobRunRecord>> GetRunsByJobNameAsync(string jobName, int take, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<JobRunRecord>> GetRunsByStatusAsync(string status, int take, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<JobRunRecord>> GetEnqueuedRunsAsync(int take, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<Guid?> TryEnqueueIfNoActiveRunAsync(string jobName, string jobType, string? payloadJson, DateTimeOffset scheduledForUtc, int maxAttempts, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<RecurringJobState>> GetRecurringJobsAsync(bool includeDisabled, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> SetRecurringJobEnabledAsync(string jobName, bool enabled, DateTimeOffset? nextRunAtUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> UpdateRecurringJobScheduleAsync(string jobName, string cronExpression, string timeZone, DateTimeOffset nextRunAtUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> PruneHistoricalRunsAsync(DateTimeOffset completedBeforeUtc, int batchSize, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task UpsertRecurringJobAsync(DurableJobRegistration registration, DateTimeOffset nextRunAtUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<RecurringJobState>> GetDueRecurringJobsAsync(DateTimeOffset nowUtc, int batchSize, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task UpdateRecurringNextRunAsync(string jobName, DateTimeOffset nextRunAtUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> TryMaterializeRecurringRunAsync(RecurringJobState recurring, DurableJobRegistration registration, DateTimeOffset nextRunAtUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> TryLeaseRuntimeCommandReceiptAsync(string commandId, string workerName, TimeSpan leaseDuration, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> MarkRuntimeCommandAcknowledgedAsync(string commandId, string workerName, DateTimeOffset recordedAtUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> MarkRuntimeCommandSucceededAsync(string commandId, string workerName, DateTimeOffset recordedAtUtc, DateTimeOffset completedAtUtc, Guid? runId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> MarkRuntimeCommandFailedAsync(string commandId, string workerName, DateTimeOffset recordedAtUtc, DateTimeOffset completedAtUtc, string? errorCode, string? errorMessage, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<RuntimeCommandReceiptRecord>> GetRuntimeCommandReceiptsAsync(int take, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> MarkRuntimeCommandReceiptUploadedAsync(string commandId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
