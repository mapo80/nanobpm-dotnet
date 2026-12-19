using NanoBpm.DotNet.IntegrationTests.Support;

namespace NanoBpm.DotNet.IntegrationTests.UseCases;

/// <summary>
/// Use case 6, certificate validation: an invalid certificate is a business error (BPMN error
/// boundary, the holder uploads a new one and validation runs again); a technical failure is
/// retried by the job worker and ends in an incident that an operator resolves.
/// </summary>
public sealed class CertificateValidationTests
{
    private const string UseCase = "certificate-validation";

    private static readonly object Submission = new { holderId = "giulia.neri", certificateSerial = "0A:1B:2C" };

    [WorkerFact]
    public async Task Valid_certificate()
    {
        await using var engine = await UseCaseEngine.StartWithAsync(UseCase);
        await using var validator = engine.Serve("validate-certificate", _ => new { certificateValid = true, issuer = "Example Qualified CA" });
        await using var registry = engine.Serve("register-certificate", _ => null);

        var submission = await engine.CreateInstanceAsync(UseCase, Submission);
        var done = await engine.WaitForCompletionAsync(submission.Key, EngineTestExtensions.PatienceLimit);
        Assert.Equal("Example Qualified CA", done.GetVariable<string>("issuer"));

        var history = await ProcessAssert.CompletedAtAsync(engine, submission.Key, "CertificateRegistered");
        ProcessAssert.Path(history, "CertificateSubmitted", "MergeAttempts", "ValidateCertificate", "RegisterCertificate", "CertificateRegistered");
        ProcessAssert.NeverCompleted(history, "UploadNewCertificate");
        await TraceWriter.CaptureAsync(engine, submission.Key, UseCase, "valid", "Valid certificate");
    }

    [WorkerFact]
    public async Task Invalid_certificate_replaced_by_the_holder()
    {
        await using var engine = await UseCaseEngine.StartWithAsync(UseCase);
        var validated = new List<string>();
        // The validation service: an expired certificate is a business outcome, reported as a BPMN error.
        await using var validator = engine.Serve("validate-certificate", job =>
        {
            var serial = job.GetVariable<string>("certificateSerial")!;
            lock (validated)
                validated.Add(serial);
            if (serial == "0A:1B:2C")
                throw new BpmnErrorException("INVALID_CERTIFICATE", "Certificate expired on 2026-01-31", new { rejectionReason = "EXPIRED" });
            return new { certificateValid = true };
        });
        await using var registry = engine.Serve("register-certificate", _ => null);

        var submission = await engine.CreateInstanceAsync(UseCase, Submission);

        var upload = await engine.WaitForUserTaskAsync(new UserTaskQuery { Assignee = "giulia.neri", InstanceKey = submission.Key });
        Assert.Equal("UploadNewCertificate", upload.ElementId);
        Assert.Equal("EXPIRED", (await engine.GetInstanceAsync(submission.Key))!.GetVariable<string>("rejectionReason"));
        Assert.Equal(1, validator.Errored);

        await engine.CompleteUserTaskAsync(upload.Key, new { certificateSerial = "0A:1B:2D" });
        var done = await engine.WaitForCompletionAsync(submission.Key, EngineTestExtensions.PatienceLimit);

        Assert.Equal(new[] { "0A:1B:2C", "0A:1B:2D" }, validated);
        Assert.True(done.GetVariable<bool>("certificateValid"));
        var history = await ProcessAssert.CompletedAtAsync(engine, submission.Key, "CertificateRegistered");
        ProcessAssert.CompletedTimes(history, "MergeAttempts", 2);
        ProcessAssert.CompletedTimes(history, "ValidateCertificate", 1); // the first attempt was interrupted by the error
        ProcessAssert.CompletedTimes(history, "InvalidCertificate", 1);
        ProcessAssert.FlowTaken(history, "Flow_RetryValidation");
        await TraceWriter.CaptureAsync(engine, submission.Key, UseCase, "invalid-then-replaced", "Invalid certificate replaced by the holder");
    }

    [WorkerFact]
    public async Task Technical_failure_raises_an_incident_resolved_by_an_operator()
    {
        await using var engine = await UseCaseEngine.StartWithAsync(UseCase);
        var submission = await engine.CreateInstanceAsync(UseCase, Submission);

        // The revocation service is down: every attempt fails and the worker reports the failure
        // with one retry less (3 -> 2 -> 1 -> 0). The last failure raises an incident.
        var brokenValidator = engine.Serve("validate-certificate",
            (Func<ActivatedJob, object?>)(_ => throw new HttpRequestException("OCSP responder unreachable")));
        var incident = await engine.WaitForIncidentAsync(submission.Key);
        await brokenValidator.StopAsync(); // the operations team takes the service down for the fix
        Assert.Equal(3, brokenValidator.Failed);

        Assert.Equal("ValidateCertificate", incident.ElementId);
        Assert.NotNull(incident.JobKey);
        Assert.Contains("OCSP responder unreachable", incident.Message);
        var job = Assert.Single((await engine.GetSnapshotAsync()).Jobs, j => j.Key == incident.JobKey);
        Assert.Equal(0, job.Retries);
        Assert.Empty(await engine.ActivateJobsOfAsync("validate-certificate", submission.Key)); // no retries left
        var open = await TraceWriter.CaptureAsync(engine, submission.Key, UseCase, "incident-open", "Incident: the validation job ran out of retries");
        Assert.Equal(new[] { "ValidateCertificate" }, open.IncidentElementIds);

        // The operator fixes the cause, gives the job a retry back and resolves the incident.
        await engine.UpdateJobRetriesAsync(incident.JobKey.Value, 1);
        await engine.ResolveIncidentAsync(incident.Key);
        Assert.Empty(await engine.IncidentsOfAsync(submission.Key));
        Assert.Empty((await engine.GetHistoryAsync(submission.Key)).IncidentElementIds);

        await using var validator = engine.Serve("validate-certificate", _ => new { certificateValid = true });
        await using var registry = engine.Serve("register-certificate", _ => null);
        await engine.WaitForCompletionAsync(submission.Key, EngineTestExtensions.PatienceLimit);
        Assert.Equal(1, validator.Completed);

        var history = await ProcessAssert.CompletedAtAsync(engine, submission.Key, "CertificateRegistered");
        ProcessAssert.CompletedTimes(history, "ValidateCertificate", 1);
        await TraceWriter.CaptureAsync(engine, submission.Key, UseCase, "incident-resolved", "Technical failure raises an incident, resolved by an operator");
    }
}
