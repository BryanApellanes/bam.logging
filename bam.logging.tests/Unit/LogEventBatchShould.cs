using Bam.Logging;
using Bam.Test;
using Newtonsoft.Json;

namespace Bam.Logging.Tests.Unit;

/// <summary>Covers <see cref="LogEventBatch"/>, the wire unit remote loggers forward (bam.logging#3).</summary>
[UnitTestMenu("LogEventBatch should", Selector = "leb")]
public class LogEventBatchShould
{
    [UnitTest]
    public void StartWithAFreshIdAndNoNulls()
    {
        When.A<LogEventBatch>("is created twice with no arguments",
            () => new LogEventBatch(),
            first =>
            {
                LogEventBatch second = new LogEventBatch();
                return new DefaultsOutcome(first.BatchId, second.BatchId, first.ApplicationName, first.MachineName,
                    first.ApplicationVersion, first.Events);
            })
            .TheTest
            .ShouldPass<DefaultsOutcome>((because, outcome) =>
            {
                because.ItsTrue("it has an id", !string.IsNullOrWhiteSpace(outcome.FirstId));
                because.ItsTrue("each batch gets its own id", outcome.FirstId != outcome.SecondId);
                because.ItsTrue("the id is a Cuid, which starts with 'c'", outcome.FirstId.StartsWith('c'));
                because.ItsTrue("the names are empty, not null", outcome.ApplicationName == string.Empty && outcome.MachineName == string.Empty);
                because.ItsTrue("the version is unset until the client sets it", outcome.ApplicationVersion is null);
                because.ItsTrue("the events are an empty array, not null", outcome.Events is not null && outcome.Events.Length == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepEveryFieldThroughEitherJsonSerializer()
    {
        When.A<LogEventBatch>("is serialized and read back with Newtonsoft and System.Text.Json",
            () => new LogEventBatch
            {
                BatchId = "cbatch0001",
                ApplicationName = "app",
                ApplicationVersion = "1.0.0+abc123",
                MachineName = "box",
                Events = new[]
                {
                    new LogEvent { MessageSignature = "first {0}", MessageVariableValues = new string?[] { "1" }, Message = "first 1", Severity = LogEventType.Information },
                    new LogEvent { MessageSignature = "second", MessageVariableValues = Array.Empty<string?>(), Message = "second", Severity = LogEventType.Error }
                }
            },
            batch =>
            {
                LogEventBatch newtonsoft = JsonConvert.DeserializeObject<LogEventBatch>(JsonConvert.SerializeObject(batch))!;
                LogEventBatch systemText = System.Text.Json.JsonSerializer.Deserialize<LogEventBatch>(System.Text.Json.JsonSerializer.Serialize(batch))!;
                return new RoundTripOutcome(Summary(batch), Summary(newtonsoft), Summary(systemText));
            })
            .TheTest
            .ShouldPass<RoundTripOutcome>((because, outcome) =>
            {
                because.ItsTrue("Newtonsoft keeps every field and the event order", outcome.Newtonsoft == outcome.Original);
                because.ItsTrue("System.Text.Json keeps every field and the event order", outcome.SystemText == outcome.Original);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static string Summary(LogEventBatch batch)
    {
        IEnumerable<string> events = batch.Events.Select(e => $"{e.MessageSignature}|{string.Join(",", e.MessageVariableValues ?? Array.Empty<string?>())}|{e.Message}|{e.Severity}");
        return $"{batch.BatchId};{batch.ApplicationName};{batch.ApplicationVersion};{batch.MachineName};{string.Join(";", events)}";
    }

    private sealed record DefaultsOutcome(string FirstId, string SecondId, string ApplicationName, string MachineName, string? ApplicationVersion, LogEvent[] Events);

    private sealed record RoundTripOutcome(string Original, string Newtonsoft, string SystemText);
}
