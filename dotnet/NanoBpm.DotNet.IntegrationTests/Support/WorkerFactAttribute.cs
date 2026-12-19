namespace NanoBpm.DotNet.IntegrationTests.Support;

/// <summary>
/// A test that needs the real native worker (nanobpm_worker). It is skipped, with a message that
/// says how to build the worker, only when the library cannot find the binary
/// (<see cref="BpmEngineErrorCode.WorkerNotFound"/>); any other start-up problem makes the test fail.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class WorkerFactAttribute : FactAttribute
{
    public WorkerFactAttribute()
    {
        if (RealWorker.MissingReason is { } reason)
            Skip = reason;
    }
}

/// <summary>Checks once per test run whether the native worker can be located.</summary>
public static class RealWorker
{
    private static readonly Lazy<string?> Missing = new(Probe);

    /// <summary>Why the worker tests are skipped, or null when the worker is available.</summary>
    public static string? MissingReason => Missing.Value;

    private static string? Probe()
    {
        try
        {
            var engine = BpmEngine.StartAsync(new BpmEngineOptions { StartupTimeout = TimeSpan.FromSeconds(30) })
                .GetAwaiter().GetResult();
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
            return null;
        }
        catch (BpmEngineException ex) when (ex.ErrorCode == BpmEngineErrorCode.WorkerNotFound)
        {
            return "The native worker nanobpm_worker was not found: build it with scripts/build-native.sh "
                + "(or set NANOBPM_WORKER_PATH). " + ex.Message;
        }
        catch
        {
            return null; // any other failure must surface in the tests themselves
        }
    }
}
