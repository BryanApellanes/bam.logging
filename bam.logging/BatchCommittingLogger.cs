namespace Bam.Logging
{
    /// <summary>
    /// A <see cref="RemoteLogger"/> whose transport is an <see cref="ILogEventBatchCommitter"/>, for when the sending
    /// side is composed in rather than written as a subclass.
    /// </summary>
    public sealed class BatchCommittingLogger : RemoteLogger
    {
        private readonly ILogEventBatchCommitter _committer;

        /// <summary>Creates the logger.</summary>
        /// <param name="committer">Sends each batch.</param>
        /// <param name="options">The settings; null takes the defaults.</param>
        /// <exception cref="ArgumentNullException"><paramref name="committer"/> is null.</exception>
        public BatchCommittingLogger(ILogEventBatchCommitter committer, RemoteLoggerOptions? options = null)
            : base(options)
        {
            _committer = committer ?? throw new ArgumentNullException(nameof(committer));
        }

        /// <inheritdoc />
        protected override Task CommitBatchAsync(LogEventBatch batch, CancellationToken cancellationToken)
        {
            return _committer.CommitBatchAsync(batch, cancellationToken);
        }
    }
}
