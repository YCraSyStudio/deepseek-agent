using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace YCraSy.Agent.Sandbox;

internal static class LinuxSeccomp
{
    private const ushort Load = 0x20;
    private const ushort JumpEqual = 0x15;
    private const ushort JumpSet = 0x45;
    private const ushort Return = 0x06;
    private const uint KillProcess = 0x80000000;
    private const uint Deny = 0x00050001;
    private const uint NotImplemented = 0x00050026;
    private const uint Allow = 0x7fff0000;
    private const uint AuditX64 = 0xc000003e;
    private const uint AuditArm64 = 0xc00000b7;
    // CLONE_NEW{NS,CGROUP,UTS,IPC,USER,PID,NET}; CLONE_NEWTIME overlaps the exit signal.
    private const uint NamespaceFlags = 0x7e020000;

    internal static bool IsSupported =>
        OperatingSystem.IsLinux() && BitConverter.IsLittleEndian &&
        RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;

    internal static byte[] Create()
    {
        if (!IsSupported)
            throw new PlatformNotSupportedException("Unsupported seccomp syscall ABI.");

        var x64 = RuntimeInformation.ProcessArchitecture == Architecture.X64;
        var filter = new List<(ushort Code, byte True, byte False, uint Value)>();
        void Add(ushort operation, byte yes, byte no, uint value) =>
            filter.Add((operation, yes, no, value));

        Add(Load, 0, 0, 4); // seccomp_data.arch
        Add(JumpEqual, 1, 0, x64 ? AuditX64 : AuditArm64);
        Add(Return, 0, 0, KillProcess);
        Add(Load, 0, 0, 0); // seccomp_data.nr
        if (x64)
        {
            Add(JumpSet, 0, 1, 0x40000000); // reject the x32 ABI
            Add(Return, 0, 0, KillProcess);
        }

        // clone3 carries flags in pointed-to memory, which classic BPF cannot inspect.
        // ENOSYS permits normal libc thread/process creation through legacy clone.
        Add(JumpEqual, 0, 1, 435);
        Add(Return, 0, 0, NotImplemented);
        Add(JumpEqual, 0, 3, x64 ? 56u : 220u);
        Add(Load, 0, 0, 16); // low 32 bits of clone flags
        Add(JumpSet, 0, 1, NamespaceFlags);
        Add(Return, 0, 0, Deny);
        Add(Load, 0, 0, 0);

        // Architecture-specific syscall numbers from Linux UAPI unistd headers.
        uint[] denied = x64
            ? [41, 101, 133, 155, 161, 163, 165, 166, 167, 168, 169, 172, 173,
                175, 176, 179, 246, 248, 249, 250, 259, 272, 298, 304, 308,
                310, 311, 313, 320, 321, 323]
            : [33, 39, 40, 41, 51, 60, 89, 97, 104, 105, 106, 117, 142,
                198, 217, 218, 219, 224, 225, 241, 265, 268, 270, 271,
                273, 280, 282, 294];
        uint[] shared = [425, 426, 427, 428, 429, 430, 431, 432, 433, 438, 442];
        foreach (var syscall in denied.Concat(shared))
        {
            Add(JumpEqual, 0, 1, syscall);
            Add(Return, 0, 0, Deny);
        }

        Add(Return, 0, 0, Allow);
        var bytes = new byte[filter.Count * 8];
        for (var i = 0; i < filter.Count; i++)
        {
            var (code, yes, no, value) = filter[i];
            var offset = i * 8;
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset), code);
            bytes[offset + 2] = yes;
            bytes[offset + 3] = no;
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 4), value);
        }

        return bytes;
    }
}
