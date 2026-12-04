namespace Bam.Logging
{
    /// <summary>Describes a batch a <see cref="RemoteLogger"/> gave up on after its last attempt.</summary>
    public sealed class LogEventBatchDroppedEventArgs : EventArgs
    {
        /// <summary>Creates the arguments.</summary>
        /// <param name="batch">The batch that was dropped.</param>
        /// <param name="attempts">How many times it was sent.</param>
        /// <param name="lastException">The failure of the last attempt.</param>
        public LogEventBatchDroppedEventArgs(LogEventBatch batch, int attempts, Exception lastException)
        {
            Batch = batch;
            Attempts = attempts;
            LastException = lastException;
        }

        /// <summary>Gets the batch that was dropped.</summary>
        public LogEventBatch Batch { get; }

        /// <summary>Gets how many times the batch was sent.</summary>
        public int Attempts { get; }

        /// <summary>Gets the failure of the last attempt.</summary>
        public Exception LastException { get; }
    }
}
