# Native sandbox for the ASP.NET core

This is a standalone .NET 10 library, not a feature switch in the production
VS Code extension. It is the first implementation step for issue #66.
It does not depend on ASP.NET or on the legacy TypeScript execution broker.

## First backend

Linux x64 and ARM64 have a Bubblewrap launcher with an ABI-aware classic BPF
seccomp filter. The library verifies the architecture and system executable
requirements, then creates a new mount/user/PID/network/IPC/UTS namespace,
drops capabilities, disables new user namespaces and runs each command once.
The seccomp filter checks the syscall ABI, rejects the x32 ABI, blocks socket
creation and selected privileged interfaces, and denies legacy clone namespace
flags. Normal thread creation can fall back from clone3 to legacy clone.

System executables and selected package-managed libraries are read-only.
The home and temporary directories are private tmpfs mounts. The command does
not inherit host environment variables, credentials, user shell configuration,
agent sockets or host network. There is no unsandboxed fallback. The host must
be non-root, support the required namespaces and Bubblewrap options, and
provide a compatible kernel/architecture. Root-owned system paths and the
Bubblewrap executable are assumed to be trusted installation resources.

A reported capability means the prerequisites can be attempted, not that
isolation has been verified. A completed command must have its child and
exit status reported by Bubblewrap; a nonzero command exit remains a command
result rather than a successful compilation or permission grant.

## Workspace design and migration contract

The inherited TypeScript broker mapped the live writable workspace and
attempted to mask sensitive paths discovered by scanning it before launch.
This leaves race conditions and risks from hard-linked files. This library
does **not** bind the live project. Instead:

1. The trusted core authorizes the operation and produces a bounded snapshot of
   permitted regular-file contents, with workspace-relative paths and optional
   executable mode. The snapshot must be immutable for the duration of a request.
   The core must check source file identity and authorization when reading it:
   path checks alone, symlink-following scans or copying hard-linked secrets
   are not sufficient. No direct source path is accepted by the sandbox.
2. The library creates a fresh private staging directory, writes new regular
   files (not links), rejects protected names and path conflicts, and passes
   only that staging directory to Bubblewrap for writing. The temporary launch
   controls and private status file are outside the mounted workspace.
3. Results contain bounded stdout/stderr and the result code. For a successful
   command, the trusted core can request specific output paths. The library
   opens these underneath the staging directory using Linux openat2 with
   BENEATH, NO_SYMLINKS, NO_MAGICLINKS and NO_XDEV, checks the opened object's
   type/link count/size with statx, and returns bounded bytes or a missing
   marker. There is no weaker open fallback. No returned bytes are applied
   directly to the real project.
4. The core revalidates the live workspace revision, path permissions and
   any required user grants before applying outputs. When it cannot safely
   resolve a conflict, it must leave the live project unchanged.

The core owns conversation/workspace identity, trusted policy decisions,
snapshot construction, content filtering and change import. The public
contract must not be exposed directly as an unauthenticated HTTP endpoint or
model tool; the core must construct requests, limits and capture paths.
Protected-name checks are defense in depth, not a secret detector.

This deliberately trades live workspace mounts for isolated copy-in/copy-out
operations. Build output can be captured without modifying the original.
The initial API cannot discover arbitrary newly created output paths or
persist workspace edits across separate calls; a later session/diff broker
can implement that explicitly. Git metadata is excluded and live Git must
use a separate authorized broker. Toolchain roots outside the package-managed
system paths, dependency caches and network grants are not supported yet.

## Host-side file broker

`WorkspaceFileBroker` now implements secure Linux copy-in and a revision-bound
copy-out proposal. The trusted core constructs the broker for an already
authorized workspace and supplies an explicit list of permitted input and
output paths. It must not expose the broker or its root selection to the model.

- Workspace roots and relative files are opened descriptor-first using
  openat2; symbolic links, magic links and (within the approved workspace)
  mount crossings are rejected. The broker first opens O_PATH and checks
  statx type/link count before reopening regular data via its own live file
  descriptor. It compares device, mount, inode, attributes, size, ctime
  and mtime before/after reading, then resolves the original name again.
  Hard-linked files are refused; missing output paths are permitted but
  existing outputs must also be authorized inputs.
- The broker records SHA-256 and identity for all input/output paths and
  checks the complete set before execution and again afterwards, including
  the root identity. A changed, replaced, rejected or missing input results
  in a conflict, not a partial import. New files are represented explicitly;
  existing files removed inside the sandbox are proposed as deletions.
- A successful sandbox result may produce a WorkspaceImportPlan with the
  edits, expected SHA-256 (or absent-file precondition) for every relevant
  path, and an operation ID. It is bound to the issuing broker and can be
  revalidated with ValidateImportAsync. No background write happens.
- Only a trusted IWorkspaceVersionedWriter may consume the plan through
  ApplyAsync after the core authorizes the reviewed changes. It must check
  the preconditions atomically with the editor or another versioned store
  and apply the batch or return Unavailable/Conflict. A basic File.Move,
  File.WriteAllBytes or pre-check followed by a filesystem write is not
  that guarantee; ordinary POSIX rename is not compare-and-swap. No such
  writer is installed in this standalone library.
- A plan is single-attempt. An exception or interrupted result from the
  writer is Unknown. Reconcile the operation ID with the editor before
  retrying; do not blindly repeat an editing operation.

The default Linux provider requires x64/ARM64 with openat2, statx mount ID
and procfs support. The shared broker also accepts the optional Windows
provider in apps/sandbox.windows; both fail closed if resolution or metadata
is unavailable.
The authorized root must not use symlink components. The caller must enforce
content eligibility and permissions before passing names; name filtering
does not detect every secret. Host processes outside the sandbox remain a
trusted boundary. This does not claim atomic snapshots against a malicious
same-UID host process; the revision checks reject observable changes, and
the separately versioned writer is required to close the apply-time race.

The broker accepts only explicit bounded files (no recursive traversal);
each is capped at 64 MiB with an aggregate input budget of at most 512 MiB.
It does not grant network or mutate the live workspace. Native validation
of both providers and the real client-side versioned writer are
still required before switching the production extension to this path.

## Integration shape

Add a project reference to `YCraSy.Agent.Sandbox.csproj` and register
`ILocalSandbox` with `LocalSandbox` in the trusted core composition root.
Do not enable default execution yet. Adapt the core's existing tool boundary
to authorize the command, create a WorkspaceFileBroker for the approved root,
and call its ExecuteAsync with permitted input/output paths. Review the plan
and use ApplyAsync only through a real versioned writer. Do not retry `Unavailable` with Process.Start or a terminal
outside the broker. Display the backend, result status and diagnostics.
User confirmation and technical isolation remain separate.

## Remaining work

- Linux native validation: namespace enforcement, kernel/seccomp availability,
  toolchain compatibility, blocked access, native ARM64 and WSL2. No native
  command or test suite has been executed in this implementation step.
- Add a long-lived session/diff broker, production versioned editor writer,
  explicit read-only toolchain and dependency-cache grants, and hard process/CPU/RAM/disk
  quotas. The initial limits bound snapshot input, output, captures,
  temp/home size and execution time, not aggregate workspace disk usage or
  all resource exhaustion. Do not activate this as a production boundary yet.
- macOS Seatbelt: deny by default, consider OS-version compatibility and
  process teardown; separate native validation.
- Windows: the optional [MXC backend](../sandbox.windows/README.md) now
  compiles as an independent project. It is not enabled by default and
  still requires native Windows validation; the handle-based Windows file
  provider is compiled but not yet qualified.
  Restricted token + ACL is not a valid alternative without enforcing the
  requested filesystem/network guarantees. Never downgrade silently.
- Unsupported backends currently return `Unavailable` without executing.
- Direct core file tools, network/model calls and Computer Use are separate
  authorized boundaries. This module isolates command execution only.

## Build

```bash
dotnet build apps/sandbox/YCraSy.Agent.Sandbox.csproj -c Release
```

Source reference: the existing YDSA #66 implementation and
[Bubblewrap upstream](https://github.com/containers/bubblewrap). This library
uses installed system Bubblewrap rather than redistributing a binary.
