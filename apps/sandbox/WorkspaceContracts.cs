namespace YCraSy.Agent.Sandbox;

public sealed record WorkspaceCommand(
    string Executable,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    IReadOnlyList<string> InputPaths,
    IReadOnlyList<string> OutputPaths,
    SandboxLimits Limits);

public enum WorkspaceImportStatus
{
    ReadyForReview,
    NoChanges,
    Conflict,
    ExecutionFailed,
    Unavailable
}

public enum WorkspaceChangeKind
{
    Create,
    Replace,
    Delete
}

public sealed record WorkspaceEdit(
    string RelativePath,
    WorkspaceChangeKind Kind,
    string? ExpectedSha256,
    ReadOnlyMemory<byte>? Replacement);

public sealed record WorkspacePrecondition(
    string RelativePath, bool Exists, string? ExpectedSha256);

public enum WorkspaceWriteStatus
{
    Applied,
    Conflict,
    Unavailable,
    Unknown
}

public sealed record WorkspaceWriteResult(WorkspaceWriteStatus Status, string? Diagnostic);

/// <summary>Trusted host adapter. It must compare all preconditions and apply the batch
/// atomically with the editor or another versioned store. If it cannot do so, return
/// Unavailable without writing. An interrupted or uncertain write must return Unknown.
/// </summary>
public interface IWorkspaceVersionedWriter
{
    Task<WorkspaceWriteResult> CompareAndApplyAsync(
        WorkspaceImportPlan plan, CancellationToken cancellationToken);
}

public sealed class WorkspaceImportPlan
{
    private int claimed;
    internal WorkspaceImportPlan(Guid issuer, WorkspaceFileIdentity root,
        Dictionary<string, WorkspaceFileRevision> revisions, IReadOnlyList<WorkspaceEdit> edits, long maxBytes)
    {
        Issuer = issuer;
        Root = root;
        Revisions = revisions;
        Edits = Array.AsReadOnly(edits.ToArray());
        Preconditions = Array.AsReadOnly(revisions.Select(entry => new WorkspacePrecondition(
            entry.Key, entry.Value.Exists, entry.Value.Sha256)).ToArray());
        MaxBytes = maxBytes;
    }

    internal Guid Issuer { get; }
    internal WorkspaceFileIdentity Root { get; }
    internal Dictionary<string, WorkspaceFileRevision> Revisions { get; }
    internal long MaxBytes { get; }

    public Guid OperationId { get; } = Guid.NewGuid();
    public IReadOnlyList<WorkspaceEdit> Edits { get; }
    public IReadOnlyList<WorkspacePrecondition> Preconditions { get; }

    internal bool TryClaim() => Interlocked.Exchange(ref claimed, 1) == 0;
}

public sealed record WorkspaceExecution(
    SandboxResult? CommandResult,
    WorkspaceImportStatus ImportStatus,
    WorkspaceImportPlan? Plan,
    IReadOnlyList<string> Conflicts,
    string? Diagnostic);

public sealed record WorkspaceImportValidation(
    bool IsCurrent,
    IReadOnlyList<string> Conflicts,
    string? Diagnostic);
