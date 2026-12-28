using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace YCraSy.Agent.Runtime.Model;

public sealed class DeepSeekClient(HttpClient http) : IModelClient
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(120);

    public async IAsyncEnumerable<ChatDelta> StreamAsync(
        string baseUrl,
        string apiKey,
        string model,
        IReadOnlyList<ChatMessage> messages,
        double temperature,
        double topP,
        int maxTokens,
        bool thinking, string reasoning, object[] tools,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["stream"] = true,
            ["thinking"] = new { type = thinking ? "enabled" : "disabled" },
            ["max_tokens"] = maxTokens,
            ["messages"] = messages.Select(message =>
            {
                var wire = new Dictionary<string, object?> { ["role"] = message.Role, ["content"] = message.Content };
                if (message.FileIds is { Length: > 0 } ids)
                    wire["content"] = new object[] { new { type = "text", text = message.Content } }
                        .Concat(ids.Select(id => new { type = "file", file_id = id })).ToArray();
                if (message.Calls != null) wire["tool_calls"] = JsonSerializer.SerializeToElement(message.Calls, JsonSerializerOptions.Web);
                if (message.CallId != null) wire["tool_call_id"] = message.CallId;
                if (thinking && message.Role == "assistant") wire["reasoning_content"] = message.Reasoning ?? "";
                return wire;
            }).ToArray(),
        };
        if (baseUrl is "https://api.deepseek.com" or "https://api.deepseek.com/v1" or "https://api.deepseek.com/beta")
            payload["stream_options"] = new { include_usage = true };
        if (tools.Length > 0) payload["tools"] = tools;
        if (thinking) payload["reasoning_effort"] = reasoning;
        else
        {
            payload["temperature"] = temperature;
            payload["top_p"] = topP;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl.TrimEnd('/')}/chat/completions")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(IdleTimeout);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);

        if (!response.IsSuccessStatusCode)
        {
            throw new GenerationException($"Provider request failed (HTTP {(int)response.StatusCode}).");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var calls = new SortedDictionary<int, (string Id, string Name, string Arguments)>();
        while (true)
        {
            timeout.CancelAfter(IdleTimeout);
            var line = await reader.ReadLineAsync(timeout.Token);
            if (line == null) throw new GenerationException("Provider stream interrupted.");
            if (line.Length > 1_048_576) throw new GenerationException("Provider event too large.");
            if (line.Length == 0 || line.StartsWith(':'))
            {
                continue;
            }

            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var data = line[5..].Trim();
            if (data.Length == 0)
            {
                continue;
            }

            if (string.Equals(data, "[DONE]", StringComparison.Ordinal))
            {
                foreach (var (index, call) in calls)
                {
                    if (index < 0 || call.Id.Length == 0 || call.Name.Length == 0)
                        throw new GenerationException("Incomplete tool call.");
                    yield return new ChatDelta("tool", "", new(call.Id, new(call.Name, call.Arguments)));
                }
                yield break;
            }

            foreach (var delta in ReadDeltas(data, calls))
            {
                yield return delta;
            }
        }
    }

    private static IEnumerable<ChatDelta> ReadDeltas(string data, SortedDictionary<int, (string Id, string Name, string Arguments)> calls)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(data);
        }
        catch (JsonException)
        {
            throw new GenerationException("Invalid provider stream.");
        }

        using (document)
        {
            if (document.RootElement.TryGetProperty("error", out _))
                throw new GenerationException("Provider stream reported an error.");
            if (document.RootElement.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                static int? Count(JsonElement value, string key) =>
                    value.TryGetProperty(key, out var number) && number.ValueKind == JsonValueKind.Number &&
                    number.TryGetInt32(out var result) && result >= 0 ? result : null;
                if (Count(usage, "prompt_tokens") is int input && Count(usage, "completion_tokens") is int output &&
                    Count(usage, "total_tokens") is int total)
                {
                    var reasoning = Count(usage, "reasoning_tokens");
                    if (usage.TryGetProperty("completion_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object)
                        reasoning ??= Count(details, "reasoning_tokens");
                    yield return new("usage", "", Usage: new(input, output, total, reasoning,
                        Count(usage, "prompt_cache_hit_tokens"), Count(usage, "prompt_cache_miss_tokens")));
                }
            }
            if (!document.RootElement.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
            {
                yield break;
            }

            var choice = choices[0];
            if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
            {
                yield break;
            }

            if (delta.TryGetProperty("tool_calls", out var fragments) && fragments.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in fragments.EnumerateArray())
                {
                    var index = item.GetProperty("index").GetInt32();
                    if (index is < 0 or >= 8) throw new GenerationException("Tool call limit exceeded.");
                    var call = calls.GetValueOrDefault(index, (Id: "", Name: "", Arguments: ""));
                    if (item.TryGetProperty("id", out var id)) call.Id += id.GetString();
                    if (item.TryGetProperty("function", out var fn))
                    {
                        if (fn.TryGetProperty("name", out var name)) call.Name += name.GetString();
                        if (fn.TryGetProperty("arguments", out var args)) call.Arguments += args.GetString();
                    }
                    if (call.Arguments.Length > 8192 || call.Id.Length > 128 || call.Name.Length > 64)
                        throw new GenerationException("Tool call exceeds the size limit.");
                    calls[index] = call;
                }
            }
            foreach (var (property, kind) in new[] { ("reasoning_content", "reasoning"), ("content", "content") })
            {
                if (delta.TryGetProperty(property, out var text) &&
                    text.ValueKind == JsonValueKind.String &&
                    text.GetString() is { Length: > 0 } value)
                {
                    yield return new ChatDelta(kind, value);
                }
            }

            if (choice.TryGetProperty("finish_reason", out var finish) && finish.ValueKind == JsonValueKind.String)
            {
                yield return new ChatDelta("finish", finish.GetString()!);
            }
        }
    }
}
