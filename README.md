# NanoBpm.DotNet

**Run Camunda 8 / Zeebe BPMN processes inside your .NET application. No server, no REST API, no ports: the [nano-bpm](https://github.com/nanobpm/nano-bpm) engine, embedded as a library.**

[![Build](https://github.com/mapo80/nanobpm-dotnet/actions/workflows/build.yml/badge.svg)](https://github.com/mapo80/nanobpm-dotnet/actions/workflows/build.yml)
[![Release](https://github.com/mapo80/nanobpm-dotnet/actions/workflows/release.yml/badge.svg)](https://github.com/mapo80/nanobpm-dotnet/actions/workflows/release.yml)
[![NuGet](https://img.shields.io/nuget/v/NanoBpm.DotNet.svg?label=NuGet)](https://www.nuget.org/packages/NanoBpm.DotNet)
[![License: Apache-2.0](https://img.shields.io/badge/license-Apache--2.0-blue.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-netstandard2.0%20%7C%20net8.0%20%7C%20net10.0%20%7C%20net11.0-512BD4.svg)](#install)

NanoBpm.DotNet gives your application a BPMN 2.0 / DMN engine with a typed async API in the
style of Camunda 8: deploy models, start instances, serve service tasks with job workers, drive
user tasks, correlate messages, fire timers, resolve incidents, evaluate decisions. The engine is
nano-bpm's Rust `engine-core`, running in a small native **worker process** that the library
starts and talks to over **stdin/stdout pipes**. Your application owns the state: an **event
journal** (in memory, a file, or your own database table) that is replayed on start.

<p align="center">
  <img src="docs/images/document-signing-approved.png" alt="A document-signing instance driven by NanoBpm.DotNet: every element completed" width="88%">
</p>

| | |
|---|---|
| **What you add** | two NuGet packages: `NanoBpm.DotNet` + `NanoBpm.DotNet.NativeAssets.<OS>` |
| **What runs** | your process + one child process (`nanobpm_worker`, about 6 MB) per engine |
| **Models** | BPMN 2.0 with Zeebe extensions (open them in Camunda Modeler), DMN decision tables |
| **State** | an append-only journal you own: `InMemoryJournal`, `FileJournal` or your `IJournal` |
| **Failure model** | engine crash, hang or panic = a failed call; the next call runs on a fresh worker restored from the journal |
| **Time** | driven by your `TimeProvider`: timers are testable with `FakeTimeProvider` |
| **Platforms** | Linux x64/arm64 · macOS arm64/x64 · Windows x64/arm64 |
| **Engine** | nano-bpm `engine-core` at [`NANOBPM_VERSION`](NANOBPM_VERSION) (`e757be72`) |

---

## Contents

- [Why a library?](#why-a-library) · [Architecture](#architecture) · [Install](#install) · [Quick start](#quick-start)
- [Job workers](#job-workers) · [User tasks](#user-tasks) · [Messages and signals](#messages-and-signals) · [Timers](#timers) · [Hosting in ASP.NET Core](#hosting-in-aspnet-core)
- [Persistence](#persistence-the-journal) · [Projections](#projections-eventscommitted) · [Errors and incidents](#errors-and-incidents) · [Configuration](#configuration)
- [**Use cases gallery**](#use-cases-gallery) (7 real BPMN models, 24 scenarios)
- [Supported BPMN](#supported-bpmn) · [Performance](#performance) · [Testing and quality](#testing-and-quality)
- [Building from source](#building-from-source) · [Repository layout](#repository-layout) · [Engine version](#engine-version) · [Limitations and roadmap](#limitations-and-roadmap) · [License](#license-and-attribution)

---

## Why a library?

Most workflow engines are servers: you deploy them, secure them, monitor them and call them over
the network. For many applications (one service that needs approvals, deadlines, retries and a
few human steps) that is more infrastructure than the problem deserves. NanoBpm.DotNet puts the
engine **next to your code**, with the same model files and the same concepts as Camunda 8.

|  | **NanoBpm.DotNet** | **nano-bpm server** | **Camunda 8** | **In-process native library (P/Invoke)** |
|---|---|---|---|---|
| What you deploy | your app (+ a child process it starts) | a separate service | a cluster (brokers, gateway, secondary storage, web apps) | your app |
| Network / ports | none | REST over HTTP | gRPC / REST | none |
| Call cost | a pipe round trip (well under 1 ms of engine time) | an HTTP request | a network request to the gateway | a function call |
| State | journal you own (memory, file, your DB) | owned by the server | owned by the cluster | whatever the library keeps |
| Engine crash | one failed call; worker restarted and restored | service restart | handled by the cluster (replication) | **your process dies** |
| Scale-out / HA | no: one engine per journal | per the server | yes, horizontal, replicated | no |
| Operations UI (Operate / Tasklist) | no (build views from the [event stream](#projections-eventscommitted)) | per the server | yes | no |
| Best for | one application that needs a process engine | several apps sharing one engine | large, multi-team, high-volume orchestration | lowest latency, if you trust the native code |

The honest trade-off: you give up clustering, high availability and ready-made UIs, and you get a
dependency that is just a NuGet package, an engine you can unit test with a fake clock, and
state that lives wherever your application already keeps its data.

---

## Architecture

```mermaid
flowchart LR
    subgraph host["Your .NET process"]
        app["Your application<br/>ASP.NET Core, worker service, console"]
        lib["NanoBpm.DotNet<br/>BpmEngine, JobWorker, timer loop"]
        journal[("IJournal<br/>memory, file or your DB")]
        app -->|"typed async API"| lib
        lib -->|"append records<br/>before returning"| journal
        journal -.->|"replayed on start<br/>and after a crash"| lib
    end
    subgraph child["nanobpm_worker (child process)"]
        proto["protocol v1<br/>length-prefixed JSON frames"]
        core["nano-bpm engine-core<br/>Rust, Apache-2.0"]
        proto --> core
    end
    lib <-->|"stdin / stdout pipes<br/>one request in flight"| proto
```

- **No native code in your process.** The library uses no P/Invoke: it starts `nanobpm_worker`
  and exchanges [framed JSON](docs/protocol.md) with it. A panic, abort or hang in the engine
  fails one call; it can never take your process down.
- **One engine, one writer.** The worker applies requests strictly in order; `BpmEngine` is
  thread-safe and serializes calls (one request in flight).
- **The host owns time.** Every request carries your `TimeProvider`'s "now"; the worker clock
  only moves forward. A background loop calls `TickAsync()` to fire due timers.
- **The journal is the source of truth.** Every engine event comes back as a journal record. The
  library appends it to your `IJournal` **before** the call returns. A new worker is rebuilt from
  the journal with engine-core's own replay, so nothing committed is ever lost.

### One command, end to end

```mermaid
sequenceDiagram
    autonumber
    participant App as Your code
    participant Lib as BpmEngine
    participant W as nanobpm_worker
    participant J as IJournal
    App->>Lib: CompleteUserTaskAsync(taskKey, variables)
    Lib->>W: request completeUserTask (id 42, now = TimeProvider clock)
    W->>W: clock = max(clock, now), apply the command to engine-core
    W-->>Lib: ok, records seq 120 to 127
    Lib->>J: AppendAsync(records 120 to 127)
    J-->>Lib: durable
    Lib-)App: EventsCommitted(operation, records, events)
    Lib-->>App: the Task completes
```

A rejected command (wrong state, unknown key) produces no records and throws
`BpmEngineException`; the engine state is unchanged.

### Start-up and crash recovery

```mermaid
sequenceDiagram
    participant App as Your code
    participant Lib as BpmEngine
    participant J as IJournal
    participant W1 as worker (first)
    participant W2 as worker (restarted)
    App->>Lib: BpmEngine.StartAsync(options)
    Lib->>W1: start process, hello
    W1-->>Lib: protocol 1, workerVersion, engineRevision
    Lib->>J: ReadAllAsync()
    J-->>Lib: records 1 to n
    loop chunks of up to 4 MiB
        Lib->>W1: restore(records)
    end
    W1-->>Lib: restored: seq n, clock
    Note over Lib,W1: ready, timer loop started
    App->>Lib: CompleteJobAsync(...)
    Lib->>W1: completeJob
    W1--xLib: the process dies (crash, panic, kill, hang past CommandTimeout)
    Lib-->>App: BpmEngineException (WorkerCrashed or Timeout)
    App->>Lib: the next call
    Lib->>W2: start process, hello
    Lib->>J: ReadAllAsync()
    Lib->>W2: restore(records 1 to n)
    Lib->>W2: the request
    W2-->>Lib: ok
    Lib-->>App: result (RestartCount is now 1)
```

The failed call's records were never journaled, so it did not happen; retry it if it still makes
sense. The [sample](#quick-start) kills the worker on purpose to show this.

### The life of a job

Service tasks become **jobs**. A job worker (or your own code) activates them, does the work and
reports the outcome:

```mermaid
stateDiagram-v2
    direction LR
    [*] --> CREATED: a token reaches the service task
    CREATED --> ACTIVATED: ActivateJobsAsync or a JobWorker poll
    ACTIVATED --> Completed: CompleteJobAsync
    ACTIVATED --> CREATED: FailJobAsync with retries left, after the back-off
    ACTIVATED --> CREATED: the lock expires (JobTimeout)
    ACTIVATED --> Caught: ThrowErrorAsync, an error boundary event matches
    ACTIVATED --> FAILED: FailJobAsync with retries = 0
    ACTIVATED --> ERROR_THROWN: ThrowErrorAsync, nothing catches it
    FAILED --> CREATED: UpdateJobRetriesAsync, then ResolveIncidentAsync
    Completed --> [*]
    Caught --> [*]
    note right of FAILED: incident JOB_NO_RETRIES
    note right of ERROR_THROWN: incident UNHANDLED_ERROR_EVENT
```

---

## Install

```xml
<PackageReference Include="NanoBpm.DotNet" Version="0.1.0" />

<!-- the native worker for the platform(s) you run on (x64 and arm64 in each package) -->
<PackageReference Include="NanoBpm.DotNet.NativeAssets.Linux" Version="0.1.0"
    Condition="$([MSBuild]::IsOSPlatform('Linux'))" />
<PackageReference Include="NanoBpm.DotNet.NativeAssets.macOS" Version="0.1.0"
    Condition="$([MSBuild]::IsOSPlatform('OSX'))" />
<PackageReference Include="NanoBpm.DotNet.NativeAssets.Windows" Version="0.1.0"
    Condition="$([MSBuild]::IsOSPlatform('Windows'))" />
```

For a container image built on another OS, reference the package of the **target** platform
(for example only `NativeAssets.Linux`) without the condition.

| Package | RIDs | Contents |
|---|---|---|
| `NanoBpm.DotNet` | any (`netstandard2.0`, `net8.0`, `net10.0`, `net11.0`) | the managed library |
| `NanoBpm.DotNet.NativeAssets.Linux` | `linux-x64`, `linux-arm64` (glibc) | `runtimes/<rid>/native/nanobpm_worker` + third-party licenses |
| `NanoBpm.DotNet.NativeAssets.macOS` | `osx-arm64`, `osx-x64` | `runtimes/<rid>/native/nanobpm_worker` + licenses |
| `NanoBpm.DotNet.NativeAssets.Windows` | `win-x64`, `win-arm64` | `runtimes/<rid>/native/nanobpm_worker.exe` + licenses |

**How the worker is found**, in order: `BpmEngineOptions.WorkerPath`; the `NANOBPM_WORKER_PATH`
environment variable; `nanobpm_worker[.exe]` in the application directory;
`runtimes/<rid>/native/` (the NativeAssets layout); and, for development checkouts of this
repository, `output/<rid>/bin/` in the application directory or any of its 10 nearest parents.
Other platforms (for example Alpine/musl) can use a worker built from source with
`WorkerPath`.

---

## Quick start

The [`samples/SignatureRoom`](samples/SignatureRoom) console app runs this end to end against the
real worker, then restarts the engine from its journal and kills the worker to show recovery:

```bash
scripts/build-native.sh                       # once: builds output/<rid>/bin/nanobpm_worker
dotnet run --project samples/SignatureRoom
```

<p align="center">
  <img src="docs/images/sample-output.png" alt="Output of the SignatureRoom sample: two contracts, an engine restart from the journal and a simulated worker crash" width="100%">
</p>

The core of it, using the [document-signing](#1-document-signing) model:

```csharp
using NanoBpm.DotNet;

// 1. Start the engine: one native worker process, state in a journal file.
await using var engine = await BpmEngine.StartAsync(new BpmEngineOptions
{
    Journal = new FileJournal("data/engine.journal"),   // default: an InMemoryJournal
});

// 2. Deploy a Camunda 8 / Zeebe BPMN model.
await engine.DeployFileAsync("document-signing.bpmn");

// 3. Service tasks are served by job workers, one per job type.
await using var prepare = engine.CreateJobWorker("prepare-document", async (job, ct) =>
{
    await Task.Delay(10, ct);                                     // render the PDF...
    return new { documentId = $"DOC-{job.BusinessId}" };          // completes the job
});
await using var seal = engine.CreateJobWorker("seal-document", async (job, ct) =>
{
    var profile = job.CustomHeaders["sealProfile"];               // zeebe:taskHeaders
    await Task.Delay(10, ct);                                     // call the sealing service...
    return new { @sealed = true, sealProfile = profile };
});

// 4. Start an instance.
var instance = await engine.CreateInstanceAsync("document-signing",
    new { documentName = "Employment contract.pdf", requesterId = "hr.office", signerId = "mario.rossi" },
    new CreateInstanceOptions { BusinessId = "HR-1001" });

// 5. People complete user tasks.
var review = await NextTaskAsync(new UserTaskQuery { InstanceKey = instance.Key, CandidateGroup = "reviewers" });
await engine.CompleteUserTaskAsync(review.Key, new { approved = true, reviewComment = "Looks good" });

var sign = await NextTaskAsync(new UserTaskQuery { InstanceKey = instance.Key, Assignee = "mario.rossi" });
await engine.CompleteUserTaskAsync(sign.Key, new { signedAt = DateTimeOffset.UtcNow });

// 6. The seal job runs and the instance ends.
var done = await engine.WaitForCompletionAsync(instance.Key, TimeSpan.FromSeconds(30));
Console.WriteLine($"{done.State}, sealed = {done.GetVariable<bool>("sealed")}");   // Completed, sealed = True

// A user task appears once the service task before it is done: poll for it.
async Task<UserTask> NextTaskAsync(UserTaskQuery query)
{
    while (true)
    {
        var tasks = await engine.GetUserTasksAsync(query);
        if (tasks.Count > 0)
            return tasks[0];
        await Task.Delay(50);
    }
}
```

`variables` arguments accept anonymous objects, POCOs, dictionaries, `JsonObject` and object
`JsonElement`s; property names are kept as written. Read variables with
`GetVariable<T>(name)` / `TryGetVariable<T>(name, out value)` on instances, jobs and user tasks.

---

## Job workers

A `JobWorker` polls for jobs of one type and runs your handler, at most `MaxConcurrency` at a
time. What the handler does decides the outcome:

| Handler | Engine call | Effect |
|---|---|---|
| returns (an object or `null`) | `CompleteJobAsync(job.Key, result)` | the variables are merged into the instance, the token moves on |
| throws `BpmnErrorException("CODE", message, variables)` | `ThrowErrorAsync` | caught by an error boundary event with that code (a **business** outcome) |
| throws anything else | `FailJobAsync(job.Key, job.Retries - 1, ex.Message, RetryBackOff)` | retried; at 0 retries an **incident** is raised |

```csharp
await using var validator = engine.CreateJobWorker("validate-certificate", async (job, ct) =>
{
    var serial = job.GetVariable<string>("certificateSerial")!;
    var result = await certificates.ValidateAsync(serial, ct);    // OCSP down? throws: retried, then incident

    if (!result.IsValid)                                           // a business outcome, modelled in BPMN
        throw new BpmnErrorException("INVALID_CERTIFICATE", result.Reason, new { rejectionReason = result.Code });

    return new { certificateValid = true, issuer = result.Issuer };
},
new JobWorkerOptions
{
    MaxConcurrency = 8,                          // handlers running at once
    JobTimeout = TimeSpan.FromMinutes(1),        // lock: then the job is offered again
    RetryBackOff = TimeSpan.FromSeconds(30),     // wait before a failed job is retried
});
```

`StopAsync()` stops polling and waits for the running handlers; disposing the engine cancels the
handlers' token. `Completed`, `Failed` and `Errored` count the outcomes. If you prefer to drive
jobs yourself (batch jobs, tests), use the raw calls:

```csharp
foreach (var job in await engine.ActivateJobsAsync("archive-contract", worker: "archiver", maxJobs: 5))
    await engine.CompleteJobAsync(job.Key, new { archiveId = $"ARC-{job.GetVariable<string>("contractId")}" });
```

## User tasks

User tasks are Camunda native user tasks (`<zeebe:userTask />`). Query them like an inbox, claim,
complete with the form's data:

```csharp
var inbox = await engine.GetUserTasksAsync(new UserTaskQuery { CandidateGroup = "legal" });
foreach (var task in inbox)
    Console.WriteLine($"{task.Name} for contract {task.GetVariable<string>("contractId")} (assignee: {task.Assignee ?? "none"})");

var first = inbox[0];
await engine.AssignUserTaskAsync(first.Key, "giulia.neri");                    // claim
await engine.CompleteUserTaskAsync(first.Key, new { legalApproved = true });   // submit
```

`UserTaskQuery` filters on `InstanceKey`, `ElementId`, `Assignee`, `CandidateGroup`,
`CandidateUser` and `BpmnProcessId`. A `UserTask` carries `Name`, `Assignee`,
`CandidateGroups`, `CandidateUsers`, `DueDate`, `FollowUpDate`, `Priority`, `FormKey` and the
variables visible from the task.

## Messages and signals

```csharp
// The identity provider called back: correlate by session id.
await engine.PublishMessageAsync("SignatureCompleted", correlationKey: "sess-4711",
    new { outcome = "SIGNED", signedDocumentId = "DOC-77-signed" });

// Buffer a message for 5 minutes in case the instance is not waiting yet.
await engine.PublishMessageAsync("PaymentReceived", correlationKey: "ORD-42",
    new { amount = 99.90 }, timeToLive: TimeSpan.FromMinutes(5), messageId: "payment-8812");

// Signals reach every subscription.
await engine.BroadcastSignalAsync("maintenance-window", new { until = "2026-12-20T06:00:00Z" });
```

## Timers

Timers (durations and cycles, on boundary and intermediate catch events) run on the
`TimeProvider` you pass. In production that is `TimeProvider.System` and a background loop ticks
every `TimerInterval` (1 s). In tests, freeze the clock, advance it and tick yourself: a seven-day
deadline runs in milliseconds.

<details>
<summary><b>xUnit test: reminders and a seven-day deadline with <code>FakeTimeProvider</code></b></summary>

```csharp
using Microsoft.Extensions.Time.Testing;
using NanoBpm.DotNet;
using Xunit;

public class SigningDeadlineExample
{
    [Fact]
    public async Task Request_expires_after_seven_days_with_two_reminders()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-01T09:00:00Z"));
        await using var engine = await BpmEngine.StartAsync(new BpmEngineOptions
        {
            TimeProvider = clock,
            TimerInterval = null,              // no background loop: the test ticks
        });
        await engine.DeployFileAsync("usecases/signing-deadline/signing-deadline.bpmn");
        var instance = await engine.CreateInstanceAsync("signing-deadline",
            new { documentId = "DOC-9", signerId = "anna.bianchi", signerEmail = "anna@example.com" });

        // Day 1 and day 2: the non-interrupting R2/P1D timer sends a reminder each time.
        for (var day = 1; day <= 2; day++)
        {
            clock.Advance(TimeSpan.FromDays(1));
            await engine.TickAsync();
            var reminder = Assert.Single(await engine.ActivateJobsAsync("send-reminder", "test"));
            await engine.CompleteJobAsync(reminder.Key, new { remindersSent = day });
        }

        // Day 7: the interrupting P7D timer withdraws the signing task.
        clock.Advance(TimeSpan.FromDays(5));
        await engine.TickAsync();
        Assert.Empty(await engine.GetUserTasksAsync(new UserTaskQuery { InstanceKey = instance.Key }));

        var expire = Assert.Single(await engine.ActivateJobsAsync("expire-request", "test"));
        await engine.CompleteJobAsync(expire.Key);

        var done = await engine.GetInstanceAsync(instance.Key);
        Assert.Equal(ProcessInstanceState.Completed, done!.State);
    }
}
```

</details>

`CommandTimeout`, `StartupTimeout` and `ShutdownTimeout` always use the real clock, so a frozen
fake clock never disables hang detection.

## Hosting in ASP.NET Core

The engine is a plain object: start it once, register it as a singleton, and expose whatever
endpoints **your** application needs. The REST API, if you want one, is yours.

```csharp
using NanoBpm.DotNet;

var builder = WebApplication.CreateBuilder(args);

await using var engine = await BpmEngine.StartAsync(new BpmEngineOptions
{
    Journal = new FileJournal(builder.Configuration["Bpm:Journal"] ?? "data/engine.journal"),
});
await engine.DeployFileAsync("cie-callback.bpmn");
builder.Services.AddSingleton(engine);

var app = builder.Build();

// The identity provider calls back here; the engine correlates the message to the waiting instance.
app.MapPost("/callbacks/signature", async (SignatureCallback callback, BpmEngine bpm) =>
{
    await bpm.PublishMessageAsync("SignatureCompleted", callback.SessionId,
        new { outcome = callback.Outcome, signedDocumentId = callback.SignedDocumentId });
    return Results.Accepted();
});

await app.RunAsync();          // the engine is disposed after the host stops

public sealed record SignatureCallback(string SessionId, string Outcome, string? SignedDocumentId);
```

---

## Persistence: the journal

Every operation that changes the engine produces journal records (opaque one-line JSON strings
with a gap-free `seq`). The library appends them **before** the call returns; on start (and after
any worker crash) the whole journal is replayed into a fresh worker. The journal is the only state
you need to back up.

| Journal | Survives | Notes |
|---|---|---|
| `InMemoryJournal` (default) | worker crashes | not your process: for tests and throw-away work |
| `FileJournal(path)` | process restarts, power loss | one line per command (a JSON array of its records), flushed to disk on every append; a torn last line is ignored and cut off |
| your `IJournal` | whatever your database guarantees | two methods: `ReadAllAsync` and `AppendAsync` (one call = one atomic batch) |

```csharp
var engine = await BpmEngine.StartAsync(new BpmEngineOptions { Journal = new FileJournal("/var/lib/myapp/bpm.journal") });
```

<details>
<summary><b>A SQL Server journal (table DDL + <code>IJournal</code>)</b></summary>

```sql
CREATE TABLE dbo.BpmJournal
(
    Seq         BIGINT        NOT NULL CONSTRAINT PK_BpmJournal PRIMARY KEY,   -- gap-free, also guards against two writers
    Record      NVARCHAR(MAX) NOT NULL,                                         -- stored verbatim
    CommittedAt DATETIME2     NOT NULL CONSTRAINT DF_BpmJournal_CommittedAt DEFAULT SYSUTCDATETIME()
);
```

```csharp
using System.Data;
using System.Runtime.CompilerServices;
using Microsoft.Data.SqlClient;
using NanoBpm.DotNet;

public sealed class SqlServerJournal(string connectionString) : IJournal
{
    public async IAsyncEnumerable<JournalRecord> ReadAllAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT Seq, Record FROM dbo.BpmJournal ORDER BY Seq", connection);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            yield return new JournalRecord(reader.GetInt64(0), reader.GetString(1));
    }

    public async Task AppendAsync(IReadOnlyList<JournalRecord> records, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        foreach (var record in records)                          // one request = one transaction
        {
            await using var command = new SqlCommand(
                "INSERT INTO dbo.BpmJournal (Seq, Record) VALUES (@seq, @record)", connection, transaction);
            command.Parameters.Add("@seq", SqlDbType.BigInt).Value = record.Seq;
            command.Parameters.Add("@record", SqlDbType.NVarChar, -1).Value = record.Json;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }
}
```

Write your application's own rows in the same database if you like, but keep the journal append
in its own transaction: the engine has already applied the command when `AppendAsync` runs.

</details>

If an append throws, the call fails with `BpmEngineErrorCode.JournalFailure` and the worker is
restarted from the journal at once, so the engine state always equals what the journal holds.

## Projections: `EventsCommitted`

After each append the engine raises `EventsCommitted` with the operation name, the records and
the parsed events. Use it to keep read models (an inbox, a dashboard, an audit trail) up to date
without polling:

```csharp
var openTasks = new ConcurrentDictionary<long, string>();     // user task key -> element id

engine.EventsCommitted += (sender, e) =>
{
    foreach (var ev in e.Events)                               // EngineEvent: Seq, Now, Type, Payload, Json
    {
        switch (ev.Type)
        {
            case "UserTaskCreated":
                openTasks[ev.Payload.GetProperty("user_task_key").GetInt64()] = ev.Payload.GetProperty("element_id").GetString()!;
                break;
            case "UserTaskCompleted":
                openTasks.TryRemove(ev.Payload.GetProperty("user_task_key").GetInt64(), out _);
                break;
        }
    }
};
```

Handlers run under the engine lock in commit order: keep them fast and do not call the engine
synchronously from them. Event types and payloads are engine-core's journal encoding
(`ProcessInstanceCreated`, `JobCreated`, `UserTaskCreated`, `ProcessInstanceCompleted`, ...):
pin the engine version and test projections when you upgrade it. The event is raised for new
commits only; rebuild a projection by reading `IJournal.ReadAllAsync()`.

## Errors and incidents

Every failure is a `BpmEngineException` with an `ErrorCode` (and `WorkerStderr`, the last 64 KiB
of the worker's standard error, when relevant):

| `ErrorCode` | Meaning | What happens to the worker |
|---|---|---|
| `NotFound` | unknown key, process id or decision; an instance that already ended | kept, nothing changed |
| `Rejected` | the engine refused the command (wrong state, already completed, failed decision) | kept, nothing changed |
| `InvalidArgument`, `BadRequest`, `ParseError`, `InvalidState` | bad input or BPMN/DMN that does not parse | kept, nothing changed |
| `Internal` | unexpected engine failure (a caught panic) | restarted from the journal on the next call |
| `WorkerCrashed`, `Timeout`, `ProtocolError` | the worker died, hung past `CommandTimeout`, or misbehaved | killed; the next call restores a new one |
| `JournalFailure` | your journal could not be read or written | restarted from the journal immediately |
| `WorkerNotFound`, `WorkerStartFailed` | start-up problems (path, permissions, protocol version) | |
| `Disposed` | the engine was disposed | |

```csharp
try
{
    await engine.CompleteUserTaskAsync(taskKey, new { approved = true });
}
catch (BpmEngineException ex) when (ex.ErrorCode == BpmEngineErrorCode.NotFound)
{
    // someone else completed it, or the instance was canceled
}
```

**Incidents** are process problems an operator must fix (a job out of retries, a condition no
flow matches, a missing decision). They are listed in the snapshot; fix the cause, then resolve:

```csharp
var snapshot = await engine.GetSnapshotAsync();
foreach (var incident in snapshot.Incidents)
{
    Console.WriteLine($"{incident.Type} on {incident.ElementId}: {incident.Message}");
    if (incident.JobKey is long jobKey)
        await engine.UpdateJobRetriesAsync(jobKey, retries: 1);     // give the job another chance
    await engine.ResolveIncidentAsync(incident.Key);
}
```

`GetSnapshotAsync()` also lists instances, jobs, user tasks, timers and message/signal
subscriptions; `GetHistoryAsync(instanceKey)` returns the path an instance took (the data behind
every picture in this README); `GetStatsAsync()` gives counters for monitoring, together with
`RestartCount`, `WorkerProcessId` and `LastSeq`.

## Configuration

`BpmEngineOptions` (all properties settable, so they bind from configuration):

| Option | Default | Meaning |
|---|---|---|
| `Journal` | `null` = a new `InMemoryJournal` | where committed events are persisted |
| `TimeProvider` | `TimeProvider.System` | the wall clock sent with every request; `FakeTimeProvider` in tests |
| `TimerInterval` | 1 s | background `TickAsync()` loop; `null` = none (tick yourself) |
| `CommandTimeout` | 30 s | real clock; a request taking longer kills and restarts the worker. `Timeout.InfiniteTimeSpan` disables it |
| `StartupTimeout` | 10 s | real clock: process start + `hello` |
| `ShutdownTimeout` | 5 s | real clock: grace periods on dispose |
| `WorkerPath` | `null` = locate | full path of `nanobpm_worker[.exe]` |
| `WorkerEnvironment` | `null` | extra environment variables for the worker (`RUST_LOG`, `RUST_BACKTRACE`); a `null` value removes one |
| `Logger` | `null` | a `Microsoft.Extensions.Logging.ILogger` for restarts, crashes, journal and handler errors |
| `SerializerOptions` | `null` = System.Text.Json defaults | how `object? variables` arguments become JSON |

`JobWorkerOptions`: `MaxJobsPerPoll` 10, `PollInterval` 200 ms, `JobTimeout` 5 min,
`WorkerName` `"nanobpm-dotnet"`, `MaxConcurrency` 4, `RetryBackOff` none.

The complete API reference is [docs/dotnet-api.md](docs/dotnet-api.md); the worker protocol is
[docs/protocol.md](docs/protocol.md).

---

## Use cases gallery

Seven BPMN models from a real document e-signature platform (a "signature room"), in
[`usecases/`](usecases). They open in Camunda Modeler, and each one is driven end to end through
NanoBpm.DotNet by an **integration test class against the real native worker**: those tests are
the executable specification. The step-by-step scenarios, with every id, variable and expected
path, are in [docs/use-cases.md](docs/use-cases.md).

The scenario pictures are generated: each test writes the instance history
(`GetHistoryAsync`) and [`tools/diagrams`](tools/diagrams) paints it on the model with bpmn-js.
The snippets below assume `using NanoBpm.DotNet;`, a started `engine` and your own services
(`mailer`, `identityProvider`).

**How to read the pictures**

| Look | Meaning |
|---|---|
| green fill, green border | element completed |
| blue fill, dashed blue halo | element active: a token is waiting there (a user task, a join, a gateway) |
| red fill, red "!" badge | element with an open incident |
| grey-blue fill, "canceled" badge | reached but interrupted (for example by an interrupting timer) |
| thick green arrow | sequence flow taken |
| pale grey | not reached |
| "×2" badge, "2 done" badge | completed more than once (loops, timer cycles); multi-instance progress |

| # | Use case | Process id | Shows | Test class |
|---|---|---|---|---|
| 1 | [Document signing](#1-document-signing) | `document-signing` | service + user tasks, candidate group, assignee expression, task headers, exclusive gateway | [`DocumentSigningTests`](dotnet/NanoBpm.DotNet.IntegrationTests/UseCases/DocumentSigningTests.cs) |
| 2 | [Parallel approval](#2-parallel-approval) | `parallel-approval` | parallel split and join | [`ParallelApprovalTests`](dotnet/NanoBpm.DotNet.IntegrationTests/UseCases/ParallelApprovalTests.cs) |
| 3 | [Signing deadline](#3-signing-deadline) | `signing-deadline` | non-interrupting timer cycle, interrupting timer | [`SigningDeadlineTests`](dotnet/NanoBpm.DotNet.IntegrationTests/UseCases/SigningDeadlineTests.cs) |
| 4 | [Identity-card callback](#4-identity-card-callback) | `cie-callback` | event-based gateway, message correlation, timer catch | [`CieCallbackTests`](dotnet/NanoBpm.DotNet.IntegrationTests/UseCases/CieCallbackTests.cs) |
| 5 | [Multiple signers](#5-multiple-signers) | `multi-signer` | parallel multi-instance with output collection | [`MultiSignerTests`](dotnet/NanoBpm.DotNet.IntegrationTests/UseCases/MultiSignerTests.cs) |
| 6 | [Certificate validation](#6-certificate-validation) | `certificate-validation` | BPMN error boundary, loop, retries, incident resolution | [`CertificateValidationTests`](dotnet/NanoBpm.DotNet.IntegrationTests/UseCases/CertificateValidationTests.cs) |
| 7 | [Signature level](#7-signature-level) | `signature-level` | business rule task + DMN decision table, decision incident | [`SignatureLevelTests`](dotnet/NanoBpm.DotNet.IntegrationTests/UseCases/SignatureLevelTests.cs) |

### 1. Document signing

HR uploads an employment contract. The platform prepares the PDF, someone in the *reviewers*
group checks it, the employee signs it, and the platform applies an electronic seal and a
qualified timestamp. A rejected document goes back to the requester with the reviewer's comment.

![Document signing model](docs/images/document-signing.png)

```csharp
// The reviewer rejects: the default flow "No" leads to notify-rejection.
var review = (await engine.GetUserTasksAsync(new UserTaskQuery { InstanceKey = instance.Key, ElementId = "ReviewDocument" }))[0];
await engine.CompleteUserTaskAsync(review.Key, new { approved = false, reviewComment = "Wrong salary" });

await using var notifier = engine.CreateJobWorker("notify-rejection", async (job, ct) =>
{
    await mailer.SendAsync(job.GetVariable<string>("requesterId")!, $"Rejected: {job.GetVariable<string>("reviewComment")}", ct);
});
```

<table>
<tr>
<td width="50%"><img src="docs/images/document-signing-approved.png" alt="approved scenario"></td>
<td width="50%"><img src="docs/images/document-signing-rejected.png" alt="rejected scenario"></td>
</tr>
<tr>
<td><b>approved</b>: <code>approved = true</code> takes the "Yes" flow; sign and seal complete, "Notify requester" is never reached.</td>
<td><b>rejected</b>: the default "No" flow is taken; the signing branch stays grey.</td>
</tr>
</table>

### 2. Parallel approval

A supplier contract needs both legal and finance. The two reviews run at the same time, in any
order; the contract is archived only when both approve.

![Parallel approval model](docs/images/parallel-approval.png)

```csharp
var instance = await engine.CreateInstanceAsync("parallel-approval", new { contractId = "CTR-7781", amount = 25000 });

// Both tasks are open at once, in two different inboxes.
var legal = (await engine.GetUserTasksAsync(new UserTaskQuery { InstanceKey = instance.Key, CandidateGroup = "legal" }))[0];
var finance = (await engine.GetUserTasksAsync(new UserTaskQuery { InstanceKey = instance.Key, CandidateGroup = "finance" }))[0];

await engine.CompleteUserTaskAsync(finance.Key, new { financeApproved = true });   // the join waits for legal
await engine.CompleteUserTaskAsync(legal.Key, new { legalApproved = true });       // both in: archive-contract
```

<table>
<tr>
<td width="50%"><img src="docs/images/parallel-approval-waiting-for-legal.png" alt="waiting for legal"></td>
<td width="50%"><img src="docs/images/parallel-approval-both-approved.png" alt="both approved"></td>
</tr>
<tr>
<td><b>waiting-for-legal</b> (captured mid-run): finance is done (green), "Legal approval" is active, and the join (blue) holds finance's token.</td>
<td><b>both-approved</b>: both branches joined, <code>legalApproved and financeApproved</code> is true, the contract is archived.</td>
</tr>
</table>

### 3. Signing deadline

A signer who does not sign gets a reminder every day, at most twice. After seven days the request
expires: the signing task is withdrawn and the requester is told.

![Signing deadline model](docs/images/signing-deadline.png)

```csharp
await using var reminders = engine.CreateJobWorker("send-reminder", async (job, ct) =>
{
    await mailer.SendAsync(job.GetVariable<string>("signerEmail")!, $"Please sign {job.GetVariable<string>("documentId")}", ct);
    return new { remindersSent = job.GetVariable<int>("remindersSent") + 1 };
});
// Timers fire on the engine's TimeProvider: see "Timers" above for the FakeTimeProvider test.
```

<table>
<tr>
<td width="50%"><img src="docs/images/signing-deadline-reminded-then-signed.png" alt="reminded then signed"></td>
<td width="50%"><img src="docs/images/signing-deadline-expired.png" alt="expired"></td>
</tr>
<tr>
<td><b>reminded-then-signed</b>: the daily timer fired once (a reminder went out), then the document was signed and sealed.</td>
<td><b>expired</b>: two reminders ("×2"), no third one (<code>R2/P1D</code>); on day 7 the interrupting timer cancels "Sign document" and the request expires.</td>
</tr>
</table>

### 4. Identity-card callback

The signer signs with an electronic identity card (for example the Italian *CIE*) through an
external identity provider. The platform opens a session and waits for the provider's callback
(signed or refused); without a callback within ten minutes the session is cancelled.

![Identity-card callback model](docs/images/cie-callback.png)

```csharp
await using var sessions = engine.CreateJobWorker("start-identity-session", async (job, ct) =>
{
    var sessionId = await identityProvider.StartSessionAsync(job.GetVariable<string>("signerId")!, ct);
    return new { sessionId };                       // the correlation key of the SignatureCompleted message
});

// Later, from the provider's webhook (see "Hosting in ASP.NET Core"):
await engine.PublishMessageAsync("SignatureCompleted", correlationKey: "sess-4711",
    new { outcome = "SIGNED", signedDocumentId = "DOC-77-signed" });
```

<table>
<tr>
<td width="50%"><img src="docs/images/cie-callback-waiting-for-callback.png" alt="waiting for the callback"></td>
<td width="50%"><img src="docs/images/cie-callback-timed-out.png" alt="timed out"></td>
</tr>
<tr>
<td><b>waiting-for-callback</b>: the event-based gateway is the active element; the message and the timer race.</td>
<td><b>timed-out</b>: no callback within <code>PT10M</code>: the timer wins and the session is cancelled.</td>
</tr>
</table>

### 5. Multiple signers

A contract with several parties must be signed by everyone on the `signers` list. Each signer gets
their own task at the same time; the document is sealed after the last signature, and the seal
job receives all signatures in list order.

![Multiple signers model](docs/images/multi-signer.png)

```csharp
var instance = await engine.CreateInstanceAsync("multi-signer",
    new { documentId = "DOC-5", signers = new[] { "alice", "bob", "carol" } });

// One "Sign document" task per signer, assigned from the input element.
var bobsTask = (await engine.GetUserTasksAsync(new UserTaskQuery { InstanceKey = instance.Key, Assignee = "bob" }))[0];
await engine.CompleteUserTaskAsync(bobsTask.Key, new { signedAt = "2026-12-19T11:00:00Z" });

// The seal job gets the output collection: [{ signer, signedAt }, ...] in signers order.
await using var seal = engine.CreateJobWorker("seal-document", async (job, ct) =>
{
    var signatures = job.GetVariable<JsonElement>("signatures");
    var who = signatures.EnumerateArray().Select(s => s.GetProperty("signer").GetString());
    Console.WriteLine($"sealing {job.GetVariable<string>("documentId")} signed by {string.Join(", ", who)}");
    return new { @sealed = true };
});
```

<table>
<tr>
<td width="50%"><img src="docs/images/multi-signer-waiting-for-bob.png" alt="two of three signed"></td>
<td width="50%"><img src="docs/images/multi-signer-all-sign.png" alt="all signed"></td>
</tr>
<tr>
<td><b>waiting-for-bob</b> (captured mid-run): carol and alice signed ("2 done"), the multi-instance task is still active for bob.</td>
<td><b>all-sign</b>: three signatures collected, sealed, done. An empty <code>signers</code> list skips signing entirely (<code>no-signers</code>).</td>
</tr>
</table>

### 6. Certificate validation

Before a remote signing certificate is used, the platform validates it. An **invalid**
certificate is a business outcome (a BPMN error: the holder uploads a new one and validation runs
again). A **technical** failure (the revocation service is down) is not: the job fails, is
retried, and when retries run out an incident waits for an operator.

![Certificate validation model](docs/images/certificate-validation.png)

```csharp
// Business outcome -> the error boundary event "Invalid certificate" (see the Job workers section):
//     throw new BpmnErrorException("INVALID_CERTIFICATE", "Certificate expired", new { rejectionReason = "EXPIRED" });
// Technical failure -> any other exception: retried 3 times, then an incident. The operator fixes it:
var incident = (await engine.GetSnapshotAsync()).Incidents.Single(i => i.ElementId == "ValidateCertificate");
await engine.UpdateJobRetriesAsync(incident.JobKey!.Value, retries: 1);
await engine.ResolveIncidentAsync(incident.Key);      // the job is offered again
```

<table>
<tr>
<td width="50%"><img src="docs/images/certificate-validation-invalid-then-replaced.png" alt="invalid then replaced"></td>
<td width="50%"><img src="docs/images/certificate-validation-incident-open.png" alt="incident open"></td>
</tr>
<tr>
<td><b>invalid-then-replaced</b>: the error boundary fired, the holder uploaded a new certificate, the loop ran validation again ("×2" on the merge) and it passed.</td>
<td><b>incident-open</b> (captured mid-run): three failures, no retries left: "Validate certificate" carries an incident until an operator resolves it.</td>
</tr>
</table>

### 7. Signature level

The eIDAS signature level a document needs is a business rule kept in a DMN decision table that
legal can change without touching the process: notarial deeds and contracts of 10,000 or more need
a **qualified** signature, everything else an **advanced** one.

![Signature level model](docs/images/signature-level.png)

```csharp
await engine.DeployFileAsync("usecases/signature-level/signature-level.dmn");     // the decision first
await engine.DeployFileAsync("usecases/signature-level/signature-level.bpmn");

// Ask the decision directly...
var level = await engine.EvaluateDecisionAsync("signature-level", new { documentType = "contract", amount = 10000 });
Console.WriteLine(level.GetString());                                             // QUALIFIED

// ...or let the business rule task evaluate it inside the process.
var instance = await engine.CreateInstanceAsync("signature-level",
    new { documentType = "contract", amount = 900, signerId = "paolo.galli" });
Console.WriteLine(instance.GetVariable<string>("signatureLevel"));                 // ADVANCED
```

<table>
<tr>
<td width="50%"><img src="docs/images/signature-level-qualified.png" alt="qualified"></td>
<td width="50%"><img src="docs/images/signature-level-missing-decision-incident.png" alt="missing decision incident"></td>
</tr>
<tr>
<td><b>qualified</b>: a 25,000 contract: the decision says <code>QUALIFIED</code> and the gateway routes to the qualified certificate.</td>
<td><b>missing-decision-incident</b> (captured mid-run): the BPMN was deployed without its DMN; the business rule task raises an incident. Deploying the DMN and resolving it continues the instance.</td>
</tr>
</table>

---

## Supported BPMN

The worker runs nano-bpm `engine-core`, which reads Camunda 8 / Zeebe models
(`zeebe:` extension elements, FEEL expressions). Verified through this SDK (worker tests and the
use cases above):

| Area | Elements |
|---|---|
| Tasks | service task (`zeebe:taskDefinition`, `zeebe:taskHeaders`, retries), user task (`zeebe:userTask`, assignee / candidate groups / candidate users, expressions), business rule task + DMN (`zeebe:calledDecision`), script task (FEEL) |
| Events | none start/end, message start and message catch (`zeebe:subscription` correlation key), timers (boundary interrupting and non-interrupting, intermediate catch; durations and cycles), error boundary events, signal catch |
| Gateways | exclusive (conditions, default flow), parallel (split, join), event-based |
| Structure | embedded sub-process, call activity, multi-instance (parallel, `inputCollection` / `inputElement` / `outputCollection` / `outputElement`) |
| Data | variables, input mappings, FEEL conditions and expressions |
| Decisions | DMN decision tables (deployed alongside BPMN, evaluated standalone or by a business rule task) |

**Not exposed by the protocol yet:** process instance modification and migration, updating a
user task (due date, candidates), updating a job's timeout, suspend/resume, forms (a `FormKey` is
reported, but forms are not deployed or served). The worker uses the engine's single-node mode;
see the engine's own documentation for the complete list of BPMN elements it supports.

---

## Performance

Throughput of a one-service-task process, one instance at a time (`createInstance`,
`activateJobs`, `completeJob`), no batching, 10,000 instances. The engine layers are measured by
[`native/examples/throughput.rs`](native/examples/throughput.rs); the .NET rows by the same loop
through the public `BpmEngine` API, run right after it on the same machine:

| Layer | What is measured | Instances/s | Requests/s |
|---|---|---|---|
| engine | engine-core commands applied directly, no JSON | 60,100 | 180,000 commands |
| in-process | the worker's request handler: JSON, journal records, history | 18,700 | 56,100 |
| pipe | a real `nanobpm_worker` process over stdin/stdout, one request in flight | 4,200 | 12,700 |
| **.NET, end to end** | `BpmEngine` + `InMemoryJournal` (`CreateInstanceAsync` reads the instance back: 4 requests per instance) | **3,300** | 13,100 |
| **.NET, end to end** | `BpmEngine` + `FileJournal(flushToDisk: false)` (one append per command, flushed to the OS) | **2,500** | 10,000 |
| **.NET, end to end** | `BpmEngine` + `FileJournal(flushToDisk: true)` (every command waits for the disk) | **140** | 560 |

**Caveats.** One run on an Apple M2 Pro, macOS 26.3, .NET 10, **while the machine was loaded by
unrelated jobs** (load average about 20–25), so treat the figures as lower bounds, not a
benchmark. What they say: the managed layer costs little on top of the pipe (the pipe I/O is
synchronous on one thread-pool thread per request, which measured 5–7× faster than asynchronous
pipe reads on macOS); a typical approval or signing workload (tens of commands per second) is far
below every limit; and with a durable journal **your storage's write latency dominates**, so
group work into fewer commands or use a database journal with good commit latency.
Parallel job handlers help with slow work, not with engine throughput: there is one writer.

---

## Testing and quality

| Suite | What it covers | Where |
|---|---|---|
| .NET unit tests | every public API path, crash / hang / protocol-error recovery, journals, job workers, timers; run against a **fake worker** (a C# implementation of the protocol) so failure paths are deterministic | [`dotnet/NanoBpm.DotNet.Tests`](dotnet/NanoBpm.DotNet.Tests) |
| Coverage gate | **≥ 90% line coverage enforced** by [`scripts/coverage.sh`](scripts/coverage.sh) (currently **98.1% line, 93.8% branch**; the tests run on `net10.0` and `net11.0`) | CI |
| Rust worker tests | every operation through the real dispatcher, restore equivalence (snapshots, histories and later records identical after replay), end-to-end tests against the built binary over pipes; `clippy -D warnings`, `rustfmt` | [`native/`](native) |
| Integration tests | the 7 use cases and their scenarios on the **real worker**, on `net10.0` and `net11.0`, one test class per use case ([`UseCases/`](dotnet/NanoBpm.DotNet.IntegrationTests/UseCases)), writing the traces behind the pictures; plus durability, crash recovery, projection, concurrency and a throughput smoke test ([`Engine/`](dotnet/NanoBpm.DotNet.IntegrationTests/Engine)) | [`dotnet/NanoBpm.DotNet.IntegrationTests`](dotnet/NanoBpm.DotNet.IntegrationTests) |
| Model validation | every scenario also runs on nano-bpm compiled to WebAssembly (`@nanobpm/engine-wasm`), independently of this SDK | [`tools/validate`](tools/validate) |
| CI | [`build.yml`](.github/workflows/build.yml): the worker for all 6 RIDs, unit tests with the coverage gate, integration tests on each platform's real worker, model validation, NuGet packing and a consumer smoke test; [`release.yml`](.github/workflows/release.yml) publishes exactly what it built | GitHub Actions |

```bash
scripts/coverage.sh                          # unit tests + coverage gate (MIN_LINE=90)
scripts/test-integration.sh                  # integration tests on output/<rid>/bin/nanobpm_worker (built if missing)
(cd native && cargo test)                    # Rust worker tests
(cd tools/validate && npm ci && npm test)    # models on the WebAssembly engine
```

---

## Building from source

Requirements: the Rust toolchain pinned in [`rust-toolchain.toml`](rust-toolchain.toml), the
.NET 11 SDK plus the .NET 10 runtime (the library targets `netstandard2.0`, `net8.0`, `net10.0`
and `net11.0`; the tests run on `net10.0` and `net11.0`), Node.js 22+ for the diagram and
validation tools.

```bash
scripts/build-native.sh                              # worker for this machine -> output/<rid>/bin/
scripts/build-native.sh --target x86_64-apple-darwin # another Rust target
dotnet build dotnet/NanoBpm.DotNet.sln
scripts/coverage.sh                                  # unit tests with the coverage gate
scripts/test-integration.sh                          # use cases on the real worker
scripts/pack-nuget.sh                                # NanoBpm.DotNet + NativeAssets for every built RID -> dotnet/nupkgs/
dotnet run --project samples/SignatureRoom           # the sample

# regenerate the pictures from the integration-test traces
cd tools/diagrams && npm ci && npm run render:all
node terminal.mjs sample.txt ../../docs/images/sample-output.png --command "dotnet run --project samples/SignatureRoom"
```

## Repository layout

```text
nanobpm-dotnet/
├── NANOBPM_VERSION                  nano-bpm engine-core revision the worker is built from
├── native/                          nanobpm_worker (Rust): protocol server around engine-core
│   ├── src/                         serve loop, framing, dispatch, journal, history, views
│   ├── tests/protocol.rs            end-to-end tests against the binary
│   └── examples/throughput.rs       throughput sanity check
├── dotnet/
│   ├── NanoBpm.DotNet/              the library (BpmEngine, JobWorker, journals, models)
│   ├── NanoBpm.DotNet.NativeAssets.{Linux,macOS,Windows}/   packaging of the worker
│   ├── NanoBpm.DotNet.Tests/        unit tests (against the fake worker)
│   ├── NanoBpm.DotNet.Tests.FakeWorker/                     C# implementation of the protocol for tests
│   └── NanoBpm.DotNet.IntegrationTests/                     use cases on the real worker
├── samples/SignatureRoom/           runnable console sample
├── usecases/<id>/<id>.bpmn (.dmn)   the 7 use-case models
├── docs/
│   ├── protocol.md                  worker protocol v1 (the contract between the two halves)
│   ├── dotnet-api.md                .NET API reference
│   ├── use-cases.md                 use cases and scenarios (spec of the integration tests)
│   └── images/                      rendered models, scenario traces, sample output
├── tools/
│   ├── diagrams/                    bpmn-js + Playwright renderer, terminal screenshot
│   └── validate/                    scenarios on the WebAssembly engine
├── scripts/                         build-native, coverage, test-integration, pack-nuget
└── .github/workflows/               build.yml (CI), release.yml (NuGet)
```

## Engine version

The worker is built from nano-bpm's `engine-core` at the exact commit in
[`NANOBPM_VERSION`](NANOBPM_VERSION) (`e757be72a59c162e5e1317081f85cd94da3bc893`). It reports that
revision at start-up (`BpmEngine.EngineRevision`) and with `nanobpm_worker --version`. Upgrading
the engine means changing that one line, rebuilding the worker and running the test suites above.

Journal records are engine-core's own event encoding. Keep the journal and the engine revision
together: before upgrading the engine on an existing journal, restore a copy of it into the new
worker in a test environment.

## Limitations and roadmap

- **No journal compaction or snapshots yet.** The journal grows with every command, and start-up
  replays all of it, so start time grows with history. Snapshots are the main roadmap item.
- **Memory grows with instances.** The engine keeps instance state in memory (completed
  instances until the engine evicts them); size the process for your active volume.
- **Single writer.** One `BpmEngine` per journal, one request in flight. Two processes must not
  share a journal (the SQL sketch's primary key turns that mistake into a `JournalFailure`).
- **Not a cluster.** No replication, no failover, no horizontal scaling of one engine. Run one
  engine per application instance with its own journal, or partition your processes.
- **No UI.** There is no Operate/Tasklist: build the views you need from the snapshot, the
  history and `EventsCommitted`.
- **Protocol gaps:** instance modification and migration, user task updates, job timeout
  updates, suspend/resume and forms are not exposed yet.

## License and attribution

NanoBpm.DotNet is licensed under the [Apache License 2.0](LICENSE). See [NOTICE](NOTICE).

The native worker embeds the [nano-bpm](https://github.com/nanobpm/nano-bpm) engine core
(`nanobpmn-engine-core`), also Apache-2.0; the licenses of every Rust crate linked into the worker
ship in the `licenses/` folder of the NativeAssets packages.

NanoBpm.DotNet is an independent project and is **not affiliated with or endorsed by** the
nano-bpm authors or Camunda. Camunda and Zeebe are trademarks of their owner; they are named here only
to describe model compatibility.
