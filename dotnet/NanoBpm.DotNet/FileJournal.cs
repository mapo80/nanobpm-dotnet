using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NanoBpm.DotNet.Internal;

namespace NanoBpm.DotNet;

/// <summary>
/// A journal stored in a text file: one line per <see cref="AppendAsync"/> call (UTF-8,
/// <c>\n</c>-terminated), holding the JSON array of that call's records, flushed to disk
/// (<c>FileStream.Flush(true)</c>) on every append.
/// </summary>
/// <remarks>
/// <para>One line per append makes every append atomic: the records one engine command produced
/// are either all in the journal or not at all. A crash in the middle of an append can only leave
/// a last line without its terminating <c>\n</c>; that torn line was never acknowledged, so
/// <see cref="ReadAllAsync"/> ignores it as a whole and the next <see cref="AppendAsync"/> cuts it
/// off before writing. A line that is a single JSON object (not an array) is read as one record.</para>
/// <para>The file is opened only for the duration of each call, so no handle is held between
/// calls and nothing needs disposing. One writer at a time: do not share a file between two
/// running engines.</para>
/// </remarks>
public sealed class FileJournal : IJournal
{
    private const int ChunkSize = 64 * 1024;
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly bool _flushToDisk;
    private bool _tailChecked;

    /// <summary>Use (or create on first append) the journal file at <paramref name="path"/>.</summary>
    /// <param name="path">The journal file; its directory is created when missing.</param>
    /// <param name="flushToDisk">
    /// True (default): every append is flushed to the storage device (<c>Flush(true)</c>), so it
    /// survives a power loss. False: flushed to the operating system only (faster; survives a
    /// process crash but not a machine crash).
    /// </param>
    public FileJournal(string path, bool flushToDisk = true)
    {
        if (string.IsNullOrEmpty(path))
            throw new ArgumentException("The journal path must not be empty.", nameof(path));
        Path = System.IO.Path.GetFullPath(path);
        _flushToDisk = flushToDisk;
    }

    /// <summary>Full path of the journal file.</summary>
    public string Path { get; }

    /// <inheritdoc />
    /// <exception cref="InvalidDataException">A line other than the last one is not a journal record.</exception>
    public async IAsyncEnumerable<JournalRecord> ReadAllAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(Path))
                yield break;

            using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, ChunkSize, useAsync: false);
            var buffer = new byte[ChunkSize];
            var line = new MemoryStream();
            long lineNumber = 0;
            long previousSeq = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
#if NET8_0_OR_GREATER
                int read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
#else
                int read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false);
#endif
                if (read == 0)
                    break; // whatever is left in `line` is a torn last line: ignored
                int start = 0;
                for (int i = 0; i < read; i++)
                {
                    if (buffer[i] != (byte)'\n')
                        continue;
                    line.Write(buffer, start, i - start);
                    start = i + 1;
                    lineNumber++;
                    var batch = ParseLine(line, lineNumber, ref previousSeq);
                    line.SetLength(0);
                    foreach (var record in batch)
                        yield return record;
                }
                line.Write(buffer, start, read - start);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private List<JournalRecord> ParseLine(MemoryStream line, long lineNumber, ref long previousSeq)
    {
        var records = new List<JournalRecord>();
        var bytes = line.GetBuffer();
        int length = (int)line.Length;
        if (length > 0 && bytes[length - 1] == (byte)'\r')
            length--;
        if (IsBlank(bytes, length))
            return records;
        try
        {
            var json = Utf8.GetString(bytes, 0, length);
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in document.RootElement.EnumerateArray())
                {
                    if (element.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException("a batch element is not a JSON object");
                    records.Add(ToRecord(element.GetRawText(), ref previousSeq));
                }
            }
            else
            {
                records.Add(ToRecord(json, ref previousSeq));
            }
        }
        catch (Exception ex) when (ex is DecoderFallbackException or BpmEngineException or JsonException or InvalidDataException)
        {
            throw new InvalidDataException(
                string.Format(CultureInfo.InvariantCulture, "{0}, line {1}: not a journal batch ({2})", Path, lineNumber, ex.Message), ex);
        }
        return records;
    }

    private static JournalRecord ToRecord(string json, ref long previousSeq)
    {
        long seq = RecordInspector.ReadSeq(json) ?? previousSeq + 1;
        previousSeq = seq;
        return new JournalRecord(seq, json);
    }

    private static bool IsBlank(byte[] bytes, int length)
    {
        for (int i = 0; i < length; i++)
        {
            if (bytes[i] is not ((byte)' ' or (byte)'\t' or (byte)'\r'))
                return false;
        }
        return true;
    }

    /// <inheritdoc />
    public async Task AppendAsync(IReadOnlyList<JournalRecord> records, CancellationToken cancellationToken = default)
    {
        if (records is null)
            throw new ArgumentNullException(nameof(records));
        if (records.Count == 0)
            return;

        var payload = new MemoryStream();
        payload.WriteByte((byte)'[');
        for (int i = 0; i < records.Count; i++)
        {
            var record = records[i];
            if (record is null)
                throw new ArgumentException("The records must not contain null.", nameof(records));
            if (record.Json.IndexOf('\n') >= 0 || record.Json.IndexOf('\r') >= 0)
                throw new ArgumentException($"Record {record.Seq} spans several lines; journal records are single-line JSON.", nameof(records));
            if (i > 0)
                payload.WriteByte((byte)',');
            var bytes = Utf8.GetBytes(record.Json);
            payload.Write(bytes, 0, bytes.Length);
        }
        payload.WriteByte((byte)']');
        payload.WriteByte((byte)'\n');

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            using var stream = new FileStream(Path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 4096, useAsync: false);
            if (!_tailChecked)
            {
                CutTornTail(stream);
                _tailChecked = true;
            }
            stream.Seek(0, SeekOrigin.End);
            await stream.WriteAsync(payload.GetBuffer(), 0, (int)payload.Length, CancellationToken.None).ConfigureAwait(false);
            stream.Flush(_flushToDisk);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Truncate the file after its last <c>\n</c> (drops a torn last line, if any).</summary>
    private static void CutTornTail(FileStream stream)
    {
        long length = stream.Length;
        if (length == 0)
            return;
        var buffer = new byte[(int)Math.Min(ChunkSize, length)];
        long end = length;
        while (end > 0)
        {
            int count = (int)Math.Min(buffer.Length, end);
            long start = end - count;
            stream.Seek(start, SeekOrigin.Begin);
            ReadExactly(stream, buffer, count);
            for (int i = count - 1; i >= 0; i--)
            {
                if (buffer[i] == (byte)'\n')
                {
                    long keep = start + i + 1;
                    if (keep != length)
                        stream.SetLength(keep);
                    return;
                }
            }
            end = start;
        }
        stream.SetLength(0); // no complete line at all
    }

    private static void ReadExactly(Stream stream, byte[] buffer, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = stream.Read(buffer, total, count - total);
            if (n == 0)
                throw new EndOfStreamException("The journal file shrank while it was being read.");
            total += n;
        }
    }
}
