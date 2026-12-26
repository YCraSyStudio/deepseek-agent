import assert from "node:assert/strict";
import { readFileSync } from "node:fs";

const { trials } = JSON.parse(readFileSync(new URL("./results.json", import.meta.url)));
const predictions = new Map();
for (const line of readFileSync(0, "utf8").trim().split("\n")) {
  const { id, answer } = JSON.parse(line);
  assert.equal(typeof answer, "string");
  assert.ok(!predictions.has(id), "Duplicate prediction");
  predictions.set(id, answer.trim().toLowerCase());
}
assert.equal(predictions.size, trials.length);
const results = {};
for (const { id, name, kind, expected } of trials) {
  assert.ok(predictions.has(id), "Missing prediction: " + id);
  const group = (results[name] ??= {});
  for (const key of ["all", kind]) {
    const row = (group[key] ??= { correct: 0, total: 0 });
    row.total++;
    if (predictions.get(id) === expected.toLowerCase()) row.correct++;
  }
}
console.log(JSON.stringify(results, null, 2));
