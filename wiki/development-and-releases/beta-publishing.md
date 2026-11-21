[Back](2.INDEX.MD)

# Release Channels and Publishing

## Versioning policy

The extension follows an alternating stable/pre-release scheme on the minor version line. **Even minor versions are stable; odd minor versions are pre-release (unstable).**

| Line       | Stability                                      | `preview` flag |
|------------|------------------------------------------------|----------------|
| `0.1.x`    | Pre-release (unstable) — current               | `true`         |
| `0.2.x`    | Stable (first stable release)                  | `false`        |
| `0.3.x`    | Pre-release (unstable)                         | `true`         |
| `0.4.x`    | Stable                                         | `false`        |
| `0.5.x`    | Pre-release (unstable)                         | `true`         |
| ...        | Alternates from here on                        |                |

The `0.1.x` line is **not stable**. Bugs found in daily use continue to be fixed and published as incremental patch releases (`0.1.14`, `0.1.15`, `0.1.16`, ...) for as long as needed. We remain on `0.1.x` until no removal-worthy errors remain in daily use.

Once the `0.1.x` work stabilizes, the extension advances to **`0.2.x`** as the first stable release. After that, the next unstable work moves to `0.3.x`, and the pattern repeats (`0.4.x` stable, `0.5.x` pre-release, ...).

Example lifecycle:

```text
0.1.14  Pre-release (incremental fix)
0.1.15  Pre-release (incremental fix)
0.1.16  Pre-release (incremental fix)
   ↓  ready when no daily-use errors remain
0.2.0   Stable
   ↓  next unstable phase
0.3.0   Pre-release
0.3.1   Pre-release (incremental fix)
   ↓  ready when no daily-use errors remain
0.4.0   Stable
```

- `0.1.x` (and every odd-minor) releases may be published as often as needed to address remaining bugs.
- `0.2.x` is the first stable release; it is cut only when daily-use testing no longer surfaces errors, deferred across `0.1.15`, `0.1.16`, ... until then.
- `preview` stays `true` for every odd-minor (`0.1.x`, `0.3.x`, ...) build and is set to `false` at each even-minor stable line (`0.2.x`, `0.4.x`, ...).

Do not use SemVer suffixes such as `-beta.1` or `-preview.1` for Marketplace package versions. The version number determines the channel. The `preview` gallery flag must agree with the channel, and the VSIX carries the Marketplace pre-release marker for odd-minor versions.

## Saved-state compatibility

Pre-release updates may change conversation and storage formats, making chats or state saved by earlier versions unavailable. Copy or export important conversations before updating. Backward compatibility for saved chats becomes a release commitment with the first stable line (`0.2.x`).

## Marketplace metadata

- Publisher name: YCraSy Studio
- Marketplace publisher ID: see the `publisher` field in [package.json](../../package.json).
- Repository: `https://github.com/YCraSyStudio/deepseek-agent`
- License: MIT
- Categories: `AI`, `Chat`
- Main entry: `dist/extension.js`
- Activity bar icon: `apps/vscode/src/assets/DeepSeekIcon.svg`

## Required checks

```mermaid
flowchart TD
    Version["Choose the version and set the preview flag"] --> Code["Compile, lint, build and run tests"]
    Code --> Docs["Build the Astro documentation"]
    Docs --> Package["Package and verify the VSIX"]
    Package --> Validate["Validate the packaged extension"]
    Validate -->|Checks pass| Publish["Follow the publishing steps for the release"]
    Validate -->|Issue found| Fix["Fix the issue"]
    Fix --> Code
```

Run from the repository root:

```bash
npm run compile
npm run lint
npm run build
npm test
```

Run the human documentation build:

```bash
cd web-doc
npm run build
```

The Astro build output is the repository root `docs/` folder. Configure GitHub Pages to serve from the main branch `/docs` folder.

Package the VSIX:

```bash
npm run package:vsix
npm run verify:vsix
```

Do not use the deprecated `vsce` package. Older versions still require explicit `activationEvents`; modern VS Code generates activation events from contribution declarations.

## Marketplace and GitHub publishing

Use **Actions → Production gates → Run workflow** and select both the source branch and the channel:

| Branch | Workflow input | Version | VSIX |
| ------ | -------------- | ------- | ---- |
| `develop` | `pre-release` | Odd minor (for example `0.1.17`) | Real Marketplace pre-release and gallery preview |
| `main` | `stable` | Even minor (for example `0.2.0`) | Normal Marketplace release, not gallery preview |

The default input `ci` never publishes. Ordinary pushes, pull requests, pushed tags and commit subjects starting with `release:` never publish either. An explicit release request checks that branch, version, manifest flag, changelog and any existing Git tag agree.

The packaging script passes `--pre-release` for odd-minor versions. The `preview` flag is gallery metadata, not a substitute for the Marketplace pre-release option. Do not reuse a version previously published to either channel.

Before using either publish option:

1. Put this workflow on the GitHub default branch so the manual dispatch is available.
2. Configure VS Code Marketplace Trusted Publishing (OIDC) for `YCraSyStudio/deepseek-agent` and the workflow file `.github/workflows/production-gates.yml`. Configure the matching GitHub environments `marketplace-pre-release` (only `develop`) and `marketplace-stable` (only `main`); use the branch/environment restrictions and required reviewers available to the repository.
3. Set a new version and matching `preview` in `package.json`, update the lockfile metadata, and add its section to `CHANGELOG.md` before dispatch.
4. Install the candidate VSIX in a clean profile and test an upgrade from the previous Marketplace release.

Publication waits for quality checks, extension-host tests on Linux/macOS/Windows, and the installed-VSIX smoke test. The Marketplace job verifies the checksum and publishes the exact tested VSIX using OIDC. After that succeeds, the GitHub release job publishes the same VSIX and checksum under the tested commit's `vX.Y.Z` tag; only the pre-release channel gets the GitHub prerelease flag. If the GitHub step fails after Marketplace succeeds, rerun only the failed job rather than dispatching a new publication of that version.

## Manual release validation

- Open Extension Development Host.
- Open YCraSy DeepSeek Agent from the Activity Bar.
- Save and test a DeepSeek API key.
- Send a normal chat message.
- Send a prompt that needs a file and select a path through `./` autocomplete.
- Verify tool call confirmation, execution, and result rendering.
- Switch between Chat, History, and Settings while a tool call is pending.
- Queue a second prompt in the same conversation.
- Start another conversation and verify both generations can progress concurrently.
- Use Interrupt and guide and verify the guidance runs before older queued prompts.
- Cancel generation and verify the terminal `cancelled` turn retains the prompt, partial response, reasoning, and completed tool results without rolling back side effects.
- Attach an image and a context file through the same picker, paste an image with `Ctrl+V`/`Cmd+V`, and verify removal and preview rendering.
- Verify DeepSeek V4.1 Flash reads attached file IDs directly.
- Close and reopen VS Code during active and queued work; verify partial output is saved and queued prompts appear as recoverable drafts.
- Open a file from a tool result.
- Verify Settings tooltips and select controls render correctly, and that composer tooltips (attach, model picker, permission mode, send/Stop) stay fully inside the sidebar instead of being clipped at its edges.
- Verify the model/reasoning trigger and the permission select share height, radius and highlight.
- Enable Incognito mode, verify the chat survives in memory without history/checkpoints, then test both explicit save and discard transitions.
- Enable the usage breakdown and verify request/report coverage, reasoning, cache hit/miss, conversation totals, and official V4 cost estimates after a normal and a tool-assisted generation.
- Verify custom API origins do not receive DeepSeek-specific `stream_options` automatically and never show an estimated cost.
- Switch Settings → Usage & cost between USD and CNY and verify the usage popover reprices the reported tokens from DeepSeek's own table for the selected currency.
- Verify `list_workspace` returns the project as one indented tree, includes hidden entries, and summarizes an oversized folder as `...`.
- Open a long conversation and verify only its newest messages mount, that `Show N earlier messages` reveals more without moving the message being read, and that a pending `edit_file` or `apply_patch` preview does not steal focus.
- Click an attached image and verify the viewer fits, zooms, and can be dragged to pan without squashing the image.
- Verify a finished turn ends with the edited-files summary and that `Review` opens every change of the turn.
- Verify DeepSeek web search uses the configured API credential without downloading or starting a local search service.
- Open Diagnostics and verify generation/conversation usage summaries contain counts and phases but no prompt, response, command, or path content.

## Known constraints

- DeepSeek is the only AI provider.
- At most one generation runs per conversation; the global concurrent-generation limit is configurable from 1 to 16.
- Tool execution is workspace-sensitive and should be reviewed before auto approval.
- Webview tooltips come from the shared portalled `TooltipLayer` and mimic VS Code theme variables; native VS Code hover widgets are not reachable from the webview.
- Explorer clipboard URI access is not used; workspace references use path autocomplete or the unified picker. Clipboard image data is supported separately through bounded webview IPC.

## GitHub Pages configuration

The site is prebuilt with Astro, not Jekyll. In [repository Pages settings](https://github.com/YCraSyStudio/deepseek-agent/settings/pages), choose **Deploy from a branch**, branch **main**, folder **/docs**. Keep `docs/.nojekyll` in the published folder. Publishing from the repository root makes Jekyll scan Astro source files and fail while parsing their TypeScript front matter as YAML.

The Production gates workflow builds and checks the Astro documentation before packaging or publishing a release. Pages serves the generated `docs/` files committed to `main`; always include regenerated documentation when changing `web-doc/`.

[Back](2.INDEX.MD)
