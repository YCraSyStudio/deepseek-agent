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
        ["read_file"] = ("Read up to 24000 characters of an attached snapshot by exact label. For the next page use read_file_page.", "path"),
        ["read_file_page"] = ("Read the next page using the exact cursor from a prior read_file or read_file_page result.", "cursor"),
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
        if (call.Function.Name is "read_file" or "read_file_page")
        {
            var index = Array.FindIndex(files, f => f.Path == argument);
            var offset = 0;
            if (call.Function.Name == "read_file_page")
            {
                var parts = argument.Split(':');
                if (parts.Length != 2 || !int.TryParse(parts[0], out index) || !int.TryParse(parts[1], out offset))
                    throw new GenerationException("Invalid snapshot cursor.");
            }
            if (index < 0 || index >= files.Length || offset < 0 || offset > files[index].Content.Length)
                throw new GenerationException("Requested snapshot was not attached.");
            var text = files[index].Content;
            var end = Math.Min(offset + 24000, text.Length);
            if (end < text.Length && char.IsHighSurrogate(text[end - 1])) end--;
            return JsonSerializer.Serialize(new { files[index].Path, text = text[offset..end],
                cursor = end == text.Length ? null : $"{index}:{end}" });
        }
        var matches = files.SelectMany(file => file.Content.Split('\n').Select((text, i) =>
            new { path = file.Path, line = i + 1, text })).Where(row => row.text.Contains(argument, StringComparison.Ordinal))
            .Take(100).Select(row => new { row.path, row.line, text = row.text[..Math.Min(row.text.Length, 512)] });
        return JsonSerializer.Serialize(matches);
    }
}
