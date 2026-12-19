using System.Collections.Concurrent;
using NanoBpm.DotNet.IntegrationTests.Support;

namespace NanoBpm.DotNet.IntegrationTests.UseCases;

/// <summary>
/// Use case 1, document signing (docs/use-cases.md): HR uploads a contract, the platform prepares it,
/// a reviewer approves or rejects it, the employee signs and the platform seals it. The platform's
/// services are job workers; reviewers and signers work from their user-task inboxes.
/// </summary>
public sealed class DocumentSigningTests
{
    private const string UseCase = "document-signing";

    private static readonly object SignatureRequest = new
    {
        documentName = "Employment contract.pdf",
        requesterId = "hr.office",
        signerId = "mario.rossi",
    };

    [WorkerFact]
    public async Task Approved_signed_and_sealed()
    {
        await using var engine = await UseCaseEngine.StartWithAsync(UseCase);
        var jobs = new ConcurrentDictionary<string, ActivatedJob>();
        await using var preparer = engine.Serve("prepare-document", job =>
        {
            jobs["prepare"] = job;
            return new { documentId = "DOC-2026-0042" };
        });
        await using var sealer = engine.Serve("seal-document", job =>
        {
            jobs["seal"] = job;
            return new { @sealed = true };
        });

        var request = await engine.CreateInstanceAsync(UseCase, SignatureRequest);

        // A reviewer picks the document from the reviewers' inbox and approves it.
        var review = await engine.WaitForUserTaskAsync(new UserTaskQuery { CandidateGroup = "reviewers", InstanceKey = request.Key });
        Assert.Equal("ReviewDocument", review.ElementId);
        Assert.Contains("reviewers", review.CandidateGroups);
        Assert.Null(review.Assignee);
        await engine.CompleteUserTaskAsync(review.Key, new { approved = true, reviewComment = "Looks good" });

        // The employee finds the signing task in their own inbox (assignee = signerId) and signs.
        var signing = await engine.WaitForUserTaskAsync(new UserTaskQuery { Assignee = "mario.rossi", InstanceKey = request.Key });
        Assert.Equal("SignDocument", signing.ElementId);
        await engine.CompleteUserTaskAsync(signing.Key, new { signedAt = "2026-12-19T10:15:00Z" });

        var done = await engine.WaitForCompletionAsync(request.Key, EngineTestExtensions.PatienceLimit);
        Assert.Equal(ProcessInstanceState.Completed, done.State);

        Assert.Equal("Employment contract.pdf", jobs["prepare"].GetVariable<string>("documentName"));
        var seal = jobs["seal"];
        Assert.Equal("qualified-timestamp", seal.CustomHeaders["sealProfile"]);
        Assert.Equal("DOC-2026-0042", seal.GetVariable<string>("documentId"));
        Assert.Equal("2026-12-19T10:15:00Z", seal.GetVariable<string>("signedAt"));
        Assert.True(done.GetVariable<bool>("sealed"));
        Assert.Equal("Looks good", done.GetVariable<string>("reviewComment"));

        var history = await ProcessAssert.CompletedAtAsync(engine, request.Key, "DocumentSigned");
        ProcessAssert.Path(history, "RequestReceived", "PrepareDocument", "ReviewDocument", "ApprovedGateway", "SignDocument", "SealDocument", "DocumentSigned");
        ProcessAssert.NeverCompleted(history, "NotifyRejection");
        ProcessAssert.FlowTaken(history, "Flow_Approved");
        await TraceWriter.CaptureAsync(engine, request.Key, UseCase, "approved", "Approved, signed and sealed");
    }

    [WorkerFact]
    public async Task Rejected_by_the_reviewer()
    {
        await using var engine = await UseCaseEngine.StartWithAsync(UseCase);
        ActivatedJob? notification = null;
        await using var preparer = engine.Serve("prepare-document", _ => new { documentId = "DOC-2026-0042" });
        await using var notifier = engine.Serve("notify-rejection", job =>
        {
            notification = job;
            return null;
        });

        var request = await engine.CreateInstanceAsync(UseCase, SignatureRequest);
        var review = await engine.WaitForUserTaskAsync(new UserTaskQuery { CandidateGroup = "reviewers", InstanceKey = request.Key });
        await engine.CompleteUserTaskAsync(review.Key, new { approved = false, reviewComment = "Wrong salary" });

        await engine.WaitForCompletionAsync(request.Key, EngineTestExtensions.PatienceLimit);
        Assert.NotNull(notification);
        Assert.Equal("Wrong salary", notification.GetVariable<string>("reviewComment"));
        Assert.Equal("hr.office", notification.GetVariable<string>("requesterId"));

        var history = await ProcessAssert.CompletedAtAsync(engine, request.Key, "DocumentRejected");
        ProcessAssert.Path(history, "RequestReceived", "PrepareDocument", "ReviewDocument", "ApprovedGateway", "NotifyRejection", "DocumentRejected");
        ProcessAssert.NeverCompleted(history, "SignDocument");
        ProcessAssert.FlowTaken(history, "Flow_Rejected");
        ProcessAssert.FlowNotTaken(history, "Flow_Approved");
        Assert.Empty(await engine.GetUserTasksAsync(new UserTaskQuery { InstanceKey = request.Key }));
        await TraceWriter.CaptureAsync(engine, request.Key, UseCase, "rejected", "Rejected by the reviewer");
    }

    [WorkerFact]
    public async Task A_reviewer_claims_the_review_before_deciding()
    {
        await using var engine = await UseCaseEngine.StartWithAsync(UseCase);
        await using var preparer = engine.Serve("prepare-document", _ => new { documentId = "DOC-2026-0043" });
        await using var sealer = engine.Serve("seal-document", _ => new { @sealed = true });

        var request = await engine.CreateInstanceAsync(UseCase, SignatureRequest);
        var review = await engine.WaitForUserTaskAsync(new UserTaskQuery { CandidateGroup = "reviewers" });

        // Claiming moves the task from the group inbox to the reviewer's personal inbox.
        await engine.AssignUserTaskAsync(review.Key, "laura.review");
        var mine = Assert.Single(await engine.GetUserTasksAsync(new UserTaskQuery { Assignee = "laura.review" }));
        Assert.Equal(review.Key, mine.Key);
        Assert.Contains("reviewers", mine.CandidateGroups);

        // A colleague cannot take it over without an explicit override.
        await Assert.ThrowsAsync<BpmEngineException>(() => engine.AssignUserTaskAsync(review.Key, "marco.review"));
        Assert.Equal("laura.review", (await engine.SingleUserTaskAsync(request.Key, "ReviewDocument")).Assignee);

        // Released back to the group, claimed again by the colleague, who approves.
        await engine.UnassignUserTaskAsync(review.Key);
        Assert.Null((await engine.SingleUserTaskAsync(request.Key, "ReviewDocument")).Assignee);
        await engine.AssignUserTaskAsync(review.Key, "marco.review");
        await engine.CompleteUserTaskAsync(review.Key, new { approved = true, reviewComment = "Checked by Marco" });

        var signing = await engine.WaitForUserTaskAsync(new UserTaskQuery { Assignee = "mario.rossi" });
        await engine.CompleteUserTaskAsync(signing.Key, new { signedAt = "2026-12-19T11:00:00Z" });
        await engine.WaitForCompletionAsync(request.Key, EngineTestExtensions.PatienceLimit);
        await ProcessAssert.CompletedAtAsync(engine, request.Key, "DocumentSigned");
    }
}
