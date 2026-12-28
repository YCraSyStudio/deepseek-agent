using System.Collections.Concurrent;
using System.Text.Json;

namespace YCraSy.Agent.Runtime.Model;

public sealed record EditorOperation(string Channel, string Revision, string ConversationId,
    string GenerationId, string Mode, string BaseUrl, ToolCall Call);
public sealed record EditorReply(string Operation, string? Result);

public sealed class EditorBridge(IGenerationEvents events, IGenerationSettings settings)
{
    private sealed class Pending(EditorOperation operation)
    {
        public readonly EditorOperation Operation = operation;
        public readonly TaskCompletionSource<string> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Claimed;
    }

    private readonly ConcurrentDictionary<string, Pending> pending = [];

    private static readonly Dictionary<string, (string Description, string[] Arguments)> Tools = new()
    {
        ["list_open_documents"] = ("List open editor documents in the bound workspace with user approval.", []),
        ["read_open_document"] = ("Read the current text of a listed open document with user approval.", ["path"]),
        ["edit_file"] = ("Propose one exact text replacement in an open editor document. Requires user review.", ["path", "oldText", "newText"]),
        ["run_terminal_command"] = ("Request an unrestricted command at the workspace root. Requires separate explicit local approval.", ["command"]),
    };

    private static bool Allowed(string name, string mode) => Tools.ContainsKey(name) &&
        (mode == "full-access" || (mode is "default" or "auto-approve" && name != "run_terminal_command"));

    public static IEnumerable<object> Definitions(string mode) =>
        Tools.Where(t => Allowed(t.Key, mode)).Select(t => new
        {
            type = "function", function = new
            {
                name = t.Key, description = t.Value.Description,
                parameters = new { type = "object", properties = t.Value.Arguments.ToDictionary(
                    key => key, _ => new { type = "string" }), required = t.Value.Arguments, additionalProperties = false }
            }
        });

    public static IEnumerable<object> Catalog(string mode) => Tools.Where(t => Allowed(t.Key, mode)).Select(t => new
    {
        name = t.Key, description = t.Value.Description,
        parameters = t.Value.Arguments.Select(name => new { name, type = "string", required = true, description = name })
    });

    public static bool Handles(string name) => Tools.ContainsKey(name);

    public async Task<string> InvokeAsync(EditorOperation operation, CancellationToken ct)
    {
        var name = operation.Call.Function.Name;
        if (!Allowed(name, operation.Mode) || string.IsNullOrEmpty(operation.Revision))
            throw new GenerationException("No permission for this editor operation.");
        using var args = JsonDocument.Parse(operation.Call.Function.Arguments);
        var expected = Tools[name].Arguments;
        var root = args.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != expected.Length ||
            expected.Any(key => !root.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String))
            throw new GenerationException("Invalid editor arguments.");
        var id = Guid.NewGuid().ToString("N");
        var entry = new Pending(operation);
        if (!pending.TryAdd(id, entry)) throw new GenerationException("Editor request unavailable.");
        try
        {
            ct.ThrowIfCancellationRequested();
            events.Publish(operation.Channel, new { type = "editorRequest", id, operation.Revision,
                operation.ConversationId, operation.GenerationId, operation.Call });
            return await entry.Result.Task.WaitAsync(TimeSpan.FromMinutes(3), ct);
        }
        catch (TimeoutException) { throw new GenerationException("Editor timed out. Check the document before retrying."); }
        finally
        {
            pending.TryRemove(id, out _);
            events.Publish(operation.Channel, new { type = "editorClosed", id });
        }
    }

    // A replayed SSE request cannot execute twice. The adapter claims it after user review.
    public async Task<bool> ReplyAsync(string channel, string id, EditorReply reply, CancellationToken ct)
    {
        if (!pending.TryGetValue(id, out var entry) || entry.Operation.Channel != channel) return false;
        if (reply.Operation == "claim")
        {
            var current = await settings.ReadSettingsAsync(ct);
            return current.BaseUrl == entry.Operation.BaseUrl && current.PermissionMode == entry.Operation.Mode && pending.ContainsKey(id) &&
                Interlocked.CompareExchange(ref entry.Claimed, 1, 0) == 0;
        }
        if (reply.Operation == "reject")
            return entry.Result.TrySetException(new GenerationException("Editor operation declined, stale or unavailable."));
        return reply.Operation == "finish" && Volatile.Read(ref entry.Claimed) == 1 &&
            reply.Result is { Length: <= 128000 } && entry.Result.TrySetResult(reply.Result);
    }
}
