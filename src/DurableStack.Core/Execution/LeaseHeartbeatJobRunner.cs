using System;
using System.Threading;
using System.Threading.Tasks;
using DurableStack.Core.Abstractions;
using DurableStack.Core.Diagnostics;
using DurableStack.Core.Models;
using DurableStack.Core.Options;
using Microsoft.Extensions.Logging;

namespace DurableStack.Core.Execution;

/// <summary>
/// Decorates an <see cref="IDurableJobRunner"/> with lease renewal. While the inner runner
/// executes, a background loop renews the run's lease every
/// <see cref="DurableStackOptions.GetEffectiveLeaseRenewalInterval"/>, fenced on the lease
/// token issued by the claim. The job's cancellation token is cancelled immediately when:
/// <list type="bullet">
/// <item>a renewal finds the run no longer leased under this attempt's token (reclaimed,
/// completed, or cancelled); or</item>
/// <item>no renewal has been confirmed before the local deadline — the start of the last
/// confirmed renewal plus the lease duration minus
/// <see cref="DurableStackOptions.GetEffectiveLeaseSafetyMargin"/>, measured on a monotonic
/// clock. The deadline timer is independent of the renewal calls, so a renewal that hangs
/// cannot keep the job running past its lease.</item>
/// </list>
/// Each renewal call is bounded by <see cref="DurableStackOptions.GetEffectiveLeaseRenewalTimeout"/>;
/// failed or timed-out calls are retried with jittered exponential backoff until the
/// deadline. When the lease is lost and the job stops, <see cref="RunAsync"/> throws
/// <see cref="DurableStackLeaseLostException"/>.
/// </summary>
public sealed class LeaseHeartbeatJobRunner : IDurableJobRunner
{
    private readonly IDurableJobRunner _inner;
    private readonly IDurableJobStore _store;
    private readonly DurableStackOptions _options;
    private readonly ILogger<LeaseHeartbeatJobRunner>? _logger;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Creates a lease renewal wrapper around <paramref name="inner"/> that uses the system clock.
    /// </summary>
    /// <param name="inner">Runner that performs the actual job execution.</param>
    /// <param name="store">Store used to renew the run's lease.</param>
    /// <param name="options">Configuration supplying the lease timing settings.</param>
    /// <param name="logger">Optional logger for renewal failures and lease-loss warnings.</param>
    public LeaseHeartbeatJobRunner(
        IDurableJobRunner inner,
        IDurableJobStore store,
        DurableStackOptions options,
        ILogger<LeaseHeartbeatJobRunner>? logger = null)
        : this(inner, store, options, logger, TimeProvider.System)
    {
    }

    /// <summary>
    /// Creates a lease renewal wrapper around <paramref name="inner"/> using
    /// <paramref name="timeProvider"/> for delays, timeouts, and the monotonic deadline clock.
    /// </summary>
    /// <param name="inner">Runner that performs the actual job execution.</param>
    /// <param name="store">Store used to renew the run's lease.</param>
    /// <param name="options">Configuration supplying the lease timing settings; validated here.</param>
    /// <param name="logger">Optional logger for renewal failures and lease-loss warnings.</param>
    /// <param name="timeProvider">Clock and timer source.</param>
    public LeaseHeartbeatJobRunner(
        IDurableJobRunner inner,
        IDurableJobStore store,
        DurableStackOptions options,
        ILogger<LeaseHeartbeatJobRunner>? logger,
        TimeProvider timeProvider)
    {
        _inner = inner;
        _store = store;
        _options = options;
        _logger = logger;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        options.ValidateLeaseSettings();
    }

    /// <inheritdoc />
    public async Task RunAsync(JobRunRecord run, CancellationToken cancellationToken)
    {
        var session = new LeaseSession(this, run, cancellationToken);
        try
        {
            await session.RunAsync();
        }
        finally
        {
            session.Dispose();
        }
    }

    private sealed class LeaseSession : IDisposable
    {
        private readonly LeaseHeartbeatJobRunner _owner;
        private readonly JobRunRecord _run;
        private readonly CancellationToken _hostToken;
        private readonly TimeSpan _leaseDuration;
        private readonly TimeSpan _interval;
        private readonly TimeSpan _callTimeout;
        private readonly TimeSpan _deadlineBudget;
        private readonly CancellationTokenSource _executionCts;
        private readonly CancellationTokenSource _stopCts;
        private readonly CancellationTokenSource _deadlineCts;
        private readonly object _deadlineGate = new();
        private int _lossReason = -1;

        public LeaseSession(LeaseHeartbeatJobRunner owner, JobRunRecord run, CancellationToken hostToken)
        {
            _owner = owner;
            _run = run;
            _hostToken = hostToken;
            _leaseDuration = owner._options.LeaseDuration;
            _interval = owner._options.GetEffectiveLeaseRenewalInterval();
            _callTimeout = owner._options.GetEffectiveLeaseRenewalTimeout();
            _deadlineBudget = _leaseDuration - owner._options.GetEffectiveLeaseSafetyMargin();

            // The job runs on a token that is cancelled by host shutdown, by a renewal that
            // finds the lease gone, or by the local deadline — whichever comes first.
            _executionCts = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
            _stopCts = CancellationTokenSource.CreateLinkedTokenSource(hostToken);

            // The local deadline is anchored at the monotonic timestamp taken just before the
            // claim call was issued (falling back to now when the record carries none), so
            // time spent between the claim and the start of this job counts against the
            // lease. It is a timer of its own, so a renewal call that never returns cannot
            // postpone it.
            var anchor = run.ClaimIssuedTimestamp ?? owner._timeProvider.GetTimestamp();
            var remaining = _deadlineBudget - owner._timeProvider.GetElapsedTime(anchor);
            _deadlineCts = new CancellationTokenSource(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, owner._timeProvider);
            _deadlineCts.Token.Register(static state => ((LeaseSession)state!).OnLocalDeadline(), this);
        }

        private Guid? LeaseToken => _run.LeaseToken;

        public LeaseLost? Loss => _lossReason < 0 ? null : new LeaseLost((DurableStackLeaseLossReason)_lossReason);

        public async Task RunAsync()
        {
            if (LeaseToken is null)
            {
                _owner._logger?.LogWarning(
                    "DurableStack run has no lease token (custom store without token support?); renewing by worker name, which cannot detect a reclaim by this same worker. RunId={RunId} JobName={JobName} Attempt={Attempt}",
                    _run.Id,
                    _run.JobName,
                    _run.Attempt);
            }

            var renewalTask = Task.Run(RenewLoopAsync, CancellationToken.None);
            try
            {
                await _owner._inner.RunAsync(_run, _executionCts.Token);
            }
            catch (Exception ex) when (Loss is { } loss && !_hostToken.IsCancellationRequested)
            {
                throw new DurableStackLeaseLostException(_run.Id, _run.Attempt, _run.FencingToken, loss.Reason, ex);
            }
            finally
            {
                _stopCts.Cancel();
                await renewalTask;
            }
        }

        private async Task RenewLoopAsync()
        {
            // This loop must never fault: it is awaited in RunAsync's finally, and an
            // exception there would replace the job's own outcome.
            var stopToken = _stopCts.Token;
            try
            {
                while (!stopToken.IsCancellationRequested && Loss is null)
                {
                    await Task.Delay(_interval, _owner._timeProvider, stopToken);
                    if (!await RenewWithRetryAsync(stopToken))
                    {
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _owner._logger?.LogError(
                    ex,
                    "DurableStack lease renewal loop failed unexpectedly; the local deadline still applies. RunId={RunId} JobName={JobName} Attempt={Attempt} FencingToken={FencingToken}",
                    _run.Id,
                    _run.JobName,
                    _run.Attempt,
                    _run.FencingToken);
            }
        }

        /// <summary>Returns false when the loop should stop (lease lost or stopping).</summary>
        private async Task<bool> RenewWithRetryAsync(CancellationToken stopToken)
        {
            var failures = 0;
            while (true)
            {
                if (stopToken.IsCancellationRequested || Loss is not null)
                {
                    return false;
                }

                var startedAt = _owner._timeProvider.GetTimestamp();
                using var callCts = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
                Task<bool>? call = null;
                try
                {
                    call = LeaseToken is { } token
                        ? _owner._store.ExtendLeaseAsync(_run.Id, token, _leaseDuration, callCts.Token)
                        : _owner._store.ExtendLeaseAsync(_run.Id, _owner._options.WorkerName, _leaseDuration, callCts.Token);
                    var extended = await call.WaitAsync(_callTimeout, _owner._timeProvider, stopToken);

                    if (!extended)
                    {
                        SignalLoss(DurableStackLeaseLossReason.LeaseLost);
                        return false;
                    }

                    ConfirmRenewal(startedAt);
                    DurableStackTelemetry.LeaseExtensions.Add(1);
                    if (failures > 0)
                    {
                        _owner._logger?.LogInformation(
                            "DurableStack lease renewal recovered after {Failures} failed attempt(s). RunId={RunId} JobName={JobName} Attempt={Attempt} FencingToken={FencingToken}",
                            failures,
                            _run.Id,
                            _run.JobName,
                            _run.Attempt,
                            _run.FencingToken);
                    }

                    return true;
                }
                catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
                {
                    return false;
                }
                catch (TimeoutException)
                {
                    failures++;
                    DurableStackTelemetry.LeaseRenewalFailures.Add(1);
                    _owner._logger?.LogWarning(
                        "DurableStack lease renewal stalled: no response within {Timeout}; retrying. Failures={Failures} RunId={RunId} JobName={JobName} Attempt={Attempt} FencingToken={FencingToken}",
                        _callTimeout,
                        failures,
                        _run.Id,
                        _run.JobName,
                        _run.Attempt,
                        _run.FencingToken);
                }
                catch (Exception ex)
                {
                    failures++;
                    DurableStackTelemetry.LeaseRenewalFailures.Add(1);
                    _owner._logger?.LogWarning(
                        ex,
                        "DurableStack lease renewal failed; retrying. Failures={Failures} RunId={RunId} JobName={JobName} Attempt={Attempt} FencingToken={FencingToken}",
                        failures,
                        _run.Id,
                        _run.JobName,
                        _run.Attempt,
                        _run.FencingToken);
                }
                finally
                {
                    if (call is { IsCompleted: false })
                    {
                        // Abandon the stalled call: ask the store to stop and observe any
                        // late exception so it does not surface as unobserved.
                        callCts.Cancel();
                        _ = call.ContinueWith(
                            static t => _ = t.Exception,
                            CancellationToken.None,
                            TaskContinuationOptions.ExecuteSynchronously,
                            TaskScheduler.Default);
                    }
                }

                await Task.Delay(ComputeRetryDelay(failures), _owner._timeProvider, stopToken);
            }
        }

        private TimeSpan ComputeRetryDelay(int failures)
        {
            // Exponential backoff from a tenth of the renewal interval, capped at half the
            // interval, with ±20% jitter. Retries continue until the local deadline fires.
            var baseMs = Math.Max(1, _interval.TotalMilliseconds / 10);
            var capMs = Math.Max(baseMs, _interval.TotalMilliseconds / 2);
            var delayMs = Math.Min(capMs, baseMs * Math.Pow(2, Math.Min(failures - 1, 16)));
            var jitter = 1 + ((Random.Shared.NextDouble() * 2 - 1) * 0.2);
            return TimeSpan.FromMilliseconds(Math.Max(1, delayMs * jitter));
        }

        private void ConfirmRenewal(long renewalStartedAt)
        {
            // The store extended the lease to (its now + lease) at some point after
            // renewalStartedAt, so measuring from the start is conservative.
            var remaining = _deadlineBudget - _owner._timeProvider.GetElapsedTime(renewalStartedAt);
            lock (_deadlineGate)
            {
                if (remaining > TimeSpan.Zero && !_deadlineCts.IsCancellationRequested)
                {
                    _deadlineCts.CancelAfter(remaining);
                }
            }
        }

        private void OnLocalDeadline()
        {
            if (_stopCts.IsCancellationRequested)
            {
                return;
            }

            SignalLoss(DurableStackLeaseLossReason.DeadlineExceeded);
        }

        private void SignalLoss(DurableStackLeaseLossReason reason)
        {
            if (Interlocked.CompareExchange(ref _lossReason, (int)reason, -1) != -1)
            {
                return;
            }

            DurableStackTelemetry.LeasesLost.Add(1);
            if (reason == DurableStackLeaseLossReason.LeaseLost)
            {
                _owner._logger?.LogError(
                    "DurableStack lease lost: the run is no longer leased under this attempt's token (reclaimed, completed, or cancelled); cancelling the local execution. RunId={RunId} JobName={JobName} Attempt={Attempt} FencingToken={FencingToken}",
                    _run.Id,
                    _run.JobName,
                    _run.Attempt,
                    _run.FencingToken);
            }
            else
            {
                _owner._logger?.LogError(
                    "DurableStack lease renewal not confirmed within {Deadline} (lease {LeaseDuration} minus safety margin); cancelling the local execution before the lease can be reclaimed. RunId={RunId} JobName={JobName} Attempt={Attempt} FencingToken={FencingToken}",
                    _deadlineBudget,
                    _leaseDuration,
                    _run.Id,
                    _run.JobName,
                    _run.Attempt,
                    _run.FencingToken);
            }

            try
            {
                _executionCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (AggregateException ex)
            {
                _owner._logger?.LogWarning(ex, "DurableStack job cancellation callback threw. RunId={RunId}", _run.Id);
            }
        }

        public void Dispose()
        {
            lock (_deadlineGate)
            {
                _deadlineCts.Dispose();
            }

            _stopCts.Dispose();
            _executionCts.Dispose();
        }
    }

    private readonly record struct LeaseLost(DurableStackLeaseLossReason Reason);
}
