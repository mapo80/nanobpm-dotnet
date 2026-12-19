// Package smoke test: start the engine with the worker shipped by the NativeAssets package, run
// one process end to end (deploy, create, activate a job, complete it) and check the result.
// Exit code 0 on success, 1 on failure.
using NanoBpm.DotNet;

const string Bpmn = """
    <?xml version="1.0" encoding="UTF-8"?>
    <bpmn:definitions xmlns:bpmn="http://www.omg.org/spec/BPMN/20100524/MODEL"
                      xmlns:zeebe="http://camunda.org/schema/zeebe/1.0"
                      id="defs" targetNamespace="http://example.com/bpmn">
      <bpmn:process id="smoke" name="Smoke" isExecutable="true">
        <bpmn:startEvent id="start" />
        <bpmn:serviceTask id="charge" name="Charge card">
          <bpmn:extensionElements>
            <zeebe:taskDefinition type="charge" retries="3" />
          </bpmn:extensionElements>
        </bpmn:serviceTask>
        <bpmn:endEvent id="end" />
        <bpmn:sequenceFlow id="f1" sourceRef="start" targetRef="charge" />
        <bpmn:sequenceFlow id="f2" sourceRef="charge" targetRef="end" />
      </bpmn:process>
    </bpmn:definitions>
    """;

// The worker must come from the package, not from a development override.
Environment.SetEnvironmentVariable("NANOBPM_WORKER_PATH", null);

try
{
    await using var engine = await BpmEngine.StartAsync();
    Console.WriteLine($"Worker: {engine.WorkerPath}");

    var appDirectory = Path.GetFullPath(AppContext.BaseDirectory);
    Check(engine.WorkerPath.StartsWith(appDirectory, StringComparison.OrdinalIgnoreCase),
        $"the worker was not loaded from the application directory {appDirectory}");

    await engine.DeployAsync(Bpmn, "smoke.bpmn");
    var instance = await engine.CreateInstanceAsync("smoke", new { orderId = "A-42", amount = 99.90 });

    var jobs = await engine.ActivateJobsAsync("charge", worker: "smoke");
    Check(jobs.Count == 1, $"expected 1 job, got {jobs.Count}");
    Check(jobs[0].GetVariable<string>("orderId") == "A-42", "the job does not carry the instance variables");
    await engine.CompleteJobAsync(jobs[0].Key, new { charged = true });

    var done = await engine.WaitForCompletionAsync(instance.Key, TimeSpan.FromSeconds(30));
    Check(done.State == ProcessInstanceState.Completed, $"expected Completed, got {done.State}");
    Check(done.GetVariable<bool>("charged"), "the variable 'charged' was not merged into the instance");

    Console.WriteLine($"OK: instance {done.Key} {done.State}, charged={done.GetVariable<bool>("charged")}");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"FAILED: {ex}");
    return 1;
}

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
