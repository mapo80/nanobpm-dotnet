# NanoBpm.DotNet

**An embedded BPMN 2.0 / DMN engine for .NET, powered by the nano-bpm engine (Rust).**
No server, no database, no REST API: the engine runs in one native worker process that the
library starts and drives over stdin/stdout pipes. You get a typed async API in the style of
Camunda 8 / Zeebe, a pluggable journal for persistence, automatic crash recovery and a timer loop.

- Deploy BPMN and DMN, create instances, complete service tasks with job workers, drive user
  tasks, publish messages, broadcast signals, fire timers, resolve incidents, evaluate decisions.
- Native code never runs inside your process: if the engine crashes or hangs, the call fails and
  the next one runs on a fresh worker restored from the journal. Nothing committed is lost.
- Targets `netstandard2.0`, `net8.0`, `net10.0` and `net11.0`.

## Install

```bash
dotnet add package NanoBpm.DotNet
# plus the worker for your platform(s)
dotnet add package NanoBpm.DotNet.NativeAssets.Linux     # linux-x64, linux-arm64
dotnet add package NanoBpm.DotNet.NativeAssets.macOS     # osx-arm64, osx-x64
dotnet add package NanoBpm.DotNet.NativeAssets.Windows   # win-x64, win-arm64
```

The worker is found automatically (application directory, then `runtimes/<rid>/native/`). To use
your own build, set `BpmEngineOptions.WorkerPath` or the `NANOBPM_WORKER_PATH` environment variable.

## Quick start

```csharp
using NanoBpm.DotNet;

await using var engine = await BpmEngine.StartAsync(new BpmEngineOptions
{
    Journal = new FileJournal("data/engine.journal"),   // default: in memory
});

await engine.DeployFileAsync("order.bpmn");

var instance = await engine.CreateInstanceAsync("order",
    new { orderId = "A-42", amount = 99.90 },
    new CreateInstanceOptions { BusinessId = "A-42" });

// Service tasks: activate, do the work, complete.
foreach (var job in await engine.ActivateJobsAsync("charge-card", worker: "billing"))
    await engine.CompleteJobAsync(job.Key, new { charged = true });

// User tasks.
var task = (await engine.GetUserTasksAsync(new UserTaskQuery { CandidateGroup = "managers" }))[0];
await engine.AssignUserTaskAsync(task.Key, "alice");
await engine.CompleteUserTaskAsync(task.Key, new { approved = true });

// Messages and signals.
await engine.PublishMessageAsync("payment-received", correlationKey: "A-42", new { paid = 99.90 });
await engine.BroadcastSignalAsync("shutdown-requested");

var done = await engine.GetInstanceAsync(instance.Key);
Console.WriteLine($"{done!.State} charged={done.GetVariable<bool>("charged")}");
```

`variables` arguments accept anonymous objects, POCOs, dictionaries, `JsonObject` and object
`JsonElement`s; anything that is not a JSON object throws `ArgumentException`. Property names are
kept as written (set `BpmEngineOptions.SerializerOptions` to change that).

## Job workers

A job worker polls for jobs of one type and runs your handler, at most `MaxConcurrency` at a time:

```csharp
await using var worker = engine.CreateJobWorker("send-reminder", async (job, ct) =>
{
    var email = job.GetVariable<string>("signerEmail");
    await mailer.SendAsync(email!, ct);
    return new { reminded = true };   // completes the job with these variables (null = none)
},
new JobWorkerOptions { MaxConcurrency = 4, PollInterval = TimeSpan.FromMilliseconds(200) });
```

| Handler outcome | Engine call |
|---|---|
| returns | `CompleteJobAsync(job.Key, result)` |
| throws `BpmnErrorException("CODE", message, variables)` | `ThrowErrorAsync` (caught by a matching error boundary event) |
| throws anything else | `FailJobAsync(job.Key, job.Retries - 1, ex.Message, RetryBackOff)`; at 0 retries an incident is raised |

`StopAsync()` stops polling and waits for the running handlers. Disposing the engine cancels the
handlers' token. `Completed`, `Failed` and `Errored` count the outcomes.

## Persistence: the journal

Every operation that changes the engine produces journal records. The library appends them to the
`IJournal` **before** the call returns, then raises `EventsCommitted`. On start (and after any
worker crash) the whole journal is replayed into a fresh worker, so the journal is the only state
you need to keep.

- `InMemoryJournal` (default): survives worker crashes, not your process.
- `FileJournal(path)`: one line per command (a JSON array of its records), flushed to disk on
  every append, so a command is journaled entirely or not at all; a torn last line left by a
  power loss is ignored and cut off.
- Your own: implement two methods, e.g. on a database table.

```csharp
public sealed class SqlJournal(DbDataSource db) : IJournal
{
    // CREATE TABLE bpm_journal (seq BIGINT PRIMARY KEY, record TEXT NOT NULL);

    public async IAsyncEnumerable<JournalRecord> ReadAllAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await using var cmd = db.CreateCommand("SELECT seq, record FROM bpm_journal ORDER BY seq");
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            yield return new JournalRecord(reader.GetInt64(0), reader.GetString(1));
    }

    public async Task AppendAsync(IReadOnlyList<JournalRecord> records, CancellationToken ct = default)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);   // one request = one transaction
        foreach (var r in records)
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO bpm_journal (seq, record) VALUES (@seq, @record)";
            cmd.Parameters.Add(Param(cmd, "@seq", r.Seq));
            cmd.Parameters.Add(Param(cmd, "@record", r.Json));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    private static DbParameter Param(DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        return p;
    }
}
```

If an append throws, the call fails with `BpmEngineErrorCode.JournalFailure` and the worker is
restarted from the journal, so the engine state always matches what the journal holds.

## Crash recovery and errors

Every failure is a `BpmEngineException` with an `ErrorCode`:

| Code | Meaning | Recovery |
|---|---|---|
| `NotFound`, `Rejected`, `InvalidArgument`, `ParseError`, `BadRequest`, `InvalidState` | the engine refused the command | nothing changed |
| `Internal` | unexpected engine failure | worker restarted from the journal |
| `WorkerCrashed`, `Timeout`, `ProtocolError` | the worker died, hung (`CommandTimeout`) or misbehaved | killed; the next call restores a new worker |
| `JournalFailure` | the journal could not be read or written | worker restarted from the journal |
| `WorkerNotFound`, `WorkerStartFailed` | start-up problems | check `WorkerStderr` and the worker path |
| `Disposed` | the engine was disposed | — |

`WorkerStderr` carries the last 64 KiB of the worker's standard error when relevant. A cancelled
call that was already sent kills the worker (the protocol cannot cancel a request); the next call
restores it. `RestartCount`, `WorkerProcessId` and `LastSeq` help monitoring.

## Time and timers

Every request carries `BpmEngineOptions.TimeProvider.GetUtcNow()`. A background loop calls
`TickAsync()` every `TimerInterval` (default 1 s; `null` disables it) to fire due timers and
expire job locks. In tests, pass a `FakeTimeProvider` and advance it, or call `TickAsync()`
yourself:

```csharp
var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
await using var engine = await BpmEngine.StartAsync(new() { TimeProvider = clock, TimerInterval = null });
// ... instance waiting on a PT5M timer ...
clock.Advance(TimeSpan.FromMinutes(5));
await engine.TickAsync();
var done = await engine.WaitForCompletionAsync(instanceKey, TimeSpan.FromSeconds(1));
```

`CommandTimeout`, `StartupTimeout` and `ShutdownTimeout` are measured on the real clock, so a
frozen fake clock never disables hang detection.

## License

Apache-2.0. The native engine is under the licenses shipped in the NativeAssets packages.
