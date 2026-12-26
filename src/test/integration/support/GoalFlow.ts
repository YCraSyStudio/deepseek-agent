import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import * as vscode from "vscode";
import { ChatE2e } from "./ChatE2e";

export function registerGoalFlowTests(): void {
  let chat: ChatE2e | undefined;
  let createdUri: vscode.Uri | undefined;

  teardown(async () => {
    await chat?.dispose();
    chat = undefined;
    if (createdUri) {
      await vscode.workspace.fs.delete(createdUri, { useTrash: false, recursive: false });
      createdUri = undefined;
    }
  });

  test("Goal solves two successive failures in three turns and saves the verified exit", async () => {
    const fixture = await createFixture("bad syntax!\nconst other = ;\n");
    chat = await ChatE2e.create();
    const command = "node --check " + fixture.fileName;
    const check = (id: string) => ({
      toolCalls: [{ id, name: "run_terminal_command", arguments: { command } }],
    });
    const edit = (id: string, search: string, replace: string) => ({
      toolCalls: [
        { id, name: "edit_file", arguments: { path: fixture.fileName, search, replace } },
      ],
    });
    chat.transport
      .respond(check("first"), { text: "The syntax check failed." })
      .reviewProgress("continue", "Syntax error", "Fix the declaration and rerun the check.")
      .respond(edit("repair", "bad syntax!", "const ok = true;"), check("second"))
      .respond({ text: "A second error remains." })
      .reviewProgress("continue", "Missing expression", "Fix the second line and check again.")
      .respond({
        toolCalls: [
          ...edit("repair-again", "const other = ;", "const other = 1;").toolCalls,
          ...check("third").toolCalls,
        ],
      });
    const id = await chat.startTurn("/goal Fix invalid JavaScript :: " + command);
    await chat.waitForPost("toolCallConfirmationRequired");
    assert.equal(chat.transport.streamedRequests().length, 1);
    const first = await chat.settleToolCall("first", id);
    assert.equal(JSON.parse(String(first.result)).exitCode, 1);
    await chat.settleToolCall("repair", id);
    const second = await chat.settleToolCall("second", id);
    assert.equal(JSON.parse(String(second.result)).exitCode, 1);
    await chat.settleToolCall("repair-again", id);
    const third = await chat.settleToolCall("third", id);
    assert.equal(JSON.parse(String(third.result)).exitCode, 0);
    assert.equal((await chat.waitForTerminal(id)).status, "completed");
    const requests = chat.transport.streamedRequests();
    assert.match(JSON.stringify(requests[2].messages), /SyntaxError/);
    assert.match(JSON.stringify(requests[2].messages), /Fix the declaration/);
    assert.match(JSON.stringify(requests[5].messages), /Fix the second line/);
    assert.match(JSON.stringify(requests[5].messages), /const other = ;/);
    const stored = await chat.history.getById(chat.conversationIdFor(id)!);
    assert.match(stored?.messages.at(-1)?.content ?? "", /Goal verified · exit 0/);
    assert.equal(chat.transport.remaining, 0);
    assert.equal(await fixture.read(), "const ok = true;\nconst other = 1;\n");
    assert.equal(stored?.messages.filter((message) => message.role === "user").length, 1);
    assert.equal(chat.messagesOfType("streamDone").length, 1);
  });

  test("Goal cancels a pending continuation before another request", async () => {
    chat = await ChatE2e.create();
    chat.transport
      .respond({
        toolCalls: [{ id: "read", name: "read_file", arguments: { path: "package.json" } }],
      })
      .respond({ text: "Inspected the project." })
      .reviewProgress("continue", "Build not run", "Run the build.")
      .respond({ text: "Unexpected" });
    const id = await chat.startTurn("/goal Build :: npm run build");
    await chat.settleToolCall("read", id);
    await chat.waitForPostMatching("streamTimelineDelta", (post) =>
      String(post.content).includes("Goal · continuing"),
    );
    await chat.cancel(id);
    assert.equal((await chat.waitForTerminal(id)).status, "cancelled");
    assert.equal(chat.transport.remaining, 1);
    assert.equal(chat.messagesOfType("streamDone").length, 1);
  });

  for (const stage of ["initial approval", "danger confirmation"]) {
    test(`Goal stops during ${stage} without executing a tool or continuing`, async () => {
      chat = await ChatE2e.create();
      chat.transport.respond({
        toolCalls: [
          { id: "check", name: "run_terminal_command", arguments: { command: "node --version" } },
        ],
      });
      const id = await chat.startTurn("/goal Verify Node :: node --version");
      await chat.waitForPost("toolCallConfirmationRequired");
      if (stage === "danger confirmation") {
        await chat.acceptToolCall("check", id);
        await chat.waitForPostMatching("toolCallConfirmationRequired", (post) =>
          Boolean(post.dangerConfirmation),
        );
      }
      await chat.cancel(id);
      assert.equal((await chat.waitForTerminal(id)).status, "cancelled");
      assert.equal(chat.transport.requests.length, 1);
      const stored = await chat.history.getById(chat.conversationIdFor(id)!);
      assert.equal(stored?.messages.at(-1)?.toolCalls?.[0]?.status, "cancelled");
      assert.deepEqual(
        chat.messagesOfType("toolCallResult").map((post) => post.status),
        ["cancelled"],
      );
      assert.equal(chat.messagesOfType("streamDone").length, 1);
    });
  }

  test("Goal stops an approved running verification and releases its process", async function () {
    this.timeout(15000);
    const marker = await createFixture("pending");
    const command = `node -e "const write = value => require('node:fs').writeFileSync('${marker.fileName}', value); write('ready'); setTimeout(() => write('late'), 1000)"`;
    chat = await ChatE2e.create();
    chat.transport.respond({
      toolCalls: [{ id: "running", name: "run_terminal_command", arguments: { command } }],
    });
    const id = await chat.startTurn("/goal Verify command lifetime :: " + command);
    await chat.waitForPost("toolCallConfirmationRequired");
    await chat.acceptToolCall("running", id);
    await chat.waitForPostMatching("toolCallConfirmationRequired", (post) =>
      Boolean(post.dangerConfirmation),
    );
    await chat.acceptToolCall("running", id);
    const deadline = Date.now() + 5000;
    while ((await marker.read()) !== "ready") {
      assert.ok(Date.now() < deadline, "The command did not start");
      await new Promise((resolve) => setTimeout(resolve, 10));
    }
    await chat.cancel(id);
    assert.equal((await chat.waitForTerminal(id)).status, "cancelled");
    await new Promise((resolve) => setTimeout(resolve, 1100));
    assert.equal(await marker.read(), "ready");
    assert.equal(chat.transport.requests.length, 1);
    assert.equal(chat.messagesOfType("streamDone").length, 1);
    const stored = await chat.history.getById(chat.conversationIdFor(id)!);
    assert.equal(stored?.messages.at(-1)?.toolCalls?.[0]?.status, "cancelled");
    assert.doesNotMatch(stored?.messages.at(-1)?.content ?? "", /Goal verified/);
  });

  test("Goal rejects a stale confirmation when the permission mode changes", async () => {
    const fixture = await createFixture("alpha");
    chat = await ChatE2e.create();
    chat.transport.respond({
      toolCalls: [
        {
          id: "edit",
          name: "edit_file",
          arguments: { path: fixture.fileName, search: "alpha", replace: "beta" },
        },
      ],
    });
    const id = await chat.startTurn("/goal Replace text :: npm test");
    await chat.waitForPost("toolCallConfirmationRequired");
    await chat.acceptToolCall("edit", id);
    await chat.waitForPostMatching("toolCallConfirmationRequired", (post) =>
      Boolean(post.dangerConfirmation),
    );
    await chat.settings.save({ permissionMode: "auto-approve" });
    await chat.acceptToolCall("edit", id);
    assert.equal((await chat.waitForTerminal(id)).status, "interrupted");
    assert.equal(await fixture.read(), "alpha");
    assert.equal(chat.transport.requests.length, 1);
    const stored = await chat.history.getById(chat.conversationIdFor(id)!);
    assert.match(stored?.messages.at(-1)?.content ?? "", /permissions changed/);
    assert.equal(stored?.messages.at(-1)?.toolCalls?.[0]?.status, "cancelled");
  });

  test("Goal waits for missing input and leaves ordinary follow-ups independent", async () => {
    chat = await ChatE2e.create();
    chat.transport
      .respond({
        toolCalls: [{ id: "read", name: "read_file", arguments: { path: "package.json" } }],
      })
      .respond({ text: "Which target should I build?" })
      .reviewProgress("blocked", "Choose the build target.");
    const id = await chat.startTurn("/goal Build :: npm run build");
    await chat.settleToolCall("read", id);
    assert.equal((await chat.waitForTerminal(id)).status, "interrupted");
    const conversationId = chat.conversationIdFor(id);
    const stored = await chat.history.getById(conversationId!);
    assert.match(stored?.messages.at(-1)?.content ?? "", /Choose the build target/);
    assert.equal(chat.transport.streamedRequests().length, 2);
    chat.transport.respond({ text: "Normal answer." });
    const ordinary = await chat.runTurn("Explain targets", { conversationId });
    assert.equal((await chat.waitForTerminal(ordinary)).status, "completed");
  });

  test("Goal pauses after rejection without executing the rest of the batch", async () => {
    const fixture = await createFixture("alpha");
    chat = await ChatE2e.create();
    chat.transport.respond({
      toolCalls: [
        { id: "read", name: "read_file", arguments: { path: fixture.fileName } },
        {
          id: "edit",
          name: "edit_file",
          arguments: { path: fixture.fileName, search: "alpha", replace: "beta" },
        },
      ],
    });
    const id = await chat.startTurn("/goal Build :: npm run build");
    await chat.settleToolCall("read", id, "reject");
    assert.equal((await chat.waitForTerminal(id)).status, "interrupted");
    assert.equal(await fixture.read(), "alpha");
    assert.ok(
      chat
        .messagesOfType("toolCallResult")
        .some((post) => post.toolCallId === "edit" && post.status === "cancelled"),
    );
    assert.equal(chat.transport.streamedRequests().length, 1);
  });

  test("Goal refuses an unsupported success claim", async () => {
    chat = await ChatE2e.create();
    chat.transport.respond({ text: "Everything passed." });
    const id = await chat.runTurn("/goal Build :: npm run build");
    assert.equal((await chat.waitForTerminal(id)).status, "interrupted");
    const stored = await chat.history.getById(chat.conversationIdFor(id)!);
    assert.match(stored?.messages.at(-1)?.content ?? "", /Goal paused/);
  });

  async function createFixture(content: string) {
    const folder = vscode.workspace.workspaceFolders?.[0];
    assert.ok(folder);
    const fileName = `e2e-goal-${randomUUID()}.js`;
    const uri = vscode.Uri.joinPath(folder.uri, fileName);
    createdUri = uri;
    await vscode.workspace.fs.writeFile(uri, Buffer.from(content));
    return {
      fileName,
      read: async () => Buffer.from(await vscode.workspace.fs.readFile(uri)).toString("utf8"),
    };
  }
}
