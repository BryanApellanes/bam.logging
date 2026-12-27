# bam.logging.extensions

The bridge from Microsoft.Extensions.Logging (MEL) into Bam loggers, for hosts that log through MEL: ASP.NET Core and the generic host. It's a separate project so the core `bam.logging` library takes no Microsoft.Extensions dependency.

```csharp
BamLoggingBridgeOptions options = builder.Configuration.GetSection("Logging:Bam").Get<BamLoggingBridgeOptions>() ?? new BamLoggingBridgeOptions();
builder.Logging.AddBamLogging(options, "my-host");
```

## What it does
- **One Bam event per MEL entry.** The category is a `[category]` prefix, and scopes and a non-zero event id are appended.
- **Levels:** Critical becomes Fatal, Error stays Error, Warning stays Warning. Everything else becomes Information, because Bam has no Debug or Trace; entries below `MinimumLevel` aren't forwarded.
- **Control characters are neutralised**, so log text can't forge a record in the text sink:
  - CR and LF become a visible `\r` and `\n`, and U+2028 and U+2029 a visible `\u2028` and `\u2029`;
  - other control characters, and the bidirectional formatting controls, become `?`;
  - bam.base already escapes exception messages, and stack traces keep their one-frame-per-line form.
- **Scopes** are written as unquoted `key=value`. A value can read like a second pair, but it can't start a new record.
- **Bounded queue.** `MaxQueueLength` must be greater than zero, or start-up is refused. Drops are counted on the observable counter `DroppedEventsInstrument`, published on meter `MeterName`.
- **Failed commits are counted.** When writing an entry throws (a text file on a full or read-only volume), the logging thread keeps going and the entry is lost; the observable counter `FailedCommitsInstrument`, on the same meter, counts each one. With `Target: Both`, an entry either sink refused counts once. A sink that buffers and sends later, such as the remote logger, doesn't throw when its store is unreachable, so those losses aren't counted here.
- **Shutdown drains the queue, within limits.** The host's container owns the provider, so disposing the host waits up to about 3.5 seconds (Bam's `StopLoggingThread`) for the queue to drain. A text file drains 10,000 entries well inside that; a slow sink may not.
- **Filtering:** the provider's alias is `Bam`, so `Logging:Bam:LogLevel` filters apply to it.

## Options (`BamLoggingBridgeOptions`)
| Option | Default |
|---|---|
| `Enabled` | `true` |
| `Target` | `TextFile` (or `Console`, `Both`) |
| `Folder` | empty: Bam's default log path |
| `MaxFileBytes` | `1048576` (1 MB); must be greater than zero |
| `MaxFiles` | `0`: keep every file. Otherwise the oldest files (by number) are removed when a new file starts, the current one counting as one |
| `MaxTotalBytes` | `0`: no byte limit. Otherwise the oldest files are removed until the folder's log files fit |
| `MaxFileAge` | unset: keep files of any age. A `TimeSpan` in `d.hh:mm:ss` form, such as `30.00:00:00` for 30 days. A bare number binds as **days** (`2592000` is 2,592,000 days, not 30 days in seconds), and `720:00:00` is 720 days, not hours. Earlier files last written longer ago are removed at the first write after start-up, on each new file and on a write at most once an hour, never the file being written; once that file is older than `MaxFileAge`, the next write starts a new one. So a line isn't removed exactly `MaxFileAge` after it's written: every line is gone by the first write at or after **2 × `MaxFileAge` + 1 hour** from when it was written, and a logger that writes nothing removes nothing. Must be greater than zero |
| `MinimumLevel` | `Information` |
| `MaxQueueLength` | `10000` |
| `MeterName` | `Bam.Logging` |
| `DroppedEventsInstrument` | `bam_log_events_dropped` |
| `FailedCommitsInstrument` | `bam_log_commits_failed`; must differ from `DroppedEventsInstrument` |
| `ConfigurationPath` | `Logging:Bam`, the path named in start-up errors |

Retention assumes one writer per application name and folder: every matching `{application}_{number}.log` is treated as the logger's own. Give each process or replica its own folder (or application name). New files take one past the highest number already there, so the numbers keep growing across restarts.

A host that already exports its own metrics sets `MeterName`, `DroppedEventsInstrument` and `FailedCommitsInstrument` to its own names. bamgateway, for example, uses `Bam.Gateway` and `gateway_log_events_dropped`.
