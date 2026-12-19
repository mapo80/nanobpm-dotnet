using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace NanoBpm.DotNet.Internal;

/// <summary>
/// One <c>nanobpm_worker</c> process: request/response exchange, bounded stderr capture, and
/// crash / timeout / cancellation handling.
///
/// <para>Native code never runs in the host: if the worker aborts or is killed, the host only
/// sees end of stream on stdout. A worker that failed in any way is marked faulted and never
/// reused (the engine starts a new one and restores it from the journal). The worker exits by
/// itself when its stdin closes, so it cannot outlive the host.</para>
///
/// <para>Not thread-safe: the engine sends one request at a time.</para>
/// </summary>
internal sealed class WorkerProcess
{
    /// <summary>Bytes of stderr kept for error messages.</summary>
    internal const int StderrTailBytes = 64 * 1024;

    private static readonly TimeSpan ExitInfoWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StderrFlushWait = TimeSpan.FromMilliseconds(500);

    private readonly Process _process;
    private readonly Stream _stdin;
    private readonly Stream _stdout;
    private readonly StderrTail _stderr = new(StderrTailBytes);
    private readonly Task _stderrPump;
    private readonly byte[] _header = new byte[Protocol.HeaderSize];
    private readonly TaskCompletionSource<bool> _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _faulted;
    private volatile bool _killedByDispose;
    private int _disposeState;

    private WorkerProcess(Process process, string path)
    {
        _process = process;
        Path = path;
        ProcessId = process.Id;
        _stdin = process.StandardInput.BaseStream;
        _stdout = new BufferedStream(process.StandardOutput.BaseStream, 64 * 1024);
        _stderrPump = Task.Run(() => _stderr.DrainAsync(process.StandardError.BaseStream));
    }

    /// <summary>Executable path.</summary>
    public string Path { get; }

    /// <summary>Operating system id of the worker process.</summary>
    public int ProcessId { get; }

    /// <summary>The retained tail of the worker's stderr.</summary>
    public string StderrTail => _stderr.ToString();

    /// <summary>Whether the worker can take a request: running, not faulted, not disposed.</summary>
    public bool IsAlive
    {
        get
        {
            if (_faulted || Volatile.Read(ref _disposeState) != 0)
                return false;
            return !HasExited();
        }
    }

    /// <summary>Start the process (no handshake).</summary>
    /// <exception cref="BpmEngineException">The process cannot be started (WorkerStartFailed).</exception>
    public static WorkerProcess Start(string path, IReadOnlyDictionary<string, string?>? environment)
    {
        var psi = new ProcessStartInfo
        {
            FileName = path,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (environment is not null)
        {
            foreach (var pair in environment)
            {
                if (pair.Value is null)
                    psi.Environment.Remove(pair.Key);
                else
                    psi.Environment[pair.Key] = pair.Value;
            }
        }

        Process? process;
        try
        {
            process = Process.Start(psi);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            throw new BpmEngineException(
                $"Failed to start the worker process '{path}': {ex.Message}", BpmEngineErrorCode.WorkerStartFailed, ex);
        }
        if (process is null)
            throw new BpmEngineException($"Failed to start the worker process '{path}'", BpmEngineErrorCode.WorkerStartFailed);
        return new WorkerProcess(process, path);
    }

    /// <summary>
    /// Send one request frame and read its response.
    /// </summary>
    /// <exception cref="BpmEngineException">
    /// WorkerCrashed (end of stream / broken pipe), Timeout (killed after <paramref name="timeout"/>),
    /// ProtocolError (out-of-step or malformed answer; killed), Disposed (killed by dispose).
    /// After any of them the worker is faulted.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled; the worker was killed.</exception>
    public async Task<WorkerResponse> SendAsync(ReadOnlyMemory<byte> frame, long id, TimeSpan timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Exception? error = null;
        using var guard = new AbortGuard(this, timeout, ct);
        try
        {
            // The pipe I/O itself is synchronous on purpose: one request is in flight at a time,
            // the worker answers in well under a millisecond, and asynchronous pipe reads cost
            // several thread-pool hops per frame (measured 5-7x slower per request on macOS under
            // load). The round trip runs on one thread-pool thread (a single hop), so the caller
            // gets its task back at once and never blocks. A hung worker cannot hold that thread
            // for long: the timeout and cancellation kill it, which ends the read.
            byte[]? payload = await Task.Run(() => RoundTrip(frame)).ConfigureAwait(false);
            if (payload is not null)
            {
                var response = WorkerResponse.Parse(payload);
                if (response.Id != id)
                    throw new WorkerProtocolException(string.Format(CultureInfo.InvariantCulture,
                        "expected the answer to request {0}, the worker answered request {1}", id, response.Id));
                // If a timeout or cancellation fired after the answer was complete, the worker
                // has been killed: report the abort (nothing was committed, so it never happened).
                if (guard.Disarm())
                    return response;
            }
        }
        catch (Exception ex) when (IsCommunicationFailure(ex))
        {
            error = ex;
        }

        // The worker died, was killed, or is out of step: it can't serve another request.
        Kill();
        guard.Dispose(); // waits for a running abort callback, so Reason is final
        switch (guard.Reason)
        {
            case AbortGuard.Canceled:
                throw new OperationCanceledException("The operation was canceled; the worker process was killed and will be restarted from the journal.", ct);
            case AbortGuard.TimedOut:
                throw new BpmEngineException(
                    $"The worker did not answer within {FormatDuration(timeout)}; it was killed and will be restarted from the journal.",
                    BpmEngineErrorCode.Timeout, null, StderrTail);
        }
        if (_killedByDispose)
            throw new BpmEngineException("The engine was disposed while the operation was running.", BpmEngineErrorCode.Disposed);
        if (error is WorkerProtocolException)
            throw new BpmEngineException(
                $"Worker protocol error: {error.Message}. The worker was killed and will be restarted from the journal.",
                BpmEngineErrorCode.ProtocolError, error, StderrTail);
        throw new BpmEngineException(
            $"The worker process exited during the operation; it will be restarted from the journal. {await DescribeExitAsync().ConfigureAwait(false)}",
            BpmEngineErrorCode.WorkerCrashed, error, StderrTail);
    }

    private byte[]? RoundTrip(ReadOnlyMemory<byte> frame)
    {
        var segment = System.Runtime.InteropServices.MemoryMarshal.TryGetArray(frame, out ArraySegment<byte> s)
            ? s
            : new ArraySegment<byte>(frame.ToArray());
        _stdin.Write(segment.Array!, segment.Offset, segment.Count);
        _stdin.Flush();
        return Protocol.ReadFrame(_stdout, _header);
    }

    private static bool IsCommunicationFailure(Exception ex) =>
        ex is IOException or ObjectDisposedException or WorkerProtocolException or InvalidOperationException;

    /// <summary>Kill the worker (and anything it started). Never throws; safe after dispose.</summary>
    public void Kill()
    {
        _faulted = true;
        try
        {
#if NET5_0_OR_GREATER
            _process.Kill(entireProcessTree: true);
#else
            _process.Kill();
#endif
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or AggregateException)
        {
            // Already exited, or the Process object is disposed.
        }
    }

    /// <summary>Kill the worker so that the running request reports <see cref="BpmEngineErrorCode.Disposed"/>.</summary>
    public void KillForDispose()
    {
        _killedByDispose = true;
        Kill();
    }

    /// <summary>
    /// Stop the worker: send <paramref name="shutdownFrame"/> (when not empty and the worker is
    /// healthy), close its stdin, and kill it if it hasn't exited when <paramref name="grace"/>
    /// ends. Idempotent; must not run concurrently with <see cref="SendAsync"/>.
    /// </summary>
    public Task DisposeAsync(ReadOnlyMemory<byte> shutdownFrame, TimeSpan grace)
    {
        if (Interlocked.Exchange(ref _disposeState, 1) == 0)
            _ = DisposeCoreAsync(shutdownFrame, grace);
        return _disposed.Task;
    }

    private async Task DisposeCoreAsync(ReadOnlyMemory<byte> shutdownFrame, TimeSpan grace)
    {
        try
        {
            var clock = Stopwatch.StartNew();
            if (!_faulted && !shutdownFrame.IsEmpty && !HasExited())
            {
                try
                {
                    var write = Protocol.WriteAsync(_stdin, shutdownFrame, CancellationToken.None).AsTask();
                    await Task.WhenAny(write, Task.Delay(grace)).ConfigureAwait(false);
                    if (write.IsCompleted)
                        await _stdin.FlushAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (IsCommunicationFailure(ex))
                {
                    // The worker is gone already.
                }
            }
            try
            {
                // End of stdin also tells the worker to exit.
                _stdin.Dispose();
            }
            catch (Exception ex) when (IsCommunicationFailure(ex))
            {
                // Broken pipe: the worker is gone already.
            }

            if (!await WaitForExitAsync(Remaining(grace, clock)).ConfigureAwait(false))
            {
                Kill();
                await WaitForExitAsync(ExitInfoWait).ConfigureAwait(false);
            }
            await Task.WhenAny(_stderrPump, Task.Delay(StderrFlushWait)).ConfigureAwait(false);
        }
        finally
        {
            _process.Dispose();
            _disposed.TrySetResult(true);
        }
    }

    private static TimeSpan Remaining(TimeSpan grace, Stopwatch clock)
    {
        var left = grace - clock.Elapsed;
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    private bool HasExited()
    {
        try
        {
            return _process.HasExited;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return true;
        }
    }

    /// <summary>Wait for the process to exit; false if it is still running after <paramref name="timeout"/>.</summary>
    private async Task<bool> WaitForExitAsync(TimeSpan timeout)
    {
        try
        {
            if (_process.HasExited)
                return true;
            if (timeout <= TimeSpan.Zero)
                return false;
#if NET5_0_OR_GREATER
            using var cts = new CancellationTokenSource(timeout);
            await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return true;
#else
            var ms = (int)Math.Min(int.MaxValue, timeout.TotalMilliseconds);
            return await Task.Run(() => _process.WaitForExit(ms)).ConfigureAwait(false);
#endif
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return true; // disposed or not associated: nothing to wait for
        }
    }

    /// <summary>"Exit code N. Stderr: …" once the process has exited (bounded wait).</summary>
    public async Task<string> DescribeExitAsync()
    {
        string exit = "It is still running.";
        if (await WaitForExitAsync(ExitInfoWait).ConfigureAwait(false))
        {
            try
            {
                exit = $"Exit code: {_process.ExitCode.ToString(CultureInfo.InvariantCulture)}.";
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                exit = "Exit code unavailable.";
            }
        }
        await Task.WhenAny(_stderrPump, Task.Delay(StderrFlushWait)).ConfigureAwait(false);
        var stderr = _stderr.ToString();
        return stderr.Length == 0 ? exit : $"{exit} Stderr: {stderr}";
    }

    internal static string FormatDuration(TimeSpan t) =>
        t.TotalSeconds >= 1
            ? t.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture) + " s"
            : t.TotalMilliseconds.ToString("0.###", CultureInfo.InvariantCulture) + " ms";

    /// <summary>
    /// Kills the worker when the timeout elapses or the caller's token is cancelled (the protocol
    /// has no way to cancel a request). The first reason wins; <see cref="Disarm"/> stops it once
    /// the answer has arrived.
    /// </summary>
    private sealed class AbortGuard : IDisposable
    {
        public const int None = 0;
        public const int TimedOut = 1;
        public const int Canceled = 2;
        private const int Disarmed = -1;

        private readonly WorkerProcess _owner;
        private readonly CancellationTokenSource? _timer;
        private readonly CancellationTokenRegistration _timerRegistration;
        private readonly CancellationTokenRegistration _cancelRegistration;
        private int _reason;

        public AbortGuard(WorkerProcess owner, TimeSpan timeout, CancellationToken ct)
        {
            _owner = owner;
            if (timeout != System.Threading.Timeout.InfiniteTimeSpan)
            {
                _timer = new CancellationTokenSource(timeout);
                _timerRegistration = _timer.Token.Register(s => ((AbortGuard)s!).Abort(TimedOut), this);
            }
            if (ct.CanBeCanceled)
                _cancelRegistration = ct.Register(s => ((AbortGuard)s!).Abort(Canceled), this);
        }

        public int Reason => Volatile.Read(ref _reason);

        /// <summary>Stop aborting. False if an abort already happened.</summary>
        public bool Disarm() => Interlocked.CompareExchange(ref _reason, Disarmed, None) == None;

        private void Abort(int reason)
        {
            if (Interlocked.CompareExchange(ref _reason, reason, None) == None)
                _owner.Kill();
        }

        public void Dispose()
        {
            _cancelRegistration.Dispose();
            _timerRegistration.Dispose();
            _timer?.Dispose();
        }
    }
}
