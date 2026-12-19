using NanoBpm.DotNet.IntegrationTests.Support;

namespace NanoBpm.DotNet.IntegrationTests.UseCases;

/// <summary>
/// Use case 2, parallel approval: legal and finance review a supplier contract at the same time;
/// it is archived only when both approve.
/// </summary>
public sealed class ParallelApprovalTests
{
    private const string UseCase = "parallel-approval";

    private static readonly object Contract = new { contractId = "CTR-7781", amount = 25000 };

    /// <summary>Submits the contract and waits for both department tasks.</summary>
    private static async Task<(ProcessInstance Contract, UserTask Legal, UserTask Finance)> SubmitAsync(BpmEngine engine)
    {
        var contract = await engine.CreateInstanceAsync(UseCase, Contract);
        await ProcessAssert.ActiveAsync(engine, contract.Key, "LegalApproval", "FinanceApproval");
        var legal = Assert.Single(await engine.GetUserTasksAsync(new UserTaskQuery { CandidateGroup = "legal" }));
        var finance = Assert.Single(await engine.GetUserTasksAsync(new UserTaskQuery { CandidateGroup = "finance" }));
        Assert.Equal("LegalApproval", legal.ElementId);
        Assert.Equal("FinanceApproval", finance.ElementId);
        return (contract, legal, finance);
    }

    [WorkerFact]
    public async Task Both_departments_approve()
    {
        await using var engine = await UseCaseEngine.StartWithAsync(UseCase);
        ActivatedJob? archiving = null;
        await using var archiver = engine.Serve("archive-contract", job =>
        {
            archiving = job;
            return new { archiveId = "ARC-1" };
        });

        var (contract, legal, finance) = await SubmitAsync(engine);
        await engine.CompleteUserTaskAsync(finance.Key, new { financeApproved = true });

        // The join holds the finance token: the snapshot lists it as active, the history does not
        // (the join is not activated until both tokens arrive).
        await ProcessAssert.ActiveAsync(engine, contract.Key, "LegalApproval", "JoinApprovals");
        var waiting = await TraceWriter.CaptureAsync(engine, contract.Key, UseCase, "waiting-for-legal", "Finance approved, waiting for legal");
        Assert.Equal(new[] { "LegalApproval" }, waiting.ActiveElementIds);
        Assert.Equal(new[] { "ContractSubmitted", "SplitApprovals", "FinanceApproval" }, waiting.CompletedElementIds);
        ProcessAssert.FlowTaken(waiting, "Flow_FinanceApproval_JoinApprovals");

        await engine.CompleteUserTaskAsync(legal.Key, new { legalApproved = true });
        var done = await engine.WaitForCompletionAsync(contract.Key, EngineTestExtensions.PatienceLimit);

        Assert.NotNull(archiving);
        Assert.True(archiving.GetVariable<bool>("legalApproved"));
        Assert.True(archiving.GetVariable<bool>("financeApproved"));
        Assert.Equal("CTR-7781", archiving.GetVariable<string>("contractId"));
        Assert.Equal("ARC-1", done.GetVariable<string>("archiveId"));

        var history = await ProcessAssert.CompletedAtAsync(engine, contract.Key, "ContractArchived");
        ProcessAssert.CompletedTimes(history, "JoinApprovals", 1);
        ProcessAssert.FlowTaken(history, "Flow_BothApproved");
        ProcessAssert.NeverCompleted(history, "ReturnContract");
        await TraceWriter.CaptureAsync(engine, contract.Key, UseCase, "both-approved", "Both departments approve");
    }

    [WorkerFact]
    public async Task Finance_rejects_the_contract()
    {
        await using var engine = await UseCaseEngine.StartWithAsync(UseCase);
        await using var archiver = engine.Serve("archive-contract", _ => new { archiveId = "never" });
        await using var notifier = engine.Serve("notify-rejection", _ => null);

        var (contract, legal, finance) = await SubmitAsync(engine);
        await engine.CompleteUserTaskAsync(legal.Key, new { legalApproved = true });
        await engine.CompleteUserTaskAsync(finance.Key, new { financeApproved = false });

        await engine.WaitForCompletionAsync(contract.Key, EngineTestExtensions.PatienceLimit);
        Assert.Equal(0, archiver.Completed);
        Assert.Equal(1, notifier.Completed);

        var history = await ProcessAssert.CompletedAtAsync(engine, contract.Key, "ContractReturned");
        ProcessAssert.NeverCompleted(history, "ArchiveContract");
        ProcessAssert.FlowTaken(history, "Flow_NotApproved");
        await TraceWriter.CaptureAsync(engine, contract.Key, UseCase, "finance-rejects", "Finance rejects the contract");
    }

    [WorkerFact]
    public async Task Legal_rejects_after_finance_approved()
    {
        await using var engine = await UseCaseEngine.StartWithAsync(UseCase);
        await using var notifier = engine.Serve("notify-rejection", _ => null);

        var (contract, legal, finance) = await SubmitAsync(engine);
        await engine.CompleteUserTaskAsync(finance.Key, new { financeApproved = true });
        await engine.CompleteUserTaskAsync(legal.Key, new { legalApproved = false });

        var done = await engine.WaitForCompletionAsync(contract.Key, EngineTestExtensions.PatienceLimit);
        Assert.False(done.GetVariable<bool>("legalApproved"));
        var history = await ProcessAssert.CompletedAtAsync(engine, contract.Key, "ContractReturned");
        ProcessAssert.NeverCompleted(history, "ArchiveContract");
    }
}
