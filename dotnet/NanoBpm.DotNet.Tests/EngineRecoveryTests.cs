using System.Text;
using Microsoft.Extensions.Logging;

namespace NanoBpm.DotNet.Tests;

/// <summary>Crash recovery, timeouts, cancellation, protocol faults, the journal and restore.</summary>
public class EngineRecoveryTests
{
    private static readonly string JobProcess = Bpmn.Process("job", Bpmn.Service("Work", "work"));

    private static async Task<(BpmEngine Engine, ProcessInstance Instance)> StartWithInstanceAsync(
        IJournal? journal = null, IDictionary<string, string?>? env = null, TimeSpan? commandTimeout = null, ILogger? logger = null)
    {
        var engine = await Fake.StartAsync(journal: journal, env: env, commandTimeout: commandTimeout, logger: logger);
        await engine.DeployAsync(JobProcess);
        var instance = await engine.CreateInstanceAsync("job", new { n = 1 });
        return (engine, instance);
    }

    // ------------------------------------------------------------------ crash → restart + restore

    [Fact]
    public async Task Crash_FailsTheCall_ThenRestartsFromTheJournal()
    {
        var logger = new ListLogger();
        var (engine, instance) = await StartWithInstanceAsync(logger: logger);
        await using var _ = engine;
        int firstPid = engine.WorkerProcessId!.Value;
        long seq = engine.LastSeq;

        var ex = await Assert.ThrowsAsync<BpmEngineException>(() => engine.CreateInstanceAsync("fault:crash"));
        Assert.Equal(BpmEngineErrorCode.WorkerCrashed, ex.ErrorCode);
        Assert.Contains("crash requested", ex.WorkerStderr);
        Assert.Contains("Exit code: 134", ex.Message);
        Assert.Null(engine.WorkerProcessId);
        Assert.True(logger.Contains(LogLevel.Warning, "restarted from the journal"));

        var restored = await engine.GetInstanceAsync(instance.Key);
        Assert.NotNull(restored);
        Assert.Equal(1, restored!.GetVariable<int>("n"));
        Assert.Equal(1, engine.RestartCount);
        Assert.NotEqual(firstPid, engine.WorkerProcessId);
        Assert.Equal(seq, engine.LastSeq);
        Assert.False(Fake.IsProcessRunning(firstPid));

        // The restored worker continues numbering after the journal.
        await engine.CreateInstanceAsync("job");
        Assert.True(engine.LastSeq > seq);
        Assert.Equal(Enumerable.Range(1, (int)engine.LastSeq).Select(i => (long)i), ((InMemoryJournal)engine.Journal).Records.Select(r => r.Seq));
    }

    [Fact]
    public async Task WorkerKilledWhileIdle_NextCallRestartsTransparently()
    {
        var (engine, instance) = await StartWithInstanceAsync();
        await using var _ = engine;
        using (var p = System.Diagnostics.Process.GetProcessById(engine.WorkerProcessId!.Value))
        {
            p.Kill();
            p.WaitForExit();
        }
        var restored = await engine.GetInstanceAsync(instance.Key);
        Assert.NotNull(restored);
        Assert.Equal(1, engine.RestartCount);
    }

    [Theory]
    [InlineData("crash-partial", BpmEngineErrorCode.WorkerCrashed)]
    [InlineData("truncated", BpmEngineErrorCode.WorkerCrashed)]
    [InlineData("garbage", BpmEngineErrorCode.ProtocolError)]
    [InlineData("non-object", BpmEngineErrorCode.ProtocolError)]
    [InlineData("oversized", BpmEngineErrorCode.ProtocolError)]
    [InlineData("wrong-id", BpmEngineErrorCode.ProtocolError)]
    [InlineData("bad-seq", BpmEngineErrorCode.ProtocolError)]
    [InlineData("bad-record", BpmEngineErrorCode.ProtocolError)]
    [InlineData("error=INTERNAL", BpmEngineErrorCode.Internal)]
    public async Task Faults_FailTheCall_AndTheNextCallWorks(string fault, BpmEngineErrorCode expected)
    {
        var (engine, instance) = await StartWithInstanceAsync();
        await using var _ = engine;
        var journalBefore = ((InMemoryJournal)engine.Journal).Count;

        var ex = await Assert.ThrowsAsync<BpmEngineException>(() => engine.PublishMessageAsync("fault:" + fault, ""));
        Assert.Equal(expected, ex.ErrorCode);
        Assert.Equal(journalBefore, ((InMemoryJournal)engine.Journal).Count); // nothing committed

        Assert.NotNull(await engine.GetInstanceAsync(instance.Key));
        Assert.Equal(1, engine.RestartCount);
    }

    [Fact]
    public async Task StderrNoise_IsKeptInTheExceptionTail()
    {
        var (engine, _) = await StartWithInstanceAsync(env: Fake.Env(("FAKE_STDERR_NOISE", "200000")));
        await using var __ = engine;
        var ex = await Assert.ThrowsAsync<BpmEngineException>(() => engine.BroadcastSignalAsync("fault:crash"));
        Assert.NotNull(ex.WorkerStderr);
        Assert.True(ex.WorkerStderr!.Length <= 64 * 1024 + 1);
        Assert.StartsWith("…", ex.WorkerStderr);
        Assert.Contains("FAKE-STDERR-END", ex.WorkerStderr);
        Assert.EndsWith("crash requested", ex.WorkerStderr);
    }

    [Fact]
    public async Task RecordsWithoutSeq_AreNumberedByTheHost()
    {
        var journal = new InMemoryJournal();
        var (engine, instance) = await StartWithInstanceAsync(journal, Fake.Env(("FAKE_NO_SEQ", "1")));
        await using var _ = engine;
        Assert.Equal(Enumerable.Range(1, journal.Count).Select(i => (long)i), journal.Records.Select(r => r.Seq));
        Assert.Equal(journal.Count, engine.LastSeq);
        Assert.DoesNotContain("\"seq\"", journal.Records[0].Json);
        Assert.NotNull(await engine.GetInstanceAsync(instance.Key));
    }

    // ------------------------------------------------------------------ timeouts and cancellation

    [Fact]
    public async Task Timeout_KillsAndRestarts()
    {
        var (engine, instance) = await StartWithInstanceAsync(commandTimeout: TimeSpan.FromSeconds(2));
        await using var _ = engine;
        int pid = engine.WorkerProcessId!.Value;
        var ex = await Assert.ThrowsAsync<BpmEngineException>(() => engine.BroadcastSignalAsync("fault:hang"));
        Assert.Equal(BpmEngineErrorCode.Timeout, ex.ErrorCode);
        Assert.Contains("within 2 s", ex.Message);
        Assert.True(await Fake.EventuallyAsync(() => !Fake.IsProcessRunning(pid)));

        Assert.NotNull(await engine.GetInstanceAsync(instance.Key));
        Assert.Equal(1, engine.RestartCount);
    }

    [Fact]
    public async Task SlowAnswer_WithinTimeout_Succeeds()
    {
        var (engine, _) = await StartWithInstanceAsync(commandTimeout: TimeSpan.FromSeconds(20));
        await using var __ = engine;
        await engine.BroadcastSignalAsync("fault:sleep=200");
        Assert.Equal(0, engine.RestartCount);
    }

    [Fact]
    public async Task Cancellation_DuringARequest_KillsAndRestarts()
    {
        var (engine, instance) = await StartWithInstanceAsync();
        await using var _ = engine;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.BroadcastSignalAsync("fault:hang", cancellationToken: cts.Token));
        Assert.NotNull(await engine.GetInstanceAsync(instance.Key));
        Assert.Equal(1, engine.RestartCount);
    }

    [Fact]
    public async Task Cancellation_BeforeTheRequest_HasNoSideEffect()
    {
        var (engine, _) = await StartWithInstanceAsync();
        await using var __ = engine;
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.GetSnapshotAsync(cts.Token));
        Assert.Equal(0, engine.RestartCount);
        Assert.NotNull(engine.WorkerProcessId);
    }

    [Fact]
    public async Task Cancellation_WhileWaitingForTheLock_LeavesTheRunningCallAlone()
    {
        var (engine, _) = await StartWithInstanceAsync();
        await using var __ = engine;
        var slow = engine.BroadcastSignalAsync("fault:sleep=600");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.GetStatsAsync(cts.Token));
        await slow;
        Assert.Equal(0, engine.RestartCount);
    }

    // ------------------------------------------------------------------ journal

    [Fact]
    public async Task Commit_HappensBeforeTheCallReturns()
    {
        var journal = new TestJournal();
        await using var engine = await Fake.StartAsync(journal: journal);
        journal.AppendGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deploy = engine.DeployAsync(JobProcess);
        await journal.AppendEntered.Task;
        Assert.False(deploy.IsCompleted);
        Assert.Empty(journal.Records);
        journal.AppendGate.SetResult();
        await deploy;
        Assert.NotEmpty(journal.Records);
        Assert.Equal(journal.Records[^1].Seq, engine.LastSeq);
    }

    [Fact]
    public async Task JournalFailure_RestartsFromTheJournal_AndRethrows()
    {
        var journal = new TestJournal();
        var logger = new ListLogger();
        var (engine, instance) = await StartWithInstanceAsync(journal, logger: logger);
        await using var _ = engine;
        long seq = engine.LastSeq;
        int pid = engine.WorkerProcessId!.Value;

        journal.FailNextAppend = new IOException("disk full");
        var ex = await Assert.ThrowsAsync<BpmEngineException>(() => engine.CreateInstanceAsync("job", new { n = 2 }));
        Assert.Equal(BpmEngineErrorCode.JournalFailure, ex.ErrorCode);
        Assert.IsType<IOException>(ex.InnerException);
        Assert.Contains("disk full", ex.Message);

        // Restarted eagerly: the engine state matches the journal (the new instance is gone).
        Assert.Equal(1, engine.RestartCount);
        Assert.NotEqual(pid, engine.WorkerProcessId);
        Assert.Equal(seq, engine.LastSeq);
        var snapshot = await engine.GetSnapshotAsync();
        Assert.Equal(instance.Key, Assert.Single(snapshot.Instances).Key);
        Assert.True(logger.Contains(LogLevel.Error, "journal append failed"));

        await engine.CreateInstanceAsync("job");
        Assert.Equal(2, (await engine.GetSnapshotAsync()).Instances.Count);
    }

    [Fact]
    public async Task JournalFailure_WhenTheRestartAlsoFails_TheNextCallRetries()
    {
        var journal = new TestJournal();
        var logger = new ListLogger();
        var (engine, instance) = await StartWithInstanceAsync(journal, logger: logger);
        await using var _ = engine;

        journal.FailNextAppend = new IOException("disk full");
        journal.FailRead = new IOException("disk gone");
        var ex = await Assert.ThrowsAsync<BpmEngineException>(() => engine.CreateInstanceAsync("job"));
        Assert.Equal(BpmEngineErrorCode.JournalFailure, ex.ErrorCode);
        Assert.True(logger.Contains(LogLevel.Error, "the next call will retry"));
        Assert.Null(engine.WorkerProcessId);

        var readFailure = await Assert.ThrowsAsync<BpmEngineException>(() => engine.GetStatsAsync());
        Assert.Equal(BpmEngineErrorCode.JournalFailure, readFailure.ErrorCode);
        Assert.Contains("disk gone", readFailure.Message);

        journal.FailRead = null;
        Assert.NotNull(await engine.GetInstanceAsync(instance.Key));
    }

    [Fact]
    public async Task EventsCommitted_RaisedAfterJournaling_WithParsedEvents()
    {
        var clock = Fake.NewClock();
        var journal = new InMemoryJournal();
        await using var engine = await Fake.StartAsync(journal: journal, time: clock);
        var raised = new List<EventsCommittedEventArgs>();
        int journalCountSeenByHandler = -1;
        engine.EventsCommitted += (sender, e) =>
        {
            Assert.Same(engine, sender);
            journalCountSeenByHandler = journal.Count;
            raised.Add(e);
        };

        await engine.DeployAsync(JobProcess);
        clock.Advance(TimeSpan.FromSeconds(7));
        await engine.CreateInstanceAsync("job");
        await engine.GetSnapshotAsync(); // queries commit nothing

        Assert.Equal(2, raised.Count);
        Assert.Equal("deploy", raised[0].Operation);
        Assert.Equal("createInstance", raised[1].Operation);
        Assert.Equal(journal.Count, journalCountSeenByHandler);
        var events = raised[1].Events;
        Assert.Same(events, raised[1].Events); // parsed once
        Assert.Equal(raised[1].Records.Select(r => r.Seq), events.Select(e => e.Seq));
        Assert.Equal("ProcessInstanceCreated", events[0].Type);
        Assert.Contains(events, e => e.Type == "JobCreated");
        Assert.Equal(Fake.Epoch.AddSeconds(7), events[0].Now);
        Assert.Equal("job", events[0].Payload.GetProperty("bpmnProcessId").GetString());
        Assert.Equal(raised[1].Records[0].Json, events[0].Json);
    }

    [Fact]
    public async Task EventsCommitted_HandlerExceptions_AreLoggedAndIgnored()
    {
        var logger = new ListLogger();
        await using var engine = await Fake.StartAsync(logger: logger);
        int second = 0;
        engine.EventsCommitted += (_, _) => throw new InvalidOperationException("handler bug");
        engine.EventsCommitted += (_, _) => second++;
        await engine.DeployAsync(JobProcess);
        Assert.Equal(1, second);
        Assert.True(logger.Contains(LogLevel.Error, "EventsCommitted handler threw"));
    }

    [Fact]
    public async Task SyntheticRecords_AreCommittedInOrder()
    {
        var journal = new InMemoryJournal();
        await using var engine = await Fake.StartAsync(journal: journal);
        await engine.BroadcastSignalAsync("fault:records=5");
        Assert.Equal(new long[] { 1, 2, 3, 4, 5 }, journal.Records.Select(r => r.Seq));
        Assert.Equal(5, engine.LastSeq);
    }

    // ------------------------------------------------------------------ restore

    [Fact]
    public async Task FileJournal_SurvivesAnEngineRestart()
    {
        var dir = Fake.NewTempDir();
        try
        {
            var path = Path.Combine(dir, "data", "engine.journal");
            long key;
            long seq;
            await using (var first = await Fake.StartAsync(journal: new FileJournal(path)))
            {
                await first.DeployAsync(JobProcess);
                key = (await first.CreateInstanceAsync("job", new { who = "first" })).Key;
                seq = first.LastSeq;
            }

            await using var second = await Fake.StartAsync(journal: new FileJournal(path));
            Assert.Equal(seq, second.LastSeq);
            var instance = await second.GetInstanceAsync(key);
            Assert.Equal("first", instance!.GetVariable<string>("who"));
            var job = Assert.Single(await second.ActivateJobsAsync("work", "w"));
            await second.CompleteJobAsync(job.Key);
            Assert.Equal(ProcessInstanceState.Completed, (await second.GetInstanceAsync(key))!.State);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Restore_IsSentInChunksOfAtMost4MiB()
    {
        var dir = Fake.NewTempDir();
        try
        {
            var log = Path.Combine(dir, "requests.log");
            var pad = new string('x', 10_000);
            var records = Enumerable.Range(1, 900)
                .Select(i => new JournalRecord(i, $"{{\"seq\":{i},\"now\":1767225600000,\"event\":{{\"Synthetic\":{{\"pad\":\"{pad}\"}}}}}}"))
                .ToList();
            long totalBytes = records.Sum(r => (long)Encoding.UTF8.GetByteCount(r.Json));
            Assert.True(totalBytes > 2 * BpmEngine.RestoreChunkBytes);

            await using var engine = await Fake.StartAsync(journal: new InMemoryJournal(records), env: Fake.Env(("FAKE_LOG", log)));
            Assert.Equal(900, engine.LastSeq);

            var restores = (await File.ReadAllLinesAsync(log)).Where(l => l.StartsWith("restore ", StringComparison.Ordinal)).ToList();
            Assert.Equal(3, restores.Count);
            Assert.Equal(900, restores.Sum(l => int.Parse(Field(l, "records"))));
            Assert.All(restores, l => Assert.True(int.Parse(Field(l, "frame")) <= BpmEngine.RestoreChunkBytes + 64 * 1024));
            Assert.Equal(new[] { "false", "false", "true" }, restores.Select(l => Field(l, "final")));

            // The restored engine keeps numbering from the journal.
            await engine.DeployAsync(JobProcess);
            Assert.True(engine.LastSeq > 900);
        }
        finally
        {
            Directory.Delete(dir, true);
        }

        static string Field(string line, string name) =>
            line.Split(' ').Single(p => p.StartsWith(name + "=", StringComparison.Ordinal))[(name.Length + 1)..];
    }

    [Fact]
    public async Task Restore_ASingleRecordLargerThanAChunk_IsSentAlone()
    {
        var dir = Fake.NewTempDir();
        try
        {
            var log = Path.Combine(dir, "requests.log");
            var big = new string('y', BpmEngine.RestoreChunkBytes + 10);
            var records = new List<JournalRecord>
            {
                new(1, "{\"seq\":1,\"now\":0,\"event\":{\"Small\":{}}}"),
                new(2, $"{{\"seq\":2,\"now\":0,\"event\":{{\"Big\":{{\"pad\":\"{big}\"}}}}}}"),
                new(3, "{\"seq\":3,\"now\":0,\"event\":{\"Small\":{}}}")
            };
            await using var engine = await Fake.StartAsync(journal: new InMemoryJournal(records), env: Fake.Env(("FAKE_LOG", log)));
            Assert.Equal(3, engine.LastSeq);
            var restores = (await File.ReadAllLinesAsync(log)).Where(l => l.StartsWith("restore ", StringComparison.Ordinal)).ToList();
            Assert.Equal(new[] { "records=1", "records=1", "records=1" }, restores.Select(l => l.Split(' ')[2]));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Restore_EmptyJournal_SendsNoRestore()
    {
        var dir = Fake.NewTempDir();
        try
        {
            var log = Path.Combine(dir, "requests.log");
            await using var engine = await Fake.StartAsync(env: Fake.Env(("FAKE_LOG", log)));
            await engine.GetStatsAsync();
            var ops = (await File.ReadAllLinesAsync(log)).Select(l => l.Split(' ')[0]).ToList();
            Assert.Equal(new[] { "hello", "stats" }, ops);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Restore_RejectedByTheWorker_IsJournalFailure()
    {
        var journal = new InMemoryJournal(new[] { new JournalRecord(1, "{\"seq\":1,\"now\":0,\"event\":{\"X\":{}}}") });
        var ex = await Assert.ThrowsAsync<BpmEngineException>(() =>
            Fake.StartAsync(journal: journal, env: Fake.Env(("FAKE_RESTORE_REJECT", "1"))));
        Assert.Equal(BpmEngineErrorCode.JournalFailure, ex.ErrorCode);
        Assert.Contains("INVALID_ARGUMENT", ex.Message);
    }

    [Fact]
    public async Task Restore_NonContiguousJournal_IsJournalFailure()
    {
        var journal = new InMemoryJournal(new[] { new JournalRecord(2, "{\"seq\":2,\"now\":0,\"event\":{\"X\":{}}}") });
        var ex = await Assert.ThrowsAsync<BpmEngineException>(() => Fake.StartAsync(journal: journal));
        Assert.Equal(BpmEngineErrorCode.JournalFailure, ex.ErrorCode);
    }

    [Fact]
    public async Task Restore_UnreadableJournal_IsJournalFailure()
    {
        var journal = new TestJournal { FailRead = new UnauthorizedAccessException("no access") };
        var ex = await Assert.ThrowsAsync<BpmEngineException>(() => Fake.StartAsync(journal: journal));
        Assert.Equal(BpmEngineErrorCode.JournalFailure, ex.ErrorCode);
        Assert.IsType<UnauthorizedAccessException>(ex.InnerException);
    }

    [Fact]
    public async Task Restore_JournalYieldingNull_IsJournalFailure()
    {
        var ex = await Assert.ThrowsAsync<BpmEngineException>(() => Fake.StartAsync(journal: new NullRecordJournal()));
        Assert.Equal(BpmEngineErrorCode.JournalFailure, ex.ErrorCode);
    }

    [Fact]
    public async Task Restore_WorkerCrashDuringRestore_FailsTheStart()
    {
        var journal = new InMemoryJournal(new[] { new JournalRecord(1, "{\"seq\":1,\"now\":0,\"event\":{\"X\":{}}}") });
        var ex = await Assert.ThrowsAsync<BpmEngineException>(() =>
            Fake.StartAsync(journal: journal, env: Fake.Env(("FAKE_CRASH_ON_REQUEST", "2"))));
        Assert.Equal(BpmEngineErrorCode.WorkerCrashed, ex.ErrorCode);
        Assert.Contains("crashing on request 2", ex.WorkerStderr);
    }

    [Fact]
    public async Task Restore_Canceled_FailsTheStartWithOperationCanceled()
    {
        var journal = new InMemoryJournal(new[] { new JournalRecord(1, "{\"seq\":1,\"now\":0,\"event\":{\"X\":{}}}") });
        using var cts = new CancellationTokenSource();
        var options = Fake.Options(journal: new CancelingJournal(journal, cts));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BpmEngine.StartAsync(options, cts.Token));
    }

    private sealed class NullRecordJournal : IJournal
    {
        public async IAsyncEnumerable<JournalRecord> ReadAllAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return null!;
        }

        public Task AppendAsync(IReadOnlyList<JournalRecord> records, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    /// <summary>Cancels the token while the journal is being read.</summary>
    private sealed class CancelingJournal(IJournal inner, CancellationTokenSource cts) : IJournal
    {
        public async IAsyncEnumerable<JournalRecord> ReadAllAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cts.Cancel();
            await foreach (var r in inner.ReadAllAsync(cancellationToken))
                yield return r;
        }

        public Task AppendAsync(IReadOnlyList<JournalRecord> records, CancellationToken cancellationToken = default) =>
            inner.AppendAsync(records, cancellationToken);
    }
}
