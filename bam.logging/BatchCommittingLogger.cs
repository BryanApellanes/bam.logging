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
            : base(OptionsFor(committer, options))
        {
            _committer = committer;
        }

        // Checked before the base constructor runs, so a null committer doesn't leave a commit thread behind.
        private static RemoteLoggerOptions? OptionsFor(ILogEventBatchCommitter committer, RemoteLoggerOptions? options)
        {
            ArgumentNullException.ThrowIfNull(committer);
            return options;
        }

        /// <inheritdoc />
        protected override Task CommitBatchAsync(LogEventBatch batch, CancellationToken cancellationToken)
        {
            return _committer.CommitBatchAsync(batch, cancellationToken);
        }
    }
}
