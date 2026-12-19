using System;
using System.Collections.Generic;

namespace NanoBpm.DotNet;

/// <summary>State of a process instance.</summary>
public enum ProcessInstanceState
{
    /// <summary>Running.</summary>
    Active,

    /// <summary>Reached an end event.</summary>
    Completed,

    /// <summary>Canceled (<see cref="BpmEngine.CancelInstanceAsync"/> or a terminate end event).</summary>
    Canceled,

    /// <summary>Stopped on an incident; resolve it to continue.</summary>
    Incident,

    /// <summary>A state this version of the library does not know.</summary>
    Unknown
}

/// <summary>A process instance.</summary>
public sealed class ProcessInstance : VariableScope
{
    /// <summary>The instance key.</summary>
    public long Key { get; init; }

    /// <summary>The process id.</summary>
    public string BpmnProcessId { get; init; } = "";

    /// <summary>The process definition version.</summary>
    public int Version { get; init; }

    /// <summary>The process definition key, when known (returned by <see cref="BpmEngine.CreateInstanceAsync"/>).</summary>
    public long? ProcessDefinitionKey { get; init; }

    /// <summary>Current state.</summary>
    public ProcessInstanceState State { get; init; }

    /// <summary>Business identifier given at creation (null when none).</summary>
    public string? BusinessId { get; init; }

    /// <summary>Tags given at creation.</summary>
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();

    /// <summary>The calling instance, for a call-activity child instance; otherwise null.</summary>
    public long? ParentInstanceKey { get; init; }

    /// <summary>When the instance was created (engine clock), when known.</summary>
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>Ids of the BPMN elements currently active (waiting tasks, events…).</summary>
    public IReadOnlyList<string> ActiveElementIds { get; init; } = Array.Empty<string>();

    /// <summary>True when the instance is completed or canceled.</summary>
    public bool IsEnded => State is ProcessInstanceState.Completed or ProcessInstanceState.Canceled;
}
