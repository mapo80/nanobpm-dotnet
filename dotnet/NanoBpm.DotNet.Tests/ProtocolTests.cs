using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using NanoBpm.DotNet.Internal;

namespace NanoBpm.DotNet.Tests;

/// <summary>Framing, request building and response parsing (no process involved).</summary>
public class ProtocolTests
{
    private static byte[] Frame(string json)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        var frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)payload.Length);
        payload.CopyTo(frame, 4);
        return frame;
    }

    /// <summary>A stream that returns at most one byte per read, to exercise partial reads.</summary>
    private sealed class TrickleStream(byte[] data) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(1, count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
    }

    [Fact]
    public async Task Frame_RoundTrip()
    {
        var stream = new MemoryStream();
        await Protocol.WriteFrameAsync(stream, Encoding.UTF8.GetBytes("{\"a\":1}"), CancellationToken.None);
        await Protocol.WriteFrameAsync(stream, ReadOnlyMemory<byte>.Empty, CancellationToken.None);
        stream.Position = 0;
        var header = new byte[4];
        Assert.Equal("{\"a\":1}", Encoding.UTF8.GetString((await Protocol.ReadFrameAsync(stream, header, CancellationToken.None))!));
        Assert.Empty((await Protocol.ReadFrameAsync(stream, header, CancellationToken.None))!);
        Assert.Null(await Protocol.ReadFrameAsync(stream, header, CancellationToken.None));
    }

    [Fact]
    public async Task Frame_PartialReads_AreReassembled()
    {
        var stream = new TrickleStream(Frame("{\"hello\":\"world\"}"));
        var frame = await Protocol.ReadFrameAsync(stream, new byte[4], CancellationToken.None);
        Assert.Equal("{\"hello\":\"world\"}", Encoding.UTF8.GetString(frame!));
    }

    [Fact]
    public async Task Frame_TruncatedHeaderOrPayload_IsEndOfStream()
    {
        Assert.Null(await Protocol.ReadFrameAsync(new MemoryStream(new byte[] { 5, 0 }), new byte[4], CancellationToken.None));
        var truncated = Frame("{\"abc\":123}")[..8];
        Assert.Null(await Protocol.ReadFrameAsync(new MemoryStream(truncated), new byte[4], CancellationToken.None));
    }

    [Fact]
    public async Task Frame_TooLarge_IsAProtocolError()
    {
        var header = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, Protocol.MaxFrameSize + 1u);
        var ex = await Assert.ThrowsAsync<WorkerProtocolException>(async () => await Protocol.ReadFrameAsync(new MemoryStream(header), new byte[4], CancellationToken.None));
        Assert.Contains("limit", ex.Message);
    }

    [Fact]
    public async Task WriteFrame_RejectsOversizedPayloads()
    {
        var big = new ReadOnlyMemory<byte>(new byte[Protocol.MaxFrameSize + 1]);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await Protocol.WriteFrameAsync(Stream.Null, big, CancellationToken.None));
    }

    [Fact]
    public void RequestWriter_BuildsEnvelope()
    {
        var writer = new RequestWriter(initialCapacity: 8);
        var frame = writer.Build(7, "createInstance", 1766150000000, w =>
        {
            w.WriteString("bpmnProcessId", "order <&> è");
            w.WriteString("pad", new string('x', 5000)); // forces the buffer to grow
        }).ToArray();
        Assert.Equal((uint)(frame.Length - 4), BinaryPrimitives.ReadUInt32LittleEndian(frame));
        using var doc = JsonDocument.Parse(frame.AsMemory(4));
        var root = doc.RootElement;
        Assert.Equal(7, root.GetProperty("id").GetInt64());
        Assert.Equal("createInstance", root.GetProperty("op").GetString());
        Assert.Equal(1766150000000, root.GetProperty("now").GetInt64());
        Assert.Equal("order <&> è", root.GetProperty("args").GetProperty("bpmnProcessId").GetString());
        Assert.Contains("order <&> è", Encoding.UTF8.GetString(frame)); // not \u-escaped

        var bare = writer.Build(8, "hello", null, null).ToArray();
        Assert.Equal("{\"id\":8,\"op\":\"hello\"}", Encoding.UTF8.GetString(bare, 4, bare.Length - 4));
    }

    [Fact]
    public void Response_Success_WithRecords()
    {
        var r = WorkerResponse.Parse(Encoding.UTF8.GetBytes("{\"id\":3,\"ok\":true,\"result\":{\"x\":1},\"records\":[\"{\\\"seq\\\":1}\",\"{\\\"seq\\\":2}\"]}"));
        Assert.Equal(3, r.Id);
        Assert.True(r.Ok);
        Assert.Equal(1, r.Result.GetProperty("x").GetInt32());
        Assert.Equal(new[] { "{\"seq\":1}", "{\"seq\":2}" }, r.Records);
        Assert.Null(r.ErrorCode);
    }

    [Fact]
    public void Response_Success_WithoutResultOrRecords()
    {
        var r = WorkerResponse.Parse(Encoding.UTF8.GetBytes("{\"id\":3,\"ok\":true,\"result\":null}"));
        Assert.Equal(JsonValueKind.Object, r.Result.ValueKind);
        Assert.Empty(r.Records);
    }

    [Fact]
    public void Response_Failure()
    {
        var r = WorkerResponse.Parse(Encoding.UTF8.GetBytes("{\"id\":4,\"ok\":false,\"error\":{\"code\":\"REJECTED\",\"message\":\"nope\"},\"records\":[\"x\"]}"));
        Assert.False(r.Ok);
        Assert.Equal("REJECTED", r.ErrorCode);
        Assert.Equal("nope", r.ErrorMessage);
        Assert.Empty(r.Records); // records only count on success

        var bare = WorkerResponse.Parse(Encoding.UTF8.GetBytes("{\"id\":4,\"ok\":false,\"error\":{\"code\":5}}"));
        Assert.Null(bare.ErrorCode);
        Assert.Null(bare.ErrorMessage);
        Assert.Null(WorkerResponse.Parse(Encoding.UTF8.GetBytes("{\"id\":4,\"ok\":false}")).ErrorCode);
    }

    [Theory]
    [InlineData("[1]", "not a JSON object")]
    [InlineData("{\"ok\":true}", "numeric \"id\"")]
    [InlineData("{\"id\":\"1\",\"ok\":true}", "numeric \"id\"")]
    [InlineData("{\"id\":1.5,\"ok\":true}", "numeric \"id\"")]
    [InlineData("{\"id\":1}", "boolean \"ok\"")]
    [InlineData("{\"id\":1,\"ok\":\"yes\"}", "boolean \"ok\"")]
    [InlineData("{\"id\":1,\"ok\":true,\"records\":[1]}", "not a string")]
    [InlineData("{oops", "malformed JSON")]
    public void Response_Malformed(string json, string message)
    {
        var ex = Assert.Throws<WorkerProtocolException>(() => WorkerResponse.Parse(Encoding.UTF8.GetBytes(json)));
        Assert.Contains(message, ex.Message);
    }

    [Theory]
    [InlineData("BAD_REQUEST", BpmEngineErrorCode.BadRequest)]
    [InlineData("INVALID_ARGUMENT", BpmEngineErrorCode.InvalidArgument)]
    [InlineData("PARSE_ERROR", BpmEngineErrorCode.ParseError)]
    [InlineData("NOT_FOUND", BpmEngineErrorCode.NotFound)]
    [InlineData("REJECTED", BpmEngineErrorCode.Rejected)]
    [InlineData("INVALID_STATE", BpmEngineErrorCode.InvalidState)]
    [InlineData("INTERNAL", BpmEngineErrorCode.Internal)]
    [InlineData("WHATEVER", BpmEngineErrorCode.Internal)]
    [InlineData(null, BpmEngineErrorCode.Internal)]
    public void ErrorCodes_Map(string? code, BpmEngineErrorCode expected) =>
        Assert.Equal(expected, Protocol.MapErrorCode(code));

    [Fact]
    public void FormatDuration()
    {
        Assert.Equal("1.5 s", WorkerProcess.FormatDuration(TimeSpan.FromMilliseconds(1500)));
        Assert.Equal("250 ms", WorkerProcess.FormatDuration(TimeSpan.FromMilliseconds(250)));
    }

    [Fact]
    public void ProtocolException_KeepsInner()
    {
        var inner = new InvalidOperationException("x");
        var ex = new WorkerProtocolException("outer", inner);
        Assert.Same(inner, ex.InnerException);
    }
}

public class StderrTailTests
{
    [Fact]
    public void KeepsTheLastBytes()
    {
        var tail = new StderrTail(8);
        Assert.Equal(8, tail.Capacity);
        Assert.Equal("", tail.ToString());
        var data = Encoding.UTF8.GetBytes("abcdef");
        tail.Append(data, 0, 6);
        Assert.Equal("abcdef", tail.ToString());
        tail.Append(Encoding.UTF8.GetBytes("ghij"), 0, 4); // wraps
        Assert.Equal("…cdefghij", tail.ToString());
        Assert.Equal(10, tail.TotalBytes);
        tail.Append(Encoding.UTF8.GetBytes("0123456789"), 0, 10); // larger than the ring
        Assert.Equal("…23456789", tail.ToString());
        tail.Append(Encoding.UTF8.GetBytes("XY"), 0, 2);
        Assert.Equal("…456789XY", tail.ToString());
    }

    [Fact]
    public void RejectsBadCapacity() => Assert.Throws<ArgumentOutOfRangeException>(() => new StderrTail(0));

    [Fact]
    public async Task DrainsAStream()
    {
        var tail = new StderrTail(1024);
        await tail.DrainAsync(new MemoryStream(Encoding.UTF8.GetBytes("  line 1\nline 2\n")));
        Assert.Equal("line 1\nline 2", tail.ToString());
    }

    [Fact]
    public async Task DrainStopsOnFailure()
    {
        var tail = new StderrTail(16);
        var stream = new MemoryStream();
        stream.Dispose();
        await tail.DrainAsync(stream);
        Assert.Equal("", tail.ToString());
    }
}

public class WorkerLocatorTests
{
    private static readonly string Rid = WorkerLocator.GetPortableRuntimeIdentifier();

    [Fact]
    public void ExplicitPath_Wins_EvenOverEnvironment()
    {
        var dir = Fake.NewTempDir();
        try
        {
            var explicitPath = Touch(Path.Combine(dir, "a", WorkerLocator.ExecutableName));
            var envPath = Touch(Path.Combine(dir, "b", WorkerLocator.ExecutableName));
            Assert.Equal(explicitPath, WorkerLocator.FindWorkerExecutable(explicitPath, envPath, dir, Rid));
            Assert.Equal(envPath, WorkerLocator.FindWorkerExecutable(null, envPath, dir, Rid));
            Assert.Equal(envPath, WorkerLocator.FindWorkerExecutable("", envPath, dir, Rid));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void MissingExplicitPath_IsAnError_NotASearch()
    {
        var dir = Fake.NewTempDir();
        try
        {
            Touch(Path.Combine(dir, WorkerLocator.ExecutableName));
            var ex = Assert.Throws<BpmEngineException>(() => WorkerLocator.FindWorkerExecutable(Path.Combine(dir, "nope"), null, dir, Rid));
            Assert.Equal(BpmEngineErrorCode.WorkerNotFound, ex.ErrorCode);
            Assert.Contains("BpmEngineOptions.WorkerPath", ex.Message);
            ex = Assert.Throws<BpmEngineException>(() => WorkerLocator.FindWorkerExecutable(null, Path.Combine(dir, "nope"), dir, Rid));
            Assert.Contains("NANOBPM_WORKER_PATH", ex.Message);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void SearchOrder_AppDirectory_ThenRuntimes_ThenOutput()
    {
        var root = Fake.NewTempDir();
        try
        {
            var baseDir = Path.Combine(root, "app", "bin", "Debug");
            Directory.CreateDirectory(baseDir);
            var dev = Touch(Path.Combine(root, "output", "linux-x64", "bin", WorkerLocator.ExecutableName));
            Assert.Equal(dev, WorkerLocator.FindWorkerExecutable(null, null, baseDir, "linux-x64"));
            var runtimes = Touch(Path.Combine(baseDir, "runtimes", "linux-x64", "native", WorkerLocator.ExecutableName));
            Assert.Equal(runtimes, WorkerLocator.FindWorkerExecutable(null, null, baseDir, "linux-x64"));
            var flat = Touch(Path.Combine(baseDir, WorkerLocator.ExecutableName));
            Assert.Equal(flat, WorkerLocator.FindWorkerExecutable(null, null, baseDir, "linux-x64"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void NotFound_ListsEveryPathTried()
    {
        var dir = Fake.NewTempDir();
        try
        {
            var ex = Assert.Throws<BpmEngineException>(() => WorkerLocator.FindWorkerExecutable(null, null, dir, "osx-arm64"));
            Assert.Equal(BpmEngineErrorCode.WorkerNotFound, ex.ErrorCode);
            Assert.Contains(Path.Combine(dir, "runtimes", "osx-arm64", "native", WorkerLocator.ExecutableName), ex.Message);
            Assert.Contains(Path.Combine(dir, "output", "osx-arm64", "bin", WorkerLocator.ExecutableName), ex.Message);
            Assert.Contains("NativeAssets", ex.Message);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void DefaultOverload_UsesTheEnvironment()
    {
        var ex = Assert.Throws<BpmEngineException>(() => WorkerLocator.FindWorkerExecutable(Path.Combine(Fake.NewTempDir(), "x")));
        Assert.Equal(BpmEngineErrorCode.WorkerNotFound, ex.ErrorCode);
        Assert.Equal(Fake.WorkerPath, WorkerLocator.FindWorkerExecutable(Fake.WorkerPath));
    }

    [Fact]
    public void RuntimeIdentifiers()
    {
        Assert.Equal("linux-x64", WorkerLocator.BuildRuntimeIdentifier("linux", System.Runtime.InteropServices.Architecture.X64));
        Assert.Equal("linux-musl-arm64", WorkerLocator.BuildRuntimeIdentifier("linux-musl", System.Runtime.InteropServices.Architecture.Arm64));
        Assert.Equal("win-x86", WorkerLocator.BuildRuntimeIdentifier("win", System.Runtime.InteropServices.Architecture.X86));
        Assert.Equal("linux-arm", WorkerLocator.BuildRuntimeIdentifier("linux", System.Runtime.InteropServices.Architecture.Arm));
        Assert.Equal("linux-s390x", WorkerLocator.BuildRuntimeIdentifier("linux", System.Runtime.InteropServices.Architecture.S390x));
        Assert.Matches("^(osx|linux|linux-musl|win|unix)-[a-z0-9]+$", Rid);
        Assert.Equal("nanobpm_worker.exe", WorkerLocator.GetExecutableName(true));
        Assert.Equal("nanobpm_worker", WorkerLocator.GetExecutableName(false));
    }

    [Fact]
    public void MuslDetection()
    {
        var dir = Fake.NewTempDir();
        try
        {
            Assert.False(WorkerLocator.IsMusl(dir));
            Assert.False(WorkerLocator.IsMusl(Path.Combine(dir, "missing")));
            Touch(Path.Combine(dir, "ld-musl-x86_64.so.1"));
            Assert.True(WorkerLocator.IsMusl(dir));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Prepare_RestoresTheExecuteBit()
    {
        if (OperatingSystem.IsWindows())
            return;
        var dir = Fake.NewTempDir();
        try
        {
            var path = Touch(Path.Combine(dir, WorkerLocator.ExecutableName));
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            WorkerLocator.Prepare(path);
            Assert.True((File.GetUnixFileMode(path) & UnixFileMode.UserExecute) != 0);
            WorkerLocator.EnsureExecutable(Path.Combine(dir, "missing")); // never throws
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static string Touch(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
        return Path.GetFullPath(path);
    }
}
