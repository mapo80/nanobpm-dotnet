using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NanoBpm.DotNet.Internal;

namespace NanoBpm.DotNet;

public sealed partial class BpmEngine
{
    // ------------------------------------------------------------------ deployment

    /// <summary>Deploy a BPMN process (or a DMN decision) document.</summary>
    /// <param name="xml">The BPMN or DMN XML.</param>
    /// <param name="resourceName">Optional resource name, used in messages (e.g. <c>order.bpmn</c>).</param>
    /// <param name="cancellationToken">Cancels the call (a request already sent kills and restarts the worker).</param>
    /// <exception cref="BpmEngineException">ParseError when the document cannot be parsed.</exception>
    public Task<Deployment> DeployAsync(string xml, string? resourceName = null, CancellationToken cancellationToken = default)
    {
        RequireText(xml, nameof(xml));
        return RunAsync("deploy", w =>
        {
            w.WriteString("xml", xml);
            if (resourceName is not null)
                w.WriteString("name", resourceName);
        }, ModelParser.Deployment, cancellationToken);
    }

    /// <summary>Deploy the BPMN/DMN file at <paramref name="path"/> (its file name is the resource name).</summary>
    public async Task<Deployment> DeployFileAsync(string path, CancellationToken cancellationToken = default)
    {
        RequireText(path, nameof(path));
        string xml;
        using (var reader = new StreamReader(path))
            xml = await reader.ReadToEndAsync().ConfigureAwait(false);
        return await DeployAsync(xml, Path.GetFileName(path), cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ instances

    /// <summary>Start an instance of the latest (or <see cref="CreateInstanceOptions.Version"/>) definition of a process.</summary>
    /// <param name="bpmnProcessId">The process id.</param>
    /// <param name="variables">Initial variables: any value that serializes to a JSON object, or null.</param>
    /// <param name="options">Version, business id and tags.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The instance as it stands after the engine ran it as far as it could (it may already be completed).</returns>
    /// <exception cref="ArgumentException"><paramref name="variables"/> is not a JSON object.</exception>
    /// <exception cref="BpmEngineException">NotFound when no such process is deployed.</exception>
    public async Task<ProcessInstance> CreateInstanceAsync(string bpmnProcessId, object? variables = null,
        CreateInstanceOptions? options = null, CancellationToken cancellationToken = default)
    {
        RequireText(bpmnProcessId, nameof(bpmnProcessId));
        var vars = Serialize(variables);
        await EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var created = await ExecuteLockedAsync("createInstance", w =>
            {
                w.WriteString("bpmnProcessId", bpmnProcessId);
                VariablesSerializer.Write(w, "variables", vars);
                if (options?.Version is int version)
                    w.WriteNumber("version", version);
                if (options?.BusinessId is not null)
                    w.WriteString("businessId", options.BusinessId);
                if (options?.Tags is not null)
                {
                    w.WriteStartArray("tags");
                    foreach (var tag in options.Tags)
                        w.WriteStringValue(tag);
                    w.WriteEndArray();
                }
            }, cancellationToken).ConfigureAwait(false);
            var minimal = ModelParser.CreatedInstance(created);

            // The instance is committed: describe it, but never fail the call because of this.
            try
            {
                var found = await ExecuteLockedAsync("getInstance", w => WriteKey(w, "instanceKey", minimal.Key), CancellationToken.None).ConfigureAwait(false);
                if (found.TryGetProperty("instance", out var instance) && instance.ValueKind == JsonValueKind.Object)
                    return ModelParser.Instance(instance, minimal.ProcessDefinitionKey);
            }
            catch (BpmEngineException ex)
            {
                _logger.LogWarning(ex, "Instance {Key} was created but could not be read back.", minimal.Key);
            }
            return minimal;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Cancel a running process instance.</summary>
    public Task CancelInstanceAsync(long instanceKey, CancellationToken cancellationToken = default) =>
        RunAsync("cancelInstance", w => WriteKey(w, "instanceKey", instanceKey), cancellationToken);

    /// <summary>The instance, or null when the engine does not know it.</summary>
    public Task<ProcessInstance?> GetInstanceAsync(long instanceKey, CancellationToken cancellationToken = default) =>
        RunAsync("getInstance", w => WriteKey(w, "instanceKey", instanceKey), r =>
            r.TryGetProperty("instance", out var i) && i.ValueKind == JsonValueKind.Object ? ModelParser.Instance(i) : null,
            cancellationToken);

    /// <summary>The path the instance took: completed and active elements, sequence flows, incidents.</summary>
    public Task<InstanceHistory> GetHistoryAsync(long instanceKey, CancellationToken cancellationToken = default) =>
        RunAsync("history", w => WriteKey(w, "instanceKey", instanceKey), ModelParser.History, cancellationToken);

    /// <summary>
    /// Wait until the instance is completed or canceled, polling it every 100 ms of
    /// <see cref="BpmEngineOptions.TimeProvider"/> time.
    /// </summary>
    /// <exception cref="TimeoutException">Still running after <paramref name="timeout"/> (TimeProvider time).</exception>
    /// <exception cref="BpmEngineException">NotFound when the engine does not know the instance.</exception>
    public async Task<ProcessInstance> WaitForCompletionAsync(long instanceKey, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (timeout < TimeSpan.Zero && timeout != System.Threading.Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(timeout), "The timeout must be zero or positive (or Timeout.InfiniteTimeSpan).");
        var start = TimeProvider.GetUtcNow();
        while (true)
        {
            var instance = await GetInstanceAsync(instanceKey, cancellationToken).ConfigureAwait(false)
                ?? throw new BpmEngineException($"Process instance {instanceKey} not found.", BpmEngineErrorCode.NotFound);
            if (instance.IsEnded)
                return instance;
            var elapsed = TimeProvider.GetUtcNow() - start;
            if (timeout != System.Threading.Timeout.InfiniteTimeSpan && elapsed >= timeout)
                throw new TimeoutException($"Process instance {instanceKey} did not complete within {timeout} (state {instance.State}).");
            var delay = CompletionPollInterval;
            if (timeout != System.Threading.Timeout.InfiniteTimeSpan && timeout - elapsed < delay)
                delay = timeout - elapsed;
            await TimeProvider.DelayAsync(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ jobs

    /// <summary>
    /// Activate (lock) up to <paramref name="maxJobs"/> jobs of <paramref name="type"/> for
    /// <paramref name="timeout"/> (default 5 minutes). Complete, fail or throw an error on each.
    /// </summary>
    public Task<IReadOnlyList<ActivatedJob>> ActivateJobsAsync(string type, string worker, int maxJobs = 10,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        RequireText(type, nameof(type));
        RequireText(worker, nameof(worker));
        if (maxJobs < 1)
            throw new ArgumentOutOfRangeException(nameof(maxJobs), "maxJobs must be at least 1.");
        var lockTime = timeout ?? TimeSpan.FromMinutes(5);
        if (lockTime <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), "The job timeout must be positive.");
        long timeoutMs = Math.Max(1, (long)Math.Ceiling(lockTime.TotalMilliseconds));
        return RunAsync("activateJobs", w =>
        {
            w.WriteString("type", type);
            w.WriteString("worker", worker);
            w.WriteNumber("maxJobs", maxJobs);
            w.WriteNumber("timeoutMs", timeoutMs);
        }, ModelParser.ActivatedJobs, cancellationToken);
    }

    /// <summary>Complete an activated job, optionally setting variables.</summary>
    public Task CompleteJobAsync(long jobKey, object? variables = null, CancellationToken cancellationToken = default)
    {
        var vars = Serialize(variables);
        return RunAsync("completeJob", w =>
        {
            WriteKey(w, "jobKey", jobKey);
            VariablesSerializer.Write(w, "variables", vars);
        }, cancellationToken);
    }

    /// <summary>
    /// Fail an activated job. With <paramref name="retries"/> &gt; 0 it becomes available again
    /// (after <paramref name="retryBackOff"/>); with 0 an incident is raised.
    /// </summary>
    public Task FailJobAsync(long jobKey, int retries, string errorMessage, TimeSpan? retryBackOff = null,
        object? variables = null, CancellationToken cancellationToken = default)
    {
        if (retries < 0)
            throw new ArgumentOutOfRangeException(nameof(retries), "Retries must not be negative.");
        if (retryBackOff is TimeSpan b && b < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(retryBackOff), "The back-off must not be negative.");
        var vars = Serialize(variables);
        return RunAsync("failJob", w =>
        {
            WriteKey(w, "jobKey", jobKey);
            w.WriteNumber("retries", retries);
            w.WriteString("errorMessage", errorMessage ?? "");
            if (retryBackOff is TimeSpan backOff)
                w.WriteNumber("retryBackOffMs", (long)Math.Ceiling(backOff.TotalMilliseconds));
            VariablesSerializer.Write(w, "variables", vars);
        }, cancellationToken);
    }

    /// <summary>Throw a BPMN error from an activated job (caught by a matching error boundary event).</summary>
    public Task ThrowErrorAsync(long jobKey, string errorCode, string? errorMessage = null,
        object? variables = null, CancellationToken cancellationToken = default)
    {
        RequireText(errorCode, nameof(errorCode));
        var vars = Serialize(variables);
        return RunAsync("throwError", w =>
        {
            WriteKey(w, "jobKey", jobKey);
            w.WriteString("errorCode", errorCode);
            if (errorMessage is not null)
                w.WriteString("errorMessage", errorMessage);
            VariablesSerializer.Write(w, "variables", vars);
        }, cancellationToken);
    }

    /// <summary>Set the retries of a job (e.g. before resolving its incident).</summary>
    public Task UpdateJobRetriesAsync(long jobKey, int retries, CancellationToken cancellationToken = default)
    {
        if (retries < 0)
            throw new ArgumentOutOfRangeException(nameof(retries), "Retries must not be negative.");
        return RunAsync("updateJobRetries", w =>
        {
            WriteKey(w, "jobKey", jobKey);
            w.WriteNumber("retries", retries);
        }, cancellationToken);
    }

    // ------------------------------------------------------------------ user tasks

    /// <summary>Open user tasks, optionally filtered (client-side, on a snapshot).</summary>
    public async Task<IReadOnlyList<UserTask>> GetUserTasksAsync(UserTaskQuery? query = null, CancellationToken cancellationToken = default)
    {
        var snapshot = await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (query is null)
            return snapshot.UserTasks;
        return snapshot.UserTasks.Where(t =>
            (query.InstanceKey is null || t.InstanceKey == query.InstanceKey)
            && (query.ElementId is null || t.ElementId == query.ElementId)
            && (query.Assignee is null || t.Assignee == query.Assignee)
            && (query.CandidateGroup is null || t.CandidateGroups.Contains(query.CandidateGroup))
            && (query.CandidateUser is null || t.CandidateUsers.Contains(query.CandidateUser))
            && (query.BpmnProcessId is null || t.BpmnProcessId == query.BpmnProcessId)).ToList();
    }

    /// <summary>Assign a user task. Fails with Rejected when already assigned to someone else, unless <paramref name="allowOverride"/>.</summary>
    public Task AssignUserTaskAsync(long userTaskKey, string assignee, bool allowOverride = false, CancellationToken cancellationToken = default)
    {
        RequireText(assignee, nameof(assignee));
        return RunAsync("assignUserTask", w =>
        {
            WriteKey(w, "userTaskKey", userTaskKey);
            w.WriteString("assignee", assignee);
            w.WriteBoolean("allowOverride", allowOverride);
        }, cancellationToken);
    }

    /// <summary>Remove the assignee of a user task.</summary>
    public Task UnassignUserTaskAsync(long userTaskKey, CancellationToken cancellationToken = default) =>
        RunAsync("unassignUserTask", w => WriteKey(w, "userTaskKey", userTaskKey), cancellationToken);

    /// <summary>Complete a user task, optionally setting variables.</summary>
    public Task CompleteUserTaskAsync(long userTaskKey, object? variables = null, CancellationToken cancellationToken = default)
    {
        var vars = Serialize(variables);
        return RunAsync("completeUserTask", w =>
        {
            WriteKey(w, "userTaskKey", userTaskKey);
            VariablesSerializer.Write(w, "variables", vars);
        }, cancellationToken);
    }

    // ------------------------------------------------------------------ messages, signals, variables

    /// <summary>
    /// Publish a message. It is correlated to the subscriptions waiting for <paramref name="name"/>
    /// with <paramref name="correlationKey"/>; with a <paramref name="timeToLive"/> it is buffered for
    /// subscriptions opened later.
    /// </summary>
    public Task PublishMessageAsync(string name, string correlationKey, object? variables = null,
        TimeSpan? timeToLive = null, string? messageId = null, CancellationToken cancellationToken = default)
    {
        RequireText(name, nameof(name));
        if (timeToLive is TimeSpan t && t < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeToLive), "The time to live must not be negative.");
        var vars = Serialize(variables);
        return RunAsync("publishMessage", w =>
        {
            w.WriteString("name", name);
            w.WriteString("correlationKey", correlationKey ?? "");
            VariablesSerializer.Write(w, "variables", vars);
            if (timeToLive is TimeSpan ttl)
                w.WriteNumber("timeToLiveMs", (long)Math.Ceiling(ttl.TotalMilliseconds));
            if (messageId is not null)
                w.WriteString("messageId", messageId);
        }, cancellationToken);
    }

    /// <summary>Broadcast a signal to every subscription waiting for <paramref name="name"/>.</summary>
    public Task BroadcastSignalAsync(string name, object? variables = null, CancellationToken cancellationToken = default)
    {
        RequireText(name, nameof(name));
        var vars = Serialize(variables);
        return RunAsync("broadcastSignal", w =>
        {
            w.WriteString("name", name);
            VariablesSerializer.Write(w, "variables", vars);
        }, cancellationToken);
    }

    /// <summary>Set variables on an instance or element instance (<paramref name="local"/>: only in that scope).</summary>
    public Task SetVariablesAsync(long scopeKey, object variables, bool local = false, CancellationToken cancellationToken = default)
    {
        if (variables is null)
            throw new ArgumentNullException(nameof(variables));
        var vars = Serialize(variables);
        return RunAsync("setVariables", w =>
        {
            WriteKey(w, "scopeKey", scopeKey);
            VariablesSerializer.Write(w, "variables", vars);
            w.WriteBoolean("local", local);
        }, cancellationToken);
    }

    /// <summary>Resolve an incident (after fixing its cause, e.g. with <see cref="UpdateJobRetriesAsync"/>).</summary>
    public Task ResolveIncidentAsync(long incidentKey, CancellationToken cancellationToken = default) =>
        RunAsync("resolveIncident", w => WriteKey(w, "incidentKey", incidentKey), cancellationToken);

    /// <summary>Evaluate a deployed DMN decision and return its output.</summary>
    /// <exception cref="BpmEngineException">
    /// NotFound for an unknown decision; Rejected when the evaluation failed (e.g. a <c>UNIQUE</c>
    /// hit policy matched two rules). A failed evaluation is still journaled by the engine.
    /// </exception>
    public Task<JsonElement> EvaluateDecisionAsync(string decisionId, object? variables = null, CancellationToken cancellationToken = default)
    {
        RequireText(decisionId, nameof(decisionId));
        var vars = Serialize(variables);
        return RunAsync("evaluateDecision", w =>
        {
            w.WriteString("decisionId", decisionId);
            VariablesSerializer.Write(w, "variables", vars);
        }, r =>
        {
            if (ModelParser.OptionalString(r, "failure") is { } failure)
                throw new BpmEngineException($"Decision '{decisionId}' could not be evaluated: {failure}", BpmEngineErrorCode.Rejected);
            return r.TryGetProperty("output", out var output) ? output.Clone() : default;
        }, cancellationToken);
    }

    // ------------------------------------------------------------------ time and queries

    /// <summary>Fire the timers due at the current time and expire job locks now.</summary>
    public Task TickAsync(CancellationToken cancellationToken = default) =>
        RunAsync("tick", null, r =>
        {
            foreach (var warning in ModelParser.StringList(r, "warnings"))
                _logger.LogWarning("Engine tick warning: {Warning}", warning);
            return true;
        }, cancellationToken);

    /// <summary>Everything the engine currently holds.</summary>
    public Task<EngineSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
        RunAsync("snapshot", null, ModelParser.Snapshot, cancellationToken);

    /// <summary>Engine counters.</summary>
    public Task<EngineStats> GetStatsAsync(CancellationToken cancellationToken = default) =>
        RunAsync("stats", null, ModelParser.Stats, cancellationToken);

    // ------------------------------------------------------------------ helpers

    private JsonElement? Serialize(object? variables) => VariablesSerializer.Serialize(variables, _serializerOptions);

    private static void WriteKey(Utf8JsonWriter w, string name, long key) =>
        w.WriteString(name, key.ToString(CultureInfo.InvariantCulture));

    private static void RequireText(string value, string paramName)
    {
        if (value is null)
            throw new ArgumentNullException(paramName);
        if (value.Length == 0)
            throw new ArgumentException("The value must not be empty.", paramName);
    }
}
