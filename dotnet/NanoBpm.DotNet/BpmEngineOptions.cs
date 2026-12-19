using System;
using System.Collections.Generic;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace NanoBpm.DotNet;

/// <summary>Configuration of a <see cref="BpmEngine"/>. Values are read once by <see cref="BpmEngine.StartAsync"/>.</summary>
public sealed class BpmEngineOptions
{
    /// <summary>Where committed engine events are persisted. Null (default) = a new <see cref="InMemoryJournal"/>.</summary>
    public IJournal? Journal { get; set; }

    /// <summary>
    /// The wall clock: every request carries <c>TimeProvider.GetUtcNow()</c>, and the timer loop,
    /// job worker polling and <see cref="BpmEngine.WaitForCompletionAsync"/> delays use it.
    /// Tests can pass a <c>FakeTimeProvider</c>. Default: <see cref="System.TimeProvider.System"/>.
    /// </summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    /// <summary>
    /// Interval of the background loop that calls <see cref="BpmEngine.TickAsync"/> (fires due
    /// timers, expires job locks). Null = no background loop (call TickAsync yourself). Default 1 s.
    /// </summary>
    public TimeSpan? TimerInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long one request may take before the worker is considered hung, killed and restarted
    /// (<see cref="BpmEngineErrorCode.Timeout"/>). Measured on the real clock, not on
    /// <see cref="TimeProvider"/>. <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> disables it. Default 30 s.
    /// </summary>
    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long the worker may take to start and answer <c>hello</c> (real clock). Default 10 s.</summary>
    public TimeSpan StartupTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// On dispose: how long to wait for a running call, and then for the worker to exit after
    /// <c>shutdown</c>, before killing it (real clock). Default 5 s.
    /// </summary>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Full path of <c>nanobpm_worker[.exe]</c>. Null (default) = locate it: the
    /// <c>NANOBPM_WORKER_PATH</c> environment variable, then the application directory and
    /// <c>runtimes/&lt;rid&gt;/native/</c> (NativeAssets packages).
    /// </summary>
    public string? WorkerPath { get; set; }

    /// <summary>
    /// Extra environment variables for the worker process (e.g. <c>RUST_LOG</c>,
    /// <c>RUST_BACKTRACE</c>). A null value removes an inherited variable.
    /// </summary>
    public IReadOnlyDictionary<string, string?>? WorkerEnvironment { get; set; }

    /// <summary>Optional logger for worker restarts, crashes, journal failures and handler errors.</summary>
    public ILogger? Logger { get; set; }

    /// <summary>
    /// Serializer options used to turn <c>object? variables</c> arguments into JSON objects.
    /// Null (default) = <see cref="System.Text.Json"/> defaults: property names are kept as written.
    /// </summary>
    public JsonSerializerOptions? SerializerOptions { get; set; }
}

/// <summary>Optional settings of <see cref="BpmEngine.CreateInstanceAsync"/>.</summary>
public sealed class CreateInstanceOptions
{
    /// <summary>Process definition version to start. Null (default) = the latest.</summary>
    public int? Version { get; set; }

    /// <summary>Business identifier stored with the instance (e.g. an order or request id).</summary>
    public string? BusinessId { get; set; }

    /// <summary>Tags stored with the instance.</summary>
    public IReadOnlyList<string>? Tags { get; set; }
}

/// <summary>Client-side filter of <see cref="BpmEngine.GetUserTasksAsync"/>. Null properties match everything.</summary>
public sealed class UserTaskQuery
{
    /// <summary>Only tasks of this process instance.</summary>
    public long? InstanceKey { get; set; }

    /// <summary>Only tasks of this BPMN element id.</summary>
    public string? ElementId { get; set; }

    /// <summary>Only tasks assigned to this user.</summary>
    public string? Assignee { get; set; }

    /// <summary>Only tasks offered to this candidate group.</summary>
    public string? CandidateGroup { get; set; }

    /// <summary>Only tasks offered to this candidate user.</summary>
    public string? CandidateUser { get; set; }

    /// <summary>Only tasks of this process id.</summary>
    public string? BpmnProcessId { get; set; }
}

/// <summary>Settings of a <see cref="JobWorker"/>.</summary>
public sealed class JobWorkerOptions
{
    /// <summary>Most jobs activated by one poll (also bounded by free <see cref="MaxConcurrency"/> slots). Default 10.</summary>
    public int MaxJobsPerPoll { get; set; } = 10;

    /// <summary>Delay before polling again when no job was available (on the engine's TimeProvider). Default 200 ms.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(200);

    /// <summary>Lock duration of an activated job: if not completed in time, the engine makes it available again. Default 5 min.</summary>
    public TimeSpan JobTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Worker name recorded on activated jobs. Default <c>nanobpm-dotnet</c>.</summary>
    public string WorkerName { get; set; } = "nanobpm-dotnet";

    /// <summary>Most handlers running at the same time. Default 4.</summary>
    public int MaxConcurrency { get; set; } = 4;

    /// <summary>Back-off passed to <see cref="BpmEngine.FailJobAsync"/> when a handler throws. Null (default) = none.</summary>
    public TimeSpan? RetryBackOff { get; set; }
}
