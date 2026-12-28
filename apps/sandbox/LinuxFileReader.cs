using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace YCraSy.Agent.Sandbox;

internal sealed record FileIdentity(
    ulong Inode, uint DeviceMajor, uint DeviceMinor, ulong Mount,
    ushort Mode, uint Owner, uint Group, uint Links, ulong Size,
    long ChangeSeconds, uint ChangeNanoseconds, long ModifySeconds, uint ModifyNanoseconds)
{
    internal WorkspaceFileIdentity ToWorkspaceIdentity() => new(
        FormattableString.Invariant($"linux:{DeviceMajor:x}:{DeviceMinor:x}:{Mount:x}:{Inode:x}"),
        FormattableString.Invariant($"{Mode:x}:{Owner:x}:{Group:x}:{Links:x}:{Size:x}:{ChangeSeconds}:{ChangeNanoseconds}:{ModifySeconds}:{ModifyNanoseconds}"),
        checked((long)Size), (Mode & 0x49) != 0);
}

internal static class LinuxFileReader
{
    private const int OpenPath = 0x200000;
    private static int OpenDirectory => RuntimeInformation.ProcessArchitecture == Architecture.Arm64
        ? 1 << 14 : 1 << 16;
    private static int OpenNoFollow => RuntimeInformation.ProcessArchitecture == Architecture.Arm64
        ? 1 << 15 : 1 << 17;
    private const int OpenCloseOnExec = 0x80000;
    private const int OpenNonBlocking = 0x800;
    private const ulong NoCrossMount = 0x01;
    private const ulong ResolveBeneath = 0x02 | 0x04 | 0x08;
    private const int AtEmptyPath = 0x1000;
    private const uint StatMask = 0x01000 | 0x0001 | 0x0002 | 0x0004 | 0x0008 |
        0x0010 | 0x0080 | 0x0040 | 0x0100 | 0x0200;
    private const int DirectoryType = 0x4000;
    private const int RegularType = 0x8000;
    private const int TypeMask = 0xf000;

    internal static SafeFileHandle OpenRoot(string absolutePath)
    {
        if (!LinuxSeccomp.IsSupported)
            throw new PlatformNotSupportedException("Secure Linux file access is unavailable.");

        var rootFd = Open("/", OpenPath | OpenDirectory | OpenCloseOnExec);
        if (rootFd < 0)
            throw new IOException("Cannot open filesystem root.");
        using var root = new SafeFileHandle((IntPtr)rootFd, ownsHandle: true);
        var relative = absolutePath.TrimStart('/');
        if (relative.Length == 0)
            throw new ArgumentException("Filesystem root is not a workspace.");

        return OpenRelative(root, relative, OpenPath | OpenDirectory | OpenNoFollow |
            OpenCloseOnExec, ResolveBeneath) ??
            throw new IOException("Workspace root is unavailable.");
    }

    internal static FileIdentity ReadIdentity(SafeFileHandle handle)
    {
        if (StatX(handle.DangerousGetHandle().ToInt32(), "", AtEmptyPath, StatMask,
                out var metadata) != 0 ||
            (metadata.Mask & StatMask) != StatMask)
            throw new IOException("Required file identity metadata is unavailable.");

        return new(metadata.Inode, metadata.DeviceMajor, metadata.DeviceMinor, metadata.Mount,
            metadata.Mode, metadata.Owner, metadata.Group, metadata.Links, metadata.Size,
            metadata.ChangeSeconds, metadata.ChangeNanoseconds,
            metadata.ModifySeconds, metadata.ModifyNanoseconds);
    }

    internal static bool SameRoot(SafeFileHandle root, string approvedPath)
    {
        using var current = OpenRoot(approvedPath);
        var expected = ReadIdentity(root);
        var actual = ReadIdentity(current);
        return (expected.Mode & TypeMask) == DirectoryType &&
            (actual.Mode & TypeMask) == DirectoryType &&
            expected.Inode == actual.Inode && expected.DeviceMajor == actual.DeviceMajor &&
            expected.DeviceMinor == actual.DeviceMinor && expected.Mount == actual.Mount;
    }

    internal static async Task<WorkspaceFileRead> ReadAsync(
        SafeFileHandle root,
        string relativePath,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        relativePath = SnapshotPaths.Normalize(relativePath);
        cancellationToken.ThrowIfCancellationRequested();
        using var pathHandle = OpenRelative(root, relativePath,
            OpenPath | OpenNoFollow | OpenCloseOnExec, ResolveBeneath | NoCrossMount);
        if (pathHandle is null)
            return new(null, WorkspaceFileRevision.Missing);

        // Inspect the object before opening it for data access. This prevents
        // opening an untrusted FIFO/device or following a symlink.
        var expected = ReadIdentity(pathHandle);
        RequireRegular(expected, maxBytes, relativePath);

        // The proc path is our own live O_PATH descriptor, not a path supplied by
        // the request. Reopen that exact object, then compare both descriptors.
        var fd = Open($"/proc/self/fd/{pathHandle.DangerousGetHandle().ToInt32()}",
            OpenCloseOnExec | OpenNonBlocking);
        if (fd < 0)
            throw new IOException("Cannot reopen the verified file.");

        using var dataHandle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        if (ReadIdentity(dataHandle) != expected)
            throw new IOException("File changed before opening: " + relativePath);

        using var stream = new FileStream(dataHandle, FileAccess.Read, 8192, isAsync: false);
        var data = new byte[(int)expected.Size];
        await stream.ReadExactlyAsync(data, cancellationToken);
        if (stream.ReadByte() != -1 || ReadIdentity(dataHandle) != expected)
            throw new IOException("File changed while reading: " + relativePath);

        // Re-resolve the authorized name to detect rename/replacement after open.
        using var namedAgain = OpenRelative(root, relativePath,
            OpenPath | OpenNoFollow | OpenCloseOnExec, ResolveBeneath | NoCrossMount);
        if (namedAgain is null || ReadIdentity(namedAgain) != expected)
            throw new IOException("File path changed while reading: " + relativePath);

        return new(data, new(expected.ToWorkspaceIdentity(), Convert.ToHexString(SHA256.HashData(data))));
    }

    internal static bool HasSameIdentity(SafeFileHandle root, string path, WorkspaceFileRevision revision)
    {
        using var handle = OpenRelative(root, SnapshotPaths.Normalize(path),
            OpenPath | OpenNoFollow | OpenCloseOnExec, ResolveBeneath | NoCrossMount);
        return handle is null ? !revision.Exists : ReadIdentity(handle).ToWorkspaceIdentity() == revision.Identity;
    }

    private static void RequireRegular(FileIdentity identity, long maxBytes, string path)
    {
        if ((identity.Mode & TypeMask) != RegularType || identity.Links != 1 ||
            maxBytes < 0 || identity.Size > (ulong)Math.Min(maxBytes, int.MaxValue))
            throw new IOException("Unsafe, linked or oversized workspace file: " + path);
    }

    private static SafeFileHandle? OpenRelative(SafeFileHandle root, string path, int flags,
        ulong resolve)
    {
        var how = new OpenHow { Flags = (ulong)flags, Resolve = resolve };
        var fd = SyscallOpenAt2(437, root.DangerousGetHandle().ToInt32(), path,
            ref how, (nuint)Marshal.SizeOf<OpenHow>());
        if (fd >= 0)
            return new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        if (Marshal.GetLastPInvokeError() == 2)
            return null;

        throw new IOException("Secure path resolution rejected: " + path);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenHow
    {
        internal ulong Flags;
        internal ulong Mode;
        internal ulong Resolve;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct StatXResult
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(16)] internal uint Links;
        [FieldOffset(20)] internal uint Owner;
        [FieldOffset(24)] internal uint Group;
        [FieldOffset(28)] internal ushort Mode;
        [FieldOffset(32)] internal ulong Inode;
        [FieldOffset(40)] internal ulong Size;
        [FieldOffset(96)] internal long ChangeSeconds;
        [FieldOffset(104)] internal uint ChangeNanoseconds;
        [FieldOffset(112)] internal long ModifySeconds;
        [FieldOffset(120)] internal uint ModifyNanoseconds;
        [FieldOffset(136)] internal uint DeviceMajor;
        [FieldOffset(140)] internal uint DeviceMinor;
        [FieldOffset(144)] internal ulong Mount;
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern long SyscallOpenAt2(nint syscallNumber, int directoryFd,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path, ref OpenHow how, nuint size);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int StatX(int fd,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask,
        out StatXResult metadata);
}
