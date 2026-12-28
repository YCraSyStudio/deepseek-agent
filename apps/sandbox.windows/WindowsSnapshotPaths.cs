namespace YCraSy.Agent.Sandbox.Windows;

internal static class WindowsSnapshotPaths
{
    internal static string Normalize(string value, bool allowRoot = false)
    {
        var path = SnapshotPaths.Normalize(value, allowRoot);
        if (path.Length == 0)
            return "";

        foreach (var part in path.Split('/'))
        {
            if (part.EndsWith(' ') || part.EndsWith('.') || part.Contains('~') ||
                part.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0)
                throw new ArgumentException("Invalid Windows snapshot path.");

            var stem = part.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) &&
                "0123456789¹²³".Contains(stem[3]))
                throw new ArgumentException("Reserved Windows device name.");
        }

        return path;
    }

    internal static string InRoot(string root, string relative) => relative.Length == 0
        ? root : Path.Combine(root, relative.Replace('/', '\\'));
}
