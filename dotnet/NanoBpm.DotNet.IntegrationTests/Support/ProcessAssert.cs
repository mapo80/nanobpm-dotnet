namespace NanoBpm.DotNet.IntegrationTests.Support;

/// <summary>Assertions on instances and their history, phrased like the use-case document.</summary>
public static class ProcessAssert
{
    /// <summary>
    /// The instance is completed, <paramref name="endEventId"/> is its last completed element and
    /// nothing is active any more. Returns the history for further checks.
    /// </summary>
    public static async Task<InstanceHistory> CompletedAtAsync(BpmEngine engine, long instanceKey, string endEventId)
    {
        var instance = await engine.GetInstanceAsync(instanceKey);
        Assert.NotNull(instance);
        Assert.Equal(ProcessInstanceState.Completed, instance.State);
        var history = await engine.GetHistoryAsync(instanceKey);
        Assert.Equal(endEventId, history.CompletedElementIds[^1]);
        Assert.Empty(history.ActiveElementIds);
        Assert.Empty(history.IncidentElementIds);
        return history;
    }

    /// <summary>The instance is active and its active elements (snapshot view) are exactly these.</summary>
    public static async Task ActiveAsync(BpmEngine engine, long instanceKey, params string[] elementIds)
    {
        var instance = await engine.GetInstanceAsync(instanceKey);
        Assert.NotNull(instance);
        Assert.Equal(ProcessInstanceState.Active, instance.State);
        Assert.Equal(elementIds.OrderBy(id => id, StringComparer.Ordinal),
            instance.ActiveElementIds.Distinct().OrderBy(id => id, StringComparer.Ordinal));
    }

    public static void NeverCompleted(InstanceHistory history, string elementId) =>
        Assert.DoesNotContain(elementId, history.CompletedElementIds);

    public static void CompletedTimes(InstanceHistory history, string elementId, int times) =>
        Assert.Equal(times, history.CompletedElementIds.Count(id => id == elementId));

    public static void FlowTaken(InstanceHistory history, string flowId) =>
        Assert.Contains(history.TakenSequenceFlows, f => f.Id == flowId);

    public static void FlowNotTaken(InstanceHistory history, string flowId) =>
        Assert.DoesNotContain(history.TakenSequenceFlows, f => f.Id == flowId);

    public static void Path(InstanceHistory history, params string[] completedInOrder) =>
        Assert.Equal(completedInOrder, history.CompletedElementIds);
}
