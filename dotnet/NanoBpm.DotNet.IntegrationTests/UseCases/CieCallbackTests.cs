using NanoBpm.DotNet.IntegrationTests.Support;

namespace NanoBpm.DotNet.IntegrationTests.UseCases;

/// <summary>
/// Use case 4, identity-card callback: the platform opens a session with an identity provider and
/// waits on an event-based gateway for the provider's callback (a message correlated by session id)
/// or a ten-minute timeout.
/// </summary>
public sealed class CieCallbackTests
{
    private const string UseCase = "cie-callback";

    /// <summary>Starts the signing and opens the identity session "sess-4711".</summary>
    private static async Task<ProcessInstance> OpenSessionAsync(BpmEngine engine)
    {
        var signing = await engine.CreateInstanceAsync(UseCase, new { documentId = "DOC-77", signerId = "luca.verdi" });
        var session = await engine.CompleteJobOfAsync("start-identity-session", signing.Key, new { sessionId = "sess-4711" });
        Assert.Equal("DOC-77", session.GetVariable<string>("documentId"));

        // The gateway itself waits; its catch events are not active until one of them fires.
        await ProcessAssert.ActiveAsync(engine, signing.Key, "WaitForCallback");
        var timer = Assert.Single(await engine.TimersOfAsync(signing.Key));
        Assert.Equal("SessionTimeout", timer.ElementId);
        Assert.Equal(UseCaseEngine.Morning + TimeSpan.FromMinutes(10), timer.DueAt);
        var subscription = Assert.Single(await engine.SubscriptionsOfAsync(signing.Key));
        Assert.Equal("SignatureCompleted", subscription.MessageName);
        Assert.Equal("sess-4711", subscription.CorrelationKey);
        return signing;
    }

    [WorkerFact]
    public async Task Callback_received_signed()
    {
        var clock = UseCaseEngine.NewClock();
        await using var engine = await UseCaseEngine.StartWithAsync(UseCase, clock);
        var signing = await OpenSessionAsync(engine);
        await TraceWriter.CaptureAsync(engine, signing.Key, UseCase, "waiting-for-callback", "Waiting for the signature callback");

        await engine.AdvanceAsync(clock, TimeSpan.FromMinutes(3));
        await engine.PublishMessageAsync("SignatureCompleted", "some-other-session", new { outcome = "SIGNED" });
        await ProcessAssert.ActiveAsync(engine, signing.Key, "WaitForCallback"); // not our session

        await engine.PublishMessageAsync("SignatureCompleted", "sess-4711", new { outcome = "SIGNED", signedDocumentId = "DOC-77-signed" });
        var store = await engine.CompleteJobOfAsync("store-signed-document", signing.Key);
        Assert.Equal("DOC-77-signed", store.GetVariable<string>("signedDocumentId"));

        var history = await ProcessAssert.CompletedAtAsync(engine, signing.Key, "Signed");
        ProcessAssert.Path(history, "SigningStarted", "StartIdentitySession", "WaitForCallback", "SignatureCompleted", "OutcomeGateway", "StoreSignedDocument", "Signed");
        ProcessAssert.NeverCompleted(history, "SessionTimeout");
        ProcessAssert.FlowTaken(history, "Flow_Signed");
        // The engine records no flow id from the event-based gateway to the event that won.
        Assert.Contains(history.TakenSequenceFlows, f => f.Id is null && f.From == "WaitForCallback" && f.To == "SignatureCompleted");
        Assert.Empty(await engine.TimersOfAsync(signing.Key));
        await TraceWriter.CaptureAsync(engine, signing.Key, UseCase, "signed", "Callback received: signed");
    }

    [WorkerFact]
    public async Task Callback_received_refused_by_the_holder()
    {
        var clock = UseCaseEngine.NewClock();
        await using var engine = await UseCaseEngine.StartWithAsync(UseCase, clock);
        var signing = await OpenSessionAsync(engine);

        await engine.PublishMessageAsync("SignatureCompleted", "sess-4711", new { outcome = "REFUSED" });
        var notification = await engine.CompleteJobOfAsync("notify-rejection", signing.Key);
        Assert.Equal("REFUSED", notification.GetVariable<string>("outcome"));

        var history = await ProcessAssert.CompletedAtAsync(engine, signing.Key, "Refused");
        ProcessAssert.FlowTaken(history, "Flow_Refused");
        ProcessAssert.NeverCompleted(history, "StoreSignedDocument");
        Assert.Empty(await engine.TimersOfAsync(signing.Key));
        await TraceWriter.CaptureAsync(engine, signing.Key, UseCase, "refused", "Callback received: refused by the holder");
    }

    [WorkerFact]
    public async Task No_callback_within_ten_minutes()
    {
        var clock = UseCaseEngine.NewClock();
        await using var engine = await UseCaseEngine.StartWithAsync(UseCase, clock);
        var signing = await OpenSessionAsync(engine);

        await engine.AdvanceAsync(clock, TimeSpan.FromMinutes(10));
        await ProcessAssert.ActiveAsync(engine, signing.Key, "CancelIdentitySession");
        Assert.Empty(await engine.SubscriptionsOfAsync(signing.Key));

        // A callback arriving now finds nobody listening (time-to-live 0: nothing is buffered).
        await engine.PublishMessageAsync("SignatureCompleted", "sess-4711", new { outcome = "SIGNED" });

        var cancel = await engine.CompleteJobOfAsync("cancel-identity-session", signing.Key);
        Assert.Equal("sess-4711", cancel.GetVariable<string>("sessionId"));

        var history = await ProcessAssert.CompletedAtAsync(engine, signing.Key, "TimedOut");
        ProcessAssert.NeverCompleted(history, "SignatureCompleted");
        ProcessAssert.CompletedTimes(history, "SessionTimeout", 1);
        Assert.False((await engine.GetInstanceAsync(signing.Key))!.TryGetVariable<string>("outcome", out _));
        await TraceWriter.CaptureAsync(engine, signing.Key, UseCase, "timed-out", "No callback within 10 minutes");
    }

    [WorkerFact]
    public async Task A_duplicate_callback_is_ignored()
    {
        var clock = UseCaseEngine.NewClock();
        await using var engine = await UseCaseEngine.StartWithAsync(UseCase, clock);
        var signing = await OpenSessionAsync(engine);

        await engine.PublishMessageAsync("SignatureCompleted", "sess-4711", new { outcome = "SIGNED" }, messageId: "cb-1");
        await ProcessAssert.ActiveAsync(engine, signing.Key, "StoreSignedDocument");

        // The provider retries its callback: the subscription is gone, nothing changes.
        await engine.PublishMessageAsync("SignatureCompleted", "sess-4711", new { outcome = "REFUSED" }, messageId: "cb-2");
        await ProcessAssert.ActiveAsync(engine, signing.Key, "StoreSignedDocument");
        Assert.Equal("SIGNED", (await engine.GetInstanceAsync(signing.Key))!.GetVariable<string>("outcome"));

        await engine.CompleteJobOfAsync("store-signed-document", signing.Key);
        var history = await ProcessAssert.CompletedAtAsync(engine, signing.Key, "Signed");
        ProcessAssert.CompletedTimes(history, "SignatureCompleted", 1);
    }
}
