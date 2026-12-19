using System.Diagnostics;
using NanoBpm.DotNet.IntegrationTests.Support;

namespace NanoBpm.DotNet.IntegrationTests.Engine;

/// <summary>
/// The worker process is killed in the middle of a process. The library notices, starts a new
/// worker restored from the journal and nothing committed is lost.
/// </summary>
public sealed class CrashRecoveryTests
{
    private static readonly object SignatureRequest = new
    {
        documentName = "Employment contract.pdf",
        requesterId = "hr.office",
        signerId = "mario.rossi",
    };

    [WorkerFact]
    public async Task A_killed_worker_is_replaced_and_the_process_completes()
    {
        var journal = new InMemoryJournal();
        await using var engine = await UseCaseEngine.StartWithAsync("document-signing", journal: journal);
        var request = (await engine.CreateInstanceAsync("document-signing", SignatureRequest)).Key;
        await engine.CompleteJobOfAsync("prepare-document", request, new { documentId = "DOC-2026-0042" });
        var before = await engine.GetHistoryAsync(request);
        var committed = engine.LastSeq;

        var crashedPid = KillWorker(engine);

        // The next call either finds the worker dead and replaces it first, or is the one that
        // discovers the crash (WorkerCrashed); then the call after it runs on a restored worker.
        var instance = await AfterCrashAsync(() => engine.GetInstanceAsync(request));
        Assert.Equal(1, engine.RestartCount);
        Assert.NotNull(engine.WorkerProcessId);
        Assert.NotEqual(crashedPid, engine.WorkerProcessId);
        Assert.Equal(committed, engine.LastSeq);
        Assert.Equal(ProcessInstanceState.Active, instance!.State);
        Assert.Equal("DOC-2026-0042", instance.GetVariable<string>("documentId"));
        DurabilityTests.AssertSameHistory(before, await engine.GetHistoryAsync(request));

        var review = await engine.SingleUserTaskAsync(request, "ReviewDocument");
        await engine.CompleteUserTaskAsync(review.Key, new { approved = true, reviewComment = "Looks good" });
        await engine.CompleteUserTaskAsync((await engine.SingleUserTaskAsync(request, "SignDocument")).Key, new { signedAt = "2026-12-19T10:15:00Z" });
        await engine.CompleteJobOfAsync("seal-document", request, new { @sealed = true });

        var history = await ProcessAssert.CompletedAtAsync(engine, request, "DocumentSigned");
        ProcessAssert.Path(history, "RequestReceived", "PrepareDocument", "ReviewDocument", "ApprovedGateway", "SignDocument", "SealDocument", "DocumentSigned");
        Assert.Equal(engine.LastSeq, journal.Records[^1].Seq);
    }

    [WorkerFact]
    public async Task A_job_activated_before_the_crash_can_be_completed_after_it()
    {
        await using var engine = await UseCaseEngine.StartWithAsync("document-signing");
        var request = (await engine.CreateInstanceAsync("document-signing", SignatureRequest)).Key;
        var job = await engine.ActivateSingleJobAsync("prepare-document", request);

        KillWorker(engine);

        // The activation was journaled: the restored worker knows the job and accepts its completion.
        await AfterCrashAsync(async () =>
        {
            await engine.CompleteJobAsync(job.Key, new { documentId = "DOC-2026-0042" });
            return true;
        });
        var review = await engine.SingleUserTaskAsync(request, "ReviewDocument");
        Assert.Equal(1, engine.RestartCount);
        Assert.Equal("DOC-2026-0042", (await engine.GetInstanceAsync(request))!.GetVariable<string>("documentId"));
        Assert.Equal(request, review.InstanceKey);
    }

    [WorkerFact]
    public async Task Job_workers_keep_running_across_a_crash()
    {
        await using var engine = await UseCaseEngine.StartWithAsync("certificate-validation");
        await using var validator = engine.Serve("validate-certificate", _ => new { certificateValid = true });
        await using var registry = engine.Serve("register-certificate", _ => null);

        var first = await engine.CreateInstanceAsync("certificate-validation", new { holderId = "giulia.neri", certificateSerial = "01" });
        await engine.WaitUntilEndedAsync(first.Key);

        KillWorker(engine);

        // The job workers' polls may hit the dead worker: they log, wait a poll interval and go on.
        var second = await AfterCrashAsync(() => engine.CreateInstanceAsync("certificate-validation", new { holderId = "giulia.neri", certificateSerial = "02" }));
        var ended = await engine.WaitUntilEndedAsync(second.Key);
        Assert.Equal(ProcessInstanceState.Completed, ended.State);
        Assert.Equal(ProcessInstanceState.Completed, (await engine.GetInstanceAsync(first.Key))!.State);
        Assert.Equal(1, engine.RestartCount);
        Assert.Equal(2, validator.Completed);
        Assert.Equal(2, registry.Completed);
    }

    /// <summary>Kills the worker process (as the OS would on a crash) and returns its pid.</summary>
    private static int KillWorker(BpmEngine engine)
    {
        var pid = engine.WorkerProcessId ?? throw new InvalidOperationException("No worker is running.");
        using var process = Process.GetProcessById(pid);
        process.Kill();
        process.WaitForExit(10_000);
        return pid;
    }

    /// <summary>Runs a call after a crash, retrying once when that call is the one that discovers it.</summary>
    private static async Task<T> AfterCrashAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (BpmEngineException ex) when (ex.ErrorCode == BpmEngineErrorCode.WorkerCrashed)
        {
            return await call();
        }
    }
}
