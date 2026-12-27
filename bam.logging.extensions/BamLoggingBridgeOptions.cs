namespace Bam.Logging.Extensions;

/// <summary>The Bam sink that the Microsoft.Extensions.Logging bridge writes to.</summary>
public enum BamLoggingTarget
{
    /// <summary>Bam's <c>TextFileLogger</c> under <see cref="BamLoggingBridgeOptions.Folder"/>.</summary>
    TextFile = 0,

    /// <summary>Bam's coloured <c>ConsoleLogger</c>.</summary>
    Console = 1,

    /// <summary>Both, through a <c>MultiTargetLogger</c>.</summary>
    Both = 2,
}

/// <summary>
/// Configuration for the Microsoft.Extensions.Logging to Bam.Logging bridge. A host usually binds it from a
/// configuration section and sets <see cref="ConfigurationPath"/> to that section's path, so start-up errors name the
/// key the operator has to fix.
/// </summary>
public sealed class BamLoggingBridgeOptions
{
    /// <summary>The meter name used when a host doesn't set <see cref="MeterName"/>.</summary>
    public const string DefaultMeterName = "Bam.Logging";

    /// <summary>The dropped-entries counter name used when a host doesn't set <see cref="DroppedEventsInstrument"/>.</summary>
    public const string DefaultDroppedEventsInstrument = "bam_log_events_dropped";

    /// <summary>The failed-commits counter name used when a host doesn't set <see cref="FailedCommitsInstrument"/>.</summary>
    public const string DefaultFailedCommitsInstrument = "bam_log_commits_failed";

    /// <summary>The configuration path used in error messages when a host doesn't set <see cref="ConfigurationPath"/>.</summary>
    public const string DefaultConfigurationPath = "Logging:Bam";

    /// <summary>Whether <c>AddBamLogging</c> installs the bridge. Default true; false makes it a no-op.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The Bam sink. Default <see cref="BamLoggingTarget.TextFile"/>.</summary>
    public BamLoggingTarget Target { get; set; } = BamLoggingTarget.TextFile;

    /// <summary>Folder for the text file logger; empty uses Bam's default log path.</summary>
    public string Folder { get; set; } = string.Empty;

    /// <summary>The largest a single log file grows before the text file logger starts the next one. Default 1 MB.</summary>
    public long MaxFileBytes { get; set; } = 1048576;

    /// <summary>
    /// The most log files the text file logger keeps in its folder, the current one included; the oldest are removed
    /// first. Zero or less keeps every file, which is the default.
    /// </summary>
    public int MaxFiles { get; set; }

    /// <summary>
    /// The most bytes the text file logger's files may take in its folder, the current one included; the oldest are
    /// removed first. Zero or less keeps every file, which is the default.
    /// </summary>
    public long MaxTotalBytes { get; set; }

    /// <summary>
    /// The longest the text file logger keeps an earlier log file after it was last written, and the longest it writes
    /// to one file, as a <see cref="TimeSpan"/> in <c>d.hh:mm:ss</c> form (for example <c>30.00:00:00</c> for 30 days; a
    /// bare number such as <c>2592000</c> binds as that many days, and <c>720:00:00</c> as 720 days). Older files are
    /// removed at the first write after start-up, on each new file, and on a write at most once an hour; the file being
    /// written is never removed, but once it is older than this the next write starts a new file. Every line is gone
    /// by the first write at or after 2 × MaxFileAge + 1 hour from when it was written; a logger that writes nothing
    /// removes nothing. Unset keeps files of any age, which is the default. Zero or negative is refused at start-up.
    /// </summary>
    public TimeSpan? MaxFileAge { get; set; }

    /// <summary>
    /// The minimum MEL level forwarded, by name. Bam has no Debug or Trace level; entries at those levels are forwarded
    /// as Information when they pass the minimum. Default Information.
    /// </summary>
    public string MinimumLevel { get; set; } = "Information";

    /// <summary>
    /// The most entries the Bam logger holds before dropping new ones, which bounds memory when the sink is slower than
    /// the log rate. Must be greater than zero (Bam treats zero or less as unbounded), or start-up is refused.
    /// Default 10,000.
    /// </summary>
    public int MaxQueueLength { get; set; } = 10000;

    /// <summary>The name of the meter that carries the dropped-entries and failed-commits counters. Default <see cref="DefaultMeterName"/>.</summary>
    public string MeterName { get; set; } = DefaultMeterName;

    /// <summary>The name of the dropped-entries counter. Default <see cref="DefaultDroppedEventsInstrument"/>.</summary>
    public string DroppedEventsInstrument { get; set; } = DefaultDroppedEventsInstrument;

    /// <summary>
    /// The name of the failed-commits counter: entries whose commit threw, such as a text file on a full or read-only
    /// volume (bam.logging#21). Default <see cref="DefaultFailedCommitsInstrument"/>.
    /// </summary>
    public string FailedCommitsInstrument { get; set; } = DefaultFailedCommitsInstrument;

    /// <summary>The configuration path these options were bound from, used in start-up errors. Default <see cref="DefaultConfigurationPath"/>.</summary>
    public string ConfigurationPath { get; set; } = DefaultConfigurationPath;
}
