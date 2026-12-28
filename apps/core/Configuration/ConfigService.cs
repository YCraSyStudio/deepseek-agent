using System.Text.Json;

namespace YCraSy.Agent.Runtime.Configuration;

public sealed record ConfigSnapshot(int Revision, IReadOnlyDictionary<string, object?> Config, bool HasKey, string? KeyPreview);

public sealed class ConfigService(SettingsStore settings, SecretStore secrets, IHttpClientFactory clients)
{
    public async Task<ConfigSnapshot> ReadAsync(CancellationToken ct)
    {
        var (config, revision) = await settings.ReadAsync(ct);
        var (hasKey, preview) = await StatusAsync(BaseUrl(config), ct);
        return new ConfigSnapshot(revision, config, hasKey, preview);
    }

    public async Task<(SaveOutcome Outcome, bool CredentialUpdated)> SaveAsync(JsonElement payload, CancellationToken ct)
    {
        var outcome = await settings.SaveAsync(payload, ct);
        var credentialUpdated = false;
        if (outcome.Success && payload.TryGetProperty("apiKey", out var key) &&
            key.ValueKind == JsonValueKind.String && key.GetString() is { Length: > 0 } value)
        {
            await secrets.WriteAsync(BaseUrl(outcome.Config), value.Trim(), ct);
            credentialUpdated = true;
        }
        return (outcome, credentialUpdated);
    }

    // User-requested metadata lookup only. Never submit a completion to check connectivity.
    public async Task<bool> CheckProviderAsync(string? endpoint, string? replacement, string? model, CancellationToken ct)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback)) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var token = deadline.Token;
            var key = string.IsNullOrWhiteSpace(replacement) ? await secrets.ReadAsync(endpoint, token) : replacement;
            if (string.IsNullOrWhiteSpace(key)) return false;
            using var http = clients.CreateClient("provider");
            http.MaxResponseContentBufferSize = 1024 * 1024;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, endpoint.TrimEnd('/') + "/models");
                request.Headers.Authorization = new("Bearer", key.Trim());
                using var reply = await http.SendAsync(request, token);
                if ((int)reply.StatusCode is 429 or 502 or 503 or 504 && attempt < 2)
                {
                    await Task.Delay(250 << attempt, token);
                    continue;
                }
                if (!reply.IsSuccessStatusCode) return false;
                using var metadata = JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync(token));
                return metadata.RootElement.GetProperty("data").EnumerateArray().Any(item =>
                    item.TryGetProperty("id", out var id) && (string.IsNullOrWhiteSpace(model) || id.GetString() == model));
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or
            JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            ct.ThrowIfCancellationRequested();
        }
        return false;
    }

    public Task<SaveOutcome> ResetAsync(CancellationToken ct) => settings.ResetAsync(ct);

    public async Task<bool> DeleteKeyAsync(CancellationToken ct)
    {
        var snapshot = await settings.ReadAsync(ct);
        secrets.Delete(BaseUrl(snapshot.Config));
        var (hasKey, _) = await KeyStatusAsync(ct);
        return !hasKey;
    }

    public async Task<(bool HasKey, string? KeyPreview)> KeyStatusAsync(CancellationToken ct)
    {
        var snapshot = await settings.ReadAsync(ct);
        return await StatusAsync(BaseUrl(snapshot.Config), ct);
    }

    private static string BaseUrl(IReadOnlyDictionary<string, object?> config) =>
        config.GetValueOrDefault("baseUrl") as string ?? "https://api.deepseek.com";

    private async Task<(bool, string?)> StatusAsync(string baseUrl, CancellationToken ct)
    {
        var stored = await secrets.ReadAsync(baseUrl, ct);
        if (string.IsNullOrWhiteSpace(stored))
        {
            return (false, null);
        }

        var trimmed = stored.Trim();
        var tail = trimmed.Length <= 4 ? string.Empty : trimmed[^4..];
        return (true, $"…{tail}");
    }
}
