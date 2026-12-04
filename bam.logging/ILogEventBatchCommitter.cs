namespace Bam.Logging
{
    /// <summary>
    /// Sends one <see cref="LogEventBatch"/> to wherever a remote logger's events are stored (bam.logging#3). The
    /// interface carries no transport: an HTTP client, a queue or a test double each supply their own.
    /// </summary>
    public interface ILogEventBatchCommitter
    {
        /// <summary>
        /// Sends the batch. Completing normally means the store accepted it. Throwing means it didn't, and the caller may
        /// send the same batch again with the same <see cref="LogEventBatch.BatchId"/>, which the store uses to
        /// acknowledge a batch it already ingested without ingesting it twice.
        /// </summary>
        /// <param name="batch">The batch to send.</param>
        /// <param name="cancellationToken">Cancels the send.</param>
        /// <returns>A task that completes when the store has accepted the batch.</returns>
        Task CommitBatchAsync(LogEventBatch batch, CancellationToken cancellationToken);
    }
}
