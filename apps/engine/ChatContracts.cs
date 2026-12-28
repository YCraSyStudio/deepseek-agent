namespace YCraSy.Agent.Runtime.Model;

public sealed record ChatMessage(string Role, string Content, string? Reasoning = null, ToolCall[]? Calls = null, string? CallId = null);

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
