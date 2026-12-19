using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NanoBpm.DotNet.Internal;

namespace NanoBpm.DotNet;

/// <summary>
/// An embedded BPMN engine: a typed, async facade over one <c>nanobpm_worker</c> process.
/// </summary>
/// <remarks>
/// <para>Thread-safe: calls are serialized internally (one request in flight at a time). Every
/// request carries the current time of <see cref="BpmEngineOptions.TimeProvider"/>.</para>
/// <para>Persistence: the events each operation produces are appended to the
/// <see cref="IJournal"/> <b>before</b> the operation returns, then <see cref="EventsCommitted"/>
/// is raised. If the worker crashes, hangs or breaks the protocol, the running call fails
/// (<see cref="BpmEngineErrorCode.WorkerCrashed"/>, <see cref="BpmEngineErrorCode.Timeout"/>,
/// <see cref="BpmEngineErrorCode.ProtocolError"/>) and the next call starts a new worker restored
/// from the journal: nothing committed is lost.</para>
/// </remarks>
public sealed partial class BpmEngine : IAsyncDisposable
{
    /// <summary>Most bytes of journal records sent in one <c>restore</c> request (4 MiB).</summary>
    internal const int RestoreChunkBytes = 4 * 1024 * 1024;

    /// <summary>Polling interval of <see cref="WaitForCompletionAsync"/> (on the TimeProvider).</summary>
    internal static readonly TimeSpan CompletionPollInterval = TimeSpan.FromMilliseconds(100);

    private readonly IReadOnlyDictionary<string, string?>? _workerEnvironment;
    private readonly ILogger _logger;
    private readonly JsonSerializerOptions? _serializerOptions;
    private readonly TimeSpan _commandTimeout;
    private readonly TimeSpan _startupTimeout;
    private readonly TimeSpan _shutdownTimeout;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly RequestWriter _writer = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly TaskCompletionSource<bool> _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<JobWorker> _jobWorkers = new();
    private WorkerProcess? _worker;
    private WorkerProcess? _lastStarted;
    private HelloInfo? _hello;
    private Task _timerLoop = Task.CompletedTask;
    private long _nextId;
    private long _lastSeq;
    private int _startCount;
    private int _disposeState;

    private BpmEngine(BpmEngineOptions options, string workerPath)
    {
        WorkerPath = workerPath;
        Journal = options.Journal ?? new InMemoryJournal();
        TimeProvider = options.TimeProvider;
        _workerEnvironment = options.WorkerEnvironment is null
            ? null
            : new Dictionary<string, string?>(options.WorkerEnvironment.ToDictionary(p => p.Key, p => p.Value));
        _logger = options.Logger ?? NullLogger.Instance;
        _serializerOptions = options.SerializerOptions;
        _commandTimeout = options.CommandTimeout;
        _startupTimeout = options.StartupTimeout;
        _shutdownTimeout = options.ShutdownTimeout;
    }

    // ------------------------------------------------------------------ public surface

    /// <summary>The worker executable in use.</summary>
    public string WorkerPath { get; }

    /// <summary>The journal in use (the one from the options, or the default <see cref="InMemoryJournal"/>).</summary>
    public IJournal Journal { get; }

    /// <summary>The clock in use.</summary>
    public TimeProvider TimeProvider { get; }

    /// <summary>Worker version reported by the current worker's <c>hello</c>.</summary>
    public string? WorkerVersion => Volatile.Read(ref _hello)?.WorkerVersion;

    /// <summary>nano-bpm engine revision reported by the current worker's <c>hello</c>.</summary>
    public string? EngineRevision => Volatile.Read(ref _hello)?.EngineRevision;

    /// <summary>Process id of the current worker (null between a crash and the restart).</summary>
    public int? WorkerProcessId => Volatile.Read(ref _worker)?.ProcessId;

    /// <summary>How many times the worker was restarted (from the journal) after the first start.</summary>
    public int RestartCount => Math.Max(0, Volatile.Read(ref _startCount) - 1);

    /// <summary>Sequence number of the last committed event (0 when the journal is empty).</summary>
    public long LastSeq => Interlocked.Read(ref _lastSeq);

    /// <summary>
    /// Raised after an operation's events were appended to the journal, before the operation
    /// returns. Raised under the engine's lock, in commit order: handlers must be quick and must
    /// not block on engine calls (awaiting is fine; blocking with <c>.Result</c> deadlocks).
    /// Exceptions thrown by handlers are logged and ignored.
    /// </summary>
    public event EventHandler<EventsCommittedEventArgs>? EventsCommitted;

    /// <summary>Raised (for tests) after each iteration of the background timer loop.</summary>
    internal event EventHandler? TimerLoopIterated;

    // ------------------------------------------------------------------ start

    /// <summary>
    /// Locate and start the worker, restore it from the journal, and start the timer loop.
    /// </summary>
    /// <exception cref="BpmEngineException">
    /// WorkerNotFound, WorkerStartFailed, JournalFailure (the journal cannot be read or the
    /// worker rejected it), WorkerCrashed / Timeout (during the restore).
    /// </exception>
    public static async Task<BpmEngine> StartAsync(BpmEngineOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new BpmEngineOptions();
        Validate(options);
        var path = WorkerLocator.FindWorkerExecutable(options.WorkerPath);
        var engine = new BpmEngine(options, path);
        try
        {
            await engine._gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await engine.EnsureWorkerAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                engine._gate.Release();
            }
        }
        catch
        {
            await engine.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        if (options.TimerInterval is TimeSpan interval)
            engine._timerLoop = engine.TimerLoopAsync(interval);
        return engine;
    }

    private static void Validate(BpmEngineOptions options)
    {
        if (options.TimeProvider is null)
            throw new ArgumentException("TimeProvider must not be null.", nameof(options));
        if (options.TimerInterval is TimeSpan interval && interval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "TimerInterval must be positive (or null for no background loop).");
        CheckTimeout(options.CommandTimeout, nameof(BpmEngineOptions.CommandTimeout));
        CheckTimeout(options.StartupTimeout, nameof(BpmEngineOptions.StartupTimeout));
        if (options.ShutdownTimeout < TimeSpan.Zero || options.ShutdownTimeout.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(options), "ShutdownTimeout must be zero or positive and finite.");
    }

    private static void CheckTimeout(TimeSpan value, string name)
    {
        if (value == System.Threading.Timeout.InfiniteTimeSpan)
            return;
        if (value <= TimeSpan.Zero || value.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException("options", $"{name} must be positive (or Timeout.InfiniteTimeSpan).");
    }

    // ------------------------------------------------------------------ worker lifecycle (gate held)

    /// <summary>The live worker, starting (and restoring) a new one when needed.</summary>
    private async Task<WorkerProcess> EnsureWorkerAsync(CancellationToken ct)
    {
        var worker = _worker;
        if (worker is not null)
        {
            if (worker.IsAlive)
                return worker;
            _logger.LogWarning("The nanobpm worker (pid {Pid}) exited unexpectedly; restarting it from the journal.", worker.ProcessId);
            Discard(worker);
        }

        worker = await StartWorkerAsync(ct).ConfigureAwait(false);
        Interlocked.Increment(ref _startCount);
        Volatile.Write(ref _worker, worker);
        return worker;
    }

    private async Task<WorkerProcess> StartWorkerAsync(CancellationToken ct)
    {
        var worker = WorkerProcess.Start(WorkerPath, _workerEnvironment);
        Volatile.Write(ref _lastStarted, worker);
        try
        {
            HelloInfo hello;
            try
            {
                var response = await SendToAsync(worker, "hello", now: null, args: null, _startupTimeout, ct).ConfigureAwait(false);
                if (!response.Ok)
                    throw new BpmEngineException(
                        $"The worker rejected hello ({response.ErrorCode}): {response.ErrorMessage}",
                        BpmEngineErrorCode.WorkerStartFailed, null, worker.StderrTail);
                hello = ModelParser.Hello(response.Result);
            }
            catch (BpmEngineException ex) when (ex.ErrorCode is BpmEngineErrorCode.WorkerCrashed or BpmEngineErrorCode.Timeout or BpmEngineErrorCode.ProtocolError)
            {
                throw new BpmEngineException(
                    $"The worker '{WorkerPath}' failed to start: {ex.Message}",
                    BpmEngineErrorCode.WorkerStartFailed, ex, ex.WorkerStderr ?? worker.StderrTail);
            }
            if (hello.Protocol != Protocol.Version)
                throw new BpmEngineException(
                    $"The worker '{WorkerPath}' speaks protocol {hello.Protocol}; this library needs protocol {Protocol.Version}.",
                    BpmEngineErrorCode.WorkerStartFailed, null, worker.StderrTail);

            Volatile.Write(ref _hello, hello);
            Interlocked.Exchange(ref _lastSeq, hello.Seq);
            await RestoreAsync(worker, ct).ConfigureAwait(false);
            _logger.LogInformation(
                "Started nanobpm worker {Version} (engine {Revision}, pid {Pid}); journal restored up to seq {Seq}.",
                hello.WorkerVersion, hello.EngineRevision, worker.ProcessId, LastSeq);
            return worker;
        }
        catch
        {
            Discard(worker);
            throw;
        }
    }

    /// <summary>Feed the journal to a fresh worker in chunks of at most <see cref="RestoreChunkBytes"/>.</summary>
    private async Task RestoreAsync(WorkerProcess worker, CancellationToken ct)
    {
        var chunk = new List<string>();
        long chunkBytes = 0;
        long count = 0;
        try
        {
            await foreach (var record in Journal.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (record is null)
                    throw new InvalidOperationException("The journal returned a null record.");
                int size = Encoding.UTF8.GetByteCount(record.Json);
                if (chunk.Count > 0 && chunkBytes + size > RestoreChunkBytes)
                {
                    await SendRestoreAsync(worker, chunk, final: false, ct).ConfigureAwait(false);
                    chunk.Clear();
                    chunkBytes = 0;
                }
                chunk.Add(record.Json);
                chunkBytes += size;
                count++;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not BpmEngineException)
        {
            throw new BpmEngineException($"The journal could not be read: {ex.Message}", BpmEngineErrorCode.JournalFailure, ex);
        }
        if (count == 0)
            return;
        var result = await SendRestoreAsync(worker, chunk, final: true, ct).ConfigureAwait(false);
        Interlocked.Exchange(ref _lastSeq, ModelParser.Int64(result, "seq"));
    }

    private async Task<JsonElement> SendRestoreAsync(WorkerProcess worker, List<string> records, bool final, CancellationToken ct)
    {
        var response = await SendToAsync(worker, "restore", now: null, w =>
        {
            w.WriteStartArray("records");
            foreach (var record in records)
                w.WriteStringValue(record);
            w.WriteEndArray();
            w.WriteBoolean("final", final);
        }, _commandTimeout, ct).ConfigureAwait(false);
        if (!response.Ok)
            throw new BpmEngineException(
                $"The worker rejected the journal ({response.ErrorCode}): {response.ErrorMessage}",
                BpmEngineErrorCode.JournalFailure);
        return response.Result;
    }

    private Task<WorkerResponse> SendToAsync(WorkerProcess worker, string op, long? now, Action<Utf8JsonWriter>? args, TimeSpan timeout, CancellationToken ct)
    {
        long id = Interlocked.Increment(ref _nextId);
        var frame = _writer.Build(id, op, now, args);
        return worker.SendAsync(frame, id, timeout, ct);
    }

    /// <summary>Forget a worker that can no longer be trusted, and kill it.</summary>
    private void Discard(WorkerProcess worker)
    {
        Interlocked.CompareExchange(ref _worker, null, worker);
        worker.Kill();
        _ = worker.DisposeAsync(ReadOnlyMemory<byte>.Empty, TimeSpan.Zero);
    }

    // ------------------------------------------------------------------ requests

    private async Task EnterAsync(CancellationToken ct)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        if (Volatile.Read(ref _disposeState) != 0)
        {
            _gate.Release();
            ThrowIfDisposed();
        }
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposeState) != 0)
            throw new BpmEngineException("The engine has been disposed.", BpmEngineErrorCode.Disposed);
    }

    /// <summary>Run one operation under the lock and convert its result.</summary>
    private async Task<T> RunAsync<T>(string op, Action<Utf8JsonWriter>? args, Func<JsonElement, T> map, CancellationToken ct)
    {
        await EnterAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await ExecuteLockedAsync(op, args, ct).ConfigureAwait(false);
            return map(result);
        }
        finally
        {
            _gate.Release();
        }
    }

    private Task RunAsync(string op, Action<Utf8JsonWriter>? args, CancellationToken ct) =>
        RunAsync(op, args, static _ => true, ct);

    /// <summary>Send an arbitrary operation (tests: fake-worker controls, protocol probes).</summary>
    internal Task<JsonElement> SendRawAsync(string op, Action<Utf8JsonWriter>? args, CancellationToken ct = default) =>
        RunAsync(op, args, static r => r, ct);

    /// <summary>
    /// Send one request (gate held): start/restore the worker if needed, commit the records to the
    /// journal, raise <see cref="EventsCommitted"/>, and return the result.
    /// </summary>
    private async Task<JsonElement> ExecuteLockedAsync(string op, Action<Utf8JsonWriter>? args, CancellationToken ct)
    {
        var worker = await EnsureWorkerAsync(ct).ConfigureAwait(false);
        long now = TimeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        WorkerResponse response;
        try
        {
            response = await SendToAsync(worker, op, now, args, _commandTimeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is BpmEngineException or OperationCanceledException)
        {
            if (ex is BpmEngineException { ErrorCode: not BpmEngineErrorCode.Disposed })
                _logger.LogWarning(ex, "The nanobpm worker failed during '{Operation}'; it will be restarted from the journal.", op);
            Discard(worker);
            throw;
        }

        if (!response.Ok)
        {
            var code = Protocol.MapErrorCode(response.ErrorCode);
            if (code == BpmEngineErrorCode.Internal)
            {
                _logger.LogError("The nanobpm worker reported an internal error during '{Operation}': {Message}. Restarting it from the journal.", op, response.ErrorMessage);
                Discard(worker);
            }
            throw new BpmEngineException(
                $"{op} failed ({response.ErrorCode ?? "no error code"}): {response.ErrorMessage ?? "no message"}", code);
        }

        if (response.Records.Count > 0)
            await CommitAsync(worker, op, response.Records, now).ConfigureAwait(false);
        return response.Result;
    }

    private async Task CommitAsync(WorkerProcess worker, string op, IReadOnlyList<string> raw, long now)
    {
        var records = new JournalRecord[raw.Count];
        long expected = LastSeq;
        try
        {
            for (int i = 0; i < raw.Count; i++)
            {
                long seq = RecordInspector.ReadSeq(raw[i]) ?? expected + 1;
                if (seq != expected + 1)
                    throw new BpmEngineException(
                        $"The worker sent record seq {seq} after seq {expected}; sequence numbers must be contiguous.",
                        BpmEngineErrorCode.ProtocolError);
                expected = seq;
                records[i] = new JournalRecord(seq, raw[i]);
            }
        }
        catch (BpmEngineException ex)
        {
            _logger.LogError(ex, "The nanobpm worker sent invalid journal records during '{Operation}'; restarting it from the journal.", op);
            Discard(worker);
            throw;
        }

        try
        {
            await Journal.AppendAsync(records, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The journal append failed during '{Operation}'; restarting the worker from the journal.", op);
            Discard(worker);
            try
            {
                await EnsureWorkerAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception restartError)
            {
                _logger.LogError(restartError, "Restarting the nanobpm worker after the journal failure failed; the next call will retry.");
            }
            throw new BpmEngineException(
                $"The events of '{op}' could not be written to the journal: {ex.Message}. The worker was restarted from the journal, so the engine state matches what the journal holds.",
                BpmEngineErrorCode.JournalFailure, ex);
        }

        Interlocked.Exchange(ref _lastSeq, expected);
        RaiseEventsCommitted(op, records, now);
    }

    private void RaiseEventsCommitted(string op, JournalRecord[] records, long now)
    {
        var handlers = EventsCommitted;
        if (handlers is null)
            return;
        var args = new EventsCommittedEventArgs(op, records, () => RecordInspector.ParseEvents(records, now));
        foreach (var handler in handlers.GetInvocationList().Cast<EventHandler<EventsCommittedEventArgs>>())
        {
            try
            {
                handler(this, args);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An EventsCommitted handler threw; the events are committed regardless.");
            }
        }
    }

    // ------------------------------------------------------------------ timer loop

    private async Task TimerLoopAsync(TimeSpan interval)
    {
        var stop = _stopping.Token;
        bool first = true;
        while (true)
        {
            // Register the next delay before announcing the iteration, so that a test advancing a
            // fake clock right after the announcement is never missed.
            var delay = TimeProvider.DelayAsync(interval, stop);
            if (!first)
                TimerLoopIterated?.Invoke(this, EventArgs.Empty);
            first = false;
            try
            {
                await delay.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                await TickAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (BpmEngineException ex) when (ex.ErrorCode == BpmEngineErrorCode.Disposed)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "The background timer tick failed; it will run again at the next interval.");
            }
        }
    }

    // ------------------------------------------------------------------ job workers

    /// <summary>
    /// Start a <see cref="JobWorker"/> that activates jobs of <paramref name="type"/> and runs
    /// <paramref name="handler"/> for each: the value it returns completes the job with those
    /// variables (null = none); a <see cref="BpmnErrorException"/> throws a BPMN error; any other
    /// exception fails the job with one retry less.
    /// </summary>
    public JobWorker CreateJobWorker(string type, Func<ActivatedJob, CancellationToken, Task<object?>> handler, JobWorkerOptions? options = null)
    {
        var worker = new JobWorker(this, type, handler, options ?? new JobWorkerOptions(), _logger);
        lock (_jobWorkers)
        {
            ThrowIfDisposed();
            _jobWorkers.Add(worker);
        }
        worker.Start();
        return worker;
    }

    /// <summary>
    /// Start a <see cref="JobWorker"/> whose handler completes jobs without variables (see the
    /// other overload for the outcome rules).
    /// </summary>
    public JobWorker CreateJobWorker(string type, Func<ActivatedJob, CancellationToken, Task> handler, JobWorkerOptions? options = null)
    {
        if (handler is null)
            throw new ArgumentNullException(nameof(handler));
        return CreateJobWorker(type, async (job, ct) =>
        {
            await handler(job, ct).ConfigureAwait(false);
            return null;
        }, options);
    }

    internal void Unregister(JobWorker worker)
    {
        lock (_jobWorkers)
            _jobWorkers.Remove(worker);
    }

    // ------------------------------------------------------------------ dispose

    /// <summary>
    /// Stop the timer loop and the job workers, wait (up to <see cref="BpmEngineOptions.ShutdownTimeout"/>)
    /// for a running call, ask the worker to shut down, and kill it if it does not exit in time.
    /// Idempotent; later calls fail with <see cref="BpmEngineErrorCode.Disposed"/>.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) == 0)
            _ = DisposeCoreAsync();
        return new ValueTask(_disposed.Task);
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            _stopping.Cancel();
            JobWorker[] workers;
            lock (_jobWorkers)
                workers = _jobWorkers.ToArray();
            foreach (var w in workers)
                w.Abort();

            if (!await _gate.WaitAsync(_shutdownTimeout).ConfigureAwait(false))
            {
                // A call is still running: kill its worker so that it fails with Disposed.
                Volatile.Read(ref _lastStarted)?.KillForDispose();
                await _gate.WaitAsync().ConfigureAwait(false);
            }
            try
            {
                var worker = Interlocked.Exchange(ref _worker, null);
                if (worker is not null)
                {
                    var frame = _writer.Build(Interlocked.Increment(ref _nextId), "shutdown", null, null).ToArray();
                    await worker.DisposeAsync(frame, _shutdownTimeout).ConfigureAwait(false);
                }
            }
            finally
            {
                _gate.Release();
            }

            await _timerLoop.ConfigureAwait(false);
            if (workers.Length > 0)
            {
                var all = Task.WhenAll(workers.Select(w => w.Completion));
                await Task.WhenAny(all, Task.Delay(_shutdownTimeout)).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Disposing the BPMN engine failed.");
        }
        finally
        {
            _disposed.TrySetResult(true);
        }
    }
}
