import * as assert from "assert";
import * as path from "path";
import { readFileHandler } from "@/infrastructure/tools/builtins/fileSystem/ReadFile";
import {
  setToolWorkspaceHost,
  type ToolWorkspaceEntryType,
  type ToolWorkspaceHost,
} from "@/infrastructure/tools/ToolWorkspace";

const SOURCE = ["one", "two", "three", "four", "five"].join("\n");

interface FilePayload {
  path: string;
  binary: boolean;
  size: number;
  sha256?: string;
  totalLines?: number;
  startLine?: number;
  endLine?: number;
  hasMore?: boolean;
  truncated?: boolean;
  content: string;
}

suite("read file", () => {
  test("reports original binary size for a bounded preview", async () => {
    setToolWorkspaceHost({
      ...createBaseHost(path.resolve("workspace")),
      readFilePreview: async () => ({
        head: Buffer.alloc(64),
        tail: Buffer.alloc(64),
        size: 1048576,
      }),
    });
    const result = parsePayload(await readFileHandler({ path: "file.bin" }));
    assert.strictEqual(result.binary, true);
    assert.strictEqual(result.size, 1048576);
  });

  test("rejects lossy Latin-1 text in complete previews and line ranges", async () => {
    const latin1 = Buffer.from("café\nA\n", "latin1");
    const host: ToolWorkspaceHost = {
      ...createBaseHost(path.resolve("workspace")),
      readFile: async () => latin1,
      readFilePreview: async () => ({ head: latin1, size: latin1.length }),
    };
    setToolWorkspaceHost(host);
    for (const args of [{ path: "note" }, { path: "note", offset: 1 }]) {
      assert.match(await readFileHandler(args), /not valid UTF-8/);
    }

    const utf8 = Buffer.from("café\nA\n");
    host.readFile = async () => utf8;
    host.readFilePreview = async () => ({ head: utf8, size: utf8.length });
    assert.strictEqual(parsePayload(await readFileHandler({ path: "note" })).content, "café\nA\n");
    assert.strictEqual(
      parsePayload(await readFileHandler({ path: "note", offset: 1, limit: 1 })).content,
      "café",
    );
  });

  test("does not mistake a split multibyte character for invalid UTF-8", async () => {
    const left = Buffer.from("head😀");
    const right = Buffer.from("😀tail");
    const host: ToolWorkspaceHost = {
      ...createBaseHost(path.resolve("workspace")),
      readFilePreview: async () => ({
        head: left.subarray(0, -1),
        tail: right.subarray(1),
        size: 900 * 1024,
      }),
    };
    setToolWorkspaceHost(host);
    const result = parsePayload(await readFileHandler({ path: "note" }));
    assert.strictEqual(result.content, "head\n...[middle omitted]...\ntail");
    assert.strictEqual(result.truncated, true);

    host.readFilePreview = async () => ({
      head: Buffer.from([0x61, 0xff, 0x62]),
      size: 900 * 1024,
    });
    assert.match(await readFileHandler({ path: "note" }), /not valid UTF-8/);
  });

  test("does not split an emoji at the text preview or line-range character limit", async () => {
    for (const [limit, args] of [
      [120_000, {}],
      [48 * 1024, { offset: 1 }],
    ] as const) {
      const prefix = "A".repeat(limit - 1);
      createMemoryWorkspace({ note: prefix + "😀Z" });
      const result = parsePayload(await readFileHandler({ path: "note", ...args }));
      assert.strictEqual(result.truncated, true);
      assert.strictEqual(result.content, prefix);
    }
  });

  test("reads the whole file when no range is requested", async () => {
    createMemoryWorkspace({ "src/app.ts": SOURCE });

    const payload = parsePayload(await readFileHandler({ path: "src/app.ts" }));

    assert.strictEqual(payload.content, SOURCE);
    assert.strictEqual(payload.startLine, undefined);
    assert.strictEqual(payload.totalLines, undefined);
    assert.match(payload.sha256 ?? "", /^[a-f0-9]{64}$/);
  });

  test("returns only the requested line range with its bounds and the file hash", async () => {
    createMemoryWorkspace({ "src/app.ts": SOURCE });

    const payload = parsePayload(
      await readFileHandler({ path: "src/app.ts", offset: 2, limit: 2 }),
    );

    assert.strictEqual(payload.content, "two\nthree");
    assert.strictEqual(payload.startLine, 2);
    assert.strictEqual(payload.endLine, 3);
    assert.strictEqual(payload.totalLines, 5);
    assert.strictEqual(payload.hasMore, true);
    assert.strictEqual(payload.truncated, undefined);
    assert.match(payload.sha256 ?? "", /^[a-f0-9]{64}$/);
  });

  test("counts from the first line when only limit is given", async () => {
    createMemoryWorkspace({ "src/app.ts": SOURCE });

    const payload = parsePayload(await readFileHandler({ path: "src/app.ts", limit: 2 }));

    assert.strictEqual(payload.content, "one\ntwo");
    assert.strictEqual(payload.startLine, 1);
    assert.strictEqual(payload.endLine, 2);
  });

  test("reports the end of the file on the last range", async () => {
    createMemoryWorkspace({ "src/app.ts": SOURCE });

    const payload = parsePayload(
      await readFileHandler({ path: "src/app.ts", offset: 4, limit: 10 }),
    );

    assert.strictEqual(payload.content, "four\nfive");
    assert.strictEqual(payload.endLine, 5);
    assert.strictEqual(payload.hasMore, false);
    assert.strictEqual(payload.truncated, undefined);
  });

  test("applies the default line budget when offset omits limit", async () => {
    createMemoryWorkspace({ "src/big.ts": createNumberedSource(700) });

    const payload = parsePayload(await readFileHandler({ path: "src/big.ts", offset: 2 }));

    assert.strictEqual(payload.content.split("\n").length, 600);
    assert.strictEqual(payload.startLine, 2);
    assert.strictEqual(payload.endLine, 601);
    assert.strictEqual(payload.hasMore, true);
    assert.strictEqual(payload.truncated, undefined);
  });

  test("stops at the character budget and flags the shortened range", async () => {
    createMemoryWorkspace({
      "src/wide.txt": Array.from({ length: 6 }, () => "x".repeat(10_000)).join("\n"),
    });

    const payload = parsePayload(
      await readFileHandler({ path: "src/wide.txt", offset: 1, limit: 6 }),
    );

    assert.strictEqual(payload.truncated, true);
    assert.strictEqual(payload.content.split("\n").length, 4);
    assert.strictEqual(payload.endLine, 4);
    assert.ok(payload.content.length <= 48 * 1024);
  });

  test("normalizes CRLF and a byte order mark before counting lines", async () => {
    createMemoryWorkspace({ "src/crlf.ts": "\uFEFFone\r\ntwo\r\nthree" });

    const payload = parsePayload(
      await readFileHandler({ path: "src/crlf.ts", offset: 2, limit: 1 }),
    );

    assert.strictEqual(payload.content, "two");
    assert.strictEqual(payload.totalLines, 3);
  });

  test("rejects a range that leaves the file or an invalid range", async () => {
    createMemoryWorkspace({ "src/app.ts": SOURCE });

    assert.match(
      await readFileHandler({ path: "src/app.ts", offset: 9 }),
      /offset 9 is past the end of 'src\/app\.ts', which has 5 lines/,
    );
    assert.match(
      await readFileHandler({ path: "src/app.ts", offset: 0 }),
      /offset must be a positive integer/,
    );
    assert.match(
      await readFileHandler({ path: "src/app.ts", offset: 1.5 }),
      /offset must be a positive integer/,
    );
    assert.match(
      await readFileHandler({ path: "src/app.ts", limit: 0 }),
      /limit must be a positive integer/,
    );
    assert.match(
      await readFileHandler({ path: "src/app.ts", limit: 601 }),
      /limit must not exceed 600 lines/,
    );
  });

  test("refuses to range read a binary file or an oversized one", async () => {
    createMemoryWorkspace({
      "src/blob.bin": Buffer.from([0x61, 0x00, 0x62]),
      "src/huge.txt": Buffer.from("a\n".repeat(4_600_000)),
    });

    const binary = parsePayload(await readFileHandler({ path: "src/blob.bin", offset: 1 }));
    assert.strictEqual(binary.binary, true);
    assert.strictEqual(binary.content, "");

    assert.match(
      await readFileHandler({ path: "src/huge.txt", offset: 1 }),
      /too large to read as a line range/,
    );
  });

  test("reports unreadable files", async () => {
    createMemoryWorkspace({ "src/app.ts": SOURCE });

    assert.match(
      await readFileHandler({ path: "src/absent.ts", offset: 1 }),
      /^Error reading file 'src\/absent\.ts'/,
    );
  });

  test("requires a path parameter", async () => {
    createMemoryWorkspace({ "src/app.ts": SOURCE });
    assert.strictEqual(await readFileHandler({}), "Error: path parameter is required");
  });

  test("reads bounded previews for large files without hashing the unread middle", async () => {
    const rootPath = path.resolve("C:/workspace");
    const host: ToolWorkspaceHost = {
      ...createBaseHost(rootPath),
      readFilePreview: async () => ({
        head: Buffer.from("head\n"),
        tail: Buffer.from("tail"),
        size: 900 * 1024,
      }),
    };
    setToolWorkspaceHost(host);

    const payload = parsePayload(await readFileHandler({ path: "src/huge.txt" }));
    assert.strictEqual(payload.content, "head\n\n...[middle omitted]...\ntail");
    assert.strictEqual(payload.size, 900 * 1024);
    assert.strictEqual(payload.sha256, undefined);
    assert.strictEqual(payload.truncated, true);

    host.readFilePreview = async () => ({ head: Buffer.from("only head"), size: 900 * 1024 });
    const headOnly = parsePayload(await readFileHandler({ path: "src/huge.txt" }));
    assert.strictEqual(headOnly.content, "only head");
    assert.strictEqual(headOnly.sha256, undefined);
  });

  test("hashes complete previews and reports binary files without a preview", async () => {
    const rootPath = path.resolve("C:/workspace");
    const host: ToolWorkspaceHost = {
      ...createBaseHost(rootPath),
      readFilePreview: async () => ({ head: Buffer.from("small"), size: 5 }),
      readFile: async () => Buffer.from([0x61, 0x00, 0x62]),
    };
    setToolWorkspaceHost(host);

    const complete = parsePayload(await readFileHandler({ path: "src/small.txt" }));
    assert.strictEqual(complete.content, "small");
    assert.match(complete.sha256 ?? "", /^[a-f0-9]{64}$/);
    assert.strictEqual(complete.truncated, false);

    setToolWorkspaceHost({
      ...createBaseHost(rootPath),
      readFile: async () => Buffer.from([0x61, 0x00, 0x62]),
    });
    const binary = parsePayload(await readFileHandler({ path: "src/blob.bin" }));
    assert.strictEqual(binary.binary, true);
    assert.strictEqual(binary.size, 3);
    assert.strictEqual(binary.content, "");
  });
});

function createNumberedSource(count: number): string {
  return Array.from({ length: count }, (_, index) => `line ${index + 1}`).join("\n");
}

function createMemoryWorkspace(contents: Record<string, string | Buffer>): void {
  const rootPath = path.resolve("C:/workspace");
  const files = new Map(
    Object.entries(contents).map(([filePath, content]) => [
      normalizePath(filePath),
      Buffer.isBuffer(content) ? content : Buffer.from(content),
    ]),
  );

  setToolWorkspaceHost({
    ...createBaseHost(rootPath),
    readFile: async (filePath) => {
      const content = files.get(normalizePath(filePath));
      if (!content) {
        throw new Error(`Missing test file: ${normalizePath(filePath)}`);
      }
      return content;
    },
  });
}

function createBaseHost(rootPath: string): ToolWorkspaceHost {
  return {
    getRootPath: () => rootPath,
    readFile: async () => Buffer.from(""),
    writeFile: async () => undefined,
    stat: async () => ({ type: "unknown", size: 0 }),
    createParentDirectory: async () => undefined,
    readDirectory: async (): Promise<Array<[string, ToolWorkspaceEntryType]>> => [],
  };
}

function parsePayload(result: string): FilePayload {
  const payload = JSON.parse(result) as FilePayload & { type?: string };
  assert.strictEqual(payload.type, "file");
  return payload;
}

function normalizePath(filePath: string): string {
  return filePath.replace(/\\/g, "/");
}
