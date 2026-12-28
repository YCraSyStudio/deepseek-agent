using YCraSy.Agent.Runtime.Model;

namespace YCraSy.Agent.Runtime.Configuration;

public sealed class GenerationSettings(SettingsStore settings, SecretStore secrets) : IGenerationSettings
{
    public async Task<ModelSettings> ReadSettingsAsync(CancellationToken ct)
    {
        var (values, _) = await settings.ReadAsync(ct);
        return new((string)values["baseUrl"]!, (string)values["model"]!, Convert.ToInt32(values["maxTokens"]),
            Convert.ToDouble(values["temperature"]), Convert.ToDouble(values["topP"]),
            Convert.ToInt32(values["maxConcurrentGenerations"]), (bool)values["historyEnabled"]!,
            (string)values["permissionMode"]!, (bool)values["thinkingMode"]!, (string)values["reasoningEffort"]!,
            (bool)values["betaFeaturesEnabled"]!, (bool)values["editorSuggestionsEnabled"]!, (bool)values["chatSuggestionsEnabled"]!,
            Convert.ToInt32(values["historyRetentionDays"]));
    }

    public Task<string?> ReadKeyAsync(string baseUrl, CancellationToken ct) => secrets.ReadAsync(baseUrl, ct);
}
