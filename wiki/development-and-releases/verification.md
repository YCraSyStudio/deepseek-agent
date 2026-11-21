[Back](2.INDEX.MD)

# Verification

## Before closing code changes

Run:

```bash
npm run compile
npm run lint
npm run build
npm run test:unit
npm run test:integration
git diff --check
```

`npm run lint` enforces a cyclomatic complexity limit of 15. Existing violations are recorded in `eslint-suppressions.json`; do not add new entries, and prune the baseline when refactoring removes a violation.

## Dependency updates

Use Node 26 LTS locally. npm 12.2.1 is pinned in package.json and installed explicitly in CI; the workflow currently uses Node 24. Run `npm ci` at the repository root to install both the extension and the `web-doc` workspace from the single package-lock.json. Update this lockfile with `npm install` when changing dependencies. Run `npm audit` from the root to audit the complete workspace.

Keep security overrides in the root package.json: diff 9, serialize-javascript 7.1.4, glob 14.0.6, minimatch 11.0.8 for affected versions (including Mocha 11), MSAL Node 7.1.1 under Azure Identity, and basic-ftp 6.2.6 under get-uri. These patch the legacy Mocha used by @vscode/test-cli and the Entra authentication dependency of VSCE; remove overrides when their upstream ranges include safe versions. Do not force Mocha 12 into test-cli, whose programmatic runner still requires Mocha 11. The extension's unit runner uses Mocha 12 and the integration runner is verified separately in VS Code.

TypeScript stays on 6 because typescript-eslint and Astro do not yet accept 7, and the architecture checks use its JavaScript compiler API. Node types stay on 24; VS Code types are pinned below the extension's minimum supported editor version. Raising either type baseline requires reviewing runtime/editor compatibility.

Only esbuild and @vscode/vsce-sign need npm lifecycle-script approvals here. npm approvals are version-pinned in allowScripts. Review newly requested scripts individually rather than enabling all scripts. VSCE 4 removes the old keytar/prebuild-install chain.

## Maintaining the test suite

Keep tests for observable behavior, regressions, public contracts and failure handling. Protect security decisions, workspace boundaries, cancellation, concurrency, persistence and recovery in particular.

Avoid assertions that copy exact prompt wording, descriptions or helper return objects without exercising a decision. Such tests do not demonstrate model behavior and should not prevent editorial changes. Keep behavioral properties such as cache stability, privacy and bounded output instead.

When a rendering or execution test already covers a helper branch, prefer that behavioral test over a duplicate helper-only assertion. Group validation inputs with the same setup in a labeled case table, retaining every error case. Test count is not a coverage target; do not delete unique regressions or merge unrelated scenarios just to lower it.

## Choosing unit or end-to-end

During development, use `npm run test:unit -- --path <feature>` to bundle and run only that feature's unit tests, optionally with `--grep <title>`. Paths are relative to `apps/vscode/src/test`; integration tests have their own runner. Run the full unit and integration suites before release. Review duplicate assertions and mock-heavy tests as features change, identifying the behavior and risk each protects before removal.

The suite is a pyramid, not a replacement exercise:

- **End-to-end flows** (`apps/vscode/src/test/integration`) verify wiring between layers that a mock would hide: message admission, streaming, tool confirmation, workspace mutation, diff review, turn revert, history promotion and cancellation. If several unit tests only assert the order in which collaborators are called, one flow belongs here instead.
- **Unit tests** (`apps/vscode/src/test` outside `integration`) keep what a flow cannot reach cheaply or deterministically: every branch of validation and error mapping, cancellation at each phase, concurrency races, persistence migrations and corruption, security decisions, and any behavior that needs a private D-Bus portal, native desktop capture or GStreamer. Keep those even when a flow covers the happy path.

A new behaviour needs one primary test at the lowest level that can still fail for a real defect, plus a flow assertion only when the wiring itself is the risk. Move a mock-heavy test into a flow when every assertion can be observed through the public entry point; do not duplicate the same scenario at both levels.

The user-data directory is recreated per integration run and the editor is launched with `--disable-workspace-trust`, so flows can mutate real files. Flows create their own fixtures and delete them in `teardown`.

## Web documentation

Run in `web-doc`:

```bash
npm run build
```

## Manual validation

In Extension Development Host:

- open the YCraSy DeepSeek Agent sidebar.
- save API key.
- test connection.
- send a message with streaming.
- send messages in different conversations and verify they can run concurrently up to the configured limit.
- send a second message in the same conversation and verify it remains queued.
- during a generation, verify the single contextual button shows Stop for an empty draft, Guide for content, and Queue while `Ctrl` is held. Verify `Enter` guides before older queued prompts, `Ctrl+Enter` appends to the queue, and `Shift+Enter` inserts a newline.
- cancel conversation A, immediately create conversation B, then deliver late stream, tool, error, and terminal events for A; verify B keeps a new identity and never renders or receives A's work.
- cancel a generation and verify its prompt, partial response, reasoning, and completed tool results remain as one terminal `cancelled` turn; verify completed side effects are not rolled back and repeated or stale Stop requests are harmless.
- switch repeatedly between two concurrent conversations; verify both complete, history shows queued/running/cancelling activity, and snapshots rebuild only the selected chat.
- verify steering records `interrupted` with stop reason `steered`, queues guidance first, injects continuation semantics only for the matching source generation, and does not display the internal interruption warning. Verify stale metadata becomes an ordinary follow-up and explicit Stop remains visibly `cancelled`.
- cancel before run creation and during context, compaction, partial streaming, confirmation, browser work, terminal work, and mutation-lock wait; verify exactly one terminal event and no deferred mutation after cancellation.
- reload or recreate the webview during a run and verify the generation snapshot restores visible state.
- close VS Code with active and queued work, then verify partial output and queued prompts recover on activation.
- use history.
- type `./` in the chat input and select a suggested file or folder; verify folders are inserted without a trailing slash and their contents appear only after typing `/`; verify `../` never opens autocomplete and is rejected if sent manually.
- attach an ordinary file and an image through the same `+` picker; verify signature-based routing, preview, removal, and a maximum of eight images.
- paste JPEG, PNG, GIF, and WebP images with `Ctrl+V`/`Cmd+V`; verify the bounded Base64 IPC value is discarded after upload and never appears in history or provider messages.
- verify image file IDs are sent directly to `deepseek-flash` as `{ type: "file", file_id }` content blocks.
- simulate 404, 410, 429, and generic 5xx responses on the official origin; verify the failure is surfaced without a hidden retry, without dropping the already-sent image references, and without rewriting a custom-origin model name.
- delete a conversation containing images, use Undo, then permanently delete it and verify preview/remote cleanup happens only after the Undo window.
- execute a safe tool.
- confirm or cancel a dangerous tool.
- open a file from preview.
- delete a conversation with active or queued work and verify its run, queue, and checkpoint are removed first.
- run mutating tools from concurrent conversations and verify mutations remain serialized within the same workspace.
- verify the API-key preview appears as the input placeholder on first open.
- verify auto-approve and full-access use the independent DeepSeek reviewer without a local danger analyzer, apply routine/elevated/critical policy correctly, and preserve rejection guidance without losing a generation round.
- verify grouped activity remains compact until expanded.
- verify a turn that edits several files ends with the edited-files summary; verify the per-file line counts, `Show N more files`, and that each row opens the diff for that file, and that `Review` opens every change of the turn.
- create or rewrite a file large enough to truncate the diff stored in the tool result and verify the change still opens completely, both from the summary and from `View change` on the tool call.
- reopen a conversation from history and verify small changes still open, while a change whose recorded diff was truncated reports that it cannot be compared.
- verify “Open file” opens the affected file and a file mutation opens the specific change diff.
- while typing in the chat input, trigger an `edit_file` or `apply_patch` confirmation and verify the inline preview appears without moving focus.
- verify confirmation panels fit narrow sidebars and use the available width in wide views.

## Test layout

Unit tests live under `apps/vscode/src/test` and follow the feature area they verify: `chat/{context,conversation,generation,toolCall}`, `deepseek/{client,completions,files,prompt,provider,streaming,web}`, `tools/{browser,builtins,capture,execution}`, `storage/{conversation,generation,images,instructions,migration,persistence,settings,workspace}`, `webview/{host,ui}`, `security/{approval,commands,credentials,network,redaction}`, and the top-level `architecture`, `domain`, `extension`, `release`, and `usage` suites. Shared harnesses stay next to the suite that owns them (for example `chat/toolCall/execution/executionHarness.ts`); external fixtures remain in `apps/vscode/src/test/fixtures`. The unit runner discovers `.test.ts` files recursively and explicitly excludes `apps/vscode/src/test/integration`; VS Code integration tests use their own build and runner. The `integration` suite drives real flows through production entry points with a scripted provider transport (`integration/support/ChatE2e.ts`): chat streaming, queueing, cancellation, tool confirmation, edit review, turn revert, provider failure and incognito history promotion. Add a flow there when the risk is the wiring, not a branch.

## API validation

Before accepting visual-capture changes, verify a responsive page at 1440×900, 800×600 and 320×480 using the headless capture backend. Check the actual CSS layout and image dimensions, not only the returned PNG size. No visible browser tab/window or VS Code browser debug session should open or receive focus, including on capture failure. The capture must use the requested viewport or fail explicitly. Verify cancellation and a failed navigation terminate the owned browser processes and remove temporary profiles. A missing browser must return an error without launching a visible alternative. Reload the conversation and verify both thumbnails and image-number analysis references survive.

Verify a managed native preview by starting it through `application_session`, capturing in a later sequential tool call while the same PID remains alive, and stopping it afterward. A foreground terminal timeout must not gate the capture. Test early nonzero exit, a preview that exits on stdin EOF, bounded output, repeated status polls, owned descendants, cancellation, chat deletion, turn completion and extension shutdown. Other chat sessions and unrelated processes must remain alive.

Test native capture separately with a running application. On X11/Windows/macOS use an exact window title/PID. On Wayland select that window in the system portal chooser, inspect the actual PNG and verify that the sharing indicator disappears after one frame. Repeat with chooser cancellation, extension cancellation and a closed window; no image should be stored and no sharing session should remain. Verify missing/older portals or unavailable window sources fail without falling back to a monitor. Unit tests exercise negotiation and cancellation against a private D-Bus portal, without accessing the desktop. Compilation and mock portal tests alone are not real visual validation.

For Wayland window cropping, verify a small native window yields its actual pixel dimensions rather than a monitor-sized PNG with padding. Move/resize it and inspect the complete window, including decorations. Synthetic frame tests inject real `GstVideoCropMeta`, encode/decode through GStreamer and compare every output pixel, including legitimate black borders, odd output sizes, zero offsets, missing metadata, monitor captures and invalid rectangles. Never derive the crop rectangle from black-pixel bounds or portal compositor-coordinate sizes.

Review [Official DeepSeek references](../chat-and-models/official-references.md) when changing:

- models.
- chat parameters.
- streaming.
- thinking mode.
- JSON output.
- tool calls.
- vision and Files API references.
- FIM.
- HTTP errors.

## Technical documentation validation

- local Markdown links resolve.
- documented paths and message names match the current source tree.
- related documentation changes ship in the same commit as code changes.

[Back](2.INDEX.MD)
