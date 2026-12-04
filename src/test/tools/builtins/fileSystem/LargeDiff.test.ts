import assert from "node:assert/strict";
import { createUnifiedDiff } from "@/infrastructure/tools/builtins/fileSystem/StructuredResult";

suite("large file diff preview", () => {
  test("reports omitted diff lines at the display boundary", () => {
    for (const count of [236, 237, 238]) {
      const after = Array.from({ length: count }, (_, i) => String(i)).join("\n") + "\n";
      const result = createUnifiedDiff({ filePath: "file", before: "", after });
      assert.equal(result.truncated, count === 238);
      assert.equal(
        result.content.split("\n").at(-1),
        count === 238 ? "... diff truncated (1 more lines not shown)" : "+" + (count - 1),
      );
    }
  });

  test("counts the EOF marker toward preview length but not as a deletion or addition", () => {
    const after = Array.from({ length: 237 }, (_, i) => String(i)).join("\n");
    const result = createUnifiedDiff({ filePath: "file", before: "", after });
    assert.equal(result.truncated, true);
    assert.deepEqual(result.stats, { additions: 237, deletions: 0 });
    assert.equal(result.content.split("\n").at(-1), "... diff truncated (1 more lines not shown)");
  });

  test("retains full change counts when the bounded linear diff omits most of its display", () => {
    const before = Array.from({ length: 1100 }, (_, i) => `old line ${i}`).join("\n");
    const after = Array.from({ length: 1100 }, (_, i) => `new line ${i}`).join("\n");
    const result = createUnifiedDiff({ filePath: "large.txt", before, after });
    assert.deepEqual(result.stats, { additions: 1100, deletions: 1100 });
    assert.equal(result.truncated, true);
    assert.match(result.content, /--- a\/large\.txt/);
    assert.match(result.content, /@@ -1,1100 \+1,1100 @@/);
    assert.match(result.content, /diff truncated/);
    assert.ok(result.content.split("\n").length <= 241);
  });
});
