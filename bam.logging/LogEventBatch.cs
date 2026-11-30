namespace Bam.Logging
{
    /// <summary>
    /// A batch of log events forwarded to a remote store in one call, with the context its client sets once for the
    /// whole batch (bam.logging#3, lumberjack design F3).
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is a wire contract, so the store treats every field as the client's claim: the verified caller, its
    /// address and the receipt time come from the server, never from here. A batch read from the wire has an empty
    /// <see cref="BatchId"/> when the client sent none (the store refuses it), and its <see cref="Events"/> may hold
    /// null elements, which the store must skip or refuse.
    /// </para>
    /// <para>
    /// The string and array properties are never null, even after deserialization: their setters turn null into an
    /// empty value.
    /// </para>
    /// </remarks>
    [Serializable]
    public class LogEventBatch
    {
        private string _batchId = string.Empty;
        private string _applicationName = string.Empty;
        private string _machineName = string.Empty;
        private LogEvent[] _events = Array.Empty<LogEvent>();

        /// <summary>
        /// Creates a batch for a client to send, with a new <see cref="BatchId"/> from <see cref="NewBatchId"/>.
        /// </summary>
        /// <param name="applicationName">The application whose events these are.</param>
        /// <param name="applicationVersion">That application's version; clients use <c>ProcessInfo.ApplicationVersion</c>.</param>
        /// <param name="machineName">The machine the events were logged on.</param>
        /// <param name="events">The events, in the order they were logged.</param>
        /// <returns>The batch.</returns>
        public static LogEventBatch Create(string applicationName, string? applicationVersion, string machineName, LogEvent[] events)
        {
            return new LogEventBatch
            {
                BatchId = NewBatchId(),
                ApplicationName = applicationName,
                ApplicationVersion = applicationVersion,
                MachineName = machineName,
                Events = events
            };
        }

        /// <summary>
        /// Returns a new batch id: a <see cref="Cuid"/> from a cryptographic random source, so ids can't be guessed
        /// across callers.
        /// </summary>
        public static string NewBatchId() => Cuid.Generate(RandomSource.Secure);

        /// <summary>
        /// Gets or sets the batch's id. Empty unless set: a client gets one from <see cref="Create"/> or
        /// <see cref="NewBatchId"/>, and keeps it when it retries the batch. A store acknowledges an id the same caller
        /// already sent without ingesting it again, and refuses an empty one.
        /// </summary>
        public string BatchId
        {
            get => _batchId;
            set => _batchId = value ?? string.Empty;
        }

        /// <summary>Gets or sets the name of the application whose events these are. Never null.</summary>
        public string ApplicationName
        {
            get => _applicationName;
            set => _applicationName = value ?? string.Empty;
        }

        /// <summary>
        /// Gets or sets the version of that application, or null when the client didn't send one. Clients use
        /// <c>ProcessInfo.ApplicationVersion</c>, the same value each event's <see cref="LogEvent.ApplicationVersion"/>
        /// carries (bam.base#34).
        /// </summary>
        public string? ApplicationVersion { get; set; }

        /// <summary>Gets or sets the name of the machine the events were logged on. Never null.</summary>
        public string MachineName
        {
            get => _machineName;
            set => _machineName = value ?? string.Empty;
        }

        /// <summary>
        /// Gets or sets the events, in the order they were logged. The array is never null, but a batch read from the
        /// wire may hold null elements.
        /// </summary>
        public LogEvent[] Events
        {
            get => _events;
            set => _events = value ?? Array.Empty<LogEvent>();
        }
    }
}
