# Goal mode (#99)

## Contract

Send `/goal Fix syntax :: node --check index.js` on one line in a trusted, disposable project. The command after the first space-delimited `::` defines the check. It should cover the full objective. Inspect changes to the check and its dependencies before relying on it. The host can establish the command's exit status. It cannot establish that an arbitrary command captures the user's intent.

- Only the current submitted message opts in. A reference in an attachment, history or tool output cannot start Goal. The composer shows the active objective and check. Other chats keep their own generation controls.
- A logical turn ends when the provider stops answering. A fresh tool observation and a progress review with a specific next action and at least medium confidence are required to continue. The next request receives the earlier results and a bounded checkpoint. Internal guidance grants no permissions and creates no user message in history.
- All turns share one generation, cancellation signal, tool ledger, usage accounting and existing resource limits. There is no independent background queue or fixed number of productive turns. Stop also cancels the 500 ms interval before a continuation. A cancelled or paused run does not restart on reload or on an ordinary reply. Submit another explicit Goal to start again.
- Verification requires the exact foreground terminal command in the default working directory, last in its batch. Only a completed host result with exit code zero and no cancellation, timeout, signal or failed termination confirmation can finish the run. A model's answer, a reviewer's verdict or text from a file cannot verify a goal.
- Missing evidence, a blocked review, refused permission, a change of trust or permission mode, three rounds without fresh evidence, or three matching failed verifications pause the run. The same failure still counts after intervening tool calls. Goal does not request higher limits, grant access, or undo completed changes.
- Goal caps the main response allowance at the smaller of the configured maximum and 8,192 tokens. Before each main request and progress review, the host reserves estimated input plus that allowance against 500,000 cumulative tokens. It uses reported aggregate usage as a floor and stops on saturation. This conservative guard works without provider usage reports. Actual cost can differ because of auxiliary calls, transport retries and token estimation.

## Isolated checks

Use a fresh project containing a minimal `package.json` and an `index.js` with invalid syntax. Use an isolated test profile and the scripted transport in `src/test/integration/support/ChatE2e.ts`. Never use a real API key. Keep the default permission mode. Shut down the handler before removing the fixture.

1. Send the example through the chat composer. Check the pinned objective. Approve a syntax check, return a short assistant answer and script a review recommending a fix. Verify the next request contains the error, authorize the edit, and approve a second syntax check. Expect a single completed generation with a verified exit and no further provider request.
2. Repeat, type an unsent draft and press Stop during the continuation notice. Expect a single cancelled generation, an unchanged draft and no subsequent edit or request. Repeat at both approval prompts and during a running command. Verify a cancelled process cannot write a delayed marker and no approval survives cancellation.
3. Reject the first call of a batch containing an edit. Expect a pause, a cancelled remaining call and unchanged bytes. Return a blocked review after a read and check that the missing input appears in history. A normal follow-up must stay independent.
4. Script a success claim without executing the command, a different command, stale output, repeated errors and an exhausted allowance. None may produce verified status. Inspect the stored tool statuses and confirm the next scheduled response stays unused after a pause.
5. Repeat with two independent syntax errors. Confirm that each diagnostic reaches the next turn, that the last edit and check still require separate approvals when batched, and that only the third command exits successfully. Change permission mode while a confirmation is open and verify the stale approval cannot apply the edit.

## Reproduction and limits

From the repository root, run `node --max-old-space-size=3072 scripts/run-unit-tests.mjs --grep Goal`. The tests use a mocked VS Code boundary and scripted transport, including the mounted React chat, the actual handler, temporary files and local Node checks. The host scenarios in `src/test/integration/support/GoalFlow.ts` are shared with the native integration runner.

On Linux with Node 26.13.1 and npm 12.2.3, `npm run prepare:integration` builds the extension, webview and integration suite. In this restricted environment `npm test` stops at the memory guard self-test because spawning a synchronous child returns `EPERM`. The same child assertions passed when run directly with their 128 MiB heap cap. The direct unit runner retains the 3,072 MiB heap cap and RSS watchdog. Native startup was blocked in Chromium's sandbox host. Native validation of the final revision remains pending. In a supported isolated VS Code test host, repeat the scenarios above and check the sidebar layout, approval focus and cancellation while switching conversations. No live model or paid account is required.

### Local results on 2026-12-24

All 31 Goal tests passed. A separate offline check ran the example `/goal Fix the build :: npm run build` through the mounted chat with a scripted provider. The disposable package's build script ran `node --check index.js`. The two observed exits were 1 before the approved edit and 0 after it. Stop between turns, refusal, and cancellation during a prompt also left the original file intact. The three-turn regression uses two distinct syntax errors and checks exits 1, 1 and 0.

The full direct unit run passed 2,107 tests. The same 45 failures appeared on an isolated archive of `fcb7a6f` (2,076 passed) and on the feature branch. Failures included local socket binding, subprocess checks and Wayland portal fixtures. The 31 new tests account for the difference in passes.

## Compatibility with the local execution proposal (#66)

The inspected tip of `origin/agent/66-local-sandbox-proposal` is `1b5037f`, following the design in `aaad3de`. The branch diverged at `ce7d861`. Compared with `fcb7a6f`, the respective histories contain 10 proposal-only commits and 13 base-only commits. The proposal includes a policy, a local execution broker, Linux Bubblewrap/seccomp, macOS Seatbelt and a Windows MXC backend. Its design fails closed for restricted execution and explicitly bypasses isolation for full access. The branch records Linux probes. Those probes have not been independently reproduced here.

Do not merge the branch wholesale. Its terminal adapter predates today's `VsCodeToolWorkspace.executeCommand` and `ShellExecution.executeShellCommand`. Its other changes include history, images, native packaging and dependency tooling. A command broker alone would leave other capabilities, including direct file access, web tools and capture, outside its boundary.

Port the policy and test fixtures first in a separate change. Audit every launch path behind `ToolWorkspaceHost.executeCommand`, including `executeWorkspaceCommand` fallback, managed application previews and keep-alive terminals. Preserve permission prompts, trust checks, cancellation, timeouts, output bounds and process-tree termination. Fail closed if a required backend is unavailable. Never promote a session to full access to recover from a denial. Before enabling isolation, test filesystem and network restrictions, subprocesses, teardown and packaged VSIX native dependencies on each supported OS. Goal uses the existing execution path. It adds no OS sandbox.
