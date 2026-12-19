using Microsoft.Extensions.Time.Testing;

namespace NanoBpm.DotNet.IntegrationTests.Support;

/// <summary>The small verbs the scenarios are written with.</summary>
public static class EngineTestExtensions
{
    /// <summary>How long (real time) a test waits for job workers to move an instance along.</summary>
    public static readonly TimeSpan PatienceLimit = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Waits (polling the engine) until exactly one open user task matches the query, and returns it.
    /// Used where job workers run in the background and the task appears asynchronously.
    /// </summary>
    public static async Task<UserTask> WaitForUserTaskAsync(this BpmEngine engine, UserTaskQuery query)
    {
        var tasks = await engine.WaitForUserTasksAsync(query, 1);
        return Assert.Single(tasks);
    }

    /// <summary>Waits until <paramref name="count"/> open user tasks match the query.</summary>
    public static async Task<IReadOnlyList<UserTask>> WaitForUserTasksAsync(this BpmEngine engine, UserTaskQuery query, int count)
    {
        IReadOnlyList<UserTask> tasks = Array.Empty<UserTask>();
        await Eventually(async () =>
        {
            tasks = await engine.GetUserTasksAsync(query);
            return tasks.Count >= count;
        }, $"{count} user task(s) on {query.ElementId ?? "any element"}");
        return tasks;
    }

    /// <summary>Waits until the instance has an open incident and returns it.</summary>
    public static async Task<Incident> WaitForIncidentAsync(this BpmEngine engine, long instanceKey)
    {
        Incident? incident = null;
        await Eventually(async () =>
        {
            incident = (await engine.GetSnapshotAsync()).Incidents.FirstOrDefault(i => i.InstanceKey == instanceKey);
            return incident is not null;
        }, $"an incident on instance {instanceKey}");
        return incident!;
    }

    /// <summary>Waits (real time) for job workers to bring the instance to its end.</summary>
    public static async Task<ProcessInstance> WaitUntilEndedAsync(this BpmEngine engine, long instanceKey)
    {
        ProcessInstance? instance = null;
        await Eventually(async () =>
        {
            instance = await engine.GetInstanceAsync(instanceKey);
            return instance is { IsEnded: true };
        }, $"instance {instanceKey} to end");
        return instance!;
    }

    /// <summary>Polls a condition every 10 ms of real time until it holds or the patience runs out.</summary>
    public static async Task Eventually(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTime.UtcNow + PatienceLimit;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Timed out after {PatienceLimit.TotalSeconds:0} s waiting for {what}.");
            await Task.Delay(10);
        }
    }

    /// <summary>The open user task of an instance on one element (exactly one must exist).</summary>
    public static async Task<UserTask> SingleUserTaskAsync(this BpmEngine engine, long instanceKey, string elementId) =>
        Assert.Single(await engine.GetUserTasksAsync(new UserTaskQuery { InstanceKey = instanceKey, ElementId = elementId }));

    /// <summary>Activates the jobs of a type (as worker "signature-room") and returns those of one instance.</summary>
    public static async Task<IReadOnlyList<ActivatedJob>> ActivateJobsOfAsync(this BpmEngine engine, string type, long instanceKey) =>
        (await engine.ActivateJobsAsync(type, "signature-room", maxJobs: 50)).Where(j => j.InstanceKey == instanceKey).ToList();

    /// <summary>Activates exactly one job of a type for the instance.</summary>
    public static async Task<ActivatedJob> ActivateSingleJobAsync(this BpmEngine engine, string type, long instanceKey) =>
        Assert.Single(await engine.ActivateJobsOfAsync(type, instanceKey));

    /// <summary>
    /// What a hand-rolled worker does: activate the single job of a type for the instance and
    /// complete it with <paramref name="variables"/>. Returns the job as the worker saw it.
    /// </summary>
    public static async Task<ActivatedJob> CompleteJobOfAsync(this BpmEngine engine, string type, long instanceKey, object? variables = null)
    {
        var job = await engine.ActivateSingleJobAsync(type, instanceKey);
        await engine.CompleteJobAsync(job.Key, variables);
        return job;
    }

    /// <summary>Moves the fake clock forward and lets the engine fire the timers that became due.</summary>
    public static async Task AdvanceAsync(this BpmEngine engine, FakeTimeProvider clock, TimeSpan by)
    {
        clock.Advance(by);
        await engine.TickAsync();
    }

    /// <summary>The timers armed for an instance.</summary>
    public static async Task<IReadOnlyList<EngineTimer>> TimersOfAsync(this BpmEngine engine, long instanceKey) =>
        (await engine.GetSnapshotAsync()).Timers.Where(t => t.InstanceKey == instanceKey).ToList();

    /// <summary>The message subscriptions open for an instance.</summary>
    public static async Task<IReadOnlyList<MessageSubscription>> SubscriptionsOfAsync(this BpmEngine engine, long instanceKey) =>
        (await engine.GetSnapshotAsync()).MessageSubscriptions.Where(s => s.InstanceKey == instanceKey).ToList();

    /// <summary>The open incidents of an instance.</summary>
    public static async Task<IReadOnlyList<Incident>> IncidentsOfAsync(this BpmEngine engine, long instanceKey) =>
        (await engine.GetSnapshotAsync()).Incidents.Where(i => i.InstanceKey == instanceKey).ToList();

    /// <summary>Starts a job worker that polls often (the tests use the system clock with job workers).</summary>
    public static JobWorker Serve(this BpmEngine engine, string type, Func<ActivatedJob, CancellationToken, Task<object?>> handler, int maxConcurrency = 4) =>
        engine.CreateJobWorker(type, handler, new JobWorkerOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
            MaxConcurrency = maxConcurrency,
            WorkerName = type + "-service",
        });

    /// <summary>A job worker whose handler returns its variables synchronously.</summary>
    public static JobWorker Serve(this BpmEngine engine, string type, Func<ActivatedJob, object?> handler, int maxConcurrency = 4) =>
        engine.Serve(type, (job, _) => Task.FromResult(handler(job)), maxConcurrency);
}
