using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace NanoBpm.DotNet;

/// <summary>
/// Persistence of the engine: the ordered list of journal records the worker produced. The
/// journal is the source of truth: on start (and after a worker crash) the whole journal is fed
/// back to a fresh worker, which rebuilds the engine state from it.
/// </summary>
/// <remarks>
/// Implementations must keep records in <see cref="JournalRecord.Seq"/> order and make an
/// <see cref="AppendAsync"/> durable before it returns: the engine reports an operation as done
/// only after its records were appended. The engine calls one method at a time.
/// </remarks>
public interface IJournal
{
    /// <summary>All records in <see cref="JournalRecord.Seq"/> order (read once per worker start).</summary>
    IAsyncEnumerable<JournalRecord> ReadAllAsync(CancellationToken cancellationToken = default);

    /// <summary>Append the records produced by one request, atomically and in order.</summary>
    Task AppendAsync(IReadOnlyList<JournalRecord> records, CancellationToken cancellationToken = default);
}

/// <summary>
/// One journal record: an engine event as produced by the worker. <paramref name="Json"/> is
/// opaque (a single-line JSON object); store it verbatim.
/// </summary>
/// <param name="Seq">Sequence number (1, 2, 3, … without gaps).</param>
/// <param name="Json">The record, exactly as the worker produced it.</param>
public sealed record JournalRecord(long Seq, string Json);
