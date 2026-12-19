using System;
using System.Collections.Generic;
using System.Text.Json;

namespace NanoBpm.DotNet;

/// <summary>A job as listed in the <see cref="EngineSnapshot"/> (not necessarily activated).</summary>
public sealed class Job
{
    /// <summary>The job key.</summary>
    public long Key { get; init; }

    /// <summary>The job type.</summary>
    public string Type { get; init; } = "";

    /// <summary>The process instance key.</summary>
    public long InstanceKey { get; init; }

    /// <summary>The element instance key of the task.</summary>
    public long ElementInstanceKey { get; init; }

    /// <summary>The BPMN element id.</summary>
    public string ElementId { get; init; } = "";

    /// <summary>
    /// Engine state: <c>CREATED</c> (activatable, possibly after a retry back-off),
    /// <c>ACTIVATED</c>, <c>FAILED</c> (no retries left, incident open), <c>ERROR_THROWN</c>
    /// (uncaught BPMN error, incident open).
    /// </summary>
    public string State { get; init; } = "";

    /// <summary>Retries left.</summary>
    public int Retries { get; init; }

    /// <summary>The worker that activated it (null when not activated).</summary>
    public string? Worker { get; init; }

    /// <summary>When the activation lock expires (null when not activated).</summary>
    public DateTimeOffset? Deadline { get; init; }

    /// <summary>The last failure message (null when none).</summary>
    public string? ErrorMessage { get; init; }
}

/// <summary>An open incident: an instance stopped on an error that needs attention.</summary>
public sealed class Incident
{
    /// <summary>The incident key (see <see cref="BpmEngine.ResolveIncidentAsync"/>).</summary>
    public long Key { get; init; }

    /// <summary>The process instance key.</summary>
    public long InstanceKey { get; init; }

    /// <summary>The element instance where it happened (null when none).</summary>
    public long? ElementInstanceKey { get; init; }

    /// <summary>The BPMN element id where it happened.</summary>
    public string? ElementId { get; init; }

    /// <summary>The job involved (null when none).</summary>
    public long? JobKey { get; init; }

    /// <summary>Incident type (e.g. <c>JOB_NO_RETRIES</c>).</summary>
    public string? Type { get; init; }

    /// <summary>Error message.</summary>
    public string? Message { get; init; }

    /// <summary>When the incident was raised (engine clock), when known.</summary>
    public DateTimeOffset? CreatedAt { get; init; }
}

/// <summary>A pending timer (timer events, timer boundary events).</summary>
/// <remarks>Named <c>EngineTimer</c> rather than <c>Timer</c> to avoid clashing with <see cref="System.Threading.Timer"/>.</remarks>
public sealed class EngineTimer
{
    /// <summary>The timer key.</summary>
    public long Key { get; init; }

    /// <summary>The process instance key (null for timer start events).</summary>
    public long? InstanceKey { get; init; }

    /// <summary>The element instance key (null when none).</summary>
    public long? ElementInstanceKey { get; init; }

    /// <summary>The BPMN element id.</summary>
    public string? ElementId { get; init; }

    /// <summary>When it fires (on the next tick at or after this instant).</summary>
    public DateTimeOffset DueAt { get; init; }
}

/// <summary>An instance waiting for a message.</summary>
public sealed class MessageSubscription
{
    /// <summary>The subscription key.</summary>
    public long Key { get; init; }

    /// <summary>The process instance key (null for message start events).</summary>
    public long? InstanceKey { get; init; }

    /// <summary>The element instance the token waits on (for a boundary event, the activity it is attached to).</summary>
    public long? ElementInstanceKey { get; init; }

    /// <summary>The BPMN event element id.</summary>
    public string? ElementId { get; init; }

    /// <summary>The message name.</summary>
    public string MessageName { get; init; } = "";

    /// <summary>The correlation key (null when none).</summary>
    public string? CorrelationKey { get; init; }
}

/// <summary>An instance (or a signal start event) waiting for a signal.</summary>
public sealed class SignalSubscription
{
    /// <summary>The subscription key.</summary>
    public long Key { get; init; }

    /// <summary>The process instance key (null for signal start events).</summary>
    public long? InstanceKey { get; init; }

    /// <summary>The element instance the token waits on (for a boundary event, the activity it is attached to).</summary>
    public long? ElementInstanceKey { get; init; }

    /// <summary>The BPMN event element id.</summary>
    public string? ElementId { get; init; }

    /// <summary>The signal name.</summary>
    public string SignalName { get; init; } = "";
}

/// <summary>Everything the engine currently holds (<see cref="BpmEngine.GetSnapshotAsync"/>).</summary>
public sealed class EngineSnapshot
{
    /// <summary>The engine clock.</summary>
    public DateTimeOffset Clock { get; init; }

    /// <summary>Sequence number of the last event.</summary>
    public long Seq { get; init; }

    /// <summary>Process instances (active ones, plus ended ones not yet evicted).</summary>
    public IReadOnlyList<ProcessInstance> Instances { get; init; } = Array.Empty<ProcessInstance>();

    /// <summary>Open jobs.</summary>
    public IReadOnlyList<Job> Jobs { get; init; } = Array.Empty<Job>();

    /// <summary>Open user tasks.</summary>
    public IReadOnlyList<UserTask> UserTasks { get; init; } = Array.Empty<UserTask>();

    /// <summary>Open incidents.</summary>
    public IReadOnlyList<Incident> Incidents { get; init; } = Array.Empty<Incident>();

    /// <summary>Pending timers.</summary>
    public IReadOnlyList<EngineTimer> Timers { get; init; } = Array.Empty<EngineTimer>();

    /// <summary>Open message subscriptions.</summary>
    public IReadOnlyList<MessageSubscription> MessageSubscriptions { get; init; } = Array.Empty<MessageSubscription>();

    /// <summary>Open signal subscriptions.</summary>
    public IReadOnlyList<SignalSubscription> SignalSubscriptions { get; init; } = Array.Empty<SignalSubscription>();
}

/// <summary>A sequence flow an instance went through.</summary>
public sealed class TakenSequenceFlow
{
    /// <summary>The sequence flow id (null when the flow has none).</summary>
    public string? Id { get; init; }

    /// <summary>Source element id.</summary>
    public string From { get; init; } = "";

    /// <summary>Target element id.</summary>
    public string To { get; init; } = "";
}

/// <summary>The path an instance took (<see cref="BpmEngine.GetHistoryAsync"/>), e.g. to highlight a diagram.</summary>
public sealed class InstanceHistory
{
    /// <summary>Completed element ids, in order (an id repeats for loops and multi-instance).</summary>
    public IReadOnlyList<string> CompletedElementIds { get; init; } = Array.Empty<string>();

    /// <summary>Currently active element ids.</summary>
    public IReadOnlyList<string> ActiveElementIds { get; init; } = Array.Empty<string>();

    /// <summary>Sequence flows taken, in order.</summary>
    public IReadOnlyList<TakenSequenceFlow> TakenSequenceFlows { get; init; } = Array.Empty<TakenSequenceFlow>();

    /// <summary>Element ids with an incident.</summary>
    public IReadOnlyList<string> IncidentElementIds { get; init; } = Array.Empty<string>();
}

/// <summary>Counters of the engine (<see cref="BpmEngine.GetStatsAsync"/>).</summary>
public sealed class EngineStats
{
    /// <summary>Sequence number of the last event.</summary>
    public long Seq { get; init; }

    /// <summary>The engine clock.</summary>
    public DateTimeOffset Clock { get; init; }

    /// <summary>Instances held (any state).</summary>
    public long Instances { get; init; }

    /// <summary>Active instances.</summary>
    public long ActiveInstances { get; init; }

    /// <summary>Open jobs.</summary>
    public long Jobs { get; init; }

    /// <summary>Open user tasks.</summary>
    public long UserTasks { get; init; }

    /// <summary>Pending timers.</summary>
    public long Timers { get; init; }

    /// <summary>Open incidents.</summary>
    public long Incidents { get; init; }
}

/// <summary>One engine event, as committed to the journal.</summary>
public sealed class EngineEvent
{
    /// <summary>Sequence number.</summary>
    public long Seq { get; init; }

    /// <summary>Engine clock when the event was applied.</summary>
    public DateTimeOffset Now { get; init; }

    /// <summary>Event type (e.g. <c>ProcessInstanceCreated</c>); empty when the record carries none.</summary>
    public string Type { get; init; } = "";

    /// <summary>The event's data.</summary>
    public JsonElement Payload { get; init; }

    /// <summary>The journal record, verbatim.</summary>
    public string Json { get; init; } = "";
}

/// <summary>Data of <see cref="BpmEngine.EventsCommitted"/>.</summary>
public sealed class EventsCommittedEventArgs : EventArgs
{
    private readonly Func<IReadOnlyList<EngineEvent>> _parse;
    private IReadOnlyList<EngineEvent>? _events;

    internal EventsCommittedEventArgs(string operation, IReadOnlyList<JournalRecord> records, Func<IReadOnlyList<EngineEvent>> parse)
    {
        Operation = operation;
        Records = records;
        _parse = parse;
    }

    /// <summary>The protocol operation that produced the events (e.g. <c>createInstance</c>, <c>tick</c>).</summary>
    public string Operation { get; }

    /// <summary>The records just appended to the journal, in order.</summary>
    public IReadOnlyList<JournalRecord> Records { get; }

    /// <summary>The records parsed as events (parsed on first access).</summary>
    public IReadOnlyList<EngineEvent> Events
    {
        get
        {
            var events = _events;
            if (events is null)
            {
                events = _parse();
                _events = events;
            }
            return events;
        }
    }
}
