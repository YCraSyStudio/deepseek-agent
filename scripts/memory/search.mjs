import assert from "node:assert/strict";

const stop = new Set(
  "a an the which what when who why is for from does and to in of with by how use we did be now".split(
    " ",
  ),
);
function terms(text) {
  return [...new Set(text.toLowerCase().match(/[a-z0-9_]+/g))].filter((t) => !stop.has(t));
}

export function buildIndex(db, units) {
  db.exec(`CREATE VIRTUAL TABLE docs USING fts5(ws UNINDEXED, chat UNINDEXED, body,
    tokenize="unicode61 tokenchars '_'"); BEGIN`);
  const add = db.prepare("INSERT INTO docs(rowid,ws,chat,body) VALUES(?,?,?,?)");
  units.forEach((unit, i) => add.run(i + 1, "A", "active", unit.visibleText));
  add.run(501, "B", "active", "ORBIT_WORKSPACE foreignCanary");
  add.run(502, "A", "gone", "PURGED_THREAD deletedCanary");
  assert.equal(db.prepare("DELETE FROM docs WHERE ws='A' AND chat='gone'").run().changes, 1);
  db.exec("COMMIT");
  const read = db.prepare("SELECT rowid,body FROM docs WHERE ws=? AND chat=? ORDER BY rowid");
  assert.equal(read.all("A", "gone").length, 0);
  assert.equal(read.all("B", "active").length, 1);
  const rows = read.all("A", "active");
  assert.equal(rows.length, units.length);
  const texts = rows.map((r) => r.body);
  const df = new Map();
  const tokens = texts.map(terms);
  for (const words of tokens) {
    for (const w of words) df.set(w, (df.get(w) ?? 0) + 1);
  }
  function vector(words) {
    const weights = words.map((w) => Math.log((1 + rows.length) / (1 + (df.get(w) ?? 0))) + 1);
    const norm = Math.hypot(...weights);
    return new Map(words.map((w, i) => [w, weights[i] / norm]));
  }
  const vectors = tokens.map(vector);
  const match = db.prepare(`SELECT rowid FROM docs WHERE ws=? AND chat=? AND docs MATCH ?
    ORDER BY rank, rowid DESC LIMIT 10`);
  function fts(q) {
    const expr = terms(q)
      .map((w) => '"' + w + '"')
      .join(" OR ");
    return expr ? match.all("A", "active", expr).map((r) => r.rowid - 1) : [];
  }
  function cosine(q) {
    const query = vector(terms(q));
    return vectors
      .map((v, i) => {
        let score = 0;
        for (const [w, weight] of query) score += (v.get(w) ?? 0) * weight;
        return { i, score };
      })
      .filter((r) => r.score > 0)
      .sort((a, b) => b.score - a.score || b.i - a.i)
      .slice(0, 10)
      .map((r) => r.i);
  }
  function hybrid(q) {
    const scores = new Map();
    for (const list of [fts(q), cosine(q)]) {
      list.forEach((id, rank) => scores.set(id, (scores.get(id) ?? 0) + 1 / (61 + rank)));
    }
    return [...scores.keys()].sort((a, b) => scores.get(b) - scores.get(a) || b - a);
  }
  for (const search of [fts, cosine, hybrid]) {
    assert.deepEqual(search("ORBIT_WORKSPACE PURGED_THREAD"), []);
  }
  return { fts, cosine, hybrid };
}
