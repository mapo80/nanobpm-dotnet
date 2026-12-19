using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace NanoBpm.DotNet.Tests;

/// <summary>Starting engines over the fake worker (NanoBpm.DotNet.Tests.FakeWorker).</summary>
internal static class Fake
{
    public static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>The fake worker's apphost, built next to the tests.</summary>
    public static string WorkerPath
    {
        get
        {
            var name = "NanoBpm.DotNet.Tests.FakeWorker" + (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? ".exe" : "");
            var path = Path.Combine(AppContext.BaseDirectory, name);
            if (!File.Exists(path))
                throw new FileNotFoundException("The fake worker was not built next to the tests", path);
            return path;
        }
    }

    /// <summary>
    /// The .NET installation running the tests: the fake worker's apphost needs it (DOTNET_ROOT)
    /// when .NET is not installed in a default location (e.g. Homebrew).
    /// </summary>
    public static string DotnetRoot =>
        Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));

    public static FakeTimeProvider NewClock() => new(Epoch);

    public static BpmEngineOptions Options(
        IJournal? journal = null,
        TimeProvider? time = null,
        IDictionary<string, string?>? env = null,
        TimeSpan? timerInterval = null,
        TimeSpan? commandTimeout = null,
        TimeSpan? startupTimeout = null,
        TimeSpan? shutdownTimeout = null,
        ILogger? logger = null)
    {
        var environment = new Dictionary<string, string?> { ["DOTNET_ROOT"] = DotnetRoot };
        if (env is not null)
        {
            foreach (var pair in env)
                environment[pair.Key] = pair.Value;
        }
        return new BpmEngineOptions
        {
            WorkerPath = WorkerPath,
            WorkerEnvironment = environment,
            Journal = journal,
            TimeProvider = time ?? NewClock(),
            TimerInterval = timerInterval,
            CommandTimeout = commandTimeout ?? TimeSpan.FromSeconds(30),
            StartupTimeout = startupTimeout ?? TimeSpan.FromSeconds(30),
            ShutdownTimeout = shutdownTimeout ?? TimeSpan.FromSeconds(5),
            Logger = logger
        };
    }

    public static Task<BpmEngine> StartAsync(
        IJournal? journal = null,
        TimeProvider? time = null,
        IDictionary<string, string?>? env = null,
        TimeSpan? timerInterval = null,
        TimeSpan? commandTimeout = null,
        TimeSpan? startupTimeout = null,
        TimeSpan? shutdownTimeout = null,
        ILogger? logger = null) =>
        BpmEngine.StartAsync(Options(journal, time, env, timerInterval, commandTimeout, startupTimeout, shutdownTimeout, logger));

    public static Dictionary<string, string?> Env(params (string Key, string Value)[] pairs) =>
        pairs.ToDictionary(p => p.Key, p => (string?)p.Value);

    public static bool IsProcessRunning(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Wait (real time, bounded) for a condition that another thread makes true.</summary>
    public static async Task<bool> EventuallyAsync(Func<bool> condition, int timeoutMs = 10_000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition())
                return true;
            await Task.Delay(10);
        }
        return condition();
    }

    /// <summary>
    /// Advance a fake clock in steps until <paramref name="task"/> completes (bounded by real
    /// time): for code that registers its next fake-time delay asynchronously.
    /// </summary>
    public static async Task AdvanceUntilAsync(FakeTimeProvider clock, Task task, TimeSpan step, int timeoutMs = 10_000)
    {
        var sw = Stopwatch.StartNew();
        while (!task.IsCompleted)
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException("The task did not complete while advancing the fake clock.");
            clock.Advance(step);
            await Task.WhenAny(task, Task.Delay(5));
        }
        await task;
    }

    public static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nanobpm-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
}

/// <summary>Tiny BPMN builder for the fake engine (straight sequences of elements).</summary>
internal static class Bpmn
{
    private const string Header =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
        "<bpmn:definitions xmlns:bpmn=\"http://www.omg.org/spec/BPMN/20100524/MODEL\" " +
        "xmlns:zeebe=\"http://camunda.org/schema/zeebe/1.0\" id=\"Definitions_1\" targetNamespace=\"http://bpmn.io/schema/bpmn\">\n";

    public static string Process(string id, params string[] elements) => Process(id, elements, Array.Empty<string>());

    public static string Process(string id, string[] elements, string[] rootElements)
    {
        var sb = new StringBuilder(Header);
        foreach (var root in rootElements)
            sb.Append("  ").Append(root).Append('\n');
        sb.Append("  <bpmn:process id=\"").Append(id).Append("\" isExecutable=\"true\">\n");
        sb.Append("    <bpmn:startEvent id=\"Start\"/>\n");
        foreach (var e in elements)
            sb.Append("    ").Append(e).Append('\n');
        sb.Append("    <bpmn:endEvent id=\"End\"/>\n  </bpmn:process>\n</bpmn:definitions>\n");
        return sb.ToString();
    }

    public static string Service(string id, string type, int retries = 3, string? headerKey = null, string? headerValue = null) =>
        $"<bpmn:serviceTask id=\"{id}\"><bpmn:extensionElements><zeebe:taskDefinition type=\"{type}\" retries=\"{retries}\"/>" +
        (headerKey is null ? "" : $"<zeebe:taskHeaders><zeebe:header key=\"{headerKey}\" value=\"{headerValue}\"/></zeebe:taskHeaders>") +
        "</bpmn:extensionElements></bpmn:serviceTask>";

    public static string User(string id, string name, string? assignee = null, string? groups = null, string? users = null, string? dueDate = null, int? priority = null) =>
        $"<bpmn:userTask id=\"{id}\" name=\"{name}\"><bpmn:extensionElements>" +
        $"<zeebe:assignmentDefinition{(assignee is null ? "" : $" assignee=\"{assignee}\"")}{(groups is null ? "" : $" candidateGroups=\"{groups}\"")}{(users is null ? "" : $" candidateUsers=\"{users}\"")}/>" +
        (dueDate is null ? "" : $"<zeebe:taskSchedule dueDate=\"{dueDate}\"/>") +
        (priority is null ? "" : $"<zeebe:priorityDefinition priority=\"{priority}\"/>") +
        "</bpmn:extensionElements></bpmn:userTask>";

    public static string Timer(string id, string duration) =>
        $"<bpmn:intermediateCatchEvent id=\"{id}\"><bpmn:timerEventDefinition><bpmn:timeDuration>{duration}</bpmn:timeDuration></bpmn:timerEventDefinition></bpmn:intermediateCatchEvent>";

    public static string MessageCatch(string id, string messageRef) =>
        $"<bpmn:intermediateCatchEvent id=\"{id}\"><bpmn:messageEventDefinition messageRef=\"{messageRef}\"/></bpmn:intermediateCatchEvent>";

    public static string MessageDef(string id, string name, string correlationVariable) =>
        $"<bpmn:message id=\"{id}\" name=\"{name}\"><bpmn:extensionElements><zeebe:subscription correlationKey=\"={correlationVariable}\"/></bpmn:extensionElements></bpmn:message>";

    public static string SignalCatch(string id, string signalRef) =>
        $"<bpmn:intermediateCatchEvent id=\"{id}\"><bpmn:signalEventDefinition signalRef=\"{signalRef}\"/></bpmn:intermediateCatchEvent>";

    public static string SignalDef(string id, string name) => $"<bpmn:signal id=\"{id}\" name=\"{name}\"/>";

    public const string Dmn =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
        "<definitions xmlns=\"https://www.omg.org/spec/DMN/20191111/MODEL/\" id=\"risk-drg\" name=\"Risk\" namespace=\"http://camunda.org/schema/1.0/dmn\">\n" +
        "  <decision id=\"risk\" name=\"Risk\"><decisionTable id=\"t\"/></decision>\n" +
        "</definitions>\n";
}

/// <summary>A logger that keeps what it was given.</summary>
internal sealed class ListLogger : ILogger
{
    private readonly List<(LogLevel Level, string Message, Exception? Exception)> _entries = new();

    public IReadOnlyList<(LogLevel Level, string Message, Exception? Exception)> Entries
    {
        get
        {
            lock (_entries)
                return _entries.ToList();
        }
    }

    public bool Contains(LogLevel level, string fragment) =>
        Entries.Any(e => e.Level == level && e.Message.Contains(fragment, StringComparison.Ordinal));

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_entries)
            _entries.Add((logLevel, formatter(state, exception), exception));
    }
}

/// <summary>An in-memory journal that can be told to fail.</summary>
internal sealed class TestJournal : IJournal
{
    private readonly InMemoryJournal _inner;

    public TestJournal(IEnumerable<JournalRecord>? records = null) =>
        _inner = records is null ? new InMemoryJournal() : new InMemoryJournal(records);

    public IReadOnlyList<JournalRecord> Records => _inner.Records;

    /// <summary>The next append throws this (once).</summary>
    public Exception? FailNextAppend { get; set; }

    /// <summary>Every read throws this.</summary>
    public Exception? FailRead { get; set; }

    /// <summary>When set, appends wait for it (and signal <see cref="AppendEntered"/>).</summary>
    public TaskCompletionSource? AppendGate { get; set; }

    public TaskCompletionSource AppendEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int AppendCount { get; private set; }

    public async IAsyncEnumerable<JournalRecord> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (FailRead is not null)
            throw FailRead;
        await foreach (var r in _inner.ReadAllAsync(cancellationToken))
            yield return r;
    }

    public async Task AppendAsync(IReadOnlyList<JournalRecord> records, CancellationToken cancellationToken = default)
    {
        AppendEntered.TrySetResult();
        if (AppendGate is { } gate)
            await gate.Task;
        if (FailNextAppend is { } failure)
        {
            FailNextAppend = null;
            throw failure;
        }
        AppendCount++;
        await _inner.AppendAsync(records, cancellationToken);
    }
}
