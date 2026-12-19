// SignatureRoom: NanoBpm.DotNet end to end on the "document-signing" use case.
//
//   1. Start an engine persisted in a FileJournal, deploy the BPMN, start three job workers.
//   2. Contract HR-1001: reviewed, approved, signed by the employee, sealed -> "Document signed".
//      Contract HR-1002: left waiting in the reviewers' inbox. Stop the engine.
//   3. Start a NEW engine on the same journal: everything is still there. Kill the worker
//      process to simulate a crash: the next call restores a fresh worker transparently.
//   4. Reject HR-1002 -> the requester is notified -> "Document rejected".
//
// Run from the repository root:  dotnet run --project samples/SignatureRoom
// The worker is found under output/<rid>/bin (scripts/build-native.sh) or NANOBPM_WORKER_PATH.

using System.Diagnostics;
using System.Globalization;
using NanoBpm.DotNet;

var clock = Stopwatch.StartNew();
var dataDir = Path.Combine(Path.GetTempPath(), "nanobpm-signature-room", Guid.NewGuid().ToString("N")[..8]);
var journalPath = Path.Combine(dataDir, "engine.journal");
var bpmnPath = Path.Combine(AppContext.BaseDirectory, "document-signing.bpmn");
long commits = 0, records = 0;

Header("NanoBpm.DotNet sample: signature room");
Log("app", $"journal file {journalPath}");

// ------------------------------------------------------------------------------------------
Header("Run 1: a fresh engine");

long approvedKey, pendingKey;
await using (var engine = await StartEngineAsync())
{
    var deployment = await engine.DeployFileAsync(bpmnPath);
    var process = deployment.Processes[0];
    Log("engine", $"deployed {process.BpmnProcessId} v{process.Version} (key {process.ProcessDefinitionKey})");

    var workers = StartJobWorkers(engine);

    var contract = await engine.CreateInstanceAsync("document-signing",
        new { documentName = "Employment contract.pdf", requesterId = "hr.office", signerId = "mario.rossi" },
        new CreateInstanceOptions { BusinessId = "HR-1001" });
    var nda = await engine.CreateInstanceAsync("document-signing",
        new { documentName = "Non-disclosure agreement.pdf", requesterId = "hr.office", signerId = "anna.bianchi" },
        new CreateInstanceOptions { BusinessId = "HR-1002" });
    approvedKey = contract.Key;
    pendingKey = nda.Key;
    Log("app", $"started HR-1001 (instance {contract.Key}) and HR-1002 (instance {nda.Key})");

    // The reviewers group sees the task once prepare-document is done.
    var review = await WaitForUserTaskAsync(engine,
        new UserTaskQuery { InstanceKey = contract.Key, CandidateGroup = "reviewers" });
    Log("inbox", $"'{review.Name}' for {review.GetVariable<string>("documentId")} offered to group reviewers");
    await engine.AssignUserTaskAsync(review.Key, "laura.verdi");
    await engine.CompleteUserTaskAsync(review.Key, new { approved = true, reviewComment = "Looks good" });
    Log("user", "laura.verdi approved HR-1001");

    var sign = await WaitForUserTaskAsync(engine,
        new UserTaskQuery { InstanceKey = contract.Key, Assignee = "mario.rossi" });
    await engine.CompleteUserTaskAsync(sign.Key, new { signedAt = "2026-12-19T10:15:00Z" });
    Log("user", $"mario.rossi signed {sign.GetVariable<string>("documentId")}");

    var done = await engine.WaitForCompletionAsync(contract.Key, TimeSpan.FromSeconds(30));
    var history = await engine.GetHistoryAsync(contract.Key);
    Log("engine", $"HR-1001 {done.State}: {string.Join(" > ", history.CompletedElementIds)}");

    // HR-1002 is prepared, then waits for a reviewer.
    await WaitForUserTaskAsync(engine, new UserTaskQuery { InstanceKey = nda.Key, ElementId = "ReviewDocument" });
    Log("inbox", "HR-1002 is waiting in the reviewers' inbox");

    foreach (var worker in workers)
        await worker.StopAsync();
    Log("engine", $"stopping: {engine.LastSeq} records journaled in {commits} commits");
}
Log("app", "engine disposed, worker process gone; only the journal file is left");

// ------------------------------------------------------------------------------------------
Header("Run 2: a new engine on the same journal");

await using (var engine = await StartEngineAsync())
{
    Log("engine", $"restored {engine.LastSeq} records from the journal");

    var signed = await engine.GetInstanceAsync(approvedKey);
    Log("engine", $"HR-1001 is {signed!.State}, sealed = {signed.GetVariable<bool>("sealed")}");

    // Simulate a crash of the native worker. The next call restores a new one from the journal.
    using (var process = Process.GetProcessById(engine.WorkerProcessId!.Value))
    {
        process.Kill();
        await process.WaitForExitAsync();
    }
    Log("crash", "killed the worker process (simulated crash)");

    var review = await WaitForUserTaskAsync(engine,
        new UserTaskQuery { InstanceKey = pendingKey, CandidateGroup = "reviewers" });
    Log("engine", $"worker restarted transparently (restarts: {engine.RestartCount}, pid {engine.WorkerProcessId})");
    Log("inbox", $"'{review.Name}' for {review.GetVariable<string>("documentId")} is still open");

    var workers = StartJobWorkers(engine);
    await engine.CompleteUserTaskAsync(review.Key,
        new { approved = false, reviewComment = "Missing the confidentiality term" });
    Log("user", "laura.verdi rejected HR-1002");

    var done = await engine.WaitForCompletionAsync(pendingKey, TimeSpan.FromSeconds(30));
    var history = await engine.GetHistoryAsync(pendingKey);
    Log("engine", $"HR-1002 {done.State}: {string.Join(" > ", history.CompletedElementIds)}");

    foreach (var worker in workers)
        await worker.StopAsync();
    Log("engine", $"stopping: {engine.LastSeq} records journaled in total");
}

var journal = new FileInfo(journalPath);
Log("app", $"journal: {File.ReadLines(journalPath).Count()} lines, {(journal.Length / 1024.0).ToString("F1", CultureInfo.InvariantCulture)} KiB, {records} records seen by EventsCommitted");
Directory.Delete(dataDir, recursive: true);
Log("app", "done");

// ------------------------------------------------------------------------------------------

async Task<BpmEngine> StartEngineAsync()
{
    var engine = await BpmEngine.StartAsync(new BpmEngineOptions
    {
        Journal = new FileJournal(journalPath),   // the only state to keep
    });
    engine.EventsCommitted += (_, e) =>          // a projection hook: every committed batch
    {
        Interlocked.Increment(ref commits);
        Interlocked.Add(ref records, e.Records.Count);
    };
    Log("engine", $"nanobpm_worker {engine.WorkerVersion} (engine-core {engine.EngineRevision?[..8]}) started, pid {engine.WorkerProcessId}");
    return engine;
}

List<JobWorker> StartJobWorkers(BpmEngine engine) =>
[
    engine.CreateJobWorker("prepare-document", async (job, ct) =>
    {
        var documentId = $"DOC-{job.BusinessId}";
        await Task.Delay(20, ct);                                   // render the PDF...
        Log("worker", $"prepare-document: {job.GetVariable<string>("documentName")} -> {documentId}");
        return new { documentId };
    }),
    engine.CreateJobWorker("seal-document", async (job, ct) =>
    {
        await Task.Delay(20, ct);                                   // call the sealing service...
        Log("worker", $"seal-document: {job.GetVariable<string>("documentId")} sealed with profile {job.CustomHeaders["sealProfile"]}");
        return new { @sealed = true };
    }),
    engine.CreateJobWorker("notify-rejection", async (job, ct) =>
    {
        await Task.Delay(20, ct);                                   // send the e-mail...
        Log("worker", $"notify-rejection: told {job.GetVariable<string>("requesterId")}: \"{job.GetVariable<string>("reviewComment")}\"");
    }),
];

static async Task<UserTask> WaitForUserTaskAsync(BpmEngine engine, UserTaskQuery query)
{
    var deadline = DateTime.UtcNow.AddSeconds(30);
    while (true)
    {
        var tasks = await engine.GetUserTasksAsync(query);
        if (tasks.Count > 0)
            return tasks[0];
        if (DateTime.UtcNow > deadline)
            throw new TimeoutException("No user task matched the query.");
        await Task.Delay(20);
    }
}

void Header(string title)
{
    Console.WriteLine();
    Console.WriteLine($"== {title} ==");
}

void Log(string source, string message) =>
    Console.WriteLine($"{clock.ElapsedMilliseconds,6} ms  {source,-7} {message}");
