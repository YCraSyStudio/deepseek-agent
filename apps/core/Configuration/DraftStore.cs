using System.Text.Json;
using System.Text.Json.Nodes;

namespace YCraSy.Agent.Runtime.Configuration;

public sealed class DraftStore(SettingsStore settings)
{
    private readonly SemaphoreSlim gate = new(1, 1);

    public async Task<object> HandleAsync(JsonElement input, CancellationToken ct)
    {
        var requestId = input.GetProperty("requestId").GetString();
        try
        {
            var id = input.TryGetProperty("conversationId", out var conversation) ? conversation.GetString() : null;
            var operation = input.GetProperty("operation").GetString();
            if (id != null && (!Guid.TryParseExact(id, "N", out var parsed) || parsed.ToString("N") != id))
                throw new InvalidDataException();
            var (config, _) = await settings.ReadAsync(ct);
            if (config["historyEnabled"] is not true && operation != "delete")
                return new { type = "chatDraftResult", requestId, error = "Draft persistence disabled in private mode." };
            var path = Location(id);
            await gate.WaitAsync(ct);
            try
            {
                if (operation == "delete")
                {
                    File.Delete(path);
                    return new { type = "chatDraftResult", requestId };
                }
                JsonObject data = new();
                if (File.Exists(path))
                {
                    var file = new FileInfo(path);
                    if (file.LinkTarget != null || file.Length > 8_388_608) throw new InvalidDataException();
                    data = JsonNode.Parse(await File.ReadAllTextAsync(path, ct)) as JsonObject ?? throw new InvalidDataException();
                }
                if (operation == "read")
                    return new { type = "chatDraftResult", requestId, draft = data["draft"], attachments = data["attachments"] };
                if (operation != "write") throw new InvalidDataException();
                foreach (var field in new[] { "draft", "attachments" })
                {
                    if (!input.TryGetProperty(field, out var payload)) continue;
                    if (payload.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
                    data[field] = JsonNode.Parse(payload.GetRawText());
                }
                var bytes = JsonSerializer.SerializeToUtf8Bytes(data);
                if (bytes.Length > 8_388_608) throw new InvalidDataException();
                var temp = path + "." + Guid.NewGuid().ToString("N");
                try
                {
                    await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        AgentPaths.Restrict(temp);
                        await stream.WriteAsync(bytes, ct);
                        stream.Flush(true);
                    }
                    File.Move(temp, path, true);
                }
                finally { File.Delete(temp); }
                return new { type = "chatDraftResult", requestId };
            }
            finally { gate.Release(); }
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new { type = "chatDraftResult", requestId, error = "The chat draft could not be accessed." };
        }
    }

    internal static string Location(string? id) => Path.Combine(AgentPaths.Home, $"runtime-draft-{id ?? "new"}.json");
}
