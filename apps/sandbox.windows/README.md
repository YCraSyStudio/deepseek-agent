# Windows MXC backend and native file broker (initial)

This optional .NET 10 project implements the existing ILocalSandbox command
contract using the official Microsoft.Mxc.Sdk 1.3.0 V1 API. The common library
does not reference the SDK, so Linux retains its independent Bubblewrap backend
and does not carry MXC binaries. The SDK package includes native runtime assets;
use the appropriate Windows RID when eventually publishing.

## Scope and security posture

The host adapter creates a new private directory with an explicit user/System
ACL; authorized file bytes are materialized as new files (not as links or live
workspace mounts). Names are checked for Windows reserved device names, trailing
space/dot, alias-like tildes, invalid characters, ADS syntax, and case-insensitive collisions.
The only writable grants are the copy and private temporary directory. The
request explicitly denies the real host user profile, control directory and
selected system/public data locations. BaseContainer's documented child-grant
precedence permits the isolated copy and temporary directory nested in the
profile. The backend does not grant writable access to the project or profile
as a whole, augment pre-existing host ACLs, inherit environment, allow network
or host loopback, use learning/capture mode, or allow UI/clipboard/input.

Only identified BaseContainer with denied-path capability is permitted in
this first adapter. Probe the concrete request before each launch and reject
unrecognized tiers, warnings, or DACL augmentation requirements. AppContainer
BFS is not automatically accepted: the required denied-parent/child-grant
semantics and network/clipboard enforcement must be qualified before allowing it.
Restricted tokens plus ACLs cannot by themselves meet both read-confinement and
network-denial requirements, so this policy fails closed rather than pretending
the less restrictive alternative is equivalent. No host configuration or
firewall changes are performed.

ProcessContainer can inherit implicit access from ALL_APPLICATION_PACKAGES ACL
entries in addition to the explicit allow/deny paths. Thus a successful policy
probe is not proof of total filesystem confinement. Review the actual host's
implicit baseline and enforce the desired exclusions before production use.

Commands are explicitly passed as a Windows command line to MXC; only a selected
system or package-managed dotnet/node executable name, or a staged executable
identified as /workspace/relative.exe, is accepted. No host shell or external
PATH is inherited. An explicitly requested shell runs inside MXC. Stdout/stderr
are bounded jointly, stdin is closed, request timeouts and cancellation are
managed through the native process handle, and an uncertain termination never
triggers an unsandboxed retry.

## Integration

Reference this project only in the Windows-specific host composition. Use
`new WindowsMxcSandbox(enableNativeBackend: true, acknowledgeRequiredSdkTelemetry: true)`
as the ILocalSandbox **only after operator authorization and actual native
qualification**. The default instance is disabled; the common LocalSandbox
continues to fail closed on Windows unless this backend is registered.
MXC's Required host telemetry is independent of the compatibility
`TelemetryConfig.Enabled = false` preference. The workload's network denial
must not be confused with the native SDK's diagnostics. Do not silently enable
the adapter for an operator who has not acknowledged that limitation.

## Windows file capture and revisioned import

Inject WindowsWorkspaceFileAccess into the shared WorkspaceFileBroker alongside
the authorized WindowsMxcSandbox. The provider implements the common
IWorkspaceFileAccess/IWorkspaceRoot contract; Linux remains the default
provider on its own platform. Windows files are now captured only after MXC
reports successful command exit and its process handle is disposed.

Only local fixed NTFS drives are accepted by the initial native provider.
It opens the drive root and then the approved path one validated component
at a time using NtCreateFile relative to a held directory handle. Intermediate
handles are retained without delete sharing; each open requests final-component
reparse-point handling, rejects returned reparse/offline/recall objects and
checks the normalized canonical component name. The provider requests
OBJ_DONT_REPARSE as an extra protection, and does not rely on that flag alone:
one component per request plus an inspected, retained directory handle limits
intermediate reparse traversal. If the flags or filesystem are unsupported
the operation fails, without a string-path fallback. Conventional short aliases
(with tildes) and nonmatching canonical names are refused.

Regular files are opened sharing read only, checked with
GetFileInformationByHandleEx (file ID, volume serial, size, link count,
change/last-write time and attributes), and rejected for multiple hard links,
a different volume, non-regular objects or excessive size. The same handle
is read and rechecked, and the original relative name and root are resolved
again before returning bytes. Contention during capture may refuse a file
rather than return partial or stale bytes.

The common broker checks Windows file identities and SHA-256 revisions before
and after execution, and returns reviewable create/replace/delete proposals.
Artifacts must be explicitly requested; any unsafe or oversized artifact
invalidates the entire capture. Input/output names are compared
case-insensitively. A real project write still requires an atomic versioned
writer in the ASP.NET/editor integration, as on Linux. No direct writes
or blind replay are introduced. This is not a guarantee against a malicious
same-user host process, unsupported NTFS features, or external changes after
validation.

Native Windows command execution, directory-relative API behavior and NTFS
reparse/locking semantics have not been tested on a Windows machine; the
cross-platform build only establishes managed compilation. The adapter stays
disabled by default. Revisioned host writer, richer toolchain grants and hard
process/memory/disk quotas remain separate work. No macOS implementation or
tests are included.

## Build

```sh
dotnet build apps/sandbox.windows/YCraSy.Agent.Sandbox.Windows.csproj -c Release
```

References: [Microsoft MXC 1.3.0](https://github.com/microsoft/mxc/tree/v1.3.0),
[Microsoft Learn quickstart](https://learn.microsoft.com/windows/apps/develop/mxc/quickstart),
[ProcessContainer filesystem](https://github.com/microsoft/mxc/blob/v1.3.0/docs/backends/process-container/filesystem.md)
and [network policy](https://github.com/microsoft/mxc/blob/v1.3.0/docs/backends/process-container/networking.md).
