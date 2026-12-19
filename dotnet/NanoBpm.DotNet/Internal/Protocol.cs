using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace NanoBpm.DotNet.Internal;

/// <summary>
/// Framing of the worker protocol (docs/protocol.md): every message is a 4-byte little-endian
/// unsigned length followed by that many bytes of UTF-8 JSON.
/// </summary>
internal static class Protocol
{
    /// <summary>Protocol version this library speaks (<c>hello.protocol</c>).</summary>
    public const int Version = 1;

    /// <summary>Largest frame either side accepts (256 MiB).</summary>
    public const int MaxFrameSize = 256 * 1024 * 1024;

    /// <summary>Size of the length prefix.</summary>
    public const int HeaderSize = 4;

    /// <summary>
    /// Read exactly <paramref name="count"/> bytes. Returns the number of bytes read, which is
    /// less than <paramref name="count"/> only at end of stream.
    /// </summary>
    public static async ValueTask<int> ReadExactAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken ct)
    {
        int total = 0;
        while (total < count)
        {
#if NET8_0_OR_GREATER
            int read = await stream.ReadAsync(buffer.AsMemory(offset + total, count - total), ct).ConfigureAwait(false);
#else
            int read = await stream.ReadAsync(buffer, offset + total, count - total, ct).ConfigureAwait(false);
#endif
            if (read == 0)
                break;
            total += read;
        }
        return total;
    }

    /// <summary>
    /// Read one frame into a new, exactly-sized array. Returns null at end of stream, including a
    /// frame truncated by the worker's death.
    /// </summary>
    /// <exception cref="WorkerProtocolException">The announced length exceeds <see cref="MaxFrameSize"/>.</exception>
    public static async ValueTask<byte[]?> ReadFrameAsync(Stream stream, byte[] header, CancellationToken ct)
    {
        int read = await ReadExactAsync(stream, header, 0, HeaderSize, ct).ConfigureAwait(false);
        if (read < HeaderSize)
            return null;
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length > MaxFrameSize)
            throw new WorkerProtocolException($"the worker sent a frame of {length} bytes (limit {MaxFrameSize})");
        if (length == 0)
            return Array.Empty<byte>();
        var payload = new byte[length];
        read = await ReadExactAsync(stream, payload, 0, (int)length, ct).ConfigureAwait(false);
        return read == length ? payload : null;
    }

    /// <summary>Synchronous <see cref="ReadExactAsync"/>: returns less than <paramref name="count"/> only at end of stream.</summary>
    public static int ReadExact(Stream stream, byte[] buffer, int offset, int count)
    {
        int total = 0;
        while (total < count)
        {
            int read = stream.Read(buffer, offset + total, count - total);
            if (read == 0)
                break;
            total += read;
        }
        return total;
    }

    /// <summary>Synchronous <see cref="ReadFrameAsync"/> (null at end of stream).</summary>
    /// <exception cref="WorkerProtocolException">The announced length exceeds <see cref="MaxFrameSize"/>.</exception>
    public static byte[]? ReadFrame(Stream stream, byte[] header)
    {
        if (ReadExact(stream, header, 0, HeaderSize) < HeaderSize)
            return null;
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length > MaxFrameSize)
            throw new WorkerProtocolException($"the worker sent a frame of {length} bytes (limit {MaxFrameSize})");
        if (length == 0)
            return Array.Empty<byte>();
        var payload = new byte[length];
        return ReadExact(stream, payload, 0, (int)length) == length ? payload : null;
    }

    /// <summary>Write a whole frame (length prefix + payload) and flush.</summary>
    public static async ValueTask WriteFrameAsync(Stream stream, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (payload.Length > MaxFrameSize)
            throw new ArgumentOutOfRangeException(nameof(payload), $"Frame exceeds {MaxFrameSize} bytes");
        var header = new byte[HeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)payload.Length);
        await WriteAsync(stream, header, ct).ConfigureAwait(false);
        await WriteAsync(stream, payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Write raw bytes (array-backed memory, as produced by <see cref="RequestWriter"/>).</summary>
    public static ValueTask WriteAsync(Stream stream, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (data.IsEmpty)
            return default;
#if NET8_0_OR_GREATER
        return stream.WriteAsync(data, ct);
#else
        var segment = System.Runtime.InteropServices.MemoryMarshal.TryGetArray(data, out ArraySegment<byte> s)
            ? s
            : new ArraySegment<byte>(data.ToArray());
        return new ValueTask(stream.WriteAsync(segment.Array!, segment.Offset, segment.Count, ct));
#endif
    }

    /// <summary>Protocol <c>error.code</c> → <see cref="BpmEngineErrorCode"/> (unknown codes → Internal).</summary>
    public static BpmEngineErrorCode MapErrorCode(string? code) => code switch
    {
        "BAD_REQUEST" => BpmEngineErrorCode.BadRequest,
        "INVALID_ARGUMENT" => BpmEngineErrorCode.InvalidArgument,
        "PARSE_ERROR" => BpmEngineErrorCode.ParseError,
        "NOT_FOUND" => BpmEngineErrorCode.NotFound,
        "REJECTED" => BpmEngineErrorCode.Rejected,
        "INVALID_STATE" => BpmEngineErrorCode.InvalidState,
        _ => BpmEngineErrorCode.Internal
    };
}

/// <summary>The worker broke the protocol (oversized frame, malformed JSON, out-of-step answer).</summary>
internal sealed class WorkerProtocolException : Exception
{
    public WorkerProtocolException(string message) : base(message) { }

    public WorkerProtocolException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// Builds request frames (length prefix + UTF-8 JSON envelope) into one reusable buffer. Not
/// thread-safe: the engine sends one request at a time. The memory returned is valid until the
/// next Build call.
/// </summary>
internal sealed class RequestWriter : IBufferWriter<byte>
{
    private byte[] _buffer;
    private int _written;
    private readonly Utf8JsonWriter _json;

    public RequestWriter(int initialCapacity = 1024)
    {
        _buffer = new byte[Math.Max(initialCapacity, 64)];
        // Relaxed escaping: the frames never reach a browser, so keep non-ASCII text and
        // HTML-sensitive characters as they are (smaller frames, readable logs).
        _json = new Utf8JsonWriter(this, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    /// <summary>
    /// <c>{"id":…,"op":…,"now":…,"args":{…}}</c> (<c>now</c> omitted when null, <c>args</c> omitted
    /// when <paramref name="writeArgs"/> is null), prefixed with its length.
    /// </summary>
    public ReadOnlyMemory<byte> Build(long id, string op, long? now, Action<Utf8JsonWriter>? writeArgs)
    {
        _written = Protocol.HeaderSize; // room for the length prefix
        _json.Reset(this);
        _json.WriteStartObject();
        _json.WriteNumber("id", id);
        _json.WriteString("op", op);
        if (now is long ms)
            _json.WriteNumber("now", ms);
        if (writeArgs is not null)
        {
            _json.WriteStartObject("args");
            writeArgs(_json);
            _json.WriteEndObject();
        }
        _json.WriteEndObject();
        _json.Flush();
        int length = _written - Protocol.HeaderSize;
        if (length > Protocol.MaxFrameSize)
            throw new ArgumentException($"The request is {length} bytes, more than the protocol limit of {Protocol.MaxFrameSize}.");
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(0, Protocol.HeaderSize), (uint)length);
        return new ReadOnlyMemory<byte>(_buffer, 0, _written);
    }

    public void Advance(int count) => _written += count;

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return _buffer.AsMemory(_written);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return _buffer.AsSpan(_written);
    }

    private void Ensure(int sizeHint)
    {
        if (sizeHint < 1)
            sizeHint = 256;
        if (_buffer.Length - _written >= sizeHint)
            return;
        var bigger = new byte[Math.Max(_buffer.Length * 2, _written + sizeHint)];
        Buffer.BlockCopy(_buffer, 0, bigger, 0, _written);
        _buffer = bigger;
    }
}

/// <summary>A parsed worker response envelope.</summary>
internal sealed class WorkerResponse
{
    private static readonly IReadOnlyList<string> NoRecords = Array.Empty<string>();

    public long Id { get; private set; }
    public bool Ok { get; private set; }

    /// <summary>The <c>result</c> object (an empty object when absent). Detached from the frame buffer.</summary>
    public JsonElement Result { get; private set; }

    public IReadOnlyList<string> Records { get; private set; } = NoRecords;
    public string? ErrorCode { get; private set; }
    public string? ErrorMessage { get; private set; }

    /// <exception cref="WorkerProtocolException">Not a valid response envelope.</exception>
    public static WorkerResponse Parse(ReadOnlyMemory<byte> json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new WorkerProtocolException("the worker response is not a JSON object");
            if (!root.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var idValue))
                throw new WorkerProtocolException("the worker response has no numeric \"id\"");
            if (!root.TryGetProperty("ok", out var ok) || ok.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new WorkerProtocolException("the worker response has no boolean \"ok\"");

            var r = new WorkerResponse { Id = idValue, Ok = ok.GetBoolean() };
            if (r.Ok)
            {
                r.Result = root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
                    ? result.Clone()
                    : EmptyObject;
                if (root.TryGetProperty("records", out var records) && records.ValueKind == JsonValueKind.Array)
                {
                    var list = new List<string>(records.GetArrayLength());
                    foreach (var record in records.EnumerateArray())
                    {
                        if (record.ValueKind != JsonValueKind.String)
                            throw new WorkerProtocolException("a journal record in the worker response is not a string");
                        list.Add(record.GetString()!);
                    }
                    r.Records = list;
                }
            }
            else
            {
                r.Result = EmptyObject;
                if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                {
                    if (error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String)
                        r.ErrorCode = code.GetString();
                    if (error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
                        r.ErrorMessage = message.GetString();
                }
            }
            return r;
        }
        catch (JsonException ex)
        {
            throw new WorkerProtocolException("the worker sent malformed JSON: " + ex.Message, ex);
        }
    }

    /// <summary>An empty JSON object.</summary>
    public static JsonElement EmptyObject { get; } = CreateEmptyObject();

    private static JsonElement CreateEmptyObject()
    {
        using var doc = JsonDocument.Parse("{}");
        return doc.RootElement.Clone();
    }
}
