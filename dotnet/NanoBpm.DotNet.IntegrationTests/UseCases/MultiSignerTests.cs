using System.Text.Json;
using NanoBpm.DotNet.IntegrationTests.Support;

namespace NanoBpm.DotNet.IntegrationTests.UseCases;

/// <summary>
/// Use case 5, multiple signers: a parallel multi-instance user task gives every party of the
/// envelope their own signing task; the seal job receives the signatures in the order of the list.
/// </summary>
public sealed class MultiSignerTests
{
    private const string UseCase = "multi-signer";

    private sealed record Signature(string signer, string signedAt);

    [WorkerFact]
    public async Task Three_signers_sign_in_parallel()
    {
        await using var engine = await UseCaseEngine.StartWithAsync(UseCase);
        ActivatedJob? sealing = null;
        await using var preparer = engine.Serve("prepare-document", _ => null);
        await using var sealer = engine.Serve("seal-document", job =>
        {
            sealing = job;
            return null;
        });

        string[] signers = ["alice", "bob", "carol"];
        var envelope = await engine.CreateInstanceAsync(UseCase, new { documentId = "DOC-5", signers });

        var tasks = await engine.WaitForUserTasksAsync(new UserTaskQuery { InstanceKey = envelope.Key, ElementId = "SignDocument" }, 3);
        Assert.Equal(signers, tasks.Select(t => t.Assignee).OrderBy(a => a, StringComparer.Ordinal));

        // Everyone signs from their own inbox, in any order.
        await SignAsAsync(engine, "carol", "2026-12-19T10:00:00Z");
        await SignAsAsync(engine, "alice", "2026-12-19T10:01:00Z");

        var pending = await engine.SingleUserTaskAsync(envelope.Key, "SignDocument");
        Assert.Equal("bob", pending.Assignee);
        var waiting = await TraceWriter.CaptureAsync(engine, envelope.Key, UseCase, "waiting-for-bob", "Two of three signed");
        Assert.Equal(new[] { "SignDocument" }, waiting.ActiveElementIds);
        ProcessAssert.CompletedTimes(waiting, "SignDocument", 2);

        await SignAsAsync(engine, "bob", "2026-12-19T11:00:00Z");
        await engine.WaitForCompletionAsync(envelope.Key, EngineTestExtensions.PatienceLimit);

        Assert.NotNull(sealing);
        var signatures = sealing.GetVariable<Signature[]>("signatures")!;
        Assert.Equal(signers, signatures.Select(s => s.signer)); // outputCollection keeps the input order
        Assert.Equal("2026-12-19T11:00:00Z", signatures.Single(s => s.signer == "bob").signedAt);
        Assert.Equal("2026-12-19T10:00:00Z", signatures.Single(s => s.signer == "carol").signedAt);

        var history = await ProcessAssert.CompletedAtAsync(engine, envelope.Key, "AllSigned");
        ProcessAssert.CompletedTimes(history, "SignDocument", 4); // three signers + the multi-instance body
        await TraceWriter.CaptureAsync(engine, envelope.Key, UseCase, "all-sign", "Three signers sign in parallel");
    }

    [WorkerFact]
    public async Task Empty_signers_list_skips_signing()
    {
        await using var engine = await UseCaseEngine.StartWithAsync(UseCase);
        ActivatedJob? sealing = null;
        await using var preparer = engine.Serve("prepare-document", _ => null);
        await using var sealer = engine.Serve("seal-document", job =>
        {
            sealing = job;
            return null;
        });

        var envelope = await engine.CreateInstanceAsync(UseCase, new { documentId = "DOC-6", signers = Array.Empty<string>() });
        await engine.WaitForCompletionAsync(envelope.Key, EngineTestExtensions.PatienceLimit);

        Assert.Equal(1, preparer.Completed);
        Assert.NotNull(sealing);
        Assert.Empty(sealing.GetVariable<JsonElement[]>("signatures") ?? []);
        var history = await ProcessAssert.CompletedAtAsync(engine, envelope.Key, "AllSigned");
        Assert.True(history.CompletedElementIds.Count(id => id == "SignDocument") <= 1, "at most the empty multi-instance body");
        await TraceWriter.CaptureAsync(engine, envelope.Key, UseCase, "no-signers", "Empty signers list skips signing");
    }

    [WorkerFact]
    public async Task The_envelope_is_withdrawn_while_signatures_are_pending()
    {
        await using var engine = await UseCaseEngine.StartWithAsync(UseCase);
        await using var preparer = engine.Serve("prepare-document", _ => null);

        var envelope = await engine.CreateInstanceAsync(UseCase, new { documentId = "DOC-7", signers = new[] { "alice", "bob" } });
        await engine.WaitForUserTasksAsync(new UserTaskQuery { InstanceKey = envelope.Key }, 2);
        await SignAsAsync(engine, "alice", "2026-12-19T10:00:00Z");

        await engine.CancelInstanceAsync(envelope.Key);

        var withdrawn = await engine.GetInstanceAsync(envelope.Key);
        Assert.Equal(ProcessInstanceState.Canceled, withdrawn!.State);
        Assert.True(withdrawn.IsEnded);
        Assert.Empty(await engine.GetUserTasksAsync(new UserTaskQuery { Assignee = "bob" }));
        var history = await engine.GetHistoryAsync(envelope.Key);
        Assert.Empty(history.ActiveElementIds);
        ProcessAssert.NeverCompleted(history, "AllSigned");
        // WaitForCompletionAsync returns as soon as the instance has ended, canceled ones included.
        var ended = await engine.WaitForCompletionAsync(envelope.Key, TimeSpan.FromSeconds(1));
        Assert.Equal(ProcessInstanceState.Canceled, ended.State);
    }

    private static async Task SignAsAsync(BpmEngine engine, string signer, string signedAt)
    {
        var task = Assert.Single(await engine.GetUserTasksAsync(new UserTaskQuery { Assignee = signer, ElementId = "SignDocument" }));
        await engine.CompleteUserTaskAsync(task.Key, new { signedAt });
    }
}
