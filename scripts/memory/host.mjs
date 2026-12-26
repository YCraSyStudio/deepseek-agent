import { createRequire, registerHooks } from "node:module";
import { existsSync, readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import assert from "node:assert/strict";

const root = fileURLToPath(new URL("../../src/", import.meta.url));
const require = createRequire(import.meta.url);
const ts = require(
  require.resolve("typescript", {
    paths: [
      import.meta.dirname,
      resolve(dirname(process.execPath), "../lib/node_modules/@angular/cli"),
    ],
  }),
);

// Load the checkout's TS directly, including its @/ aliases, without building the extension.
registerHooks({
  resolve(id, context, next) {
    if (id.startsWith("@/")) id = resolve(root, id.slice(2));
    if (id.startsWith(".") && context.parentURL) id = fileURLToPath(new URL(id, context.parentURL));
    if (id.startsWith(root) && !id.endsWith(".ts"))
      id += existsSync(id + ".ts") ? ".ts" : "/index.ts";
    return next(id, context);
  },
  load(url, context, next) {
    if (!url.startsWith(new URL("../../src/", import.meta.url).href) || !url.endsWith(".ts")) {
      return next(url, context);
    }
    const source = ts.transpileModule(readFileSync(new URL(url), "utf8"), {
      compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022 },
    }).outputText;
    return { format: "commonjs", source, shortCircuit: true };
  },
});
export const compiler = ts.version;
export const { ConversationState } = require("@/application/chat/ConversationState.ts");
export const storage = require("@/vscode/storage/ConversationStorage.ts");
export const { getHistoryDirectory } = require("@/infrastructure/persistence/UserDataPaths.ts");
export const budget = require("@/application/chat/context/ContextBudget.ts");
export const { createSystemMessage } = require("@/contracts/deepseek/Chat.ts");
const { ManualCompaction } = require("@/vscode/webviews/handlers/chat/context/ManualCompaction.ts");
export const model = "deepseek-flash";
export const maxTokens = 128;

export async function compact(state) {
  const events = [];
  let attempts = 0;
  const handler = new ManualCompaction({
    conversationState: state,
    coordinator: { getActiveForConversation: () => undefined, getQueue: () => [] },
    settings: { load: () => ({ model, maxTokens, baseUrl: "https://offline.invalid" }) },
    secrets: { getApiKey: async () => "synthetic" },
    modelProviderFactory: {
      create: () => ({
        async chatCompletion() {
          attempts++;
          throw new Error("Offline fixture");
        },
      }),
    },
    getSelectedConversationId: () => state.getActiveConversationId(),
    hasHistoryTransition: () => false,
    post: (event) => events.push(event),
  });
  await handler.compact("fixture");
  assert.equal(events.at(-1).status, "compacted", JSON.stringify(events.at(-1)));
  assert.equal(attempts, 1);
  const summary = state.getConversation().contextSummary;
  assert.equal(summary.provider, "local");
  assert.equal(state.getApiMessages().length, 0);
  return summary.content;
}
