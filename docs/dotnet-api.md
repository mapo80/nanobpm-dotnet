# NanoBpm.DotNet public API (v0.1)

Namespace: `NanoBpm.DotNet`. Package: `NanoBpm.DotNet`, plus
`NanoBpm.DotNet.NativeAssets.Linux|macOS|Windows` carrying the native worker.
Targets: `netstandard2.0`, `net8.0`, `net10.0` and `net11.0` (tests run on `net10.0` and `net11.0`).

The library is a thin, typed, async facade over **one** worker process
(`docs/protocol.md`). It owns: starting/stopping the worker, framing, a single
in-flight request at a time, the journal (persistence), crash recovery, the wall
clock and the timer loop.

This document describes the implemented API. Section "Changes from the v0.1
design" at the end lists where it differs from the original design contract.

## Starting and stopping

```csharp
await using var engine = await BpmEngine.StartAsync(new BpmEngineOptions
{
    Journal = new FileJournal("data/engine.journal"),  // null (default) = new InMemoryJournal()
    TimeProvider = TimeProvider.System,                 // default; tests use FakeTimeProvider
    TimerInterval = TimeSpan.FromSeconds(1),            // background tick; null = no background loop
    CommandTimeout = TimeSpan.FromSeconds(30),          // real clock; Timeout.InfiniteTimeSpan = none
    StartupTimeout = TimeSpan.FromSeconds(10),          // real clock: process start + hello
    ShutdownTimeout = TimeSpan.FromSeconds(5),          // real clock: dispose grace periods
    WorkerPath = null,                                  // null = locate (see "Worker location")
    WorkerEnvironment = null,                           // extra env vars for the worker (null value = remove)
    Logger = null,                                      // optional Microsoft.Extensions.Logging.ILogger
    SerializerOptions = null,                           // System.Text.Json options for `object? variables`
});
```

`public static Task<BpmEngine> StartAsync(BpmEngineOptions? options = null, CancellationToken cancellationToken = default)`:
validate the options, locate the worker, start it, `hello` (protocol must be 1),
read the journal and `restore` it in chunks (≤ 4 MiB of UTF-8 record text per
request; a single larger record travels alone; an empty journal sends no
`restore`), start the timer loop. Options are read once; the properties are
settable (`{ get; set; }`) so they bind from configuration.

`DisposeAsync()`: idempotent. Stops the timer loop, aborts the job workers
(cancels their handlers' token), waits up to `ShutdownTimeout` for a running
call (then kills the worker so that call fails with `Disposed`), sends
`shutdown`, waits up to `ShutdownTimeout` for the exit, then kills. Every later
call throws `BpmEngineException(Disposed)`.

`BpmEngine` is thread-safe: calls are serialized internally (one request in
flight). Every request carries `now = TimeProvider.GetUtcNow()` in ms
(`hello`, `restore` and `shutdown` carry none).

Monitoring properties:

```csharp
string WorkerPath { get; }          // the executable in use
IJournal Journal { get; }           // the journal in use (the default InMemoryJournal included)
TimeProvider TimeProvider { get; }
string? WorkerVersion { get; }      // from hello
string? EngineRevision { get; }     // from hello
int? WorkerProcessId { get; }       // null between a crash and the restart
int RestartCount { get; }           // worker starts after the first one
long LastSeq { get; }               // seq of the last committed record
```

## Persistence: the journal

```csharp
public interface IJournal
{
    // All records in seq order (read once per worker start).
    IAsyncEnumerable<JournalRecord> ReadAllAsync(CancellationToken cancellationToken = default);
    // Append the records produced by one request, atomically and in order.
    Task AppendAsync(IReadOnlyList<JournalRecord> records, CancellationToken cancellationToken = default);
}
public sealed record JournalRecord(long Seq, string Json);
```

Built-in:

- `InMemoryJournal()` / `InMemoryJournal(IEnumerable<JournalRecord>)`, thread-safe,
  with `IReadOnlyList<JournalRecord> Records` (a copy) and `int Count`.
- `FileJournal(string path, bool flushToDisk = true)`, with `string Path`: one
  line per append holding the JSON array of that append's records (so the records
  of one command are journaled atomically), UTF-8, `\n`-terminated; a line that is
  a single JSON object is read as one record; every append is one write followed by
  `FileStream.Flush(flushToDisk)`. The file is opened per call (no handle held,
  nothing to dispose); its directory is created on the first append. A torn last
  line (no `\n`) is ignored on read and cut off before the next append; any other
  unreadable line throws `InvalidDataException`. A record without `"seq"` takes the
  previous seq + 1.

Users implement `IJournal` for a database (the package README shows a SQL table
sketch).

Records: the library reads `seq` from the record's top-level `"seq"` (a missing
`seq` is numbered `LastSeq + 1`); records of a response must continue `LastSeq`
without gaps, otherwise the call fails with `ProtocolError` and the worker is
restarted.

Commit rule: after a successful response the library appends `records` to the
journal **before** returning to the caller (the append is never cancelled), then
raises `EventsCommitted`. If the append throws, the library restarts the worker
from the journal immediately (so engine state matches the journal again) and
rethrows as `BpmEngineException` (`JournalFailure`, inner = the journal's
exception). If that restart fails too, it is logged and retried by the next call.

```csharp
event EventHandler<EventsCommittedEventArgs>? EventsCommitted;
// EventsCommittedEventArgs: string Operation (protocol op, e.g. "createInstance"),
//   IReadOnlyList<JournalRecord> Records, IReadOnlyList<EngineEvent> Events (parsed lazily, once)
```

`EventsCommitted` is raised under the engine lock, in commit order. Handlers
must not block on engine calls (awaiting is fine); their exceptions are logged
and ignored (the events are committed regardless).

## Crash recovery

If the worker dies, hangs past `CommandTimeout`, breaks the protocol or answers
`INTERNAL`, the in-flight call fails with `BpmEngineException` (`WorkerCrashed`
/ `Timeout` / `ProtocolError` / `Internal`), the worker is killed, and the
**next** call starts a new worker restored from the journal and proceeds
normally (a worker found dead while idle is replaced the same way, so that call
succeeds). Nothing committed is lost; the failed call may or may not have taken
effect in the dead worker, but since its records were never journaled it did not.

Cancellation: a token cancelled while waiting for the engine lock has no side
effect; a token cancelled after the request was sent kills the worker (the
protocol cannot cancel a request) and throws `OperationCanceledException`; the
next call restores a new worker.

## Operations

```csharp
Task<Deployment> DeployAsync(string xml, string? resourceName = null, CancellationToken cancellationToken = default);
Task<Deployment> DeployFileAsync(string path, CancellationToken cancellationToken = default);   // resource name = file name

Task<ProcessInstance> CreateInstanceAsync(string bpmnProcessId, object? variables = null,
    CreateInstanceOptions? options = null, CancellationToken cancellationToken = default);   // options: Version, BusinessId, Tags
    // Returns the instance as read back with getInstance under the same lock (it may already be
    // completed); if that read fails, the fields of the createInstance result (State = Active).
Task CancelInstanceAsync(long instanceKey, CancellationToken cancellationToken = default);

Task<IReadOnlyList<ActivatedJob>> ActivateJobsAsync(string type, string worker, int maxJobs = 10,
    TimeSpan? timeout = null, CancellationToken cancellationToken = default);             // default timeout 5 min
Task CompleteJobAsync(long jobKey, object? variables = null, CancellationToken cancellationToken = default);
Task FailJobAsync(long jobKey, int retries, string errorMessage, TimeSpan? retryBackOff = null,
    object? variables = null, CancellationToken cancellationToken = default);               // retries >= 0
Task ThrowErrorAsync(long jobKey, string errorCode, string? errorMessage = null,
    object? variables = null, CancellationToken cancellationToken = default);
Task UpdateJobRetriesAsync(long jobKey, int retries, CancellationToken cancellationToken = default);

Task<IReadOnlyList<UserTask>> GetUserTasksAsync(UserTaskQuery? query = null, CancellationToken cancellationToken = default);
    // query filters client-side on the snapshot: InstanceKey, ElementId, Assignee, CandidateGroup, CandidateUser, BpmnProcessId
Task AssignUserTaskAsync(long userTaskKey, string assignee, bool allowOverride = false, CancellationToken cancellationToken = default);
Task UnassignUserTaskAsync(long userTaskKey, CancellationToken cancellationToken = default);
Task CompleteUserTaskAsync(long userTaskKey, object? variables = null, CancellationToken cancellationToken = default);

Task PublishMessageAsync(string name, string correlationKey, object? variables = null,
    TimeSpan? timeToLive = null, string? messageId = null, CancellationToken cancellationToken = default);
Task BroadcastSignalAsync(string name, object? variables = null, CancellationToken cancellationToken = default);
Task SetVariablesAsync(long scopeKey, object variables, bool local = false, CancellationToken cancellationToken = default);
Task ResolveIncidentAsync(long incidentKey, CancellationToken cancellationToken = default);
Task<JsonElement> EvaluateDecisionAsync(string decisionId, object? variables = null, CancellationToken cancellationToken = default);
    // returns result.output; a failed evaluation (result.failure != null) is journaled, then thrown as Rejected

Task TickAsync(CancellationToken cancellationToken = default);   // fire due timers + expire job locks now; warnings are logged
Task<EngineSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default);
Task<ProcessInstance?> GetInstanceAsync(long instanceKey, CancellationToken cancellationToken = default);
Task<InstanceHistory> GetHistoryAsync(long instanceKey, CancellationToken cancellationToken = default);
Task<EngineStats> GetStatsAsync(CancellationToken cancellationToken = default);

// Polls getInstance every 100 ms of TimeProvider time until the instance is COMPLETED/CANCELED.
// TimeoutException after `timeout` (TimeProvider time; Timeout.InfiniteTimeSpan = no limit);
// BpmEngineException(NotFound) when the engine does not know the instance.
Task<ProcessInstance> WaitForCompletionAsync(long instanceKey, TimeSpan timeout, CancellationToken cancellationToken = default);
```

Argument checks happen before anything is sent: empty ids/names →
`ArgumentException`, negative retries / back-off / time-to-live, `maxJobs < 1`,
non-positive job timeout → `ArgumentOutOfRangeException`.

`object? variables`: serialized with `System.Text.Json` (`SerializerOptions`,
default: property names kept as written, no camelCase) into a JSON object.
Accepts anonymous objects, POCOs, `IDictionary<string, object?>`, `JsonObject`,
`JsonElement` and `JsonDocument` (must be an object). Anything that is not a
JSON object (including strings, arrays, numbers, or values that cannot be
serialized) → `ArgumentException`.

## Job workers

```csharp
JobWorker CreateJobWorker(string type, Func<ActivatedJob, CancellationToken, Task<object?>> handler, JobWorkerOptions? options = null);
JobWorker CreateJobWorker(string type, Func<ActivatedJob, CancellationToken, Task> handler, JobWorkerOptions? options = null);

await using JobWorker worker = engine.CreateJobWorker("send-reminder",
    async (job, ct) =>
    {
        var email = job.GetVariable<string>("signerEmail");
        await mailer.SendAsync(email, ct);
        return new { reminded = true };          // completes the job with these variables (null = none)
    },
    new JobWorkerOptions { MaxJobsPerPoll = 10, PollInterval = TimeSpan.FromMilliseconds(200),
                           JobTimeout = TimeSpan.FromMinutes(5), WorkerName = "mailer", MaxConcurrency = 4 });
```

`JobWorkerOptions` defaults: `MaxJobsPerPoll = 10`, `PollInterval = 200 ms`,
`JobTimeout = 5 min`, `WorkerName = "nanobpm-dotnet"`, `MaxConcurrency = 4`,
`RetryBackOff = null`.

Handler outcome: returns → `CompleteJobAsync`; throws `BpmnErrorException(code,
message, variables)` → `ThrowErrorAsync`; throws anything else (or returns
variables that are not a JSON object) → `FailJobAsync(max(0, retries - 1),
ex.Message, options.RetryBackOff)`. Handlers run on the thread pool, at most
`MaxConcurrency` at once; a poll asks for `min(MaxJobsPerPoll, free slots)` jobs;
after a poll that found jobs the worker polls again at once, otherwise it waits
`PollInterval` on the engine's `TimeProvider`. Polls are never cancelled
half-way (that would kill the worker).

`JobWorker` exposes `string Type`, counters `long Completed`, `long Failed`,
`long Errored` (outcomes the engine accepted), `Task StopAsync()` (idempotent:
stop polling and wait for the running handlers to report) and `DisposeAsync()`
(= `StopAsync`). Disposing the engine cancels the handlers' token: a handler
that ends with `OperationCanceledException` reports nothing (its job lock
expires and the job is retried).

`BpmnErrorException(string errorCode, string? message = null, object? variables = null)`
exposes `ErrorCode`, `ErrorMessage`, `Variables`.

## Model types

All immutable (`sealed class` with init-only properties and public parameterless
constructors, so tests can build them). Keys are `long` (parsed from the
protocol's decimal strings; JSON integers are tolerated; a malformed key is a
`ProtocolError`). Timestamps (epoch ms) are `DateTimeOffset`. Optional values are
nullable.

Variables are `IReadOnlyDictionary<string, JsonElement> Variables` on the
`VariableScope` base class (`ProcessInstance`, `ActivatedJob`, `UserTask`) with
`T? GetVariable<T>(string name, JsonSerializerOptions? options = null)` (missing
or JSON null → `default`; not convertible → `JsonException`) and
`bool TryGetVariable<T>(string name, out T value, JsonSerializerOptions? options = null)`
(false when missing or not convertible). The same two methods exist as
extensions on any `IReadOnlyDictionary<string, JsonElement>` (`VariablesExtensions`).

- `Deployment { IReadOnlyList<DeployedProcess> Processes; IReadOnlyList<DeployedDecision> Decisions; }`,
  `DeployedProcess { BpmnProcessId, Version, ProcessDefinitionKey }`,
  `DeployedDecision { DecisionId, Version, DecisionKey }`
- `ProcessInstance { Key, BpmnProcessId, Version, long? ProcessDefinitionKey, State, BusinessId, Tags, long? ParentInstanceKey, DateTimeOffset? CreatedAt, ActiveElementIds, Variables, bool IsEnded }`
  with `ProcessInstanceState { Active, Completed, Canceled, Incident, Unknown }`
- `ActivatedJob { Key, Type, InstanceKey, ElementInstanceKey, ElementId, BpmnProcessId, ProcessDefinitionKey, ProcessDefinitionVersion, Worker, Retries, Deadline, CustomHeaders, Variables, BusinessId, Tags }`
- `Job` (snapshot jobs) `{ Key, Type, InstanceKey, ElementInstanceKey, ElementId, State, Retries, Worker, DateTimeOffset? Deadline, ErrorMessage }`
- `UserTask { Key, InstanceKey, ElementInstanceKey, ElementId, BpmnProcessId, Name, State, Assignee, CandidateGroups, CandidateUsers, string? DueDate, string? FollowUpDate, int? Priority, FormKey, DateTimeOffset? CreatedAt, Variables }`
  (dates are kept as the process produced them, ISO 8601; epoch ms are converted to ISO 8601)
- `Incident { Key, InstanceKey, long? ElementInstanceKey, ElementId, long? JobKey, Type, Message, DateTimeOffset? CreatedAt }`
- `EngineTimer { Key, long? InstanceKey, long? ElementInstanceKey, ElementId, DateTimeOffset DueAt }`
- `MessageSubscription { Key, long? InstanceKey, long? ElementInstanceKey, ElementId, MessageName, CorrelationKey }`
- `SignalSubscription { Key, long? InstanceKey, long? ElementInstanceKey, ElementId, SignalName }`
- `EngineSnapshot { Clock, Seq, Instances, Jobs, UserTasks, Incidents, Timers, MessageSubscriptions, SignalSubscriptions }`
- `InstanceHistory { CompletedElementIds, ActiveElementIds, TakenSequenceFlows (TakenSequenceFlow { string? Id, From, To }), IncidentElementIds }`
- `EngineStats { Seq, Clock, Instances, ActiveInstances, Jobs, UserTasks, Timers, Incidents }`
- `EngineEvent { long Seq, DateTimeOffset Now, string Type, JsonElement Payload, string Json }`: for the
  protocol envelope `{"seq","now","event":{"Variant":{…}}}`, `Type` is `Variant` and `Payload` its
  object; `Json` is the record verbatim.

## Errors

`BpmEngineException : Exception` with `BpmEngineErrorCode ErrorCode` and
`string? WorkerStderr` (the last 64 KiB of the worker's stderr for start-up
failures, crashes, timeouts and protocol errors).

| Code | Source | Worker afterwards |
|---|---|---|
| `BadRequest`, `InvalidArgument`, `ParseError`, `NotFound`, `Rejected`, `InvalidState` | worker `error.code`, 1:1 | kept |
| `Internal` | worker `INTERNAL`, or an unknown code | restarted on the next call |
| `WorkerNotFound` | no executable (message lists every path tried) | — |
| `WorkerStartFailed` | process could not start, hello failed/timed out, wrong protocol (inner = cause) | — |
| `WorkerCrashed` | end of stream / broken pipe (message has the exit code) | restarted on the next call |
| `Timeout` | no answer within `CommandTimeout` | killed, restarted on the next call |
| `ProtocolError` | malformed/oversized frame, wrong id, malformed result, bad records | killed, restarted on the next call |
| `JournalFailure` | journal read or append failed, or the worker rejected the journal on `restore` | restarted from the journal |
| `Disposed` | the engine was disposed (also for a call killed by dispose) | — |

## Worker location (`WorkerLocator`)

Order: `BpmEngineOptions.WorkerPath`; env `NANOBPM_WORKER_PATH`;
`<AppContext.BaseDirectory>/nanobpm_worker[.exe]`;
`<AppContext.BaseDirectory>/runtimes/<rid>/native/nanobpm_worker[.exe]` for the
current RID (`linux-x64`, `linux-arm64`, `linux-musl-x64`, `osx-arm64`, `osx-x64`,
`win-x64`, `win-arm64`); then, for development checkouts,
`output/<rid>/bin/nanobpm_worker[.exe]` in `AppContext.BaseDirectory` or any of
its 10 nearest parents (the layout `scripts/build-native.sh` writes). An explicit
path (option or environment variable) that does not exist is `WorkerNotFound`
rather than a reason to keep searching. Not found → `WorkerNotFound` with every
path tried. On Unix the NativeAssets `.targets` restore the execute bit after
copy, and the library also restores it at start when it can.

## Changes from the v0.1 design

- `BpmEngineOptions`: properties are settable (configuration binding); added
  `ShutdownTimeout`, `WorkerEnvironment`, `SerializerOptions`. `Journal` is
  nullable (null = a new `InMemoryJournal` per engine). Command/startup/shutdown
  timeouts use the real clock, never `TimeProvider`, so a frozen fake clock
  cannot disable hang detection.
- `BpmEngine`: added `WorkerPath`, `Journal`, `TimeProvider`, `WorkerVersion`,
  `EngineRevision`, `WorkerProcessId`, `RestartCount`, `LastSeq`; a second
  `CreateJobWorker` overload for handlers without a result.
- `Timer` is named `EngineTimer` (avoids a clash with `System.Threading.Timer`);
  `Job` added for snapshot jobs; `ProcessInstanceState.Unknown` added;
  `ProcessInstance.IsEnded` added.
- Fields added to follow the updated protocol: `ProcessInstance.ProcessDefinitionKey`,
  `Tags`, `ParentInstanceKey`, `CreatedAt`; `Job.ErrorMessage`; `UserTask.FormKey`,
  `CreatedAt`; `Incident.ElementInstanceKey`, `CreatedAt`; subscriptions'
  `ElementInstanceKey`. `EvaluateDecisionAsync` throws `Rejected` on a failed
  (but journaled) evaluation.
- Variables helpers live on a `VariableScope` base class and as
  `VariablesExtensions`; both accept optional `JsonSerializerOptions`;
  `TryGetVariable` also returns false when the value is not convertible.
- `EventsCommittedEventArgs.Operation` and `EngineEvent.Json` added; events are
  parsed lazily; handler exceptions are logged and swallowed.
- `CreateInstanceAsync` reads the instance back (same lock) so the returned state
  is real.
- `FileJournal` gained `flushToDisk` and `Path`; `InMemoryJournal` gained `Count`
  and a copy constructor; `BpmnErrorException` exposes `ErrorMessage`.
- Worker location: added the development fallback `output/<rid>/bin/`.
- Restart policy: lazy (next call) after crash / timeout / cancellation /
  protocol error / `INTERNAL`; eager after a journal append failure, as designed.
