namespace YCraSy.Agent.Runtime.Model;

public sealed record ChatMessage(string Role, string Content, string? Reasoning = null, ToolCall[]? Calls = null, string? CallId = null, string[]? FileIds = null);

public sealed record ChatDelta(string Kind, string Content, ToolCall? Call = null, TokenCounts? Usage = null);

public sealed record ChatCompletion(string Content, string? Reasoning, string? FinishReason);

public interface IModelClient
{
    IAsyncEnumerable<ChatDelta> StreamAsync(
        string baseUrl,
        string apiKey,
        string model,
        IReadOnlyList<ChatMessage> messages,
        double temperature,
        double topP,
        int maxTokens,
        bool thinking, string reasoning, object[] tools,
        CancellationToken ct);
}

public sealed record ImageReference(string Id, string FileId, string Name, string MediaType,
    int Size, string Source, long UploadedAt, long ExpiresAt, string ApiBaseUrl, string CacheFileName)
{
    public bool CanUse(string endpoint, long now) =>
        Guid.TryParseExact(Id, "D", out _) && ApiBaseUrl == endpoint && UploadedAt >= 0 && ExpiresAt > now &&
        Size is > 0 and <= 67108864 && Name is { Length: > 0 and <= 512 } &&
        FileId is { Length: > 9 and <= 512 } && FileId.StartsWith("file-api-", StringComparison.Ordinal) &&
        FileId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') &&
        Source is "picker" or "clipboard" or "drop" &&
        MediaType is "image/jpeg" or "image/png" or "image/gif" or "image/webp" &&
        CacheFileName == Id + "." + (MediaType == "image/jpeg" ? "jpg" : MediaType[6..]);
}
