import * as vscode from "vscode";
import type { ImageAttachment, WebviewToHandlerMessage } from "@/contracts";
import { getApiOrigin } from "@/shared/security/ApiOrigin";
import { runtimeCredential } from "@/infrastructure/deepseek/client/RuntimeTransport";
import { ImageAttachmentController } from "./ImageAttachmentController";
import { createContextFile } from "./AttachmentSelectionController";
import { captureCurrentWorkspaceBinding } from "../workspace";

type Upload = Extract<WebviewToHandlerMessage, { type: "selectAttachments" | "uploadClipboardImage" | "deleteImageAttachment" }>;

export class RuntimeAttachments {
  private config?: { baseUrl: string; privacyMinimizeData: boolean };
  private readonly images: ImageAttachmentController;
  private readonly uploaded = new Map<string, ImageAttachment>();

  constructor(context: vscode.ExtensionContext) {
    this.images = new ImageAttachmentController(context, {
      load: () => {
        if (!this.config) throw new Error("Settings unavailable");
        return this.config;
      },
      waitForPendingWrites: async () => {
        if (!this.config) throw new Error("Settings unavailable");
      },
    }, {
      getApiKey: async baseUrl => {
        if (baseUrl !== this.config?.baseUrl) throw new Error("Provider changed");
        return runtimeCredential(getApiOrigin(baseUrl));
      },
    });
  }

  get root() { return this.images.cacheRoot; }

  update(config: { baseUrl: string; privacyMinimizeData: boolean }): void {
    this.config = config;
  }

  preview(view: vscode.WebviewView, attachment: ImageAttachment): void {
    if (/^[0-9a-f-]{36}\.(jpg|png|gif|webp)$/.test(attachment.cacheFileName)) {
      attachment.previewUri = view.webview.asWebviewUri(this.images.getCacheUri(attachment.cacheFileName)).toString();
    }
  }

  async handle(message: Upload, view: vscode.WebviewView): Promise<void> {
    const { requestId } = message;
    if (message.type === "deleteImageAttachment") {
      const fileId = message.attachment.fileId;
      const owned = this.uploaded.get(fileId);
      let success = false;
      if (owned && owned.id === message.attachment.id) {
        try {
          await this.images.delete(owned);
          this.uploaded.delete(fileId);
          success = true;
        } catch { success = false; }
      }
      await view.webview.postMessage({ type: "imageAttachmentDeleted", requestId, fileId, success });
      return;
    }
    try {
      let attachments: ImageAttachment[];
      if (message.type === "uploadClipboardImage") {
        attachments = [await this.images.uploadClipboard(view.webview, message)];
      } else {
        const selected = await vscode.window.showOpenDialog({ canSelectMany: true, canSelectFolders: false,
          title: "Attach text or upload images to the configured provider", openLabel: "Attach" });
        const result = await this.images.classifyAndUpload(view.webview, selected ?? []);
        attachments = result.attachments;
        const binding = captureCurrentWorkspaceBinding();
        const files = [];
        for (const uri of result.contextUris.slice(0, 10)) {
          const file = await createContextFile(uri, binding).catch(() => undefined);
          if (file) files.push(file);
        }
        if (files.length) await view.webview.postMessage({ type: "contextFilesSelected", files });
      }
      for (const attachment of attachments) this.uploaded.set(attachment.fileId, attachment);
      await view.webview.postMessage({ type: "imageAttachmentsSelected", requestId, attachments });
    } catch {
      await view.webview.postMessage({ type: "imageAttachmentsSelected", requestId, attachments: [],
        error: "Could not attach the selected files. Check the provider and file size." });
    }
  }
}
