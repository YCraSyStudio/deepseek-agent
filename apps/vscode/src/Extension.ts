import type { ExtensionContext } from "vscode";
import { window } from "vscode";
import { configureUserDataDirectory } from "@/infrastructure/persistence/UserDataPaths";
import { shutdownOwnedProcesses } from "@/infrastructure/tools/builtins/terminal/ShellExecution";
import { initializeLogger, logError } from "@/shared/logging/Logger";
import { syncRuntimeCredentials } from "@/vscode/storage/RuntimeCredentialSync";
import { getConfiguredStorageDirectory } from "@/vscode/storage/StorageLocation";
import { registerRuntimeView } from "@/vscode/webviews/RuntimeView";

export async function activate(context: ExtensionContext): Promise<void> {
  const diagnostics = window.createOutputChannel("YCraSy DeepSeek Agent");
  context.subscriptions.push(initializeLogger(diagnostics, "info"));
  context.globalState.setKeysForSync([]);
  configureUserDataDirectory(getConfiguredStorageDirectory(context));
  await syncRuntimeCredentials(context).catch(() => {
    logError("[Storage] Provider credential import pending. Original credentials retained.");
  });
  registerRuntimeView(context);
}

export async function deactivate(): Promise<void> {
  await shutdownOwnedProcesses();
}
