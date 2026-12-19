using System;
using System.Collections.Generic;

namespace NanoBpm.DotNet;

/// <summary>The result of <see cref="BpmEngine.DeployAsync"/>.</summary>
public sealed class Deployment
{
    /// <summary>The process definitions registered (one per BPMN process; a duplicate deploy may return the existing version).</summary>
    public IReadOnlyList<DeployedProcess> Processes { get; init; } = Array.Empty<DeployedProcess>();

    /// <summary>The decisions registered (DMN deployments).</summary>
    public IReadOnlyList<DeployedDecision> Decisions { get; init; } = Array.Empty<DeployedDecision>();
}

/// <summary>A deployed BPMN process definition.</summary>
public sealed class DeployedProcess
{
    /// <summary>The BPMN process id (<c>&lt;process id="…"&gt;</c>).</summary>
    public string BpmnProcessId { get; init; } = "";

    /// <summary>Version of this definition (1, 2, … per process id).</summary>
    public int Version { get; init; }

    /// <summary>Unique key of this definition.</summary>
    public long ProcessDefinitionKey { get; init; }
}

/// <summary>A deployed DMN decision.</summary>
public sealed class DeployedDecision
{
    /// <summary>The decision id (<c>&lt;decision id="…"&gt;</c>).</summary>
    public string DecisionId { get; init; } = "";

    /// <summary>Version of this decision.</summary>
    public int Version { get; init; }

    /// <summary>Unique key of this decision.</summary>
    public long DecisionKey { get; init; }
}
