using System.Text;

namespace NanoBpm.DotNet.Tests;

public class InMemoryJournalTests
{
    [Fact]
    public async Task AppendsAndReadsInOrder()
    {
        var journal = new InMemoryJournal();
        await journal.AppendAsync(new[] { new JournalRecord(1, "{\"seq\":1}"), new JournalRecord(2, "{\"seq\":2}") });
        await journal.AppendAsync(Array.Empty<JournalRecord>());
        await journal.AppendAsync(new[] { new JournalRecord(3, "{\"seq\":3}") });
        Assert.Equal(3, journal.Count);
        Assert.Equal(new long[] { 1, 2, 3 }, journal.Records.Select(r => r.Seq));
        var read = new List<JournalRecord>();
        await foreach (var r in journal.ReadAllAsync())
            read.Add(r);
        Assert.Equal(journal.Records, read);
    }

    [Fact]
    public async Task CopyConstructor_AndValidation()
    {
        var copy = new InMemoryJournal(new[] { new JournalRecord(1, "{}") });
        Assert.Single(copy.Records);
        Assert.Throws<ArgumentNullException>(() => new InMemoryJournal(null!));
        Assert.Throws<ArgumentException>(() => new InMemoryJournal(new JournalRecord[] { null! }));
        await Assert.ThrowsAsync<ArgumentNullException>(() => copy.AppendAsync(null!));
        await Assert.ThrowsAsync<ArgumentException>(() => copy.AppendAsync(new JournalRecord[] { null! }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => copy.AppendAsync(Array.Empty<JournalRecord>(), new CancellationToken(true)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in copy.ReadAllAsync(new CancellationToken(true)))
            {
            }
        });
    }

    [Fact]
    public void Records_AreValueObjects()
    {
        Assert.Equal(new JournalRecord(1, "a"), new JournalRecord(1, "a"));
        Assert.NotEqual(new JournalRecord(1, "a"), new JournalRecord(2, "a"));
    }
}

public sealed class FileJournalTests : IDisposable
{
    private readonly string _dir = Fake.NewTempDir();

    public void Dispose() => Directory.Delete(_dir, true);

    private string NewPath() => Path.Combine(_dir, Guid.NewGuid().ToString("N"), "engine.journal");

    private static JournalRecord R(long seq, string extra = "") => new(seq, $"{{\"seq\":{seq},\"now\":0,\"event\":{{\"E\":{{\"x\":\"{extra}\"}}}}}}");

    private static async Task<List<JournalRecord>> ReadAll(IJournal journal)
    {
        var list = new List<JournalRecord>();
        await foreach (var r in journal.ReadAllAsync())
            list.Add(r);
        return list;
    }

    [Fact]
    public async Task MissingFile_IsEmpty()
    {
        var journal = new FileJournal(NewPath());
        Assert.Empty(await ReadAll(journal));
        Assert.False(File.Exists(journal.Path));
    }

    [Fact]
    public async Task AppendCreatesTheDirectory_AndReopens()
    {
        var path = NewPath();
        var journal = new FileJournal(path);
        Assert.Equal(Path.GetFullPath(path), journal.Path);
        await journal.AppendAsync(new[] { R(1), R(2, "è ✓") });
        await journal.AppendAsync(new[] { R(3) });
        await journal.AppendAsync(Array.Empty<JournalRecord>());

        var text = await File.ReadAllTextAsync(path);
        Assert.Equal(2, text.Count(c => c == '\n')); // one line per append
        Assert.EndsWith("\n", text);

        var reopened = new FileJournal(path, flushToDisk: false);
        var records = await ReadAll(reopened);
        Assert.Equal(new long[] { 1, 2, 3 }, records.Select(r => r.Seq));
        Assert.Equal(R(2, "è ✓"), records[1]);
        await reopened.AppendAsync(new[] { R(4) });
        Assert.Equal(4, (await ReadAll(new FileJournal(path))).Count);
    }

    [Fact]
    public async Task TornLastLine_IsIgnored_AndCutBeforeTheNextAppend()
    {
        var path = NewPath();
        var journal = new FileJournal(path);
        await journal.AppendAsync(new[] { R(1), R(2) });
        await File.AppendAllTextAsync(path, "{\"seq\":3,\"now\":0,\"ev"); // crash mid-write

        var reopened = new FileJournal(path);
        Assert.Equal(new long[] { 1, 2 }, (await ReadAll(reopened)).Select(r => r.Seq));
        await reopened.AppendAsync(new[] { R(3) });
        Assert.Equal(new long[] { 1, 2, 3 }, (await ReadAll(reopened)).Select(r => r.Seq));
        Assert.DoesNotContain("\"ev{", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task TornBatch_IsDroppedAsAWhole()
    {
        var path = NewPath();
        var journal = new FileJournal(path);
        await journal.AppendAsync(new[] { R(1), R(2) });
        // A crash while appending the records of one command (3, 4, 5): records 3 and 4 are
        // complete on disk, but the batch line is not, so none of them may be replayed.
        await File.AppendAllTextAsync(path, "[" + R(3).Json + "," + R(4).Json + ",{\"seq\":5,\"no");

        var reopened = new FileJournal(path);
        Assert.Equal(new long[] { 1, 2 }, (await ReadAll(reopened)).Select(r => r.Seq));
        await reopened.AppendAsync(new[] { R(3) });
        Assert.Equal(new long[] { 1, 2, 3 }, (await ReadAll(reopened)).Select(r => r.Seq));
    }

    [Fact]
    public async Task EachAppend_IsOneLine()
    {
        var path = NewPath();
        var journal = new FileJournal(path);
        await journal.AppendAsync(new[] { R(1), R(2), R(3) });
        await journal.AppendAsync(new[] { R(4) });
        var lines = (await File.ReadAllTextAsync(path)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(new[] { "[" + R(1).Json + "," + R(2).Json + "," + R(3).Json + "]", "[" + R(4).Json + "]" }, lines);
    }

    [Fact]
    public async Task BatchElementNotAnObject_IsInvalidData()
    {
        var path = NewPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "[" + R(1).Json + ",42]\n");
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => ReadAll(new FileJournal(path)));
        Assert.Contains("line 1", ex.Message);
    }

    [Fact]
    public async Task TornOnlyLine_TruncatesToEmpty()
    {
        var path = NewPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "{\"seq\":1,\"no");
        var journal = new FileJournal(path);
        Assert.Empty(await ReadAll(journal));
        await journal.AppendAsync(new[] { R(1) });
        Assert.Equal("[" + R(1).Json + "]\n", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task TornTail_LongerThanTheScanChunk()
    {
        var path = NewPath();
        var journal = new FileJournal(path);
        await journal.AppendAsync(new[] { R(1) });
        await File.AppendAllTextAsync(path, "{\"seq\":2,\"pad\":\"" + new string('z', 200_000)); // torn, > 64 KiB
        var reopened = new FileJournal(path);
        await reopened.AppendAsync(new[] { R(2) });
        Assert.Equal(new long[] { 1, 2 }, (await ReadAll(reopened)).Select(r => r.Seq));
    }

    [Fact]
    public async Task BlankLinesAndCrLf_AreTolerated_SeqFallsBackToPosition()
    {
        var path = NewPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "{\"seq\":1}\r\n\n   \n{\"event\":\"NoSeq\"}\n" + R(3).Json + "\n");
        var records = await ReadAll(new FileJournal(path));
        Assert.Equal(new long[] { 1, 2, 3 }, records.Select(r => r.Seq));
        Assert.Equal("{\"seq\":1}", records[0].Json);
    }

    [Fact]
    public async Task CorruptMiddleLine_IsInvalidData()
    {
        var path = NewPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, R(1).Json + "\nthis is not json\n" + R(3).Json + "\n");
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => ReadAll(new FileJournal(path)));
        Assert.Contains("line 2", ex.Message);

        await File.WriteAllBytesAsync(path, new byte[] { 0xFF, 0xFE, (byte)'\n' });
        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAll(new FileJournal(path)));
    }

    [Fact]
    public async Task LargeJournal_IsStreamed()
    {
        var path = NewPath();
        var journal = new FileJournal(path, flushToDisk: false);
        var pad = new string('p', 1000);
        for (int batch = 0; batch < 10; batch++)
            await journal.AppendAsync(Enumerable.Range(batch * 100 + 1, 100).Select(i => R(i, pad)).ToList());
        var records = await ReadAll(new FileJournal(path));
        Assert.Equal(Enumerable.Range(1, 1000).Select(i => (long)i), records.Select(r => r.Seq));
    }

    [Fact]
    public async Task Validation()
    {
        Assert.Throws<ArgumentException>(() => new FileJournal(""));
        var journal = new FileJournal(NewPath());
        await Assert.ThrowsAsync<ArgumentNullException>(() => journal.AppendAsync(null!));
        await Assert.ThrowsAsync<ArgumentException>(() => journal.AppendAsync(new JournalRecord[] { null! }));
        await Assert.ThrowsAsync<ArgumentException>(() => journal.AppendAsync(new[] { new JournalRecord(1, "{\n}") }));
        await Assert.ThrowsAsync<ArgumentException>(() => journal.AppendAsync(new[] { new JournalRecord(1, "{\r}") }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => journal.AppendAsync(new[] { R(1) }, new CancellationToken(true)));
        Assert.False(File.Exists(journal.Path));
    }

    [Fact]
    public async Task Read_Canceled()
    {
        var path = NewPath();
        var journal = new FileJournal(path);
        await journal.AppendAsync(new[] { R(1) });
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in journal.ReadAllAsync(cts.Token))
                cts.Cancel();
        });
        // The lock was released: the journal is still usable.
        Assert.Single(await ReadAll(journal));
    }

    [Fact]
    public async Task ConcurrentAppends_AreSerialized()
    {
        var path = NewPath();
        var journal = new FileJournal(path, flushToDisk: false);
        await Task.WhenAll(Enumerable.Range(1, 50).Select(i => journal.AppendAsync(new[] { R(i) })));
        var lines = (await File.ReadAllTextAsync(path, Encoding.UTF8)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(50, lines.Length);
        Assert.All(lines, l => Assert.StartsWith("[{\"seq\":", l));
    }
}
