using System.Text.Json;
using YCraSy.Agent.Runtime.Model;

namespace YCraSy.Agent.Runtime.Webview;

public sealed partial class ProtocolHandler
{
    private readonly SemaphoreSlim admission = new(1, 1);
    private sealed record Transition(string Channel, string Request, string Phase, JsonElement Message, long Deadline);
    private Transition? transition;
    private readonly Dictionary<string, bool> knownHistory = [];

    private void RememberHistory(string channel, IReadOnlyDictionary<string, object?> settings)
    {
        if (knownHistory.Count >= 1024) knownHistory.Remove(knownHistory.Keys.First());
        knownHistory[channel] = settings["historyEnabled"] is true;
    }

    private async Task<bool> InterceptHistoryAsync(JsonElement message, WebviewHub hub, CancellationToken ct)
    {
        var type = ReadString(message, "type");
        var requestId = ReadRequestId(message);
        string? decision = null;
        if (transition?.Deadline <= Environment.TickCount64) transition = null;
        if (transition is { } pending)
        {
            if (type != "resolveHistoryTransition" || pending.Channel != hub.Channel || pending.Request != requestId)
                throw new GenerationException("A history decision is pending.");
            decision = ReadString(message, "decision");
            if (decision != "cancel" && (pending.Phase == "stop-work" ? decision != "stop" : decision is not ("save" or "discard")))
                throw new GenerationException("Invalid history decision.");
            message = pending.Message;
            type = ReadString(message, "type");
            transition = null;
        }
        else if (type == "resolveHistoryTransition") throw new GenerationException("History decision expired.");
        if (type is "sendMessage" or "steerGeneration" or "chatDraft")
        {
            if (!knownHistory.ContainsKey(hub.Channel))
                throw new GenerationException("Reload settings before submitting data. History mode may have changed.");
        }
        if (type is not ("saveConfig" or "resetConfig")) return false;
        var reset = type == "resetConfig";
        var patch = message.TryGetProperty("config", out var value) ? value : default;
        if (!reset && (patch.ValueKind != JsonValueKind.Object || !patch.TryGetProperty("historyEnabled", out _))) return false;
        var enabled = reset || patch.GetProperty("historyEnabled").GetBoolean();
        var snapshot = await config.ReadAsync(ct);
        if (snapshot.Config["historyEnabled"] is bool current && current == enabled) return false;
        var operation = reset ? "reset" : "save";
        if (decision == "cancel")
        {
            hub.Publish(new { type = "configUpdateResult", requestId, operation, status = "cancelled", snapshot.Config, snapshot.Revision });
            return true;
        }
        if (!reset && patch.TryGetProperty("apiKey", out var key) && !string.IsNullOrEmpty(key.GetString()))
            throw new GenerationException("Save credentials separately from history changes.");
        if (decision == "stop") await generations.PauseForHistoryAsync();
        var (activeGenerations, queuedMessages, hasPrivate) = generations.HistoryState();
        var phase = activeGenerations + queuedMessages > 0 ? "stop-work"
            : enabled && hasPrivate && decision is not ("save" or "discard") ? "exit-incognito" : null;
        if (phase != null)
        {
            if (string.IsNullOrEmpty(requestId)) throw new GenerationException("Missing history request ID.");
            transition = new(hub.Channel, requestId, phase, message.Clone(), Environment.TickCount64 + 120000);
            hub.Publish(new { type = "historyTransitionRequired", requestId, phase, activeGenerations, queuedMessages,
                direction = enabled ? "exit-incognito" : "enter-incognito" });
            return true;
        }
        var result = reset ? await config.ResetAsync(ct) : (await config.SaveAsync(patch, ct)).Outcome;
        if (result.Success && enabled)
        {
            try { generations.ResolvePrivateChats(decision == "save"); }
            catch
            {
                await config.SaveAsync(JsonSerializer.SerializeToElement(new { historyEnabled = false }), CancellationToken.None);
                throw;
            }
        }
        if (result.Success)
        {
            knownHistory.Clear();
            RememberHistory(hub.Channel, result.Config);
        }
        hub.Publish(new { type = "configUpdateResult", requestId, operation, result.Config, result.Revision,
            status = result.Success ? "success" : "error", error = result.Success ? null : string.Join(" ", result.Errors) });
        return true;
    }
}
