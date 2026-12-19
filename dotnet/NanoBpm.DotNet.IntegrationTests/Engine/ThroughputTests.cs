using System.Diagnostics;
using NanoBpm.DotNet.IntegrationTests.Support;

namespace NanoBpm.DotNet.IntegrationTests.Engine;

/// <summary>
/// A small throughput smoke test (not a benchmark): it prints instances per second. CI can skip it
/// with <c>--filter "Category!=Throughput"</c>.
/// </summary>
[Trait("Category", "Throughput")]
public sealed class ThroughputTests(ITestOutputHelper output)
{
    private const int Instances = 300;

    [WorkerFact]
    public async Task Certificate_validations_per_second()
    {
        await using var engine = await UseCaseEngine.StartWithAsync("certificate-validation");
        var watch = Stopwatch.StartNew();

        for (var i = 0; i < Instances; i++)
            await engine.CreateInstanceAsync("certificate-validation", new { holderId = "holder", certificateSerial = $"SN-{i}" });
        var created = watch.Elapsed;

        // A batch worker: activate up to 100 jobs per call and complete them one by one.
        await DrainAsync(engine, "validate-certificate", new { certificateValid = true });
        await DrainAsync(engine, "register-certificate", null);
        watch.Stop();

        var stats = await engine.GetStatsAsync();
        Assert.Equal(Instances, stats.Instances);
        Assert.Equal(0, stats.ActiveInstances);

        var rate = Instances / watch.Elapsed.TotalSeconds;
        var line = $"{Instances} certificate validations (create + 2 service tasks each, {engine.LastSeq} journal records) "
            + $"in {watch.Elapsed.TotalMilliseconds:0} ms: {rate:0} instances/s (creation alone {created.TotalMilliseconds:0} ms)";
        output.WriteLine(line);
        Console.WriteLine(line);
        Assert.True(rate > 0);
    }

    private static async Task DrainAsync(BpmEngine engine, string type, object? variables)
    {
        while (true)
        {
            var jobs = await engine.ActivateJobsAsync(type, "batch", maxJobs: 100);
            if (jobs.Count == 0)
                return;
            foreach (var job in jobs)
                await engine.CompleteJobAsync(job.Key, variables);
        }
    }
}
