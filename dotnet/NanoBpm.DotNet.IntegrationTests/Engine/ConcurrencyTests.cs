using NanoBpm.DotNet.IntegrationTests.Support;

namespace NanoBpm.DotNet.IntegrationTests.Engine;

/// <summary>Many instances at once, created from several threads and served by concurrent job workers.</summary>
public sealed class ConcurrencyTests
{
    private const int Instances = 100;

    [WorkerFact]
    public async Task Many_instances_complete_through_concurrent_job_workers()
    {
        await using var engine = await UseCaseEngine.StartWithAsync("certificate-validation");
        var running = 0;
        var peak = 0;
        async Task<object?> Validate(ActivatedJob job, CancellationToken ct)
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref peak, now);
            try
            {
                await Task.Delay(Random.Shared.Next(1, 6), ct); // a call to the CA
                return new { certificateValid = true, issuer = "CA for " + job.GetVariable<string>("certificateSerial") };
            }
            finally
            {
                Interlocked.Decrement(ref running);
            }
        }
        await using var validatorA = engine.Serve("validate-certificate", Validate, maxConcurrency: 8);
        await using var validatorB = engine.Serve("validate-certificate", Validate, maxConcurrency: 8);
        await using var registry = engine.Serve("register-certificate", async (job, ct) =>
        {
            await Task.Delay(1, ct);
            return null;
        }, maxConcurrency: 8);

        // Requests arrive from many threads at once: the engine serializes them safely.
        var created = await Task.WhenAll(Enumerable.Range(0, Instances).Select(i => Task.Run(() =>
            engine.CreateInstanceAsync("certificate-validation", new { holderId = $"holder-{i}", certificateSerial = $"SN-{i:000}" }))));
        Assert.Equal(Instances, created.Select(c => c.Key).Distinct().Count());

        await EngineTestExtensions.Eventually(async () => (await engine.GetStatsAsync()).ActiveInstances == 0, "every instance to complete");

        var snapshot = await engine.GetSnapshotAsync();
        Assert.Equal(Instances, snapshot.Instances.Count(i => i.State == ProcessInstanceState.Completed));
        Assert.Empty(snapshot.Incidents);
        Assert.Empty(snapshot.Jobs);
        Assert.Equal(Instances, validatorA.Completed + validatorB.Completed);
        Assert.Equal(Instances, registry.Completed);
        Assert.Equal(0, validatorA.Failed + validatorB.Failed + registry.Failed);
        Assert.True(peak > 1, $"handlers should overlap (peak {peak})");

        foreach (var instance in snapshot.Instances.Where(i => i.Key == created[42].Key))
            Assert.Equal("CA for SN-042", instance.GetVariable<string>("issuer"));
        var history = await ProcessAssert.CompletedAtAsync(engine, created[^1].Key, "CertificateRegistered");
        ProcessAssert.NeverCompleted(history, "UploadNewCertificate");
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }
}
