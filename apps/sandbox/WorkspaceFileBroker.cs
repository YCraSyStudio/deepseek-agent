using Microsoft.Win32.SafeHandles;
using System.Security.Cryptography;

namespace YCraSy.Agent.Sandbox;

/// <summary>
/// Trusted host-side snapshot broker. Do not construct it from model-provided roots
/// or expose these methods directly as an unauthenticated service API.
/// </summary>
public sealed class WorkspaceFileBroker
{
    private readonly string workspace;
    private readonly ILocalSandbox sandbox;
    private readonly Guid issuer = Guid.NewGuid();
    private const int MaxFileBytes = 64 * 1024 * 1024;

    public WorkspaceFileBroker(string approvedWorkspace, ILocalSandbox sandbox)
    {
        ArgumentNullException.ThrowIfNull(sandbox);
        ArgumentException.ThrowIfNullOrWhiteSpace(approvedWorkspace);
        if (!Path.IsPathFullyQualified(approvedWorkspace))
            throw new ArgumentException("The approved workspace must be an absolute path.");

        workspace = Path.GetFullPath(approvedWorkspace);
        if (workspace == Path.GetPathRoot(workspace))
            throw new ArgumentException("The filesystem root cannot be a workspace.");

        this.sandbox = sandbox;
    }

    /// <summary>
    /// Execute against copied authorized inputs and return a reviewed change plan.
    /// No change is applied to the live workspace by this method.
    /// </summary>
    public async Task<WorkspaceExecution> ExecuteAsync(
        WorkspaceCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!LinuxSeccomp.IsSupported)
            return Unavailable("A secure workspace backend is not implemented for this platform.");

        var limits = command.Limits;
        ValidateLimits(limits);
        var inputs = NormalizeUnique(command.InputPaths, limits.MaxSnapshotFiles);
        var outputs = NormalizeUnique(command.OutputPaths, limits.MaxSnapshotFiles);
        var paths = inputs.Union(outputs, StringComparer.Ordinal).ToArray();
        if (paths.Length > limits.MaxSnapshotFiles)
            throw new ArgumentException("Too many workspace paths.");

        var inputSet = inputs.ToHashSet(StringComparer.Ordinal);
        var revisions = new Dictionary<string, FileRevision>(StringComparer.Ordinal);
        var files = new List<SandboxFile>();
        long remaining = limits.MaxSnapshotBytes;
        SandboxResult? result = null;
        try
        {
            using var root = LinuxFileReader.OpenRoot(workspace);
            var identity = LinuxFileReader.ReadIdentity(root);

            // Output paths that exist must be included in the input snapshot. This
            // prevents the agent from replacing a file it was never allowed to read.
            foreach (var path in paths)
            {
                var file = await LinuxFileReader.ReadAsync(root, path,
                    Math.Min(remaining, MaxFileBytes), cancellationToken);
                revisions.Add(path, file.Revision);
                remaining -= file.Bytes?.Length ?? 0;
                if (inputSet.Contains(path))
                {
                    if (file.Bytes is null)
                        return Conflict(null, [path], "An authorized input is missing.");

                    var executable = (file.Revision.Identity!.Mode & 0x49) != 0;
                    files.Add(new SandboxFile(path, file.Bytes, executable));
                }
                else if (file.Revision.Exists)
                {
                    return Conflict(null, [path],
                        "An existing output must also be authorized as an input.");
                }
            }

            // Verify that the sequential capture did not cross a workspace change.
            // Revalidate the authorized root, then inspect each recorded inode.
            var before = CheckIdentities(root, identity, revisions, cancellationToken);
            if (before.Count > 0)
                return Conflict(null, before, "Workspace changed during snapshot capture.");

            result = await sandbox.ExecuteAsync(new SandboxRequest(
                command.Executable, command.Arguments.ToArray(), command.WorkingDirectory,
                files.AsReadOnly(), outputs, limits), cancellationToken);

            if (result.Status != SandboxStatus.Completed || result.ExitCode != 0)
                return new(result, WorkspaceImportStatus.ExecutionFailed, null, [],
                    "The sandbox did not successfully complete; no import is permitted.");

            var conflicts = await CheckRevisionsAsync(root, identity, revisions,
                limits.MaxSnapshotBytes, cancellationToken);
            if (conflicts.Count > 0)
                return Conflict(result, conflicts, "Live files changed during sandbox execution.");

            var edits = BuildEdits(outputs, revisions, result.Artifacts, limits.MaxArtifactBytes);
            if (edits.Count == 0)
                return new(result, WorkspaceImportStatus.NoChanges, null, [], null);

            // The plan is tied to this broker and tree identity. An editor adapter
            // must revalidate it and use expected document revisions before saving.
            var plan = new WorkspaceImportPlan(issuer, identity, revisions, edits,
                limits.MaxSnapshotBytes);
            return new(result, WorkspaceImportStatus.ReadyForReview, plan, [], null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            EntryPointNotFoundException or DllNotFoundException or PlatformNotSupportedException)
        {
            return new(result, WorkspaceImportStatus.Unavailable, null, [],
                "Secure snapshot or import validation failed; no files were applied. " +
                ex.GetType().Name);
        }
    }

    /// <summary>
    /// Revalidate immediately before an externally versioned writer applies a plan.
    /// This does not authorize or perform a write, and is not an atomic filesystem CAS.
    /// </summary>
    public async Task<WorkspaceImportValidation> ValidateImportAsync(
        WorkspaceImportPlan plan,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Issuer != issuer || !LinuxSeccomp.IsSupported)
            return new(false, [], "Import plan is not bound to this workspace broker.");

        try
        {
            using var root = LinuxFileReader.OpenRoot(workspace);
            var conflicts = await CheckRevisionsAsync(root, plan.Root, plan.Revisions,
                plan.MaxBytes, cancellationToken);
            return conflicts.Count == 0
                ? new(true, [], null)
                : new(false, conflicts, "Workspace revision changed; discard the import plan.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            EntryPointNotFoundException or DllNotFoundException or PlatformNotSupportedException)
        {
            return new(false, [], "Secure import revalidation failed: " + ex.GetType().Name);
        }
    }

    /// <summary>Apply a reviewed plan only through an explicitly authorized, truly
    /// versioned writer. Never repeat an operation with an uncertain outcome.
    /// </summary>
    public async Task<WorkspaceWriteResult> ApplyAsync(WorkspaceImportPlan plan,
        IWorkspaceVersionedWriter writer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(writer);
        if (plan.Issuer != issuer)
            return new(WorkspaceWriteStatus.Unavailable, "Import plan belongs to another broker.");
        if (!plan.TryClaim())
            return new(WorkspaceWriteStatus.Unknown,
                "Import plan already attempted. Reconcile its operation ID before retrying.");

        var validation = await ValidateImportAsync(plan, cancellationToken);
        if (!validation.IsCurrent)
            return new(WorkspaceWriteStatus.Conflict, validation.Diagnostic);

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            // No fallback to a plain filesystem write. The trusted adapter must
            // enforce the comparison at the moment it applies the changes.
            var outcome = await writer.CompareAndApplyAsync(plan, cancellationToken);
            return outcome ?? new(WorkspaceWriteStatus.Unknown, "Writer returned no outcome.");
        }
        catch (Exception ex)
        {
            return new(WorkspaceWriteStatus.Unknown,
                "Writer outcome uncertain; reconcile the operation before retrying. " +
                ex.GetType().Name);
        }
    }

    private IReadOnlyList<string> CheckIdentities(
        SafeFileHandle root,
        FileIdentity originalRoot,
        Dictionary<string, FileRevision> revisions,
        CancellationToken cancellationToken)
    {
        if (!SameRootIdentity(originalRoot, LinuxFileReader.ReadIdentity(root)) ||
            !LinuxFileReader.SameRoot(root, workspace))
            return ["."];

        var conflicts = new List<string>();
        foreach (var (path, revision) in revisions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!LinuxFileReader.HasSameIdentity(root, path, revision))
                    conflicts.Add(path);
            }
            catch (IOException)
            {
                conflicts.Add(path);
            }
        }

        if (!LinuxFileReader.SameRoot(root, workspace))
            return ["."];

        return conflicts;
    }

    private async Task<IReadOnlyList<string>> CheckRevisionsAsync(
        SafeFileHandle root,
        FileIdentity originalRoot,
        Dictionary<string, FileRevision> revisions,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        var before = CheckIdentities(root, originalRoot, revisions, cancellationToken);
        if (before.Count > 0)
            return before;

        var conflicts = new List<string>();
        long remaining = maxBytes;
        foreach (var (path, revision) in revisions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var file = await LinuxFileReader.ReadAsync(root, path,
                    Math.Min(remaining, MaxFileBytes), cancellationToken);
                remaining -= file.Bytes?.Length ?? 0;
                if (file.Revision != revision)
                    conflicts.Add(path);
            }
            catch (IOException)
            {
                conflicts.Add(path);
            }
        }

        var after = CheckIdentities(root, originalRoot, revisions, cancellationToken);
        return conflicts.Union(after, StringComparer.Ordinal).ToArray();
    }

    private static IReadOnlyList<WorkspaceEdit> BuildEdits(
        string[] outputPaths,
        Dictionary<string, FileRevision> revisions,
        IReadOnlyList<SandboxArtifact> artifacts,
        int maxBytes)
    {
        if (artifacts.Count != outputPaths.Length)
            throw new IOException("Sandbox returned an incomplete capture set.");

        var expected = outputPaths.ToHashSet(StringComparer.Ordinal);
        var edits = new List<WorkspaceEdit>();
        long remaining = maxBytes;
        foreach (var artifact in artifacts)
        {
            if (!expected.Remove(artifact.RelativePath) ||
                artifact.Exists != (artifact.Content is not null))
                throw new IOException("Sandbox returned an invalid capture.");

            var revision = revisions[artifact.RelativePath];
            if (artifact.Content is null)
            {
                if (revision.Exists)
                    edits.Add(new(artifact.RelativePath, WorkspaceChangeKind.Delete,
                        revision.Sha256, null));
                continue;
            }

            remaining -= artifact.Content.Length;
            if (remaining < 0)
                throw new IOException("Sandbox artifact budget exceeded.");
            var hash = Convert.ToHexString(SHA256.HashData(artifact.Content));
            if (revision.Exists && hash == revision.Sha256)
                continue;

            edits.Add(new(artifact.RelativePath, revision.Exists
                ? WorkspaceChangeKind.Replace : WorkspaceChangeKind.Create,
                revision.Sha256, artifact.Content.ToArray()));
        }

        return edits.AsReadOnly();
    }

    private static string[] NormalizeUnique(IReadOnlyList<string> paths, int maxCount)
    {
        if (paths.Count > maxCount)
            throw new ArgumentException("Too many workspace paths.");

        var names = paths.Select(path => SnapshotPaths.Normalize(path)).ToArray();
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length)
            throw new ArgumentException("Duplicate workspace paths.");

        return names;
    }

    private static void ValidateLimits(SandboxLimits limits)
    {
        if (limits.MaxSnapshotFiles is < 1 or > 250_000 ||
            limits.MaxSnapshotBytes is < 1 or > 512L * 1024 * 1024 ||
            limits.MaxArtifactBytes is < 1 or > MaxFileBytes)
            throw new ArgumentOutOfRangeException(nameof(limits), "Unsupported workspace limits.");
    }

    private static bool SameRootIdentity(FileIdentity left, FileIdentity right) =>
        left.Inode == right.Inode && left.DeviceMajor == right.DeviceMajor &&
        left.DeviceMinor == right.DeviceMinor && left.Mount == right.Mount;

    private static WorkspaceExecution Conflict(SandboxResult? result,
        IReadOnlyList<string> paths, string detail) =>
        new(result, WorkspaceImportStatus.Conflict, null, paths, detail);

    private static WorkspaceExecution Unavailable(string detail) =>
        new(null, WorkspaceImportStatus.Unavailable, null, [], detail);
}
