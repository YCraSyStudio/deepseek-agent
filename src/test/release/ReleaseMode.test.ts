import * as assert from "node:assert";
import { spawnSync } from "node:child_process";
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";

const scriptPath = resolve("scripts/detect-release-mode.mjs");
const pre = { version: "0.1.17", preview: true };
const stable = { version: "0.2.0", preview: false };

suite("release mode detection", () => {
  test("normal pushes, release subjects, tags and PRs never publish", () => {
    for (const [event, ref] of [
      ["push", "refs/heads/develop"],
      ["push", "refs/heads/main"],
      ["push", "refs/tags/v0.1.17"],
      ["pull_request", "refs/pull/42/merge"],
    ] as const) {
      assert.deepStrictEqual(run(event, ref, "pre-release", pre).outputs, {
        release: "false",
        tag: "",
        channel: "pre-release",
      });
    }
  });

  test("publishes an explicitly requested pre-release only from develop", () => {
    assert.deepStrictEqual(
      run("workflow_dispatch", "refs/heads/develop", "pre-release", pre).outputs,
      {
        release: "true",
        tag: "v0.1.17",
        channel: "pre-release",
      },
    );
    assert.match(
      run("workflow_dispatch", "refs/heads/main", "pre-release", pre).stderr,
      /refs\/heads\/develop/,
    );
  });

  test("publishes an explicitly requested stable release only from main", () => {
    assert.deepStrictEqual(
      run("workflow_dispatch", "refs/heads/main", "stable", stable, false).outputs,
      {
        release: "true",
        tag: "v0.2.0",
        channel: "stable",
      },
    );
    assert.match(
      run("workflow_dispatch", "refs/heads/develop", "stable", stable).stderr,
      /refs\/heads\/main/,
    );
    assert.match(
      run("workflow_dispatch", "refs/tags/v0.2.0", "stable", stable).stderr,
      /refs\/heads\/main/,
    );
  });

  test("a manual CI-only run never publishes", () => {
    assert.deepStrictEqual(run("workflow_dispatch", "refs/heads/main", "ci", stable).outputs, {
      release: "false",
      tag: "",
      channel: "stable",
    });
  });

  test("rejects a version, manifest flag, or requested channel that does not match", () => {
    for (const [channel, manifest, expected] of [
      ["pre-release", stable, /belongs to the stable channel/],
      ["pre-release", { ...pre, preview: false }, /preview must be true/],
      ["pre-release", { ...pre, version: "0.1.17-beta" }, /numeric major.minor.patch/],
      ["wrong", pre, /Unknown release channel/],
    ] as const) {
      const result = run("workflow_dispatch", "refs/heads/develop", channel, manifest);
      assert.notStrictEqual(result.status, 0);
      assert.match(result.stderr, expected);
      assert.deepStrictEqual(result.outputs, {});
    }
  });
});

function run(
  event: string,
  ref: string,
  channel: string,
  manifest: { version: string; preview: boolean },
  withOutputFile = true,
) {
  const dir = mkdtempSync(join(tmpdir(), "release-mode-"));
  const packagePath = join(dir, "package.json");
  const outputPath = join(dir, "github-output.txt");
  try {
    writeFileSync(packagePath, JSON.stringify(manifest), "utf8");
    const result = spawnSync(process.execPath, [scriptPath, packagePath], {
      encoding: "utf8",
      env: {
        ...process.env,
        HEAD_COMMIT_MESSAGE: "release: previous convention",
        GITHUB_EVENT_NAME: event,
        GITHUB_REF: ref,
        RELEASE_CHANNEL: channel,
        GITHUB_OUTPUT: withOutputFile ? outputPath : "",
      },
    });
    const text = existsSync(outputPath) ? readFileSync(outputPath, "utf8") : result.stdout;
    const outputs = Object.fromEntries(
      text
        .split(/\r?\n/)
        .filter((line) => /^(release|tag|channel)=/.test(line))
        .map((line) => line.split("=")),
    );
    return { status: result.status, stderr: result.stderr, outputs };
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
}
