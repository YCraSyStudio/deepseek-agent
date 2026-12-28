using System.Text.Json;

namespace YCraSy.Agent.Runtime.Model;

public sealed record TextSnapshot(string Path, string Content);
public sealed record ToolFunction(string Name, string Arguments);
public sealed record ToolCall(string Id, ToolFunction Function, string Type = "function");
public sealed record ToolResult(ToolCall Call, string Result, int Round);

public interface IToolBroker
{
    object[] Definitions(Prompt prompt, string permissionMode);
    string Execute(Prompt prompt, string permissionMode, ToolCall call, CancellationToken ct);
}

// Capabilities consist exclusively of immutable bytes supplied for this turn. No host path resolution.
public sealed class SnapshotToolBroker : IToolBroker
{
    private static readonly Dictionary<string, (string Description, string? Parameter)> Tools = new()
    {
        ["list_workspace"] = ("List only the text snapshots attached to this request.", null),
        ["read_file"] = ("Read an attached snapshot by exact label. Host files are unavailable.", "path"),
        ["search_content"] = ("Find literal text across attached snapshots.", "query"),
    };

    public static object[] Catalog() => Tools.Select(entry => (object)new
    {
        name = entry.Key, description = entry.Value.Description,
        parameters = entry.Value.Parameter is { } name
            ? new object[] { new { name, type = "string", required = true, description = name } }
            : Array.Empty<object>(),
    }).ToArray();

    private static bool Permitted(Prompt prompt, string mode) =>
        prompt.Files is { Length: > 0 } && mode is "default" or "auto-approve" or "full-access";

    public object[] Definitions(Prompt prompt, string permissionMode)
    {
        if (!Permitted(prompt, permissionMode)) return [];
        return Tools.Select(entry =>
        {
            var parameter = entry.Value.Parameter;
            Dictionary<string, object> properties = [];
            if (parameter != null) properties[parameter] = new { type = "string" };
            return (object)new { type = "function", function = new { name = entry.Key,
                description = entry.Value.Description, parameters = new { type = "object", properties,
                    required = properties.Keys.ToArray(), additionalProperties = false } } };
        }).ToArray();
    }

    public string Execute(Prompt prompt, string permissionMode, ToolCall call, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Permitted(prompt, permissionMode) || !Tools.TryGetValue(call.Function.Name, out var definition))
            throw new GenerationException("Tool denied. No host filesystem or command capability was granted.");
        using var args = JsonDocument.Parse(call.Function.Arguments);
        var root = args.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != (definition.Parameter == null ? 0 : 1))
            throw new GenerationException("Invalid tool arguments.");
        var files = prompt.Files!;
        if (definition.Parameter == null) return JsonSerializer.Serialize(files.Select(f => f.Path));
        if (!root.TryGetProperty(definition.Parameter, out var value) || value.ValueKind != JsonValueKind.String ||
            value.GetString() is not { Length: > 0 and <= 1024 } argument)
            throw new GenerationException("Invalid tool parameter.");
        if (call.Function.Name == "read_file")
            return files.SingleOrDefault(f => f.Path == argument)?.Content
                ?? throw new GenerationException("Requested snapshot was not attached.");
        var matches = files.SelectMany(file => file.Content.Split('\n').Select((text, i) =>
            new { path = file.Path, line = i + 1, text })).Where(row => row.text.Contains(argument, StringComparison.Ordinal))
            .Take(100);
        return JsonSerializer.Serialize(matches);
    }
}
