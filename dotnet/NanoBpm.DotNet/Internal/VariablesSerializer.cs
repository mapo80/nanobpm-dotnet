using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace NanoBpm.DotNet.Internal;

/// <summary>
/// Turns the <c>object? variables</c> arguments of the API into a JSON object.
/// </summary>
internal static class VariablesSerializer
{
    /// <summary>
    /// <paramref name="variables"/> as a detached JSON object, or null when it is null. Accepts
    /// anonymous objects, POCOs, dictionaries, <see cref="JsonObject"/>, <see cref="JsonElement"/>
    /// and <see cref="JsonDocument"/>; property names are kept as written unless
    /// <paramref name="options"/> says otherwise.
    /// </summary>
    /// <exception cref="ArgumentException">The value is not (or does not serialize to) a JSON object.</exception>
    public static JsonElement? Serialize(object? variables, JsonSerializerOptions? options, string paramName = "variables")
    {
        JsonElement element;
        switch (variables)
        {
            case null:
                return null;
            case JsonElement e:
                element = e;
                break;
            case JsonDocument d:
                element = d.RootElement;
                break;
            case JsonNode node:
                if (node is not JsonObject)
                    throw NotAnObject(paramName, node.GetValueKind().ToString());
                element = Parse(node.ToJsonString());
                return element;
            case string:
                throw NotAnObject(paramName, "a string");
            default:
                try
                {
                    element = JsonSerializer.SerializeToElement(variables, variables.GetType(), options);
                }
                catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException)
                {
                    throw new ArgumentException($"The variables could not be serialized to JSON: {ex.Message}", paramName, ex);
                }
                break;
        }
        if (element.ValueKind != JsonValueKind.Object)
            throw NotAnObject(paramName, element.ValueKind.ToString());
        return element.Clone();
    }

    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static ArgumentException NotAnObject(string paramName, string kind) =>
        new($"Variables must be a JSON object (an object, a dictionary, a JsonObject or an object JsonElement); got {kind}.", paramName);

    /// <summary>Write <c>"name": {…}</c> when <paramref name="variables"/> is not null.</summary>
    public static void Write(Utf8JsonWriter writer, string name, JsonElement? variables)
    {
        if (variables is not { } v)
            return;
        writer.WritePropertyName(name);
        v.WriteTo(writer);
    }
}

/// <summary><see cref="TimeProvider"/> delays on both target frameworks.</summary>
internal static class TimeProviderExtensions
{
    public static Task DelayAsync(this TimeProvider timeProvider, TimeSpan delay, CancellationToken ct)
    {
#if NET8_0_OR_GREATER
        return Task.Delay(delay, timeProvider, ct);
#else
        return TimeProviderTaskExtensions.Delay(timeProvider, delay, ct);
#endif
    }
}
