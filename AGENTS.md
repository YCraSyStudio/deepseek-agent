# AGENTS.md

These instructions apply to the DeepSeek Agent repository. Start with `git status --short --branch`, read the relevant tests and docs, and keep the change scoped to the task. Reply in the user's language; write commit titles and code identifiers in English.

## Project overview

DeepSeek Agent is a VS Code extension written in TypeScript with a React/Vite webview. The documentation site uses Astro.

- `src/extension/` handles activation and wiring; `src/vscode/` contains VS Code adapters and webview host handlers.
- `src/application/` contains use cases and ports; `src/domain/` holds domain logic. Keep Node, VS Code, and React out of these layers.
- `src/infrastructure/` holds provider, tool, and persistence implementations. `src/contracts/` holds shared contracts; `src/ui/` contains the webview and must not import host implementations. Use `src/test/architecture/LayerBoundaries.test.ts` to check allowed dependencies.
- Keep regressions in `src/test/`. Edit documentation site source in `web-doc/`; keep English and Spanish pages in sync when both exist. Manual QA guides live in `docs/qa/`.

## Setup and development

Prefer the latest Node.js LTS for local validation. Record the Node.js and npm versions tested. To reproduce CI, use its Node.js version (currently 24) and the npm version pinned in `package.json`. Install dependencies with `npm ci`. Do not run `npm update` or change the lockfile unless dependencies are part of the task. Use VS Code's Extension Development Host (F5) for manual testing. `npm run build` builds the extension and webview; `npm run build --workspace web-doc` builds the documentation site.

## Validation

- For behavior changes, add or update a regression test. Follow [`test-deepseek-agent`](.agents/skills/test-deepseek-agent/SKILL.md) for focused tests, host integration and VSIX checks.
- Run `npm run compile`, `npm run lint` and `npm run format:check` for extension changes. Run `npm run audit:dead-code` for import, entry point or packaging changes and `npm test` before declaring broad changes ready.
- For site edits, run `npm run build --workspace web-doc`. For instructions alone, check links and `git diff --check`. Inspect untracked files separately.
- Isolate tests from real chat history, settings, and credentials. Use a fresh temporary directory per test where appropriate. Tests that use `DEEPSEEK_AGENT_USER_DATA_DIR` must set `NODE_ENV=test`, shut down in-flight work before cleanup, remove only their own temporary directory, and restore the previous environment in teardown. Never clean test fixtures by deleting from a real profile.

## Conventions

- Use the existing TypeScript patterns and let EditorConfig, Prettier, and ESLint determine formatting. Avoid unrelated formatting and new dependencies when existing code will do.
- Preserve bytes, encoding, and line endings when editing user files unless the task explicitly changes them. Test relevant edge cases such as mixed LF/CRLF, final newlines, and unsaved buffers.
- Use concise, English, imperative commit subjects in the form `type: description` (or `type(scope): description` when a scope helps). Use `fix`, `feat`, `refactor`, `test`, `docs`, `ci`, `build`, or `chore` as appropriate. Examples: `fix: preserve final newlines in apply_patch` and `test: isolate chat history fixtures`.
- Keep Git history linear. For integration work, prefer a fast-forward or a single squash commit for a coherent set of changes; don't create merge commits by default. Keep other work out of the commit.
- For issues, use the matching template in `.github/ISSUE_TEMPLATE/`: `[BUG]` or `[FEAT]`, with Context, Objective, and To-Do List. For bugs, include reproducible steps and expected vs. actual behavior. Do not mark an issue done until the agreed validation passes.

## Branches and releases

- `develop` is the integration and VS Code Marketplace pre-release branch. `main` is stable production. Fix and validate on `develop` unless directed otherwise. Keep `feat/mobile-ide-mvp` separate from current stabilization until its release is explicitly in scope.
- Under `.github/workflows/production-gates.yml`, normal pushes and pull requests validate but do not publish. Publishing requires an explicit `workflow_dispatch` with `release_channel=pre-release` on `develop` (odd minor, `preview: true`) or `release_channel=stable` on `main` (even minor, `preview: false`). `release_channel=ci` never publishes. Follow the workflow and release checks, not the commit title, to determine the channel.

## Boundaries

- Preserve unrelated edits and inspect the final diff. Do not commit unrelated files, secrets, private chat logs, or machine-specific paths.
- Do not edit generated `dist/`, `artifacts/`, or the built site under `docs/` by hand. Rebuild from source and keep any generated updates separate unless the task requires them. This file is excluded from the VSIX.
- Do not push, rewrite published history, delete branches or tags, change issue state, or publish releases without explicit authorization for that operation.
- On handoff, state what changed, how it was verified, and what remains pending.
