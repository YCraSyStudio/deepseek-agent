namespace YCraSy.Agent.Sandbox;

/// <summary>Opaque platform-specific identity and observable revision of an opened object.</summary>
public sealed record WorkspaceFileIdentity(
    string StableId, string RevisionId, long Size, bool Executable);

public sealed record WorkspaceFileRevision(WorkspaceFileIdentity? Identity, string? Sha256)
{
    public static WorkspaceFileRevision Missing { get; } = new(null, null);
    public bool Exists => Identity is not null;
}

public sealed record WorkspaceFileRead(byte[]? Bytes, WorkspaceFileRevision Revision);

/// <summary>
/// A trusted OS-native file-access implementation supplied by the host composition.
/// It must reject unsafe paths and never substitute lexical checks for kernel enforcement.
/// </summary>
public interface IWorkspaceFileAccess
{
    bool IsSupported { get; }
    StringComparer PathComparer { get; }
    string NormalizeRelativePath(string relativePath);
    IWorkspaceRoot OpenRoot(string approvedWorkspace);
}

/// <summary>Handle-bound workspace root used only by the trusted snapshot broker.</summary>
public interface IWorkspaceRoot : IDisposable
{
    WorkspaceFileIdentity Identity { get; }
    bool IsCurrentRoot();
    bool HasSameIdentity(string relativePath, WorkspaceFileRevision expected);
    Task<WorkspaceFileRead> ReadAsync(string relativePath, long maxBytes,
        CancellationToken cancellationToken);
}
