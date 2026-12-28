import { randomUUID } from "node:crypto";
import * as vscode from "vscode";
import type { WebviewToHandlerMessage } from "@/contracts";

type Review = Extract<WebviewToHandlerMessage, {
  type: "reviewWorkspaceTurn" | "getWorkspaceTurn" | "revertWorkspaceTurn" | "openFileDiff";
}>;
interface Change {
  path: string;
  document: vscode.TextDocument;
  before: string;
  after: string;
  version: number;
}
interface Turn {
  revision: string;
  changes: Map<string, Change>;
  reverted: boolean;
  conflict: boolean;
}

// Only the editor owns unsaved document versions. No path is reopened during recovery.
export class RuntimeTurnReview implements vscode.Disposable {
  private readonly turns = new Map<string, Turn>();
  private readonly previews = new Map<string, string>();
  private readonly registration = vscode.workspace.registerTextDocumentContentProvider("ydsa-turn", {
    provideTextDocumentContent: uri => this.previews.get(uri.toString()) ?? "",
  });

  constructor(private readonly revision: () => string | undefined, private readonly idle: () => boolean) {}

  record(operation: { conversationId: string; generationId: string; revision: string },
    change: Change, previousVersion: number): void {
    const key = JSON.stringify([operation.conversationId, operation.generationId]);
    const turn = this.turns.get(key) ?? {
      revision: operation.revision, changes: new Map<string, Change>(), reverted: false, conflict: false,
    };
    const previous = turn.changes.get(change.path);
    if (previous && (previous.document !== change.document || previous.version !== previousVersion ||
        previous.after !== change.before)) turn.conflict = true;
    turn.changes.set(change.path, { ...change, before: previous?.before ?? change.before });
    this.turns.set(key, turn);
    let remaining = 8_000_000;
    for (const [id, entry] of [...this.turns].reverse()) {
      for (const item of entry.changes.values()) remaining -= item.before.length + item.after.length;
      if (remaining < 0) this.turns.delete(id);
    }
  }

  async handle(message: Review, view: vscode.WebviewView): Promise<void> {
    const { conversationId, generationId } = message;
    const turn = this.turns.get(JSON.stringify([conversationId, generationId]));
    const paths = turn ? [...turn.changes.keys()] : [];
    let error: string | undefined;
    try {
      if (!turn || turn.revision !== this.revision()) throw new Error();
      if (message.type === "revertWorkspaceTurn") {
        if (turn.reverted || turn.conflict || !this.idle()) throw new Error();
        const choice = await vscode.window.showWarningMessage("Revert reviewed edits in open documents?",
          { modal: true, detail: JSON.stringify(paths) }, "Revert");
        if (choice === "Revert") {
          if (!this.idle() || this.revision() !== turn.revision || turn.reverted || turn.conflict) throw new Error();
          const edits = new vscode.WorkspaceEdit();
          for (const { document, version, after, before } of turn.changes.values()) {
            if (document.isClosed || document.version !== version || document.getText() !== after) throw new Error();
            edits.replace(document.uri, new vscode.Range(document.positionAt(0), document.positionAt(after.length)), before);
          }
          if (!await vscode.workspace.applyEdit(edits)) throw new Error();
          turn.reverted = true;
        }
      } else if (message.type === "reviewWorkspaceTurn" || message.type === "openFileDiff") {
        const path = message.path ?? await vscode.window.showQuickPick(paths);
        if (path) {
          const change = turn.changes.get(path);
          if (!change || this.revision() !== turn.revision) throw new Error();
          const left = vscode.Uri.parse("ydsa-turn:/" + randomUUID());
          const right = vscode.Uri.parse("ydsa-turn:/" + randomUUID());
          this.previews.set(left.toString(), change.before);
          this.previews.set(right.toString(), change.after);
          try { await vscode.commands.executeCommand("vscode.diff", left, right, path, { preview: true }); }
          finally {
            this.previews.delete(left.toString());
            this.previews.delete(right.toString());
          }
        }
      }
    } catch { error = "Review unavailable or document changed. No further edits were attempted."; }
    if (message.type === "openFileDiff") {
      if (error) void vscode.window.showWarningMessage(error);
      return;
    }
    await view.webview.postMessage({ type: "workspaceTurn", requestId: message.requestId,
      conversationId, generationId, paths, reverted: turn?.reverted ?? false, error });
  }

  clear(): void { this.turns.clear(); }
  dispose(): void { this.clear(); this.registration.dispose(); }
}
