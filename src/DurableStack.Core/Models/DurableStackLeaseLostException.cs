using System;

namespace DurableStack.Core;

/// <summary>
/// Why an execution stopped owning its lease.
/// </summary>
public enum DurableStackLeaseLossReason
{
    /// <summary>
    /// A renewal reached the store and found the run no longer leased under this attempt's
    /// lease token: it was reclaimed by a newer attempt, completed, or cancelled.
    /// </summary>
    LeaseLost = 0,

    /// <summary>
    /// No renewal was confirmed before the local deadline (last confirmed renewal plus the
    /// lease duration minus the safety margin), for example because renewal calls failed
    /// or stalled. The attempt was cancelled before another worker could reclaim the run.
    /// </summary>
    DeadlineExceeded = 1,
}

/// <summary>
/// Thrown by the lease renewal runner when an execution was cancelled because it lost (or
/// could no longer prove it held) its lease. Derives from <see cref="OperationCanceledException"/>
/// so code that already handles cancellation keeps working. The processor does not record an
/// outcome for such an attempt; the run is left to whichever attempt holds the lease now.
/// </summary>
public sealed class DurableStackLeaseLostException : OperationCanceledException
{
    /// <summary>
    /// Creates the exception for the given run and attempt.
    /// </summary>
    public DurableStackLeaseLostException(
        Guid runId,
        int attempt,
        long fencingToken,
        DurableStackLeaseLossReason reason,
        Exception? innerException = null)
        : base(
            $"DurableStack lease lost ({reason}) for run {runId}, attempt {attempt}, fencing token {fencingToken}; the execution was cancelled.",
            innerException)
    {
        RunId = runId;
        Attempt = attempt;
        FencingToken = fencingToken;
        Reason = reason;
    }

    /// <summary>Id of the run whose lease was lost.</summary>
    public Guid RunId { get; }

    /// <summary>Attempt number that lost the lease.</summary>
    public int Attempt { get; }

    /// <summary>Fencing token held by the attempt that lost the lease.</summary>
    public long FencingToken { get; }

    /// <summary>Why the lease was considered lost.</summary>
    public DurableStackLeaseLossReason Reason { get; }
}
