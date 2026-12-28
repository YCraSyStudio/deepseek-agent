# YCraSy Agent Persistent

Independent .NET 10 library for the Persistent (formerly Goal) mode, based on the behavior of
`feat/goal-mode` (#99). No ASP.NET, editor, model-provider or third-party package dependency.
This is the engine and its local state store, not yet a registered ASP.NET service or a VS Code
feature. The host owns authentication, tool execution, the chat/history, and the worker lifecycle.

## Integration

1. Authenticate the user and obtain a `PersistentScope` from the host's actual user, workspace and
   conversation IDs. Only parse the **current explicit user submission** with
   `PersistentObjective.Parse` (e.g. `/persistent Fix the build :: dotnet build` or legacy `/goal`).
   Alternatively the UI supplies the explicit objective and exact verification command; neither a
   historical message nor tool output can start, stop, resume or expand a goal's authority.
2. Provide `IPersistentHost` and `IPersistentStore`. `JsonPersistentStore` is the single-machine
   implementation; use a private host-owned directory inaccessible to sandboxed commands, outside
   the project and any history scanner; restrict its ACL on Windows. Do not expose this port or
   the state file to the model. `StartAsync` creates an explicit goal; existing open goals must be
   completed or cancelled/reconciled before they can be replaced.
3. Run `RunUntilPausedAsync(scope, goalId, workerToken)` in a service-owned worker independent of
   WebSocket/editor connections, or schedule `AdvanceAsync` per logical turn. There is a durable
   revision/attempt fence so simultaneous drivers cannot execute the same attempt. An active
   claim is returned without dispatching another turn. No host automatically retries or starts
   on reconnection. There is a 500 ms cancellation-aware delay between productive turns.
4. In `ExecuteTurnAsync`, call `EnsureCanContinueAsync` before **every** tool operation, and
   `ReserveRequestAsync` before **each** model request, including progress reviews, compaction,
   retries and auxiliary requests; apply the returned output limit. The supplied token is tied to
   the worker and any requested stop. The host must enforce permissions, current workspace
   revision, and sandbox/terminal cancellation independently. It must not issue unreserved
   provider requests, use background/keep-alive terminals, or execute a tool after a failed
   checkpoint. An authorization revision must change on trust/permission/scope changes.
5. Return the result with canonical lowercase SHA-256 fingerprints of real tool observations
   (exclude IDs, timestamps, incidental output changes); do not treat model prose as evidence.
   Each continuation needs fresh evidence and a concrete, medium/high-confidence next action.
   Return `OperationsSettled` only once all operations have reached a known terminal state;
   if cancellation/connection loss leaves an unknown mutation, report uncertainty. Unknown
   attempt outcomes are not replayed. A `ProviderUnavailable`/denied/blocked outcome pauses,
   rather than spending on repeated requests or granting itself more access.
6. Only the terminal adapter can construct `PersistentVerification`. It must be bound to the
   current goal and attempt, the exact user-approved command, the authorization revision, and
   current workspace revision. The check must execute in the default workspace directory,
   foreground, as the last operation, with a confirmed termination and exit code 0. No timeout,
   cancellation, signal or unverifiable result may finish the goal. The adapter must reject
   stale results and verify that the check and its dependencies were not weakened by edits.
   A model/review claiming success without this evidence merely pauses. Exit 0 verifies the
   agreed command, not correctness of an arbitrary natural-language objective.
7. Pause/cancel from authenticated UI with `RequestStopAsync`, targeting the goal ID. When an
   operation is still in flight the state is `PauseRequested`/`CancelRequested`, not terminal.
   The in-process worker token is cancelled; another process must check the durable stop or be
   signalled by the host. A late successful result cannot override a recorded stop. Read the
   durable state for UI status. An explicit `ResumeAsync` requires the current state revision and
   valid authorization. Budgets, rounds and failure history are not reset by resume.

## Limits and failure recovery

Default: 500,000 conservatively reserved input/output tokens, output cap 8,192 (never raises the
provider/configured cap), 256 logical rounds, and pause after three equivalent failed checks.
Before every request add estimated input + output cap to the maximum of prior reservations and
reported aggregate usage. Report aggregate actual usage at the next reservation and in the turn
result; reservations are intentionally not refunded when usage is missing or a call is interrupted.
Token estimates are not exact billing, and a provider can report usage above the reservation.
The host must account for all paid calls and enforce the provider cap; this library never buys
credits or adjusts provider/model permissions. No new tool evidence pauses a logical turn even
before reaching the round limit. The existing per-tool-cycle limits remain the host's responsibility.

A claimed attempt is written **before** dispatch. If the process crashes, it stays claimed; the host
must independently establish that the previous worker and its commands have stopped before calling
`RecoverInterruptedAsync` with its exact attempt ID. The resulting paused/cancelled goal requires
reconciliation of actual file/editor/provider effects, followed by an explicit acknowledgement of
that exact revision. Do not use timeout alone as proof that an external operation stopped. Resume
only after reconciliation, never rerun an ambiguous write. A completed or cancelled goal can be
replaced by a new explicit goal; historic conversation records remain the responsibility of the core.

The local JSON store uses per-scope hashed filenames, exclusive cooperating-process lock files,
checked revisions, bounded state, a flushed temporary file and same-directory atomic replacement.
Invalid/corrupt state fails closed; it is not silently discarded. It is not a distributed database
or protection against a hostile process with the host's filesystem access. Atomic replacement
protects ordinary process crashes; directory durability across sudden power loss depends on the
filesystem. The host must use its own transactional durable store where stricter guarantees or a
multi-machine scheduler are required. The host retains responsibility for privacy, retention and
removal of state alongside conversation deletion; no raw tool results or provider secrets are
stored, but the explicit objective and verification command can contain sensitive text.

## Validation

`dotnet build apps/persistent/YCraSy.Agent.Persistent.csproj -c Release`

The standalone library must be wired into the migrated core and its real tool/provider adapters
before use. Runtime, concurrency/crash recovery, authorization and native cancellation behavior are
not established by compilation alone. No tests added or run in this change.
