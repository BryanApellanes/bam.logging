namespace Bam.Logging
{
    /// <summary>
    /// A batch of log events forwarded to a remote store in one call, with the context its client sets once for the
    /// whole batch (bam.logging#3, lumberjack design F3). The store treats every field as the client's claim: the
    /// verified caller, its address and the receipt time come from the server, never from here.
    /// </summary>
    [Serializable]
    public class LogEventBatch
    {
        /// <summary>
        /// Gets or sets the batch's id: a new Cuid by default. A store acknowledges a re-sent id without ingesting it
        /// again, so a client that retries a batch keeps its id.
        /// </summary>
        public string BatchId { get; set; } = Cuid.Generate();

        /// <summary>Gets or sets the name of the application whose events these are.</summary>
        public string ApplicationName { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the version of that application. Clients use <c>ProcessInfo.ApplicationVersion</c>, the same
        /// value each event's <see cref="LogEvent.ApplicationVersion"/> carries (bam.base#34).
        /// </summary>
        public string? ApplicationVersion { get; set; }

        /// <summary>Gets or sets the name of the machine the events were logged on.</summary>
        public string MachineName { get; set; } = string.Empty;

        /// <summary>Gets or sets the events, in the order they were logged. Never null; empty by default.</summary>
        public LogEvent[] Events { get; set; } = Array.Empty<LogEvent>();
    }
}
