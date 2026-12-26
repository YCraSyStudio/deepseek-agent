import * as assert from "assert";
import { createHash } from "crypto";
import * as path from "path";
import {
  applyPatchHandler,
  applyPatchHandlerForced,
} from "@/infrastructure/tools/builtins/fileSystem/ApplyPatch";
import {
  setToolWorkspaceHost,
  type ToolWorkspaceEntryType,
  type ToolWorkspaceHost,
  type ToolWorkspaceStat,
} from "@/infrastructure/tools/ToolWorkspace";

suite("apply_patch tool", () => {
  const workspaceRoot = path.resolve("/tmp/deepseek-agent-apply-patch");

  test("rejects a target EOF marker before unchanged trailing lines", async () => {
    const files = new Map([["note", "A\nB\n"]]);
    setToolWorkspaceHost(createMemoryWorkspaceHost(workspaceRoot, files));
    const diff = "@@ -1 +1 @@\n-A\n+X\n\\ No newline at end of file";
    assert.match(await applyPatchHandlerForced({ path: "note", diff }), /does not match EOF/);
    assert.strictEqual(files.get("note"), "A\nB\n");
  });

  test("applies a terminated patch and respects side-specific EOF markers", async () => {
    const marker = "\\ No newline at end of file";
    for (const [before, body, after] of [
      ["A\n", "-A\n+X\n", "X\n"],
      ["A\n", "-A\n+X\n" + marker, "X"],
      ["A", "-A\n" + marker + "\n+X", "X\n"],
    ]) {
      const files = new Map([["note", before]]);
      setToolWorkspaceHost(createMemoryWorkspaceHost(workspaceRoot, files));
      const result = await applyPatchHandlerForced({ path: "note", diff: "@@ -1 +1 @@\n" + body });
      assert.strictEqual(JSON.parse(result).type, "filePatch");
      assert.strictEqual(files.get("note"), after);
    }
  });

  test("terminates insertions into an empty file unless the destination opts out", async () => {
    const marker = "\\ No newline at end of file";
    for (const [count, body] of [
      [1, "+Y"],
      [2, "+Y\n+Z"],
    ] as const) {
      for (const explicitEof of [false, true]) {
        const files = new Map([["note", ""]]);
        setToolWorkspaceHost(createMemoryWorkspaceHost(workspaceRoot, files));
        const diff = "@@ -0,0 +1," + count + " @@\n" + body + "\n" + (explicitEof ? marker : "");
        const result = JSON.parse(await applyPatchHandlerForced({ path: "note", diff }));
        const expected = (count === 1 ? "Y" : "Y\nZ") + (explicitEof ? "" : "\n");
        assert.strictEqual(files.get("note"), expected);
        assert.match(result.diff, /@@ -0,0 /);
        files.set("note", "");
        await applyPatchHandlerForced({ path: "note", diff: result.diff });
        assert.strictEqual(files.get("note"), expected);
      }
    }
  });

  test("emits accurate diff counts and EOF markers when removing or restoring the final LF", async () => {
    const marker = "\\ No newline at end of file";
    for (const [before, body, after] of [
      ["A\nB\n", "-B\n+X\n" + marker, "A\nX"],
      ["A\nX", "-X\n" + marker + "\n+X", "A\nX\n"],
    ]) {
      const files = new Map([["note", before]]);
      setToolWorkspaceHost(createMemoryWorkspaceHost(workspaceRoot, files));
      const result = JSON.parse(
        await applyPatchHandlerForced({ path: "note", diff: "@@ -2 +2 @@\n" + body }),
      );
      assert.strictEqual(files.get("note"), after);
      assert.deepStrictEqual(result.diffStats, { additions: 1, deletions: 1 });
      assert.ok(result.diff.endsWith(body));
      files.set("note", before);
      await applyPatchHandlerForced({ path: "note", diff: result.diff });
      assert.strictEqual(files.get("note"), after);
    }
  });

  for (const [position, expected] of [
    [0, "X\nA\nB\n"],
    [1, "A\nX\nB\n"],
    [2, "A\nB\nX\n"],
  ] as const) {
    test(`inserts after ${position} source lines`, async () => {
      const files = new Map([["note", "A\nB\n"]]);
      setToolWorkspaceHost(createMemoryWorkspaceHost(workspaceRoot, files));
      const args = { path: "note", diff: `@@ -${position},0 +${position + 1} @@\n+X` };
      assert.strictEqual(JSON.parse(await applyPatchHandler(args)).requiresConfirmation, true);
      assert.strictEqual(files.get("note"), "A\nB\n");
      assert.strictEqual(JSON.parse(await applyPatchHandlerForced(args)).type, "filePatch");
      assert.strictEqual(files.get("note"), expected);
    });
  }

  for (const [header, expectedCounts] of [
    ["@@ -2,2 +2 @@", "old=2, new=1"],
    ["@@ -2 +2,2 @@", "old=1, new=2"],
    ["@@ -2,2 +2,2 @@", "old=2, new=2"],
  ] as const) {
    test(`rejects the whole patch when the final hunk is incomplete: ${header}`, async () => {
      const before = "A\r\nB\r\nC\r\n";
      const files = new Map([["note", before]]);
      const previews: string[] = [];
      setToolWorkspaceHost(createMemoryWorkspaceHost(workspaceRoot, files, previews));
      const args = {
        path: "note",
        diff: ["@@ -1 +1 @@", "-A", "+X", header, "-B", "+Y"].join("\n"),
      };
      const preview = await applyPatchHandler(args);
      const result = await applyPatchHandlerForced(args);
      assert.strictEqual(files.get("note"), before);
      assert.deepStrictEqual(previews, []);
      for (const error of [preview, result]) {
        assert.match(error, /hunk line count mismatch.*hunk 2/);
        assert.ok(error.includes(`expected ${expectedCounts}`));
        assert.match(error, /got old=1, new=1/);
      }
    });
  }

  test("previews before confirmation and applies only in forced handler", async () => {
    const files = new Map<string, string>([["README.md", "alpha\nbeta\n"]]);
    const previews: string[] = [];
    setToolWorkspaceHost(createMemoryWorkspaceHost(workspaceRoot, files, previews));

    const diff = [
      "--- a/README.md",
      "+++ b/README.md",
      "@@ -1,2 +1,2 @@",
      "-alpha",
      "+gamma",
      " beta",
    ].join("\n");

    const confirmation = await applyPatchHandler({
      path: "README.md",
      diff,
      expectedBeforeHash: hashText("alpha\nbeta\n"),
    });
    const parsed = JSON.parse(confirmation) as { requiresConfirmation: boolean; filePath: string };

    assert.strictEqual(parsed.requiresConfirmation, true);
    assert.strictEqual(parsed.filePath, "README.md");
    assert.deepStrictEqual(previews, ["README.md:gamma\nbeta\n"]);
    assert.strictEqual(files.get("README.md"), "alpha\nbeta\n");

    const applied = await applyPatchHandlerForced({
      path: "README.md",
      diff,
      expectedBeforeHash: hashText("alpha\nbeta\n"),
    });
    const appliedParsed = JSON.parse(applied) as {
      type: string;
      beforeHash: string;
      afterHash: string;
    };

    assert.strictEqual(appliedParsed.type, "filePatch");
    assert.strictEqual(appliedParsed.beforeHash, hashText("alpha\nbeta\n"));
    assert.strictEqual(appliedParsed.afterHash, hashText("gamma\nbeta\n"));
    assert.strictEqual(files.get("README.md"), "gamma\nbeta\n");
  });

  test("rejects stale expectedBeforeHash", async () => {
    const files = new Map<string, string>([["README.md", "changed\n"]]);
    setToolWorkspaceHost(createMemoryWorkspaceHost(workspaceRoot, files));

    const result = await applyPatchHandlerForced({
      path: "README.md",
      diff: ["--- a/README.md", "+++ b/README.md", "@@ -1,1 +1,1 @@", "-changed", "+next"].join(
        "\n",
      ),
      expectedBeforeHash: hashText("old\n"),
    });

    assert.match(result, /file changed since it was read/);
    assert.strictEqual(files.get("README.md"), "changed\n");
  });

  test("rejects mismatched patch context", async () => {
    const files = new Map<string, string>([["README.md", "alpha\n"]]);
    setToolWorkspaceHost(createMemoryWorkspaceHost(workspaceRoot, files));

    const result = await applyPatchHandlerForced({
      path: "README.md",
      diff: ["--- a/README.md", "+++ b/README.md", "@@ -1,1 +1,1 @@", "-missing", "+next"].join(
        "\n",
      ),
    });

    assert.match(result, /context mismatch/);
    assert.strictEqual(files.get("README.md"), "alpha\n");
  });

  test("applies an LF patch to a CRLF file without changing unrelated endings", async () => {
    const before = "alpha\r\nbeta\r\ngamma\r\n";
    const files = new Map<string, string>([["README.md", before]]);
    setToolWorkspaceHost(createMemoryWorkspaceHost(workspaceRoot, files));

    const result = await applyPatchHandlerForced({
      path: "README.md",
      diff: [
        "--- a/README.md",
        "+++ b/README.md",
        "@@ -1,3 +1,3 @@",
        " alpha",
        "-beta",
        "+changed",
        " gamma",
      ].join("\n"),
      expectedBeforeHash: hashText(before),
    });

    assert.strictEqual(JSON.parse(result).type, "filePatch");
    assert.strictEqual(files.get("README.md"), "alpha\r\nchanged\r\ngamma\r\n");
  });

  test("preserves mixed endings on unchanged lines", async () => {
    const before = "alpha\r\nbeta\ngamma\r\n";
    const files = new Map<string, string>([["README.md", before]]);
    setToolWorkspaceHost(createMemoryWorkspaceHost(workspaceRoot, files));

    await applyPatchHandlerForced({
      path: "README.md",
      diff: ["@@ -2,1 +2,1 @@", "-beta", "+changed"].join("\n"),
    });

    assert.strictEqual(files.get("README.md"), "alpha\r\nchanged\r\ngamma\r\n");
  });

  test("rejects missing and mistyped parameters before reading the file", async () => {
    const files = new Map<string, string>([["README.md", "alpha\n"]]);
    setToolWorkspaceHost(createMemoryWorkspaceHost(workspaceRoot, files));

    assert.strictEqual(await applyPatchHandler({}), "Error: path parameter is required");
    assert.strictEqual(
      await applyPatchHandlerForced({ path: "  ", diff: "@@ -1,1 +1,1 @@" }),
      "Error: path parameter is required",
    );
    assert.strictEqual(
      await applyPatchHandler({ path: "README.md" }),
      "Error: diff parameter is required",
    );
    assert.strictEqual(
      await applyPatchHandlerForced({
        path: "README.md",
        diff: "@@ -1,1 +1,1 @@",
        expectedBeforeHash: 4,
      }),
      "Error: expectedBeforeHash must be a string when provided",
    );
  });

  test("reports unparseable, overlapping and empty hunk patches", async () => {
    const files = new Map<string, string>([["README.md", "alpha\nbeta\n"]]);
    setToolWorkspaceHost(createMemoryWorkspaceHost(workspaceRoot, files));

    assert.match(
      await applyPatchHandler({ path: "README.md", diff: "not a diff" }),
      /invalid unified diff/,
    );
    assert.match(
      await applyPatchHandler({
        path: "README.md",
        diff: ["--- a/README.md", "+++ b/README.md"].join("\n"),
      }),
      /does not contain any hunks/,
    );
    assert.match(
      await applyPatchHandlerForced({
        path: "README.md",
        diff: ["@@ -2,1 +2,1 @@", "-beta", "+changed", "@@ -1,1 +1,1 @@", "-alpha", "+first"].join(
          "\n",
        ),
      }),
      /overlapping hunk/,
    );
    assert.match(
      await applyPatchHandlerForced({
        path: "README.md",
        diff: ["@@ -1,1 +1,1 @@", "-alpha", "+first", "", ""].join("\n"),
      }),
      /invalid empty hunk line/,
    );
  });

  test("accepts the no-newline marker and skips unchanged context", async () => {
    const files = new Map<string, string>([["README.md", "alpha"]]);
    setToolWorkspaceHost(createMemoryWorkspaceHost(workspaceRoot, files));

    const result = await applyPatchHandlerForced({
      path: "README.md",
      diff: [
        "@@ -1,1 +1,1 @@",
        "-alpha",
        "\\ No newline at end of file",
        "+beta",
        "\\ No newline at end of file",
      ].join("\n"),
    });

    assert.strictEqual(JSON.parse(result).type, "filePatch");
    assert.strictEqual(files.get("README.md"), "beta");
  });

  test("rejects a Latin-1 file before preview or write even when the changed line is ASCII", async () => {
    let bytes = Buffer.from("café\nA\n", "latin1");
    const original = Buffer.from(bytes);
    const previews: string[] = [];
    const host = createMemoryWorkspaceHost(
      workspaceRoot,
      new Map([["note", "café\nA\n"]]),
      previews,
    );
    host.readFile = async () => bytes;
    host.writeFile = async (_path, content) => {
      bytes = Buffer.from(content);
    };
    setToolWorkspaceHost(host);
    const args = { path: "note", diff: "@@ -2 +2 @@\n-A\n+X" };
    assert.match(await applyPatchHandler(args), /only UTF-8 text is supported/);
    assert.match(await applyPatchHandlerForced(args), /only UTF-8 text is supported/);
    assert.deepStrictEqual(previews, []);
    assert.deepStrictEqual(bytes, original);

    bytes = Buffer.from("café\nA\n");
    assert.strictEqual(JSON.parse(await applyPatchHandlerForced(args)).type, "filePatch");
    assert.deepStrictEqual(bytes, Buffer.from("café\nX\n"));
  });

  test("rejects binary and oversized files", async () => {
    const files = new Map<string, string>([["README.md", "\u0000alpha"]]);
    setToolWorkspaceHost(createMemoryWorkspaceHost(workspaceRoot, files));
    assert.match(
      await applyPatchHandler({ path: "README.md", diff: "@@ -1,1 +1,1 @@\n-alpha" }),
      /binary files are not supported/,
    );

    const large = createMemoryWorkspaceHost(
      workspaceRoot,
      new Map<string, string>([["README.md", "alpha\n"]]),
    );
    large.stat = async () => ({ type: "file", size: 17 * 1024 * 1024 });
    setToolWorkspaceHost(large);
    assert.match(
      await applyPatchHandler({ path: "README.md", diff: "@@ -1,1 +1,1 @@\n-alpha" }),
      /larger than 16 MiB are not supported/,
    );
  });

  test("returns diff preparation and write failures without claiming success", async () => {
    const files = new Map<string, string>([["README.md", "alpha\n"]]);
    const host = createMemoryWorkspaceHost(workspaceRoot, files);
    host.prepareFileDiff = async () => {
      throw new Error("preview unavailable");
    };
    setToolWorkspaceHost(host);

    const confirmation = JSON.parse(
      await applyPatchHandler({ path: "README.md", diff: "@@ -1,1 +1,1 @@\n-alpha\n+beta" }),
    ) as { requiresConfirmation: boolean };
    assert.strictEqual(confirmation.requiresConfirmation, true);

    host.writeFile = async () => {
      throw new Error("disk full");
    };
    const failure = await applyPatchHandlerForced({
      path: "README.md",
      diff: "@@ -1,1 +1,1 @@\n-alpha\n+beta",
    });
    assert.match(failure, /Error applying patch to 'README.md': disk full/);
  });
});

function hashText(content: string): string {
  return createHash("sha256").update(content, "utf-8").digest("hex");
}

function createMemoryWorkspaceHost(
  workspaceRoot: string,
  files: Map<string, string>,
  previews: string[] = [],
): ToolWorkspaceHost {
  return {
    getRootPath: () => workspaceRoot,
    readFile: async (filePath: string) => {
      const content = files.get(filePath);
      if (content === undefined) {
        throw Object.assign(new Error("EntryNotFound"), { code: "EntryNotFound" });
      }
      return Buffer.from(content, "utf-8");
    },
    writeFile: async (filePath: string, content: Uint8Array) => {
      files.set(filePath, Buffer.from(content).toString("utf-8"));
    },
    stat: async (filePath: string): Promise<ToolWorkspaceStat> => {
      const content = files.get(filePath);
      if (content === undefined) {
        throw Object.assign(new Error("EntryNotFound"), { code: "EntryNotFound" });
      }
      return { type: "file", size: Buffer.byteLength(content, "utf-8") };
    },
    createParentDirectory: async () => {},
    readDirectory: async (): Promise<Array<[string, ToolWorkspaceEntryType]>> => [],
    prepareFileDiff: async (filePath: string, _before: string, after: string) => {
      previews.push(`${filePath}:${after}`);
    },
  };
}
