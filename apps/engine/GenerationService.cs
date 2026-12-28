using System.Text;

namespace YCraSy.Agent.Runtime.Model;

public sealed class GenerationService(IConversationStore store, IGenerationSettings settings,
    IModelClient client, IGenerationEvents events)
{
    private sealed class Run(Conversation chat, ModelSettings config)
    {
        public readonly string Id = Guid.NewGuid().ToString("N");
        public readonly CancellationTokenSource Stop = new();
        public readonly StringBuilder Content = new();
        public readonly List<(string Kind, StringBuilder Text)> Timeline = [];
        public readonly Conversation Chat = chat;
        public readonly ModelSettings Config = config;
    }

    private readonly object gate = new();
    private readonly Dictionary<string, Run> active = [];
    private readonly Dictionary<string, ModelSettings> scheduled = [];
    private readonly Queue<string> waiting = [];
    private int limit = 1;

    public async Task SubmitAsync(string? id, string requestId, string text, string? model, string? reasoning,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 200_000 || requestId.Length is 0 or > 128 ||
            model?.Length > 120) throw new GenerationException("Invalid message or model.");
        var config = await settings.ReadSettingsAsync(ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var prompt = new Prompt(requestId, text, now, string.IsNullOrWhiteSpace(model) ? config.Model : model,
            reasoning is "low" or "high" or "max" ? reasoning : config.Reasoning);
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            var chat = id == null ? new Conversation(Guid.NewGuid().ToString("N"), now, now, [], [])
                : store.Find(id) ?? throw new GenerationException("Unknown conversation.");
            if (chat.Contains(requestId)) return;
            if (chat.Pending.Length >= 32 || scheduled.Count >= 128)
                throw new GenerationException("Generation queue is full.");
            if (scheduled.TryGetValue(chat.Id, out var prior) && prior != config)
                throw new GenerationException("Wait for the current conversation before changing settings.");
            if (!scheduled.ContainsKey(chat.Id) && chat.Pending.Length > 0)
            {
                // Interrupted requests are drafts. A fresh submission never replays them to the provider.
                chat = chat with { Turns = [.. chat.Turns, .. chat.Pending.Select(p =>
                    new Turn(p, Guid.NewGuid().ToString("N"), "", "interrupted", now))], Pending = [] };
            }
            chat = chat with { Pending = [.. chat.Pending, prompt], UpdatedAt = now };
            store.Save(chat, config.History);
            limit = config.Concurrency;
            if (scheduled.TryAdd(chat.Id, config)) waiting.Enqueue(chat.Id);
            if (active.Count >= limit || chat.Pending.Length > 1)
                events.Publish(new { type = "messageQueued", conversationId = chat.Id, clientRequestId = requestId,
                    position = chat.Pending.Length - (active.ContainsKey(chat.Id) ? 1 : 0) });
            Pump();
        }
    }

    private void Pump()
    {
        while (active.Count < limit && waiting.TryDequeue(out var id))
        {
            var chat = store.Find(id)!;
            var run = new Run(chat, scheduled[id]);
            active.Add(id, run);
            events.Publish(new { type = "generationAccepted", conversationId = id, generationId = run.Id,
                chat.Pending[0].ClientRequestId });
            events.Publish(new { type = "showTyping", conversationId = id, generationId = run.Id });
            Activity(run, "running", chat.Pending.Length - 1);
            _ = Task.Run(() => ExecuteAsync(run));
        }
    }

    private void Activity(Run run, string status, int queuedMessages) =>
        events.Publish(new { type = "generationActivityChanged", conversationId = run.Chat.Id,
            generationId = run.Id, status, queuedMessages });

    public bool Cancel(string? generationId, string conversationId)
    {
        lock (gate)
        {
            if (!active.TryGetValue(conversationId, out var run) || run.Id != generationId) return false;
            run.Stop.Cancel();
            Activity(run, "cancelling", store.Find(conversationId)!.Pending.Length - 1);
            return true;
        }
    }

    private async Task ExecuteAsync(Run run)
    {
        var ct = run.Stop.Token;
        var conversationId = run.Chat.Id;
        var generationId = run.Id;
        var config = run.Config;
        var prompt = run.Chat.Pending[0];
        string? finish = null;
        string? error = null;
        var start = run.Chat.ContextStart;
        try
        {
            var plan = ContextPlan.Create(run.Chat, prompt, config.MaxTokens);
            if (plan.Start > start)
            {
                start = plan.Start;
                events.Publish(new { type = "contextCompacted", conversationId, generationId });
            }
            var key = await settings.ReadKeyAsync(config.BaseUrl, ct);
            if (string.IsNullOrWhiteSpace(key)) throw new GenerationException("Configure a provider credential first.");
            var bytes = 0;
            await foreach (var delta in client.StreamAsync(config.BaseUrl, key.Trim(), prompt.Model, plan.Messages,
                config.Temperature, config.TopP, plan.OutputTokens, config.Thinking, prompt.Reasoning, ct))
            {
                ct.ThrowIfCancellationRequested();
                if (delta.Kind == "finish") { finish = delta.Content; continue; }
                bytes += Encoding.UTF8.GetByteCount(delta.Content);
                if (bytes > 8 * 1024 * 1024) throw new GenerationException("Provider output exceeded the size limit.");
                lock (gate)
                {
                    if (delta.Kind == "content") run.Content.Append(delta.Content);
                    if (run.Timeline.Count == 0 || run.Timeline[^1].Kind != delta.Kind)
                        run.Timeline.Add((delta.Kind, new()));
                    run.Timeline[^1].Text.Append(delta.Content);
                    events.Publish(new { type = "streamTimelineDelta", generationId, conversationId,
                        eventId = $"{generationId}-{run.Timeline.Count}", eventType = delta.Kind, delta.Content });
                }
            }
            if (finish != "stop" || run.Content.Length == 0)
                throw new GenerationException("The provider did not complete the response.");
        }
        catch (GenerationException ex) { error = ex.Message; }
        catch (OperationCanceledException) { error = "Provider request timed out."; }
        catch (Exception) { error = "Provider or credential service unavailable."; }

        lock (gate)
        {
            var status = ct.IsCancellationRequested ? "cancelled" : error == null ? "completed" : "error";
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var queued = 0;
            try
            {
                var chat = store.Find(conversationId)!;
                var turn = new Turn(prompt, generationId, run.Content.ToString(), status, now);
                store.Save(chat with { Turns = [.. chat.Turns, turn], Pending = chat.Pending[1..],
                    ContextStart = status == "completed" ? start : chat.ContextStart, UpdatedAt = now }, config.History);
                queued = chat.Pending.Length - 1;
            }
            catch (Exception)
            {
                status = "error";
                error = "Could not save the generation. Check the conversation before retrying.";
            }
            active.Remove(conversationId);
            run.Stop.Dispose();
            if (queued > 0) waiting.Enqueue(conversationId);
            else scheduled.Remove(conversationId);
            if (status == "error") events.Publish(new { type = "streamError", generationId, conversationId, error });
            else events.Publish(new { type = "streamDone", generationId, conversationId, status,
                finish_reason = finish, generationStopReason = status == "cancelled" ? "user_cancelled" : null });
            Activity(run, queued > 0 ? "queued" : "settled", queued);
            Pump();
        }
    }

    public object Snapshot()
    {
        lock (gate)
        {
            var generations = active.Values.Select(run => new
            {
                generationId = run.Id, conversationId = run.Chat.Id,
                status = run.Stop.IsCancellationRequested ? "cancelling" : "streaming",
                userMessage = User(run.Chat.Pending[0]), content = run.Content.ToString(),
                timeline = run.Timeline.Select((item, index) => new { id = $"{run.Id}-{index + 1}",
                    type = item.Kind, content = item.Text.ToString() }).ToArray(),
                toolCalls = Array.Empty<object>(), queue = store.Find(run.Chat.Id)!.Pending[1..],
            }).ToArray();
            var recoveredDrafts = store.List().Where(c => c.Pending.Length > 0 && !scheduled.ContainsKey(c.Id))
                .Select(c => new { conversationId = c.Id, messages = c.Pending }).ToArray();
            return new { type = "generationSnapshot", generations, recoveredDrafts };
        }
    }

    private static object User(Prompt p) => new { id = p.ClientRequestId, role = "user", content = p.Text, createdAt = p.QueuedAt };

    public object History()
    {
        lock (gate)
        {
            var conversations = store.List().OrderByDescending(c => c.UpdatedAt).Select(c => new
            {
                c.Id, c.Title, c.CreatedAt, c.UpdatedAt, c.Model, workspaceUri = "",
                messageCount = c.Turns.Length * 2, sizeBytes = c.Turns.Sum(t =>
                    (long)Encoding.UTF8.GetByteCount(t.Prompt.Text) + Encoding.UTF8.GetByteCount(t.Content)),
            }).ToArray();
            return new { type = "history", conversations };
        }
    }

    public object Load(string id, string? requestId, string? cursor)
    {
        lock (gate)
        {
            var chat = store.Find(id);
            if (chat == null) return new { type = "conversationLoadRejected", requestId };
            var end = chat.Turns.Length;
            if (cursor != null && (!int.TryParse(cursor, out end) || end < 0 || end > chat.Turns.Length))
                throw new GenerationException("Invalid history cursor.");
            var first = Math.Max(0, end - 50);
            var messages = chat.Turns[first..end].SelectMany(t => new object[] { User(t.Prompt),
                new { id = t.GenerationId, generationId = t.GenerationId, role = "assistant",
                    content = t.Content, generationStatus = t.Status, createdAt = t.FinishedAt } }).ToArray();
            var next = first > 0 ? first.ToString() : null;
            if (cursor != null) return new { type = "conversationPageLoaded", id, requestId, messages,
                hasEarlierMessages = first > 0, cursor = next };
            var workspaceBinding = new { schemaVersion = 1, uri = "", name = "", revision = "empty",
                folders = Array.Empty<object>(), capabilities = new { files = false, git = false, search = false, terminal = false } };
            return new { type = "conversationLoaded", requestId, conversation = new { schemaVersion = 2,
                id, chat.Title, chat.CreatedAt, chat.UpdatedAt, chat.Model, messages, hasEarlierMessages = first > 0,
                historyCursor = next, workspaceUri = "", workspaceBinding } };
        }
    }

    public void Delete(string[] ids)
    {
        lock (gate)
        {
            if (ids.Any(id => scheduled.ContainsKey(id) || store.Find(id) == null))
                throw new GenerationException("Cannot delete a missing or busy conversation.");
            foreach (var id in ids.Distinct())
            {
                store.Delete(id);
                events.Publish(new { type = "conversationDeleted", id });
            }
        }
    }
}
