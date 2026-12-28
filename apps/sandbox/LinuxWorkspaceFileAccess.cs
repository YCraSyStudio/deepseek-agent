using Microsoft.Win32.SafeHandles;

namespace YCraSy.Agent.Sandbox;

public sealed class LinuxWorkspaceFileAccess : IWorkspaceFileAccess
{
    public bool IsSupported => LinuxSeccomp.IsSupported;
    public StringComparer PathComparer => StringComparer.Ordinal;
    public string NormalizeRelativePath(string relativePath) => SnapshotPaths.Normalize(relativePath);

    public IWorkspaceRoot OpenRoot(string approvedWorkspace)
    {
        if (!IsSupported)
            throw new PlatformNotSupportedException("Secure Linux file access is unavailable.");
        return new LinuxWorkspaceRoot(approvedWorkspace);
    }

    private sealed class LinuxWorkspaceRoot : IWorkspaceRoot
    {
        private readonly string workspace;
        private readonly SafeFileHandle handle;

        internal LinuxWorkspaceRoot(string workspace)
        {
            this.workspace = workspace;
            handle = LinuxFileReader.OpenRoot(workspace);
            try { Identity = LinuxFileReader.ReadIdentity(handle).ToWorkspaceIdentity(); }
            catch { handle.Dispose(); throw; }
        }

        public WorkspaceFileIdentity Identity { get; }
        public bool IsCurrentRoot() => LinuxFileReader.SameRoot(handle, workspace);
        public bool HasSameIdentity(string path, WorkspaceFileRevision expected) =>
            LinuxFileReader.HasSameIdentity(handle, path, expected);
        public Task<WorkspaceFileRead> ReadAsync(string path, long maxBytes, CancellationToken ct) =>
            LinuxFileReader.ReadAsync(handle, path, maxBytes, ct);
        public void Dispose() => handle.Dispose();
    }
}
