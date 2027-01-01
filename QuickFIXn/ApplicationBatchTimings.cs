namespace QuickFix;

/// <summary>
/// Monotonic Stopwatch timestamps delimiting a successfully submitted application batch.
/// Differences divided by Stopwatch.Frequency give elapsed seconds. These measure local
/// preparation, persistence, and transport submission, not counterparty receipt or execution.
/// All fields are zero when no messages were submitted.
/// </summary>
/// <param name="Started">Entry to the batch operation.</param>
/// <param name="LockAcquired">Acquisition of the outgoing session lock.</param>
/// <param name="Prepared">Completion of callbacks and serialization.</param>
/// <param name="Persisted">Successful return from the store operation.</param>
/// <param name="Submitted">Completion of transport submission for the accepted messages.</param>
public readonly record struct ApplicationBatchTimings(
    long Started, long LockAcquired, long Prepared, long Persisted, long Submitted);
