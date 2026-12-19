using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace NanoBpm.DotNet;

/// <summary>
/// A journal kept in memory: state survives worker crashes and restarts, but not the process.
/// Thread-safe. The default journal of <see cref="BpmEngineOptions"/>.
/// </summary>
public sealed class InMemoryJournal : IJournal
{
    private readonly List<JournalRecord> _records = new();

    /// <summary>Create an empty journal.</summary>
    public InMemoryJournal()
    {
    }

    /// <summary>Create a journal that already holds <paramref name="records"/> (e.g. copied from another journal).</summary>
    public InMemoryJournal(IEnumerable<JournalRecord> records)
    {
        if (records is null)
            throw new ArgumentNullException(nameof(records));
        foreach (var record in records)
            _records.Add(record ?? throw new ArgumentException("The records must not contain null.", nameof(records)));
    }

    /// <summary>A copy of the records appended so far, in order.</summary>
    public IReadOnlyList<JournalRecord> Records
    {
        get
        {
            lock (_records)
                return _records.ToArray();
        }
    }

    /// <summary>Number of records.</summary>
    public int Count
    {
        get
        {
            lock (_records)
                return _records.Count;
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<JournalRecord> ReadAllAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var record in Records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return record;
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task AppendAsync(IReadOnlyList<JournalRecord> records, CancellationToken cancellationToken = default)
    {
        if (records is null)
            throw new ArgumentNullException(nameof(records));
        cancellationToken.ThrowIfCancellationRequested();
        if (records.Any(r => r is null))
            throw new ArgumentException("The records must not contain null.", nameof(records));
        lock (_records)
            _records.AddRange(records);
        return Task.CompletedTask;
    }
}
