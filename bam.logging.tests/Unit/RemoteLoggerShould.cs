using System.Collections.Concurrent;
using System.Diagnostics;
using Bam.Logging;
using Bam.Test;

namespace Bam.Logging.Tests.Unit;

/// <summary>Covers <see cref="RemoteLogger"/> through <see cref="BatchCommittingLogger"/> (bam.logging#13, the contract of bam.logging#3).</summary>
[UnitTestMenu("RemoteLogger should", Selector = "rl")]
public class RemoteLoggerShould
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Never = TimeSpan.FromHours(1);

    [UnitTest]
    public void SendAFullBatchWithoutWaitingForTheInterval()
    {
        When.A<RecordingCommitter>("receives events from a logger with a batch size of three and an hour-long interval",
            () => new RecordingCommitter(),
            committer =>
            {
                using (BatchCommittingLogger logger = new BatchCommittingLogger(committer, new RemoteLoggerOptions { BatchSize = 3, FlushInterval = Never }))
                {
                    logger.ApplicationName = "rl-size";
                    logger.CommitLogEvent(Event("one"));
                    logger.CommitLogEvent(Event("two"));
                    logger.CommitLogEvent(Event("three"));
                    bool arrived = WaitFor(() => committer.Accepted.Count == 1);
                    LogEventBatch first = committer.Accepted.First();
                    return new FullBatchOutcome(arrived, first.Events.Length, first.BatchId, first.ApplicationName, first.MachineName, Messages(first));
                }
            })
            .TheTest
            .ShouldPass<FullBatchOutcome>((because, outcome) =>
            {
                because.ItsTrue("a full batch is sent without waiting an hour", outcome.Arrived);
                because.ItsTrue("the batch holds the three events", outcome.EventCount == 3);
                because.ItsTrue("in the order they were logged", outcome.Messages == "one,two,three");
                because.ItsTrue("the batch has an id", !string.IsNullOrWhiteSpace(outcome.BatchId));
                because.ItsTrue("the batch names the logger's application", outcome.ApplicationName == "rl-size");
                because.ItsTrue("and this machine", outcome.MachineName == Environment.MachineName);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void SendASmallerBatchWhenTheIntervalPasses()
    {
        When.A<RecordingCommitter>("receives two events from a logger with a batch size of 100 and a 50 ms interval",
            () => new RecordingCommitter(),
            committer =>
            {
                using (BatchCommittingLogger logger = new BatchCommittingLogger(committer, new RemoteLoggerOptions { BatchSize = 100, FlushInterval = TimeSpan.FromMilliseconds(50) }))
                {
                    logger.AddEntry("first through the queue");
                    logger.AddEntry("second through the queue");
                    bool arrived = WaitFor(() => committer.Accepted.Sum(b => b.Events.Length) == 2);
                    return new IntervalOutcome(arrived, committer.Accepted.Count, logger.BufferedEventCount);
                }
            })
            .TheTest
            .ShouldPass<IntervalOutcome>((because, outcome) =>
            {
                because.ItsTrue("both events are sent once the interval passes", outcome.Arrived);
                because.ItsTrue("in one batch", outcome.BatchCount == 1);
                because.ItsTrue("and nothing is left buffered", outcome.Buffered == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void NeverSendMoreThanABatchSizeAtOnce()
    {
        When.A<RecordingCommitter>("receives five events flushed from a logger with a batch size of two",
            () => new RecordingCommitter(),
            committer =>
            {
                using (BatchCommittingLogger logger = new BatchCommittingLogger(committer, new RemoteLoggerOptions { BatchSize = 2, FlushInterval = Never }))
                {
                    for (int i = 1; i <= 5; i++)
                    {
                        logger.CommitLogEvent(Event($"e{i}"));
                    }
                    logger.FlushAsync().GetAwaiter().GetResult();
                    LogEventBatch[] batches = committer.Accepted.ToArray();
                    return new SplitOutcome(batches.Max(b => b.Events.Length), string.Join(",", batches.Select(Messages)),
                        batches.Select(b => b.BatchId).Distinct().Count(), batches.Length);
                }
            })
            .TheTest
            .ShouldPass<SplitOutcome>((because, outcome) =>
            {
                because.ItsTrue("no batch holds more than two events", outcome.LargestBatch <= 2);
                because.ItsTrue("every event is sent once, in order", outcome.Messages == "e1,e2,e3,e4,e5");
                because.ItsTrue("each batch has its own id", outcome.DistinctIds == outcome.BatchCount);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void DropTheOldestEventsWhenTheBufferIsFull()
    {
        When.A<RecordingCommitter>("is held on its first batch while eight events arrive at a buffer of three",
            () => new RecordingCommitter { HoldFirstSend = true },
            committer =>
            {
                using (BatchCommittingLogger logger = new BatchCommittingLogger(committer, new RemoteLoggerOptions { BatchSize = 3, MaxBufferedEvents = 3, FlushInterval = Never }))
                {
                    logger.CommitLogEvent(Event("e1"));
                    logger.CommitLogEvent(Event("e2"));
                    logger.CommitLogEvent(Event("e3"));
                    bool held = WaitFor(() => committer.FirstSendStarted.Task.IsCompleted);
                    for (int i = 4; i <= 8; i++)
                    {
                        logger.CommitLogEvent(Event($"e{i}"));
                    }
                    long dropped = logger.DroppedBufferedEventCount;
                    int buffered = logger.BufferedEventCount;
                    committer.ReleaseFirstSend.TrySetResult(true);
                    logger.FlushAsync().GetAwaiter().GetResult();
                    return new BufferOutcome(held, dropped, buffered, string.Join("|", committer.Accepted.Select(Messages)));
                }
            })
            .TheTest
            .ShouldPass<BufferOutcome>((because, outcome) =>
            {
                because.ItsTrue("the first batch was in flight while the others arrived", outcome.Held);
                because.ItsTrue("the buffer never holds more than three", outcome.BufferedWhileHeld == 3);
                because.ItsTrue("the two oldest waiting events were dropped and counted", outcome.Dropped == 2);
                because.ItsTrue("the newest three are kept and sent after the first batch", outcome.Sent == "e1,e2,e3|e6,e7,e8");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RetryAFailedBatchWithTheSameId()
    {
        When.A<RecordingCommitter>("fails twice and then accepts",
            () => new RecordingCommitter { FailuresBeforeSuccess = 2 },
            committer =>
            {
                using (BatchCommittingLogger logger = new BatchCommittingLogger(committer, Retrying(4)))
                {
                    int droppedEvents = 0;
                    logger.BatchDropped += (_, _) => Interlocked.Increment(ref droppedEvents);
                    logger.CommitLogEvent(Event("retry me"));
                    logger.FlushAsync().GetAwaiter().GetResult();
                    return new RetryOutcome(committer.Attempts.Count, committer.Attempts.Distinct().Count(), committer.Accepted.Count,
                        logger.SentBatchCount, logger.DroppedBatchCount, droppedEvents);
                }
            })
            .TheTest
            .ShouldPass<RetryOutcome>((because, outcome) =>
            {
                because.ItsTrue("the batch is sent three times", outcome.Attempts == 3);
                because.ItsTrue("every attempt carries the same batch id, so the store can dedupe", outcome.DistinctIds == 1);
                because.ItsTrue("the store accepts it once", outcome.Accepted == 1 && outcome.SentBatches == 1);
                because.ItsTrue("nothing is dropped or reported", outcome.DroppedBatches == 0 && outcome.DroppedEvents == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void DropABatchPastItsAttemptsAndReportItWithoutLoggingIntoItself()
    {
        When.A<RecordingCommitter>("fails every time for a logger allowed three attempts, then recovers",
            () => new RecordingCommitter { FailuresBeforeSuccess = int.MaxValue },
            committer =>
            {
                using (BatchCommittingLogger logger = new BatchCommittingLogger(committer, Retrying(3)))
                {
                    ConcurrentQueue<LogEventBatchDroppedEventArgs> reports = new ConcurrentQueue<LogEventBatchDroppedEventArgs>();
                    logger.BatchDropped += (_, args) => reports.Enqueue(args);
                    logger.CommitLogEvent(Event("doomed"));
                    logger.FlushAsync().GetAwaiter().GetResult();
                    int attemptsWhileDown = committer.Attempts.Count;
                    int bufferedAfterDrop = logger.BufferedEventCount;

                    committer.FailuresBeforeSuccess = 0;
                    logger.CommitLogEvent(Event("after recovery"));
                    logger.FlushAsync().GetAwaiter().GetResult();
                    LogEventBatchDroppedEventArgs? report = reports.FirstOrDefault();
                    return new DropOutcome(attemptsWhileDown, reports.Count, report?.Attempts ?? 0, report?.LastException.Message ?? string.Empty,
                        report is null ? string.Empty : Messages(report.Batch), logger.DroppedBatchCount, bufferedAfterDrop,
                        string.Join("|", committer.Accepted.Select(Messages)));
                }
            })
            .TheTest
            .ShouldPass<DropOutcome>((because, outcome) =>
            {
                because.ItsTrue("the batch is sent exactly three times", outcome.AttemptsWhileDown == 3);
                because.ItsTrue("then reported once through BatchDropped", outcome.Reports == 1 && outcome.ReportedAttempts == 3);
                because.ItsTrue("with the last failure", outcome.LastFailure == RecordingCommitter.FailureMessage);
                because.ItsTrue("and the dropped events", outcome.ReportedMessages == "doomed");
                because.ItsTrue("and counted", outcome.DroppedBatches == 1);
                because.ItsTrue("the failure adds nothing to the logger's own buffer", outcome.BufferedAfterDrop == 0);
                because.ItsTrue("so the next batch carries only the next event, not a report about the failure", outcome.SentAfterRecovery == "after recovery");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void SendWhatIsBufferedWhenDisposed()
    {
        When.A<RecordingCommitter>("receives two events logged just before the logger is disposed, with an hour-long interval",
            () => new RecordingCommitter(),
            committer =>
            {
                BatchCommittingLogger logger = new BatchCommittingLogger(committer, new RemoteLoggerOptions { BatchSize = 100, FlushInterval = Never });
                logger.AddEntry("logged before dispose one");
                logger.AddEntry("logged before dispose two");
                logger.Dispose();
                logger.Dispose();
                return new DisposeOutcome(committer.Accepted.Sum(b => b.Events.Length), committer.Accepted.Count);
            })
            .TheTest
            .ShouldPass<DisposeOutcome>((because, outcome) =>
            {
                because.ItsTrue("both events still queued in the logger are sent on dispose", outcome.EventsSent == 2);
                because.ItsTrue("in one batch, and a second dispose sends nothing more", outcome.Batches == 1);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void StopWaitingOnAStoreThatHangsOnceTheDisposeTimeoutPasses()
    {
        When.A<RecordingCommitter>("never answers, for a logger with a 200 ms dispose timeout",
            () => new RecordingCommitter { Hang = true },
            committer =>
            {
                BatchCommittingLogger logger = new BatchCommittingLogger(committer, new RemoteLoggerOptions { BatchSize = 100, FlushInterval = Never, DisposeTimeout = TimeSpan.FromMilliseconds(200) });
                logger.CommitLogEvent(Event("stuck"));
                Stopwatch watch = Stopwatch.StartNew();
                logger.Dispose();
                watch.Stop();
                return new HangOutcome(watch.Elapsed, committer.Attempts.Count, logger.DroppedBufferedEventCount, logger.BufferedEventCount);
            })
            .TheTest
            .ShouldPass<HangOutcome>((because, outcome) =>
            {
                because.ItsTrue("the send was tried", outcome.Attempts >= 1);
                because.ItsTrue($"dispose returns soon after the timeout ({outcome.Elapsed.TotalMilliseconds:0} ms)", outcome.Elapsed < TimeSpan.FromSeconds(5));
                because.ItsTrue("the event dispose couldn't send is counted as dropped, not lost without trace", outcome.Dropped == 1 && outcome.Buffered == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void StopWaitingOnAStoreThatIgnoresCancellation()
    {
        When.A<RecordingCommitter>("never answers and ignores cancellation, for a logger with a 200 ms dispose timeout",
            () => new RecordingCommitter { HangIgnoringCancellation = true },
            committer =>
            {
                BatchCommittingLogger logger = new BatchCommittingLogger(committer, new RemoteLoggerOptions { BatchSize = 100, FlushInterval = Never, DisposeTimeout = TimeSpan.FromMilliseconds(200) });
                logger.CommitLogEvent(Event("stuck"));
                logger.CommitLogEvent(Event("also stuck"));
                Stopwatch watch = Stopwatch.StartNew();
                logger.Dispose();
                watch.Stop();
                return new HangOutcome(watch.Elapsed, committer.Attempts.Count, logger.DroppedBufferedEventCount, logger.BufferedEventCount);
            })
            .TheTest
            .ShouldPass<HangOutcome>((because, outcome) =>
            {
                because.ItsTrue("the send was tried", outcome.Attempts >= 1);
                because.ItsTrue($"dispose returns soon after the timeout although the store ignores it ({outcome.Elapsed.TotalMilliseconds:0} ms)", outcome.Elapsed < TimeSpan.FromSeconds(5));
                because.ItsTrue($"the batch it still holds is counted as dropped ({outcome.Dropped})", outcome.Dropped == 2 && outcome.Buffered == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void IgnoreEventsLoggedAfterDispose()
    {
        When.A<RecordingCommitter>("is disposed, then logged to through AddEntry and CommitLogEvent",
            () => new RecordingCommitter(),
            committer =>
            {
                BatchCommittingLogger logger = new BatchCommittingLogger(committer, new RemoteLoggerOptions { BatchSize = 1, FlushInterval = TimeSpan.FromMilliseconds(50) });
                logger.Dispose();
                int attemptsAtDispose = committer.Attempts.Count;
                logger.AddEntry("late");
                logger.CommitLogEvent(Event("later"));
                Thread.Sleep(300);
                return new LateOutcome(logger.BufferedEventCount, committer.Attempts.Count - attemptsAtDispose);
            })
            .TheTest
            .ShouldPass<LateOutcome>((because, outcome) =>
            {
                because.ItsTrue("nothing logged after dispose is buffered", outcome.Buffered == 0);
                because.ItsTrue("or sent", outcome.SendsAfterDispose == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void ResendACancelledBatchWithItsOriginalId()
    {
        When.A<RecordingCommitter>("stores a batch, then stalls until the flush is cancelled, then answers",
            () => new RecordingCommitter { StoreThenStallOnce = true },
            committer =>
            {
                using (BatchCommittingLogger logger = new BatchCommittingLogger(committer, new RemoteLoggerOptions { BatchSize = 100, FlushInterval = Never }))
                {
                    logger.CommitLogEvent(Event("one"));
                    logger.CommitLogEvent(Event("two"));
                    using (CancellationTokenSource cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
                    {
                        Throws<OperationCanceledException>(() => logger.FlushAsync(cancel.Token).GetAwaiter().GetResult());
                    }
                    logger.FlushAsync().GetAwaiter().GetResult();
                    LogEventBatch[] stored = committer.Stored.ToArray();
                    return new StoredOutcome(stored.Length, stored.Select(b => b.BatchId).Distinct().Count(), stored.Sum(b => b.Events.Length));
                }
            })
            .TheTest
            .ShouldPass<StoredOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the store holds the batch twice ({outcome.StoredCopies})", outcome.StoredCopies == 2);
                because.ItsTrue($"under one id, so it can tell the second is a resend ({outcome.DistinctIds})", outcome.DistinctIds == 1);
                because.ItsTrue("and each copy is the whole batch", outcome.Events == 4);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void CountABatchCancelledAfterDisposeGaveUpAsDropped()
    {
        When.A<RecordingCommitter>("only sees the cancellation 400 ms in, for a logger with a 100 ms dispose timeout",
            () => new RecordingCommitter { CancelLateAfter = TimeSpan.FromMilliseconds(400) },
            committer =>
            {
                BatchCommittingLogger logger = new BatchCommittingLogger(committer, new RemoteLoggerOptions { BatchSize = 100, FlushInterval = Never, DisposeTimeout = TimeSpan.FromMilliseconds(100) });
                logger.CommitLogEvent(Event("late one"));
                logger.CommitLogEvent(Event("late two"));
                logger.Dispose();
                int bufferedAfterDispose = logger.BufferedEventCount;
                Thread.Sleep(800);
                return new LateCancelOutcome(bufferedAfterDispose, logger.BufferedEventCount, logger.DroppedBufferedEventCount, committer.Attempts.Count);
            })
            .TheTest
            .ShouldPass<LateCancelOutcome>((because, outcome) =>
            {
                because.ItsTrue("the send was tried once", outcome.Attempts == 1);
                because.ItsTrue("nothing is buffered when dispose returns", outcome.BufferedAfterDispose == 0);
                because.ItsTrue("or after the late cancellation", outcome.BufferedLater == 0);
                because.ItsTrue($"and the batch is counted as dropped once ({outcome.Dropped})", outcome.Dropped == 2);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepABatchWhoseFlushWasCancelled()
    {
        When.A<RecordingCommitter>("hangs until a flush is cancelled after 100 ms, then recovers",
            () => new RecordingCommitter { Hang = true },
            committer =>
            {
                using (BatchCommittingLogger logger = new BatchCommittingLogger(committer, new RemoteLoggerOptions { BatchSize = 100, FlushInterval = Never }))
                {
                    logger.CommitLogEvent(Event("first"));
                    logger.CommitLogEvent(Event("second"));
                    bool cancelled;
                    using (CancellationTokenSource cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
                    {
                        cancelled = Throws<OperationCanceledException>(() => logger.FlushAsync(cancel.Token).GetAwaiter().GetResult());
                    }
                    int bufferedAfterCancel = logger.BufferedEventCount;
                    committer.Hang = false;
                    logger.CommitLogEvent(Event("third"));
                    logger.FlushAsync().GetAwaiter().GetResult();
                    string firstAttempt = committer.Attempts.First();
                    bool sameId = committer.Accepted.First().BatchId == firstAttempt;
                    return new CancelOutcome(cancelled, bufferedAfterCancel, string.Join("|", committer.Accepted.Select(Messages)), logger.DroppedBufferedEventCount, sameId);
                }
            })
            .TheTest
            .ShouldPass<CancelOutcome>((because, outcome) =>
            {
                because.ItsTrue("the cancelled flush throws", outcome.Cancelled);
                because.ItsTrue("the interrupted batch is kept", outcome.BufferedAfterCancel == 2);
                because.ItsTrue($"and is sent first and whole, ahead of what was logged since ({outcome.Sent})", outcome.Sent == "first,second|third");
                because.ItsTrue("with the id it was first sent with", outcome.SameId);
                because.ItsTrue("nothing is dropped", outcome.Dropped == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void CountABatchOnceWhenTheStoreAnswersAfterDisposeGaveUp()
    {
        When.A<RemoteLoggerShould>("has a store answer 400 ms in, once accepting and once failing, for loggers with a 100 ms dispose timeout",
            () => this,
            _ =>
            {
                LateAnswer accepted = LateAnswerTo(new RecordingCommitter { AnswerLateAfter = TimeSpan.FromMilliseconds(400) });
                LateAnswer failed = LateAnswerTo(new RecordingCommitter { AnswerLateAfter = TimeSpan.FromMilliseconds(400), LateAnswerFails = true });
                return new LateAnswerOutcome(accepted, failed);
            })
            .TheTest
            .ShouldPass<LateAnswerOutcome>((because, outcome) =>
            {
                because.ItsTrue($"the late success reached the store ({outcome.Accepted.StoreAccepted})", outcome.Accepted.StoreAccepted == 1);
                because.ItsTrue($"its events are counted dropped once, when dispose gave up ({outcome.Accepted.DroppedEvents})", outcome.Accepted.DroppedEvents == 2);
                because.ItsTrue($"and not counted sent as well ({outcome.Accepted.SentBatches})", outcome.Accepted.SentBatches == 0);
                because.ItsTrue($"the late failure is not counted as a dropped batch again ({outcome.Failed.DroppedBatches})", outcome.Failed.DroppedBatches == 0);
                because.ItsTrue($"or reported through BatchDropped ({outcome.Failed.Reports})", outcome.Failed.Reports == 0);
                because.ItsTrue($"its events stay counted once ({outcome.Failed.DroppedEvents})", outcome.Failed.DroppedEvents == 2 && outcome.Failed.SentBatches == 0);
                because.ItsTrue("both answers came after dispose had returned", outcome.Accepted.AnsweredAfterDispose && outcome.Failed.AnsweredAfterDispose);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseSettingsThatCannotWork()
    {
        When.A<RemoteLoggerShould>("validates a zero batch size, a buffer smaller than a batch, zero attempts and a zero interval",
            () => this,
            _ => new SettingsOutcome(
                Refuses(new RemoteLoggerOptions { BatchSize = 0 }),
                Refuses(new RemoteLoggerOptions { BatchSize = 10, MaxBufferedEvents = 5 }),
                Refuses(new RemoteLoggerOptions { MaxAttempts = 0 }),
                Refuses(new RemoteLoggerOptions { FlushInterval = TimeSpan.Zero }),
                Refuses(new RemoteLoggerOptions { InitialBackoff = TimeSpan.FromSeconds(-1) }),
                Refuses(new RemoteLoggerOptions()),
                RefusesNullCommitter(),
                Refuses(new RemoteLoggerOptions { FlushInterval = TimeSpan.FromDays(30) }),
                Refuses(new RemoteLoggerOptions { DisposeTimeout = TimeSpan.FromDays(30) }),
                Refuses(new RemoteLoggerOptions { InitialBackoff = TimeSpan.FromDays(30) }),
                Refuses(new RemoteLoggerOptions { MaxBackoff = TimeSpan.FromDays(30) }),
                Refuses(new RemoteLoggerOptions { FlushInterval = RemoteLoggerOptions.LongestWait, DisposeTimeout = RemoteLoggerOptions.LongestWait, InitialBackoff = RemoteLoggerOptions.LongestWait, MaxBackoff = RemoteLoggerOptions.LongestWait })))
            .TheTest
            .ShouldPass<SettingsOutcome>((because, outcome) =>
            {
                because.ItsTrue("a zero batch size is refused", outcome.ZeroBatch);
                because.ItsTrue("a buffer smaller than a batch is refused", outcome.SmallBuffer);
                because.ItsTrue("zero attempts are refused", outcome.ZeroAttempts);
                because.ItsTrue("a zero interval is refused", outcome.ZeroInterval);
                because.ItsTrue("a negative backoff is refused", outcome.NegativeBackoff);
                because.ItsTrue("the defaults are accepted", !outcome.Defaults);
                because.ItsTrue("a null committer is refused", outcome.NullCommitter);
                because.ItsTrue("a flush interval past int.MaxValue milliseconds is refused at construction", outcome.HugeInterval);
                because.ItsTrue("so is such a dispose timeout", outcome.HugeDisposeTimeout);
                because.ItsTrue("and such a first backoff", outcome.HugeInitialBackoff);
                because.ItsTrue("and such a longest backoff", outcome.HugeMaxBackoff);
                because.ItsTrue("the longest wait itself is accepted", !outcome.LongestAccepted);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static LateAnswer LateAnswerTo(RecordingCommitter committer)
    {
        BatchCommittingLogger logger = new BatchCommittingLogger(committer, new RemoteLoggerOptions { BatchSize = 100, FlushInterval = Never, MaxAttempts = 1, DisposeTimeout = TimeSpan.FromMilliseconds(100) });
        int reports = 0;
        logger.BatchDropped += (_, _) => Interlocked.Increment(ref reports);
        logger.CommitLogEvent(Event("late one"));
        logger.CommitLogEvent(Event("late two"));
        logger.Dispose();
        bool answeredAfterDispose = committer.Attempts.Count == 1 && committer.Accepted.IsEmpty;
        // The store answers 400 ms in; wait well past it for the late answer to be settled.
        Thread.Sleep(1000);
        return new LateAnswer(committer.Accepted.Count, logger.SentBatchCount, logger.DroppedBatchCount, logger.DroppedBufferedEventCount, Volatile.Read(ref reports), answeredAfterDispose);
    }

    private static RemoteLoggerOptions Retrying(int attempts) => new RemoteLoggerOptions
    {
        BatchSize = 100,
        FlushInterval = Never,
        MaxAttempts = attempts,
        InitialBackoff = TimeSpan.FromMilliseconds(1),
        MaxBackoff = TimeSpan.FromMilliseconds(4)
    };

    private static LogEvent Event(string message) => new LogEvent { MessageSignature = message, Message = message, Severity = LogEventType.Information };

    private static string Messages(LogEventBatch batch) => string.Join(",", batch.Events.Select(e => e.MessageSignature));

    private static bool WaitFor(Func<bool> condition)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (watch.Elapsed < Patience)
        {
            if (condition())
            {
                return true;
            }
            Thread.Sleep(5);
        }
        return condition();
    }

    private static bool Throws<TException>(Action call) where TException : Exception
    {
        try
        {
            call();
            return false;
        }
        catch (TException)
        {
            return true;
        }
    }

    private static bool Refuses(RemoteLoggerOptions options)
    {
        try
        {
            options.Validate();
            return false;
        }
        catch (ArgumentOutOfRangeException)
        {
            return true;
        }
    }

    private static bool RefusesNullCommitter()
    {
        try
        {
            using (BatchCommittingLogger logger = new BatchCommittingLogger(null!))
            {
                return false;
            }
        }
        catch (ArgumentNullException)
        {
            return true;
        }
    }

    /// <summary>An <see cref="ILogEventBatchCommitter"/> that records every attempt and can fail, hold or hang.</summary>
    private sealed class RecordingCommitter : ILogEventBatchCommitter
    {
        public const string FailureMessage = "the store is down";
        private int _sends;

        public ConcurrentQueue<string> Attempts { get; } = new ConcurrentQueue<string>();
        public ConcurrentQueue<LogEventBatch> Accepted { get; } = new ConcurrentQueue<LogEventBatch>();
        public int FailuresBeforeSuccess { get; set; }
        public bool HoldFirstSend { get; init; }
        public bool Hang { get; set; }
        public bool HangIgnoringCancellation { get; set; }
        public bool StoreThenStallOnce { get; set; }
        public TimeSpan CancelLateAfter { get; set; }
        public TimeSpan AnswerLateAfter { get; set; }
        public bool LateAnswerFails { get; set; }
        public ConcurrentQueue<LogEventBatch> Stored { get; } = new ConcurrentQueue<LogEventBatch>();
        public TaskCompletionSource<bool> FirstSendStarted { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ReleaseFirstSend { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task CommitBatchAsync(LogEventBatch batch, CancellationToken cancellationToken)
        {
            Attempts.Enqueue(batch.BatchId);
            if (StoreThenStallOnce)
            {
                StoreThenStallOnce = false;
                Stored.Enqueue(batch);
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }
            if (AnswerLateAfter > TimeSpan.Zero)
            {
                // Answers once the time is up, whatever the cancellation says, as a store that already had the batch would.
                await Task.Delay(AnswerLateAfter).ConfigureAwait(false);
                if (LateAnswerFails)
                {
                    throw new InvalidOperationException(FailureMessage);
                }

                Accepted.Enqueue(batch);
                Stored.Enqueue(batch);
                return;
            }
            if (CancelLateAfter > TimeSpan.Zero)
            {
                await Task.Delay(CancelLateAfter).ConfigureAwait(false);
                throw new OperationCanceledException(cancellationToken);
            }
            if (Hang)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }
            if (HangIgnoringCancellation)
            {
                await Task.Delay(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
            }
            if (HoldFirstSend && Interlocked.Increment(ref _sends) == 1)
            {
                FirstSendStarted.TrySetResult(true);
                await ReleaseFirstSend.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            if (Attempts.Count(id => id == batch.BatchId) <= FailuresBeforeSuccess)
            {
                throw new InvalidOperationException(FailureMessage);
            }
            Accepted.Enqueue(batch);
            Stored.Enqueue(batch);
        }
    }

    private sealed record FullBatchOutcome(bool Arrived, int EventCount, string BatchId, string ApplicationName, string MachineName, string Messages);
    private sealed record IntervalOutcome(bool Arrived, int BatchCount, int Buffered);
    private sealed record SplitOutcome(int LargestBatch, string Messages, int DistinctIds, int BatchCount);
    private sealed record BufferOutcome(bool Held, long Dropped, int BufferedWhileHeld, string Sent);
    private sealed record RetryOutcome(int Attempts, int DistinctIds, int Accepted, long SentBatches, long DroppedBatches, int DroppedEvents);
    private sealed record DropOutcome(int AttemptsWhileDown, int Reports, int ReportedAttempts, string LastFailure, string ReportedMessages, long DroppedBatches, int BufferedAfterDrop, string SentAfterRecovery);
    private sealed record DisposeOutcome(int EventsSent, int Batches);
    private sealed record HangOutcome(TimeSpan Elapsed, int Attempts, long Dropped, int Buffered);
    private sealed record LateOutcome(int Buffered, int SendsAfterDispose);
    private sealed record CancelOutcome(bool Cancelled, int BufferedAfterCancel, string Sent, long Dropped, bool SameId);
    private sealed record StoredOutcome(int StoredCopies, int DistinctIds, int Events);
    private sealed record LateCancelOutcome(int BufferedAfterDispose, int BufferedLater, long Dropped, int Attempts);
    private sealed record SettingsOutcome(bool ZeroBatch, bool SmallBuffer, bool ZeroAttempts, bool ZeroInterval, bool NegativeBackoff, bool Defaults, bool NullCommitter,
        bool HugeInterval, bool HugeDisposeTimeout, bool HugeInitialBackoff, bool HugeMaxBackoff, bool LongestAccepted);
    private sealed record LateAnswer(int StoreAccepted, long SentBatches, long DroppedBatches, long DroppedEvents, int Reports, bool AnsweredAfterDispose);
    private sealed record LateAnswerOutcome(LateAnswer Accepted, LateAnswer Failed);
}
