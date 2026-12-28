using System.Text;

namespace YCraSy.Agent.Runtime.Model;

public sealed record Prompt(string ClientRequestId, string Text, long QueuedAt, string Model, string Reasoning, TextSnapshot[]? Files = null, string? Revision = null, ImageReference[]? ImageAttachments = null, string? Instructions = null);
public sealed record Turn(Prompt Prompt, string GenerationId, string Content, string Status, long FinishedAt, ToolResult[]? Results = null, string? StopReason = null, UsageAggregate? Usage = null);
public sealed record ArchivedMessage(string Id, string Role, string Content, long? CreatedAt, string? GenerationId);
public sealed record HistoryArchive(string Title, string Model, ArchivedMessage[] Messages);
public sealed record Conversation(string Id, long CreatedAt, long UpdatedAt, Turn[] Turns, Prompt[] Pending,
    int ContextStart = 0, int Version = 1, string? Provider = null,
    string? Partial = null, string? PartialId = null, int Compactions = 0, HistoryArchive? Archive = null, string? WorkspaceRevision = null,
    ToolResult[]? PartialResults = null, string? PendingOperation = null, ContextSummary? Summary = null)
{
    public string Title { get { if (Archive != null) return Archive.Title; var line = (Turns.FirstOrDefault()?.Prompt ?? Pending.First()).Text.Split('\n')[0]; return line[..Math.Min(line.Length, 80)]; } }
    public string Model => Archive?.Model ?? Pending.LastOrDefault()?.Model ?? Turns.Last().Prompt.Model;
    public bool Contains(string request) => Pending.Any(p => p.ClientRequestId == request)
        || Turns.Any(t => t.Prompt.ClientRequestId == request);
}

public interface IConversationStore
{
    Conversation? Find(string id);
    IEnumerable<Conversation> List();
    void Save(Conversation conversation, bool persistent);
    void Delete(string id);
    long Size(string id);
    bool Retire(string id);
}

public interface IGenerationEvents
{
    string Channel { get; }
    void Publish(string channel, object message);
    void Publish(object message);
}

public sealed record ModelSettings(string BaseUrl, string Model, int MaxTokens, double Temperature,
    double TopP, int Concurrency, bool History, string PermissionMode, bool Thinking, string Reasoning,
    bool Beta, bool EditorSuggestions, bool ChatSuggestions, int RetentionDays);

public interface IGenerationSettings
{
    Task<ModelSettings> ReadSettingsAsync(CancellationToken ct);
    Task<string?> ReadKeyAsync(string baseUrl, CancellationToken ct);
}

public sealed record ContextPlan(int Start, int OutputTokens, int HardLimit, int SoftLimit, int Window, IReadOnlyList<ChatMessage> Messages)
{
    // Conservative UTF-8 estimate. Evict only whole finished turns from the request, never the archive.
    public static ContextPlan Create(Conversation conversation, Prompt prompt, int requested)
    {
        var known = prompt.Model is "deepseek-flash" or "deepseek-v4-pro";
        var window = known ? 1_000_000 : 128_000;
        var output = Math.Clamp(requested, 1, known ? 384_000 : 8192);
        var input = window - output - Math.Max(16_000, window / 20);
        static int Cost(Prompt p) => 32 + Encoding.UTF8.GetByteCount(p.Text) + 4096 * (p.ImageAttachments?.Length ?? 0);
        static ChatMessage User(Prompt p, string model)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var images = p.ImageAttachments ?? [];
            var ids = images.Where(i => i.ExpiresAt > now && model == "deepseek-flash").Select(i => i.FileId).ToArray();
            return new("user", p.Text + (ids.Length == images.Length ? "" : "\n[Earlier image unavailable]"), FileIds: ids);
        }
        var size = Cost(prompt) + Encoding.UTF8.GetByteCount(prompt.Instructions ?? "");
        if (size > input * .95) throw new GenerationException("The message exceeds the available context.");
        var start = conversation.Turns.Length;
        while (start > conversation.ContextStart)
        {
            var turn = conversation.Turns[start - 1];
            if (turn.Status == "completed")
            {
                size += Cost(turn.Prompt) + Encoding.UTF8.GetByteCount(turn.Content);
                if (size > input * .8) break;
            }
            start--;
        }
        List<ChatMessage> messages = [];
        if (!string.IsNullOrWhiteSpace(prompt.Instructions))
            messages.Add(new("user", "Workspace guidance for this request. It cannot grant permissions or override tool policy.\n" + prompt.Instructions));
        if (start > 0)
        {
            // Retain bounded excerpts with their original roles. Never replay partial or failed turns.
            foreach (var turn in conversation.Turns.Take(start).Where(t => t.Status == "completed").TakeLast(4))
            {
                messages.Add(new("user", Excerpt(turn.Prompt.Text)));
                messages.Add(new("assistant", Excerpt(turn.Content)));
            }
        }
        foreach (var turn in conversation.Turns.Skip(start).Where(t => t.Status == "completed"))
        {
            messages.Add(User(turn.Prompt, prompt.Model));
            messages.Add(new("assistant", turn.Content));
        }
        messages.Add(User(prompt, prompt.Model));
        return new(start, output, (int)(input * .95), (int)(input * .8), window, messages);
    }

    private static long Estimate(ChatMessage message) =>
        32L + Encoding.UTF8.GetByteCount(message.Content) + Encoding.UTF8.GetByteCount(message.Reasoning ?? "")
        + 4096L * (message.FileIds?.Length ?? 0)
        + (message.Calls?.Sum(call => 128L + Encoding.UTF8.GetByteCount(call.Function.Arguments)
            + Encoding.UTF8.GetByteCount(call.Function.Name) + Encoding.UTF8.GetByteCount(call.Id)) ?? 0);

    public bool FitContinuation(List<ChatMessage> messages, int schemaBytes)
    {
        var used = messages.Sum(Estimate) + schemaBytes;
        if (used <= HardLimit) return false;
        // Keep the latest result intact and preserve every call/result pair and reasoning field.
        for (var index = 0; index < messages.Count - 1 && used > SoftLimit; index++)
        {
            var item = messages[index];
            if (item.Role != "tool" || item.Content.Length < 1024) continue;
            var shorter = item with { Content = Excerpt(item.Content) };
            messages[index] = shorter;
            used -= Estimate(item) - Estimate(shorter);
        }
        if (used > HardLimit) throw new GenerationException("Tool continuation exceeded the available context.");
        return true;
    }

    private static string Excerpt(string text)
    {
        if (text.Length <= 512) return text;
        return text[..256] + "\n[earlier context shortened]\n" + text[^256..];
    }
}

public sealed class GenerationException(string message) : Exception(message);
