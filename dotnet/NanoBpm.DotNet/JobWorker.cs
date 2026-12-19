using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NanoBpm.DotNet.Internal;

namespace NanoBpm.DotNet;

/// <summary>
/// Polls the engine for jobs of one type and runs a handler for each (created by
/// <see cref="BpmEngine.CreateJobWorker(string, Func{ActivatedJob, CancellationToken, Task{object}}, JobWorkerOptions)"/>).
/// </summary>
/// <remarks>
/// <para>Handler outcome: returning completes the job with the returned variables (null = none);
/// throwing <see cref="BpmnErrorException"/> throws a BPMN error; throwing anything else fails the
/// job with <c>retries - 1</c> and <see cref="JobWorkerOptions.RetryBackOff"/>.</para>
/// <para>At most <see cref="JobWorkerOptions.MaxConcurrency"/> handlers run at once. When a poll
/// finds no job the worker waits <see cref="JobWorkerOptions.PollInterval"/> on the engine's
/// TimeProvider.</para>
/// </remarks>
public sealed class JobWorker : IAsyncDisposable
{
    private readonly BpmEngine _engine;
    private readonly Func<ActivatedJob, CancellationToken, Task<object?>> _handler;
    private readonly ILogger _logger;
    private readonly int _maxJobsPerPoll;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _jobTimeout;
    private readonly string _workerName;
    private readonly TimeSpan? _retryBackOff;
    private readonly SemaphoreSlim _slots;
    private readonly CancellationTokenSource _stopPolling = new();
    private readonly CancellationTokenSource _abortHandlers = new();
    private readonly HashSet<Task> _running = new();
    private readonly TaskCompletionSource<bool> _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _loop = Task.CompletedTask;
    private long _completed;
    private long _failed;
    private long _errored;
    private int _stopState;

    internal JobWorker(BpmEngine engine, string type, Func<ActivatedJob, CancellationToken, Task<object?>> handler, JobWorkerOptions options, ILogger logger)
    {
        if (string.IsNullOrEmpty(type))
            throw new ArgumentException("The job type must not be empty.", nameof(type));
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        if (options.MaxJobsPerPoll < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxJobsPerPoll must be at least 1.");
        if (options.MaxConcurrency < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxConcurrency must be at least 1.");
        if (options.PollInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "PollInterval must be positive.");
        if (options.JobTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "JobTimeout must be positive.");
        if (string.IsNullOrEmpty(options.WorkerName))
            throw new ArgumentException("WorkerName must not be empty.", nameof(options));
        if (options.RetryBackOff is TimeSpan b && b < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "RetryBackOff must not be negative.");

        _engine = engine;
        _logger = logger;
        Type = type;
        _maxJobsPerPoll = options.MaxJobsPerPoll;
        _pollInterval = options.PollInterval;
        _jobTimeout = options.JobTimeout;
        _workerName = options.WorkerName;
        _retryBackOff = options.RetryBackOff;
        _slots = new SemaphoreSlim(options.MaxConcurrency, options.MaxConcurrency);
    }

    /// <summary>The job type this worker handles.</summary>
    public string Type { get; }

    /// <summary>Jobs completed (handler returned and the completion was accepted).</summary>
    public long Completed => Interlocked.Read(ref _completed);

    /// <summary>Jobs failed (handler threw, or returned invalid variables, and the failure was accepted).</summary>
    public long Failed => Interlocked.Read(ref _failed);

    /// <summary>BPMN errors thrown (handler threw <see cref="BpmnErrorException"/> and the error was accepted).</summary>
    public long Errored => Interlocked.Read(ref _errored);

    /// <summary>Completes when the worker has stopped.</summary>
    internal Task Completion => _stopped.Task;

    /// <summary>Start polling (runs synchronously up to the first wait).</summary>
    internal void Start() => _loop = LoopAsync();

    private async Task LoopAsync()
    {
        var stop = _stopPolling.Token;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await _slots.WaitAsync(stop).ConfigureAwait(false);
                int free = 1;
                while (free < _maxJobsPerPoll && _slots.Wait(0))
                    free++;

                IReadOnlyList<ActivatedJob> jobs;
                try
                {
                    // Never cancel a poll half-way: that would kill (and restart) the worker.
                    jobs = await _engine.ActivateJobsAsync(Type, _workerName, free, _jobTimeout, CancellationToken.None).ConfigureAwait(false);
                }
                catch (BpmEngineException ex) when (ex.ErrorCode == BpmEngineErrorCode.Disposed)
                {
                    _slots.Release(free);
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Job worker '{Type}' could not activate jobs; retrying after the poll interval.", Type);
                    jobs = Array.Empty<ActivatedJob>();
                }

                if (jobs.Count < free)
                    _slots.Release(free - jobs.Count);
                foreach (var job in jobs)
                    Track(RunHandlerAsync(job));
                if (jobs.Count == 0)
                    await _engine.TimeProvider.DelayAsync(_pollInterval, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // StopAsync / engine dispose.
        }
    }

    private void Track(Task task)
    {
        lock (_running)
            _running.Add(task);
        _ = task.ContinueWith(t =>
        {
            lock (_running)
                _running.Remove(t);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task RunHandlerAsync(ActivatedJob job)
    {
        try
        {
            await Task.Yield(); // never run user code on the polling loop
            object? variables;
            try
            {
                variables = await _handler(job, _abortHandlers.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_abortHandlers.IsCancellationRequested)
            {
                return; // abandoned on engine dispose: the job lock expires and the job is retried
            }
            catch (BpmnErrorException error)
            {
                if (await ReportAsync(job, "throw a BPMN error for", () => _engine.ThrowErrorAsync(job.Key, error.ErrorCode, error.ErrorMessage, error.Variables)).ConfigureAwait(false))
                    Interlocked.Increment(ref _errored);
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Job worker '{Type}': the handler failed for job {JobKey}.", Type, job.Key);
                await FailAsync(job, ex.Message).ConfigureAwait(false);
                return;
            }

            try
            {
                if (await ReportAsync(job, "complete", () => _engine.CompleteJobAsync(job.Key, variables)).ConfigureAwait(false))
                    Interlocked.Increment(ref _completed);
            }
            catch (ArgumentException ex)
            {
                _logger.LogWarning(ex, "Job worker '{Type}': the handler returned invalid variables for job {JobKey}.", Type, job.Key);
                await FailAsync(job, ex.Message).ConfigureAwait(false);
            }
        }
        finally
        {
            _slots.Release();
        }
    }

    private async Task FailAsync(ActivatedJob job, string message)
    {
        int retries = Math.Max(0, job.Retries - 1);
        if (await ReportAsync(job, "fail", () => _engine.FailJobAsync(job.Key, retries, message, _retryBackOff)).ConfigureAwait(false))
            Interlocked.Increment(ref _failed);
    }

    /// <summary>Send the outcome; false (logged) when the engine refused it or is gone.</summary>
    private async Task<bool> ReportAsync(ActivatedJob job, string action, Func<Task> report)
    {
        try
        {
            await report().ConfigureAwait(false);
            return true;
        }
        catch (BpmEngineException ex)
        {
            _logger.LogWarning(ex, "Job worker '{Type}' could not {Action} job {JobKey}.", Type, action, job.Key);
            return false;
        }
    }

    /// <summary>
    /// Stop polling and wait for the running handlers to finish and report their outcome.
    /// Idempotent.
    /// </summary>
    public Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopState, 1) == 0)
            _ = StopCoreAsync();
        return _stopped.Task;
    }

    private async Task StopCoreAsync()
    {
        try
        {
            _stopPolling.Cancel();
            await _loop.ConfigureAwait(false);
            Task[] running;
            lock (_running)
            {
                running = new Task[_running.Count];
                _running.CopyTo(running);
            }
            await Task.WhenAll(running).ConfigureAwait(false);
        }
        finally
        {
            _engine.Unregister(this);
            _stopped.TrySetResult(true);
        }
    }

    /// <summary>Engine dispose: cancel the handlers' token and stop.</summary>
    internal void Abort()
    {
        _abortHandlers.Cancel();
        _ = StopAsync();
    }

    /// <summary>Same as <see cref="StopAsync"/>.</summary>
    public ValueTask DisposeAsync() => new(StopAsync());
}
