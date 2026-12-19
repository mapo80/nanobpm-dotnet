using Microsoft.Extensions.Logging;

namespace NanoBpm.DotNet.Tests;

/// <summary><see cref="JobWorker"/>: outcomes, concurrency, polling and stopping.</summary>
public class JobWorkerTests
{
    private static readonly string WorkProcess = Bpmn.Process("work", Bpmn.Service("Work", "work", retries: 3));

    private static async Task<BpmEngine> StartAsync(int instances, Microsoft.Extensions.Time.Testing.FakeTimeProvider? clock = null, ILogger? logger = null)
    {
        var engine = await Fake.StartAsync(time: clock, logger: logger);
        await engine.DeployAsync(WorkProcess);
        for (int i = 0; i < instances; i++)
            await engine.CreateInstanceAsync("work", new { i });
        return engine;
    }

    [Fact]
    public async Task Handler_Result_CompletesTheJob()
    {
        await using var engine = await StartAsync(3);
        int handled = 0;
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = engine.CreateJobWorker("work", async (job, ct) =>
        {
            await Task.Yield();
            if (Interlocked.Increment(ref handled) == 3)
                all.SetResult();
            return new { doubled = job.GetVariable<int>("i") * 2 };
        });
        Assert.Equal("work", worker.Type);
        await all.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await worker.StopAsync();

        Assert.Equal(3, worker.Completed);
        Assert.Equal(0, worker.Failed);
        Assert.Equal(0, worker.Errored);
        var instances = (await engine.GetSnapshotAsync()).Instances;
        Assert.All(instances, i => Assert.Equal(ProcessInstanceState.Completed, i.State));
        Assert.All(instances, i => Assert.Equal(i.GetVariable<int>("i") * 2, i.GetVariable<int>("doubled")));
    }

    [Fact]
    public async Task Handler_WithoutResult_CompletesTheJob()
    {
        await using var engine = await StartAsync(1);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var worker = engine.CreateJobWorker("work", (job, ct) =>
        {
            done.SetResult();
            return Task.CompletedTask;
        }, new JobWorkerOptions { WorkerName = "custom", MaxConcurrency = 1, MaxJobsPerPoll = 1 });
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await worker.StopAsync();
        Assert.Equal(1, worker.Completed);
    }

    [Fact]
    public async Task BpmnError_ThrowsTheError()
    {
        await using var engine = await StartAsync(1);
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = engine.CreateJobWorker("work", (job, ct) =>
        {
            called.TrySetResult();
            throw new BpmnErrorException("NOT_ELIGIBLE", "customer not eligible", new { reason = "age" });
        });
        await called.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await worker.StopAsync();

        Assert.Equal(1, worker.Errored);
        Assert.Equal(0, worker.Completed);
        var snapshot = await engine.GetSnapshotAsync();
        Assert.Equal("NOT_ELIGIBLE: customer not eligible", Assert.Single(snapshot.Incidents).Message);
        Assert.Equal("age", Assert.Single(snapshot.Instances).GetVariable<string>("reason"));
    }

    [Fact]
    public async Task Exception_FailsTheJob_UntilRetriesRunOut()
    {
        var logger = new ListLogger();
        var clock = Fake.NewClock();
        await using var engine = await StartAsync(1, clock, logger);
        int calls = 0;
        var thirdCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = engine.CreateJobWorker("work", (job, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 3)
                thirdCall.SetResult();
            throw new InvalidOperationException($"attempt with {job.Retries} retries");
        });
        // A poll may run before the failure is reported: advance the clock to the next polls.
        await Fake.AdvanceUntilAsync(clock, thirdCall.Task, TimeSpan.FromMilliseconds(200));
        await worker.StopAsync();

        Assert.Equal(3, worker.Failed);
        var snapshot = await engine.GetSnapshotAsync();
        var job = Assert.Single(snapshot.Jobs);
        Assert.Equal(0, job.Retries);
        Assert.Equal("FAILED", job.State);
        Assert.Equal("attempt with 1 retries", job.ErrorMessage);
        Assert.Equal("JOB_NO_RETRIES", Assert.Single(snapshot.Incidents).Type);
        Assert.True(logger.Contains(LogLevel.Warning, "the handler failed for job"));
    }

    [Fact]
    public async Task Exception_WithRetryBackOff_WaitsBeforeTheNextAttempt()
    {
        var clock = Fake.NewClock();
        await using var engine = await StartAsync(1, clock);
        int calls = 0;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = engine.CreateJobWorker("work", (job, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                first.SetResult();
                throw new TimeoutException("remote service down");
            }
            second.TrySetResult();
            return Task.FromResult<object?>(null);
        }, new JobWorkerOptions { RetryBackOff = TimeSpan.FromMinutes(1), PollInterval = TimeSpan.FromSeconds(10) });

        await first.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(await Fake.EventuallyAsync(() => worker.Failed == 1));
        var job = Assert.Single((await engine.GetSnapshotAsync()).Jobs);
        Assert.Equal(2, job.Retries);
        Assert.Equal("remote service down", job.ErrorMessage);

        // Not retried before the back-off: polls at +10 s … +50 s find nothing; +60 s finds it.
        await Fake.AdvanceUntilAsync(clock, second.Task, TimeSpan.FromSeconds(10));
        Assert.True(clock.GetUtcNow() >= Fake.Epoch.AddMinutes(1));
        await worker.StopAsync();
        Assert.Equal(1, worker.Completed);
    }

    [Fact]
    public async Task InvalidResult_FailsTheJob()
    {
        await using var engine = await StartAsync(1);
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = engine.CreateJobWorker("work", (job, ct) =>
        {
            called.TrySetResult();
            return Task.FromResult<object?>(42);
        }, new JobWorkerOptions { RetryBackOff = TimeSpan.FromHours(1) });
        await called.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(await Fake.EventuallyAsync(() => worker.Failed == 1));
        await worker.StopAsync();
        Assert.Equal(0, worker.Completed);
        Assert.Contains("JSON object", Assert.Single((await engine.GetSnapshotAsync()).Jobs).ErrorMessage);
    }

    [Fact]
    public async Task RejectedOutcome_IsLoggedAndNotCounted()
    {
        var logger = new ListLogger();
        await using var engine = await StartAsync(1, logger: logger);
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = engine.CreateJobWorker("work", async (job, ct) =>
        {
            await engine.CancelInstanceAsync(job.InstanceKey, ct); // the job disappears
            called.TrySetResult();
            return null;
        });
        await called.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await worker.StopAsync();
        Assert.Equal(0, worker.Completed);
        Assert.True(logger.Contains(LogLevel.Warning, "could not complete job"));
    }

    [Fact]
    public async Task MaxConcurrency_LimitsRunningHandlers()
    {
        await using var engine = await StartAsync(5);
        int running = 0;
        int maxRunning = 0;
        int started = 0;
        var gates = Enumerable.Range(0, 5).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var startedSignal = new SemaphoreSlim(0);
        var worker = engine.CreateJobWorker("work", async (job, ct) =>
        {
            int now = Interlocked.Increment(ref running);
            InterlockedMax(ref maxRunning, now);
            int index = Interlocked.Increment(ref started) - 1;
            startedSignal.Release();
            await gates[index].Task;
            Interlocked.Decrement(ref running);
            return null;
        }, new JobWorkerOptions { MaxConcurrency = 2, MaxJobsPerPoll = 10 });

        for (int i = 0; i < 5; i++)
        {
            Assert.True(await startedSignal.WaitAsync(TimeSpan.FromSeconds(10)));
            if (i >= 1)
                gates[i - 1].SetResult(); // free one slot: exactly one more handler may start
        }
        gates[4].SetResult();
        await worker.StopAsync();

        Assert.Equal(5, worker.Completed);
        Assert.Equal(2, maxRunning);
    }

    [Fact]
    public async Task Polling_UsesTheTimeProvider()
    {
        var clock = Fake.NewClock();
        await using var engine = await StartAsync(0, clock);
        var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = engine.CreateJobWorker("work", (job, ct) =>
        {
            handled.TrySetResult();
            return Task.CompletedTask;
        }, new JobWorkerOptions { PollInterval = TimeSpan.FromSeconds(30) });

        await engine.CreateInstanceAsync("work");
        Assert.False(handled.Task.IsCompleted);
        await Fake.AdvanceUntilAsync(clock, handled.Task, TimeSpan.FromSeconds(30));
        await worker.StopAsync();
        Assert.Equal(1, worker.Completed);
    }

    [Fact]
    public async Task ActivationErrors_AreLoggedAndRetried()
    {
        var clock = Fake.NewClock();
        var logger = new ListLogger();
        await using var engine = await StartAsync(0, clock, logger);
        var worker = engine.CreateJobWorker("fault:error=REJECTED", (job, ct) => Task.CompletedTask);
        Assert.True(await Fake.EventuallyAsync(() => logger.Contains(LogLevel.Warning, "could not activate jobs")));
        int before = logger.Entries.Count(e => e.Message.Contains("could not activate jobs", StringComparison.Ordinal));
        var retried = Fake.EventuallyAsync(() =>
            logger.Entries.Count(e => e.Message.Contains("could not activate jobs", StringComparison.Ordinal)) > before);
        await Fake.AdvanceUntilAsync(clock, retried, TimeSpan.FromMilliseconds(200));
        Assert.True(await retried);
        await worker.StopAsync();
    }

    [Fact]
    public async Task StopAsync_WaitsForRunningHandlers()
    {
        await using var engine = await StartAsync(1);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = engine.CreateJobWorker("work", async (job, ct) =>
        {
            started.SetResult();
            await release.Task;
            return new { ok = true };
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var stop = worker.StopAsync();
        Assert.Same(stop, worker.StopAsync()); // idempotent
        Assert.False(stop.IsCompleted);
        release.SetResult();
        await stop;
        Assert.Equal(1, worker.Completed);
        Assert.Equal(ProcessInstanceState.Completed, Assert.Single((await engine.GetSnapshotAsync()).Instances).State);
    }

    [Fact]
    public async Task EngineDispose_AbortsHandlers()
    {
        var engine = await StartAsync(1);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = engine.CreateJobWorker("work", async (job, ct) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await engine.DisposeAsync();
        await worker.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, worker.Completed);
        Assert.Equal(0, worker.Failed);
    }

    [Fact]
    public async Task EngineDispose_HandlerFinishingLate_CannotReport()
    {
        var engine = await StartAsync(1);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = engine.CreateJobWorker("work", async (job, ct) =>
        {
            started.SetResult();
            await release.Task; // ignores the token
            return null;
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var dispose = engine.DisposeAsync().AsTask();
        release.SetResult();
        await dispose;
        await worker.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, worker.Completed);
    }

    [Fact]
    public async Task Options_AreValidated()
    {
        await using var engine = await Fake.StartAsync();
        Func<ActivatedJob, CancellationToken, Task> handler = (_, _) => Task.CompletedTask;
        Assert.Throws<ArgumentOutOfRangeException>(() => engine.CreateJobWorker("t", handler, new JobWorkerOptions { MaxJobsPerPoll = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => engine.CreateJobWorker("t", handler, new JobWorkerOptions { MaxConcurrency = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => engine.CreateJobWorker("t", handler, new JobWorkerOptions { PollInterval = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => engine.CreateJobWorker("t", handler, new JobWorkerOptions { JobTimeout = TimeSpan.Zero }));
        Assert.Throws<ArgumentException>(() => engine.CreateJobWorker("t", handler, new JobWorkerOptions { WorkerName = "" }));
        Assert.Throws<ArgumentOutOfRangeException>(() => engine.CreateJobWorker("t", handler, new JobWorkerOptions { RetryBackOff = TimeSpan.FromSeconds(-1) }));
        Assert.Throws<ArgumentNullException>(() => engine.CreateJobWorker("t", (Func<ActivatedJob, CancellationToken, Task<object?>>)null!));
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target)))
        {
            if (Interlocked.CompareExchange(ref target, value, current) == current)
                return;
        }
    }
}
