using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

namespace NanoBpm.DotNet.Tests.FakeWorker;

/// <summary>An engine error, answered as <c>{"ok":false,"error":{code,message}}</c>.</summary>
internal sealed class FakeError(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// An in-memory stand-in for the nano-bpm engine. A BPMN process runs as the straight sequence
/// of its service tasks, user tasks and intermediate catch events (timer, message, signal), in
/// document order; gateways and flows are ignored. Event-sourced the cheap way: the first journal
/// record of each command carries the command ("fakeCmd"), and restore re-executes them.
/// </summary>
internal sealed class FakeEngine
{
    private long _nextKey = 2251799813685249;
    private readonly Dictionary<string, List<ProcessDef>> _processes = new();
    private readonly Dictionary<string, (int Version, long Key)> _decisions = new();
    private readonly SortedDictionary<long, Inst> _instances = new();
    private readonly SortedDictionary<long, JobF> _jobs = new();
    private readonly SortedDictionary<long, TaskF> _userTasks = new();
    private readonly SortedDictionary<long, TimerF> _timers = new();
    private readonly SortedDictionary<long, SubF> _messageSubs = new();
    private readonly SortedDictionary<long, SubF> _signalSubs = new();
    private readonly SortedDictionary<long, IncidentF> _incidents = new();
    private readonly List<Buffered> _buffered = new();
    private readonly List<string> _restoreBuffer = new();
    private JsonArray _records = new();
    private bool _restoreDone;

    public long Seq { get; private set; }
    public long Clock { get; private set; }
    public bool RejectRestore { get; init; }
    public bool OmitSeq { get; init; }

    // ------------------------------------------------------------------ dispatch

    public (JsonObject Result, JsonArray Records) Execute(string op, JsonObject args, long? now)
    {
        if (now is long ms && ms > Clock)
            Clock = ms;
        _records = new JsonArray();
        _pendingCmd = op is "restore" or "snapshot" or "getInstance" or "history" or "stats"
            ? null
            : new JsonObject { ["op"] = op, ["args"] = args.DeepClone(), ["now"] = now };
        var result = Dispatch(op, args);
        return (result, _records);
    }

    private JsonObject? _pendingCmd;

    private JsonObject Dispatch(string op, JsonObject a) => op switch
    {
        "restore" => Restore(a),
        "deploy" => Deploy(a),
        "createInstance" => CreateInstance(a),
        "cancelInstance" => CancelInstance(a),
        "activateJobs" => ActivateJobs(a),
        "completeJob" => CompleteJob(a),
        "failJob" => FailJob(a),
        "throwError" => ThrowError(a),
        "updateJobRetries" => UpdateJobRetries(a),
        "completeUserTask" => CompleteUserTask(a),
        "assignUserTask" => AssignUserTask(a),
        "unassignUserTask" => UnassignUserTask(a),
        "publishMessage" => PublishMessage(a),
        "broadcastSignal" => BroadcastSignal(a),
        "setVariables" => SetVariables(a),
        "resolveIncident" => ResolveIncident(a),
        "evaluateDecision" => EvaluateDecision(a),
        "tick" => Tick(),
        "snapshot" => Snapshot(),
        "getInstance" => GetInstance(a),
        "history" => History(a),
        "stats" => Stats(),
        _ => throw new FakeError("BAD_REQUEST", $"unknown op '{op}'")
    };

    private void Emit(string type, JsonObject payload)
    {
        Seq++;
        var record = new JsonObject();
        if (!OmitSeq)
            record["seq"] = Seq;
        record["now"] = Clock;
        record["event"] = new JsonObject { [type] = payload };
        if (_pendingCmd is not null)
        {
            record["fakeCmd"] = _pendingCmd;
            _pendingCmd = null;
        }
        _records.Add(record.ToJsonString());
    }

    public JsonArray SyntheticRecords(int count)
    {
        var list = new JsonArray();
        for (int i = 0; i < count; i++)
        {
            Seq++;
            list.Add(new JsonObject
            {
                ["seq"] = Seq,
                ["now"] = Clock,
                ["event"] = new JsonObject { ["Synthetic"] = new JsonObject { ["i"] = i } }
            }.ToJsonString());
        }
        return list;
    }

    // ------------------------------------------------------------------ restore

    private JsonObject Restore(JsonObject a)
    {
        if (Seq != 0 || _restoreDone)
            throw new FakeError("INVALID_STATE", "restore is only allowed on a fresh engine");
        if (a["records"] is not JsonArray records)
            throw new FakeError("BAD_REQUEST", "records missing");
        foreach (var r in records)
            _restoreBuffer.Add(r!.GetValue<string>());
        bool final = a["final"]?.GetValue<bool>() ?? false;
        if (!final)
            return new JsonObject { ["buffered"] = _restoreBuffer.Count };
        if (RejectRestore)
        {
            _restoreBuffer.Clear();
            throw new FakeError("INVALID_ARGUMENT", "fake: journal rejected");
        }

        var parsed = new List<JsonObject>();
        for (int i = 0; i < _restoreBuffer.Count; i++)
        {
            JsonObject? rec;
            try
            {
                rec = JsonNode.Parse(_restoreBuffer[i]) as JsonObject;
            }
            catch (JsonException)
            {
                rec = null;
            }
            if (rec is null)
                throw new FakeError("INVALID_ARGUMENT", $"record {i + 1} is not a JSON object");
            if (rec["seq"] is JsonValue s && s.GetValue<long>() != i + 1)
                throw new FakeError("INVALID_ARGUMENT", $"record {i + 1} has seq {s.GetValue<long>()}");
            parsed.Add(rec);
        }

        {
            foreach (var rec in parsed)
            {
                if (rec["fakeCmd"] is not JsonObject cmd)
                    continue;
                long? cmdNow = cmd["now"]?.GetValue<long>();
                if (cmdNow is long ms && ms > Clock)
                    Clock = ms;
                _pendingCmd = null;
                _records = new JsonArray();
                try
                {
                    Dispatch(cmd["op"]!.GetValue<string>(), (JsonObject)cmd["args"]!.DeepClone());
                }
                catch (FakeError)
                {
                    // A journaled command always succeeded; ignore drift in the fake.
                }
            }
        }

        _records = new JsonArray();
        Seq = parsed.Count;
        if (parsed.Count > 0 && parsed[^1]["now"] is JsonValue lastNow)
            Clock = lastNow.GetValue<long>();
        _restoreDone = true;
        _restoreBuffer.Clear();
        return new JsonObject { ["seq"] = Seq, ["clock"] = Clock };
    }

    // ------------------------------------------------------------------ deploy

    private JsonObject Deploy(JsonObject a)
    {
        var xml = Str(a, "xml") ?? throw new FakeError("BAD_REQUEST", "xml missing");
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml);
        }
        catch (XmlException e)
        {
            throw new FakeError("PARSE_ERROR", "invalid XML: " + e.Message);
        }
        var root = doc.Root!;
        var processes = root.Descendants().Where(e => e.Name.LocalName == "process").ToList();
        var decisions = root.Descendants().Where(e => e.Name.LocalName == "decision").ToList();
        if (processes.Count == 0 && decisions.Count == 0)
            throw new FakeError("PARSE_ERROR", "the document has no process and no decision");

        var defs = processes.Select(p => ParseProcess(root, p)).ToList();
        var processResults = new JsonArray();
        foreach (var def in defs)
        {
            if (!_processes.TryGetValue(def.Id, out var versions))
                _processes[def.Id] = versions = new List<ProcessDef>();
            def.Version = versions.Count + 1;
            def.Key = NextKey();
            versions.Add(def);
            Emit("ProcessDeployed", new JsonObject { ["bpmnProcessId"] = def.Id, ["version"] = def.Version, ["key"] = def.Key.ToString(CultureInfo.InvariantCulture) });
            processResults.Add(new JsonObject
            {
                ["bpmnProcessId"] = def.Id,
                ["version"] = def.Version,
                ["processDefinitionKey"] = def.Key.ToString(CultureInfo.InvariantCulture)
            });
        }
        var decisionResults = new JsonArray();
        foreach (var d in decisions)
        {
            var id = d.Attribute("id")?.Value ?? throw new FakeError("PARSE_ERROR", "decision without id");
            int version = _decisions.TryGetValue(id, out var existing) ? existing.Version + 1 : 1;
            long key = NextKey();
            _decisions[id] = (version, key);
            Emit("DecisionDeployed", new JsonObject { ["decisionId"] = id, ["version"] = version });
            decisionResults.Add(new JsonObject { ["decisionId"] = id, ["version"] = version, ["decisionKey"] = key.ToString(CultureInfo.InvariantCulture) });
        }
        return new JsonObject { ["processes"] = processResults, ["decisions"] = decisionResults };
    }

    private static ProcessDef ParseProcess(XElement root, XElement process)
    {
        var def = new ProcessDef
        {
            Id = process.Attribute("id")?.Value ?? throw new FakeError("PARSE_ERROR", "process without id"),
            StartId = process.Elements().FirstOrDefault(e => e.Name.LocalName == "startEvent")?.Attribute("id")?.Value ?? "start",
            EndId = process.Elements().FirstOrDefault(e => e.Name.LocalName == "endEvent")?.Attribute("id")?.Value ?? "end"
        };
        foreach (var e in process.Elements())
        {
            var id = e.Attribute("id")?.Value ?? "";
            switch (e.Name.LocalName)
            {
                case "serviceTask":
                case "sendTask":
                case "businessRuleTask":
                case "scriptTask":
                {
                    var taskDef = Desc(e, "taskDefinition");
                    def.Elements.Add(new ElementDef
                    {
                        Id = id,
                        Kind = ElementKind.Service,
                        JobType = taskDef?.Attribute("type")?.Value ?? id,
                        Retries = int.TryParse(taskDef?.Attribute("retries")?.Value, out var r) ? r : 3,
                        Headers = e.Descendants().Where(h => h.Name.LocalName == "header")
                            .ToDictionary(h => h.Attribute("key")!.Value, h => h.Attribute("value")?.Value ?? "")
                    });
                    break;
                }
                case "userTask":
                {
                    var assignment = Desc(e, "assignmentDefinition");
                    var schedule = Desc(e, "taskSchedule");
                    def.Elements.Add(new ElementDef
                    {
                        Id = id,
                        Kind = ElementKind.User,
                        Name = e.Attribute("name")?.Value,
                        Assignee = assignment?.Attribute("assignee")?.Value,
                        CandidateGroups = Split(assignment?.Attribute("candidateGroups")?.Value),
                        CandidateUsers = Split(assignment?.Attribute("candidateUsers")?.Value),
                        DueDate = schedule?.Attribute("dueDate")?.Value,
                        FollowUpDate = schedule?.Attribute("followUpDate")?.Value,
                        Priority = int.TryParse(Desc(e, "priorityDefinition")?.Attribute("priority")?.Value, out var p) ? p : null
                    });
                    break;
                }
                case "intermediateCatchEvent":
                case "receiveTask":
                {
                    if (Desc(e, "timerEventDefinition") is { } timer)
                    {
                        var duration = Desc(timer, "timeDuration")?.Value.Trim() ?? "PT0S";
                        def.Elements.Add(new ElementDef { Id = id, Kind = ElementKind.Timer, Duration = XmlConvert.ToTimeSpan(duration) });
                    }
                    else if (Desc(e, "signalEventDefinition") is { } signal)
                    {
                        var signalRef = signal.Attribute("signalRef")?.Value;
                        var name = root.Elements().FirstOrDefault(x => x.Name.LocalName == "signal" && x.Attribute("id")?.Value == signalRef)?.Attribute("name")?.Value ?? signalRef ?? id;
                        def.Elements.Add(new ElementDef { Id = id, Kind = ElementKind.Signal, Name = name });
                    }
                    else
                    {
                        var messageRef = Desc(e, "messageEventDefinition")?.Attribute("messageRef")?.Value ?? e.Attribute("messageRef")?.Value;
                        var message = root.Elements().FirstOrDefault(x => x.Name.LocalName == "message" && x.Attribute("id")?.Value == messageRef);
                        var correlation = message is null ? null : Desc(message, "subscription")?.Attribute("correlationKey")?.Value;
                        def.Elements.Add(new ElementDef
                        {
                            Id = id,
                            Kind = ElementKind.Message,
                            Name = message?.Attribute("name")?.Value ?? messageRef ?? id,
                            CorrelationVariable = correlation?.TrimStart('=').Trim()
                        });
                    }
                    break;
                }
            }
        }
        return def;
    }

    private static XElement? Desc(XElement e, string localName) => e.Descendants().FirstOrDefault(d => d.Name.LocalName == localName);

    private static List<string> Split(string? value) =>
        string.IsNullOrWhiteSpace(value) ? new List<string>() : value.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();

    // ------------------------------------------------------------------ instances

    private JsonObject CreateInstance(JsonObject a)
    {
        var processId = Str(a, "bpmnProcessId") ?? throw new FakeError("BAD_REQUEST", "bpmnProcessId missing");
        if (!_processes.TryGetValue(processId, out var versions))
            throw new FakeError("NOT_FOUND", $"no process '{processId}' is deployed");
        var def = versions[^1];
        if (a["version"] is JsonValue v)
        {
            int version = v.GetValue<int>();
            def = versions.FirstOrDefault(d => d.Version == version) ?? throw new FakeError("NOT_FOUND", $"process '{processId}' has no version {version}");
        }
        var vars = Vars(a);
        var inst = new Inst
        {
            Key = NextKey(),
            Def = def,
            BusinessId = Str(a, "businessId"),
            Tags = a["tags"] is JsonArray tags ? tags.Select(t => t!.GetValue<string>()).ToList() : new List<string>(),
            Variables = vars ?? new JsonObject(),
            CreatedAt = Clock
        };
        _instances[inst.Key] = inst;
        Emit("ProcessInstanceCreated", new JsonObject { ["key"] = K(inst.Key), ["bpmnProcessId"] = def.Id });
        inst.Completed.Add(def.StartId);
        inst.Active = def.StartId;
        Advance(inst);
        return new JsonObject
        {
            ["instanceKey"] = K(inst.Key),
            ["bpmnProcessId"] = def.Id,
            ["version"] = def.Version,
            ["processDefinitionKey"] = K(def.Key)
        };
    }

    /// <summary>Leave the current element (already completed) and enter the next one.</summary>
    private void Advance(Inst inst)
    {
        var from = inst.Active!;
        inst.Index++;
        if (inst.Index >= inst.Def.Elements.Count)
        {
            inst.Flows.Add((null, from, inst.Def.EndId));
            inst.Completed.Add(inst.Def.EndId);
            inst.Active = null;
            inst.State = "COMPLETED";
            Emit("ProcessInstanceCompleted", new JsonObject { ["key"] = K(inst.Key) });
            return;
        }
        var el = inst.Def.Elements[inst.Index];
        inst.Flows.Add(($"flow_{from}_{el.Id}", from, el.Id));
        inst.Active = el.Id;
        inst.ElementInstanceKey = NextKey();
        Emit("ElementActivated", new JsonObject { ["instanceKey"] = K(inst.Key), ["elementId"] = el.Id });
        switch (el.Kind)
        {
            case ElementKind.Service:
                var job = new JobF { Key = NextKey(), Inst = inst, Element = el, ElementInstanceKey = inst.ElementInstanceKey, Retries = el.Retries };
                _jobs[job.Key] = job;
                Emit("JobCreated", new JsonObject { ["key"] = K(job.Key), ["type"] = el.JobType });
                break;
            case ElementKind.User:
                var task = new TaskF { Key = NextKey(), Inst = inst, Element = el, ElementInstanceKey = inst.ElementInstanceKey, Assignee = el.Assignee, CreatedAt = Clock };
                _userTasks[task.Key] = task;
                Emit("UserTaskCreated", new JsonObject { ["key"] = K(task.Key) });
                break;
            case ElementKind.Timer:
                var timer = new TimerF { Key = NextKey(), Inst = inst, ElementId = el.Id, ElementInstanceKey = inst.ElementInstanceKey, DueAt = Clock + (long)el.Duration.TotalMilliseconds };
                _timers[timer.Key] = timer;
                Emit("TimerCreated", new JsonObject { ["key"] = K(timer.Key), ["dueAt"] = timer.DueAt });
                break;
            case ElementKind.Message:
                var correlationKey = el.CorrelationVariable is { } name && inst.Variables[name] is JsonNode value
                    ? (value is JsonValue sv && sv.TryGetValue<string>(out var s) ? s : value.ToJsonString())
                    : "";
                var buffered = _buffered.FirstOrDefault(b => b.Name == el.Name && b.CorrelationKey == correlationKey && b.ExpiresAt > Clock);
                if (buffered is not null)
                {
                    _buffered.Remove(buffered);
                    Merge(inst, buffered.Variables);
                    Emit("MessageCorrelated", new JsonObject { ["instanceKey"] = K(inst.Key), ["name"] = el.Name });
                    CompleteElement(inst);
                    break;
                }
                var sub = new SubF { Key = NextKey(), Inst = inst, ElementId = el.Id, ElementInstanceKey = inst.ElementInstanceKey, Name = el.Name!, CorrelationKey = correlationKey };
                _messageSubs[sub.Key] = sub;
                Emit("MessageSubscriptionCreated", new JsonObject { ["key"] = K(sub.Key) });
                break;
            case ElementKind.Signal:
                var signal = new SubF { Key = NextKey(), Inst = inst, ElementId = el.Id, ElementInstanceKey = inst.ElementInstanceKey, Name = el.Name! };
                _signalSubs[signal.Key] = signal;
                Emit("SignalSubscriptionCreated", new JsonObject { ["key"] = K(signal.Key) });
                break;
        }
    }

    private void CompleteElement(Inst inst)
    {
        inst.Completed.Add(inst.Active!);
        Emit("ElementCompleted", new JsonObject { ["instanceKey"] = K(inst.Key), ["elementId"] = inst.Active });
        Advance(inst);
    }

    private JsonObject CancelInstance(JsonObject a)
    {
        var inst = FindInstance(Key(a, "instanceKey"));
        if (inst.State is not ("ACTIVE" or "INCIDENT"))
            throw new FakeError("NOT_FOUND", $"instance {inst.Key} is {inst.State}");
        RemoveWhere(_jobs, j => j.Inst == inst);
        RemoveWhere(_userTasks, t => t.Inst == inst);
        RemoveWhere(_timers, t => t.Inst == inst);
        RemoveWhere(_messageSubs, s => s.Inst == inst);
        RemoveWhere(_signalSubs, s => s.Inst == inst);
        RemoveWhere(_incidents, i => i.Inst == inst);
        inst.State = "CANCELED";
        inst.Active = null;
        Emit("ProcessInstanceCanceled", new JsonObject { ["key"] = K(inst.Key) });
        return new JsonObject();
    }

    private static void RemoveWhere<T>(SortedDictionary<long, T> map, Func<T, bool> predicate)
    {
        foreach (var key in map.Where(p => predicate(p.Value)).Select(p => p.Key).ToList())
            map.Remove(key);
    }

    // ------------------------------------------------------------------ jobs

    private JsonObject ActivateJobs(JsonObject a)
    {
        var type = Str(a, "type") ?? throw new FakeError("BAD_REQUEST", "type missing");
        var worker = Str(a, "worker") ?? throw new FakeError("BAD_REQUEST", "worker missing");
        int max = a["maxJobs"]?.GetValue<int>() ?? throw new FakeError("BAD_REQUEST", "maxJobs missing");
        long timeout = a["timeoutMs"]?.GetValue<long>() ?? throw new FakeError("BAD_REQUEST", "timeoutMs missing");
        if (max < 1 || timeout <= 0)
            throw new FakeError("INVALID_ARGUMENT", "maxJobs and timeoutMs must be positive");
        var jobs = new JsonArray();
        foreach (var job in _jobs.Values.Where(j => j.Element.JobType == type
                     && j.State == "CREATED" && j.BackOffUntil <= Clock).Take(max).ToList())
        {
            job.State = "ACTIVATED";
            job.Worker = worker;
            job.Deadline = Clock + timeout;
            Emit("JobActivated", new JsonObject { ["key"] = K(job.Key), ["worker"] = worker });
            jobs.Add(new JsonObject
            {
                ["key"] = K(job.Key),
                ["type"] = type,
                ["instanceKey"] = K(job.Inst.Key),
                ["elementInstanceKey"] = K(job.ElementInstanceKey),
                ["elementId"] = job.Element.Id,
                ["bpmnProcessId"] = job.Inst.Def.Id,
                ["processDefinitionKey"] = K(job.Inst.Def.Key),
                ["processDefinitionVersion"] = job.Inst.Def.Version,
                ["worker"] = worker,
                ["retries"] = job.Retries,
                ["deadline"] = job.Deadline,
                ["customHeaders"] = new JsonObject(job.Element.Headers.Select(h => KeyValuePair.Create(h.Key, (JsonNode?)h.Value))),
                ["variables"] = JobVariables(job),
                ["businessId"] = job.Inst.BusinessId,
                ["tags"] = new JsonArray(job.Inst.Tags.Select(t => (JsonNode?)t).ToArray())
            });
        }
        return new JsonObject { ["jobs"] = jobs };
    }

    private JobF ActivatedJob(JsonObject a)
    {
        var key = Key(a, "jobKey");
        if (!_jobs.TryGetValue(key, out var job))
            throw new FakeError("NOT_FOUND", $"no job {key}");
        if (job.State != "ACTIVATED")
            throw new FakeError("REJECTED", $"job {key} is not activated (state {job.State})");
        return job;
    }

    private JsonObject CompleteJob(JsonObject a)
    {
        var job = ActivatedJob(a);
        var vars = Vars(a);
        _jobs.Remove(job.Key);
        Merge(job.Inst, vars);
        Emit("JobCompleted", new JsonObject { ["key"] = K(job.Key) });
        CompleteElement(job.Inst);
        return new JsonObject();
    }

    private JsonObject FailJob(JsonObject a)
    {
        var job = ActivatedJob(a);
        int retries = a["retries"]?.GetValue<int>() ?? throw new FakeError("BAD_REQUEST", "retries missing");
        var message = Str(a, "errorMessage") ?? "";
        long backOff = a["retryBackOffMs"]?.GetValue<long>() ?? 0;
        // Zeebe semantics: failJob variables are local to the task (the instance does not see them).
        if (Vars(a) is { } vars)
        {
            foreach (var (name, value) in vars)
                job.LocalVariables[name] = value?.DeepClone();
        }
        job.Retries = retries;
        job.State = retries > 0 ? "CREATED" : "FAILED";
        job.Worker = null;
        job.Deadline = null;
        job.BackOffUntil = Clock + backOff;
        job.ErrorMessage = message;
        Emit("JobFailed", new JsonObject { ["key"] = K(job.Key), ["retries"] = retries });
        if (retries <= 0)
            RaiseIncident(job.Inst, job.Element.Id, job.ElementInstanceKey, job.Key, "JOB_NO_RETRIES", message);
        return new JsonObject();
    }

    private JsonObject ThrowError(JsonObject a)
    {
        var job = ActivatedJob(a);
        var code = Str(a, "errorCode") ?? throw new FakeError("BAD_REQUEST", "errorCode missing");
        var message = Str(a, "errorMessage");
        Merge(job.Inst, Vars(a));
        job.State = "ERROR_THROWN";
        job.Worker = null;
        job.Deadline = null;
        job.ErrorMessage = message;
        Emit("JobErrorThrown", new JsonObject { ["key"] = K(job.Key), ["errorCode"] = code });
        RaiseIncident(job.Inst, job.Element.Id, job.ElementInstanceKey, job.Key, "UNHANDLED_ERROR_EVENT", $"{code}: {message}");
        return new JsonObject();
    }

    private void RaiseIncident(Inst inst, string elementId, long elementInstanceKey, long? jobKey, string type, string message)
    {
        var incident = new IncidentF { Key = NextKey(), Inst = inst, ElementId = elementId, ElementInstanceKey = elementInstanceKey, JobKey = jobKey, Type = type, Message = message, CreatedAt = Clock };
        _incidents[incident.Key] = incident;
        inst.State = "INCIDENT";
        Emit("IncidentCreated", new JsonObject { ["key"] = K(incident.Key), ["type"] = type });
    }

    private JsonObject UpdateJobRetries(JsonObject a)
    {
        var key = Key(a, "jobKey");
        if (!_jobs.TryGetValue(key, out var job))
            throw new FakeError("NOT_FOUND", $"no job {key}");
        job.Retries = a["retries"]?.GetValue<int>() ?? throw new FakeError("BAD_REQUEST", "retries missing");
        Emit("JobRetriesUpdated", new JsonObject { ["key"] = K(key), ["retries"] = job.Retries });
        return new JsonObject();
    }

    private JsonObject ResolveIncident(JsonObject a)
    {
        var key = Key(a, "incidentKey");
        if (!_incidents.TryGetValue(key, out var incident))
            throw new FakeError("NOT_FOUND", $"no incident {key}");
        if (incident.JobKey is long jobKey && _jobs.TryGetValue(jobKey, out var job))
        {
            if (job.State == "FAILED" && job.Retries <= 0)
                throw new FakeError("REJECTED", $"job {jobKey} has no retries left; update them first");
            job.State = "CREATED";
            job.BackOffUntil = 0;
        }
        _incidents.Remove(key);
        if (!_incidents.Values.Any(i => i.Inst == incident.Inst))
            incident.Inst.State = "ACTIVE";
        Emit("IncidentResolved", new JsonObject { ["key"] = K(key) });
        return new JsonObject();
    }

    // ------------------------------------------------------------------ user tasks

    private TaskF FindTask(JsonObject a)
    {
        var key = Key(a, "userTaskKey");
        return _userTasks.TryGetValue(key, out var task) ? task : throw new FakeError("NOT_FOUND", $"no user task {key}");
    }

    private JsonObject CompleteUserTask(JsonObject a)
    {
        var task = FindTask(a);
        var vars = Vars(a);
        _userTasks.Remove(task.Key);
        Merge(task.Inst, vars);
        Emit("UserTaskCompleted", new JsonObject { ["key"] = K(task.Key) });
        CompleteElement(task.Inst);
        return new JsonObject();
    }

    private JsonObject AssignUserTask(JsonObject a)
    {
        var task = FindTask(a);
        var assignee = Str(a, "assignee") ?? throw new FakeError("BAD_REQUEST", "assignee missing");
        bool allowOverride = a["allowOverride"]?.GetValue<bool>() ?? false;
        if (task.Assignee is not null && task.Assignee != assignee && !allowOverride)
            throw new FakeError("REJECTED", $"user task {task.Key} is already assigned to {task.Assignee}");
        task.Assignee = assignee;
        Emit("UserTaskAssigned", new JsonObject { ["key"] = K(task.Key), ["assignee"] = assignee });
        return new JsonObject();
    }

    private JsonObject UnassignUserTask(JsonObject a)
    {
        var task = FindTask(a);
        task.Assignee = null;
        Emit("UserTaskUnassigned", new JsonObject { ["key"] = K(task.Key) });
        return new JsonObject();
    }

    // ------------------------------------------------------------------ messages, signals, variables, decisions

    private JsonObject PublishMessage(JsonObject a)
    {
        var name = Str(a, "name") ?? throw new FakeError("BAD_REQUEST", "name missing");
        var correlationKey = Str(a, "correlationKey") ?? throw new FakeError("BAD_REQUEST", "correlationKey missing");
        var vars = Vars(a);
        long ttl = a["timeToLiveMs"]?.GetValue<long>() ?? 0;
        var messageId = Str(a, "messageId");
        if (messageId is not null && _buffered.Any(b => b.MessageId == messageId && b.ExpiresAt > Clock))
            throw new FakeError("REJECTED", $"a message with id '{messageId}' is already buffered");

        var matches = _messageSubs.Values.Where(s => s.Name == name && s.CorrelationKey == correlationKey).ToList();
        Emit("MessagePublished", new JsonObject { ["name"] = name, ["correlationKey"] = correlationKey });
        foreach (var sub in matches)
        {
            _messageSubs.Remove(sub.Key);
            Merge(sub.Inst, vars);
            CompleteElement(sub.Inst);
        }
        if (matches.Count == 0 && ttl > 0)
            _buffered.Add(new Buffered(name, correlationKey, vars, Clock + ttl, messageId));
        return new JsonObject();
    }

    private JsonObject BroadcastSignal(JsonObject a)
    {
        var name = Str(a, "name") ?? throw new FakeError("BAD_REQUEST", "name missing");
        var vars = Vars(a);
        Emit("SignalBroadcast", new JsonObject { ["name"] = name });
        foreach (var sub in _signalSubs.Values.Where(s => s.Name == name).ToList())
        {
            _signalSubs.Remove(sub.Key);
            Merge(sub.Inst, vars);
            CompleteElement(sub.Inst);
        }
        return new JsonObject();
    }

    private JsonObject SetVariables(JsonObject a)
    {
        var key = Key(a, "scopeKey");
        var inst = _instances.TryGetValue(key, out var found)
            ? found
            : _instances.Values.FirstOrDefault(i => i.ElementInstanceKey == key) ?? throw new FakeError("NOT_FOUND", $"no scope {key}");
        var vars = Vars(a) ?? throw new FakeError("INVALID_ARGUMENT", "variables missing");
        Merge(inst, vars);
        Emit("VariablesSet", new JsonObject { ["scopeKey"] = K(key) });
        return new JsonObject();
    }

    private JsonObject EvaluateDecision(JsonObject a)
    {
        var id = Str(a, "decisionId") ?? throw new FakeError("BAD_REQUEST", "decisionId missing");
        if (!_decisions.ContainsKey(id))
            throw new FakeError("NOT_FOUND", $"no decision '{id}'");
        var vars = Vars(a) ?? new JsonObject();
        Emit("DecisionEvaluated", new JsonObject { ["decisionId"] = id });
        bool fail = vars["fail"] is JsonValue f && f.TryGetValue<bool>(out var b) && b;
        return new JsonObject
        {
            ["decisionId"] = id,
            ["decisionKey"] = K(_decisions[id].Key),
            ["output"] = fail ? null : new JsonObject { ["decisionId"] = id, ["input"] = vars },
            ["failure"] = fail ? "fake: UNIQUE hit policy matched 2 rules" : null
        };
    }

    // ------------------------------------------------------------------ time

    private JsonObject Tick()
    {
        foreach (var timer in _timers.Values.Where(t => t.DueAt <= Clock).ToList())
        {
            _timers.Remove(timer.Key);
            Emit("TimerTriggered", new JsonObject { ["key"] = K(timer.Key) });
            CompleteElement(timer.Inst);
        }
        foreach (var job in _jobs.Values.Where(j => j.State == "ACTIVATED" && j.Deadline <= Clock).ToList())
        {
            job.State = "CREATED";
            job.Worker = null;
            job.Deadline = null;
            Emit("JobTimedOut", new JsonObject { ["key"] = K(job.Key) });
        }
        return new JsonObject { ["warnings"] = new JsonArray() };
    }

    // ------------------------------------------------------------------ queries

    private JsonObject Snapshot() => new()
    {
        ["clock"] = Clock,
        ["seq"] = Seq,
        ["instances"] = new JsonArray(_instances.Values.Select(i => (JsonNode)InstanceJson(i)).ToArray()),
        ["jobs"] = new JsonArray(_jobs.Values.Select(j => (JsonNode)new JsonObject
        {
            ["key"] = K(j.Key),
            ["type"] = j.Element.JobType,
            ["instanceKey"] = K(j.Inst.Key),
            ["elementInstanceKey"] = K(j.ElementInstanceKey),
            ["elementId"] = j.Element.Id,
            ["state"] = j.State,
            ["retries"] = j.Retries,
            ["worker"] = j.Worker,
            ["deadline"] = j.Deadline,
            ["errorMessage"] = j.ErrorMessage
        }).ToArray()),
        ["userTasks"] = new JsonArray(_userTasks.Values.Select(t => (JsonNode)new JsonObject
        {
            ["key"] = K(t.Key),
            ["instanceKey"] = K(t.Inst.Key),
            ["elementInstanceKey"] = K(t.ElementInstanceKey),
            ["elementId"] = t.Element.Id,
            ["bpmnProcessId"] = t.Inst.Def.Id,
            ["name"] = t.Element.Name,
            ["state"] = "CREATED",
            ["assignee"] = t.Assignee,
            ["candidateGroups"] = new JsonArray(t.Element.CandidateGroups.Select(g => (JsonNode?)g).ToArray()),
            ["candidateUsers"] = new JsonArray(t.Element.CandidateUsers.Select(u => (JsonNode?)u).ToArray()),
            ["dueDate"] = t.Element.DueDate,
            ["followUpDate"] = t.Element.FollowUpDate,
            ["priority"] = t.Element.Priority,
            ["formKey"] = null,
            ["createdAt"] = t.CreatedAt,
            ["variables"] = t.Inst.Variables.DeepClone()
        }).ToArray()),
        ["incidents"] = new JsonArray(_incidents.Values.Select(i => (JsonNode)new JsonObject
        {
            ["key"] = K(i.Key),
            ["instanceKey"] = K(i.Inst.Key),
            ["elementInstanceKey"] = K(i.ElementInstanceKey),
            ["elementId"] = i.ElementId,
            ["jobKey"] = i.JobKey is long jk ? K(jk) : null,
            ["type"] = i.Type,
            ["message"] = i.Message,
            ["createdAt"] = i.CreatedAt
        }).ToArray()),
        ["timers"] = new JsonArray(_timers.Values.Select(t => (JsonNode)new JsonObject
        {
            ["key"] = K(t.Key),
            ["instanceKey"] = K(t.Inst.Key),
            ["elementInstanceKey"] = K(t.ElementInstanceKey),
            ["elementId"] = t.ElementId,
            ["dueAt"] = t.DueAt
        }).ToArray()),
        ["messageSubscriptions"] = new JsonArray(_messageSubs.Values.Select(s => (JsonNode)new JsonObject
        {
            ["key"] = K(s.Key),
            ["instanceKey"] = K(s.Inst.Key),
            ["elementInstanceKey"] = K(s.ElementInstanceKey),
            ["elementId"] = s.ElementId,
            ["messageName"] = s.Name,
            ["correlationKey"] = s.CorrelationKey
        }).ToArray()),
        ["signalSubscriptions"] = new JsonArray(_signalSubs.Values.Select(s => (JsonNode)new JsonObject
        {
            ["key"] = K(s.Key),
            ["instanceKey"] = K(s.Inst.Key),
            ["elementInstanceKey"] = K(s.ElementInstanceKey),
            ["elementId"] = s.ElementId,
            ["signalName"] = s.Name
        }).ToArray())
    };

    private static JsonObject InstanceJson(Inst i) => new()
    {
        ["key"] = K(i.Key),
        ["bpmnProcessId"] = i.Def.Id,
        ["version"] = i.Def.Version,
        ["processDefinitionKey"] = K(i.Def.Key),
        ["state"] = i.State,
        ["businessId"] = i.BusinessId,
        ["tags"] = new JsonArray(i.Tags.Select(t => (JsonNode?)t).ToArray()),
        ["parentInstanceKey"] = null,
        ["createdAt"] = i.CreatedAt,
        ["activeElementIds"] = i.Active is null ? new JsonArray() : new JsonArray(i.Active),
        ["variables"] = i.Variables.DeepClone()
    };

    private JsonObject GetInstance(JsonObject a)
    {
        var key = Key(a, "instanceKey");
        return new JsonObject { ["instance"] = _instances.TryGetValue(key, out var inst) ? InstanceJson(inst) : null };
    }

    private JsonObject History(JsonObject a)
    {
        var inst = FindInstance(Key(a, "instanceKey"));
        return new JsonObject
        {
            ["completedElementIds"] = new JsonArray(inst.Completed.Select(c => (JsonNode?)c).ToArray()),
            ["activeElementIds"] = inst.Active is null ? new JsonArray() : new JsonArray(inst.Active),
            ["takenSequenceFlows"] = new JsonArray(inst.Flows.Select(f => (JsonNode)new JsonObject { ["id"] = f.Id, ["from"] = f.From, ["to"] = f.To }).ToArray()),
            ["incidentElementIds"] = new JsonArray(_incidents.Values.Where(i => i.Inst == inst).Select(i => (JsonNode?)i.ElementId).ToArray())
        };
    }

    private JsonObject Stats() => new()
    {
        ["seq"] = Seq,
        ["clock"] = Clock,
        ["instances"] = _instances.Count,
        ["activeInstances"] = _instances.Values.Count(i => i.State == "ACTIVE"),
        ["jobs"] = _jobs.Count,
        ["userTasks"] = _userTasks.Count,
        ["timers"] = _timers.Count,
        ["incidents"] = _incidents.Count
    };

    // ------------------------------------------------------------------ helpers

    private long NextKey() => _nextKey++;

    private static string K(long key) => key.ToString(CultureInfo.InvariantCulture);

    private Inst FindInstance(long key) =>
        _instances.TryGetValue(key, out var inst) ? inst : throw new FakeError("NOT_FOUND", $"no process instance {key}");

    private static string? Str(JsonObject a, string name) =>
        a[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static long Key(JsonObject a, string name)
    {
        if (a[name] is not JsonValue v || !v.TryGetValue<string>(out var s))
            throw new FakeError("BAD_REQUEST", $"{name} must be a decimal string");
        return long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var key)
            ? key
            : throw new FakeError("INVALID_ARGUMENT", $"{name} '{s}' is not a key");
    }

    private static JsonObject? Vars(JsonObject a) => a["variables"] switch
    {
        null => null,
        JsonObject o => (JsonObject)o.DeepClone(),
        _ => throw new FakeError("INVALID_ARGUMENT", "variables must be a JSON object")
    };

    private static JsonObject JobVariables(JobF job)
    {
        var vars = (JsonObject)job.Inst.Variables.DeepClone();
        foreach (var (name, value) in job.LocalVariables)
            vars[name] = value?.DeepClone();
        return vars;
    }

    private static void Merge(Inst inst, JsonObject? vars)
    {
        if (vars is null)
            return;
        foreach (var (name, value) in vars)
            inst.Variables[name] = value?.DeepClone();
    }

    // ------------------------------------------------------------------ state types

    private enum ElementKind { Service, User, Timer, Message, Signal }

    private sealed class ProcessDef
    {
        public string Id = "";
        public int Version;
        public long Key;
        public string StartId = "start";
        public string EndId = "end";
        public List<ElementDef> Elements { get; } = new();
    }

    private sealed class ElementDef
    {
        public string Id = "";
        public ElementKind Kind;
        public string JobType = "";
        public int Retries = 3;
        public Dictionary<string, string> Headers = new();
        public string? Name;
        public string? Assignee;
        public List<string> CandidateGroups = new();
        public List<string> CandidateUsers = new();
        public string? DueDate;
        public string? FollowUpDate;
        public int? Priority;
        public TimeSpan Duration;
        public string? CorrelationVariable;
    }

    private sealed class Inst
    {
        public long Key;
        public ProcessDef Def = null!;
        public string State = "ACTIVE";
        public string? BusinessId;
        public List<string> Tags = new();
        public JsonObject Variables = new();
        public int Index = -1;
        public string? Active;
        public long ElementInstanceKey;
        public long CreatedAt;
        public List<string> Completed { get; } = new();
        public List<(string? Id, string From, string To)> Flows { get; } = new();
    }

    private sealed class JobF
    {
        public long Key;
        public Inst Inst = null!;
        public ElementDef Element = null!;
        public long ElementInstanceKey;
        public string State = "CREATED";
        public int Retries;
        public string? Worker;
        public long? Deadline;
        public long BackOffUntil;
        public string? ErrorMessage;
        public JsonObject LocalVariables = new();
    }

    private sealed class TaskF
    {
        public long Key;
        public Inst Inst = null!;
        public ElementDef Element = null!;
        public long ElementInstanceKey;
        public string? Assignee;
        public long CreatedAt;
    }

    private sealed class TimerF
    {
        public long Key;
        public Inst Inst = null!;
        public string ElementId = "";
        public long ElementInstanceKey;
        public long DueAt;
    }

    private sealed class SubF
    {
        public long Key;
        public Inst Inst = null!;
        public string ElementId = "";
        public long ElementInstanceKey;
        public string Name = "";
        public string? CorrelationKey;
    }

    private sealed class IncidentF
    {
        public long Key;
        public Inst Inst = null!;
        public string ElementId = "";
        public long ElementInstanceKey;
        public long? JobKey;
        public string Type = "";
        public string Message = "";
        public long CreatedAt;
    }

    private sealed record Buffered(string Name, string CorrelationKey, JsonObject? Variables, long ExpiresAt, string? MessageId);
}
