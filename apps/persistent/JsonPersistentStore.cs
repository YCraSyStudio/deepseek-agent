using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace YCraSy.Agent.Persistent;

/// <summary>Local, private, cooperating-process store. Use a transactional implementation for a distributed host.</summary>
public sealed class JsonPersistentStore : IPersistentStore
{
    private const int MaximumStateBytes = 2 * 1024 * 1024;
    private static readonly JsonSerializerOptions Options = new()
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private readonly string root;

    private sealed record Envelope(int FormatVersion, PersistentState State);

    // The host chooses a private directory outside the agent workspace/history scanner.
    // Existing directory/ACL ownership is the host's responsibility, including on Windows.
    public JsonPersistentStore(string privateDirectory)
    {
        if (!Path.IsPathFullyQualified(privateDirectory))
            throw new ArgumentException("An absolute private directory is required.", nameof(privateDirectory));
        root = Path.GetFullPath(privateDirectory);
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(root);
        else
            Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Persistent state root must not be a reparse point.");
        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(root) & (UnixFileMode.GroupRead
            | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead
            | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
            throw new UnauthorizedAccessException("Persistent state root must be private to the host user.");
    }

    public async ValueTask<PersistentState?> ReadAsync(PersistentScope scope, CancellationToken ct = default)
    {
        var path = StatePath(scope);
        await using var mutex = await AcquireAsync(path + ".lock", ct).ConfigureAwait(false);
        return await ReadUnderLockAsync(path, scope, ct).ConfigureAwait(false);
    }

    public async ValueTask<bool> CompareExchangeAsync(PersistentScope scope, long? expectedRevision,
        PersistentState replacement, CancellationToken ct = default)
    {
        var path = StatePath(scope);
        PersistentValidation.State(replacement, scope);
        if (replacement.Revision != checked((expectedRevision ?? 0) + 1))
            throw new ArgumentException("Replacement revision is not the next revision.", nameof(replacement));
        await using var mutex = await AcquireAsync(path + ".lock", ct).ConfigureAwait(false);
        var previous = await ReadUnderLockAsync(path, scope, ct).ConfigureAwait(false);
        if (previous?.Revision != expectedRevision)
            return false;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Envelope(PersistentState.FormatVersion, replacement), Options);
        if (bytes.Length > MaximumStateBytes)
            throw new IOException("Persistent state exceeds its storage limit.");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, PrivateOptions(FileMode.CreateNew, FileAccess.Write)))
            {
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            // Same-directory atomic rename; never delete the prior state to make room.
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private string StatePath(PersistentScope scope)
    {
        PersistentValidation.Scope(scope);
        var key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(scope, Options)));
        return Path.Combine(root, key + ".json");
    }

    private static async ValueTask<FileStream> AcquireAsync(string path, CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // The lock file is never removed: all cooperating processes lock the same inode.
                return new FileStream(path, PrivateOptions(FileMode.OpenOrCreate, FileAccess.ReadWrite));
            }
            catch (IOException) when (started.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), ct).ConfigureAwait(false);
            }
        }
    }

    private static FileStreamOptions PrivateOptions(FileMode mode, FileAccess access)
    {
        var options = new FileStreamOptions { Mode = mode, Access = access, Share = FileShare.None };
        if (!OperatingSystem.IsWindows() && mode is FileMode.CreateNew or FileMode.OpenOrCreate)
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return options;
    }

    private static async ValueTask<PersistentState?> ReadUnderLockAsync(string path, PersistentScope scope,
        CancellationToken ct)
    {
        FileStream stream;
        try { stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (FileNotFoundException) { return null; }
        await using (stream)
        {
            if (stream.Length is <= 0 or > MaximumStateBytes)
                throw new InvalidDataException("Invalid persistent state length.");
            var envelope = await JsonSerializer.DeserializeAsync<Envelope>(stream, Options, ct).ConfigureAwait(false);
            if (envelope is null || envelope.FormatVersion != PersistentState.FormatVersion || envelope.State is null)
                throw new InvalidDataException("Unsupported persistent state format.");
            PersistentValidation.State(envelope.State, scope);
            return envelope.State;
        }
    }
}
