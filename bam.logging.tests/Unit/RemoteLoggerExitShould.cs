using System.Diagnostics;
using Bam.Logging;
using Bam.Test;

namespace Bam.Logging.Tests.Unit;

/// <summary>
/// Covers bam.logging#16: a <see cref="RemoteLogger"/> that is never disposed still sends what it buffered when the
/// process exits, and its exit wait follows <see cref="RemoteLoggerOptions.DisposeTimeout"/>.
/// </summary>
[UnitTestMenu("RemoteLogger exit should", Selector = "rlex")]
public class RemoteLoggerExitShould
{
    /// <summary>The environment variable that makes this test assembly run <see cref="RunProbe"/> instead of its tests.</summary>
    public const string ProbeVariable = "BAM_REMOTE_LOGGER_EXIT_PROBE";

    /// <summary>How many events the probe logs before it exits.</summary>
    public const int ProbeEvents = 10;

    [UnitTest]
    public void SendTheBufferWhenTheProcessExits()
    {
        When.A<RemoteLoggerExitShould>("runs a child process that buffers ten events behind an hour-long interval and exits without disposing its remote logger",
            () => new RemoteLoggerExitShould(),
            _ =>
            {
                string file = Path.Combine(Path.GetTempPath(), "bam-remote-logger-exit-" + Guid.NewGuid().ToString("N") + ".log");
                try
                {
                    ProcessStartInfo start = new ProcessStartInfo("dotnet", $"\"{typeof(RemoteLoggerExitShould).Assembly.Location}\"")
                    {
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    };
                    start.Environment[ProbeVariable] = file;
                    using Process child = Process.Start(start)!;
                    Task<string> output = child.StandardOutput.ReadToEndAsync();
                    Task<string> errors = child.StandardError.ReadToEndAsync();
                    bool exited = child.WaitForExit(60000);
                    if (!exited)
                    {
                        child.Kill(entireProcessTree: true);
                        child.WaitForExit(5000);
                    }
                    Task.WaitAll(new Task[] { output, errors }, 5000);
                    string stderr = errors.IsCompletedSuccessfully ? errors.Result.Trim() : string.Empty;
                    int lines = File.Exists(file) ? File.ReadAllLines(file).Length : 0;
                    return new ChildOutcome(exited, exited ? child.ExitCode : -1, lines, stderr);
                }
                finally
                {
                    if (File.Exists(file))
                    {
                        File.Delete(file);
                    }
                }
            })
            .TheTest
            .ShouldPass<ChildOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the child exits by itself within 60 seconds, with code 0 ({outcome.ExitCode}; stderr: {outcome.Errors})", outcome.Exited && outcome.ExitCode == 0);
                because.ItsTrue($"all {ProbeEvents} buffered events were sent ({outcome.Lines})", outcome.Lines == ProbeEvents);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void WaitAtExitAsLongAsDisposeWould()
    {
        When.A<RemoteLoggerExitShould>("builds remote loggers with dispose timeouts of 200 ms and two minutes",
            () => new RemoteLoggerExitShould(),
            _ =>
            {
                string file = Path.Combine(Path.GetTempPath(), "bam-remote-logger-timeout-" + Guid.NewGuid().ToString("N") + ".log");
                try
                {
                    using BatchCommittingLogger quick = new BatchCommittingLogger(new FileCommitter(file), new RemoteLoggerOptions { DisposeTimeout = TimeSpan.FromMilliseconds(200) });
                    using BatchCommittingLogger slow = new BatchCommittingLogger(new FileCommitter(file), new RemoteLoggerOptions { DisposeTimeout = TimeSpan.FromMinutes(2) });
                    return new TimeoutOutcome(quick.ProcessExitFlushTimeout, slow.ProcessExitFlushTimeout);
                }
                finally
                {
                    if (File.Exists(file))
                    {
                        File.Delete(file);
                    }
                }
            })
            .TheTest
            .ShouldPass<TimeoutOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a 200 ms dispose timeout is the exit wait ({outcome.Quick})", outcome.Quick == TimeSpan.FromMilliseconds(200));
                because.ItsTrue($"a two-minute one is capped at the base class's maximum ({outcome.Slow})", outcome.Slow == Logger.MaxProcessExitFlushTimeout);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    /// <summary>
    /// Run by the child process of <see cref="SendTheBufferWhenTheProcessExits"/>: logs <see cref="ProbeEvents"/> events to
    /// a remote logger whose interval is an hour and whose batch holds all of them, so nothing is sent until the exit,
    /// then returns without disposing it.
    /// </summary>
    /// <param name="file">The file the committer appends each sent event to.</param>
    public static void RunProbe(string file)
    {
        BatchCommittingLogger logger = new BatchCommittingLogger(new FileCommitter(file),
            new RemoteLoggerOptions { BatchSize = 100, FlushInterval = TimeSpan.FromHours(1) });
        for (int index = 0; index < ProbeEvents; index++)
        {
            logger.AddEntry("probe {0}", LogEventType.Warning, index.ToString());
        }
    }

    /// <summary>A committer that appends one line per event of each batch to a file.</summary>
    public sealed class FileCommitter : ILogEventBatchCommitter
    {
        private readonly string _file;

        /// <summary>Creates the committer.</summary>
        /// <param name="file">The file to append to.</param>
        public FileCommitter(string file)
        {
            _file = file;
        }

        /// <inheritdoc />
        public Task CommitBatchAsync(LogEventBatch batch, CancellationToken cancellationToken)
        {
            File.AppendAllLines(_file, batch.Events.Select(logEvent => logEvent.Message));
            return Task.CompletedTask;
        }
    }

    private sealed record ChildOutcome(bool Exited, int ExitCode, int Lines, string Errors);

    private sealed record TimeoutOutcome(TimeSpan Quick, TimeSpan Slow);
}
