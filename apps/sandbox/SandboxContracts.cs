namespace YCraSy.Agent.Sandbox;

public enum SandboxStatus
{
    Completed,
    Unavailable,
    Cancelled,
    TimedOut,
    Failed
}

public enum SandboxNetwork
{
    Denied
}

public sealed record SandboxCapability(
    string Backend,
    bool Available,
    string Description);

public sealed record SandboxLimits(
    TimeSpan Timeout,
    int MaxOutputBytes = 256 * 1024,
    int MaxSnapshotFiles = 25_000,
    long MaxSnapshotBytes = 256L * 1024 * 1024,
    int MaxArtifactBytes = 16 * 1024 * 1024);

public sealed record SandboxFile(
    string RelativePath,
    ReadOnlyMemory<byte> Content,
    bool Executable = false);

public sealed record SandboxRequest(
    string Executable,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    IReadOnlyList<SandboxFile> Files,
    IReadOnlyList<string> CapturePaths,
    SandboxLimits Limits);

public sealed record SandboxArtifact(
    string RelativePath,
    byte[]? Content,
    bool Exists);

public sealed record SandboxResult(
    SandboxStatus Status,
    string Backend,
    SandboxNetwork Network,
    int? ExitCode,
    string StandardOutput,
    string StandardError,
    bool OutputTruncated,
    IReadOnlyList<SandboxArtifact> Artifacts,
    string? Diagnostic = null);

public interface ILocalSandbox
{
    SandboxCapability GetCapability();

    Task<SandboxResult> ExecuteAsync(
        SandboxRequest request,
        CancellationToken cancellationToken = default);
}
