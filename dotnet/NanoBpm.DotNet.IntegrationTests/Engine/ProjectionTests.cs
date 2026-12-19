using System.Text.Json;
using NanoBpm.DotNet.IntegrationTests.Support;

namespace NanoBpm.DotNet.IntegrationTests.Engine;

/// <summary>
/// An application keeps its own read model (here an in-memory "inbox" of user tasks, in real life
/// a table in its database) up to date from <see cref="BpmEngine.EventsCommitted"/>, and can rebuild
/// it from the journal.
/// </summary>
public sealed class ProjectionTests
{
    /// <summary>One row of the inbox.</summary>
    private sealed record InboxItem(long TaskKey, long InstanceKey, string ElementId, string? Assignee, IReadOnlyList<string> CandidateGroups);

    /// <summary>The projection: folds user-task events into inbox rows.</summary>
    private sealed class Inbox
    {
        private readonly Dictionary<long, InboxItem> _items = new();

        public IReadOnlyList<InboxItem> Items
        {
            get
            {
                lock (_items)
                    return _items.Values.OrderBy(i => i.TaskKey).ToList();
            }
        }

        public void Apply(string type, JsonElement payload)
        {
            lock (_items)
            {
                switch (type)
                {
                    case "UserTaskCreated":
                        var key = Key(payload, "user_task_key");
                        _items[key] = new InboxItem(
                            key,
                            Key(payload, "instance_key"),
                            payload.GetProperty("element_id").GetString()!,
                            String(payload, "assignee"),
                            payload.GetProperty("candidate_groups").EnumerateArray().Select(g => g.GetString()!).ToList());
                        break;
                    case "UserTaskAssigned":
                        var task = Key(payload, "user_task_key");
                        _items[task] = _items[task] with { Assignee = String(payload, "assignee") };
                        break;
                    case "UserTaskCompleted":
                    case "UserTaskCanceled":
                        _items.Remove(Key(payload, "user_task_key"));
                        break;
                }
            }
        }

        /// <summary>Rebuilds the inbox from journal records: <c>{"seq","now","event":{"Variant":{…}}}</c>.</summary>
        public static Inbox Replay(IEnumerable<JournalRecord> records)
        {
            var inbox = new Inbox();
            foreach (var record in records)
            {
                using var json = JsonDocument.Parse(record.Json);
                if (!json.RootElement.TryGetProperty("event", out var ev) || ev.ValueKind != JsonValueKind.Object)
                    continue;
                foreach (var variant in ev.EnumerateObject())
                    inbox.Apply(variant.Name, variant.Value);
            }
            return inbox;
        }

        private static long Key(JsonElement payload, string name)
        {
            var value = payload.GetProperty(name);
            return value.ValueKind == JsonValueKind.String ? long.Parse(value.GetString()!) : value.GetInt64();
        }

        private static string? String(JsonElement payload, string name) =>
            payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    [WorkerFact]
    public async Task An_inbox_projected_from_committed_events_matches_the_engine()
    {
        var journal = new InMemoryJournal();
        await using var engine = await UseCaseEngine.StartAsync(journal: journal);
        var inbox = new Inbox();
        var operations = new List<string>();
        engine.EventsCommitted += (_, e) =>
        {
            operations.Add(e.Operation);
            foreach (var ev in e.Events)
                inbox.Apply(ev.Type, ev.Payload);
        };

        await engine.DeployUseCaseAsync("document-signing");
        await engine.DeployUseCaseAsync("multi-signer");
        await engine.DeployUseCaseAsync("parallel-approval");

        var contract = await engine.CreateInstanceAsync("document-signing", new { documentName = "Contract.pdf", requesterId = "hr.office", signerId = "mario.rossi" });
        await engine.CompleteJobOfAsync("prepare-document", contract.Key, new { documentId = "DOC-1" });
        var envelope = await engine.CreateInstanceAsync("multi-signer", new { documentId = "DOC-5", signers = new[] { "alice", "bob", "carol" } });
        await engine.CompleteJobOfAsync("prepare-document", envelope.Key);
        var supplier = await engine.CreateInstanceAsync("parallel-approval", new { contractId = "CTR-7781", amount = 25000 });
        await AssertInboxMatchesEngineAsync(engine, inbox, expectedCount: 6); // review + 3 signers + legal + finance

        // Group inbox of the reviewers, and a personal inbox.
        Assert.Equal("ReviewDocument", Assert.Single(inbox.Items, i => i.CandidateGroups.Contains("reviewers")).ElementId);
        Assert.Single(inbox.Items, i => i.Assignee == "bob");

        // Claims, completions and a withdrawn envelope keep the projection in step.
        var review = Assert.Single(inbox.Items, i => i.ElementId == "ReviewDocument");
        await engine.AssignUserTaskAsync(review.TaskKey, "laura.review");
        Assert.Equal("laura.review", Assert.Single(inbox.Items, i => i.TaskKey == review.TaskKey).Assignee);
        await engine.CompleteUserTaskAsync(review.TaskKey, new { approved = true });
        await engine.CompleteUserTaskAsync(Assert.Single(inbox.Items, i => i.Assignee == "alice").TaskKey, new { signedAt = "2026-12-19T10:00:00Z" });
        await engine.CancelInstanceAsync(envelope.Key);
        var legal = Assert.Single(inbox.Items, i => i.CandidateGroups.Contains("legal"));
        await engine.CompleteUserTaskAsync(legal.TaskKey, new { legalApproved = true });
        await AssertInboxMatchesEngineAsync(engine, inbox, expectedCount: 2); // mario's signature + finance

        Assert.Contains("createInstance", operations);
        Assert.Contains("completeUserTask", operations);
        Assert.Contains("cancelInstance", operations);

        // A new read model (e.g. after a schema change) is rebuilt from the journal alone.
        var rebuilt = Inbox.Replay(journal.Records);
        Assert.Equal(inbox.Items, rebuilt.Items, new InboxItemComparer());
    }

    private static async Task AssertInboxMatchesEngineAsync(BpmEngine engine, Inbox inbox, int expectedCount)
    {
        var tasks = (await engine.GetUserTasksAsync()).OrderBy(t => t.Key).ToList();
        Assert.Equal(expectedCount, tasks.Count);
        Assert.Equal(
            tasks.Select(t => (t.Key, t.InstanceKey, t.ElementId, t.Assignee, string.Join(",", t.CandidateGroups))),
            inbox.Items.Select(i => (i.TaskKey, i.InstanceKey, i.ElementId, i.Assignee, string.Join(",", i.CandidateGroups))));
    }

    private sealed class InboxItemComparer : IEqualityComparer<InboxItem>
    {
        public bool Equals(InboxItem? x, InboxItem? y) =>
            x is not null && y is not null && x.TaskKey == y.TaskKey && x.InstanceKey == y.InstanceKey
            && x.ElementId == y.ElementId && x.Assignee == y.Assignee && x.CandidateGroups.SequenceEqual(y.CandidateGroups);

        public int GetHashCode(InboxItem obj) => obj.TaskKey.GetHashCode();
    }
}
