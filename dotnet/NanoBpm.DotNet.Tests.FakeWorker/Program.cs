// Fake nanobpm_worker for the NanoBpm.DotNet unit tests. Speaks the worker protocol
// (docs/protocol.md) on top of FakeEngine, an in-memory engine that runs BPMN processes as a
// straight sequence of their tasks and catch events: enough to exercise every operation.
//
// Process-wide modes (environment variables):
//   FAKE_EXIT_AT_STARTUP=<code>   write a line to stderr and exit with <code> before reading anything
//   FAKE_START_DELAY_MS=<ms>      sleep before reading the first request
//   FAKE_HELLO=hang|error|protocol2|garbage|wrong-id   misbehave on hello
//   FAKE_STDERR_NOISE=<bytes>     write that many bytes to stderr at start, then "FAKE-STDERR-END"
//   FAKE_CRASH_ON_REQUEST=<n>     exit(134) on receiving the n-th request (1-based, hello included)
//   FAKE_IGNORE_SHUTDOWN=1        on shutdown / end of stdin, hang instead of exiting
//   FAKE_LOG=<path>               append one line per request: "<op> frame=<bytes> records=<n> final=<bool>"
//   FAKE_RESTORE_REJECT=1         reject the final restore request (INVALID_ARGUMENT)
//   FAKE_NO_SEQ=1                 emit journal records without a "seq" field
//
// Per-request faults: any top-level string argument "fault:<name>" (e.g. a process id or a
// message name), or a fault armed for an operation with {"op":"fakeArm","args":{"op":..,"fault":..}}:
//   crash, crash-partial, truncated, hang, sleep=<ms>, garbage, non-object, oversized, wrong-id,
//   error=<CODE>, internal, bad-seq, bad-record, records=<n>, stderr, warnings, empty-ok
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NanoBpm.DotNet.Tests.FakeWorker;

var stdin = Console.OpenStandardInput();
var stdout = Console.OpenStandardOutput();
var stderr = Console.OpenStandardError();

string? Env(string name) => Environment.GetEnvironmentVariable(name);

if (Env("FAKE_EXIT_AT_STARTUP") is { Length: > 0 } exitCode)
{
    WriteStderr("fake worker: exiting at startup as requested\n");
    return int.Parse(exitCode);
}
if (Env("FAKE_STDERR_NOISE") is { Length: > 0 } noise)
{
    int total = int.Parse(noise);
    var line = Encoding.UTF8.GetBytes(new string('n', 1023) + "\n");
    for (int written = 0; written < total; written += line.Length)
        stderr.Write(line, 0, Math.Min(line.Length, total - written));
    WriteStderr("FAKE-STDERR-END\n");
}
if (Env("FAKE_START_DELAY_MS") is { Length: > 0 } delay)
    Thread.Sleep(int.Parse(delay));

var helloMode = Env("FAKE_HELLO");
int crashOn = int.TryParse(Env("FAKE_CRASH_ON_REQUEST"), out var n) ? n : 0;
bool ignoreShutdown = Env("FAKE_IGNORE_SHUTDOWN") == "1";
var logPath = Env("FAKE_LOG");
var engine = new FakeEngine
{
    RejectRestore = Env("FAKE_RESTORE_REJECT") == "1",
    OmitSeq = Env("FAKE_NO_SEQ") == "1"
};
var armed = new Dictionary<string, string>();
int requestCount = 0;

while (true)
{
    var frame = ReadFrame(stdin);
    if (frame is null)
        break;
    requestCount++;
    if (crashOn > 0 && requestCount == crashOn)
    {
        WriteStderr($"fake worker: crashing on request {requestCount}\n");
        Environment.Exit(134);
    }

    JsonObject? request;
    try
    {
        request = JsonNode.Parse(frame) as JsonObject;
    }
    catch (JsonException)
    {
        request = null;
    }
    if (request is null)
    {
        Send(Error(0, "BAD_REQUEST", "frame is not a JSON object"));
        continue;
    }

    long id = request["id"] is JsonValue idValue && idValue.TryGetValue<long>(out var parsedId) ? parsedId : 0;
    var op = request["op"]?.GetValue<string>() ?? "";
    var reqArgs = request["args"] as JsonObject ?? new JsonObject();
    long? now = request["now"] is JsonValue nowValue && nowValue.TryGetValue<long>(out var parsedNow) ? parsedNow : null;
    Log(op, frame.Length, reqArgs);

    if (op == "hello")
    {
        switch (helloMode)
        {
            case "hang":
                Thread.Sleep(Timeout.Infinite);
                break;
            case "error":
                Send(Error(id, "INTERNAL", "fake hello failure"));
                continue;
            case "garbage":
                WriteFrame(Encoding.UTF8.GetBytes("this is not json"));
                continue;
            case "wrong-id":
                Send(Ok(id + 1, new JsonObject(), null));
                continue;
        }
        Send(Ok(id, new JsonObject
        {
            ["protocol"] = helloMode == "protocol2" ? 2 : 1,
            ["workerVersion"] = "0.1.0-fake",
            ["engineRevision"] = "fake-" + Environment.ProcessId,
            ["seq"] = engine.Seq,
            ["clock"] = engine.Clock
        }, null));
        continue;
    }
    if (op == "shutdown")
    {
        Send(Ok(id, new JsonObject(), null));
        break;
    }
    if (op == "fakeArm")
    {
        armed[reqArgs["op"]!.GetValue<string>()] = reqArgs["fault"]!.GetValue<string>();
        Send(Ok(id, new JsonObject(), null));
        continue;
    }

    var fault = FindFault(reqArgs);
    if (fault is null && armed.Remove(op, out var armedFault))
        fault = armedFault;
    if (fault is not null && HandleFault(fault, id))
        continue;

    try
    {
        var (result, records) = engine.Execute(op, reqArgs, now);
        Send(Ok(id, result, records));
    }
    catch (FakeError e)
    {
        Send(Error(id, e.Code, e.Message));
    }
}

if (ignoreShutdown)
    Thread.Sleep(Timeout.Infinite);
return 0;

// ---------------------------------------------------------------- faults

static string? FindFault(JsonObject args)
{
    foreach (var (_, value) in args)
    {
        if (value is JsonValue v && v.TryGetValue<string>(out var s) && s.StartsWith("fault:", StringComparison.Ordinal))
            return s["fault:".Length..];
    }
    return null;
}

// True when the fault produced the whole answer (or none).
bool HandleFault(string fault, long id)
{
    switch (fault)
    {
        case "crash":
            WriteStderr("fake worker: crash requested\n");
            Environment.Exit(134);
            return true;
        case "crash-partial":
            stdout.Write(new byte[] { 200, 0 });
            stdout.Flush();
            Environment.Exit(134);
            return true;
        case "truncated":
        {
            var header = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(header, 100);
            stdout.Write(header);
            stdout.Write(Encoding.UTF8.GetBytes("{\"id\":1,"));
            stdout.Flush();
            Environment.Exit(3);
            return true;
        }
        case "hang":
            Thread.Sleep(Timeout.Infinite);
            return true;
        case "garbage":
            WriteFrame(Encoding.UTF8.GetBytes("<<not json>>"));
            return true;
        case "non-object":
            WriteFrame(Encoding.UTF8.GetBytes("[1,2,3]"));
            return true;
        case "oversized":
        {
            var header = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(header, 0xFFFFFFF0);
            stdout.Write(header);
            stdout.Flush();
            return true;
        }
        case "wrong-id":
            Send(Ok(id + 1000, new JsonObject(), null));
            return true;
        case "internal":
            Send(Error(id, "INTERNAL", "fake internal error"));
            return true;
        case "bad-seq":
            Send(Ok(id, new JsonObject(), new JsonArray($"{{\"seq\":{engine.Seq + 5},\"now\":0,\"event\":{{\"Bad\":{{}}}}}}")));
            return true;
        case "bad-record":
            Send(Ok(id, new JsonObject(), new JsonArray("this is not a record")));
            return true;
        case "stderr":
            WriteStderr("fake worker: some diagnostic output\n");
            Send(Ok(id, new JsonObject(), null));
            return true;
        case "warnings":
            Send(Ok(id, new JsonObject { ["warnings"] = new JsonArray("fake warning 1", "fake warning 2") }, null));
            return true;
        case "empty-ok":
            Send(new JsonObject { ["id"] = id, ["ok"] = true });
            return true;
    }
    if (fault.StartsWith("sleep=", StringComparison.Ordinal))
    {
        Thread.Sleep(int.Parse(fault["sleep=".Length..]));
        Send(Ok(id, new JsonObject(), null));
        return true;
    }
    if (fault.StartsWith("error=", StringComparison.Ordinal))
    {
        Send(Error(id, fault["error=".Length..], "fake error " + fault["error=".Length..]));
        return true;
    }
    if (fault.StartsWith("records=", StringComparison.Ordinal))
    {
        int count = int.Parse(fault["records=".Length..]);
        Send(Ok(id, new JsonObject(), engine.SyntheticRecords(count)));
        return true;
    }
    return false;
}

// ---------------------------------------------------------------- envelopes and framing

static JsonObject Ok(long id, JsonObject result, JsonArray? records)
{
    var o = new JsonObject { ["id"] = id, ["ok"] = true, ["result"] = result };
    if (records is { Count: > 0 })
        o["records"] = records;
    return o;
}

static JsonObject Error(long id, string code, string message) =>
    new() { ["id"] = id, ["ok"] = false, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

void Send(JsonObject o) => WriteFrame(Encoding.UTF8.GetBytes(o.ToJsonString()));

void WriteFrame(byte[] payload)
{
    Span<byte> header = stackalloc byte[4];
    BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)payload.Length);
    stdout.Write(header);
    stdout.Write(payload);
    stdout.Flush();
}

void WriteStderr(string text)
{
    stderr.Write(Encoding.UTF8.GetBytes(text));
    stderr.Flush();
}

void Log(string op, int frameLength, JsonObject args)
{
    if (string.IsNullOrEmpty(logPath))
        return;
    int records = args["records"] is JsonArray a ? a.Count : 0;
    bool final = args["final"] is JsonValue f && f.TryGetValue<bool>(out var b) && b;
    File.AppendAllText(logPath, $"{op} frame={frameLength} records={records} final={final.ToString().ToLowerInvariant()} pid={Environment.ProcessId}\n");
}

static byte[]? ReadFrame(Stream s)
{
    var header = new byte[4];
    if (!ReadExact(s, header))
        return null;
    var len = BinaryPrimitives.ReadUInt32LittleEndian(header);
    var buf = new byte[len];
    return ReadExact(s, buf) ? buf : null;
}

static bool ReadExact(Stream s, byte[] buf)
{
    int total = 0;
    while (total < buf.Length)
    {
        int read = s.Read(buf, total, buf.Length - total);
        if (read == 0)
            return false;
        total += read;
    }
    return true;
}
