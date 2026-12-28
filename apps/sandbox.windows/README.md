# Windows MXC backend (initial, execution only)

This optional .NET 10 project implements the existing ILocalSandbox command
contract using the official Microsoft.Mxc.Sdk 1.3.0 V1 API. The common library
does not reference the SDK, so Linux retains its independent Bubblewrap backend
and does not carry MXC binaries. The SDK package includes native runtime assets;
use the appropriate Windows RID when eventually publishing.

## Scope and security posture

The host adapter creates a new private directory with an explicit user/System
ACL; authorized file bytes are materialized as new files (not as links or live
workspace mounts). Names are checked for Windows reserved device names, trailing
space/dot, invalid characters, ADS syntax, and case-insensitive collisions.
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

Initial execution accepts explicit copied inputs and returns only command
diagnostics and exit status; requests for output artifacts are rejected before
launch. A Windows descriptor/reparse-point-safe file broker and artifact
capture, revisioned host writer, richer toolchain grants, and hard process/
memory/disk quotas remain separate tasks. This module has not executed a
single native Windows process during development on Linux. No macOS
implementation or tests are included.

## Build

```sh
dotnet build apps/sandbox.windows/YCraSy.Agent.Sandbox.Windows.csproj -c Release
```

References: [Microsoft MXC 1.3.0](https://github.com/microsoft/mxc/tree/v1.3.0),
[Microsoft Learn quickstart](https://learn.microsoft.com/windows/apps/develop/mxc/quickstart),
[ProcessContainer filesystem](https://github.com/microsoft/mxc/blob/v1.3.0/docs/backends/process-container/filesystem.md)
and [network policy](https://github.com/microsoft/mxc/blob/v1.3.0/docs/backends/process-container/networking.md).
