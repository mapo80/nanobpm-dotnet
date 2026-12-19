using System;

namespace NanoBpm.DotNet;

/// <summary>Why a <see cref="BpmEngine"/> operation failed.</summary>
public enum BpmEngineErrorCode
{
    // ---- reported by the worker (protocol error codes, mapped 1:1) ----

    /// <summary>The worker could not understand the request (<c>BAD_REQUEST</c>).</summary>
    BadRequest,

    /// <summary>A well-formed request carried an invalid value (<c>INVALID_ARGUMENT</c>).</summary>
    InvalidArgument,

    /// <summary>The BPMN or DMN document could not be parsed (<c>PARSE_ERROR</c>).</summary>
    ParseError,

    /// <summary>Unknown key, process id or decision id (<c>NOT_FOUND</c>).</summary>
    NotFound,

    /// <summary>The engine rejected the command, e.g. the job is not activated (<c>REJECTED</c>).</summary>
    Rejected,

    /// <summary>The operation is not allowed in the worker's current state (<c>INVALID_STATE</c>).</summary>
    InvalidState,

    /// <summary>Unexpected failure inside the worker (<c>INTERNAL</c>); the worker is restarted from the journal.</summary>
    Internal,

    // ---- detected by the host ----

    /// <summary>The <c>nanobpm_worker</c> executable could not be found.</summary>
    WorkerNotFound,

    /// <summary>The worker process could not be started or did not complete the <c>hello</c> handshake.</summary>
    WorkerStartFailed,

    /// <summary>The worker process died during the call; it is restarted from the journal on the next call.</summary>
    WorkerCrashed,

    /// <summary>The worker did not answer within the configured timeout; it was killed and is restarted from the journal.</summary>
    Timeout,

    /// <summary>The worker broke the wire protocol (malformed frame, wrong id…); it was killed and is restarted.</summary>
    ProtocolError,

    /// <summary>The journal could not be read or written; the worker is restarted from the journal.</summary>
    JournalFailure,

    /// <summary>The engine has been disposed.</summary>
    Disposed
}

/// <summary>An operation of the <see cref="BpmEngine"/> failed.</summary>
public class BpmEngineException : Exception
{
    /// <summary>Create an exception with an error code.</summary>
    public BpmEngineException(string message, BpmEngineErrorCode errorCode)
        : base(message)
    {
        ErrorCode = errorCode;
    }

    /// <summary>Create an exception with an error code and the exception that caused it.</summary>
    public BpmEngineException(string message, BpmEngineErrorCode errorCode, Exception? innerException)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
    }

    /// <summary>Create an exception with an error code and the worker's stderr tail.</summary>
    public BpmEngineException(string message, BpmEngineErrorCode errorCode, Exception? innerException, string? workerStderr)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
        WorkerStderr = string.IsNullOrEmpty(workerStderr) ? null : workerStderr;
    }

    /// <summary>What went wrong.</summary>
    public BpmEngineErrorCode ErrorCode { get; }

    /// <summary>
    /// The last bytes (at most 64 KiB) the worker wrote to its standard error, when the failure
    /// involves the worker process (start-up failure, crash, timeout, protocol error); otherwise null.
    /// </summary>
    public string? WorkerStderr { get; }
}

/// <summary>
/// Thrown by a <see cref="JobWorker"/> handler to raise a BPMN error for the job: the worker calls
/// <see cref="BpmEngine.ThrowErrorAsync"/> instead of failing the job, so an error boundary event
/// with a matching <see cref="ErrorCode"/> can catch it.
/// </summary>
public class BpmnErrorException : Exception
{
    /// <summary>Raise the BPMN error <paramref name="errorCode"/>.</summary>
    /// <param name="errorCode">The BPMN error code matched by error boundary/start events.</param>
    /// <param name="message">Optional human-readable message.</param>
    /// <param name="variables">Optional variables (a JSON object) set when the error is thrown.</param>
    public BpmnErrorException(string errorCode, string? message = null, object? variables = null)
        : base(message ?? "BPMN error " + errorCode)
    {
        if (string.IsNullOrEmpty(errorCode))
            throw new ArgumentException("The BPMN error code must not be empty.", nameof(errorCode));
        ErrorCode = errorCode;
        ErrorMessage = message;
        Variables = variables;
    }

    /// <summary>The BPMN error code.</summary>
    public string ErrorCode { get; }

    /// <summary>The message passed to the constructor (null when none).</summary>
    public string? ErrorMessage { get; }

    /// <summary>Variables to set with the error (null when none).</summary>
    public object? Variables { get; }
}
