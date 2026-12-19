using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace NanoBpm.DotNet;

/// <summary>Typed access to a variables map (<c>name → JSON value</c>).</summary>
public static class VariablesExtensions
{
    /// <summary>
    /// The variable <paramref name="name"/> deserialized as <typeparamref name="T"/>, or
    /// <c>default</c> when it is missing or JSON <c>null</c>.
    /// </summary>
    /// <exception cref="JsonException">The value cannot be converted to <typeparamref name="T"/>.</exception>
    public static T? GetVariable<T>(this IReadOnlyDictionary<string, JsonElement> variables, string name, JsonSerializerOptions? options = null)
    {
        if (variables is null)
            throw new ArgumentNullException(nameof(variables));
        if (name is null)
            throw new ArgumentNullException(nameof(name));
        if (!variables.TryGetValue(name, out var element) || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return default;
        return element.Deserialize<T>(options);
    }

    /// <summary>
    /// Try to read the variable <paramref name="name"/> as <typeparamref name="T"/>. False when it
    /// is missing or cannot be converted; true otherwise (a JSON <c>null</c> gives <c>default</c>).
    /// </summary>
    public static bool TryGetVariable<T>(this IReadOnlyDictionary<string, JsonElement> variables, string name, out T? value, JsonSerializerOptions? options = null)
    {
        if (variables is null)
            throw new ArgumentNullException(nameof(variables));
        if (name is null)
            throw new ArgumentNullException(nameof(name));
        value = default;
        if (!variables.TryGetValue(name, out var element))
            return false;
        if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return true;
        try
        {
            value = element.Deserialize<T>(options);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return false;
        }
    }
}

/// <summary>Base of the model types that carry variables.</summary>
public abstract class VariableScope
{
    internal static readonly IReadOnlyDictionary<string, JsonElement> NoVariables =
        new Dictionary<string, JsonElement>(StringComparer.Ordinal);

    /// <summary>The variables, as JSON values.</summary>
    public IReadOnlyDictionary<string, JsonElement> Variables { get; init; } = NoVariables;

    /// <summary>The variable <paramref name="name"/> as <typeparamref name="T"/>, or <c>default</c> when missing or null.</summary>
    /// <exception cref="JsonException">The value cannot be converted to <typeparamref name="T"/>.</exception>
    public T? GetVariable<T>(string name, JsonSerializerOptions? options = null) =>
        Variables.GetVariable<T>(name, options);

    /// <summary>Try to read the variable <paramref name="name"/> as <typeparamref name="T"/> (false when missing or not convertible).</summary>
    public bool TryGetVariable<T>(string name, [MaybeNullWhen(false)] out T value, JsonSerializerOptions? options = null)
    {
        var found = Variables.TryGetVariable<T>(name, out var v, options);
        value = v!;
        return found;
    }
}
