using Microsoft.Mxc.Sdk.V1;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace YCraSy.Agent.Sandbox.Windows;

/// <summary>
/// Optional Windows one-shot backend. Register only after native qualification
/// and acknowledgement of the MXC SDK's required telemetry.
/// </summary>
public sealed class WindowsMxcSandbox(bool enableNativeBackend = false,
    bool acknowledgeRequiredSdkTelemetry = false) : ILocalSandbox
{
    private const string Backend = "windows-mxc-processcontainer";

    public SandboxCapability GetCapability()
    {
        if (!OperatingSystem.IsWindows())
            return new(Backend, false, "Windows is required.");

        if (!enableNativeBackend || !acknowledgeRequiredSdkTelemetry)
            return new(Backend, false, "Native Windows sandbox and SDK telemetry acknowledgement are required.");

        return GetWindowsCapability();
    }

    public Task<SandboxResult> ExecuteAsync(SandboxRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!OperatingSystem.IsWindows() || !enableNativeBackend || !acknowledgeRequiredSdkTelemetry)
            return Task.FromResult(Result(SandboxStatus.Unavailable, GetCapability().Description));
        return ExecuteWindowsAsync(request, cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    private static SandboxCapability GetWindowsCapability()
    {
        if (RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
            return new(Backend, false, "Unsupported Windows architecture.");

        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.IsSystem ||
                new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                return new(Backend, false, "Use an unprivileged user process.");

            var backend = FindBackend();
            if (backend is null)
                return new(Backend, false, "MXC BaseContainer with denied-path support is required.");

            return new(Backend, true, "Host prerequisites found; a request-specific probe is still required.");
        }
        catch (Exception ex) when (IsNativeFailure(ex))
        {
            return new(Backend, false, "MXC discovery failed: " + ex.GetType().Name);
        }
    }

    private static AvailableBackend? FindBackend()
    {
        var support = MxcPlatform.GetPlatformSupport();
        if (!support.IsSupported ||
            !support.AvailableMethods.Contains(ContainmentBackend.ProcessContainer))
            return null;

        return MxcPlatform.GetAvailableBackends().FirstOrDefault(candidate =>
            candidate.Backend == ContainmentBackend.ProcessContainer &&
            StrongTier(candidate.Tier) &&
            candidate.Capabilities.Contains(BackendCapability.FilesystemDeniedPaths) &&
            candidate.Warnings.Count == 0);
    }

    private static bool StrongTier(IsolationTier? tier) =>
        tier == IsolationTier.BaseContainer;

    [SupportedOSPlatform("windows")]
    private static async Task<SandboxResult> ExecuteWindowsAsync(
        SandboxRequest request, CancellationToken cancellationToken)
    {
        Validate(request);
        if (cancellationToken.IsCancellationRequested)
            return Result(SandboxStatus.Cancelled, "Cancelled before setup.");

        using var setupDeadline = new CancellationTokenSource(request.Limits.Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            setupDeadline.Token, cancellationToken);
        var ct = linked.Token;
        DirectoryInfo? root = null;
        var retain = false;
        SandboxResult? outcome = null;
        try
        {
            var capability = GetWindowsCapability();
            if (!capability.Available)
                return Result(SandboxStatus.Unavailable, capability.Description);

            root = Directory.CreateTempSubdirectory("ydsa-mxc-");
            RestrictPrivateDirectory(root);
            var workspace = Path.Combine(root.FullName, "workspace");
            var temporary = Path.Combine(root.FullName, "temporary");
            var control = Path.Combine(root.FullName, "control");
            Directory.CreateDirectory(workspace);
            Directory.CreateDirectory(temporary);
            Directory.CreateDirectory(control);

            foreach (var file in request.Files)
            {
                ct.ThrowIfCancellationRequested();
                var path = WindowsSnapshotPaths.InRoot(workspace,
                    WindowsSnapshotPaths.Normalize(file.RelativePath));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await using var target = new FileStream(
                    path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await target.WriteAsync(file.Content, ct);
            }

            var workdir = WindowsSnapshotPaths.InRoot(workspace,
                WindowsSnapshotPaths.Normalize(request.WorkingDirectory, allowRoot: true));
            if (!Directory.Exists(workdir))
                return Result(SandboxStatus.Unavailable, "Working directory is not in the snapshot.");

            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var system = Environment.SystemDirectory;
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!new[] { windows, system, programs }.All(Path.IsPathFullyQualified))
                return Result(SandboxStatus.Unavailable, "Trusted Windows toolchain paths are unavailable.");
            var readonlyRoots = new[] { system, Path.Combine(programs, "dotnet"),
                Path.Combine(programs, "nodejs") }.Where(Directory.Exists).ToArray();
            var executable = ResolveExecutable(request.Executable, workspace, readonlyRoots);
            var command = WindowsCommandLine.Build(executable, request.Arguments);
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(profile) || !Directory.Exists(profile))
                return Result(SandboxStatus.Unavailable, "Windows user profile could not be identified.");

            // BaseContainer documents a more-specific writable child carve-out of a
            // denied parent. The private snapshot and temp are the only such grants.
            var denied = new[] { profile, control, Path.Combine(system, "config"),
                Path.Combine(system, "winevt", "Logs"),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments) }
                .Where(path => !string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var reads = readonlyRoots.Where(path => path != system).ToList();
            if (Path.GetDirectoryName(executable)?.Equals(system, StringComparison.OrdinalIgnoreCase) == true)
                reads.Add(executable);
            var native = new ContainerRequest(command)
            {
                Containment = new Containment.ProcessContainer
                {
                    Capabilities = [],
                    LearningMode = false,
                    Ui = new ProcessContainerUiPolicy
                    {
                        Isolation = ProcessContainerUiIsolation.Container,
                        DesktopSystemControl = false,
                        SystemSettings = ProcessContainerSystemSettings.None,
                        Ime = false
                    }
                },
                WorkingDirectory = workdir,
                TimeoutMs = (uint)Math.Ceiling(request.Limits.Timeout.TotalMilliseconds),
                InheritDefaultEnvironment = false,
                Environment = new()
                {
                    ["SystemRoot"] = windows, ["WINDIR"] = windows,
                    ["LOCALAPPDATA"] = temporary, ["APPDATA"] = temporary,
                    ["USERPROFILE"] = temporary, ["TEMP"] = temporary, ["TMP"] = temporary,
                    ["PATH"] = string.Join(';', readonlyRoots), ["COMSPEC"] = Path.Combine(system, "cmd.exe"),
                    ["DOTNET_CLI_HOME"] = temporary, ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
                    ["GIT_CONFIG_NOSYSTEM"] = "1", ["GIT_CONFIG_GLOBAL"] = "NUL"
                },
                Filesystem = new FilesystemPolicy
                {
                    ReadonlyPaths = reads,
                    ReadwritePaths = [workspace, temporary],
                    // An explicit existing deny requires native denied-path enforcement;
                    // a DACL-only backend must not silently accept the request.
                    DeniedPaths = denied,
                    ClearPolicyOnExit = true
                },
                Network = new NetworkPolicy
                {
                    Egress = new NetworkEgressPolicy { Default = NetworkAction.Deny },
                    Ingress = new NetworkIngressPolicy
                    {
                        Default = NetworkAction.Deny, HostLoopback = NetworkAction.Deny
                    }
                },
                Ui = new UiPolicy
                {
                    Disable = true, Clipboard = ClipboardPolicy.None, AllowInputInjection = false
                }
            };

            // Verify that the copy can be opened through the secure native reader
            // before starting a command that expects artifacts.
            if (request.CapturePaths.Count != 0)
            {
                using var captureRoot = new WindowsWorkspaceFileAccess().OpenRoot(workspace);
                if (!captureRoot.IsCurrentRoot())
                    return Result(SandboxStatus.Unavailable, "Secure artifact root is unavailable.");
            }

            ct.ThrowIfCancellationRequested();
            var probe = MxcContainer.Probe(native);
            if (probe.Error is not null || probe.NeedsDaclAugmentation != false ||
                !StrongTier(probe.Tier) || probe.Warnings.Count != 0)
                return Result(SandboxStatus.Unavailable,
                    "MXC cannot establish this strict policy without downgrade or ACL augmentation.");

            ct.ThrowIfCancellationRequested();
            // The request is already bounded. Once launching, keep ownership of
            // the returned process handle; cancellation must not lose the handle.
            retain = true;
            using (var process = await MxcContainer.SpawnAsync(native,
                new SpawnOptions { Telemetry = new TelemetryConfig { Enabled = false } }))
            {
                outcome = await ObserveAsync(process, probe.Tier!.Value,
                    request.Limits.MaxOutputBytes, ct, cancellationToken);
            }

            retain = false;
            if (outcome.Status == SandboxStatus.Completed && outcome.ExitCode == 0 &&
                request.CapturePaths.Count != 0)
            {
                try
                {
                    var artifacts = await CaptureArtifactsAsync(workspace, request, ct);
                    outcome = outcome with { Artifacts = artifacts };
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                    EntryPointNotFoundException or DllNotFoundException or PlatformNotSupportedException)
                {
                    outcome = outcome with
                    {
                        Status = SandboxStatus.Failed, Artifacts = [],
                        Diagnostic = "Secure Windows artifact capture rejected; no files returned."
                    };
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            outcome = Result(cancellationToken.IsCancellationRequested
                ? SandboxStatus.Cancelled : SandboxStatus.TimedOut,
                retain ? "Termination could not be confirmed; private snapshot retained."
                       : "Sandbox setup interrupted.");
        }
        catch (Exception ex) when (IsNativeFailure(ex) || ex is IOException or
            UnauthorizedAccessException or InvalidOperationException)
        {
            outcome = Result(SandboxStatus.Unavailable,
                (retain ? "MXC outcome uncertain; private snapshot retained. " :
                    "MXC setup failed. ") + ex.GetType().Name);
        }
        finally
        {
            if (root is not null && !retain)
            {
                try { root.Delete(recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (outcome is not null)
                        outcome = outcome with { Diagnostic = (outcome.Diagnostic ?? "") +
                            " Private snapshot cleanup failed." };
                }
            }
        }

        return outcome!;
    }

    private static async Task<IReadOnlyList<SandboxArtifact>> CaptureArtifactsAsync(
        string workspace, SandboxRequest request, CancellationToken ct)
    {
        var provider = new WindowsWorkspaceFileAccess();
        using var root = provider.OpenRoot(workspace);
        long remaining = request.Limits.MaxArtifactBytes;
        var artifacts = new List<SandboxArtifact>();
        var revisions = new Dictionary<string, WorkspaceFileRevision>(provider.PathComparer);
        foreach (var requested in request.CapturePaths)
        {
            var path = provider.NormalizeRelativePath(requested);
            var file = await root.ReadAsync(path, remaining, ct);
            remaining -= file.Bytes?.Length ?? 0;
            revisions.Add(path, file.Revision);
            artifacts.Add(new(path, file.Bytes, file.Revision.Exists));
        }

        foreach (var (path, revision) in revisions)
        {
            ct.ThrowIfCancellationRequested();
            if (!root.HasSameIdentity(path, revision))
                throw new IOException("Windows artifact changed after capture.");
        }

        if (!root.IsCurrentRoot())
            throw new IOException("Windows artifact root changed after capture.");
        return artifacts.AsReadOnly();
    }

    private static async Task<SandboxResult> ObserveAsync(MxcProcess process, IsolationTier tier,
        int maxBytes, CancellationToken ct, CancellationToken caller)
    {
        process.StandardInput?.Dispose();
        using var stdout = new MemoryStream();
        using var stderr = new MemoryStream();
        using var output = process.StandardOutput;
        using var error = process.StandardError;
        var budget = new Budget(maxBytes);
        var wait = process.WaitAsync();
        var outTask = DrainAsync(output, stdout, budget, ct);
        var errTask = DrainAsync(error, stderr, budget, ct);
        try
        {
            // Keep the native wait alive even on caller cancellation.
            await wait.WaitAsync(ct);
            await Task.WhenAll(outTask, errTask).WaitAsync(ct);
            var finished = await wait;
            if (process.Warnings.Count != 0)
                return Result(SandboxStatus.Failed,
                    "MXC returned execution warnings; no successful import is permitted.",
                    tier, stdout, stderr, budget, finished.ExitCode);
            return Result(finished.TimedOut ? SandboxStatus.TimedOut : SandboxStatus.Completed,
                null, tier, stdout, stderr, budget, finished.TimedOut ? null : finished.ExitCode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            process.Kill();
            await wait.WaitAsync(TimeSpan.FromSeconds(10));
            try { await Task.WhenAll(outTask, errTask).WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { }
            return Result(caller.IsCancellationRequested ? SandboxStatus.Cancelled :
                SandboxStatus.TimedOut, "Sandbox terminated after interruption.",
                tier, stdout, stderr, budget);
        }
        catch
        {
            process.Kill();
            await wait.WaitAsync(TimeSpan.FromSeconds(10));
            throw;
        }
    }

    private static async Task DrainAsync(Stream? source, MemoryStream target,
        Budget budget, CancellationToken ct)
    {
        if (source is null) return;
        var buffer = new byte[8192];
        int count;
        while ((count = await source.ReadAsync(buffer, ct)) != 0)
        {
            var retained = budget.Take(count);
            if (retained > 0) target.Write(buffer, 0, retained);
        }
    }

    private sealed class Budget(int bytes)
    {
        private int remaining = bytes;
        private int truncated;
        internal bool Truncated => Volatile.Read(ref truncated) != 0;
        internal int Take(int count)
        {
            while (true)
            {
                var old = Volatile.Read(ref remaining);
                var actual = Math.Min(old, count);
                if (Interlocked.CompareExchange(ref remaining, old - actual, old) != old)
                    continue;
                if (actual < count) Interlocked.Exchange(ref truncated, 1);
                return actual;
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static void RestrictPrivateDirectory(DirectoryInfo directory)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("No current user SID.");
        var security = new DirectorySecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { user, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(security);
    }

    private static string ResolveExecutable(string executable, string workspace, string[] roots)
    {
        string? path = null;
        if (executable.StartsWith("/workspace/", StringComparison.Ordinal))
            path = WindowsSnapshotPaths.InRoot(workspace,
                WindowsSnapshotPaths.Normalize(executable["/workspace/".Length..]));
        else if (!executable.Contains('/') && !executable.Contains('\\') &&
            !executable.Contains(':'))
        {
            var name = WindowsSnapshotPaths.Normalize(executable);
            path = roots.Select(root => Path.Combine(root, name)).FirstOrDefault(File.Exists);
        }
        else
            throw new ArgumentException("Use an executable name from trusted system roots or /workspace/.");

        if (path is null || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Approved executable is unavailable.");
        return path;
    }

    private static void Validate(SandboxRequest request)
    {
        var limits = request.Limits;
        if (limits.Timeout <= TimeSpan.Zero || limits.Timeout > TimeSpan.FromMinutes(30) ||
            limits.MaxOutputBytes is < 1 or > 16 * 1024 * 1024 ||
            limits.MaxSnapshotFiles is < 1 or > 250_000 ||
            limits.MaxSnapshotBytes is < 1 or > 512L * 1024 * 1024 ||
            limits.MaxArtifactBytes is < 1 or > 64 * 1024 * 1024 ||
            request.Files.Count > limits.MaxSnapshotFiles ||
            request.CapturePaths.Count > limits.MaxSnapshotFiles ||
            request.Arguments.Count > 4096 ||
            request.Arguments.Any(arg => arg.Length > 32768 || arg.Contains('\0')))
            throw new ArgumentException("Invalid Windows sandbox limits.");

        _ = WindowsSnapshotPaths.Normalize(request.WorkingDirectory, allowRoot: true);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long bytes = 0;
        foreach (var file in request.Files)
        {
            var path = WindowsSnapshotPaths.Normalize(file.RelativePath);
            if (!names.Add(path))
                throw new ArgumentException("Duplicate Windows snapshot path.");
            bytes += file.Content.Length;
            if (bytes > limits.MaxSnapshotBytes)
                throw new ArgumentException("Snapshot byte limit exceeded.");
        }
        var captures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in request.CapturePaths)
            if (!captures.Add(WindowsSnapshotPaths.Normalize(path)))
                throw new ArgumentException("Duplicate Windows capture path.");

        foreach (var name in names)
        {
            var parent = name;
            while (parent.LastIndexOf('/') is var i && i >= 0)
            {
                parent = parent[..i];
                if (names.Contains(parent)) throw new ArgumentException("Conflicting snapshot paths.");
            }
        }
    }

    private static bool IsNativeFailure(Exception ex) => ex is MxcException or DllNotFoundException or
        BadImageFormatException or EntryPointNotFoundException or PlatformNotSupportedException or
        TypeInitializationException or TimeoutException or System.Security.SecurityException or
        UnauthorizedAccessException;

    private static SandboxResult Result(SandboxStatus status, string? diagnostic,
        IsolationTier? tier = null, MemoryStream? stdout = null, MemoryStream? stderr = null,
        Budget? budget = null, int? exit = null) =>
        new(status, tier is null ? Backend : $"{Backend}:probe-{tier}", SandboxNetwork.Denied,
            exit, stdout is null ? "" : Encoding.UTF8.GetString(stdout.ToArray()),
            stderr is null ? "" : Encoding.UTF8.GetString(stderr.ToArray()),
            budget?.Truncated ?? false, [], diagnostic);
}
