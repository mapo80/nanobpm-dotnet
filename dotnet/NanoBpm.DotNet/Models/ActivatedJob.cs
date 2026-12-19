using System;
using System.Collections.Generic;

namespace NanoBpm.DotNet;

/// <summary>A job activated by <see cref="BpmEngine.ActivateJobsAsync"/>: the work a service task asks for.</summary>
public sealed class ActivatedJob : VariableScope
{
    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();

    /// <summary>The job key (use it to complete, fail or throw an error).</summary>
    public long Key { get; init; }

    /// <summary>The job type (<c>zeebe:taskDefinition type</c>).</summary>
    public string Type { get; init; } = "";

    /// <summary>The process instance key.</summary>
    public long InstanceKey { get; init; }

    /// <summary>The element instance key of the task.</summary>
    public long ElementInstanceKey { get; init; }

    /// <summary>The BPMN element id of the task.</summary>
    public string ElementId { get; init; } = "";

    /// <summary>The process id.</summary>
    public string BpmnProcessId { get; init; } = "";

    /// <summary>The process definition key.</summary>
    public long ProcessDefinitionKey { get; init; }

    /// <summary>The process definition version.</summary>
    public int ProcessDefinitionVersion { get; init; }

    /// <summary>The worker name given at activation.</summary>
    public string Worker { get; init; } = "";

    /// <summary>Retries left.</summary>
    public int Retries { get; init; }

    /// <summary>When the activation lock expires (the job becomes available again).</summary>
    public DateTimeOffset Deadline { get; init; }

    /// <summary>The task's custom headers (<c>zeebe:taskHeaders</c>).</summary>
    public IReadOnlyDictionary<string, string> CustomHeaders { get; init; } = NoHeaders;

    /// <summary>Business identifier of the instance (null when none).</summary>
    public string? BusinessId { get; init; }

    /// <summary>Tags of the instance.</summary>
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
}
