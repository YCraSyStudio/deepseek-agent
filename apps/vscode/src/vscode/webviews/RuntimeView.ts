import { RuntimeAttachments } from "./RuntimeAttachments";
import { RuntimeEditor } from "./RuntimeEditor";
import { insertCodeIntoActiveEditor, getPathCompletionItems } from "../editor/EditorActions";
import { RuntimeCompletions } from "../completions/RuntimeCompletions";
import { registerEditorFeatures } from "../completions/EditorFeatures";
import { ChatSuggestionController } from "./ChatSuggestionController";
import { clearDiagnostics, showDiagnostics } from "@/shared/logging/Logger";
import { randomUUID } from "node:crypto";
import { request } from "node:http";
import { getuid } from "node:process";
import { createInterface } from "node:readline";
import * as vscode from "vscode";
import type { WebviewToHandlerMessage } from "@/contracts";
import { CHAT_VIEW_TYPE, SIDEBAR_VIEW_ID } from "@/shared/constants";
import { registerWebviewProtocol } from "./WebviewProtocolSession";
import { getHtmlContent } from "./utils/HtmlRenderer";

// This activation path does not construct the TypeScript chat coordinator or open its history.
export function registerRuntimeView(context: vscode.ExtensionContext): void {
  if (process.platform !== "linux" || !getuid) {
    throw new Error("The .NET chat service requires a Linux account socket.");
  }
  const socketPath = `/run/user/${getuid()}/ycrasy-agent.sock`;
  const images = new RuntimeAttachments(context);
  const completions = new RuntimeCompletions(socketPath);
  const suggestions = new ChatSuggestionController(completions);
  registerEditorFeatures(context, completions);
  context.subscriptions.push(completions, suggestions,
    vscode.commands.registerCommand("deepseek-agent.showDiagnostics", () => showDiagnostics()),
    vscode.commands.registerCommand("deepseek-agent.clearDiagnostics", () => clearDiagnostics()),
  );
  const channel = randomUUID().replaceAll("-", "");
  const editor = new RuntimeEditor(socketPath, channel);
  context.subscriptions.push(editor);
  const headers = { "X-YcraSy-Channel": channel, "X-YcraSy-Client": "extension" };
  let current: vscode.WebviewView | undefined;
  let queue = Promise.resolve();
  let lastId = "0";
  let connection: AbortController | undefined;

  function post(message: WebviewToHandlerMessage, view: vscode.WebviewView): void {
    if (message.type === "selectAttachments" || message.type === "uploadClipboardImage" || message.type === "deleteImageAttachment") {
      void images.handle(message, view);
      return;
    }
    if (message.type === "getChatSuggestion" || message.type === "cancelChatSuggestion") {
      suggestions.handle(message, view);
      return;
    }
    if (message.type === "getWorkspaceContext") {
      void view.webview.postMessage({ ...message, type: "workspaceContextChanged", context: editor.context() });
      return;
    }
    const revision = editor.revision;
    queue = queue.then(async () => {
      if (view !== current) return;
      if (revision !== editor.revision) throw new Error("Workspace changed");
      if (message.type === "insertCode" || message.type === "getPathCompletions") {
        if (!revision || message.workspaceRevision !== revision) throw new Error("Workspace unavailable");
        const binding = editor.context().binding;
        if (message.type === "insertCode") return insertCodeIntoActiveEditor(message.code, binding);
        const items = await getPathCompletionItems(message.query, binding);
        if (revision === editor.revision) await view.webview.postMessage({ ...message, type: "pathCompletions", items });
        return;
      }
      if (message.type === "copyCode") return void await vscode.env.clipboard.writeText(message.code);
      await new Promise<void>((resolve, reject) => {
        const req = request({
          socketPath, path: "/ui/post", method: "POST",
          headers: { ...headers, "Content-Type": "application/json", ...(revision ? { "X-YcraSy-Revision": revision } : {}) },
          signal: AbortSignal.timeout(20_000),
        }, (res) => {
          res.resume();
          res.once("error", reject);
          res.once("end", () => res.statusCode === 202 ? resolve() : reject(new Error("Request rejected")));
        });
        req.once("error", reject);
        req.end(JSON.stringify(message));
      });
    }).catch(() => {
      void view.webview.postMessage({
        type: "requestRejected", action: message.type,
        requestId: "requestId" in message ? message.requestId : "clientRequestId" in message ? message.clientRequestId : undefined,
        error: "Service request failed. Check the conversation before retrying.",
      });
    });
  }

  function subscribe(view: vscode.WebviewView, signal: AbortSignal): void {
    if (signal.aborted) return;
    const req = request({
      socketPath, path: "/ui/events", headers: { ...headers, "Last-Event-ID": lastId }, signal,
    });
    let closed = false;
    const retry = () => {
      if (closed || signal.aborted) return;
      closed = true;
      void view.webview.postMessage({ type: "requestRejected", error: "Lost connection to the local chat service. Reconnecting." });
      setTimeout(() => subscribe(view, signal), 3000);
    };
    req.on("error", retry);
    req.on("response", (res) => {
      if (res.statusCode !== 200) { res.resume(); retry(); return; }
      let id = lastId;
      res.on("error", retry);
      res.on("close", retry);
      const lines = createInterface({ input: res });
      lines.on("error", retry);
      lines.on("line", (line) => {
        if (line.startsWith("id: ")) id = line.slice(4);
        if (!line.startsWith("data: ") || signal.aborted) return;
        try {
          const event = JSON.parse(line.slice(6));
          if ((event.type === "configLoaded" || event.type === "configUpdateResult") && event.config) {
            completions.update(event.config);
            images.update(event.config);
          }
          if (event.type === "conversationLoaded" || event.type === "conversationPageLoaded") {
            for (const message of event.conversation?.messages ?? event.messages ?? []) {
              for (const image of message.imageAttachments ?? []) images.preview(view, image);
            }
          }
          lastId = id;
          if (!editor.receive(event)) void view.webview.postMessage(event);
        } catch { res.destroy(); }
      });
    });
    req.end();
  }

  context.subscriptions.push(
    { dispose: () => connection?.abort() },
    vscode.window.registerWebviewViewProvider(CHAT_VIEW_TYPE, {
      resolveWebviewView(view) {
        current = view;
        connection?.abort();
        const controller = new AbortController();
        connection = controller;
        const dist = vscode.Uri.joinPath(context.extensionUri, "dist", "webview");
        view.webview.options = { enableScripts: true, localResourceRoots: [dist, images.root] };
        const registration = registerWebviewProtocol(view, (message) => post(message, view));
        view.onDidDispose(() => {
          editor.cancelAll();
          suggestions.dispose();
          controller.abort();
          registration.dispose();
          if (current === view) current = undefined;
        });
        view.webview.html = getHtmlContent(view.webview, dist);
        subscribe(view, controller.signal);
      },
    }),
    vscode.commands.registerCommand("deepseek-agent.openChat", () => vscode.commands.executeCommand(SIDEBAR_VIEW_ID)),
    vscode.commands.registerCommand("deepseek-agent.newChat", async () => {
      await vscode.commands.executeCommand(SIDEBAR_VIEW_ID);
      if (current) post({ type: "newConversation", requestId: randomUUID() }, current);
    }),
  );

  for (const selection of [true, false]) {
    context.subscriptions.push(vscode.commands.registerCommand(
      selection ? "deepseek-agent.addSelectionToChat" : "deepseek-agent.addFileToChat",
      async (uri?: vscode.Uri) => {
        const editor = vscode.window.activeTextEditor;
        if (!editor || (uri && uri.toString() !== editor.document.uri.toString()) ||
            (selection && editor.selection.isEmpty)) {
          return vscode.window.showWarningMessage("Open the desired document or selection in the editor first.");
        }
        const content = editor.document.getText(selection ? editor.selection : undefined);
        if (content.length > 128_000) return vscode.window.showWarningMessage("Snapshot exceeds 128,000 characters.");
        const name = editor.document.uri.path.split("/").pop() || "selection";
        if (await vscode.window.showWarningMessage(
          `Attach a copy of ${name} to this chat? The provider can read this text.`, { modal: true }, "Attach",
        ) !== "Attach") return;
        await vscode.commands.executeCommand(SIDEBAR_VIEW_ID);
        await current?.webview.postMessage({ type: "addReferencedFiles",
          files: [{ path: name, name, type: "file", content, scope: "external-snapshot", referenceId: randomUUID() }] });
      },
    ));
  }
}
