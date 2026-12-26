---
name: test-deepseek-agent
description: Select and run DeepSeek Agent regression tests and extension checks. Skip for documentation-only edits or release publishing.
---

# Test DeepSeek Agent

Work from the extension root with the toolchain and fixture isolation rules in [AGENTS.md](../../../AGENTS.md). Identify the affected layer and reproduce the behavior with a regression test.

1. Select the matching `.test.ts` file relative to `src/test/`. For example, run `npm run test:unit -- --path webview/host/handlers/ChatHandlerGeneration.test.ts`. Check that the intended suite ran. For dependency changes also select `architecture/LayerBoundaries.test.ts`.
2. Run the static checks and broader tests specified in AGENTS.md. For editor buffers, symbol providers or other native VS Code behavior run `npm run test:integration`. Keep the temporary workspace outside the extension checkout. Isolate fixtures from parent Git ignore rules if you override `TMPDIR`. On Linux, use `xvfb-run -a npm run test:integration` for reliable editor focus. Describe remaining manual checks with steps and expected results in the Extension Development Host.
3. When a local installable package is requested, run `./generate-vsix.sh` or `./generate-vsix.sh --with-tests`. Check the package contents against `.vscodeignore`. For an installed smoke test, run `npm run prepare:integration` followed by `node scripts/test-packaged-vsix.mjs artifacts/*.vsix stable` in Bash with one VSIX in `artifacts/`. Prefix the latter command with `xvfb-run -a` on Linux.

Report failures separately from unavailable checks. Only claim coverage for operating systems actually tested.
