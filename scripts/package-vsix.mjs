import { spawnSync } from "node:child_process";
import { readFileSync } from "node:fs";
import { createRequire } from "node:module";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { packageReleaseChannel } from "./release-mode.mjs";

const root = fileURLToPath(new URL("..", import.meta.url));
const manifest = JSON.parse(readFileSync(join(root, "package.json"), "utf8"));
const channel = packageReleaseChannel(manifest);
const require = createRequire(import.meta.url);
const cli = join(dirname(require.resolve("@vscode/vsce/package.json")), "vsce");
const args = [cli, "package", "--no-dependencies", "--out", "artifacts"];
if (channel === "pre-release") {
  args.push("--pre-release");
}

const result = spawnSync(process.execPath, args, { cwd: root, stdio: "inherit" });
if (result.error) {
  throw result.error;
}
process.exitCode = result.status ?? 1;
