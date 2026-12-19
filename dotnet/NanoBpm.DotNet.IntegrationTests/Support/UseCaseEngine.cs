using Microsoft.Extensions.Time.Testing;

namespace NanoBpm.DotNet.IntegrationTests.Support;

/// <summary>Starts engines over the real worker and deploys the use-case models from disk.</summary>
public static class UseCaseEngine
{
    /// <summary>The moment every fake clock starts at: 19 December 2026, 08:00 UTC.</summary>
    public static readonly DateTimeOffset Morning = new(2026, 12, 19, 8, 0, 0, TimeSpan.Zero);

    /// <summary>A fake clock for the scenarios with timers: advance it, then call TickAsync.</summary>
    public static FakeTimeProvider NewClock() => new(Morning);

    /// <summary>The folder holding the models copied next to the tests: usecases/&lt;id&gt;/&lt;id&gt;.bpmn|dmn.</summary>
    public static string ModelsDirectory => Path.Combine(AppContext.BaseDirectory, "usecases");

    public static string BpmnPath(string useCase) => Path.Combine(ModelsDirectory, useCase, useCase + ".bpmn");

    public static string DmnPath(string useCase) => Path.Combine(ModelsDirectory, useCase, useCase + ".dmn");

    /// <summary>
    /// Starts an engine on the real worker (located by the library). Without a clock the engine
    /// runs on the system clock, which job workers need to poll.
    /// </summary>
    public static Task<BpmEngine> StartAsync(TimeProvider? clock = null, IJournal? journal = null) =>
        BpmEngine.StartAsync(new BpmEngineOptions
        {
            TimeProvider = clock ?? TimeProvider.System,
            Journal = journal,
            TimerInterval = null, // the tests fire timers explicitly with TickAsync
            CommandTimeout = TimeSpan.FromSeconds(30),
            StartupTimeout = TimeSpan.FromSeconds(30),
        });

    /// <summary>Starts an engine and deploys one use case (its decisions first, then its process).</summary>
    public static async Task<BpmEngine> StartWithAsync(string useCase, TimeProvider? clock = null, IJournal? journal = null)
    {
        var engine = await StartAsync(clock, journal);
        try
        {
            await engine.DeployUseCaseAsync(useCase);
            return engine;
        }
        catch
        {
            await engine.DisposeAsync();
            throw;
        }
    }

    /// <summary>Deploys usecases/&lt;id&gt;/&lt;id&gt;.dmn (when present and wanted), then usecases/&lt;id&gt;/&lt;id&gt;.bpmn.</summary>
    public static async Task<Deployment> DeployUseCaseAsync(this BpmEngine engine, string useCase, bool withDecisions = true)
    {
        if (withDecisions && File.Exists(DmnPath(useCase)))
            await engine.DeployFileAsync(DmnPath(useCase));
        var deployment = await engine.DeployFileAsync(BpmnPath(useCase));
        Assert.Equal(useCase, Assert.Single(deployment.Processes).BpmnProcessId);
        return deployment;
    }
}
