using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DurableStack.Core.Abstractions;
using DurableStack.Core.Diagnostics;
using DurableStack.Core.Events;
using DurableStack.Core.Models;
using DurableStack.Core.Options;
using Microsoft.Extensions.Logging;

namespace DurableStack.Core.Execution;

/// <summary>
/// The polling engine of the job system. Each cycle prunes runs past the retention window
/// (when a sweep is due), materializes pending runs for due recurring schedules, claims due
/// runs from the store under a lease — capped by <c>MaxConcurrentRuns</c> — and executes
/// them fire-and-forget while tracking the in-flight tasks. Completion writes are fenced to
/// the lease owner: if the lease was reclaimed while this worker executed, the outcome is
/// discarded and no completion event is published. Event sink failures are logged and never
/// affect run state.
/// </summary>
public sealed class DurableStackProcessor : IDurableStackProcessor, IInFlightRunDrainer
{
    private readonly IDurableJobStore _store;
    private readonly IDurableJobRegistry _registry;
    private readonly IDurableJobRunner _runner;
    private readonly IRecurringJobScheduler _recurringScheduler;
    private readonly DurableStackOptions _options;
    private readonly IReadOnlyList<IDurableStackEventSink> _eventSinks;
    private readonly DurableStackEventFactory _eventFactory;
    private readonly ILogger<DurableStackProcessor>? _logger;
    private readonly object _retentionGate = new();
    private readonly object _inFlightGate = new();
    private readonly HashSet<Task> _inFlightRuns = new();
    private readonly ConcurrentDictionary<Guid, LocalExecution> _localExecutions = new();
    private readonly TimeProvider _timeProvider;
    private DateTimeOffset _nextRetentionSweepAtUtc = DateTimeOffset.MinValue;

    /// <summary>
    /// Creates a processor wired to the given store, registry, runner, and scheduler.
    /// </summary>
    /// <param name="store">Store that runs are claimed from and completion outcomes are written to.</param>
    /// <param name="registry">Registry consulted for per-job retry behavior.</param>
    /// <param name="runner">Runner that executes each claimed run (typically wrapped by <see cref="LeaseHeartbeatJobRunner"/>).</param>
    /// <param name="recurringScheduler">Scheduler that materializes due recurring runs at the start of each cycle.</param>
    /// <param name="options">Configuration for polling, leasing, concurrency, retries, and retention.</param>
    /// <param name="eventSinks">Sinks that receive lifecycle events; failures are isolated per sink.</param>
    /// <param name="eventFactory">Factory that stamps common fields onto emitted events.</param>
    /// <param name="logger">Optional logger for execution and fencing diagnostics.</param>
    public DurableStackProcessor(
        IDurableJobStore store,
        IDurableJobRegistry registry,
        IDurableJobRunner runner,
        IRecurringJobScheduler recurringScheduler,
        DurableStackOptions options,
        IEnumerable<IDurableStackEventSink> eventSinks,
        DurableStackEventFactory eventFactory,
        ILogger<DurableStackProcessor>? logger = null)
        : this(store, registry, runner, recurringScheduler, options, eventSinks, eventFactory, logger, TimeProvider.System)
    {
    }

    /// <summary>
    /// Creates a processor that reads the monotonic clock used to anchor local lease deadlines
    /// from <paramref name="timeProvider"/>. It must be the same provider the lease renewal
    /// runner uses.
    /// </summary>
    /// <param name="store">Store that runs are claimed from and completion outcomes are written to.</param>
    /// <param name="registry">Registry consulted for per-job retry behavior.</param>
    /// <param name="runner">Runner that executes each claimed run (typically wrapped by <see cref="LeaseHeartbeatJobRunner"/>).</param>
    /// <param name="recurringScheduler">Scheduler that materializes due recurring runs at the start of each cycle.</param>
    /// <param name="options">Configuration for polling, leasing, concurrency, retries, and retention.</param>
    /// <param name="eventSinks">Sinks that receive lifecycle events; failures are isolated per sink.</param>
    /// <param name="eventFactory">Factory that stamps common fields onto emitted events.</param>
    /// <param name="logger">Optional logger for execution and fencing diagnostics.</param>
    /// <param name="timeProvider">Monotonic clock used to timestamp claim calls.</param>
    public DurableStackProcessor(
        IDurableJobStore store,
        IDurableJobRegistry registry,
        IDurableJobRunner runner,
        IRecurringJobScheduler recurringScheduler,
        DurableStackOptions options,
        IEnumerable<IDurableStackEventSink> eventSinks,
        DurableStackEventFactory eventFactory,
        ILogger<DurableStackProcessor>? logger,
        TimeProvider timeProvider)
    {
        _store = store;
        _registry = registry;
        _runner = runner;
        _recurringScheduler = recurringScheduler;
        _options = options;
        _eventSinks = eventSinks.ToList();
        _eventFactory = eventFactory;
        _logger = logger;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <inheritdoc />
    public async Task<int> ProcessOnceAsync(CancellationToken cancellationToken)
    {
        DurableStackTelemetry.WorkerPolls.Add(1);

        await PruneHistoricalRunsIfDueAsync(cancellationToken);

        var materialized = await _recurringScheduler.MaterializeDueRunsAsync(cancellationToken);
        if (materialized > 0)
        {
            DurableStackTelemetry.RecurringRunsMaterialized.Add(materialized);
        }

        var availableExecutionSlots = GetAvailableExecutionSlots();
        if (availableExecutionSlots <= 0)
        {
            return 0;
        }

        var claimCount = Math.Max(1, Math.Min(_options.ClaimBatchSize, availableExecutionSlots));

        // Anchor for the local lease deadline: taken before the claim is issued, so it is
        // never later than the moment the store granted the lease.
        var claimIssuedTimestamp = _timeProvider.GetTimestamp();

        var claimed = await _store.ClaimDueRunsAsync(
            _options.WorkerName,
            claimCount,
            _options.LeaseDuration,
            cancellationToken);

        if (claimed.Count > 0)
        {
            DurableStackTelemetry.JobsClaimed.Add(claimed.Count);
        }

        foreach (var run in claimed)
        {
            run.ClaimIssuedTimestamp = claimIssuedTimestamp;

            if (run.ReclaimedExpiredLease)
            {
                DurableStackTelemetry.LeasesReclaimed.Add(1);
                _logger?.LogWarning(
                    "DurableStack reclaimed an expired lease: the previous attempt did not renew in time. Attempt {PreviousAttempt} -> {Attempt}. RunId={RunId} JobName={JobName} FencingToken={FencingToken}",
                    run.Attempt - 1,
                    run.Attempt,
                    run.Id,
                    run.JobName,
                    run.FencingToken);
            }

            await PublishEventAsync(
                _eventFactory.Create(DurableStackEventTypes.JobClaimed, run),
                cancellationToken);

            var execution = new LocalExecution(run, cancellationToken);
            _localExecutions.AddOrUpdate(
                run.Id,
                execution,
                (_, previous) =>
                {
                    // This worker claimed a run it is still executing: the earlier attempt's
                    // lease lapsed. Its own renewal loop will notice the new lease token, but
                    // stop it now rather than wait for the next renewal.
                    _logger?.LogError(
                        "DurableStack claimed a run that an earlier attempt is still executing in this process; cancelling the earlier attempt. RunId={RunId} JobName={JobName} PreviousAttempt={PreviousAttempt} PreviousFencingToken={PreviousFencingToken} Attempt={Attempt} FencingToken={FencingToken}",
                        run.Id,
                        run.JobName,
                        previous.Run.Attempt,
                        previous.Run.FencingToken,
                        run.Attempt,
                        run.FencingToken);
                    previous.CancelSuperseded();
                    return execution;
                });

            TrackInFlightRun(ExecuteRunSafelyAsync(execution, cancellationToken));
        }

        return claimed.Count;
    }

    private int GetAvailableExecutionSlots()
    {
        lock (_inFlightGate)
        {
            _ = _inFlightRuns.RemoveWhere(task => task.IsCompleted);
            return Math.Max(0, _options.MaxConcurrentRuns - _inFlightRuns.Count);
        }
    }

    private void TrackInFlightRun(Task task)
    {
        lock (_inFlightGate)
        {
            _inFlightRuns.Add(task);
        }

        _ = task.ContinueWith(
            completedTask =>
            {
                _ = completedTask.Exception;
                lock (_inFlightGate)
                {
                    _inFlightRuns.Remove(completedTask);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <inheritdoc />
    public async Task DrainInFlightRunsAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            Task[] snapshot;
            lock (_inFlightGate)
            {
                _ = _inFlightRuns.RemoveWhere(task => task.IsCompleted);
                if (_inFlightRuns.Count == 0)
                {
                    return;
                }

                snapshot = _inFlightRuns.ToArray();
            }

            await Task.WhenAll(snapshot).WaitAsync(cancellationToken);
        }
    }

    private async Task ExecuteRunSafelyAsync(LocalExecution execution, CancellationToken cancellationToken)
    {
        var run = execution.Run;
        try
        {
            await ExecuteRunAsync(run, execution.Token, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "DurableStack run execution wrapper failure. RunId={RunId} JobName={JobName}", run.Id, run.JobName);
        }
        finally
        {
            _ = _localExecutions.TryRemove(new KeyValuePair<Guid, LocalExecution>(run.Id, execution));
            execution.Dispose();
        }
    }

    private Task<bool> MarkSucceededAsync(JobRunRecord run, CancellationToken cancellationToken)
    {
        return run.LeaseToken is { } token
            ? _store.MarkSucceededAsync(run.Id, token, cancellationToken)
            : _store.MarkSucceededAsync(run.Id, _options.WorkerName, cancellationToken);
    }

    private Task<bool> MarkFailedAsync(JobRunRecord run, Exception exception, bool retry, DateTimeOffset? retryAtUtc, CancellationToken cancellationToken)
    {
        return run.LeaseToken is { } token
            ? _store.MarkFailedAsync(run.Id, token, exception, retry, retryAtUtc, cancellationToken)
            : _store.MarkFailedAsync(run.Id, _options.WorkerName, exception, retry, retryAtUtc, cancellationToken);
    }

    private async Task PruneHistoricalRunsIfDueAsync(CancellationToken cancellationToken)
    {
        if (!_options.Retention.Enabled)
        {
            return;
        }

        var nowUtc = DateTimeOffset.UtcNow;
        var shouldSweep = false;
        var sweepInterval = _options.Retention.GetEffectiveSweepInterval();

        lock (_retentionGate)
        {
            if (nowUtc >= _nextRetentionSweepAtUtc)
            {
                _nextRetentionSweepAtUtc = nowUtc.Add(sweepInterval);
                shouldSweep = true;
            }
        }

        if (!shouldSweep)
        {
            return;
        }

        var retentionWindow = _options.Retention.GetEffectiveRunRetention(_options.StorageProvider);
        var completedBeforeUtc = nowUtc.Subtract(retentionWindow);
        var batchSize = _options.Retention.GetEffectiveDeleteBatchSize();

        await _store.PruneHistoricalRunsAsync(completedBeforeUtc, batchSize, cancellationToken);
    }

    private async Task ExecuteRunAsync(JobRunRecord run, CancellationToken executionToken, CancellationToken cancellationToken)
    {
        using var activity = DurableStackTelemetry.ActivitySource.StartActivity("durablestack.job.execute");
        activity?.SetTag("durablestack.run_id", run.Id);
        activity?.SetTag("durablestack.job_name", run.JobName);
        activity?.SetTag("durablestack.attempt", run.Attempt);
        activity?.SetTag("durablestack.fencing_token", run.FencingToken);
        activity?.SetTag("durablestack.worker_name", _options.WorkerName);

        try
        {
            var startedAt = DateTimeOffset.UtcNow;

            await PublishEventAsync(
                _eventFactory.Create(DurableStackEventTypes.JobStarted, run),
                cancellationToken);
            DurableStackTelemetry.JobsStarted.Add(1);

            await _runner.RunAsync(run, executionToken);
            var recorded = await MarkSucceededAsync(run, cancellationToken);
            DurableStackTelemetry.JobsSucceeded.Add(1);

            if (!recorded)
            {
                // Fenced out: the lease was reclaimed or the run was cancelled while this
                // worker was executing. The current owner's state is authoritative, so no
                // success event is emitted for this (duplicate) execution.
                _logger?.LogWarning(
                    "DurableStack run completed but this attempt no longer held its lease; the outcome was discarded. RunId={RunId} JobName={JobName} Attempt={Attempt} FencingToken={FencingToken}",
                    run.Id,
                    run.JobName,
                    run.Attempt,
                    run.FencingToken);
                return;
            }

            var duration = DateTimeOffset.UtcNow - startedAt;

            await PublishEventAsync(
                _eventFactory.Create(
                    DurableStackEventTypes.JobSucceeded,
                    run,
                    durationMs: duration.TotalMilliseconds),
                cancellationToken);
        }
        catch (DurableStackLeaseLostException ex) when (!cancellationToken.IsCancellationRequested)
        {
            // The attempt was stopped because it lost (or could not prove) its lease. Record
            // nothing: the run belongs to whichever attempt holds the lease now, or it will
            // be reclaimed once the lease expires.
            _logger?.LogWarning(
                "DurableStack attempt stopped after losing its lease ({Reason}); no outcome was recorded. RunId={RunId} JobName={JobName} Attempt={Attempt} FencingToken={FencingToken}",
                ex.Reason,
                run.Id,
                run.JobName,
                run.Attempt,
                run.FencingToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Worker shutdown, not a job failure: leave the run leased so another worker
            // reclaims it after lease expiry instead of recording a spurious failed attempt
            // (writing with the cancelled token would fail anyway on database stores).
            _logger?.LogInformation(
                "DurableStack run interrupted by worker shutdown; it will be reclaimed after its lease expires. RunId={RunId} JobName={JobName} Attempt={Attempt}",
                run.Id,
                run.JobName,
                run.Attempt);
            throw;
        }
        catch (Exception ex)
        {
            var failedAt = DateTimeOffset.UtcNow;
            var shouldRetry = run.Attempt < run.MaxAttempts;
            DateTimeOffset? retryAt = shouldRetry ? DateTimeOffset.UtcNow.Add(CalculateRetryDelay(run)) : null;
            var recorded = await MarkFailedAsync(run, ex, shouldRetry, retryAt, cancellationToken);
            DurableStackTelemetry.JobsFailed.Add(1);

            if (!recorded)
            {
                // Fenced out: the lease was reclaimed or the run was cancelled. Do not
                // publish failure/retry events — the current owner's outcome is authoritative,
                // and a stale retry event here would corrupt the run's timeline.
                _logger?.LogWarning(
                    ex,
                    "DurableStack run failed but this attempt no longer held its lease; the failure was discarded. RunId={RunId} JobName={JobName} Attempt={Attempt} FencingToken={FencingToken}",
                    run.Id,
                    run.JobName,
                    run.Attempt,
                    run.FencingToken);
                return;
            }

            await PublishEventAsync(
                _eventFactory.Create(
                    DurableStackEventTypes.JobFailed,
                    run,
                    errorType: ex.GetType().FullName,
                    errorMessage: ex.Message,
                    errorDetail: ex.ToString(),
                    retryAtUtc: retryAt,
                    durationMs: (failedAt - (run.StartedAtUtc ?? failedAt)).TotalMilliseconds),
                cancellationToken);

            if (shouldRetry)
            {
                DurableStackTelemetry.JobsRetried.Add(1);
                await PublishEventAsync(
                    _eventFactory.Create(
                        DurableStackEventTypes.JobRetried,
                        run,
                        retryAtUtc: retryAt,
                        errorType: ex.GetType().FullName),
                    cancellationToken);

                await PublishEventAsync(
                    _eventFactory.Create(
                        DurableStackEventTypes.RetryScheduled,
                        run,
                        retryAt?.ToString("O"),
                        retryAtUtc: retryAt,
                        errorType: ex.GetType().FullName),
                    cancellationToken);
            }
        }
    }

    private TimeSpan CalculateRetryDelay(JobRunRecord run)
    {
        var registration = _registry.FindByName(run.JobName);
        var behavior = registration?.RetryBehavior ?? RetryBehavior.FixedDelay;
        var baseDelay = registration?.RetryInitialDelaySeconds is > 0
            ? TimeSpan.FromSeconds(registration.RetryInitialDelaySeconds.Value)
            : _options.RetryDelay;

        var delay = behavior == RetryBehavior.Backoff
            ? TimeSpan.FromMilliseconds(baseDelay.TotalMilliseconds * Math.Pow(2, Math.Max(0, run.Attempt - 1)))
            : baseDelay;

        if (_options.RetryJitterEnabled)
        {
            var ratio = Math.Clamp(_options.RetryJitterRatio, 0, 1);
            var factor = 1 + ((Random.Shared.NextDouble() * 2 - 1) * ratio);
            delay = TimeSpan.FromMilliseconds(Math.Max(0, delay.TotalMilliseconds * factor));
        }

        if (_options.RetryMaxDelay > TimeSpan.Zero && delay > _options.RetryMaxDelay)
        {
            delay = _options.RetryMaxDelay;
        }

        return delay;
    }

    private async Task PublishEventAsync(DurableStackEvent @event, CancellationToken cancellationToken)
    {
        // Sink failures must never influence run state: a sink that throws after
        // MarkSucceededAsync would otherwise flip a completed run back to failed/retry.
        foreach (var sink in _eventSinks)
        {
            try
            {
                await sink.PublishAsync(@event, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger?.LogError(
                    ex,
                    "DurableStack event sink threw; the event is dropped for this sink. SinkType={SinkType} EventType={EventType} RunId={RunId}",
                    sink.GetType().FullName,
                    @event.EventType,
                    @event.RunId);
            }
        }
    }

    private sealed class LocalExecution : IDisposable
    {
        private readonly CancellationTokenSource _cts;

        public LocalExecution(JobRunRecord run, CancellationToken hostToken)
        {
            Run = run;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
        }

        public JobRunRecord Run { get; }

        public CancellationToken Token => _cts.Token;

        public void CancelSuperseded()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (AggregateException)
            {
            }
        }

        public void Dispose()
        {
            _cts.Dispose();
        }
    }
}
