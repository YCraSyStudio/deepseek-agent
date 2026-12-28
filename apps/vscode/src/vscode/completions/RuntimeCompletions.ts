import { request } from "node:http";
import * as vscode from "vscode";

type Source = "editor" | "chat";
type Features = {
  betaFeaturesEnabled?: boolean;
  editorSuggestionsEnabled?: boolean;
  chatSuggestionsEnabled?: boolean;
};

export class RuntimeCompletions {
  private features: Features = {};
  private readonly pending = new Map<string, AbortController>();

  constructor(private readonly socketPath: string) {}

  update(config: Features): void {
    this.dispose();
    this.features = config;
  }

  dispose(): void {
    for (const controller of this.pending.values()) controller.abort();
    this.pending.clear();
  }

  enabled(source: Source): boolean {
    return vscode.workspace.isTrusted && this.features.betaFeaturesEnabled === true &&
      (source === "editor" ? this.features.editorSuggestionsEnabled : this.features.chatSuggestionsEnabled) === true;
  }

  async suggest(source: Source, prefix: string, suffix: string, signal?: AbortSignal): Promise<string> {
    if (!this.enabled(source) || !prefix.trim()) return "";
    return this.generate(source, prefix.slice(-12000), suffix.slice(0, 4000), "", "", signal);
  }

  edit(action: "complete" | "refactor", text: string, language: string, before: string, after: string, signal: AbortSignal) {
    return this.generate(action, before.slice(-12000), after.slice(0, 4000), text, language, signal);
  }

  private async generate(action: string, prefix: string, suffix: string, target: string, language: string, external?: AbortSignal) {
    if (!vscode.workspace.isTrusted) throw new Error("Trust the workspace before requesting an edit.");
    this.pending.get(action)?.abort();
    const controller = new AbortController();
    this.pending.set(action, controller);
    const signal = AbortSignal.any([controller.signal, AbortSignal.timeout(45000), ...(external ? [external] : [])]);
    try {
      const result = await new Promise<string>((resolve, reject) => {
        const req = request({
          socketPath: this.socketPath, path: "/api/editor/completion", method: "POST", signal,
          headers: { "Content-Type": "application/json", "X-YcraSy-Client": "extension" },
        }, (res) => {
          let body = "";
          res.setEncoding("utf8");
          res.on("error", reject);
          res.on("data", (chunk: string) => {
            body += chunk;
            if (body.length > 1048576) res.destroy(new Error("Editor response exceeded the size limit."));
          });
          res.on("end", () => {
            try {
              const data = JSON.parse(body) as { text?: unknown; error?: unknown };
              if (res.statusCode === 200 && typeof data.text === "string") resolve(data.text);
              else reject(new Error(typeof data.error === "string" ? data.error : "Editor request failed."));
            } catch { reject(new Error("The runtime could not complete the editor request.")); }
          });
        });
        req.on("error", reject);
        req.end(JSON.stringify({ action, prefix, suffix, target, language }));
      });
      signal.throwIfAborted();
      if (!vscode.workspace.isTrusted) throw new Error("Workspace trust changed.");
      return result;
    } finally {
      if (this.pending.get(action) === controller) this.pending.delete(action);
    }
  }
}
