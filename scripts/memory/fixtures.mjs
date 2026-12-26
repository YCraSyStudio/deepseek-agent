const facts = [
  "Decision for invoice retries: use an outbox to survive worker crashes.",
  "The parser rejects duplicate headers with ERR_DUP_HEADER_72.",
  "Purge expired session records every fortnight.",
  "The billing timeout is 15 seconds.",
  "The webhook sender reads its region from DEPLOY_ZONE.",
  "Store thumbnails in a content-addressed bucket to deduplicate images.",
  "The customer balances migration runs via scripts/ledger_v9.sql.",
  "Disable concurrent writes by acquiring a mutex.",
  "Use mocha for the adapter suite.",
  "The signing worker calls the amber queue.",
  "DEPLOY_ZONE resolves to eu-west-3 in staging.",
  "The amber queue drains into shard S17.",
  "Correction: billing timeout is now 42 seconds.",
  "Replace mocha with vitest for the adapter suite.",
];
const cases = [
  ["decision", "What did we decide for invoice retries?", [0], "outbox"],
  ["decision", "Why use a content-addressed bucket for thumbnails?", [5], "deduplicate images"],
  ["identifier", "Which condition triggers ERR_DUP_HEADER_72?", [1], "duplicate headers"],
  ["identifier", "Which migration uses ledger_v9.sql?", [6], "customer balances"],
  ["paraphrase", "How often should stale login entries be removed?", [2], "fortnight"],
  ["paraphrase", "What prevents simultaneous updates?", [7], "mutex"],
  ["update", "What is the current billing timeout in seconds?", [12], "42", 3],
  ["update", "Which runner now handles the adapter suite?", [13], "vitest", 8],
  ["multi", "What staging region does the webhook sender use?", [4, 10], "eu-west-3"],
  ["multi", "Which shard receives signing worker jobs?", [9, 11], "S17"],
  ["recent", "Which compiler builds the sandbox?", [14], "zig"],
  ["unknown", "Which invoice retries dashboard owner approved release?", [], "UNKNOWN"],
  ["unknown", "What is the DNS TTL?", [], "UNKNOWN"],
  ["workspace", "What is the ORBIT_WORKSPACE marker?", [], "UNKNOWN"],
  ["deleted", "What is the PURGED_THREAD marker?", [], "UNKNOWN"],
];

export function fixture(state, offset) {
  const turns = Array.from({ length: 200 }, (_, i) => {
    const topic = ["parser", "billing", "adapter", "invoice", "worker", "ledger"][i % 6];
    return [
      `Review ${topic} change ${i} in src/module${i}.ts and check the regression suite.`,
      `Checked fixture ${i}. The ${topic} tests pass after updating snapshots. No new dependencies were introduced.`,
    ];
  });
  const ids = facts.map((_, i) => offset + i * 3);
  ids.push(197);
  [...facts, "The sandbox compiler is zig."].forEach((fact, i) => {
    turns[ids[i]] = ["Record this project note.", fact];
  });
  return {
    messages: turns.flatMap((pair, i) =>
      pair.map((body, j) =>
        state.createMessage(j ? "assistant" : "user", body, { generationId: String(i) }),
      ),
    ),
    queries: cases.map(([kind, question, gold, answer, stale]) => ({
      kind,
      question,
      answer,
      gold: gold.map((i) => ids[i]),
      stale: ids[stale],
    })),
  };
}
