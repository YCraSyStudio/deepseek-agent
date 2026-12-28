import {
  openCustomizationFile,
  watchCustomizationFiles,
} from "@/vscode/configuration/CustomizationFiles";
import * as vscode from "vscode";
import { redactSensitiveText } from "@/shared/security/Redaction";
import { ensureGlobalInstructionsFile } from "@/infrastructure/persistence/GlobalInstructionsFile";
import { ensureWorkspaceInstructionsFile } from "@/infrastructure/persistence/WorkspaceInstructionsFile";

export interface InstructionSettings {
  load(): { interfaceLanguage: string; includeHomeAgents: boolean };
  waitForPendingWrites(): Promise<void>;
}

export class WorkspaceInstructions {
  private workspaceInstructionsRevision = 0;
  constructor(private readonly settings: InstructionSettings) {}

  watchWorkspaceInstructions(view: vscode.WebviewView): vscode.Disposable {
    return watchCustomizationFiles(
      view,
      () =>
        (vscode.workspace.workspaceFolders ?? [])
          .filter((folder) => folder.uri.scheme === "file")
          .map((folder) => ({ directory: folder.uri, pattern: "AGENTS.md" })),
      () => {
        void this.postWorkspaceInstructions(view);
      },
    );
  }

  async postWorkspaceInstructions(view: vscode.WebviewView): Promise<void> {
    const revision = ++this.workspaceInstructionsRevision;
    try {
      const roots = await Promise.all(
        (vscode.workspace.workspaceFolders ?? [])
          .filter((folder) => folder.uri.scheme === "file")
          .map(async (folder) => {
            let exists = false;
            try {
              const info = await vscode.workspace.fs.stat(
                vscode.Uri.joinPath(folder.uri, "AGENTS.md"),
              );
              exists = (info.type & vscode.FileType.File) !== 0;
            } catch (error) {
              if (
                !(error instanceof vscode.FileSystemError && error.code === "FileNotFound") &&
                (error as NodeJS.ErrnoException).code !== "ENOENT"
              ) {
                throw error;
              }
            }
            return { uri: folder.uri.toString(), name: folder.name, exists };
          }),
      );
      if (revision !== this.workspaceInstructionsRevision) {
        return;
      }
      const active = vscode.window.activeTextEditor?.document.uri;
      await view.webview.postMessage({
        type: "workspaceInstructions",
        roots,
        preferredRootUri: active
          ? vscode.workspace.getWorkspaceFolder(active)?.uri.toString()
          : undefined,
      });
    } catch (error) {
      if (revision === this.workspaceInstructionsRevision) {
        await view.webview.postMessage({
          type: "workspaceInstructions",
          roots: [],
          error: redactSensitiveText(error),
        });
      }
    }
  }

  async _openWorkspaceInstructions(
    requestId: string,
    rootUri: string,
    view: vscode.WebviewView,
  ): Promise<void> {
    try {
      const folder = vscode.workspace.workspaceFolders?.find(
        (item) => item.uri.scheme === "file" && item.uri.toString() === rootUri,
      );
      if (!folder) {
        throw new Error("Select a currently open local workspace folder.");
      }
      const language = this.settings.load().interfaceLanguage;
      const file = await ensureWorkspaceInstructionsFile(
        folder.uri.fsPath,
        language === "auto" ? vscode.env.language : language,
      );
      await openCustomizationFile(file);
      await this.postWorkspaceInstructions(view);
      await view.webview.postMessage({
        type: "openWorkspaceInstructionsResult",
        requestId,
        success: true,
      });
    } catch (error) {
      await view.webview.postMessage({
        type: "openWorkspaceInstructionsResult",
        requestId,
        success: false,
        error: redactSensitiveText(error),
      });
    }
  }

  async _openGlobalAgents(requestId: string, view: vscode.WebviewView): Promise<void> {
    try {
      await this.settings.waitForPendingWrites();
      if (!this.settings.load().includeHomeAgents) {
        throw new Error(
          "Enable global AGENTS.md instructions before opening the customization file.",
        );
      }
      const file = await ensureGlobalInstructionsFile();
      await openCustomizationFile(file);
      await view.webview.postMessage({ type: "openGlobalAgentsResult", requestId, success: true });
    } catch (error) {
      await view.webview.postMessage({
        type: "openGlobalAgentsResult",
        requestId,
        success: false,
        error: redactSensitiveText(error),
      });
    }
  }
}
