# [FEAT] Evaluate optional workspace-scoped retrieval for compacted conversations

## Context

The agent persists conversations in JSON and compacts context separately. In a synthetic offline test, changing storage alone left all 45 prompts identical. Adding missing FTS5 excerpts to local summaries increased complete evidence coverage from 23/33 to 30/33. Answer accuracy, semantic retrieval and provider costs remain unmeasured.

## Objective

Determine whether an optional, rebuildable local index improves answers after compaction while preserving workspace isolation, deletion semantics and predictable context costs. Keep JSON authoritative during evaluation.

## To-Do List

- [ ] Reproduce the storage control and offline compaction baseline on synthetic fixtures.
- [ ] Compare recent context, lexical retrieval, dense embeddings and fusion with identical reader settings and independent programming cases.
- [ ] Report paired answer accuracy, abstention, stale answers, retrieval precision and recall, including paraphrases and multi-turn evidence.
- [ ] Verify that deleted, edited, incognito and foreign workspace content cannot resurface during rebuilds, reassignment or concurrent reads.
- [ ] Validate bounded, untrusted excerpts and safe fallback with a missing, corrupt or incompatible index in the target VS Code host.
- [ ] Report cold and warm latency, incremental memory, disk, indexing time and cache-adjusted token costs, marking unavailable measurements explicitly.
- [ ] Document the decision against predefined acceptance criteria and retain the current default until evidence supports a change.
