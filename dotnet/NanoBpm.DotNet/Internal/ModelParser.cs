using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace NanoBpm.DotNet.Internal;

/// <summary>
/// Converts protocol results (docs/protocol.md §4) into the public model types. Lenient about
/// what may be missing (absent or null optional fields), strict about what is malformed (a key
/// that is not a decimal integer → <see cref="BpmEngineErrorCode.ProtocolError"/>).
/// </summary>
internal static class ModelParser
{
    // ------------------------------------------------------------------ scalars

    /// <summary>A key: a decimal string (protocol) or a JSON integer (tolerated). Missing/null → null.</summary>
    public static long? OptionalKey(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v))
            return null;
        switch (v.ValueKind)
        {
            case JsonValueKind.Null:
                return null;
            case JsonValueKind.String:
                if (long.TryParse(v.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var key))
                    return key;
                break;
            case JsonValueKind.Number:
                if (v.TryGetInt64(out var number))
                    return number;
                break;
        }
        throw Malformed($"\"{name}\" is not a key: {v.GetRawText()}");
    }

    public static long Key(JsonElement obj, string name) => OptionalKey(obj, name) ?? 0;

    public static string? OptionalString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v))
            return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Null => null,
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => v.GetRawText(),
            _ => throw Malformed($"\"{name}\" is not a string: {v.GetRawText()}")
        };
    }

    public static string String(JsonElement obj, string name) => OptionalString(obj, name) ?? "";

    public static long? OptionalInt64(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
            return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n))
            return n;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out n))
            return n;
        throw Malformed($"\"{name}\" is not an integer: {v.GetRawText()}");
    }

    public static long Int64(JsonElement obj, string name) => OptionalInt64(obj, name) ?? 0;

    public static int? OptionalInt32(JsonElement obj, string name)
    {
        var n = OptionalInt64(obj, name);
        if (n is null)
            return null;
        if (n < int.MinValue || n > int.MaxValue)
            throw Malformed($"\"{name}\" is out of range: {n}");
        return (int)n.Value;
    }

    public static int Int32(JsonElement obj, string name) => OptionalInt32(obj, name) ?? 0;

    /// <summary>A Unix epoch milliseconds timestamp.</summary>
    public static DateTimeOffset? OptionalTimestamp(JsonElement obj, string name)
    {
        var ms = OptionalInt64(obj, name);
        return ms is null ? null : FromUnixMs(ms.Value);
    }

    public static DateTimeOffset Timestamp(JsonElement obj, string name) => OptionalTimestamp(obj, name) ?? DateTimeOffset.FromUnixTimeMilliseconds(0);

    public static DateTimeOffset FromUnixMs(long ms)
    {
        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(ms);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            throw Malformed($"timestamp {ms} is out of range", ex);
        }
    }

    /// <summary>A date the process produced: kept as text (ISO 8601); epoch milliseconds are converted to ISO 8601.</summary>
    public static string? OptionalDate(JsonElement obj, string name)
    {
        if (obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number)
            return FromUnixMs(Int64(obj, name)).ToString("O", CultureInfo.InvariantCulture);
        return OptionalString(obj, name);
    }

    public static IReadOnlyList<string> StringList(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
            return Array.Empty<string>();
        if (v.ValueKind != JsonValueKind.Array)
            throw Malformed($"\"{name}\" is not an array");
        var list = new List<string>(v.GetArrayLength());
        foreach (var item in v.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
                list.Add(item.GetString()!);
            else if (item.ValueKind != JsonValueKind.Null)
                throw Malformed($"\"{name}\" contains a non-string item");
        }
        return list;
    }

    public static IReadOnlyDictionary<string, JsonElement> Variables(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
            return VariableScope.NoVariables;
        if (v.ValueKind != JsonValueKind.Object)
            throw Malformed($"\"{name}\" is not an object");
        var map = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var p in v.EnumerateObject())
            map[p.Name] = p.Value;
        return map;
    }

    public static IReadOnlyDictionary<string, string> StringMap(JsonElement obj, string name)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!obj.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
            return map;
        if (v.ValueKind != JsonValueKind.Object)
            throw Malformed($"\"{name}\" is not an object");
        foreach (var p in v.EnumerateObject())
            map[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : p.Value.GetRawText();
        return map;
    }

    private static List<T> List<T>(JsonElement obj, string name, Func<JsonElement, T> parse)
    {
        var list = new List<T>();
        if (!obj.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
            return list;
        if (v.ValueKind != JsonValueKind.Array)
            throw Malformed($"\"{name}\" is not an array");
        foreach (var item in v.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw Malformed($"\"{name}\" contains a non-object item");
            list.Add(parse(item));
        }
        return list;
    }

    public static ProcessInstanceState InstanceState(string? state) => state switch
    {
        "ACTIVE" => ProcessInstanceState.Active,
        "COMPLETED" => ProcessInstanceState.Completed,
        "CANCELED" or "CANCELLED" or "TERMINATED" => ProcessInstanceState.Canceled,
        "INCIDENT" => ProcessInstanceState.Incident,
        _ => ProcessInstanceState.Unknown
    };

    public static BpmEngineException Malformed(string detail, Exception? inner = null) =>
        new("The worker sent an unexpected result: " + detail, BpmEngineErrorCode.ProtocolError, inner);

    // ------------------------------------------------------------------ results

    public static Deployment Deployment(JsonElement result) => new()
    {
        Processes = List(result, "processes", p => new DeployedProcess
        {
            BpmnProcessId = String(p, "bpmnProcessId"),
            Version = Int32(p, "version"),
            ProcessDefinitionKey = Key(p, "processDefinitionKey")
        }),
        Decisions = List(result, "decisions", d => new DeployedDecision
        {
            DecisionId = String(d, "decisionId"),
            Version = Int32(d, "version"),
            DecisionKey = Key(d, "decisionKey")
        })
    };

    public static ProcessInstance Instance(JsonElement i, long? processDefinitionKey = null) => new()
    {
        Key = Key(i, "key"),
        BpmnProcessId = String(i, "bpmnProcessId"),
        Version = Int32(i, "version"),
        ProcessDefinitionKey = OptionalKey(i, "processDefinitionKey") ?? processDefinitionKey,
        State = InstanceState(OptionalString(i, "state")),
        BusinessId = OptionalString(i, "businessId"),
        Tags = StringList(i, "tags"),
        ParentInstanceKey = OptionalKey(i, "parentInstanceKey"),
        CreatedAt = OptionalTimestamp(i, "createdAt"),
        ActiveElementIds = StringList(i, "activeElementIds"),
        Variables = Variables(i, "variables")
    };

    /// <summary>The <c>createInstance</c> result, when <c>getInstance</c> could not describe the instance.</summary>
    public static ProcessInstance CreatedInstance(JsonElement r) => new()
    {
        Key = Key(r, "instanceKey"),
        BpmnProcessId = String(r, "bpmnProcessId"),
        Version = Int32(r, "version"),
        ProcessDefinitionKey = OptionalKey(r, "processDefinitionKey"),
        State = ProcessInstanceState.Active
    };

    public static ActivatedJob ActivatedJob(JsonElement j) => new()
    {
        Key = Key(j, "key"),
        Type = String(j, "type"),
        InstanceKey = Key(j, "instanceKey"),
        ElementInstanceKey = Key(j, "elementInstanceKey"),
        ElementId = String(j, "elementId"),
        BpmnProcessId = String(j, "bpmnProcessId"),
        ProcessDefinitionKey = Key(j, "processDefinitionKey"),
        ProcessDefinitionVersion = Int32(j, "processDefinitionVersion"),
        Worker = String(j, "worker"),
        Retries = Int32(j, "retries"),
        Deadline = Timestamp(j, "deadline"),
        CustomHeaders = StringMap(j, "customHeaders"),
        Variables = Variables(j, "variables"),
        BusinessId = OptionalString(j, "businessId"),
        Tags = StringList(j, "tags")
    };

    public static IReadOnlyList<ActivatedJob> ActivatedJobs(JsonElement result) => List(result, "jobs", ActivatedJob);

    public static Job Job(JsonElement j) => new()
    {
        Key = Key(j, "key"),
        Type = String(j, "type"),
        InstanceKey = Key(j, "instanceKey"),
        ElementInstanceKey = Key(j, "elementInstanceKey"),
        ElementId = String(j, "elementId"),
        State = String(j, "state"),
        Retries = Int32(j, "retries"),
        Worker = OptionalString(j, "worker"),
        Deadline = OptionalTimestamp(j, "deadline"),
        ErrorMessage = OptionalString(j, "errorMessage")
    };

    public static UserTask UserTask(JsonElement t) => new()
    {
        Key = Key(t, "key"),
        InstanceKey = Key(t, "instanceKey"),
        ElementInstanceKey = Key(t, "elementInstanceKey"),
        ElementId = String(t, "elementId"),
        BpmnProcessId = String(t, "bpmnProcessId"),
        Name = OptionalString(t, "name"),
        State = String(t, "state"),
        Assignee = OptionalString(t, "assignee"),
        CandidateGroups = StringList(t, "candidateGroups"),
        CandidateUsers = StringList(t, "candidateUsers"),
        DueDate = OptionalDate(t, "dueDate"),
        FollowUpDate = OptionalDate(t, "followUpDate"),
        Priority = OptionalInt32(t, "priority"),
        FormKey = OptionalString(t, "formKey"),
        CreatedAt = OptionalTimestamp(t, "createdAt"),
        Variables = Variables(t, "variables")
    };

    public static Incident Incident(JsonElement i) => new()
    {
        Key = Key(i, "key"),
        InstanceKey = Key(i, "instanceKey"),
        ElementInstanceKey = OptionalKey(i, "elementInstanceKey"),
        ElementId = OptionalString(i, "elementId"),
        JobKey = OptionalKey(i, "jobKey"),
        Type = OptionalString(i, "type"),
        Message = OptionalString(i, "message"),
        CreatedAt = OptionalTimestamp(i, "createdAt")
    };

    public static EngineTimer Timer(JsonElement t) => new()
    {
        Key = Key(t, "key"),
        InstanceKey = OptionalKey(t, "instanceKey"),
        ElementInstanceKey = OptionalKey(t, "elementInstanceKey"),
        ElementId = OptionalString(t, "elementId"),
        DueAt = Timestamp(t, "dueAt")
    };

    public static MessageSubscription MessageSubscription(JsonElement m) => new()
    {
        Key = Key(m, "key"),
        InstanceKey = OptionalKey(m, "instanceKey"),
        ElementInstanceKey = OptionalKey(m, "elementInstanceKey"),
        ElementId = OptionalString(m, "elementId"),
        MessageName = String(m, "messageName"),
        CorrelationKey = OptionalString(m, "correlationKey")
    };

    public static SignalSubscription SignalSubscription(JsonElement s) => new()
    {
        Key = Key(s, "key"),
        InstanceKey = OptionalKey(s, "instanceKey"),
        ElementInstanceKey = OptionalKey(s, "elementInstanceKey"),
        ElementId = OptionalString(s, "elementId"),
        SignalName = String(s, "signalName")
    };

    public static EngineSnapshot Snapshot(JsonElement s) => new()
    {
        Clock = Timestamp(s, "clock"),
        Seq = Int64(s, "seq"),
        Instances = List(s, "instances", i => Instance(i)),
        Jobs = List(s, "jobs", Job),
        UserTasks = List(s, "userTasks", UserTask),
        Incidents = List(s, "incidents", Incident),
        Timers = List(s, "timers", Timer),
        MessageSubscriptions = List(s, "messageSubscriptions", MessageSubscription),
        SignalSubscriptions = List(s, "signalSubscriptions", SignalSubscription)
    };

    public static InstanceHistory History(JsonElement h) => new()
    {
        CompletedElementIds = StringList(h, "completedElementIds"),
        ActiveElementIds = StringList(h, "activeElementIds"),
        TakenSequenceFlows = List(h, "takenSequenceFlows", f => new TakenSequenceFlow
        {
            Id = OptionalString(f, "id"),
            From = String(f, "from"),
            To = String(f, "to")
        }),
        IncidentElementIds = StringList(h, "incidentElementIds")
    };

    public static EngineStats Stats(JsonElement s) => new()
    {
        Seq = Int64(s, "seq"),
        Clock = Timestamp(s, "clock"),
        Instances = Int64(s, "instances"),
        ActiveInstances = Int64(s, "activeInstances"),
        Jobs = Int64(s, "jobs"),
        UserTasks = Int64(s, "userTasks"),
        Timers = Int64(s, "timers"),
        Incidents = Int64(s, "incidents")
    };

    /// <summary>The <c>hello</c> result.</summary>
    public static HelloInfo Hello(JsonElement h) => new(
        Int32(h, "protocol"),
        OptionalString(h, "workerVersion"),
        OptionalString(h, "engineRevision"),
        Int64(h, "seq"),
        Int64(h, "clock"));
}

/// <summary>What the worker reported in <c>hello</c>.</summary>
internal sealed record HelloInfo(int Protocol, string? WorkerVersion, string? EngineRevision, long Seq, long Clock);
