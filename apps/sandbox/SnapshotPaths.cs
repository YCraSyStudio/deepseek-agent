namespace YCraSy.Agent.Sandbox;

internal static class SnapshotPaths
{
    private static readonly HashSet<string> ProtectedNames = new(
        new[]
        {
            ".git", ".agents", ".codex", ".aws", ".ssh", ".gnupg", ".ycrasy-agent",
            ".deepseek-agent", ".npmrc", ".netrc", ".pypirc", ".git-credentials",
            "credentials", "credentials.json", "secrets.json", "id_rsa", "id_ed25519"
        },
        StringComparer.OrdinalIgnoreCase);

    internal static string Normalize(string value, bool allowRoot = false)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (allowRoot && (value.Length == 0 || value == "."))
            return "";

        if (value.Length == 0 || value.Length > 4096 ||
            value.Any(c => char.IsControl(c) || c == '\\' || c == ':'))
            throw new ArgumentException("Invalid relative snapshot path.");

        foreach (var part in value.Split('/'))
        {
            if (part.Length == 0 || part.Length > 255 || part is "." or ".." ||
                ProtectedNames.Contains(part) ||
                part.Equals(".env", StringComparison.OrdinalIgnoreCase) ||
                part.StartsWith(".env.", StringComparison.OrdinalIgnoreCase) ||
                part.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase) ||
                part.EndsWith(".pem", StringComparison.OrdinalIgnoreCase) ||
                part.EndsWith(".key", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Protected or invalid snapshot path: " + value);
        }

        return value;
    }

    internal static string InWorkspace(string hostRoot, string validatedPath) =>
        validatedPath.Length == 0 ? hostRoot :
            Path.Combine(hostRoot, validatedPath.Replace('/', Path.DirectorySeparatorChar));
}
