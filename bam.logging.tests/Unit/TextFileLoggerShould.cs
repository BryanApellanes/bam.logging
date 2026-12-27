using Bam.Logging;
using Bam.Configuration;
using Bam.Test;

namespace Bam.Logging.Tests.Unit;

/// <summary>Covers <see cref="TextFileLogger"/>'s retention and folder handling (bam.logging#1).</summary>
[UnitTestMenu("TextFileLogger should", Selector = "tfl")]
public class TextFileLoggerShould
{
    private const string App = "tflapp";

    [UnitTest]
    public void KeepAtMostMaxFilesRemovingTheLowestNumbersFirst()
    {
        When.A<LogFolder>("has five of the logger's files, newest-modified first, among foreign files, with MaxFiles 3",
            () => LogFolder.Create(),
            folder =>
            {
                for (int number = 1; number <= 5; number++)
                {
                    folder.Write($"{App}_{number}.log", 10);
                    // Modification times run backwards, so mtime order would remove the wrong files.
                    System.IO.File.SetLastWriteTimeUtc(folder.PathOf($"{App}_{number}.log"), DateTime.UtcNow.AddHours(-number));
                }
                folder.WriteForeignFiles();
                TextFileLogger logger = new TextFileLogger(new StaticApplicationNameProvider(App), folder.Directory) { MaxFiles = 3 };
                string current = logger.File.Name;
                logger.StopLoggingThread();
                return new RetentionOutcome(current, folder.Names());
            })
            .TheTest
            .ShouldPass<RetentionOutcome>((because, outcome) =>
            {
                because.ItsTrue("the next number is used for the new file", outcome.Current == $"{App}_6.log");
                because.ItsTrue("the two highest-numbered old files stay, with the new file making three",
                    outcome.Remaining.Where(name => !LogFolder.ForeignNames.Contains(name)).SequenceEqual(new[] { $"{App}_4.log", $"{App}_5.log" }));
                because.ItsTrue("every foreign file survives", LogFolder.ForeignNames.All(outcome.Remaining.Contains));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepWithinMaxTotalBytes()
    {
        When.A<LogFolder>("has four 100-byte log files and MaxTotalBytes 250",
            () => LogFolder.Create(),
            folder =>
            {
                for (int number = 1; number <= 4; number++)
                {
                    folder.Write($"{App}_{number}.log", 100);
                }
                TextFileLogger logger = new TextFileLogger(new StaticApplicationNameProvider(App), folder.Directory) { MaxTotalBytes = 250 };
                string current = logger.File.Name;
                logger.StopLoggingThread();
                return new RetentionOutcome(current, folder.Names());
            })
            .TheTest
            .ShouldPass<RetentionOutcome>((because, outcome) =>
            {
                because.ItsTrue("the oldest two go and the newest two (200 bytes) stay", outcome.Remaining.SequenceEqual(new[] { $"{App}_3.log", $"{App}_4.log" }));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void MeetBothLimitsWhenBothAreSet()
    {
        When.A<LogFolder>("has four 100-byte log files, once with MaxFiles 4 and 350 bytes, once with MaxFiles 4 and 150 bytes",
            () => LogFolder.Create(),
            folder =>
            {
                LogFolder second = LogFolder.Create();
                for (int number = 1; number <= 4; number++)
                {
                    folder.Write($"{App}_{number}.log", 100);
                    second.Write($"{App}_{number}.log", 100);
                }
                TextFileLogger countBound = new TextFileLogger(new StaticApplicationNameProvider(App), folder.Directory) { MaxFiles = 4, MaxTotalBytes = 350 };
                TextFileLogger bytesBound = new TextFileLogger(new StaticApplicationNameProvider(App), second.Directory) { MaxFiles = 4, MaxTotalBytes = 150 };
                _ = countBound.File;
                _ = bytesBound.File;
                countBound.StopLoggingThread();
                bytesBound.StopLoggingThread();
                return new BothLimitsOutcome(folder.Names(), second.Names());
            })
            .TheTest
            .ShouldPass<BothLimitsOutcome>((because, outcome) =>
            {
                because.ItsTrue("when the count binds, only the oldest file goes", outcome.CountBound.SequenceEqual(new[] { $"{App}_2.log", $"{App}_3.log", $"{App}_4.log" }));
                because.ItsTrue("when the bytes bind, files go until the total fits", outcome.BytesBound.SequenceEqual(new[] { $"{App}_4.log" }));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void NeverRemoveTheFileItIsWriting()
    {
        When.A<LogFolder>("is written three events with MaxFiles 1 and MaxTotalBytes 1, then five events rolling every event with MaxFiles 2",
            () => LogFolder.Create(),
            folder =>
            {
                TextFileLogger single = new TextFileLogger(new StaticApplicationNameProvider(App), folder.Directory) { MaxFiles = 1, MaxTotalBytes = 1 };
                for (int index = 0; index < 3; index++)
                {
                    single.CommitLogEvent(new LogEvent { MessageSignature = $"single-{index}" });
                }
                single.StopLoggingThread();
                string singleText = System.IO.File.ReadAllText(folder.PathOf($"{App}_1.log"));

                LogFolder rolling = LogFolder.Create();
                TextFileLogger roller = new TextFileLogger(new StaticApplicationNameProvider(App), rolling.Directory) { MaxBytes = 1, MaxFiles = 2 };
                for (int index = 1; index <= 5; index++)
                {
                    roller.CommitLogEvent(new LogEvent { MessageSignature = $"roll-{index}" });
                }
                string next = roller.File.Name;
                roller.StopLoggingThread();
                string lastText = System.IO.File.Exists(rolling.PathOf($"{App}_5.log")) ? System.IO.File.ReadAllText(rolling.PathOf($"{App}_5.log")) : string.Empty;
                return new OpenFileOutcome(folder.Names(), singleText, rolling.Names(), next, lastText);
            })
            .TheTest
            .ShouldPass<OpenFileOutcome>((because, outcome) =>
            {
                because.ItsTrue("the only file, over both limits, is kept", outcome.SingleFolder.SequenceEqual(new[] { $"{App}_1.log" }));
                because.ItsTrue("and holds every event", outcome.SingleText.Contains("single-0") && outcome.SingleText.Contains("single-2"));
                because.ItsTrue("rolling keeps the last written file, with the next one making two", outcome.RollingFolder.SequenceEqual(new[] { $"{App}_5.log" }) && outcome.NextFile == $"{App}_6.log");
                because.ItsTrue("the kept file holds the last event", outcome.LastText.Contains("roll-5"));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepTheNewestFilesAcrossARestartAfterPruning()
    {
        When.A<LogFolder>("holds files 21 to 40 left by an earlier run, and a restarted logger with MaxFiles 20 rolls twice; then a two-run restart with MaxFiles 3",
            () => LogFolder.Create(),
            folder =>
            {
                for (int number = 21; number <= 40; number++)
                {
                    folder.Write($"{App}_{number}.log", 10);
                }
                TextFileLogger restarted = new TextFileLogger(new StaticApplicationNameProvider(App), folder.Directory) { MaxBytes = 1, MaxFiles = 20 };
                restarted.CommitLogEvent(new LogEvent { MessageSignature = "after-restart-1" });
                restarted.CommitLogEvent(new LogEvent { MessageSignature = "after-restart-2" });
                restarted.StopLoggingThread();

                LogFolder twoRuns = LogFolder.Create();
                TextFileLogger first = new TextFileLogger(new StaticApplicationNameProvider(App), twoRuns.Directory) { MaxBytes = 1, MaxFiles = 3 };
                for (int index = 1; index <= 5; index++)
                {
                    first.CommitLogEvent(new LogEvent { MessageSignature = $"run1-{index}" });
                }
                first.StopLoggingThread();
                TextFileLogger second = new TextFileLogger(new StaticApplicationNameProvider(App), twoRuns.Directory) { MaxBytes = 1, MaxFiles = 3 };
                second.CommitLogEvent(new LogEvent { MessageSignature = "run2-1" });
                second.CommitLogEvent(new LogEvent { MessageSignature = "run2-2" });
                second.StopLoggingThread();
                string newest = System.IO.File.Exists(twoRuns.PathOf($"{App}_7.log")) ? System.IO.File.ReadAllText(twoRuns.PathOf($"{App}_7.log")) : string.Empty;
                return new RestartOutcome(folder.Names(), twoRuns.Names(), newest);
            })
            .TheTest
            .ShouldPass<RestartOutcome>((because, outcome) =>
            {
                because.ItsTrue("the restarted logger's two files (41 and 42) survive", outcome.AfterRestart.Contains($"{App}_41.log") && outcome.AfterRestart.Contains($"{App}_42.log"));
                because.ItsTrue("the oldest files go instead (21 to 23)", !outcome.AfterRestart.Contains($"{App}_21.log") && !outcome.AfterRestart.Contains($"{App}_23.log") && outcome.AfterRestart.Contains($"{App}_24.log"));
                because.ItsTrue("numbers never fill a gap below the highest", outcome.AfterRestart.All(name => int.Parse(name[(App.Length + 1)..^4]) >= 24));
                because.ItsTrue("across two runs, the second run's files are the ones kept", outcome.TwoRuns.SequenceEqual(new[] { $"{App}_6.log", $"{App}_7.log" }));
                because.ItsTrue("and the newest holds the last event", outcome.Newest.Contains("run2-2"));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepTheNewestFileAcrossARestartWithOnlyAByteLimit()
    {
        When.A<LogFolder>("holds four 2,000-byte files 5 to 8 from an earlier run, and a restarted logger with only MaxTotalBytes 5,000 writes one event and rolls",
            () => LogFolder.Create(),
            folder =>
            {
                for (int number = 5; number <= 8; number++)
                {
                    folder.Write($"{App}_{number}.log", 2000);
                }
                TextFileLogger restarted = new TextFileLogger(new StaticApplicationNameProvider(App), folder.Directory) { MaxBytes = 1, MaxTotalBytes = 5000 };
                restarted.CommitLogEvent(new LogEvent { MessageSignature = "bytes-after-restart" });
                string next = restarted.File.Name;
                restarted.StopLoggingThread();
                string written = System.IO.File.Exists(folder.PathOf($"{App}_9.log")) ? System.IO.File.ReadAllText(folder.PathOf($"{App}_9.log")) : string.Empty;
                return new ByteRestartOutcome(folder.Names(), next, written, new FileInfo(folder.PathOf($"{App}_9.log")).Exists ? new FileInfo(folder.PathOf($"{App}_9.log")).Length : -1);
            })
            .TheTest
            .ShouldPass<ByteRestartOutcome>((because, outcome) =>
            {
                because.ItsTrue("the restarted run writes past the highest number (9)", outcome.Written.Contains("bytes-after-restart"));
                because.ItsTrue("and rolls to 10", outcome.Next == $"{App}_10.log");
                because.ItsTrue($"the file it wrote ({outcome.WrittenBytes} bytes) survives the byte limit", outcome.Remaining.Contains($"{App}_9.log") && outcome.WrittenBytes < 1000);
                because.ItsTrue("the earlier run's oldest files go first", !outcome.Remaining.Contains($"{App}_5.log") && !outcome.Remaining.Contains($"{App}_6.log"));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepEveryFileByDefault()
    {
        When.A<LogFolder>("has five log files and no limits",
            () => LogFolder.Create(),
            folder =>
            {
                for (int number = 1; number <= 5; number++)
                {
                    folder.Write($"{App}_{number}.log", 100);
                }
                TextFileLogger logger = new TextFileLogger(new StaticApplicationNameProvider(App), folder.Directory);
                string current = logger.File.Name;
                logger.StopLoggingThread();
                return new RetentionOutcome(current, folder.Names());
            })
            .TheTest
            .ShouldPass<RetentionOutcome>((because, outcome) =>
            {
                because.ItsTrue("all five stay", outcome.Remaining.Length == 5);
                because.ItsTrue("the next number is used", outcome.Current == $"{App}_6.log");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void FailClearlyWhenTheFolderCannotBeCreated()
    {
        When.A<LogFolder>("is given a log folder under a regular file",
            () => LogFolder.Create(),
            folder =>
            {
                folder.Write("blocker", 1);
                DirectoryInfo impossible = new DirectoryInfo(Path.Combine(folder.PathOf("blocker"), "logs"));
                try
                {
                    TextFileLogger logger = new TextFileLogger(new StaticApplicationNameProvider(App), impossible);
                    logger.StopLoggingThread();
                    return new FailureOutcome(null, string.Empty, impossible.FullName);
                }
                catch (Exception ex)
                {
                    return new FailureOutcome(ex.GetType().Name, ex.Message, impossible.FullName);
                }
            })
            .TheTest
            .ShouldPass<FailureOutcome>((because, outcome) =>
            {
                because.ItsTrue("construction fails with InvalidOperationException", outcome.ExceptionType == nameof(InvalidOperationException));
                because.ItsTrue("the message names the folder", outcome.Message.Contains(outcome.Folder));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void UseTheGivenFolderWithoutReadingTheDefault()
    {
        When.A<LogFolder>("writes and rolls through a logger given a folder, and through one that isn't",
            () => LogFolder.Create(),
            folder =>
            {
                CountingLogger given = new CountingLogger(folder.Directory, folder.PathOf("unused-default")) { MaxBytes = 1 };
                for (int index = 0; index < 3; index++)
                {
                    given.CommitLogEvent(new LogEvent { MessageSignature = $"given-{index}" });
                }
                given.StopLoggingThread();

                LogFolder fallback = LogFolder.Create();
                CountingLogger unset = new CountingLogger(null, fallback.Directory.FullName);
                int beforeWrite = unset.DefaultReads;
                unset.CommitLogEvent(new LogEvent { MessageSignature = "fallback-0" });
                unset.CommitLogEvent(new LogEvent { MessageSignature = "fallback-1" });
                unset.StopLoggingThread();
                return new FolderOutcome(given.DefaultReads, folder.Names().Length, Directory.Exists(folder.PathOf("unused-default")),
                    beforeWrite, unset.DefaultReads, fallback.Names());
            })
            .TheTest
            .ShouldPass<FolderOutcome>((because, outcome) =>
            {
                because.ItsTrue("a logger given a folder never reads the default", outcome.GivenDefaultReads == 0 && !outcome.DefaultCreated);
                because.ItsTrue("it writes and rolls in the given folder", outcome.GivenFileCount == 3);
                because.ItsTrue("an unset logger doesn't read the default at construction", outcome.UnsetReadsBeforeWrite == 0);
                because.ItsTrue("it reads the default once, when it first writes", outcome.UnsetReadsAfterWrite == 1);
                because.ItsTrue("and writes there", outcome.FallbackFiles.SequenceEqual(new[] { $"{App}_1.log" }));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RemoveFilesOlderThanMaxFileAge()
    {
        When.A<LogFolder>("has four of the logger's files aged 10 days, 8 days, 2 days and 1 hour, and old foreign files, with MaxFileAge 7 days",
            () => LogFolder.Create(),
            folder =>
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                TimeSpan[] ages = { TimeSpan.FromDays(10), TimeSpan.FromDays(8), TimeSpan.FromDays(2), TimeSpan.FromHours(1) };
                for (int number = 1; number <= ages.Length; number++)
                {
                    folder.Write($"{App}_{number}.log", 10);
                    folder.Age($"{App}_{number}.log", now - ages[number - 1]);
                }
                folder.WriteForeignFiles();
                foreach (string name in LogFolder.ForeignNames)
                {
                    folder.Age(name, now.AddDays(-30));
                }
                TextFileLogger logger = new TextFileLogger(new StaticApplicationNameProvider(App), folder.Directory) { MaxFileAge = TimeSpan.FromDays(7), Clock = new ManualClock(now) };
                string current = logger.File.Name;
                logger.StopLoggingThread();
                return new RetentionOutcome(current, folder.Names());
            })
            .TheTest
            .ShouldPass<RetentionOutcome>((because, outcome) =>
            {
                because.ItsTrue("the next number is used for the new file", outcome.Current == $"{App}_5.log");
                because.ItsTrue("the files older than 7 days go and the newer ones stay",
                    outcome.Remaining.Where(name => !LogFolder.ForeignNames.Contains(name)).SequenceEqual(new[] { $"{App}_3.log", $"{App}_4.log" }));
                because.ItsTrue("every foreign file survives, however old", LogFolder.ForeignNames.All(outcome.Remaining.Contains));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepFilesOfAnyAgeWhenMaxFileAgeIsUnset()
    {
        When.A<LogFolder>("has three of the logger's files aged ten years and no limits",
            () => LogFolder.Create(),
            folder =>
            {
                for (int number = 1; number <= 3; number++)
                {
                    folder.Write($"{App}_{number}.log", 10);
                    folder.Age($"{App}_{number}.log", DateTimeOffset.UtcNow.AddYears(-10));
                }
                TextFileLogger logger = new TextFileLogger(new StaticApplicationNameProvider(App), folder.Directory);
                bool unset = !logger.MaxFileAge.HasValue;
                logger.CommitLogEvent(new LogEvent { MessageSignature = "unset-age" });
                string current = logger.File.Name;
                logger.StopLoggingThread();
                return new UnsetAgeOutcome(unset, current, folder.Names());
            })
            .TheTest
            .ShouldPass<UnsetAgeOutcome>((because, outcome) =>
            {
                because.ItsTrue("MaxFileAge is unset by default", outcome.Unset);
                because.ItsTrue("every old file stays, with the new file making four",
                    outcome.Remaining.SequenceEqual(new[] { $"{App}_1.log", $"{App}_2.log", $"{App}_3.log", $"{App}_4.log" }));
                because.ItsTrue("the next number is used", outcome.Current == $"{App}_4.log");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void AgeOutFilesBetweenRollsAtMostHourlyButNeverTheCurrentFile()
    {
        When.A<LogFolder>("has a 12-hour-old file, MaxFileAge 1 day and a clock, 12 hours ahead of the files, moved on between writes that never roll",
            () => LogFolder.Create(),
            folder =>
            {
                // The clock runs 12 hours ahead of the file system, so the file being written looks older than
                // MaxFileAge by its last write while it was started less than MaxFileAge ago (no age roll).
                DateTimeOffset start = DateTimeOffset.UtcNow.AddHours(12);
                ManualClock clock = new ManualClock(start);
                folder.Write($"{App}_1.log", 10);
                folder.Age($"{App}_1.log", start.AddHours(-12));
                TextFileLogger logger = new TextFileLogger(new StaticApplicationNameProvider(App), folder.Directory) { MaxFileAge = TimeSpan.FromDays(1), Clock = clock };

                logger.CommitLogEvent(new LogEvent { MessageSignature = "first" });
                string[] afterFirst = folder.Names();

                // Now old enough to go, but the next check isn't due for an hour.
                folder.Age($"{App}_1.log", start.AddDays(-3));
                clock.Now = start.AddMinutes(30);
                logger.CommitLogEvent(new LogEvent { MessageSignature = "second" });
                string[] beforeDue = folder.Names();

                // 20 hours on, the file being written was last written over a day ago by the clock.
                clock.Now = start.AddHours(20);
                logger.CommitLogEvent(new LogEvent { MessageSignature = "third" });
                string[] afterDue = folder.Names();
                string current = logger.File.Name;
                logger.StopLoggingThread();
                string currentText = System.IO.File.ReadAllText(folder.PathOf(current));
                return new PeriodicAgeOutcome(afterFirst, beforeDue, afterDue, current, currentText);
            })
            .TheTest
            .ShouldPass<PeriodicAgeOutcome>((because, outcome) =>
            {
                because.ItsTrue("a 12-hour-old file stays at start-up", outcome.AfterFirst.SequenceEqual(new[] { $"{App}_1.log", $"{App}_2.log" }));
                because.ItsTrue("within the hour no age check runs", outcome.BeforeDue.SequenceEqual(new[] { $"{App}_1.log", $"{App}_2.log" }));
                because.ItsTrue("once due, a write removes the old file", outcome.AfterDue.SequenceEqual(new[] { $"{App}_2.log" }));
                because.ItsTrue("the file being written is kept and still used", outcome.Current == $"{App}_2.log");
                because.ItsTrue("and holds every event", outcome.CurrentText.Contains("first") && outcome.CurrentText.Contains("third"));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void AgeOutFilesOnEveryRoll()
    {
        When.A<LogFolder>("has a 12-hour-old file, MaxFileAge 1 day and rolls on every event, the file aging before the second",
            () => LogFolder.Create(),
            folder =>
            {
                DateTimeOffset start = DateTimeOffset.UtcNow;
                ManualClock clock = new ManualClock(start);
                folder.Write($"{App}_1.log", 10);
                folder.Age($"{App}_1.log", start.AddHours(-12));
                TextFileLogger logger = new TextFileLogger(new StaticApplicationNameProvider(App), folder.Directory) { MaxBytes = 1, MaxFileAge = TimeSpan.FromDays(1), Clock = clock };

                logger.CommitLogEvent(new LogEvent { MessageSignature = "first" });
                string[] afterFirst = folder.Names();

                // Five minutes on the periodic check isn't due, so only the roll can remove it.
                folder.Age($"{App}_1.log", start.AddDays(-2));
                clock.Now = start.AddMinutes(5);
                logger.CommitLogEvent(new LogEvent { MessageSignature = "second" });
                string[] afterRoll = folder.Names();
                string next = logger.File.Name;
                logger.StopLoggingThread();
                return new RollAgeOutcome(afterFirst, afterRoll, next);
            })
            .TheTest
            .ShouldPass<RollAgeOutcome>((because, outcome) =>
            {
                because.ItsTrue("the young file survives the first roll", outcome.AfterFirst.SequenceEqual(new[] { $"{App}_1.log", $"{App}_2.log" }));
                because.ItsTrue("the next roll removes it once it is older than MaxFileAge, keeping the recent files",
                    outcome.AfterRoll.SequenceEqual(new[] { $"{App}_2.log", $"{App}_3.log" }));
                because.ItsTrue("the logger moves on to the next number", outcome.Next == $"{App}_4.log");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RollACurrentFileOlderThanMaxFileAgeSoItCanBeRemoved()
    {
        When.A<LogFolder>("is written by a quiet logger with MaxFileAge 1 day: at start, 12 hours on, just past a day, then 36 hours on",
            () => LogFolder.Create(),
            folder =>
            {
                DateTimeOffset start = DateTimeOffset.UtcNow;
                ManualClock clock = new ManualClock(start);
                TextFileLogger logger = new TextFileLogger(new StaticApplicationNameProvider(App), folder.Directory) { MaxFileAge = TimeSpan.FromDays(1), Clock = clock };

                logger.CommitLogEvent(new LogEvent { MessageSignature = "first" });
                clock.Now = start.AddHours(12);
                logger.CommitLogEvent(new LogEvent { MessageSignature = "second" });
                // The file system doesn't follow the manual clock: date the last write as the clock sees it.
                folder.Age($"{App}_1.log", start.AddHours(12));

                clock.Now = start.AddDays(1).AddMinutes(1);
                logger.CommitLogEvent(new LogEvent { MessageSignature = "third" });
                string[] afterRoll = folder.Names();
                string rolledTo = logger.File.Name;
                string firstFileText = System.IO.File.ReadAllText(folder.PathOf($"{App}_1.log"));
                string secondFileText = System.IO.File.ReadAllText(folder.PathOf($"{App}_2.log"));

                // The first line was written at start; this is within 2 x MaxFileAge + 1 hour of it.
                clock.Now = start.AddHours(36).AddMinutes(2);
                logger.CommitLogEvent(new LogEvent { MessageSignature = "fourth" });
                string[] afterPrune = folder.Names();
                logger.StopLoggingThread();
                return new AgeRollOutcome(afterRoll, rolledTo, firstFileText, secondFileText, afterPrune);
            })
            .TheTest
            .ShouldPass<AgeRollOutcome>((because, outcome) =>
            {
                because.ItsTrue("the write after a day goes to a new file, and the old one stays while it is young", outcome.AfterRoll.SequenceEqual(new[] { $"{App}_1.log", $"{App}_2.log" }) && outcome.RolledTo == $"{App}_2.log");
                because.ItsTrue("the old file holds only the lines written before the roll", outcome.FirstFileText.Contains("first") && outcome.FirstFileText.Contains("second") && !outcome.FirstFileText.Contains("third"));
                because.ItsTrue("the new file holds the line that rolled it", outcome.SecondFileText.Contains("third"));
                because.ItsTrue("once its last write is over a day old, the next due check removes the old file", outcome.AfterPrune.SequenceEqual(new[] { $"{App}_2.log" }));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepLoggingAndCountingWithTheLargestMaxFileAge()
    {
        When.A<LogFolder>("has three old files, MaxFileAge TimeSpan.MaxValue, MaxFiles 2 and a roll on every event, then four events",
            () => LogFolder.Create(),
            folder =>
            {
                for (int number = 1; number <= 3; number++)
                {
                    folder.Write($"{App}_{number}.log", 10);
                    folder.Age($"{App}_{number}.log", DateTimeOffset.UtcNow.AddYears(-10));
                }
                TextFileLogger logger = new TextFileLogger(new StaticApplicationNameProvider(App), folder.Directory) { MaxBytes = 1, MaxFiles = 2, MaxFileAge = TimeSpan.MaxValue };
                string? failure = null;
                string firstText = string.Empty;
                try
                {
                    logger.CommitLogEvent(new LogEvent { MessageSignature = "event-1" });
                    firstText = System.IO.File.ReadAllText(folder.PathOf($"{App}_4.log"));
                    for (int index = 2; index <= 4; index++)
                    {
                        logger.CommitLogEvent(new LogEvent { MessageSignature = $"event-{index}" });
                    }
                }
                catch (Exception exception)
                {
                    failure = exception.GetType().Name + ": " + exception.Message;
                }
                logger.StopLoggingThread();
                return new LargestAgeOutcome(failure, firstText, folder.Names());
            })
            .TheTest
            .ShouldPass<LargestAgeOutcome>((because, outcome) =>
            {
                because.ItsTrue($"no commit throws ({outcome.Failure})", outcome.Failure is null);
                because.ItsTrue("the first event is written", outcome.FirstText.Contains("event-1"));
                because.ItsTrue("MaxFiles still applies: only the last written file stays, with the next one making two", outcome.Remaining.SequenceEqual(new[] { $"{App}_7.log" }));
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void RefuseAZeroOrNegativeMaxFileAge()
    {
        When.A<TextFileLogger>("is given a MaxFileAge of zero, of minus one second, then null",
            () => new TextFileLogger(new StaticApplicationNameProvider(App)),
            logger =>
            {
                string? zero = null;
                string? negative = null;
                try
                {
                    logger.MaxFileAge = TimeSpan.Zero;
                }
                catch (ArgumentOutOfRangeException exception)
                {
                    zero = exception.ParamName;
                }
                try
                {
                    logger.MaxFileAge = TimeSpan.FromSeconds(-1);
                }
                catch (ArgumentOutOfRangeException exception)
                {
                    negative = exception.ParamName;
                }
                logger.MaxFileAge = TimeSpan.FromDays(1);
                logger.MaxFileAge = null;
                return new AgeRefusalOutcome(zero, negative, logger.MaxFileAge.HasValue);
            })
            .TheTest
            .ShouldPass<AgeRefusalOutcome>((because, outcome) =>
            {
                because.ItsTrue("zero is refused", outcome.Zero is not null);
                because.ItsTrue("a negative age is refused", outcome.Negative is not null);
                because.ItsFalse("null turns the age limit off again", outcome.StillSet);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    /// <summary>A clock a test sets by hand.</summary>
    private sealed class ManualClock : TimeProvider
    {
        public ManualClock(DateTimeOffset now)
        {
            Now = now;
        }

        public DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>A temporary folder that tests fill with files and read back by name.</summary>
    private sealed class LogFolder
    {
        public static readonly string[] ForeignNames = { "other_1.log", $"{App}_1.log.bak", $"{App}_x.log", $"{App}_2.txt", "notes.txt" };

        private LogFolder(DirectoryInfo directory)
        {
            Directory = directory;
        }

        public DirectoryInfo Directory { get; }

        public static LogFolder Create()
        {
            DirectoryInfo directory = new DirectoryInfo(Path.Combine(Path.GetTempPath(), "bam-tfl-" + Guid.NewGuid().ToString("N")));
            directory.Create();
            return new LogFolder(directory);
        }

        public string PathOf(string name) => Path.Combine(Directory.FullName, name);

        public void Write(string name, int bytes) => System.IO.File.WriteAllText(PathOf(name), new string('x', bytes));

        public void Age(string name, DateTimeOffset lastWrite) => System.IO.File.SetLastWriteTimeUtc(PathOf(name), lastWrite.UtcDateTime);

        public void WriteForeignFiles()
        {
            foreach (string name in ForeignNames)
            {
                Write(name, 1000);
            }
        }

        public string[] Names() => Directory.GetFiles().Select(file => file.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray();
    }

    /// <summary>Counts reads of the default folder, which a test points somewhere harmless.</summary>
    private sealed class CountingLogger : TextFileLogger
    {
        private readonly string _default;

        public CountingLogger(DirectoryInfo? folder, string defaultFolder)
            : base(new StaticApplicationNameProvider(App))
        {
            _default = defaultFolder;
            if (folder != null)
            {
                Folder = folder;
            }
        }

        public int DefaultReads { get; private set; }

        protected override string DefaultFolder()
        {
            DefaultReads++;
            return _default;
        }
    }

    private sealed record RetentionOutcome(string Current, string[] Remaining);

    private sealed record UnsetAgeOutcome(bool Unset, string Current, string[] Remaining);

    private sealed record PeriodicAgeOutcome(string[] AfterFirst, string[] BeforeDue, string[] AfterDue, string Current, string CurrentText);

    private sealed record RollAgeOutcome(string[] AfterFirst, string[] AfterRoll, string Next);

    private sealed record AgeRollOutcome(string[] AfterRoll, string RolledTo, string FirstFileText, string SecondFileText, string[] AfterPrune);

    private sealed record LargestAgeOutcome(string? Failure, string FirstText, string[] Remaining);

    private sealed record AgeRefusalOutcome(string? Zero, string? Negative, bool StillSet);

    private sealed record RestartOutcome(string[] AfterRestart, string[] TwoRuns, string Newest);

    private sealed record ByteRestartOutcome(string[] Remaining, string Next, string Written, long WrittenBytes);

    private sealed record BothLimitsOutcome(string[] CountBound, string[] BytesBound);

    private sealed record OpenFileOutcome(string[] SingleFolder, string SingleText, string[] RollingFolder, string NextFile, string LastText);

    private sealed record FailureOutcome(string? ExceptionType, string Message, string Folder);

    private sealed record FolderOutcome(int GivenDefaultReads, int GivenFileCount, bool DefaultCreated, int UnsetReadsBeforeWrite, int UnsetReadsAfterWrite, string[] FallbackFiles);
}
