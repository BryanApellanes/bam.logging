namespace Bam.Logging
{
    /// <summary>
    /// Settings for a <see cref="RemoteLogger"/>: how events are batched, how many may wait, and how a failed batch is
    /// retried.
    /// </summary>
    public sealed class RemoteLoggerOptions
    {
        /// <summary>The most events in one batch, and the count that sends a batch without waiting. Default 100.</summary>
        public int BatchSize { get; init; } = 100;

        /// <summary>How long events may wait before a smaller batch is sent anyway. Default 2 seconds.</summary>
        public TimeSpan FlushInterval { get; init; } = TimeSpan.FromSeconds(2);

        /// <summary>
        /// The most events that may wait to be sent. When the buffer is full the oldest event is dropped to make room for
        /// the newest. Default 10,000.
        /// </summary>
        public int MaxBufferedEvents { get; init; } = 10000;

        /// <summary>How many times a batch is sent before it is dropped, counting the first send. Default 4.</summary>
        public int MaxAttempts { get; init; } = 4;

        /// <summary>The wait before the first retry; each later retry waits twice as long. Default 500 milliseconds.</summary>
        public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromMilliseconds(500);

        /// <summary>The longest wait between two retries. Default 30 seconds.</summary>
        public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(30);

        /// <summary>
        /// How long disposing may spend sending what is still buffered before it gives up and drops the rest. Default 10
        /// seconds.
        /// </summary>
        public TimeSpan DisposeTimeout { get; init; } = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Throws when a setting is out of range: a batch size or buffer below one, a buffer smaller than a batch, fewer
        /// than one attempt, a flush interval that isn't positive, a negative backoff or dispose timeout, or any time past
        /// <see cref="LongestWait"/>.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">A setting is out of range.</exception>
        public void Validate()
        {
            if (BatchSize < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(BatchSize), BatchSize, "A batch holds at least one event.");
            }
            if (MaxBufferedEvents < BatchSize)
            {
                throw new ArgumentOutOfRangeException(nameof(MaxBufferedEvents), MaxBufferedEvents, "The buffer must hold at least one full batch.");
            }
            if (MaxAttempts < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(MaxAttempts), MaxAttempts, "A batch is sent at least once.");
            }
            if (FlushInterval <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(FlushInterval), FlushInterval, "The flush interval must be positive.");
            }
            if (InitialBackoff < TimeSpan.Zero || MaxBackoff < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(InitialBackoff), InitialBackoff, "A backoff cannot be negative.");
            }
            if (DisposeTimeout < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(DisposeTimeout), DisposeTimeout, "The dispose timeout cannot be negative.");
            }

            // Task.Wait, SemaphoreSlim.WaitAsync and Task.Delay take at most int.MaxValue milliseconds; a longer time would
            // throw there, long after construction, so it is refused here.
            ThrowIfPastLongestWait(FlushInterval, nameof(FlushInterval));
            ThrowIfPastLongestWait(InitialBackoff, nameof(InitialBackoff));
            ThrowIfPastLongestWait(MaxBackoff, nameof(MaxBackoff));
            ThrowIfPastLongestWait(DisposeTimeout, nameof(DisposeTimeout));
        }

        /// <summary>The longest time any setting may be: <see cref="int.MaxValue"/> milliseconds, about 24.8 days.</summary>
        public static TimeSpan LongestWait { get; } = TimeSpan.FromMilliseconds(int.MaxValue);

        private static void ThrowIfPastLongestWait(TimeSpan value, string name)
        {
            if (value > LongestWait)
            {
                throw new ArgumentOutOfRangeException(name, value, $"{name} can be at most {LongestWait} ({int.MaxValue} milliseconds).");
            }
        }
    }
}
