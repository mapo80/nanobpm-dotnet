using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace NanoBpm.DotNet.Internal;

/// <summary>
/// Reads what the host needs from journal records, which are otherwise opaque: the sequence
/// number (top-level <c>"seq"</c>) and, for <see cref="EngineEvent"/>, the clock and event type.
/// </summary>
internal static class RecordInspector
{
    /// <summary>
    /// The record's top-level <c>"seq"</c> (a JSON integer or decimal string), or null when it
    /// has none.
    /// </summary>
    /// <exception cref="BpmEngineException">Not a JSON object, or a malformed <c>seq</c> (ProtocolError).</exception>
    public static long? ReadSeq(string json)
    {
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json), new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                throw Malformed("a journal record is not a JSON object");
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                bool isSeq = reader.ValueTextEquals("seq");
                reader.Read();
                if (isSeq)
                {
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var n))
                        return n;
                    if (reader.TokenType == JsonTokenType.String
                        && long.TryParse(reader.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out n))
                        return n;
                    throw Malformed("a journal record has a malformed \"seq\"");
                }
                reader.Skip();
            }
            return null;
        }
        catch (JsonException ex)
        {
            throw Malformed("a journal record is not valid JSON: " + ex.Message, ex);
        }
    }

    /// <summary>
    /// Parse a record as an <see cref="EngineEvent"/>. The event type comes from the first of:
    /// an <c>"event"</c> member (externally tagged <c>{"Variant":{…}}</c>, a bare <c>"Variant"</c>
    /// string, or an object with a <c>"type"</c>), the same inside a <c>"record"</c> member, or a
    /// top-level <c>"type"</c> string. <paramref name="fallbackNowMs"/> is used when the record
    /// has no <c>"now"</c>.
    /// </summary>
    public static EngineEvent ParseEvent(JournalRecord record, long fallbackNowMs)
    {
        using var doc = JsonDocument.Parse(record.Json);
        var root = doc.RootElement;
        long now = fallbackNowMs;
        string type = "";
        JsonElement payload = root;
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("now", out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt64(out var ms))
                now = ms;
            if (!TryDescribe(root, out type, out payload)
                && !(root.TryGetProperty("record", out var inner) && inner.ValueKind == JsonValueKind.Object && TryDescribe(inner, out type, out payload)))
            {
                type = root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : "";
                payload = root;
            }
        }
        return new EngineEvent
        {
            Seq = record.Seq,
            Now = ModelParser.FromUnixMs(now),
            Type = type,
            Payload = payload.Clone(),
            Json = record.Json
        };
    }

    private static bool TryDescribe(JsonElement container, out string type, out JsonElement payload)
    {
        type = "";
        payload = default;
        if (!container.TryGetProperty("event", out var ev))
            return false;
        payload = ev;
        switch (ev.ValueKind)
        {
            case JsonValueKind.String:
                type = ev.GetString()!;
                return true;
            case JsonValueKind.Object:
                if (ev.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String)
                {
                    type = t.GetString()!;
                    return true;
                }
                using (var properties = ev.EnumerateObject())
                {
                    if (properties.MoveNext())
                    {
                        var first = properties.Current;
                        if (!properties.MoveNext())
                        {
                            type = first.Name;
                            payload = first.Value;
                        }
                    }
                }
                return true;
            default:
                return true;
        }
    }

    /// <summary>Parse several records (for <see cref="EventsCommittedEventArgs.Events"/>).</summary>
    public static IReadOnlyList<EngineEvent> ParseEvents(IReadOnlyList<JournalRecord> records, long fallbackNowMs)
    {
        var events = new EngineEvent[records.Count];
        for (int i = 0; i < events.Length; i++)
            events[i] = ParseEvent(records[i], fallbackNowMs);
        return events;
    }

    private static BpmEngineException Malformed(string detail, Exception? inner = null) =>
        new(detail, BpmEngineErrorCode.ProtocolError, inner);
}
