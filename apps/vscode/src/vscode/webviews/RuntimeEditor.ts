import { RuntimeTurnReview } from "./RuntimeTurnReview";
import { request } from "node:http";
import * as vscode from "vscode";
import { captureCurrentWorkspaceBinding, captureWorkspaceRunSnapshot, formatWorkspacePath, resolveWorkspaceContext } from "../workspace";
import { isSensitiveWorkspacePath } from "@/infrastructure/tools/ToolWorkspace";
import { executeShellCommand } from "@/infrastructure/tools/builtins/terminal/ShellExecution";

interface Operation {
  id: string;
  revision: string;
  conversationId: string;
  generationId: string;
  call: { function: { name: string; arguments: string } };
}

export class RuntimeEditor implements vscode.Disposable {
  private readonly pending = new Map<string, AbortController>();
  readonly review = new RuntimeTurnReview(() => this.revision, () => !this.pending.size);
  private readonly previews = new Map<string, string>();
  private readonly registration = vscode.workspace.registerTextDocumentContentProvider("ydsa-review", {
    provideTextDocumentContent: uri => this.previews.get(uri.toString()) ?? "",
  });
  private readonly changes = vscode.workspace.onDidChangeWorkspaceFolders(() => this.cancelAll());
  private readonly completed = new Set<string>();

  constructor(private readonly socketPath: string, private readonly channel: string) {}

  get revision(): string | undefined {
    const binding = captureCurrentWorkspaceBinding();
    return vscode.workspace.isTrusted && binding.folders.length ? binding.revision : undefined;
  }

  context() {
    const binding = captureCurrentWorkspaceBinding();
    binding.capabilities = { files: !!this.revision, git: false, search: false, terminal: false };
    return resolveWorkspaceContext(binding);
  }

  cancelAll(): void {
    for (const controller of this.pending.values()) controller.abort();
    this.pending.clear();
  }

  dispose(): void {
    this.cancelAll();
    this.changes.dispose();
    this.registration.dispose();
    this.review.dispose();
  }

  receive(event: Operation & { type: string }): boolean {
    if (event.type === "editorClosed") {
      this.pending.get(event.id)?.abort();
      return true;
    }
    if (event.type !== "editorRequest") return false;
    if (!/^[a-f0-9]{32}$/.test(event.id) || this.completed.has(event.id)) return true;
    this.completed.add(event.id);
    if (this.completed.size > 512) this.completed.delete(this.completed.values().next().value!);
    const stop = new AbortController();
    this.pending.set(event.id, stop);
    const signal = AbortSignal.any([stop.signal, AbortSignal.timeout(175000)]);
    void this.execute(event, signal).then(result => this.reply(event.id, "finish", result))
      .catch(() => this.reply(event.id, "reject").catch(() => undefined))
      .finally(() => this.pending.delete(event.id));
    return true;
  }

  private reply(id: string, operation: string, result?: string): Promise<void> {
    return new Promise((resolve, reject) => {
      const req = request({
        socketPath: this.socketPath, path: "/api/editor/reply/" + id, method: "POST",
        headers: { "Content-Type": "application/json", "X-YcraSy-Client": "extension", "X-YcraSy-Channel": this.channel },
        signal: AbortSignal.timeout(5000),
      }, res => {
        res.on("error", reject);
        res.on("end", () => res.statusCode === 204 ? resolve() : reject(new Error("Stale operation")));
        res.resume();
      });
      req.on("error", reject);
      req.end(JSON.stringify({ operation, result }));
    });
  }

  private async execute(event: Operation, signal: AbortSignal): Promise<string> {
    const verify = () => {
      signal.throwIfAborted();
      if (!this.revision || this.revision !== event.revision) throw new Error("Workspace changed");
    };
    verify();
    const snapshot = captureWorkspaceRunSnapshot(captureCurrentWorkspaceBinding());
    const action = event.call.function.name;
    const args = JSON.parse(event.call.function.arguments);
    const approve = async (label: string, detail: string) => {
      const choice = await vscode.window.showWarningMessage(label, { modal: true, detail }, "Allow once");
      if (choice !== "Allow once") throw new Error("Declined");
      verify();
      await this.reply(event.id, "claim");
      verify();
    };
    if (action === "run_terminal_command") {
      const root = snapshot.folders.length === 1 && snapshot.folders[0]?.localPath;
      const command = args.command;
      if (!root || typeof command !== "string" || !command.trim() || command.length > 2000 ||
          /[\u0000-\u001f\u007f-\u009f\u202a-\u202e\u2066-\u2069]/u.test(command)) throw new Error("Invalid command");
      await approve("Run with full access outside the sandbox?", JSON.stringify({ folder: root, command }, null, 2) +
        "\nThis command can read or change your computer and use the network. Output is sent to the model.");
      const result = await executeShellCommand(command, { cwd: root, workspaceRoot: root, shell: "/bin/sh" },
        { signal, timeoutMs: 30000, maxOutputBytes: 8192 }, event.conversationId);
      verify();
      return JSON.stringify(result);
    }
    const docs = vscode.workspace.textDocuments.flatMap(document => {
      const path = formatWorkspacePath(snapshot, document.uri);
      if (!path || document.isClosed || document.uri.scheme !== "file" || isSensitiveWorkspacePath(path) ||
          /(^|\/)\.(git|ssh|aws|agents|codex|gnupg)(\/|$)/i.test(path)) return [];
      return [{ path, document }];
    });
    if (action === "list_open_documents") {
      const labels = docs.slice(0, 100).map(d => d.path);
      await approve("Share open document names with the model?", JSON.stringify(labels));
      return JSON.stringify(labels);
    }
    const matches = docs.filter(d => d.path === args.path);
    if (matches.length !== 1) throw new Error("Unknown document");
    const { document, path } = matches[0]!;
    const version = document.version;
    const text = document.getText();
    if (text.length > 128000) throw new Error("Document too large");
    const unchanged = () => {
      verify();
      if (document.isClosed || document.version !== version) throw new Error("Document changed");
    };
    if (action === "read_open_document") {
      await approve("Share document text including unsaved edits with the model?", JSON.stringify(path));
      unchanged();
      return text;
    }
    if (action !== "edit_file" || typeof args.oldText !== "string" || !args.oldText ||
        typeof args.newText !== "string") throw new Error("Unsupported operation");
    const start = text.indexOf(args.oldText);
    if (start < 0 || text.lastIndexOf(args.oldText) !== start) throw new Error("Ambiguous edit");
    const replacement = args.newText.replace(/\r?\n/g, document.eol === vscode.EndOfLine.CRLF ? "\r\n" : "\n");
    const end = start + args.oldText.length;
    const proposed = vscode.Uri.from({ scheme: "ydsa-review", path: "/" + event.id });
    const after = text.slice(0, start) + replacement + text.slice(end);
    if (after.length > 128000) throw new Error("Edit exceeds document limit");
    this.previews.set(proposed.toString(), after);
    try {
      await vscode.commands.executeCommand("vscode.diff", document.uri, proposed, "Review " + path, { preview: true });
      unchanged();
      const choice = await vscode.window.showInformationMessage("Apply the proposed change to " + path + "?", "Apply", "Discard");
      if (choice !== "Apply") throw new Error("Declined");
      unchanged();
      const editor = await vscode.window.showTextDocument(document);
      unchanged();
      await this.reply(event.id, "claim");
      unchanged();
      const range = new vscode.Range(document.positionAt(start), document.positionAt(end));
      if (!await editor.edit(builder => builder.replace(range, replacement))) throw new Error("Edit rejected");
      if (document.isClosed || document.getText() !== after) throw new Error("Check document after edit");
      this.review.record(event, { path, document, before: text, after, version: document.version }, version);
      return "Applied the reviewed edit to the open document.";
    } finally { this.previews.delete(proposed.toString()); }
  }
}
