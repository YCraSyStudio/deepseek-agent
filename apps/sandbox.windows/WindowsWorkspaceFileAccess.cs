using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace YCraSy.Agent.Sandbox.Windows;

/// <summary>Local NTFS workspace capture using directory-relative native handles.</summary>
public sealed class WindowsWorkspaceFileAccess : IWorkspaceFileAccess
{
    public bool IsSupported => OperatingSystem.IsWindows() &&
        RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;

    public StringComparer PathComparer => StringComparer.OrdinalIgnoreCase;
    public string NormalizeRelativePath(string path) => WindowsSnapshotPaths.Normalize(path);

    public IWorkspaceRoot OpenRoot(string approvedWorkspace)
    {
        if (!OperatingSystem.IsWindows() || !IsSupported)
            throw new PlatformNotSupportedException("Secure Windows file access is unavailable.");
        return new WindowsRoot(approvedWorkspace);
    }

    [SupportedOSPlatform("windows")]
    private sealed class WindowsRoot : IWorkspaceRoot
    {
        private readonly string workspace;
        private readonly HandleChain chain;
        private readonly Stamp rootStamp;

        internal WindowsRoot(string workspace)
        {
            this.workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
            chain = OpenApprovedRoot(this.workspace);
            try
            {
                rootStamp = ReadStamp(chain.Last);
                RequireDirectory(rootStamp);
                Identity = rootStamp.Identity;
            }
            catch { chain.Dispose(); throw; }
        }

        public WorkspaceFileIdentity Identity { get; }

        public bool IsCurrentRoot()
        {
            using var current = OpenApprovedRoot(workspace);
            return ReadStamp(current.Last).Identity.StableId == Identity.StableId;
        }

        public bool HasSameIdentity(string relativePath, WorkspaceFileRevision expected)
        {
            using var opened = OpenChain(chain.Last, Normalize(relativePath),
                directory: false, allowMissing: true, rootStamp.Volume);
            if (opened is null)
                return !expected.Exists;
            var stamp = ReadStamp(opened.Last);
            RequireRegular(stamp, long.MaxValue);
            return stamp.Identity == expected.Identity;
        }

        public async Task<WorkspaceFileRead> ReadAsync(string relativePath, long maxBytes,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Normalize(relativePath);
            // Each component is opened relative to the preceding live directory
            // handle. All ancestors remain held without FILE_SHARE_DELETE.
            // Final file shares READ only, so a conflicting writer/rename is refused.
            using var opened = OpenChain(chain.Last, path, directory: false,
                allowMissing: true, rootStamp.Volume);
            if (opened is null)
                return new(null, WorkspaceFileRevision.Missing);

            var before = ReadStamp(opened.Last);
            RequireRegular(before, maxBytes);
            using var stream = new FileStream(opened.Last, FileAccess.Read, 8192, isAsync: false);
            var bytes = new byte[(int)before.Size];
            await stream.ReadExactlyAsync(bytes, cancellationToken);
            if (stream.ReadByte() != -1 || ReadStamp(opened.Last) != before)
                throw new IOException("Windows file changed during capture: " + path);

            using var again = OpenChain(chain.Last, path, directory: false,
                allowMissing: true, rootStamp.Volume);
            if (again is null || ReadStamp(again.Last) != before || !IsCurrentRoot())
                throw new IOException("Windows workspace path changed during capture: " + path);

            return new(bytes, new WorkspaceFileRevision(before.Identity,
                Convert.ToHexString(SHA256.HashData(bytes))));
        }

        public void Dispose() => chain.Dispose();
    }

    private const uint ReadAttributes = 0x80;
    private const uint Traverse = 0x20;
    private const uint Synchronize = 0x00100000;
    private const uint GenericRead = 0x80000000;
    private const uint ShareRead = 1;
    private const uint ShareWrite = 2;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint SynchronousIo = 0x20;
    private const uint ObjectCaseInsensitive = 0x40;
    private const uint ObjectDontReparse = 0x1000;
    private const uint FileOpen = 1;
    private const uint ReparseAttribute = 0x400;
    private const uint OfflineAttribute = 0x1000;
    private const uint RecallAttribute = 0x00400000;
    private const uint DirectoryAttribute = 0x10;
    private const int FileTypeDisk = 1;
    private const int DriveFixed = 3;
    private const int StatusNameMissing = unchecked((int)0xc0000034);
    private const int StatusPathMissing = unchecked((int)0xc000003a);
    private const int StatusNoFile = unchecked((int)0xc000000f);

    private static string Normalize(string relativePath) => WindowsSnapshotPaths.Normalize(relativePath);

    [SupportedOSPlatform("windows")]
    private static HandleChain OpenApprovedRoot(string workspace)
    {
        var drive = Path.GetPathRoot(workspace);
        if (drive is null || drive.Length != 3 || !char.IsAsciiLetter(drive[0]) ||
            drive[1] != ':' || drive[2] != '\\' || GetDriveType(drive) != DriveFixed)
            throw new IOException("Only a local fixed Windows drive is supported.");

        var rootRelativePath = Normalize(workspace[drive.Length..].Replace('\\', '/'));
        var volume = CreateFile(@"\\?\" + drive, ReadAttributes | Traverse | Synchronize,
            ShareRead | ShareWrite, IntPtr.Zero, OpenExisting,
            BackupSemantics | OpenReparsePoint, IntPtr.Zero);
        if (volume.IsInvalid)
        {
            volume.Dispose();
            throw new IOException("Cannot safely open Windows volume.");
        }

        var rootChain = new HandleChain();
        rootChain.Add(volume);
        try
        {
            var fsName = new StringBuilder(32);
            if (!GetVolumeInformation(volume, null, 0, out _, out _, out _, fsName,
                    (uint)fsName.Capacity) ||
                !fsName.ToString().Equals("NTFS", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Only NTFS workspace file capture is qualified for this implementation.");

            var volumeStamp = ReadStamp(volume);
            RequireDirectory(volumeStamp);
            using var children = OpenChain(volume, rootRelativePath, directory: true,
                allowMissing: false, volumeStamp.Volume);
            if (children is null)
                throw new IOException("Approved Windows workspace is missing.");

            rootChain.Take(children);
            return rootChain;
        }
        catch
        {
            rootChain.Dispose();
            throw;
        }
    }

    private static HandleChain? OpenChain(SafeFileHandle root, string path, bool directory,
        bool allowMissing, ulong volume)
    {
        var parts = Normalize(path).Split('/');
        var chain = new HandleChain();
        var parent = root;
        try
        {
            for (var i = 0; i < parts.Length; i++)
            {
                var isDirectory = directory || i != parts.Length - 1;
                // Single validated component: FILE_OPEN_REPARSE_POINT applies to
                // the final component of every step. Explicitly inspect the handle.
                var child = OpenComponent(parent, parts[i], isDirectory, allowMissing);
                if (child is null)
                {
                    chain.Dispose();
                    return null;
                }

                chain.Add(child);
                var stamp = ReadStamp(child);
                if (stamp.Volume != volume)
                    throw new IOException("Windows workspace path crossed a volume boundary.");

                if (isDirectory) RequireDirectory(stamp);
                else RequireRegular(stamp, long.MaxValue);

                // Reject short-name aliases and name substitutions before data access.
                RequireCanonicalName(child, parts[i]);
                parent = child;
            }

            return chain;
        }
        catch
        {
            chain.Dispose();
            throw;
        }
    }

    private static SafeFileHandle? OpenComponent(SafeFileHandle parent, string component,
        bool directory, bool allowMissing)
    {
        var textBytes = checked((ushort)(component.Length * 2));
        var text = Marshal.StringToHGlobalUni(component);
        var nameBuffer = IntPtr.Zero;
        var retainedParent = false;
        try
        {
            nameBuffer = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
            parent.DangerousAddRef(ref retainedParent);
            Marshal.StructureToPtr(new UnicodeString
            {
                Length = textBytes, MaximumLength = checked((ushort)(textBytes + 2)), Buffer = text
            }, nameBuffer, fDeleteOld: false);
            var attributes = new ObjectAttributes
            {
                Length = (uint)Marshal.SizeOf<ObjectAttributes>(),
                RootDirectory = parent.DangerousGetHandle(), ObjectName = nameBuffer,
                Attributes = ObjectCaseInsensitive | ObjectDontReparse
            };
            var status = NtCreateFile(out var raw, directory ? ReadAttributes | Traverse | Synchronize :
                GenericRead | ReadAttributes | Synchronize, ref attributes, out _, IntPtr.Zero,
                0, directory ? ShareRead | ShareWrite : ShareRead, FileOpen,
                OpenReparsePoint | SynchronousIo, IntPtr.Zero, 0);

            if (status < 0)
            {
                if (allowMissing && status is StatusNameMissing or StatusPathMissing or StatusNoFile)
                    return null;
                throw new IOException($"Secure relative Windows open rejected (NTSTATUS 0x{status:x8}).");
            }

            var handle = new SafeFileHandle(raw, ownsHandle: true);
            if (!handle.IsInvalid) return handle;
            handle.Dispose();
            throw new IOException("Windows native open returned no valid handle.");
        }
        finally
        {
            if (retainedParent) parent.DangerousRelease();
            if (nameBuffer != IntPtr.Zero) Marshal.FreeHGlobal(nameBuffer);
            Marshal.FreeHGlobal(text);
        }
    }

    private static void RequireCanonicalName(SafeFileHandle handle, string requested)
    {
        var buffer = new StringBuilder(32768);
        // FILE_NAME_NORMALIZED, VOLUME_NAME_DOS; inspect the opened object's name.
        var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
        if (length == 0 || length >= buffer.Capacity)
            throw new IOException("Canonical Windows file name could not be verified.");

        var finalPath = buffer.ToString().TrimEnd('\\');
        var actual = finalPath[(finalPath.LastIndexOf('\\') + 1)..];
        if (!actual.Equals(requested, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Windows aliases are not accepted.");
        _ = Normalize(actual);
    }

    private static Stamp ReadStamp(SafeFileHandle handle)
    {
        if (GetFileType(handle) != FileTypeDisk ||
            !GetBasic(handle, 0, out var basic, (uint)Marshal.SizeOf<BasicInfo>()) ||
            !GetStandard(handle, 1, out var standard, (uint)Marshal.SizeOf<StandardInfo>()) ||
            !GetId(handle, 18, out var id, (uint)Marshal.SizeOf<IdInfo>()) ||
            standard.DeletePending != 0 || (id.Low == 0 && id.High == 0) ||
            standard.EndOfFile < 0 || (basic.Attributes & (ReparseAttribute | OfflineAttribute | RecallAttribute)) != 0 ||
            ((basic.Attributes & DirectoryAttribute) != 0) != (standard.Directory != 0))
            throw new IOException("Required secure Windows file metadata is unavailable.");

        return new(id.Volume, id.Low, id.High, basic.Attributes, standard.Links,
            standard.EndOfFile, basic.ChangeTime, basic.LastWriteTime, basic.CreationTime,
            standard.Directory != 0);
    }

    private static void RequireDirectory(Stamp stamp)
    {
        if (!stamp.Directory)
            throw new IOException("Expected a real Windows directory.");
    }

    private static void RequireRegular(Stamp stamp, long maxBytes)
    {
        if (stamp.Directory || stamp.Links != 1 || stamp.Size < 0 ||
            stamp.Size > Math.Min(maxBytes, int.MaxValue))
            throw new IOException("Windows file is a directory, linked or oversized.");
    }

    private sealed record Stamp(ulong Volume, ulong Low, ulong High, uint Attributes,
        uint Links, long Size, long Change, long Write, long Creation, bool Directory)
    {
        internal WorkspaceFileIdentity Identity => new(
            FormattableString.Invariant($"windows:{Volume:x}:{High:x16}{Low:x16}"),
            FormattableString.Invariant($"{Attributes:x}:{Links}:{Size}:{Change}:{Write}:{Creation}:{Directory}"),
            Size, false);
    }

    private sealed class HandleChain : IDisposable
    {
        private readonly List<SafeFileHandle> handles = [];
        internal SafeFileHandle Last => handles[^1];
        internal void Add(SafeFileHandle handle) => handles.Add(handle);
        internal void Take(HandleChain other)
        {
            handles.AddRange(other.handles);
            other.handles.Clear();
        }
        public void Dispose()
        {
            for (var i = handles.Count - 1; i >= 0; i--) handles[i].Dispose();
            handles.Clear();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        internal ushort Length;
        internal ushort MaximumLength;
        internal IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        internal uint Length;
        internal IntPtr RootDirectory;
        internal IntPtr ObjectName;
        internal uint Attributes;
        internal IntPtr SecurityDescriptor;
        internal IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        internal IntPtr Status;
        internal UIntPtr Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        internal long CreationTime;
        internal long LastAccessTime;
        internal long LastWriteTime;
        internal long ChangeTime;
        internal uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StandardInfo
    {
        internal long AllocationSize;
        internal long EndOfFile;
        internal uint Links;
        internal byte DeletePending;
        internal byte Directory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IdInfo
    {
        internal ulong Volume;
        internal ulong Low;
        internal ulong High;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(out IntPtr file, uint desiredAccess,
        ref ObjectAttributes attributes, out IoStatusBlock ioStatus, IntPtr allocationSize,
        uint fileAttributes, uint shareAccess, uint disposition, uint createOptions,
        IntPtr eaBuffer, uint eaLength);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode,
        SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetDriveTypeW", CharSet = CharSet.Unicode)]
    private static extern int GetDriveType(string root);

    [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationByHandleW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformation(SafeFileHandle handle, StringBuilder? volumeName,
        uint volumeNameSize, out uint serial, out uint maximumComponentLength, out uint flags,
        StringBuilder filesystem, uint filesystemSize);

    [DllImport("kernel32.dll")]
    private static extern int GetFileType(SafeFileHandle handle);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetBasic(SafeFileHandle handle, int informationClass, out BasicInfo info,
        uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetStandard(SafeFileHandle handle, int informationClass,
        out StandardInfo info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetId(SafeFileHandle handle, int informationClass, out IdInfo info,
        uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW",
        CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path,
        uint size, uint flags);
}
