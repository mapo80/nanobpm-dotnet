using NanoBpm.DotNet.IntegrationTests.Support;

namespace NanoBpm.DotNet.IntegrationTests.UseCases;

/// <summary>
/// Use case 3, signing deadline: a daily reminder (non-interrupting R2/P1D timer cycle) and an
/// expiry after seven days (interrupting P7D timer). Time is a FakeTimeProvider: the tests move it
/// forward and call TickAsync, and run the service tasks by hand (job workers poll on the clock).
/// </summary>
public sealed class SigningDeadlineTests
{
    private const string UseCase = "signing-deadline";
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);

    private static async Task<ProcessInstance> RequestSignatureAsync(BpmEngine engine)
    {
        var request = await engine.CreateInstanceAsync(UseCase, new
        {
            documentId = "DOC-9",
            signerId = "anna.bianchi",
            signerEmail = "anna@example.com",
        });
        await ProcessAssert.ActiveAsync(engine, request.Key, "SignDocument");

        // Two timers are armed on the signing task: the first reminder and the deadline.
        var timers = await engine.TimersOfAsync(request.Key);
        Assert.Equal(2, timers.Count);
        Assert.Equal(UseCaseEngine.Morning + Day, Assert.Single(timers, t => t.ElementId == "ReminderTimer").DueAt);
        Assert.Equal(UseCaseEngine.Morning + 7 * Day, Assert.Single(timers, t => t.ElementId == "DeadlineTimer").DueAt);
        return request;
    }

    private static async Task SignAsync(BpmEngine engine, long instanceKey)
    {
        var task = Assert.Single(await engine.GetUserTasksAsync(new UserTaskQuery { Assignee = "anna.bianchi", InstanceKey = instanceKey }));
        Assert.Equal("SignDocument", task.ElementId);
        await engine.CompleteUserTaskAsync(task.Key);
    }

    [WorkerFact]
    public async Task Signed_before_any_reminder()
    {
        var clock = UseCaseEngine.NewClock();
        await using var engine = await UseCaseEngine.StartWithAsync(UseCase, clock);
        var request = await RequestSignatureAsync(engine);

        await engine.AdvanceAsync(clock, Day - TimeSpan.FromMinutes(1));
        Assert.Empty(await engine.ActivateJobsOfAsync("send-reminder", request.Key));
        await SignAsync(engine, request.Key);
        Assert.Empty(await engine.TimersOfAsync(request.Key)); // both boundary timers are canceled with the task

        await engine.CompleteJobOfAsync("seal-document", request.Key);

        var history = await ProcessAssert.CompletedAtAsync(engine, request.Key, "DocumentSigned");
        ProcessAssert.Path(history, "SignatureRequested", "SignDocument", "SealDocument", "DocumentSigned");
        ProcessAssert.NeverCompleted(history, "SendReminder");
        await TraceWriter.CaptureAsync(engine, request.Key, UseCase, "signed-in-time", "Signed before any reminder");
    }

    [WorkerFact]
    public async Task One_reminder_then_signed()
    {
        var clock = UseCaseEngine.NewClock();
        await using var engine = await UseCaseEngine.StartWithAsync(UseCase, clock);
        var request = await RequestSignatureAsync(engine);

        await engine.AdvanceAsync(clock, Day);
        await ProcessAssert.ActiveAsync(engine, request.Key, "SignDocument", "SendReminder");
        var reminder = await engine.CompleteJobOfAsync("send-reminder", request.Key, new { remindersSent = 1 });
        Assert.Equal("anna@example.com", reminder.GetVariable<string>("signerEmail"));

        await engine.AdvanceAsync(clock, TimeSpan.FromHours(12));
        await SignAsync(engine, request.Key);
        await engine.CompleteJobOfAsync("seal-document", request.Key);

        var history = await ProcessAssert.CompletedAtAsync(engine, request.Key, "DocumentSigned");
        ProcessAssert.CompletedTimes(history, "ReminderSent", 1);
        ProcessAssert.CompletedTimes(history, "SignDocument", 1);
        Assert.Equal(1, (await engine.GetInstanceAsync(request.Key))!.GetVariable<int>("remindersSent"));
        await TraceWriter.CaptureAsync(engine, request.Key, UseCase, "reminded-then-signed", "One reminder, then signed");
    }

    [WorkerFact]
    public async Task Two_reminders_then_expired_after_seven_days()
    {
        var clock = UseCaseEngine.NewClock();
        await using var engine = await UseCaseEngine.StartWithAsync(UseCase, clock);
        var request = await RequestSignatureAsync(engine);

        for (var day = 1; day <= 2; day++)
        {
            await engine.AdvanceAsync(clock, Day);
            await engine.CompleteJobOfAsync("send-reminder", request.Key, new { remindersSent = day });
        }

        await engine.AdvanceAsync(clock, Day); // day 3: the cycle R2 is exhausted
        Assert.Empty(await engine.ActivateJobsOfAsync("send-reminder", request.Key));
        Assert.Equal("DeadlineTimer", Assert.Single(await engine.TimersOfAsync(request.Key)).ElementId);

        await engine.AdvanceAsync(clock, 4 * Day); // day 7: the deadline interrupts the signing task
        await ProcessAssert.ActiveAsync(engine, request.Key, "ExpireRequest");
        Assert.Empty(await engine.GetUserTasksAsync(new UserTaskQuery { InstanceKey = request.Key }));
        var expiry = await engine.CompleteJobOfAsync("expire-request", request.Key);
        Assert.Equal(2, expiry.GetVariable<int>("remindersSent"));

        var history = await ProcessAssert.CompletedAtAsync(engine, request.Key, "RequestExpired");
        ProcessAssert.CompletedTimes(history, "SendReminder", 2);
        ProcessAssert.CompletedTimes(history, "ReminderTimer", 2);
        ProcessAssert.NeverCompleted(history, "SignDocument"); // terminated, not completed
        ProcessAssert.NeverCompleted(history, "SealDocument");
        ProcessAssert.FlowTaken(history, "Flow_DeadlineTimer_ExpireRequest");
        await TraceWriter.CaptureAsync(engine, request.Key, UseCase, "expired", "Two reminders, then expired after 7 days");
    }
}
