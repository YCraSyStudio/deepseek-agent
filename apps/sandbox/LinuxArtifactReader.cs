using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace YCraSy.Agent.Sandbox;

internal static class LinuxArtifactReader
{
    private const int OpenPath = 0x200000;
    private static int OpenDirectory => RuntimeInformation.ProcessArchitecture == Architecture.Arm64
        ? 1 << 14 : 1 << 16;
    private static int OpenNoFollow => RuntimeInformation.ProcessArchitecture == Architecture.Arm64
        ? 1 << 15 : 1 << 17;
    private const int OpenCloseOnExec = 0x80000;
    private const int OpenNonBlocking = 0x800;
    private const ulong Resolve = 0x01 | 0x02 | 0x04 | 0x08;
    private const int AtEmptyPath = 0x1000;
    private const uint StatType = 0x0001;
    private const uint StatLinks = 0x0004;
    private const uint StatSize = 0x0200;
    private const int RegularFile = 0x8000;
    private const int FileTypeMask = 0xf000;
    private const int NoEntry = 2;

    internal static async Task<IReadOnlyList<SandboxArtifact>> ReadAsync(
        string workspace,
        IReadOnlyList<string> paths,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        if (paths.Count == 0)
            return [];

        var rootFd = Open(workspace, OpenPath | OpenDirectory | OpenNoFollow | OpenCloseOnExec);
        if (rootFd < 0)
            throw new IOException("Cannot open isolated workspace.");
        using var root = new SafeFileHandle((IntPtr)rootFd, ownsHandle: true);

        var results = new List<SandboxArtifact>();
        long remaining = maxBytes;
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var how = new OpenHow
            {
                Flags = (ulong)(OpenNoFollow | OpenCloseOnExec | OpenNonBlocking),
                Resolve = Resolve
            };
            // openat2 exists on both supported 64-bit Linux ABIs; never fall back to path checks.
            var fd = SyscallOpenAt2(437, root.DangerousGetHandle().ToInt32(), path,
                ref how, (nuint)Marshal.SizeOf<OpenHow>());
            if (fd < 0)
            {
                if (Marshal.GetLastPInvokeError() == NoEntry)
                {
                    results.Add(new SandboxArtifact(path, null, false));
                    continue;
                }

                throw new IOException("Cannot safely open sandbox artifact: " + path);
            }

            using var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
            var statMask = StatType | StatLinks | StatSize;
            if (StatX(handle.DangerousGetHandle().ToInt32(), "", AtEmptyPath, statMask,
                out var metadata) != 0 ||
                (metadata.Mask & statMask) != statMask ||
                (metadata.Mode & FileTypeMask) != RegularFile ||
                metadata.Links != 1 ||
                metadata.Size > (ulong)remaining)
                throw new IOException("Unsafe or oversized sandbox artifact: " + path);

            using var stream = new FileStream(handle, FileAccess.Read, 8192, isAsync: false);
            var data = new byte[(int)metadata.Size];
            await stream.ReadExactlyAsync(data, cancellationToken);
            if (stream.ReadByte() != -1)
                throw new IOException("Sandbox artifact changed during read: " + path);

            remaining -= data.Length;
            results.Add(new SandboxArtifact(path, data, true));
        }

        return results;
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
        [FieldOffset(28)] internal ushort Mode;
        [FieldOffset(40)] internal ulong Size;
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern long SyscallOpenAt2(nint syscallNumber, int directoryFd,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path, ref OpenHow how, nuint size);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int StatX(int fd,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask,
        out StatXResult metadata);
}
