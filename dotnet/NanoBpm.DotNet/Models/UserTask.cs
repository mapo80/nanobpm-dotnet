using System;
using System.Collections.Generic;

namespace NanoBpm.DotNet;

/// <summary>A user task waiting for a person.</summary>
public sealed class UserTask : VariableScope
{
    /// <summary>The user task key.</summary>
    public long Key { get; init; }

    /// <summary>The process instance key.</summary>
    public long InstanceKey { get; init; }

    /// <summary>The element instance key of the task.</summary>
    public long ElementInstanceKey { get; init; }

    /// <summary>The BPMN element id.</summary>
    public string ElementId { get; init; } = "";

    /// <summary>The process id.</summary>
    public string BpmnProcessId { get; init; } = "";

    /// <summary>The task name (null when none).</summary>
    public string? Name { get; init; }

    /// <summary>Engine state (e.g. <c>CREATED</c>).</summary>
    public string State { get; init; } = "";

    /// <summary>The assignee (null when unassigned).</summary>
    public string? Assignee { get; init; }

    /// <summary>Candidate groups.</summary>
    public IReadOnlyList<string> CandidateGroups { get; init; } = Array.Empty<string>();

    /// <summary>Candidate users.</summary>
    public IReadOnlyList<string> CandidateUsers { get; init; } = Array.Empty<string>();

    /// <summary>Due date as produced by the process (ISO 8601), or null.</summary>
    public string? DueDate { get; init; }

    /// <summary>Follow-up date as produced by the process (ISO 8601), or null.</summary>
    public string? FollowUpDate { get; init; }

    /// <summary>Priority, or null.</summary>
    public int? Priority { get; init; }

    /// <summary>The linked form, or null.</summary>
    public string? FormKey { get; init; }

    /// <summary>When the task was created (engine clock), when known.</summary>
    public DateTimeOffset? CreatedAt { get; init; }
}
