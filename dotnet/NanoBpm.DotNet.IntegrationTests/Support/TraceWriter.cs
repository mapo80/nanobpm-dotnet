using System.Text;
using System.Text.Json;

namespace NanoBpm.DotNet.IntegrationTests.Support;

/// <summary>
/// Writes an instance's history to artifacts/traces/&lt;useCase&gt;-&lt;scenario&gt;.json at the repository
/// root, in the format the diagram renderer reads (tools/diagrams/render.mjs):
/// <c>{ useCase, scenario, title, completedElementIds, activeElementIds, takenSequenceFlows, incidentElementIds }</c>.
/// </summary>
public static class TraceWriter
{
    private static readonly Lazy<string> Folder = new(() => Path.Combine(RepositoryRoot, "artifacts", "traces"));

    /// <summary>The repository root: the nearest parent of the test folder holding NANOBPM_VERSION.</summary>
    public static string RepositoryRoot
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "NANOBPM_VERSION")))
                    return dir.FullName;
            }
            throw new InvalidOperationException("No parent folder of " + AppContext.BaseDirectory + " holds NANOBPM_VERSION.");
        }
    }

    /// <summary>The folder the traces go to.</summary>
    public static string TracesDirectory => Folder.Value;

    /// <summary>Reads the instance history from the engine and writes it as a trace. Returns the history.</summary>
    public static async Task<InstanceHistory> CaptureAsync(BpmEngine engine, long instanceKey, string useCase, string scenario, string title)
    {
        var history = await engine.GetHistoryAsync(instanceKey);
        Write(history, useCase, scenario, title);
        return history;
    }

    /// <summary>Writes a history as artifacts/traces/&lt;useCase&gt;-&lt;scenario&gt;.json and returns the file path.</summary>
    public static string Write(InstanceHistory history, string useCase, string scenario, string title)
    {
        Directory.CreateDirectory(TracesDirectory);
        var path = Path.Combine(TracesDirectory, $"{useCase}-{scenario}.json");
        File.WriteAllText(path, ToJson(history, useCase, scenario, title), new UTF8Encoding(false));
        return path;
    }

    /// <summary>The trace document: two-space indented JSON with a trailing newline, like tools/validate writes.</summary>
    public static string ToJson(InstanceHistory history, string useCase, string scenario, string title)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, NewLine = "\n" }))
        {
            json.WriteStartObject();
            json.WriteString("useCase", useCase);
            json.WriteString("scenario", scenario);
            json.WriteString("title", title);
            WriteList(json, "completedElementIds", history.CompletedElementIds);
            WriteList(json, "activeElementIds", history.ActiveElementIds);
            json.WriteStartArray("takenSequenceFlows");
            foreach (var flow in history.TakenSequenceFlows)
            {
                json.WriteStartObject();
                if (flow.Id is not null)
                    json.WriteString("id", flow.Id);
                json.WriteString("from", flow.From);
                json.WriteString("to", flow.To);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            WriteList(json, "incidentElementIds", history.IncidentElementIds);
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray()) + "\n";
    }

    private static void WriteList(Utf8JsonWriter json, string name, IReadOnlyList<string> values)
    {
        json.WriteStartArray(name);
        foreach (var value in values)
            json.WriteStringValue(value);
        json.WriteEndArray();
    }
}
