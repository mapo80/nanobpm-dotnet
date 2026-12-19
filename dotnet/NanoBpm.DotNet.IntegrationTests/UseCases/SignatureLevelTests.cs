using System.Text.Json;
using NanoBpm.DotNet.IntegrationTests.Support;

namespace NanoBpm.DotNet.IntegrationTests.UseCases;

/// <summary>
/// Use case 7, signature level: a DMN decision table, evaluated by a business rule task inside the
/// engine, decides whether a document needs a qualified or an advanced electronic signature.
/// </summary>
public sealed class SignatureLevelTests
{
    private const string UseCase = "signature-level";
    private const string Signer = "paolo.galli";

    /// <summary>Uploads a document, checks the level and the routed task, signs and seals it.</summary>
    private static async Task<InstanceHistory> SignAsync(BpmEngine engine, string documentType, decimal amount, string expectedLevel, string signingTask)
    {
        await using var sealer = engine.Serve("seal-document", _ => null);

        var document = await engine.CreateInstanceAsync(UseCase, new { signerId = Signer, documentType, amount });
        Assert.Equal(expectedLevel, document.GetVariable<string>("signatureLevel"));
        await ProcessAssert.ActiveAsync(engine, document.Key, signingTask);

        var task = Assert.Single(await engine.GetUserTasksAsync(new UserTaskQuery { Assignee = Signer }));
        Assert.Equal(signingTask, task.ElementId);
        await engine.CompleteUserTaskAsync(task.Key, new { signedAt = "2026-12-19T09:00:00Z" });

        await engine.WaitForCompletionAsync(document.Key, EngineTestExtensions.PatienceLimit);
        var history = await ProcessAssert.CompletedAtAsync(engine, document.Key, "DocumentSigned");
        ProcessAssert.Path(history, "DocumentUploaded", "DetermineSignatureLevel", "LevelGateway", signingTask, "MergeLevels", "SealDocument", "DocumentSigned");
        return history;
    }

    [WorkerFact]
    public async Task Large_contract_needs_a_qualified_signature()
    {
        await using var engine = await UseCaseEngine.StartWithAsync(UseCase);
        var history = await SignAsync(engine, "contract", 25000, "QUALIFIED", "SignWithQualifiedCertificate");
        ProcessAssert.NeverCompleted(history, "SignWithAdvancedSignature");
        ProcessAssert.FlowTaken(history, "Flow_Qualified");
        TraceWriter.Write(history, UseCase, "qualified", "Large contract needs a qualified signature");
    }

    [WorkerFact]
    public async Task Small_contract_needs_an_advanced_signature()
    {
        await using var engine = await UseCaseEngine.StartWithAsync(UseCase);
        var history = await SignAsync(engine, "contract", 900, "ADVANCED", "SignWithAdvancedSignature");
        ProcessAssert.NeverCompleted(history, "SignWithQualifiedCertificate");
        ProcessAssert.FlowTaken(history, "Flow_Advanced");
        TraceWriter.Write(history, UseCase, "advanced", "Small contract needs an advanced signature");
    }

    [WorkerFact]
    public async Task Notarial_deed_always_needs_a_qualified_signature()
    {
        await using var engine = await UseCaseEngine.StartWithAsync(UseCase);
        var history = await SignAsync(engine, "notarial-deed", 0, "QUALIFIED", "SignWithQualifiedCertificate");
        ProcessAssert.NeverCompleted(history, "SignWithAdvancedSignature");
        TraceWriter.Write(history, UseCase, "notarial-deed", "Notarial deed always needs a qualified signature");
    }

    [WorkerFact]
    public async Task Decision_not_deployed_raises_an_incident_then_resolved()
    {
        await using var engine = await UseCaseEngine.StartAsync();
        await engine.DeployUseCaseAsync(UseCase, withDecisions: false); // the operator forgot the DMN
        await using var sealer = engine.Serve("seal-document", _ => null);

        var document = await engine.CreateInstanceAsync(UseCase, new { signerId = Signer, documentType = "notarial-deed", amount = 0 });
        var incident = Assert.Single(await engine.IncidentsOfAsync(document.Key));
        Assert.Equal("DetermineSignatureLevel", incident.ElementId);
        Assert.Null(incident.JobKey); // evaluated inside the engine: there is no job
        var stuck = await TraceWriter.CaptureAsync(engine, document.Key, UseCase, "missing-decision-incident", "Incident: the decision is not deployed");
        Assert.Equal(new[] { "DetermineSignatureLevel" }, stuck.IncidentElementIds);

        // The operator deploys the decision and resolves the incident: the task is evaluated again.
        await engine.DeployFileAsync(UseCaseEngine.DmnPath(UseCase));
        await engine.ResolveIncidentAsync(incident.Key);
        Assert.Empty(await engine.IncidentsOfAsync(document.Key));
        var resumed = await engine.GetInstanceAsync(document.Key);
        Assert.Equal("QUALIFIED", resumed!.GetVariable<string>("signatureLevel"));

        var task = await engine.SingleUserTaskAsync(document.Key, "SignWithQualifiedCertificate");
        await engine.CompleteUserTaskAsync(task.Key);
        await engine.WaitForCompletionAsync(document.Key, EngineTestExtensions.PatienceLimit);
        var history = await ProcessAssert.CompletedAtAsync(engine, document.Key, "DocumentSigned");
        ProcessAssert.CompletedTimes(history, "DetermineSignatureLevel", 1);
        TraceWriter.Write(history, UseCase, "missing-decision", "Decision not deployed: incident, then resolved");
    }

    [WorkerFact]
    public async Task The_decision_table_can_be_evaluated_on_its_own()
    {
        await using var engine = await UseCaseEngine.StartWithAsync(UseCase);

        Assert.Equal("QUALIFIED", await LevelAsync(engine, "contract", 10000));
        Assert.Equal("ADVANCED", await LevelAsync(engine, "contract", 9999.99m));
        Assert.Equal("QUALIFIED", await LevelAsync(engine, "notarial-deed", 0));
        Assert.Equal("ADVANCED", await LevelAsync(engine, "invoice", 1000000));

        var deployment = await engine.DeployFileAsync(UseCaseEngine.DmnPath(UseCase)); // a new version of the rules
        Assert.Equal("signature-level", Assert.Single(deployment.Decisions).DecisionId);
    }

    private static async Task<string?> LevelAsync(BpmEngine engine, string documentType, decimal amount)
    {
        JsonElement output = await engine.EvaluateDecisionAsync("signature-level", new { documentType, amount });
        return output.ValueKind == JsonValueKind.Object ? output.GetProperty("signatureLevel").GetString() : output.GetString();
    }
}
