using System.Text.Json;
using System.Text.Json.Nodes;
using NanoBpm.DotNet.Internal;

namespace NanoBpm.DotNet.Tests;

public class VariablesSerializerTests
{
    private sealed class Order
    {
        public string? OrderId { get; set; }
        public decimal Amount { get; set; }
    }

    private static string Json(object? value, JsonSerializerOptions? options = null) =>
        VariablesSerializer.Serialize(value, options)!.Value.GetRawText();

    [Fact]
    public void Null_IsNoVariables() => Assert.Null(VariablesSerializer.Serialize(null, null));

    [Fact]
    public void AnonymousObject_KeepsPropertyNames() =>
        Assert.Equal("{\"OrderId\":\"A\",\"amount\":3}", Json(new { OrderId = "A", amount = 3 }));

    [Fact]
    public void Poco_AndNamingPolicy()
    {
        Assert.Equal("{\"OrderId\":\"A\",\"Amount\":1.5}", Json(new Order { OrderId = "A", Amount = 1.5m }));
        Assert.Equal("{\"orderId\":\"A\",\"amount\":1.5}", Json(new Order { OrderId = "A", Amount = 1.5m }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    }

    [Fact]
    public void Dictionary() =>
        Assert.Equal("{\"a\":1,\"b\":null,\"c\":[1,2]}", Json(new Dictionary<string, object?> { ["a"] = 1, ["b"] = null, ["c"] = new[] { 1, 2 } }));

    [Fact]
    public void JsonObject_JsonElement_JsonDocument()
    {
        Assert.Equal("{\"x\":true}", Json(new JsonObject { ["x"] = true }));
        using var doc = JsonDocument.Parse("{\"y\":[1]}");
        Assert.Equal("{\"y\":[1]}", Json(doc.RootElement));
        Assert.Equal("{\"y\":[1]}", Json(doc));
        var detached = VariablesSerializer.Serialize(doc.RootElement, null)!.Value;
        doc.Dispose();
        Assert.Equal("{\"y\":[1]}", detached.GetRawText()); // survives the caller's document
    }

    [Fact]
    public void NonObjects_AreRejected()
    {
        Assert.Throws<ArgumentException>(() => VariablesSerializer.Serialize(42, null));
        Assert.Throws<ArgumentException>(() => VariablesSerializer.Serialize("{\"a\":1}", null));
        Assert.Throws<ArgumentException>(() => VariablesSerializer.Serialize(new[] { 1 }, null));
        Assert.Throws<ArgumentException>(() => VariablesSerializer.Serialize(new JsonArray(1), null));
        Assert.Throws<ArgumentException>(() => VariablesSerializer.Serialize(JsonValue.Create(5), null));
        Assert.Throws<ArgumentException>(() => VariablesSerializer.Serialize(JsonDocument.Parse("null").RootElement, null));
        var ex = Assert.Throws<ArgumentException>(() => VariablesSerializer.Serialize(new { t = typeof(string) }, null));
        Assert.Contains("could not be serialized", ex.Message);
        Assert.Equal("variables", ex.ParamName);
    }

    [Fact]
    public void Write_SkipsNull()
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            VariablesSerializer.Write(w, "variables", null);
            VariablesSerializer.Write(w, "v", VariablesSerializer.Serialize(new { a = 1 }, null));
            w.WriteEndObject();
        }
        Assert.Equal("{\"v\":{\"a\":1}}", System.Text.Encoding.UTF8.GetString(stream.ToArray()));
    }
}

public class VariableAccessTests
{
    private static ProcessInstance Instance(string variablesJson) =>
        ModelParser.Instance(JsonDocument.Parse($"{{\"key\":\"1\",\"variables\":{variablesJson}}}").RootElement.Clone());

    private sealed record Address(string City, int Zip);

    [Fact]
    public void GetVariable_Typed()
    {
        var i = Instance("{\"s\":\"x\",\"n\":5,\"b\":true,\"o\":{\"City\":\"Rome\",\"Zip\":100},\"a\":[1,2],\"nul\":null}");
        Assert.Equal("x", i.GetVariable<string>("s"));
        Assert.Equal(5, i.GetVariable<int>("n"));
        Assert.Equal(5L, i.GetVariable<long?>("n"));
        Assert.True(i.GetVariable<bool>("b"));
        Assert.Equal(new Address("Rome", 100), i.GetVariable<Address>("o"));
        Assert.Equal(new[] { 1, 2 }, i.GetVariable<int[]>("a"));
        Assert.Null(i.GetVariable<string>("nul"));
        Assert.Equal(0, i.GetVariable<int>("missing"));
        Assert.Equal(JsonValueKind.Number, i.GetVariable<JsonElement>("n").ValueKind);
        Assert.Equal("rome", i.GetVariable<Address>("o", new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!.City.ToLowerInvariant());
        Assert.Throws<JsonException>(() => i.GetVariable<int>("s"));
    }

    [Fact]
    public void TryGetVariable()
    {
        var i = Instance("{\"s\":\"x\",\"n\":5,\"nul\":null}");
        Assert.True(i.TryGetVariable<string>("s", out var s));
        Assert.Equal("x", s);
        Assert.True(i.TryGetVariable<int>("n", out var n));
        Assert.Equal(5, n);
        Assert.True(i.TryGetVariable<string>("nul", out var nul));
        Assert.Null(nul);
        Assert.False(i.TryGetVariable<int>("missing", out _));
        Assert.False(i.TryGetVariable<int>("s", out _)); // not convertible
    }

    [Fact]
    public void Extensions_ValidateArguments()
    {
        IReadOnlyDictionary<string, JsonElement> none = new Dictionary<string, JsonElement>();
        Assert.Throws<ArgumentNullException>(() => ((IReadOnlyDictionary<string, JsonElement>)null!).GetVariable<int>("a"));
        Assert.Throws<ArgumentNullException>(() => none.GetVariable<int>(null!));
        Assert.Throws<ArgumentNullException>(() => ((IReadOnlyDictionary<string, JsonElement>)null!).TryGetVariable<int>("a", out _));
        Assert.Throws<ArgumentNullException>(() => none.TryGetVariable<int>(null!, out _));
        Assert.Empty(new ProcessInstance().Variables);
        Assert.Empty(new ActivatedJob().CustomHeaders);
    }
}

public class ModelParserTests
{
    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void Keys_DecimalStrings_NumbersNullAndMissing()
    {
        var o = J("{\"a\":\"9007199254740993\",\"b\":12,\"c\":null,\"neg\":\"-5\"}");
        Assert.Equal(9007199254740993L, ModelParser.Key(o, "a"));
        Assert.Equal(12, ModelParser.Key(o, "b"));
        Assert.Null(ModelParser.OptionalKey(o, "c"));
        Assert.Null(ModelParser.OptionalKey(o, "missing"));
        Assert.Equal(0, ModelParser.Key(o, "missing"));
        Assert.Equal(-5, ModelParser.Key(o, "neg"));
    }

    [Theory]
    [InlineData("{\"k\":\"12a\"}")]
    [InlineData("{\"k\":1.5}")]
    [InlineData("{\"k\":true}")]
    [InlineData("{\"k\":\"99999999999999999999\"}")]
    public void Keys_Malformed_AreProtocolErrors(string json)
    {
        var ex = Assert.Throws<BpmEngineException>(() => ModelParser.Key(J(json), "k"));
        Assert.Equal(BpmEngineErrorCode.ProtocolError, ex.ErrorCode);
    }

    [Fact]
    public void Scalars()
    {
        var o = J("{\"s\":\"x\",\"n\":3,\"b\":true,\"nul\":null,\"arr\":[1],\"ns\":\"42\",\"big\":5000000000,\"bad\":\"x1\",\"t\":1767225600000}");
        Assert.Equal("x", ModelParser.OptionalString(o, "s"));
        Assert.Equal("3", ModelParser.OptionalString(o, "n"));
        Assert.Equal("true", ModelParser.OptionalString(o, "b"));
        Assert.Null(ModelParser.OptionalString(o, "nul"));
        Assert.Equal("", ModelParser.String(o, "missing"));
        Assert.Throws<BpmEngineException>(() => ModelParser.OptionalString(o, "arr"));
        Assert.Equal(42, ModelParser.Int64(o, "ns"));
        Assert.Null(ModelParser.OptionalInt64(o, "nul"));
        Assert.Throws<BpmEngineException>(() => ModelParser.OptionalInt64(o, "bad"));
        Assert.Throws<BpmEngineException>(() => ModelParser.OptionalInt32(o, "big"));
        Assert.Null(ModelParser.OptionalInt32(o, "missing"));
        Assert.Equal(3, ModelParser.Int32(o, "n"));
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), ModelParser.Timestamp(o, "t"));
        Assert.Null(ModelParser.OptionalTimestamp(o, "nul"));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(0), ModelParser.Timestamp(o, "missing"));
        Assert.Throws<BpmEngineException>(() => ModelParser.FromUnixMs(long.MaxValue));
        Assert.Equal("2026-01-01T00:00:00.0000000+00:00", ModelParser.OptionalDate(o, "t"));
        Assert.Equal("x", ModelParser.OptionalDate(o, "s"));
    }

    [Fact]
    public void Collections()
    {
        var o = J("{\"l\":[\"a\",null,\"b\"],\"bad\":[1],\"notArr\":{},\"vars\":{\"x\":1},\"nul\":null,\"map\":{\"k\":\"v\",\"n\":1},\"objs\":[1]}");
        Assert.Equal(new[] { "a", "b" }, ModelParser.StringList(o, "l"));
        Assert.Empty(ModelParser.StringList(o, "nul"));
        Assert.Throws<BpmEngineException>(() => ModelParser.StringList(o, "bad"));
        Assert.Throws<BpmEngineException>(() => ModelParser.StringList(o, "notArr"));
        Assert.Equal(1, ModelParser.Variables(o, "vars")["x"].GetInt32());
        Assert.Empty(ModelParser.Variables(o, "nul"));
        Assert.Throws<BpmEngineException>(() => ModelParser.Variables(o, "l"));
        var map = ModelParser.StringMap(o, "map");
        Assert.Equal("v", map["k"]);
        Assert.Equal("1", map["n"]);
        Assert.Empty(ModelParser.StringMap(o, "nul"));
        Assert.Throws<BpmEngineException>(() => ModelParser.StringMap(o, "l"));
        Assert.Throws<BpmEngineException>(() => ModelParser.Snapshot(J("{\"instances\":[1]}")));
        Assert.Throws<BpmEngineException>(() => ModelParser.Snapshot(J("{\"instances\":{}}")));
    }

    [Theory]
    [InlineData("ACTIVE", ProcessInstanceState.Active)]
    [InlineData("COMPLETED", ProcessInstanceState.Completed)]
    [InlineData("CANCELED", ProcessInstanceState.Canceled)]
    [InlineData("CANCELLED", ProcessInstanceState.Canceled)]
    [InlineData("TERMINATED", ProcessInstanceState.Canceled)]
    [InlineData("INCIDENT", ProcessInstanceState.Incident)]
    [InlineData("SUSPENDED", ProcessInstanceState.Unknown)]
    [InlineData(null, ProcessInstanceState.Unknown)]
    public void InstanceStates(string? state, ProcessInstanceState expected) =>
        Assert.Equal(expected, ModelParser.InstanceState(state));

    [Fact]
    public void Snapshot_FullShape()
    {
        var s = ModelParser.Snapshot(J("""
        {
          "clock": 1767225600000, "seq": 42,
          "instances": [ { "key": "1", "bpmnProcessId": "p", "version": 2, "processDefinitionKey": "9", "state": "INCIDENT",
                           "businessId": null, "tags": ["a"], "parentInstanceKey": "7", "createdAt": 1767225600000,
                           "activeElementIds": ["T"], "variables": { "v": 1 } } ],
          "jobs": [ { "key": "2", "type": "t", "instanceKey": "1", "elementInstanceKey": "3", "elementId": "T",
                      "state": "ACTIVATED", "retries": 3, "worker": "w", "deadline": 1767225660000, "errorMessage": null } ],
          "userTasks": [ { "key": "4", "instanceKey": "1", "elementInstanceKey": "5", "elementId": "U", "bpmnProcessId": "p",
                           "name": null, "state": "CREATED", "assignee": null, "candidateGroups": [], "candidateUsers": ["u"],
                           "dueDate": 1767225600000, "followUpDate": "2026-02-01", "priority": null, "formKey": "f",
                           "createdAt": null, "variables": {} } ],
          "incidents": [ { "key": "6", "instanceKey": "1", "elementInstanceKey": "3", "elementId": "T", "jobKey": null,
                           "type": "CONDITION_ERROR", "message": "no flow", "createdAt": 1767225600000 } ],
          "timers": [ { "key": "8", "instanceKey": null, "elementInstanceKey": null, "elementId": "Start", "dueAt": 1767225605000 } ],
          "messageSubscriptions": [ { "key": "10", "instanceKey": "1", "elementInstanceKey": "3", "elementId": "B", "messageName": "m", "correlationKey": null } ],
          "signalSubscriptions": [ { "key": "11", "instanceKey": null, "elementInstanceKey": null, "elementId": "S", "signalName": "s" } ]
        }
        """));
        var epoch = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(epoch, s.Clock);
        Assert.Equal(42, s.Seq);

        var i = Assert.Single(s.Instances);
        Assert.Equal(1, i.Key);
        Assert.Equal(2, i.Version);
        Assert.Equal(9, i.ProcessDefinitionKey);
        Assert.Equal(ProcessInstanceState.Incident, i.State);
        Assert.Null(i.BusinessId);
        Assert.Equal(new[] { "a" }, i.Tags);
        Assert.Equal(7, i.ParentInstanceKey);
        Assert.Equal(epoch, i.CreatedAt);

        var j = Assert.Single(s.Jobs);
        Assert.Equal(epoch.AddMinutes(1), j.Deadline);
        Assert.Null(j.ErrorMessage);

        var t = Assert.Single(s.UserTasks);
        Assert.Null(t.Name);
        Assert.Empty(t.CandidateGroups);
        Assert.Equal(new[] { "u" }, t.CandidateUsers);
        Assert.Equal("2026-01-01T00:00:00.0000000+00:00", t.DueDate);
        Assert.Equal("2026-02-01", t.FollowUpDate);
        Assert.Null(t.Priority);
        Assert.Equal("f", t.FormKey);
        Assert.Null(t.CreatedAt);
        Assert.Empty(t.Variables);

        var inc = Assert.Single(s.Incidents);
        Assert.Null(inc.JobKey);
        Assert.Equal(3, inc.ElementInstanceKey);
        Assert.Equal("CONDITION_ERROR", inc.Type);

        var timer = Assert.Single(s.Timers);
        Assert.Null(timer.InstanceKey);
        Assert.Null(timer.ElementInstanceKey);
        Assert.Equal(epoch.AddSeconds(5), timer.DueAt);

        Assert.Null(Assert.Single(s.MessageSubscriptions).CorrelationKey);
        Assert.Null(Assert.Single(s.SignalSubscriptions).InstanceKey);
    }

    [Fact]
    public void EmptySnapshot_AndMissingLists()
    {
        var s = ModelParser.Snapshot(J("{}"));
        Assert.Empty(s.Instances);
        Assert.Empty(s.Jobs);
        Assert.Empty(s.UserTasks);
        Assert.Empty(s.Incidents);
        Assert.Empty(s.Timers);
        Assert.Empty(s.MessageSubscriptions);
        Assert.Empty(s.SignalSubscriptions);
        Assert.Equal(0, s.Seq);
        var defaults = new EngineSnapshot();
        Assert.Empty(defaults.Instances);
    }

    [Fact]
    public void History_Deployment_Stats_Hello()
    {
        var h = ModelParser.History(J("{\"completedElementIds\":[\"A\",\"A\"],\"takenSequenceFlows\":[{\"from\":\"S\",\"to\":\"A\"}]}"));
        Assert.Equal(new[] { "A", "A" }, h.CompletedElementIds);
        Assert.Null(Assert.Single(h.TakenSequenceFlows).Id);
        Assert.Empty(h.ActiveElementIds);
        Assert.Empty(h.IncidentElementIds);

        var d = ModelParser.Deployment(J("{\"processes\":[{\"bpmnProcessId\":\"p\",\"version\":1,\"processDefinitionKey\":\"5\"}]}"));
        Assert.Equal(5, d.Processes[0].ProcessDefinitionKey);
        Assert.Empty(d.Decisions);

        var st = ModelParser.Stats(J("{\"seq\":\"3\",\"clock\":0,\"instances\":1}"));
        Assert.Equal(3, st.Seq);
        Assert.Equal(1, st.Instances);
        Assert.Equal(0, st.Incidents);

        var hello = ModelParser.Hello(J("{\"protocol\":1,\"workerVersion\":\"0.1.0\",\"engineRevision\":null,\"seq\":0,\"clock\":0}"));
        Assert.Equal(1, hello.Protocol);
        Assert.Null(hello.EngineRevision);

        var created = ModelParser.CreatedInstance(J("{\"instanceKey\":\"10\",\"bpmnProcessId\":\"p\",\"version\":3,\"processDefinitionKey\":\"2\"}"));
        Assert.Equal(10, created.Key);
        Assert.Equal(2, created.ProcessDefinitionKey);
        Assert.Equal(ProcessInstanceState.Active, created.State);

        var withFallback = ModelParser.Instance(J("{\"key\":\"1\"}"), 77);
        Assert.Equal(77, withFallback.ProcessDefinitionKey);
    }

    [Fact]
    public void ActivatedJob_Defaults()
    {
        var job = ModelParser.ActivatedJob(J("{\"key\":\"1\",\"deadline\":1767225600000}"));
        Assert.Empty(job.CustomHeaders);
        Assert.Empty(job.Tags);
        Assert.Empty(job.Variables);
        Assert.Null(job.BusinessId);
        Assert.Equal("", job.Worker);
        Assert.Empty(ModelParser.ActivatedJobs(J("{}")));
    }
}

public class RecordInspectorTests
{
    [Theory]
    [InlineData("{\"seq\":5,\"now\":1}", 5L)]
    [InlineData("{\"now\":1,\"event\":{\"A\":{\"seq\":99}},\"seq\":6}", 6L)]
    [InlineData("{\"seq\":\"7\"}", 7L)]
    [InlineData("{\"event\":{\"A\":{}}}", null)]
    [InlineData("{}", null)]
    public void ReadSeq(string json, long? expected) => Assert.Equal(expected, RecordInspector.ReadSeq(json));

    [Theory]
    [InlineData("[1]")]
    [InlineData("not json")]
    [InlineData("{\"seq\":\"x\"}")]
    [InlineData("{\"seq\":1.5}")]
    [InlineData("{\"seq\":null}")]
    [InlineData("")]
    public void ReadSeq_Malformed(string json)
    {
        var ex = Assert.Throws<BpmEngineException>(() => RecordInspector.ReadSeq(json));
        Assert.Equal(BpmEngineErrorCode.ProtocolError, ex.ErrorCode);
    }

    [Fact]
    public void ParseEvent_ProtocolEnvelope()
    {
        var e = RecordInspector.ParseEvent(new JournalRecord(42, "{\"seq\":42,\"now\":1767225600000,\"event\":{\"JobCompleted\":{\"job_key\":14}}}"), 0);
        Assert.Equal(42, e.Seq);
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), e.Now);
        Assert.Equal("JobCompleted", e.Type);
        Assert.Equal(14, e.Payload.GetProperty("job_key").GetInt32());
    }

    [Fact]
    public void ParseEvent_OtherShapes()
    {
        Assert.Equal("Unit", RecordInspector.ParseEvent(new JournalRecord(1, "{\"event\":\"Unit\"}"), 0).Type);
        var typed = RecordInspector.ParseEvent(new JournalRecord(1, "{\"event\":{\"type\":\"Typed\",\"x\":1}}"), 1000);
        Assert.Equal("Typed", typed.Type);
        Assert.Equal(1, typed.Payload.GetProperty("x").GetInt32());
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1000), typed.Now);

        var multi = RecordInspector.ParseEvent(new JournalRecord(1, "{\"event\":{\"a\":1,\"b\":2}}"), 0);
        Assert.Equal("", multi.Type);
        Assert.Equal(2, multi.Payload.GetProperty("b").GetInt32());
        Assert.Equal("", RecordInspector.ParseEvent(new JournalRecord(1, "{\"event\":{}}"), 0).Type);
        Assert.Equal("", RecordInspector.ParseEvent(new JournalRecord(1, "{\"event\":5}"), 0).Type);

        var nested = RecordInspector.ParseEvent(new JournalRecord(1, "{\"seq\":1,\"record\":{\"event\":{\"Inner\":{}},\"operation_reference\":3}}"), 0);
        Assert.Equal("Inner", nested.Type);

        var flat = RecordInspector.ParseEvent(new JournalRecord(1, "{\"type\":\"Flat\",\"now\":\"x\"}"), 5);
        Assert.Equal("Flat", flat.Type);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(5), flat.Now);
        Assert.Equal("Flat", flat.Payload.GetProperty("type").GetString());

        Assert.Equal("", RecordInspector.ParseEvent(new JournalRecord(1, "{\"record\":1}"), 0).Type);
        Assert.Equal("", RecordInspector.ParseEvent(new JournalRecord(1, "[1]"), 0).Type);

        var events = RecordInspector.ParseEvents(new[] { new JournalRecord(1, "{\"event\":\"A\"}"), new JournalRecord(2, "{\"event\":\"B\"}") }, 0);
        Assert.Equal(new[] { "A", "B" }, events.Select(x => x.Type));
    }
}

public class ExceptionTests
{
    [Fact]
    public void BpmEngineException_Properties()
    {
        var inner = new IOException("x");
        var a = new BpmEngineException("m", BpmEngineErrorCode.Timeout);
        Assert.Equal(BpmEngineErrorCode.Timeout, a.ErrorCode);
        Assert.Null(a.WorkerStderr);
        var b = new BpmEngineException("m", BpmEngineErrorCode.JournalFailure, inner);
        Assert.Same(inner, b.InnerException);
        Assert.Equal("tail", new BpmEngineException("m", BpmEngineErrorCode.WorkerCrashed, null, "tail").WorkerStderr);
        Assert.Null(new BpmEngineException("m", BpmEngineErrorCode.WorkerCrashed, null, "").WorkerStderr);
    }

    [Fact]
    public void BpmnErrorException_Properties()
    {
        var e = new BpmnErrorException("CODE", "msg", new { a = 1 });
        Assert.Equal("CODE", e.ErrorCode);
        Assert.Equal("msg", e.ErrorMessage);
        Assert.Equal("msg", e.Message);
        Assert.NotNull(e.Variables);
        var bare = new BpmnErrorException("X");
        Assert.Null(bare.ErrorMessage);
        Assert.Null(bare.Variables);
        Assert.Equal("BPMN error X", bare.Message);
        Assert.Throws<ArgumentException>(() => new BpmnErrorException(""));
    }

    [Fact]
    public void EventsCommittedEventArgs_ParsesOnce()
    {
        int parses = 0;
        var args = new EventsCommittedEventArgs("op", Array.Empty<JournalRecord>(), () =>
        {
            parses++;
            return Array.Empty<EngineEvent>();
        });
        Assert.Same(args.Events, args.Events);
        Assert.Equal(1, parses);
        Assert.Equal("op", args.Operation);
    }
}
