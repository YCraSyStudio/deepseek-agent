using System.IO.Compression;
using System.Text.Json;
using YCraSy.Agent.Runtime.Model;

namespace YCraSy.Agent.Runtime.Configuration;

// One explicitly supplied backup per request. Nothing is extracted to a workspace or read by host path.
internal static class HistoryImport
{
    private const int Maximum = 64 * 1024 * 1024;

    public static async Task<IResult> ImportAsync(HttpContext context, GenerationService engine)
    {
        var request = context.Request;
        if (request.Headers.ContainsKey("Origin") || request.Headers["X-YcraSy-Import"] != "archive-v1" ||
            request.ContentType != "application/zip" || request.ContentLength is not (> 0 and <= Maximum))
            return Results.BadRequest();
        try
        {
            using var zipBytes = new MemoryStream();
            await request.Body.CopyToAsync(zipBytes, context.RequestAborted);
            zipBytes.Position = 0;
            using var zip = new ZipArchive(zipBytes, ZipArchiveMode.Read);
            var files = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
            var remaining = Maximum;
            foreach (var file in zip.Entries)
            {
                if (files.Count >= 10_001 || file.Length is < 1 or > 5_242_880 ||
                    file.Length > remaining || !files.TryAdd(file.FullName, file)) return Results.BadRequest();
                remaining -= (int)file.Length;
            }
            async Task<JsonElement> ReadAsync(string name)
            {
                var entry = files[name];
                await using var stream = entry.Open();
                var bytes = new byte[(int)entry.Length];
                await stream.ReadExactlyAsync(bytes, context.RequestAborted);
                if (stream.ReadByte() != -1) throw new InvalidDataException();
                return JsonSerializer.Deserialize<JsonElement>(bytes);
            }
            var manifest = await ReadAsync("manifest.json");
            var metadata = manifest.GetProperty("conversation");
            var count = manifest.GetProperty("chunks").GetInt32();
            if (manifest.GetProperty("storageSchemaVersion").GetInt32() != 1 ||
                metadata.GetProperty("schemaVersion").GetInt32() != 2 || count < 1 || count != files.Count - 1 ||
                !Guid.TryParse(metadata.GetProperty("id").GetString(), out var guid))
                return Results.BadRequest();
            var id = guid.ToString("N");
            var title = metadata.GetProperty("title").GetString();
            var model = metadata.GetProperty("model").GetString();
            if (title is not { Length: <= 4096 } || model is not { Length: > 0 and <= 256 }) return Results.BadRequest();
            List<ArchivedMessage> messages = [];
            HashSet<string> identifiers = [];
            for (var i = 0; i < count; i++)
            {
                var chunk = await ReadAsync($"{i}.json");
                foreach (var item in chunk.EnumerateArray())
                {
                    var message = item.Deserialize<ArchivedMessage>(JsonSerializerOptions.Web);
                    if (messages.Count >= 100_000 || message is not { Id.Length: > 0 and <= 512, Content: not null } ||
                        !identifiers.Add(message.Id) || message.Role is not ("assistant" or "user" or "context" or "tool" or "error"))
                        return Results.BadRequest();
                    messages.Add(message);
                }
            }
            if (messages.Count == 0) return Results.BadRequest();
            var chat = new Conversation(id, metadata.GetProperty("createdAt").GetInt64(),
                metadata.GetProperty("updatedAt").GetInt64(), [], [],
                Archive: new(title, model, messages.ToArray()));
            return engine.ImportArchive(chat) ? Results.Ok(new { id, messages = messages.Count }) : Results.Conflict();
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or KeyNotFoundException or
            InvalidOperationException or FormatException or EndOfStreamException or NotSupportedException)
        {
            return Results.BadRequest();
        }
    }
}
