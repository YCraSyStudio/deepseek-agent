import assert from "node:assert/strict";
import { mkdir, mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { act, createElement } from "react";
import type { WebviewToHandlerMessage } from "@/contracts";
import { captureCurrentWorkspaceBinding } from "@/vscode/workspace";
import App from "@webview/App";
import { ChatE2e } from "../../../integration/support/ChatE2e";
import { registerGoalFlowTests } from "../../../integration/support/GoalFlow";
import { createDomHarness } from "../../../support/DomHarness";
import { resetVsCodeMock, Uri, workspace } from "../../../support/VsCodeMock";

suite("Goal in a disposable workspace", () => {
  let root: string;
  let previous: Record<string, string | undefined>;
  let project: string;
  setup(async () => {
    resetVsCodeMock();
    root = await mkdtemp(join(tmpdir(), "goal-chat-"));
    previous = {
      NODE_ENV: process.env.NODE_ENV,
      DEEPSEEK_AGENT_USER_DATA_DIR: process.env.DEEPSEEK_AGENT_USER_DATA_DIR,
    };
    process.env.NODE_ENV = "test";
    process.env.DEEPSEEK_AGENT_USER_DATA_DIR = join(root, "profile");
    project = join(root, "project");
    await mkdir(project);
    await writeFile(join(project, "package.json"), JSON.stringify({ private: true }));
    workspace.workspaceFolders = [{ uri: Uri.file(project), name: "project" }];
  });

  teardown(async () => {
    resetVsCodeMock();
    for (const [key, value] of Object.entries(previous)) {
      if (value === undefined) delete process.env[key];
      else process.env[key] = value;
    }
    await rm(root, { recursive: true, force: true });
  });

  suite("tool and generation lifecycle", registerGoalFlowTests);
  suite("chat composer", () => {
    let chat: ChatE2e;
    let ui: Awaited<ReturnType<typeof createDomHarness>>;
    const command = "node --check index.js";
    const request = "/goal Fix syntax :: " + command;

    setup(async () => {
      await writeFile(join(project, "index.js"), "bad syntax!\n");
      chat = await ChatE2e.create();
      ui = await createDomHarness();
      await ui.render(createElement(App));
      await ui.message({ type: "configLoaded", revision: 1, config: chat.settings.load() });
      await ui.message({ type: "apiKeyStatus", status: "configured" });
      await ui.message({
        type: "workspaceContextChanged",
        requestId: ui.last("getWorkspaceContext").requestId,
        context: { state: "connected", binding: captureCurrentWorkspaceBinding() },
      });
      const check = { name: "run_terminal_command", arguments: { command } };
      chat.transport
        .respond({ toolCalls: [check] })
        .respond({ text: "The file did not compile." })
        .reviewProgress("continue", "Syntax error", "Repair index.js and check again.")
        .respond({
          toolCalls: [
            {
              name: "edit_file",
              arguments: { path: "index.js", search: "bad syntax!", replace: "const ok = true;" },
            },
          ],
        })
        .respond({ toolCalls: [check] });
    });

    teardown(async () => {
      try {
        await chat?.dispose();
      } finally {
        await ui?.dispose();
      }
    });

    function forward(type: string): void {
      chat.handler.handle(ui.last(type) as unknown as WebviewToHandlerMessage, chat.view);
    }

    test("pauses without a provider request in an untrusted workspace", async () => {
      workspace.isTrusted = false;
      const id = await chat.runTurn(request);
      assert.equal(chat.transport.requests.length, 0);
      assert.equal((await chat.waitForTerminal(id)).status, "interrupted");
      const stored = await chat.history.getById(chat.conversationIdFor(id)!);
      assert.match(stored?.messages.at(-1)?.content ?? "", /Goal paused.*trusted workspace/);
      assert.equal(chat.messagesOfType("toolCallConfirmationRequired").length, 0);
    });

    for (const outcome of ["completed", "cancelled"]) {
      test(`renders a ${outcome} run with real file and terminal results`, async () => {
        let cursor = chat.posts.length;
        await ui.input("textarea", request);
        await ui.click(".sendBtn");
        assert.equal(ui.last("sendMessage").text, request);
        forward("sendMessage");
        let stopped = false;
        for (;;) {
          if (cursor === chat.posts.length) {
            await act(() => chat.waitFor((posts) => posts.length > cursor, "a host event", 5000));
          }
          const event = chat.posts[cursor++];
          await ui.message(event);
          if (event.type === "toolCallConfirmationRequired") {
            assert.equal(ui.query(".goalStatus code").textContent, command);
            await ui.click(".toolCallDecisionOption.primary");
            forward("executeToolCall");
          }
          if (
            outcome === "cancelled" &&
            event.type === "streamTimelineDelta" &&
            String(event.content).includes("Goal · continuing")
          ) {
            await ui.input("textarea", "unsent follow-up");
            await ui.click(".goalStop");
            forward("cancelGeneration");
            stopped = true;
          }
          if (event.type === "streamDone") {
            assert.equal(event.status, outcome);
            break;
          }
          assert.ok(!["requestRejected", "streamError"].includes(event.type), event.type);
        }
        await ui.flush();
        assert.equal(ui.container.querySelector(".goalStatus"), null);
        const file = await readFile(join(project, "index.js"), "utf8");
        if (outcome === "completed") {
          assert.match(ui.container.textContent ?? "", /Goal verified · exit 0/);
          assert.equal(file, "const ok = true;\n");
          assert.equal(chat.transport.remaining, 0);
        } else {
          assert.equal(stopped, true);
          assert.equal(ui.query<HTMLTextAreaElement>("textarea").value, "unsent follow-up");
          assert.equal(file, "bad syntax!\n");
          assert.equal(chat.transport.remaining, 2);
        }
      });
    }
  });
});
