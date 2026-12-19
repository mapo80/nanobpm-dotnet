using System.Text.Json;
using System.Text.Json.Nodes;

namespace NanoBpm.DotNet.Tests;

/// <summary>Every operation of <see cref="BpmEngine"/>, end to end over the fake worker.</summary>
public class EngineOperationsTests
{
    private static readonly string OrderProcess = Bpmn.Process("order",
        Bpmn.Service("Charge", "charge", retries: 3, headerKey: "currency", headerValue: "EUR"),
        Bpmn.User("Approve", "Approve order", groups: "managers, finance", users: "alice", dueDate: "2026-02-01T00:00:00Z", priority: 70));

    [Fact]
    public async Task Start_ReportsWorkerInfo()
    {
        await using var engine = await Fake.StartAsync();
        Assert.Equal("0.1.0-fake", engine.WorkerVersion);
        Assert.StartsWith("fake-", engine.EngineRevision);
        Assert.NotNull(engine.WorkerProcessId);
        Assert.Equal(0, engine.RestartCount);
        Assert.Equal(0, engine.LastSeq);
        Assert.Equal(Fake.WorkerPath, engine.WorkerPath);
        Assert.IsType<InMemoryJournal>(engine.Journal);
    }

    [Fact]
    public async Task Deploy_ReturnsProcessesWithVersions()
    {
        await using var engine = await Fake.StartAsync();
        var first = await engine.DeployAsync(OrderProcess, "order.bpmn");
        var second = await engine.DeployAsync(OrderProcess);
        var p = Assert.Single(first.Processes);
        Assert.Equal("order", p.BpmnProcessId);
        Assert.Equal(1, p.Version);
        Assert.True(p.ProcessDefinitionKey > 0);
        Assert.Empty(first.Decisions);
        Assert.Equal(2, Assert.Single(second.Processes).Version);
    }

    [Fact]
    public async Task Deploy_Dmn_ReturnsDecisions_AndEvaluates()
    {
        await using var engine = await Fake.StartAsync();
        var deployment = await engine.DeployAsync(Bpmn.Dmn, "risk.dmn");
        var d = Assert.Single(deployment.Decisions);
        Assert.Equal("risk", d.DecisionId);
        Assert.Equal(1, d.Version);
        Assert.True(d.DecisionKey > 0);

        var output = await engine.EvaluateDecisionAsync("risk", new { amount = 1200 });
        Assert.Equal("risk", output.GetProperty("decisionId").GetString());
        Assert.Equal(1200, output.GetProperty("input").GetProperty("amount").GetInt32());

        var none = await engine.EvaluateDecisionAsync("risk");
        Assert.Equal(JsonValueKind.Object, none.GetProperty("input").ValueKind);

        // A failed evaluation is journaled, then reported as Rejected.
        long seq = engine.LastSeq;
        var failed = await Assert.ThrowsAsync<BpmEngineException>(() => engine.EvaluateDecisionAsync("risk", new { fail = true }));
        Assert.Equal(BpmEngineErrorCode.Rejected, failed.ErrorCode);
        Assert.Contains("UNIQUE hit policy", failed.Message);
        Assert.Equal(seq + 1, engine.LastSeq);

        var unknown = await Assert.ThrowsAsync<BpmEngineException>(() => engine.EvaluateDecisionAsync("nope"));
        Assert.Equal(BpmEngineErrorCode.NotFound, unknown.ErrorCode);
    }

    [Fact]
    public async Task Deploy_InvalidXml_IsParseError()
    {
        await using var engine = await Fake.StartAsync();
        var ex = await Assert.ThrowsAsync<BpmEngineException>(() => engine.DeployAsync("<not-closed"));
        Assert.Equal(BpmEngineErrorCode.ParseError, ex.ErrorCode);
        Assert.Contains("deploy failed (PARSE_ERROR)", ex.Message);
    }

    [Fact]
    public async Task DeployFile_UsesFileName()
    {
        var dir = Fake.NewTempDir();
        try
        {
            var path = Path.Combine(dir, "order.bpmn");
            await File.WriteAllTextAsync(path, OrderProcess);
            await using var engine = await Fake.StartAsync();
            var deployment = await engine.DeployFileAsync(path);
            Assert.Equal("order", Assert.Single(deployment.Processes).BpmnProcessId);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task CreateInstance_ReturnsTheLiveInstance()
    {
        await using var engine = await Fake.StartAsync();
        var deployment = await engine.DeployAsync(OrderProcess);
        var instance = await engine.CreateInstanceAsync("order", new { orderId = "A-1", amount = 42.5 },
            new CreateInstanceOptions { BusinessId = "A-1", Tags = new[] { "web", "eu" } });

        Assert.True(instance.Key > 0);
        Assert.Equal("order", instance.BpmnProcessId);
        Assert.Equal(1, instance.Version);
        Assert.Equal(deployment.Processes[0].ProcessDefinitionKey, instance.ProcessDefinitionKey);
        Assert.Equal(ProcessInstanceState.Active, instance.State);
        Assert.False(instance.IsEnded);
        Assert.Equal("A-1", instance.BusinessId);
        Assert.Equal(new[] { "web", "eu" }, instance.Tags);
        Assert.Null(instance.ParentInstanceKey);
        Assert.Equal(Fake.Epoch, instance.CreatedAt);
        Assert.Equal(new[] { "Charge" }, instance.ActiveElementIds);
        Assert.Equal("A-1", instance.GetVariable<string>("orderId"));
        Assert.Equal(42.5, instance.GetVariable<double>("amount"));
        Assert.True(engine.LastSeq > 0);
    }

    [Fact]
    public async Task CreateInstance_SpecificVersion_AndNotFound()
    {
        await using var engine = await Fake.StartAsync();
        await engine.DeployAsync(OrderProcess);
        await engine.DeployAsync(OrderProcess);
        var v1 = await engine.CreateInstanceAsync("order", options: new CreateInstanceOptions { Version = 1 });
        Assert.Equal(1, v1.Version);

        var ex = await Assert.ThrowsAsync<BpmEngineException>(() => engine.CreateInstanceAsync("missing"));
        Assert.Equal(BpmEngineErrorCode.NotFound, ex.ErrorCode);
        ex = await Assert.ThrowsAsync<BpmEngineException>(() => engine.CreateInstanceAsync("order", options: new CreateInstanceOptions { Version = 9 }));
        Assert.Equal(BpmEngineErrorCode.NotFound, ex.ErrorCode);
    }

    [Fact]
    public async Task CreateInstance_StraightThroughProcess_IsCompleted()
    {
        await using var engine = await Fake.StartAsync();
        await engine.DeployAsync(Bpmn.Process("noop"));
        var instance = await engine.CreateInstanceAsync("noop");
        Assert.Equal(ProcessInstanceState.Completed, instance.State);
        Assert.True(instance.IsEnded);
        Assert.Empty(instance.ActiveElementIds);
    }

    [Fact]
    public async Task CreateInstance_ReadBackFails_ReturnsMinimalInstance()
    {
        await using var engine = await Fake.StartAsync();
        await engine.DeployAsync(OrderProcess);
        await engine.SendRawAsync("fakeArm", w => { w.WriteString("op", "getInstance"); w.WriteString("fault", "error=INTERNAL"); });
        var instance = await engine.CreateInstanceAsync("order");
        Assert.True(instance.Key > 0);
        Assert.Equal(ProcessInstanceState.Active, instance.State);
        Assert.Empty(instance.ActiveElementIds);
        Assert.Empty(instance.Variables);
        Assert.NotNull(instance.ProcessDefinitionKey);

        // The worker was restarted from the journal and still knows the instance.
        var again = await engine.GetInstanceAsync(instance.Key);
        Assert.NotNull(again);
        Assert.Equal(1, engine.RestartCount);
    }

    [Fact]
    public async Task Jobs_ActivateCompleteFailThrowRetries()
    {
        await using var engine = await Fake.StartAsync();
        await engine.DeployAsync(OrderProcess);
        var instance = await engine.CreateInstanceAsync("order", new { orderId = "A-2" }, new CreateInstanceOptions { BusinessId = "B-2", Tags = new[] { "t1" } });

        var jobs = await engine.ActivateJobsAsync("charge", "w1", maxJobs: 5, timeout: TimeSpan.FromSeconds(30));
        var job = Assert.Single(jobs);
        Assert.Equal("charge", job.Type);
        Assert.Equal(instance.Key, job.InstanceKey);
        Assert.True(job.ElementInstanceKey > 0);
        Assert.Equal("Charge", job.ElementId);
        Assert.Equal("order", job.BpmnProcessId);
        Assert.Equal(instance.ProcessDefinitionKey, job.ProcessDefinitionKey);
        Assert.Equal(1, job.ProcessDefinitionVersion);
        Assert.Equal("w1", job.Worker);
        Assert.Equal(3, job.Retries);
        Assert.Equal(Fake.Epoch + TimeSpan.FromSeconds(30), job.Deadline);
        Assert.Equal("EUR", job.CustomHeaders["currency"]);
        Assert.Equal("A-2", job.GetVariable<string>("orderId"));
        Assert.Equal("B-2", job.BusinessId);
        Assert.Equal(new[] { "t1" }, job.Tags);

        // Not activated again while locked.
        Assert.Empty(await engine.ActivateJobsAsync("charge", "w2"));

        // Fail with retries left: back to activatable, retries updated, variables local to the task.
        await engine.FailJobAsync(job.Key, 2, "card declined", variables: new { attempt = 1 });
        var snapshot = await engine.GetSnapshotAsync();
        var listed = Assert.Single(snapshot.Jobs);
        Assert.Equal("CREATED", listed.State);
        Assert.Equal(2, listed.Retries);
        Assert.Null(listed.Worker);
        Assert.Null(listed.Deadline);
        Assert.Equal("card declined", listed.ErrorMessage);
        Assert.Equal(job.Key, listed.Key);
        Assert.Equal("charge", listed.Type);
        Assert.Equal(instance.Key, listed.InstanceKey);
        Assert.Equal(job.ElementInstanceKey, listed.ElementInstanceKey);
        Assert.Equal("Charge", listed.ElementId);

        job = Assert.Single(await engine.ActivateJobsAsync("charge", "w1"));
        Assert.Equal(2, job.Retries);
        Assert.Equal(1, job.GetVariable<int>("attempt"));
        var active = Assert.Single((await engine.GetSnapshotAsync()).Jobs);
        Assert.Equal("ACTIVATED", active.State);
        Assert.Equal("w1", active.Worker);
        Assert.NotNull(active.Deadline);
        await engine.UpdateJobRetriesAsync(job.Key, 5);
        await engine.CompleteJobAsync(job.Key, new { charged = true });

        var after = await engine.GetInstanceAsync(instance.Key);
        Assert.NotNull(after);
        Assert.Equal(new[] { "Approve" }, after!.ActiveElementIds);
        Assert.True(after.GetVariable<bool>("charged"));
        Assert.False(after.TryGetVariable<int>("attempt", out _));

        var rejected = await Assert.ThrowsAsync<BpmEngineException>(() => engine.CompleteJobAsync(job.Key));
        Assert.Equal(BpmEngineErrorCode.NotFound, rejected.ErrorCode);
    }

    [Fact]
    public async Task Jobs_CompleteNotActivated_IsRejected()
    {
        await using var engine = await Fake.StartAsync();
        await engine.DeployAsync(OrderProcess);
        await engine.CreateInstanceAsync("order");
        var job = Assert.Single((await engine.GetSnapshotAsync()).Jobs);
        var ex = await Assert.ThrowsAsync<BpmEngineException>(() => engine.CompleteJobAsync(job.Key));
        Assert.Equal(BpmEngineErrorCode.Rejected, ex.ErrorCode);
    }

    [Fact]
    public async Task Jobs_FailWithoutRetries_RaisesIncident_ThenResolve()
    {
        await using var engine = await Fake.StartAsync();
        await engine.DeployAsync(OrderProcess);
        var instance = await engine.CreateInstanceAsync("order");
        var job = Assert.Single(await engine.ActivateJobsAsync("charge", "w"));
        await engine.FailJobAsync(job.Key, 0, "boom", retryBackOff: TimeSpan.FromSeconds(1));

        var snapshot = await engine.GetSnapshotAsync();
        var incident = Assert.Single(snapshot.Incidents);
        Assert.Equal(instance.Key, incident.InstanceKey);
        Assert.Equal("Charge", incident.ElementId);
        Assert.Equal(job.Key, incident.JobKey);
        Assert.Equal("JOB_NO_RETRIES", incident.Type);
        Assert.Equal("boom", incident.Message);
        Assert.Equal(job.ElementInstanceKey, incident.ElementInstanceKey);
        Assert.Equal(Fake.Epoch, incident.CreatedAt);
        Assert.Equal("FAILED", Assert.Single(snapshot.Jobs).State);
        Assert.Equal(ProcessInstanceState.Incident, Assert.Single(snapshot.Instances).State);
        Assert.Equal(new[] { "Charge" }, (await engine.GetHistoryAsync(instance.Key)).IncidentElementIds);

        var rejected = await Assert.ThrowsAsync<BpmEngineException>(() => engine.ResolveIncidentAsync(incident.Key));
        Assert.Equal(BpmEngineErrorCode.Rejected, rejected.ErrorCode);

        await engine.UpdateJobRetriesAsync(job.Key, 1);
        await engine.ResolveIncidentAsync(incident.Key);
        Assert.Equal(ProcessInstanceState.Active, (await engine.GetInstanceAsync(instance.Key))!.State);
        Assert.Single(await engine.ActivateJobsAsync("charge", "w"));
    }

    [Fact]
    public async Task Jobs_ThrowError_RaisesIncidentInFake()
    {
        await using var engine = await Fake.StartAsync();
        await engine.DeployAsync(OrderProcess);
        await engine.CreateInstanceAsync("order");
        var job = Assert.Single(await engine.ActivateJobsAsync("charge", "w"));
        await engine.ThrowErrorAsync(job.Key, "CARD_DECLINED", "declined", new { reason = "limit" });
        var snapshot = await engine.GetSnapshotAsync();
        var incident = Assert.Single(snapshot.Incidents);
        Assert.Equal("UNHANDLED_ERROR_EVENT", incident.Type);
        Assert.Equal("CARD_DECLINED: declined", incident.Message);
        Assert.Equal(job.Key, incident.JobKey);
        Assert.Equal("ERROR_THROWN", Assert.Single(snapshot.Jobs).State);
        Assert.Equal("limit", Assert.Single(snapshot.Instances).GetVariable<string>("reason"));

        await engine.ResolveIncidentAsync(incident.Key);
        job = Assert.Single(await engine.ActivateJobsAsync("charge", "w"));
        await engine.ThrowErrorAsync(job.Key, "NO_MESSAGE");
        Assert.Contains((await engine.GetSnapshotAsync()).Incidents, i => i.Message == "NO_MESSAGE: ");
    }

    [Fact]
    public async Task UserTasks_QueryAssignUnassignComplete()
    {
        await using var engine = await Fake.StartAsync();
        await engine.DeployAsync(OrderProcess);
        await engine.DeployAsync(Bpmn.Process("other", Bpmn.User("Review", "Review", assignee: "bob")));
        var order = await engine.CreateInstanceAsync("order", new { orderId = "A-3" });
        var other = await engine.CreateInstanceAsync("other");
        await engine.CompleteJobAsync(Assert.Single(await engine.ActivateJobsAsync("charge", "w")).Key);

        var all = await engine.GetUserTasksAsync();
        Assert.Equal(2, all.Count);

        var approve = Assert.Single(await engine.GetUserTasksAsync(new UserTaskQuery { CandidateGroup = "finance" }));
        Assert.Equal(order.Key, approve.InstanceKey);
        Assert.Equal("Approve", approve.ElementId);
        Assert.Equal("order", approve.BpmnProcessId);
        Assert.Equal("Approve order", approve.Name);
        Assert.Equal("CREATED", approve.State);
        Assert.Null(approve.Assignee);
        Assert.Equal(new[] { "managers", "finance" }, approve.CandidateGroups);
        Assert.Equal(new[] { "alice" }, approve.CandidateUsers);
        Assert.Equal("2026-02-01T00:00:00Z", approve.DueDate);
        Assert.Null(approve.FollowUpDate);
        Assert.Equal(70, approve.Priority);
        Assert.Null(approve.FormKey);
        Assert.Equal(Fake.Epoch, approve.CreatedAt);
        Assert.True(approve.ElementInstanceKey > 0);
        Assert.Equal("A-3", approve.GetVariable<string>("orderId"));

        Assert.Single(await engine.GetUserTasksAsync(new UserTaskQuery { InstanceKey = other.Key }));
        Assert.Single(await engine.GetUserTasksAsync(new UserTaskQuery { ElementId = "Review" }));
        Assert.Single(await engine.GetUserTasksAsync(new UserTaskQuery { Assignee = "bob" }));
        Assert.Single(await engine.GetUserTasksAsync(new UserTaskQuery { CandidateUser = "alice" }));
        Assert.Single(await engine.GetUserTasksAsync(new UserTaskQuery { BpmnProcessId = "other" }));
        Assert.Empty(await engine.GetUserTasksAsync(new UserTaskQuery { BpmnProcessId = "order", Assignee = "bob" }));

        await engine.AssignUserTaskAsync(approve.Key, "carol");
        var ex = await Assert.ThrowsAsync<BpmEngineException>(() => engine.AssignUserTaskAsync(approve.Key, "dave"));
        Assert.Equal(BpmEngineErrorCode.Rejected, ex.ErrorCode);
        await engine.AssignUserTaskAsync(approve.Key, "dave", allowOverride: true);
        Assert.Equal("dave", Assert.Single(await engine.GetUserTasksAsync(new UserTaskQuery { InstanceKey = order.Key })).Assignee);
        await engine.UnassignUserTaskAsync(approve.Key);
        Assert.Null(Assert.Single(await engine.GetUserTasksAsync(new UserTaskQuery { InstanceKey = order.Key })).Assignee);

        await engine.CompleteUserTaskAsync(approve.Key, new { approved = true });
        var done = await engine.GetInstanceAsync(order.Key);
        Assert.Equal(ProcessInstanceState.Completed, done!.State);
        Assert.True(done.GetVariable<bool>("approved"));

        var history = await engine.GetHistoryAsync(order.Key);
        Assert.Equal(new[] { "Start", "Charge", "Approve", "End" }, history.CompletedElementIds);
        Assert.Empty(history.ActiveElementIds);
        Assert.Equal(3, history.TakenSequenceFlows.Count);
        Assert.Equal("Start", history.TakenSequenceFlows[0].From);
        Assert.Equal("Charge", history.TakenSequenceFlows[0].To);
        Assert.Equal("flow_Start_Charge", history.TakenSequenceFlows[0].Id);
        Assert.Null(history.TakenSequenceFlows[2].Id);

        var notFound = await Assert.ThrowsAsync<BpmEngineException>(() => engine.CompleteUserTaskAsync(approve.Key));
        Assert.Equal(BpmEngineErrorCode.NotFound, notFound.ErrorCode);
    }

    [Fact]
    public async Task Messages_CorrelateAndBuffer()
    {
        var msg = Bpmn.MessageDef("Msg_Paid", "payment-received", "orderId");
        await using var engine = await Fake.StartAsync();
        await engine.DeployAsync(Bpmn.Process("pay", new[] { Bpmn.MessageCatch("WaitPayment", "Msg_Paid") }, new[] { msg }));

        var a = await engine.CreateInstanceAsync("pay", new { orderId = "A" });
        var subscription = Assert.Single((await engine.GetSnapshotAsync()).MessageSubscriptions);
        Assert.Equal(a.Key, subscription.InstanceKey);
        Assert.Equal("WaitPayment", subscription.ElementId);
        Assert.Equal("payment-received", subscription.MessageName);
        Assert.Equal("A", subscription.CorrelationKey);
        Assert.True(subscription.ElementInstanceKey > 0);
        Assert.True(subscription.Key > 0);

        await engine.PublishMessageAsync("payment-received", "other");
        Assert.Equal(ProcessInstanceState.Active, (await engine.GetInstanceAsync(a.Key))!.State);
        await engine.PublishMessageAsync("payment-received", "A", new { paid = 10 });
        var done = await engine.GetInstanceAsync(a.Key);
        Assert.Equal(ProcessInstanceState.Completed, done!.State);
        Assert.Equal(10, done.GetVariable<int>("paid"));

        // Buffered with a time to live, correlated when the subscription opens.
        await engine.PublishMessageAsync("payment-received", "B", new { early = true }, TimeSpan.FromMinutes(1), "m-1");
        var dup = await Assert.ThrowsAsync<BpmEngineException>(() =>
            engine.PublishMessageAsync("payment-received", "B", null, TimeSpan.FromMinutes(1), "m-1"));
        Assert.Equal(BpmEngineErrorCode.Rejected, dup.ErrorCode);
        var b = await engine.CreateInstanceAsync("pay", new { orderId = "B" });
        Assert.Equal(ProcessInstanceState.Completed, b.State);
        Assert.True(b.GetVariable<bool>("early"));
    }

    [Fact]
    public async Task Signals_Broadcast()
    {
        await using var engine = await Fake.StartAsync();
        await engine.DeployAsync(Bpmn.Process("sig", new[] { Bpmn.SignalCatch("WaitGo", "Sig_Go") }, new[] { Bpmn.SignalDef("Sig_Go", "go") }));
        var a = await engine.CreateInstanceAsync("sig");
        var b = await engine.CreateInstanceAsync("sig");
        var subscriptions = (await engine.GetSnapshotAsync()).SignalSubscriptions;
        Assert.Equal(2, subscriptions.Count);
        Assert.Equal("go", subscriptions[0].SignalName);
        Assert.Equal("WaitGo", subscriptions[0].ElementId);
        Assert.Equal(a.Key, subscriptions[0].InstanceKey);
        Assert.True(subscriptions[0].ElementInstanceKey > 0);

        await engine.BroadcastSignalAsync("go", new { went = true });
        Assert.Equal(ProcessInstanceState.Completed, (await engine.GetInstanceAsync(a.Key))!.State);
        Assert.True((await engine.GetInstanceAsync(b.Key))!.GetVariable<bool>("went"));
        await engine.BroadcastSignalAsync("nobody-listens");
    }

    [Fact]
    public async Task Timers_FireOnTick()
    {
        var clock = Fake.NewClock();
        await using var engine = await Fake.StartAsync(time: clock);
        await engine.DeployAsync(Bpmn.Process("wait", Bpmn.Timer("Wait5", "PT5S")));
        var instance = await engine.CreateInstanceAsync("wait");
        var timer = Assert.Single((await engine.GetSnapshotAsync()).Timers);
        Assert.Equal(instance.Key, timer.InstanceKey);
        Assert.Equal("Wait5", timer.ElementId);
        Assert.True(timer.ElementInstanceKey > 0);
        Assert.Equal(Fake.Epoch.AddSeconds(5), timer.DueAt);

        clock.Advance(TimeSpan.FromSeconds(4));
        await engine.TickAsync();
        Assert.Equal(ProcessInstanceState.Active, (await engine.GetInstanceAsync(instance.Key))!.State);

        clock.Advance(TimeSpan.FromSeconds(1));
        await engine.TickAsync();
        Assert.Equal(ProcessInstanceState.Completed, (await engine.GetInstanceAsync(instance.Key))!.State);
    }

    [Fact]
    public async Task Tick_ExpiresJobLocks()
    {
        var clock = Fake.NewClock();
        await using var engine = await Fake.StartAsync(time: clock);
        await engine.DeployAsync(OrderProcess);
        await engine.CreateInstanceAsync("order");
        Assert.Single(await engine.ActivateJobsAsync("charge", "w", timeout: TimeSpan.FromSeconds(10)));
        clock.Advance(TimeSpan.FromSeconds(10));
        await engine.TickAsync();
        Assert.Equal("CREATED", Assert.Single((await engine.GetSnapshotAsync()).Jobs).State);
        Assert.Single(await engine.ActivateJobsAsync("charge", "w"));
    }

    [Fact]
    public async Task Tick_Warnings_AreLogged()
    {
        var logger = new ListLogger();
        await using var engine = await Fake.StartAsync(logger: logger);
        await engine.SendRawAsync("fakeArm", w => { w.WriteString("op", "tick"); w.WriteString("fault", "warnings"); });
        await engine.TickAsync();
        Assert.True(logger.Contains(Microsoft.Extensions.Logging.LogLevel.Warning, "fake warning 2"));
    }

    [Fact]
    public async Task Variables_SetAndCancel()
    {
        await using var engine = await Fake.StartAsync();
        await engine.DeployAsync(OrderProcess);
        var instance = await engine.CreateInstanceAsync("order");
        await engine.SetVariablesAsync(instance.Key, new Dictionary<string, object?> { ["x"] = 1, ["y"] = null });
        var job = Assert.Single((await engine.GetSnapshotAsync()).Jobs);
        await engine.SetVariablesAsync(job.ElementInstanceKey, new JsonObject { ["z"] = "local" }, local: true);
        var read = await engine.GetInstanceAsync(instance.Key);
        Assert.Equal(1, read!.GetVariable<int>("x"));
        Assert.Null(read.GetVariable<string>("y"));
        Assert.Equal("local", read.GetVariable<string>("z"));

        var notFound = await Assert.ThrowsAsync<BpmEngineException>(() => engine.SetVariablesAsync(123, new { a = 1 }));
        Assert.Equal(BpmEngineErrorCode.NotFound, notFound.ErrorCode);

        await engine.CancelInstanceAsync(instance.Key);
        var canceled = await engine.GetInstanceAsync(instance.Key);
        Assert.Equal(ProcessInstanceState.Canceled, canceled!.State);
        Assert.Empty((await engine.GetSnapshotAsync()).Jobs);
        var again = await Assert.ThrowsAsync<BpmEngineException>(() => engine.CancelInstanceAsync(instance.Key));
        Assert.Equal(BpmEngineErrorCode.NotFound, again.ErrorCode);
    }

    [Fact]
    public async Task Queries_StatsSnapshotAndUnknownInstance()
    {
        var clock = Fake.NewClock();
        await using var engine = await Fake.StartAsync(time: clock);
        await engine.DeployAsync(OrderProcess);
        await engine.CreateInstanceAsync("order");
        clock.Advance(TimeSpan.FromMinutes(1));

        var stats = await engine.GetStatsAsync();
        Assert.Equal(engine.LastSeq, stats.Seq);
        Assert.Equal(Fake.Epoch.AddMinutes(1), stats.Clock);
        Assert.Equal(1, stats.Instances);
        Assert.Equal(1, stats.ActiveInstances);
        Assert.Equal(1, stats.Jobs);
        Assert.Equal(0, stats.UserTasks);
        Assert.Equal(0, stats.Timers);
        Assert.Equal(0, stats.Incidents);

        var snapshot = await engine.GetSnapshotAsync();
        Assert.Equal(Fake.Epoch.AddMinutes(1), snapshot.Clock);
        Assert.Equal(engine.LastSeq, snapshot.Seq);

        Assert.Null(await engine.GetInstanceAsync(987654321));
        var ex = await Assert.ThrowsAsync<BpmEngineException>(() => engine.GetHistoryAsync(987654321));
        Assert.Equal(BpmEngineErrorCode.NotFound, ex.ErrorCode);
    }

    [Fact]
    public async Task Requests_CarryTheTimeProviderClock()
    {
        var clock = Fake.NewClock();
        await using var engine = await Fake.StartAsync(time: clock);
        Assert.Equal(Fake.Epoch, (await engine.GetStatsAsync()).Clock);
        clock.Advance(TimeSpan.FromHours(3));
        Assert.Equal(Fake.Epoch.AddHours(3), (await engine.GetSnapshotAsync()).Clock);
    }

    [Fact]
    public async Task ArgumentValidation()
    {
        await using var engine = await Fake.StartAsync();
        await Assert.ThrowsAsync<ArgumentNullException>(() => engine.DeployAsync(null!));
        await Assert.ThrowsAsync<ArgumentException>(() => engine.DeployAsync(""));
        await Assert.ThrowsAsync<ArgumentException>(() => engine.CreateInstanceAsync(""));
        await Assert.ThrowsAsync<ArgumentException>(() => engine.CreateInstanceAsync("p", new[] { 1, 2 }));
        await Assert.ThrowsAsync<ArgumentException>(() => engine.ActivateJobsAsync("", "w"));
        await Assert.ThrowsAsync<ArgumentException>(() => engine.ActivateJobsAsync("t", ""));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => engine.ActivateJobsAsync("t", "w", 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => engine.ActivateJobsAsync("t", "w", 1, TimeSpan.Zero));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => engine.FailJobAsync(1, -1, "x"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => engine.FailJobAsync(1, 1, "x", TimeSpan.FromSeconds(-1)));
        await Assert.ThrowsAsync<ArgumentException>(() => engine.ThrowErrorAsync(1, ""));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => engine.UpdateJobRetriesAsync(1, -1));
        await Assert.ThrowsAsync<ArgumentException>(() => engine.AssignUserTaskAsync(1, ""));
        await Assert.ThrowsAsync<ArgumentException>(() => engine.PublishMessageAsync("", "k"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => engine.PublishMessageAsync("m", "k", null, TimeSpan.FromSeconds(-1)));
        await Assert.ThrowsAsync<ArgumentException>(() => engine.BroadcastSignalAsync(""));
        await Assert.ThrowsAsync<ArgumentNullException>(() => engine.SetVariablesAsync(1, null!));
        await Assert.ThrowsAsync<ArgumentException>(() => engine.SetVariablesAsync(1, "text"));
        await Assert.ThrowsAsync<ArgumentException>(() => engine.EvaluateDecisionAsync(""));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => engine.WaitForCompletionAsync(1, TimeSpan.FromSeconds(-2)));
        await Assert.ThrowsAsync<ArgumentException>(() => engine.CompleteJobAsync(1, 42));
        await Assert.ThrowsAsync<ArgumentException>(() => engine.CompleteUserTaskAsync(1, JsonDocument.Parse("[1]").RootElement));
        Assert.Throws<ArgumentException>(() => engine.CreateJobWorker("", (_, _) => Task.CompletedTask));
        Assert.Throws<ArgumentNullException>(() => engine.CreateJobWorker("t", (Func<ActivatedJob, CancellationToken, Task>)null!));
        Assert.Equal(0, engine.RestartCount);
    }

    [Fact]
    public async Task FailJob_NullMessage_And_PublishNullCorrelationKey_AreAccepted()
    {
        await using var engine = await Fake.StartAsync();
        await engine.DeployAsync(OrderProcess);
        await engine.CreateInstanceAsync("order");
        var job = Assert.Single(await engine.ActivateJobsAsync("charge", "w"));
        await engine.FailJobAsync(job.Key, 1, null!);
        await engine.PublishMessageAsync("m", null!);
    }

    [Fact]
    public async Task ServerErrors_MapToErrorCodes()
    {
        await using var engine = await Fake.StartAsync();
        foreach (var (code, expected) in new[]
        {
            ("BAD_REQUEST", BpmEngineErrorCode.BadRequest),
            ("INVALID_ARGUMENT", BpmEngineErrorCode.InvalidArgument),
            ("PARSE_ERROR", BpmEngineErrorCode.ParseError),
            ("NOT_FOUND", BpmEngineErrorCode.NotFound),
            ("REJECTED", BpmEngineErrorCode.Rejected),
            ("INVALID_STATE", BpmEngineErrorCode.InvalidState),
            ("SOMETHING_NEW", BpmEngineErrorCode.Internal)
        })
        {
            var ex = await Assert.ThrowsAsync<BpmEngineException>(() => engine.BroadcastSignalAsync("fault:error=" + code));
            Assert.Equal(expected, ex.ErrorCode);
            Assert.Contains("fake error " + code, ex.Message);
        }
        // Only the unknown code (mapped to Internal) discarded the worker: the next call restarts it.
        Assert.Equal(0, engine.RestartCount);
        Assert.Null(engine.WorkerProcessId);
        var unknownOp = await Assert.ThrowsAsync<BpmEngineException>(() => engine.SendRawAsync("noSuchOp", null));
        Assert.Equal(BpmEngineErrorCode.BadRequest, unknownOp.ErrorCode);
        Assert.Equal(1, engine.RestartCount);
    }

    [Fact]
    public async Task OkWithoutResult_IsAnEmptyObject()
    {
        await using var engine = await Fake.StartAsync();
        var result = await engine.SendRawAsync("anything", w => w.WriteString("x", "fault:empty-ok"));
        Assert.Equal(JsonValueKind.Object, result.ValueKind);
        Assert.Empty(result.EnumerateObject());
        var output = await engine.EvaluateDecisionAsync("fault:empty-ok");
        Assert.Equal(JsonValueKind.Undefined, output.ValueKind);
    }
}
