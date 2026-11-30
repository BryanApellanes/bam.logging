using Bam.Logging;
using Bam.Test;
using Newtonsoft.Json;

namespace Bam.Logging.Tests.Unit;

/// <summary>Covers <see cref="LogEventBatch"/>, the wire unit remote loggers forward (bam.logging#3).</summary>
[UnitTestMenu("LogEventBatch should", Selector = "leb")]
public class LogEventBatchShould
{
    [UnitTest]
    public void GiveAnIdOnlyWhenAClientCreatesOne()
    {
        When.A<LogEventBatch>("is created by the factory twice, and once with no arguments",
            () => LogEventBatch.Create("app", "1.0.0+abc", "box", new[] { new LogEvent { MessageSignature = "one" } }),
            first =>
            {
                LogEventBatch second = LogEventBatch.Create("app", null, "box", Array.Empty<LogEvent>());
                LogEventBatch bare = new LogEventBatch();
                return new IdOutcome(first.BatchId, second.BatchId, bare.BatchId, first.ApplicationName, first.ApplicationVersion,
                    first.MachineName, first.Events.Length, bare.ApplicationName, bare.MachineName, bare.ApplicationVersion, bare.Events);
            })
            .TheTest
            .ShouldPass<IdOutcome>((because, outcome) =>
            {
                because.ItsTrue("the factory gives an id", !string.IsNullOrWhiteSpace(outcome.FirstId));
                because.ItsTrue("each created batch gets its own id", outcome.FirstId != outcome.SecondId);
                because.ItsTrue("the id is a Cuid, which starts with 'c'", outcome.FirstId.StartsWith('c'));
                because.ItsTrue("a batch built without the factory has an empty id, not a made-up one", outcome.BareId == string.Empty);
                because.ItsTrue("the factory sets every field", outcome.FirstApplication == "app" && outcome.FirstVersion == "1.0.0+abc" && outcome.FirstMachine == "box" && outcome.FirstEventCount == 1);
                because.ItsTrue("a bare batch's names are empty, not null", outcome.BareApplication == string.Empty && outcome.BareMachine == string.Empty);
                because.ItsTrue("a bare batch's version is unset", outcome.BareVersion is null);
                because.ItsTrue("a bare batch's events are an empty array, not null", outcome.BareEvents is not null && outcome.BareEvents.Length == 0);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void NeverHoldNullsReadFromTheWire()
    {
        When.A<LogEventBatchShould>("reads a payload of nulls, and one with no id, through Newtonsoft and System.Text.Json",
            () => this,
            _ =>
            {
                string nulls = "{\"BatchId\":null,\"ApplicationName\":null,\"ApplicationVersion\":null,\"MachineName\":null,\"Events\":null}";
                string noId = "{\"ApplicationName\":\"app\",\"Events\":[null]}";
                LogEventBatch newtonsoftNulls = JsonConvert.DeserializeObject<LogEventBatch>(nulls)!;
                LogEventBatch systemTextNulls = System.Text.Json.JsonSerializer.Deserialize<LogEventBatch>(nulls)!;
                LogEventBatch newtonsoftNoId = JsonConvert.DeserializeObject<LogEventBatch>(noId)!;
                LogEventBatch systemTextNoId = System.Text.Json.JsonSerializer.Deserialize<LogEventBatch>(noId)!;
                return new WireOutcome(Shape(newtonsoftNulls), Shape(systemTextNulls),
                    newtonsoftNoId.BatchId, systemTextNoId.BatchId,
                    newtonsoftNoId.Events.Length == 1 && newtonsoftNoId.Events[0] is null,
                    systemTextNoId.Events.Length == 1 && systemTextNoId.Events[0] is null);
            })
            .TheTest
            .ShouldPass<WireOutcome>((because, outcome) =>
            {
                const string empty = "id=[] app=[] version=<null> machine=[] events=0";
                because.ItsTrue("Newtonsoft turns every null into an empty value, except the version", outcome.NewtonsoftNulls == empty);
                because.ItsTrue("System.Text.Json does the same", outcome.SystemTextNulls == empty);
                because.ItsTrue("a payload with no id reads as an empty id under Newtonsoft, for the store to refuse", outcome.NewtonsoftNoId == string.Empty);
                because.ItsTrue("and under System.Text.Json", outcome.SystemTextNoId == string.Empty);
                because.ItsTrue("a null event element reaches the store as null under Newtonsoft (documented)", outcome.NewtonsoftNullElement);
                because.ItsTrue("and under System.Text.Json", outcome.SystemTextNullElement);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void KeepEveryBatchAndEventFieldThroughEitherJsonSerializer()
    {
        When.A<LogEventBatch>("with two fully populated events is serialized and read back with Newtonsoft and System.Text.Json",
            () => new LogEventBatch
            {
                BatchId = "cbatch0001",
                ApplicationName = "app",
                ApplicationVersion = "1.0.0+abc123",
                MachineName = "box",
                Events = new[]
                {
                    FullEvent("first {0} {1}", new string?[] { "1", null }, LogEventType.Information, 11, 101, new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc)),
                    FullEvent("second", Array.Empty<string?>(), LogEventType.Error, 12, 102, new DateTime(2026, 11, 30, 12, 0, 1, DateTimeKind.Utc))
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
                because.ItsTrue("Newtonsoft keeps every field, the null variable value and the event order", outcome.Newtonsoft == outcome.Original);
                because.ItsTrue("System.Text.Json keeps every field, the null variable value and the event order", outcome.SystemText == outcome.Original);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private static LogEvent FullEvent(string signature, string?[] values, LogEventType severity, int eventId, int threadId, DateTime time)
    {
        return new LogEvent
        {
            Source = "source-" + eventId,
            Message = "message-" + eventId,
            Computer = "computer-" + eventId,
            Severity = severity,
            Category = "category-" + eventId,
            EventID = eventId,
            User = "user-" + eventId,
            Time = time,
            MessageSignature = signature,
            MessageVariableValues = values,
            StackTrace = "stack-" + eventId,
            ProcessId = 4242,
            ThreadId = threadId,
            ApplicationVersion = "event-version-" + eventId
        };
    }

    private static string Text(string? value) => value is null ? "<null>" : "[" + value + "]";

    private static string Shape(LogEventBatch batch)
    {
        return $"id={Text(batch.BatchId)} app={Text(batch.ApplicationName)} version={Text(batch.ApplicationVersion)} machine={Text(batch.MachineName)} events={batch.Events.Length}";
    }

    private static string Summary(LogEventBatch batch)
    {
        IEnumerable<string> events = batch.Events.Select(e =>
            $"source={Text(e.Source)} message={Text(e.Message)} computer={Text(e.Computer)} severity={e.Severity} category={Text(e.Category)} " +
            $"id={e.EventID} user={Text(e.User)} time={e.Time.ToUniversalTime():O} signature={Text(e.MessageSignature)} " +
            $"values=({string.Join(",", (e.MessageVariableValues ?? Array.Empty<string?>()).Select(Text))}) stack={Text(e.StackTrace)} " +
            $"pid={e.ProcessId} thread={e.ThreadId} version={Text(e.ApplicationVersion)}");
        return Shape(batch) + " | " + string.Join(" | ", events);
    }

    private sealed record IdOutcome(string FirstId, string SecondId, string BareId, string FirstApplication, string? FirstVersion,
        string FirstMachine, int FirstEventCount, string BareApplication, string BareMachine, string? BareVersion, LogEvent[] BareEvents);

    private sealed record WireOutcome(string NewtonsoftNulls, string SystemTextNulls, string NewtonsoftNoId, string SystemTextNoId,
        bool NewtonsoftNullElement, bool SystemTextNullElement);

    private sealed record RoundTripOutcome(string Original, string Newtonsoft, string SystemText);
}
