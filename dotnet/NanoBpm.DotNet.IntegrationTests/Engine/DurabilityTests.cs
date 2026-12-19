using NanoBpm.DotNet.IntegrationTests.Support;

namespace NanoBpm.DotNet.IntegrationTests.Engine;

/// <summary>
/// Persistence through a <see cref="FileJournal"/>: an application stops in the middle of a process
/// and a new engine, started on the same journal file, carries on as if nothing had happened.
/// </summary>
public sealed class DurabilityTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "nanobpm-it-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    private static readonly object SignatureRequest = new
    {
        documentName = "Employment contract.pdf",
        requesterId = "hr.office",
        signerId = "mario.rossi",
    };

    [WorkerFact]
    public async Task Document_signing_survives_an_application_restart()
    {
        var journalPath = Path.Combine(_folder, "data", "engine.journal");
        long request;
        long lastSeq;
        InstanceHistory beforeRestart;

        // First run of the application: the document is prepared and approved, then the app stops.
        await using (var engine = await UseCaseEngine.StartWithAsync("document-signing", journal: new FileJournal(journalPath)))
        {
            request = (await engine.CreateInstanceAsync("document-signing", SignatureRequest)).Key;
            await engine.CompleteJobOfAsync("prepare-document", request, new { documentId = "DOC-2026-0042" });
            var review = await engine.SingleUserTaskAsync(request, "ReviewDocument");
            await engine.CompleteUserTaskAsync(review.Key, new { approved = true, reviewComment = "Looks good" });
            beforeRestart = await engine.GetHistoryAsync(request);
            lastSeq = engine.LastSeq;
        }
        Assert.True(File.Exists(journalPath));

        // Second run: a new engine (and a new worker process) restores everything from the file.
        await using (var engine = await UseCaseEngine.StartAsync(journal: new FileJournal(journalPath)))
        {
            Assert.Equal(lastSeq, engine.LastSeq);
            AssertSameHistory(beforeRestart, await engine.GetHistoryAsync(request));
            var instance = await engine.GetInstanceAsync(request);
            Assert.Equal("Looks good", instance!.GetVariable<string>("reviewComment"));

            var signing = Assert.Single(await engine.GetUserTasksAsync(new UserTaskQuery { Assignee = "mario.rossi" }));
            await engine.CompleteUserTaskAsync(signing.Key, new { signedAt = "2026-12-19T10:15:00Z" });
            var seal = await engine.CompleteJobOfAsync("seal-document", request, new { @sealed = true });
            Assert.Equal("DOC-2026-0042", seal.GetVariable<string>("documentId"));
            Assert.Equal("qualified-timestamp", seal.CustomHeaders["sealProfile"]);

            var history = await ProcessAssert.CompletedAtAsync(engine, request, "DocumentSigned");

            // Same result as an uninterrupted run.
            var reference = await RunWithoutRestartAsync();
            AssertSameHistory(reference, history);

            // The deployment survived too: new requests start without redeploying, with fresh keys.
            var next = await engine.CreateInstanceAsync("document-signing", SignatureRequest);
            Assert.True(next.Key > request);
            lastSeq = engine.LastSeq;
        }

        // Third run: the completed instance and the new one are both still there.
        await using (var engine = await UseCaseEngine.StartAsync(journal: new FileJournal(journalPath)))
        {
            Assert.Equal(lastSeq, engine.LastSeq);
            Assert.Equal(ProcessInstanceState.Completed, (await engine.GetInstanceAsync(request))!.State);
            Assert.Equal(2, (await engine.GetSnapshotAsync()).Instances.Count);
        }
    }

    [WorkerFact]
    public async Task Timers_armed_before_a_restart_fire_after_it()
    {
        var journalPath = Path.Combine(_folder, "deadline.journal");
        var clock = UseCaseEngine.NewClock();
        long request;

        await using (var engine = await UseCaseEngine.StartWithAsync("signing-deadline", clock, new FileJournal(journalPath)))
        {
            request = (await engine.CreateInstanceAsync("signing-deadline", new { documentId = "DOC-9", signerId = "anna.bianchi", signerEmail = "anna@example.com" })).Key;
            Assert.Equal(2, (await engine.TimersOfAsync(request)).Count);
        }

        clock.Advance(TimeSpan.FromDays(1)); // the application was down for a day
        await using (var engine = await UseCaseEngine.StartAsync(clock, new FileJournal(journalPath)))
        {
            await engine.TickAsync();
            await ProcessAssert.ActiveAsync(engine, request, "SignDocument", "SendReminder");
            var reminder = await engine.CompleteJobOfAsync("send-reminder", request, new { remindersSent = 1 });
            Assert.Equal("anna@example.com", reminder.GetVariable<string>("signerEmail"));
        }
    }

    private static async Task<InstanceHistory> RunWithoutRestartAsync()
    {
        await using var engine = await UseCaseEngine.StartWithAsync("document-signing");
        var request = (await engine.CreateInstanceAsync("document-signing", SignatureRequest)).Key;
        await engine.CompleteJobOfAsync("prepare-document", request, new { documentId = "DOC-2026-0042" });
        await engine.CompleteUserTaskAsync((await engine.SingleUserTaskAsync(request, "ReviewDocument")).Key, new { approved = true, reviewComment = "Looks good" });
        await engine.CompleteUserTaskAsync((await engine.SingleUserTaskAsync(request, "SignDocument")).Key, new { signedAt = "2026-12-19T10:15:00Z" });
        await engine.CompleteJobOfAsync("seal-document", request, new { @sealed = true });
        return await engine.GetHistoryAsync(request);
    }

    internal static void AssertSameHistory(InstanceHistory expected, InstanceHistory actual)
    {
        Assert.Equal(expected.CompletedElementIds, actual.CompletedElementIds);
        Assert.Equal(expected.ActiveElementIds, actual.ActiveElementIds);
        Assert.Equal(expected.IncidentElementIds, actual.IncidentElementIds);
        Assert.Equal(expected.TakenSequenceFlows.Select(f => (f.Id, f.From, f.To)), actual.TakenSequenceFlows.Select(f => (f.Id, f.From, f.To)));
    }
}
