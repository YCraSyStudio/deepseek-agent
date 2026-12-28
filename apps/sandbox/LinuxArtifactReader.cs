namespace YCraSy.Agent.Sandbox;

internal static class LinuxArtifactReader
{
    internal static async Task<IReadOnlyList<SandboxArtifact>> ReadAsync(
        string workspace,
        IReadOnlyList<string> paths,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        if (paths.Count == 0)
            return [];

        using var root = LinuxFileReader.OpenRoot(workspace);
        var results = new List<SandboxArtifact>(paths.Count);
        long remaining = maxBytes;
        foreach (var path in paths)
        {
            var file = await LinuxFileReader.ReadAsync(root, path, remaining, cancellationToken);
            remaining -= file.Bytes?.Length ?? 0;
            results.Add(new SandboxArtifact(path, file.Bytes, file.Revision.Exists));
        }

        return results;
    }
}
