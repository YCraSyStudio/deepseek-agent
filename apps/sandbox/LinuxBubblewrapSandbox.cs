using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;

namespace YCraSy.Agent.Sandbox;

[SupportedOSPlatform("linux")]
internal sealed class LinuxBubblewrapSandbox : ILocalSandbox
{
    private const string Backend = "linux-bubblewrap-seccomp";
    private const string Bubblewrap = "/usr/bin/bwrap";
    private const string SandboxRoot = "/workspace";
    private const string Launcher =
        "set -eu; exec 3<\"$1\"; shift; exec 4>\"$1\"; shift; exec /usr/bin/bwrap \"$@\"";

    private static readonly string[] SystemRoots =
    [
        "/usr/bin", "/usr/lib", "/usr/lib64", "/usr/libexec", "/bin", "/lib", "/lib64",
        "/usr/share/dotnet", "/usr/share/nodejs", "/usr/share/git-core",
        "/usr/share/zoneinfo", "/usr/share/locale", "/usr/share/perl5"
    ];

    public SandboxCapability GetCapability()
    {
        if (!LinuxSeccomp.IsSupported)
            return new(Backend, false, "Unsupported Linux syscall ABI.");

        if (GetEffectiveUserId() == 0)
            return new(Backend, false, "The sandbox must run as an unprivileged user.");

        if (!File.Exists(Bubblewrap) || !File.Exists("/bin/sh"))
            return new(Backend, false, "Bubblewrap or the system shell is unavailable.");

        return new(Backend, true,
            "Required binaries and architecture found; kernel enforcement is checked at launch.");
    }

    public async Task<SandboxResult> ExecuteAsync(
        SandboxRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var capability = GetCapability();
        if (!capability.Available)
            return Result(SandboxStatus.Unavailable, capability.Description);

        Validate(request);
        if (cancellationToken.IsCancellationRequested)
            return Result(SandboxStatus.Cancelled, "Cancelled before setup.");

        using var timeout = new CancellationTokenSource(request.Limits.Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            timeout.Token, cancellationToken);
        var ct = linked.Token;
        DirectoryInfo? root = null;
        SandboxResult? result = null;
        var retainSnapshot = false;
        try
        {
            root = Directory.CreateTempSubdirectory("ydsa-sandbox-");
            var workspace = Path.Combine(root.FullName, "workspace");
            var controls = Path.Combine(root.FullName, "controls");
            Directory.CreateDirectory(workspace, UnixFileMode.UserRead |
                UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.CreateDirectory(controls, UnixFileMode.UserRead |
                UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            foreach (var file in request.Files)
            {
                ct.ThrowIfCancellationRequested();
                var filename = SnapshotPaths.InWorkspace(
                    workspace, SnapshotPaths.Normalize(file.RelativePath));
                Directory.CreateDirectory(Path.GetDirectoryName(filename)!);
                await using var target = new FileStream(
                    filename, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await target.WriteAsync(file.Content, ct);
                File.SetUnixFileMode(filename, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                    (file.Executable ? UnixFileMode.UserExecute : 0));
            }

            var workdir = SnapshotPaths.Normalize(request.WorkingDirectory, allowRoot: true);
            if (!Directory.Exists(SnapshotPaths.InWorkspace(workspace, workdir)))
                throw new ArgumentException("Working directory is not present in the snapshot.");

            var filter = Path.Combine(controls, "seccomp.bpf");
            var passwd = Path.Combine(controls, "passwd");
            var group = Path.Combine(controls, "group");
            var status = Path.Combine(controls, "status.jsonl");
            await File.WriteAllBytesAsync(filter, LinuxSeccomp.Create(), ct);
            await File.WriteAllTextAsync(passwd,
                $"sandbox:x:{GetEffectiveUserId()}:{GetEffectiveGroupId()}:Sandbox:/home/sandbox:/bin/sh\n", ct);
            await File.WriteAllTextAsync(group, $"sandbox:x:{GetEffectiveGroupId()}:\n", ct);
            foreach (var path in new[] { filter, passwd, group })
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            var launch = CreateLaunch(request, workspace, workdir, filter, passwd, group, status);
            result = await ExecuteProcessAsync(launch, request, status, workspace, ct,
                cancellationToken);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            result = Result(cancellationToken.IsCancellationRequested
                ? SandboxStatus.Cancelled : SandboxStatus.TimedOut, "Sandbox setup interrupted.");
        }
        catch (SandboxTerminationException)
        {
            retainSnapshot = true;
            result = Result(SandboxStatus.Failed,
                "Sandbox termination could not be confirmed; private snapshot retained.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            Win32Exception or InvalidOperationException or PlatformNotSupportedException or
            EntryPointNotFoundException or DllNotFoundException)
        {
            result = Result(SandboxStatus.Unavailable, "Sandbox could not be established: " +
                ex.GetType().Name);
        }
        finally
        {
            // Never chmod or recursively traverse links to fix a failed cleanup.
            if (root is not null && !retainSnapshot)
            {
                try
                {
                    root.Delete(recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (result is not null)
                        result = result with
                        {
                            Diagnostic = (result.Diagnostic is null ? "" : result.Diagnostic + " ") +
                                "Private snapshot cleanup failed; operator cleanup required."
                        };
                }
            }
        }

        return result!;
    }

    private static void Validate(SandboxRequest request)
    {
        var limits = request.Limits;
        if (limits.Timeout <= TimeSpan.Zero || limits.Timeout > TimeSpan.FromMinutes(30) ||
            limits.MaxOutputBytes is < 1 or > 16 * 1024 * 1024 ||
            limits.MaxSnapshotFiles is < 1 or > 250_000 ||
            limits.MaxSnapshotBytes is < 1 or > 2L * 1024 * 1024 * 1024 ||
            limits.MaxArtifactBytes is < 1 or > 64 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(request), "Invalid sandbox limits.");

        if (request.Files.Count > limits.MaxSnapshotFiles ||
            request.CapturePaths.Count > limits.MaxSnapshotFiles)
            throw new ArgumentException("Snapshot file count exceeds configured limit.");

        if (!request.Executable.StartsWith('/') || request.Executable.Any(char.IsControl) ||
            request.Arguments.Count > 4096 ||
            request.Arguments.Any(arg => arg.Length > 32768 || arg.Contains('\0')) ||
            request.Arguments.Sum(arg => (long)arg.Length) > 1024 * 1024)
            throw new ArgumentException("Invalid executable or argument list.");

        _ = SnapshotPaths.Normalize(request.WorkingDirectory, allowRoot: true);
        var names = new HashSet<string>(StringComparer.Ordinal);
        long bytes = 0;
        foreach (var file in request.Files)
        {
            var name = SnapshotPaths.Normalize(file.RelativePath);
            if (!names.Add(name))
                throw new ArgumentException("Duplicate snapshot file: " + name);
            bytes += file.Content.Length;
            if (bytes > limits.MaxSnapshotBytes)
                throw new ArgumentException("Snapshot byte count exceeds configured limit.");
        }

        foreach (var file in names)
        {
            var ancestor = file;
            while (ancestor.LastIndexOf('/') is var i && i >= 0)
            {
                ancestor = ancestor[..i];
                if (names.Contains(ancestor))
                    throw new ArgumentException("Snapshot file conflicts with a directory.");
            }
        }

        var captures = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in request.CapturePaths)
            if (!captures.Add(SnapshotPaths.Normalize(path)))
                throw new ArgumentException("Duplicate artifact path.");
    }

    private static ProcessStartInfo CreateLaunch(SandboxRequest request, string workspace,
        string workdir, string filter, string passwd, string group, string status)
    {
        var start = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = "/"
        };
        start.Environment.Clear();
        start.Environment["PATH"] = "/usr/bin:/bin";
        start.Environment["LANG"] = "C.UTF-8";
        void Add(params string[] values)
        {
            foreach (var value in values)
                start.ArgumentList.Add(value);
        }

        // A fixed launcher transports file descriptors. No model-supplied argument is shell text.
        Add("-c", Launcher, "ydsa-sandbox", filter, status,
            "--unshare-user", "--unshare-pid", "--unshare-net", "--unshare-ipc",
            "--unshare-uts", "--disable-userns", "--die-with-parent", "--new-session",
            "--cap-drop", "ALL", "--clearenv", "--seccomp", "3", "--json-status-fd", "4");

        foreach (var path in SystemRoots)
            if (Directory.Exists(path))
                Add("--ro-bind", path, path);

        Add("--dir", "/etc", "--ro-bind", passwd, "/etc/passwd",
            "--ro-bind", group, "/etc/group");
        if (File.Exists("/etc/ld.so.cache"))
            Add("--ro-bind", "/etc/ld.so.cache", "/etc/ld.so.cache");

        Add("--proc", "/proc", "--dev", "/dev",
            "--size", "67108864", "--tmpfs", "/tmp",
            "--dir", "/home", "--size", "67108864", "--tmpfs", "/home/sandbox",
            "--bind", workspace, SandboxRoot,
            "--remount-ro", "/",
            "--setenv", "HOME", "/home/sandbox",
            "--setenv", "PATH", "/usr/bin:/bin:/usr/share/dotnet",
            "--setenv", "TMPDIR", "/tmp",
            "--setenv", "LANG", "C.UTF-8",
            "--setenv", "DOTNET_CLI_HOME", "/home/sandbox",
            "--setenv", "DOTNET_CLI_TELEMETRY_OPTOUT", "1",
            "--setenv", "GIT_CONFIG_NOSYSTEM", "1",
            "--setenv", "GIT_CONFIG_GLOBAL", "/dev/null",
            "--chdir", workdir.Length == 0 ? SandboxRoot : SandboxRoot + "/" + workdir,
            "--", request.Executable);
        foreach (var arg in request.Arguments)
            Add(arg);
        return start;
    }

    private static async Task<SandboxResult> ExecuteProcessAsync(
        ProcessStartInfo start, SandboxRequest request, string status, string workspace,
        CancellationToken ct, CancellationToken caller)
    {
        using var process = new Process { StartInfo = start };
        using var stdout = new MemoryStream();
        using var stderr = new MemoryStream();
        var output = new OutputBudget(request.Limits.MaxOutputBytes);
        var started = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            started = process.Start();
            if (!started)
                return Result(SandboxStatus.Unavailable, "Unable to start Bubblewrap.");
            process.StandardInput.Close();

            var readOut = DrainAsync(process.StandardOutput.BaseStream, stdout, output, ct);
            var readErr = DrainAsync(process.StandardError.BaseStream, stderr, output, ct);
            await Task.WhenAll(readOut, readErr, process.WaitForExitAsync(ct));

            var commandExit = ReadExitCode(status);
            if (commandExit is null || commandExit.Value != process.ExitCode)
                return Result(SandboxStatus.Unavailable,
                    "Bubblewrap did not confirm sandbox startup and exit.", stdout, stderr, output);

            IReadOnlyList<SandboxArtifact> artifacts;
            try
            {
                artifacts = commandExit == 0
                    ? await LinuxArtifactReader.ReadAsync(workspace, request.CapturePaths,
                        request.Limits.MaxArtifactBytes, ct)
                    : [];
            }
            catch (Exception ex) when (ex is IOException or EntryPointNotFoundException or
                DllNotFoundException)
            {
                return Result(SandboxStatus.Failed,
                    "Artifact capture rejected; no files returned.", stdout, stderr, output,
                    commandExit);
            }

            return Result(SandboxStatus.Completed, null, stdout, stderr, output,
                commandExit, artifacts);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Result(caller.IsCancellationRequested ? SandboxStatus.Cancelled :
                SandboxStatus.TimedOut, "Sandbox execution interrupted.", stdout, stderr, output);
        }
        finally
        {
            // The driver is the private PID namespace parent. Killing it tears down the
            // namespace; never retry the command outside Bubblewrap.
            if (started && !process.HasExited)
            {
                try
                {
                    process.Kill();
                    using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await process.WaitForExitAsync(grace.Token);
                }
                catch (InvalidOperationException) when (process.HasExited) { }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or
                    OperationCanceledException)
                {
                    throw new SandboxTerminationException();
                }
            }
        }
    }

    private static int? ReadExitCode(string statusPath)
    {
        if (!File.Exists(statusPath))
            return null;

        var info = new FileInfo(statusPath);
        if (info.Length > 16 * 1024)
            return null;

        var hasChild = false;
        int? exit = null;
        try
        {
            foreach (var line in File.ReadLines(statusPath))
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                using var document = JsonDocument.Parse(line);
                var value = document.RootElement;
                if (value.TryGetProperty("child-pid", out var pid) &&
                    pid.TryGetInt32(out var id) && id > 0)
                    hasChild = true;

                if (value.TryGetProperty("exit-code", out var code) &&
                    code.TryGetInt32(out var number))
                    exit = number;
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return hasChild ? exit : null;
    }

    private static async Task DrainAsync(Stream source, MemoryStream target,
        OutputBudget budget, CancellationToken ct)
    {
        var buffer = new byte[8192];
        int count;
        while ((count = await source.ReadAsync(buffer, ct)) != 0)
        {
            var retained = budget.Take(count);
            if (retained > 0)
                target.Write(buffer, 0, retained);
        }
    }

    private static SandboxResult Result(SandboxStatus status, string? diagnostic,
        MemoryStream? stdout = null, MemoryStream? stderr = null, OutputBudget? budget = null,
        int? exit = null, IReadOnlyList<SandboxArtifact>? artifacts = null) =>
        new(status, Backend, SandboxNetwork.Denied, exit,
            stdout is null ? "" : Encoding.UTF8.GetString(stdout.ToArray()),
            stderr is null ? "" : Encoding.UTF8.GetString(stderr.ToArray()),
            budget?.Truncated ?? false, artifacts ?? [], diagnostic);

    private sealed class SandboxTerminationException : Exception { }

    private sealed class OutputBudget(int remaining)
    {
        private int remainingBytes = remaining;
        private int truncated;
        internal bool Truncated => Volatile.Read(ref truncated) != 0;

        internal int Take(int count)
        {
            while (true)
            {
                var old = Volatile.Read(ref remainingBytes);
                var retained = Math.Min(old, count);
                if (Interlocked.CompareExchange(ref remainingBytes, old - retained, old) != old)
                    continue;
                if (retained < count)
                    Interlocked.Exchange(ref truncated, 1);
                return retained;
            }
        }
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

    [DllImport("libc", EntryPoint = "getegid")]
    private static extern uint GetEffectiveGroupId();
}
