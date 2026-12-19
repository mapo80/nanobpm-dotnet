using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace NanoBpm.DotNet.Tests;

/// <summary>Start-up, dispose, concurrency, the timer loop and WaitForCompletionAsync.</summary>
public class EngineLifecycleTests
{
    // ------------------------------------------------------------------ start-up failures

    [Fact]
    public async Task Start_WorkerNotFound()
    {
        var options = Fake.Options();
        options.WorkerPath = Path.Combine(Fake.NewTempDir(), "missing_worker");
        var ex = await Assert.ThrowsAsync<BpmEngineException>(() => BpmEngine.StartAsync(options));
        Assert.Equal(BpmEngineErrorCode.WorkerNotFound, ex.ErrorCode);
        Assert.Contains("missing_worker", ex.Message);
    }

    [Fact]
    public async Task Start_NotAnExecutable_IsWorkerStartFailed()
    {
        var dir = Fake.NewTempDir();
        try
        {
            var options = Fake.Options();
            options.WorkerPath = Path.Combine(dir, "not_a_worker");
            await File.WriteAllBytesAsync(options.WorkerPath, new byte[] { 0, 1, 2, 3, 4, 5 });
            var ex = await Assert.ThrowsAsync<BpmEngineException>(() => BpmEngine.StartAsync(options));
            Assert.Equal(BpmEngineErrorCode.WorkerStartFailed, ex.ErrorCode);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("FAKE_EXIT_AT_STARTUP", "3", "exiting at startup")]
    [InlineData("FAKE_CRASH_ON_REQUEST", "1", "crashing on request 1")]
    public async Task Start_WorkerExits_IsWorkerStartFailed_WithStderr(string variable, string value, string stderr)
    {
        var ex = await Assert.ThrowsAsync<BpmEngineException>(() => Fake.StartAsync(env: Fake.Env((variable, value))));
        Assert.Equal(BpmEngineErrorCode.WorkerStartFailed, ex.ErrorCode);
        Assert.Contains(stderr, ex.WorkerStderr);
        Assert.Equal(BpmEngineErrorCode.WorkerCrashed, Assert.IsType<BpmEngineException>(ex.InnerException).ErrorCode);
    }

    [Theory]
    [InlineData("error", null)]
    [InlineData("protocol2", null)]
    [InlineData("garbage", BpmEngineErrorCode.ProtocolError)]
    [InlineData("wrong-id", BpmEngineErrorCode.ProtocolError)]
    public async Task Start_BadHello_IsWorkerStartFailed(string mode, BpmEngineErrorCode? inner)
    {
        var ex = await Assert.ThrowsAsync<BpmEngineException>(() => Fake.StartAsync(env: Fake.Env(("FAKE_HELLO", mode))));
        Assert.Equal(BpmEngineErrorCode.WorkerStartFailed, ex.ErrorCode);
        if (inner is not null)
            Assert.Equal(inner, Assert.IsType<BpmEngineException>(ex.InnerException).ErrorCode);
    }

    [Fact]
    public async Task Start_HelloHangs_TimesOut()
    {
        var ex = await Assert.ThrowsAsync<BpmEngineException>(() =>
            Fake.StartAsync(env: Fake.Env(("FAKE_HELLO", "hang")), startupTimeout: TimeSpan.FromMilliseconds(500)));
        Assert.Equal(BpmEngineErrorCode.WorkerStartFailed, ex.ErrorCode);
        Assert.Equal(BpmEngineErrorCode.Timeout, Assert.IsType<BpmEngineException>(ex.InnerException).ErrorCode);
    }

    [Fact]
    public async Task Start_SlowWorker_WithinTimeout()
    {
        await using var engine = await Fake.StartAsync(env: Fake.Env(("FAKE_START_DELAY_MS", "300")));
        Assert.NotNull(engine.WorkerVersion);
    }

    [Fact]
    public async Task Start_Canceled()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BpmEngine.StartAsync(Fake.Options(env: Fake.Env(("FAKE_HELLO", "hang"))), cts.Token));
    }

    [Fact]
    public async Task Start_OptionsAreValidated()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => BpmEngine.StartAsync(new BpmEngineOptions { TimerInterval = TimeSpan.Zero }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => BpmEngine.StartAsync(new BpmEngineOptions { CommandTimeout = TimeSpan.Zero }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => BpmEngine.StartAsync(new BpmEngineOptions { StartupTimeout = TimeSpan.FromMilliseconds(-5) }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => BpmEngine.StartAsync(new BpmEngineOptions { ShutdownTimeout = TimeSpan.FromSeconds(-1) }));
        await Assert.ThrowsAsync<ArgumentException>(() => BpmEngine.StartAsync(new BpmEngineOptions { TimeProvider = null! }));

        // Infinite command timeout is allowed.
        var options = Fake.Options();
        options.CommandTimeout = Timeout.InfiniteTimeSpan;
        await using var engine = await BpmEngine.StartAsync(options);
        await engine.GetStatsAsync();
    }

    [Fact]
    public void Options_Defaults()
    {
        var options = new BpmEngineOptions();
        Assert.Null(options.Journal);
        Assert.Same(TimeProvider.System, options.TimeProvider);
        Assert.Equal(TimeSpan.FromSeconds(1), options.TimerInterval);
        Assert.Equal(TimeSpan.FromSeconds(30), options.CommandTimeout);
        Assert.Equal(TimeSpan.FromSeconds(10), options.StartupTimeout);
        Assert.Equal(TimeSpan.FromSeconds(5), options.ShutdownTimeout);
        Assert.Null(options.WorkerPath);
        Assert.Null(options.WorkerEnvironment);
        Assert.Null(options.Logger);
        Assert.Null(options.SerializerOptions);

        var jobs = new JobWorkerOptions();
        Assert.Equal(10, jobs.MaxJobsPerPoll);
        Assert.Equal(TimeSpan.FromMilliseconds(200), jobs.PollInterval);
        Assert.Equal(TimeSpan.FromMinutes(5), jobs.JobTimeout);
        Assert.Equal("nanobpm-dotnet", jobs.WorkerName);
        Assert.Equal(4, jobs.MaxConcurrency);
        Assert.Null(jobs.RetryBackOff);
    }

    [Fact]
    public async Task WorkerEnvironment_NullValueRemovesAVariable()
    {
        // FAKE_HELLO=hang would make the start fail: removing it lets the worker start.
        var options = Fake.Options(env: Fake.Env(("FAKE_HELLO", "hang")));
        var merged = new Dictionary<string, string?>(options.WorkerEnvironment!) { ["FAKE_HELLO"] = null };
        options.WorkerEnvironment = merged;
        await using var engine = await BpmEngine.StartAsync(options);
        await engine.GetStatsAsync();
    }

    [Fact]
    public async Task SerializerOptions_AreUsedForVariables()
    {
        var options = Fake.Options();
        options.SerializerOptions = new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase };
        await using var engine = await BpmEngine.StartAsync(options);
        await engine.DeployAsync(Bpmn.Process("p", Bpmn.Service("S", "s")));
        var instance = await engine.CreateInstanceAsync("p", new { OrderId = "x" });
        Assert.Equal("x", instance.GetVariable<string>("orderId"));
    }

    // ------------------------------------------------------------------ dispose

    [Fact]
    public async Task Dispose_IsIdempotent_AndLaterCallsFailWithDisposed()
    {
        var engine = await Fake.StartAsync();
        int pid = engine.WorkerProcessId!.Value;
        var first = engine.DisposeAsync();
        var second = engine.DisposeAsync();
        await first;
        await second;
        await engine.DisposeAsync();
        Assert.True(await Fake.EventuallyAsync(() => !Fake.IsProcessRunning(pid)));
        Assert.Null(engine.WorkerProcessId);

        var ex = await Assert.ThrowsAsync<BpmEngineException>(() => engine.GetStatsAsync());
        Assert.Equal(BpmEngineErrorCode.Disposed, ex.ErrorCode);
        ex = await Assert.ThrowsAsync<BpmEngineException>(() => engine.CreateInstanceAsync("p"));
        Assert.Equal(BpmEngineErrorCode.Disposed, ex.ErrorCode);
        ex = Assert.Throws<BpmEngineException>(() => engine.CreateJobWorker("t", (_, _) => Task.CompletedTask));
        Assert.Equal(BpmEngineErrorCode.Disposed, ex.ErrorCode);
    }

    [Fact]
    public async Task Dispose_SendsShutdown()
    {
        var dir = Fake.NewTempDir();
        try
        {
            var log = Path.Combine(dir, "requests.log");
            await using (await Fake.StartAsync(env: Fake.Env(("FAKE_LOG", log))))
            {
            }
            Assert.Equal(new[] { "hello", "shutdown" }, (await File.ReadAllLinesAsync(log)).Select(l => l.Split(' ')[0]));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Dispose_WorkerIgnoringShutdown_IsKilled()
    {
        var engine = await Fake.StartAsync(env: Fake.Env(("FAKE_IGNORE_SHUTDOWN", "1")), shutdownTimeout: TimeSpan.FromMilliseconds(300));
        int pid = engine.WorkerProcessId!.Value;
        await engine.DisposeAsync();
        Assert.True(await Fake.EventuallyAsync(() => !Fake.IsProcessRunning(pid)));
    }

    [Fact]
    public async Task Dispose_DuringAHungCall_FailsItWithDisposed()
    {
        var engine = await Fake.StartAsync(commandTimeout: Timeout.InfiniteTimeSpan, shutdownTimeout: TimeSpan.FromMilliseconds(300));
        var hung = engine.BroadcastSignalAsync("fault:hang");
        var waiting = engine.GetStatsAsync();
        await Task.Delay(100);
        await engine.DisposeAsync();
        var ex = await Assert.ThrowsAsync<BpmEngineException>(() => hung);
        Assert.Equal(BpmEngineErrorCode.Disposed, ex.ErrorCode);
        ex = await Assert.ThrowsAsync<BpmEngineException>(() => waiting);
        Assert.Equal(BpmEngineErrorCode.Disposed, ex.ErrorCode);
    }

    [Fact]
    public async Task Dispose_AfterACrash_HasNothingToShutDown()
    {
        var engine = await Fake.StartAsync();
        await Assert.ThrowsAsync<BpmEngineException>(() => engine.BroadcastSignalAsync("fault:crash"));
        await engine.DisposeAsync();
        Assert.Null(engine.WorkerProcessId);
    }

    // ------------------------------------------------------------------ concurrency

    [Fact]
    public async Task ParallelCalls_AreSerialized_AndTheJournalStaysContiguous()
    {
        var journal = new InMemoryJournal();
        await using var engine = await Fake.StartAsync(journal: journal);
        await engine.DeployAsync(Bpmn.Process("p", Bpmn.Service("S", "s")));
        var events = new ConcurrentQueue<long>();
        engine.EventsCommitted += (_, e) =>
        {
            foreach (var r in e.Records)
                events.Enqueue(r.Seq);
        };

        var tasks = Enumerable.Range(0, 60).Select(i => i % 3 == 0
            ? (Task)engine.GetSnapshotAsync()
            : engine.CreateInstanceAsync("p", new { i })).ToArray();
        await Task.WhenAll(tasks);

        var keys = tasks.OfType<Task<ProcessInstance>>().Select(t => t.Result.Key).ToList();
        Assert.Equal(40, keys.Distinct().Count());
        Assert.Equal(Enumerable.Range(1, journal.Count).Select(i => (long)i), journal.Records.Select(r => r.Seq));
        Assert.Equal(journal.Count, engine.LastSeq);
        Assert.Equal(events.OrderBy(s => s), events); // raised in commit order
        Assert.Equal(40, (await engine.GetStatsAsync()).Instances);
    }

    // ------------------------------------------------------------------ timer loop

    [Fact]
    public async Task TimerLoop_TicksOnTheTimeProvider()
    {
        var clock = Fake.NewClock();
        await using var engine = await Fake.StartAsync(time: clock, timerInterval: TimeSpan.FromSeconds(1));
        var iterations = new SemaphoreSlim(0);
        engine.TimerLoopIterated += (_, _) => iterations.Release();
        await engine.DeployAsync(Bpmn.Process("wait", Bpmn.Timer("Wait", "PT3S")));
        var instance = await engine.CreateInstanceAsync("wait");

        for (int i = 0; i < 2; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.True(await iterations.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        Assert.Equal(ProcessInstanceState.Active, (await engine.GetInstanceAsync(instance.Key))!.State);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await iterations.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(ProcessInstanceState.Completed, (await engine.GetInstanceAsync(instance.Key))!.State);
    }

    [Fact]
    public async Task TimerLoop_KeepsGoingAfterAFailedTick()
    {
        var clock = Fake.NewClock();
        var logger = new ListLogger();
        await using var engine = await Fake.StartAsync(time: clock, timerInterval: TimeSpan.FromSeconds(1), logger: logger);
        var iterations = new SemaphoreSlim(0);
        engine.TimerLoopIterated += (_, _) => iterations.Release();
        await engine.SendRawAsync("fakeArm", w => { w.WriteString("op", "tick"); w.WriteString("fault", "error=REJECTED"); });

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await iterations.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(logger.Contains(LogLevel.Warning, "background timer tick failed"));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await iterations.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(0, engine.RestartCount);
    }

    [Fact]
    public async Task TimerLoop_StopsOnDispose()
    {
        var clock = Fake.NewClock();
        var engine = await Fake.StartAsync(time: clock, timerInterval: TimeSpan.FromSeconds(1));
        await engine.DisposeAsync();
        clock.Advance(TimeSpan.FromSeconds(5)); // nothing left to fire
    }

    [Fact]
    public async Task TimerLoop_TickPendingDuringDispose_EndsTheLoop()
    {
        var clock = Fake.NewClock();
        var engine = await Fake.StartAsync(time: clock, timerInterval: TimeSpan.FromSeconds(1), commandTimeout: Timeout.InfiniteTimeSpan, shutdownTimeout: TimeSpan.FromMilliseconds(200));
        var hung = engine.BroadcastSignalAsync("fault:hang");
        clock.Advance(TimeSpan.FromSeconds(1)); // the tick waits for the hung call
        await Task.Delay(50);
        await engine.DisposeAsync();
        await Assert.ThrowsAsync<BpmEngineException>(() => hung);
    }

    // ------------------------------------------------------------------ WaitForCompletionAsync

    [Fact]
    public async Task WaitForCompletion_AlreadyCompleted()
    {
        await using var engine = await Fake.StartAsync();
        await engine.DeployAsync(Bpmn.Process("noop"));
        var instance = await engine.CreateInstanceAsync("noop");
        var done = await engine.WaitForCompletionAsync(instance.Key, TimeSpan.Zero);
        Assert.Equal(ProcessInstanceState.Completed, done.State);
    }

    [Fact]
    public async Task WaitForCompletion_Canceled_Instance()
    {
        await using var engine = await Fake.StartAsync();
        await engine.DeployAsync(Bpmn.Process("p", Bpmn.Service("S", "s")));
        var instance = await engine.CreateInstanceAsync("p");
        await engine.CancelInstanceAsync(instance.Key);
        Assert.Equal(ProcessInstanceState.Canceled, (await engine.WaitForCompletionAsync(instance.Key, Timeout.InfiniteTimeSpan)).State);
    }

    [Fact]
    public async Task WaitForCompletion_UnknownInstance_IsNotFound()
    {
        await using var engine = await Fake.StartAsync();
        var ex = await Assert.ThrowsAsync<BpmEngineException>(() => engine.WaitForCompletionAsync(42, TimeSpan.FromSeconds(1)));
        Assert.Equal(BpmEngineErrorCode.NotFound, ex.ErrorCode);
    }

    [Fact]
    public async Task WaitForCompletion_CompletesWhenTheInstanceDoes()
    {
        var clock = Fake.NewClock();
        await using var engine = await Fake.StartAsync(time: clock);
        await engine.DeployAsync(Bpmn.Process("p", Bpmn.User("Approve", "Approve")));
        var instance = await engine.CreateInstanceAsync("p");
        var wait = engine.WaitForCompletionAsync(instance.Key, TimeSpan.FromMinutes(1));
        Assert.False(wait.IsCompleted);
        var task = Assert.Single(await engine.GetUserTasksAsync());
        await engine.CompleteUserTaskAsync(task.Key);
        await Fake.AdvanceUntilAsync(clock, wait, TimeSpan.FromMilliseconds(100));
        Assert.Equal(ProcessInstanceState.Completed, (await wait).State);
    }

    [Fact]
    public async Task WaitForCompletion_TimesOutOnTheTimeProvider()
    {
        var clock = Fake.NewClock();
        await using var engine = await Fake.StartAsync(time: clock);
        await engine.DeployAsync(Bpmn.Process("p", Bpmn.User("Approve", "Approve")));
        var instance = await engine.CreateInstanceAsync("p");
        var wait = engine.WaitForCompletionAsync(instance.Key, TimeSpan.FromMilliseconds(250));
        var ex = await Assert.ThrowsAsync<TimeoutException>(() => Fake.AdvanceUntilAsync(clock, wait, TimeSpan.FromMilliseconds(50)));
        Assert.Contains("did not complete", ex.Message);
    }

    [Fact]
    public async Task WaitForCompletion_Cancellation()
    {
        await using var engine = await Fake.StartAsync();
        await engine.DeployAsync(Bpmn.Process("p", Bpmn.User("Approve", "Approve")));
        var instance = await engine.CreateInstanceAsync("p");
        using var cts = new CancellationTokenSource();
        var wait = engine.WaitForCompletionAsync(instance.Key, TimeSpan.FromMinutes(1), cts.Token);
        await Task.Delay(50);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
    }
}
