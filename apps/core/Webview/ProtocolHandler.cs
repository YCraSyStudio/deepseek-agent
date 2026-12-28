using System.Text.Json;
using YCraSy.Agent.Runtime.Configuration;
using YCraSy.Agent.Runtime.Model;

namespace YCraSy.Agent.Runtime.Webview;

public sealed partial class ProtocolHandler(ConfigService config, GenerationService generations, DraftStore drafts)
{
    public const int ProtocolVersion = 5;

    public async Task HandleAsync(JsonElement message, WebviewHub hub, CancellationToken ct, string? revision)
    {
        try
        {
            if (ReadString(message, "type") is "saveConfig" or "resetConfig" or "resolveHistoryTransition"
                or "sendMessage" or "steerGeneration" or "selectModel" or "chatDraft" or "deleteConversation"
                or "getConfig" or "deleteConversations" or "consumeRecoveredDraft" or "compactContext")
            {
                await admission.WaitAsync(ct);
                try
                {
                    if (!await InterceptHistoryAsync(message, hub, ct))
                        await DispatchAsync(message, hub, ct, revision);
                }
                finally { admission.Release(); }
            }
            else await DispatchAsync(message, hub, ct, revision);
        }
        catch (GenerationException ex) { Reject(message, hub, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or InvalidDataException or KeyNotFoundException or FormatException)
        {
            Reject(message, hub, "Invalid request or unavailable account storage.");
        }
    }

    private static void Reject(JsonElement message, WebviewHub hub, string error) =>
        hub.Publish(new { type = "requestRejected", requestId = ReadRequestId(message) ?? ReadString(message, "clientRequestId"),
            action = ReadString(message, "type"), error });

    private async Task DispatchAsync(JsonElement message, WebviewHub hub, CancellationToken ct, string? revision)
    {
        var type = message.ValueKind == JsonValueKind.Object && message.TryGetProperty("type", out var kind)
            ? kind.GetString()
            : null;

        switch (type)
        {
            case "initializeProtocol":
                var requested = message.TryGetProperty("protocolVersion", out var version) && version.TryGetInt32(out var parsed)
                    ? parsed
                    : 0;
                hub.Publish(requested == ProtocolVersion
                    ? new Dictionary<string, object?>
                    {
                        ["type"] = "protocolReady",
                        ["protocolVersion"] = ProtocolVersion,
                    }
                    : new Dictionary<string, object?>
                    {
                        ["type"] = "protocolError",
                        ["supportedVersion"] = ProtocolVersion,
                        ["error"] = $"Unsupported protocol version {requested}.",
                    });
                break;

            case "chatDraft":
                hub.Publish(await drafts.HandleAsync(message, ct));
                break;
            case "selectModel":
                var model = ReadString(message, "modelId") ?? "";
                var saved = await config.SaveAsync(JsonSerializer.SerializeToElement(new { model }), ct);
                if (!saved.Outcome.Success) throw new GenerationException("Invalid model.");
                hub.Publish(new { type = "modelChanged", modelId = model });
                break;
            case "getAvailableTools":
                var catalog = SnapshotToolBroker.Catalog();
                if (revision != null)
                {
                    var mode = (await config.ReadAsync(ct)).Config["permissionMode"] as string ?? "";
                    catalog = [.. catalog, .. EditorBridge.Catalog(mode)];
                }
                hub.Publish(new { type = "availableTools", tools = catalog });
                break;
            case "testConnection":
                var connected = await config.CheckProviderAsync(ReadString(message, "baseUrl"),
                    ReadString(message, "apiKey"), ReadString(message, "model"), ct);
                hub.Publish(new { type = "connectionTestResult", success = connected,
                    error = connected ? null : "Could not verify the selected model using the provider model list." });
                break;
            case "getConfig":
                var snapshot = await config.ReadAsync(ct);
                RememberHistory(hub.Channel, snapshot.Config);
                hub.Publish(new Dictionary<string, object?>
                {
                    ["type"] = "configLoaded",
                    ["revision"] = snapshot.Revision,
                    ["config"] = snapshot.Config,
                });
                await PublishKeyStatusAsync(hub, snapshot.HasKey, snapshot.KeyPreview);
                break;

            case "saveConfig":
                var requestId = ReadRequestId(message);
                var outcome = await config.SaveAsync(message.TryGetProperty("config", out var partial) ? partial : default, ct);
                hub.Publish(new Dictionary<string, object?>
                {
                    ["type"] = "configUpdateResult",
                    ["requestId"] = requestId,
                    ["revision"] = outcome.Outcome.Revision,
                    ["operation"] = "save",
                    ["status"] = outcome.Outcome.Success ? "success" : "error",
                    ["config"] = outcome.Outcome.Config,
                    ["credentialUpdated"] = outcome.CredentialUpdated,
                    ["error"] = outcome.Outcome.Success ? null : string.Join(" ", outcome.Outcome.Errors),
                });
                if (outcome.Outcome.Success)
                {
                    var (hasKey, preview) = await config.KeyStatusAsync(ct);
                    await PublishKeyStatusAsync(hub, hasKey, preview);
                }

                break;

            case "resetConfig":
                var resetRequestId = ReadRequestId(message);
                var reset = await config.ResetAsync(ct);
                hub.Publish(new Dictionary<string, object?>
                {
                    ["type"] = "configUpdateResult",
                    ["requestId"] = resetRequestId,
                    ["revision"] = reset.Revision,
                    ["operation"] = "reset",
                    ["status"] = reset.Success ? "success" : "error",
                    ["config"] = reset.Config,
                    ["error"] = reset.Success ? null : string.Join(" ", reset.Errors),
                });
                break;

            case "deleteApiKey":
                var deleteRequestId = ReadRequestId(message);
                var deleted = await config.DeleteKeyAsync(ct);
                hub.Publish(new Dictionary<string, object?>
                {
                    ["type"] = "apiKeyDeleteResult",
                    ["requestId"] = deleteRequestId,
                    ["status"] = deleted ? "success" : "error",
                    ["error"] = deleted ? null : "The credential could not be removed.",
                });
                var (stillHasKey, stillPreview) = await config.KeyStatusAsync(ct);
                await PublishKeyStatusAsync(hub, stillHasKey, stillPreview);
                break;

            case "steerGeneration":
            case "sendMessage":
                var images = message.TryGetProperty("imageAttachments", out var attachments)
                    ? attachments.Deserialize<ImageReference[]>(JsonSerializerOptions.Web) : null;
                await generations.SubmitAsync(ReadString(message, "conversationId"),
                    ReadString(message, "clientRequestId") ?? "", ReadString(message, "text") ?? "",
                    ReadString(message, "modelId"), ReadString(message, "reasoning"), ReadFiles(message), ct,
                    type == "steerGeneration" ? ReadString(message, "generationId") ?? "" : null, revision, images, revision == null ? null : ReadString(message, "instructionText"));
                break;

            case "consumeRecoveredDraft":
                generations.Consume(ReadString(message, "conversationId") ?? "", ReadString(message, "clientRequestId") ?? "");
                break;
            case "compactContext":
                hub.Publish(generations.Compact(ReadString(message, "conversationId") ?? "", ReadRequestId(message)));
                break;
            case "getWorkspaceContext":
                hub.Publish(new { type = "workspaceContextChanged", requestId = ReadRequestId(message),
                    conversationId = ReadString(message, "conversationId"), context = new { state = "empty",
                        binding = new { schemaVersion = 1, uri = "", name = "", revision = "empty",
                            folders = Array.Empty<object>(), capabilities = new { files = false, git = false, search = false, terminal = false } } } });
                break;
            case "getRunningTasks":
                hub.Publish(new { type = "runningTasks", conversationId = ReadString(message, "conversationId"), tasks = Array.Empty<object>() });
                break;
            case "getHistory":
                hub.Publish(await generations.HistoryAsync(ct));
                break;
            case "loadConversation":
            case "loadConversationPage":
                hub.Publish(generations.Load(ReadString(message, "id") ?? "", ReadRequestId(message),
                    type == "loadConversationPage" ? ReadString(message, "cursor") ?? "" : null));
                break;
            case "deleteConversation":
                generations.Delete([ReadString(message, "id") ?? ""]);
                break;
            case "deleteConversations":
                if (!message.TryGetProperty("ids", out var ids) || ids.ValueKind != JsonValueKind.Array)
                    throw new GenerationException("Missing conversation identifiers.");
                generations.Delete(ids.EnumerateArray().Select(item => item.GetString() ?? "").ToArray());
                break;

            case "cancelGeneration":
                var cancelRequestId = ReadRequestId(message);
                var cancelGenerationId = ReadString(message, "generationId");
                var cancelConversationId = ReadString(message, "conversationId") ?? string.Empty;
                var accepted = generations.Cancel(cancelGenerationId, cancelConversationId);
                hub.Publish(new Dictionary<string, object?>
                {
                    ["type"] = "cancelGenerationResult",
                    ["requestId"] = cancelRequestId,
                    ["generationId"] = cancelGenerationId,
                    ["conversationId"] = cancelConversationId,
                    ["status"] = accepted ? "accepted" : "stale",
                });
                break;

            case "getGenerationSnapshot":
                hub.Publish(generations.Snapshot());
                break;

            case "newConversation":
                hub.Publish(new Dictionary<string, object?>
                {
                    ["type"] = "newConversationReady",
                    ["requestId"] = ReadRequestId(message),
                });
                break;

            default:
                hub.Publish(new Dictionary<string, object?>
                {
                    ["type"] = "requestRejected",
                    ["requestId"] = ReadRequestId(message),
                    ["action"] = type,
                    ["error"] = "This runtime build does not implement that request yet.",
                });
                break;
        }
    }

    private static TextSnapshot[] ReadFiles(JsonElement message)
    {
        if (!message.TryGetProperty("referencedFiles", out var files)) return [];
        if (files.ValueKind != JsonValueKind.Array || files.GetArrayLength() > 16)
            throw new GenerationException("Invalid attached files.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        List<TextSnapshot> result = [];
        var size = 0;
        foreach (var file in files.EnumerateArray())
        {
            if (ReadString(file, "type") != "file" || ReadString(file, "path") is not { Length: > 0 and <= 1024 } path ||
                ReadString(file, "content") is not { } text || !names.Add(path) || (size += text.Length) > 2_097_152)
                throw new GenerationException("Only distinct inline text snapshots are supported. Live workspace access is unavailable.");
            result.Add(new(path, text));
        }
        return result.ToArray();
    }

    private static Task PublishKeyStatusAsync(WebviewHub hub, bool hasKey, string? preview)
    {
        hub.Publish(new { type = "apiKeyStatusSettings", status = hasKey ? "configured" : "missing", keyPreview = preview });
        hub.Publish(new Dictionary<string, object?>
        {
            ["type"] = "apiKeyStatus",
            ["status"] = hasKey ? "configured" : "missing",
            ["keyPreview"] = preview,
        });
        return Task.CompletedTask;
    }

    private static string? ReadRequestId(JsonElement message) =>
        message.ValueKind == JsonValueKind.Object &&
        message.TryGetProperty("requestId", out var id) &&
        id.ValueKind == JsonValueKind.String
            ? id.GetString()
            : null;

    private static string? ReadString(JsonElement message, string name) =>
        message.ValueKind == JsonValueKind.Object &&
        message.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
