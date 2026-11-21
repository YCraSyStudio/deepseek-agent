import type { WorkspaceReference } from "@webview/workspace/WorkspaceWorkbench";
import { useChatClipboard } from "./hooks/UseChatClipboard";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import "./ChatView.css";
import "@vscode/codicons/dist/codicon.css";
import { InputCtrls, InputFooter, MessagesSection, RunningTasks } from "./sections";
import { useChatConfig } from "./hooks";
import WorkspaceMismatchModal from "@webview/components/shared/workspaceMismatchModal/WorkspaceMismatchModal";
import type { ApiKeyStatus, ChatMessage, ContextCompactionResult } from "./ChatViewTypes";
import { getVsCodeApi } from "@webview/VsCodeApi";
import type {
  ContextWindowStatus,
  Conversation,
  HandlerToWebviewMessage,
  ImageAttachment,
  PermissionMode,
  QueuedGenerationMessage,
  ReferencedFile,
  RunningTaskInfo,
  WorkspaceContextStatus,
} from "@/contracts";
import { t } from "@webview/i18n";
import { beginNavigationRequest, isLatestNavigationRequest } from "@webview/NavigationRequests";
import { ClipboardUploads, type PendingImagePreview } from "./model/ClipboardUploads";
import {
  summarizeConversationUsage,
  type ConversationUsageSnapshot,
  type UsageCurrency,
} from "@/shared/usage/Usage";
import {
  submitChatDraft,
  useChatCommandMessages,
  type PendingChatRequest,
} from "./hooks/UseChatCommandMessages";
import { insertImageReference } from "./utils/ImageReference";
import {
  getSavedChatState,
  getChatDraft,
  saveChatDraft,
  savePendingDraftImages,
  restorePendingDraftImages,
  hydrateDraftAttachments,
  persistDraftAttachments,
  clearSavedChatState,
  mergeReferencedFiles,
  referenceIdentity,
} from "./model/PersistentChatState";

interface IncognitoChatViewState {
  schemaVersion: 3;
  mode: "incognito";
}

interface ChatViewProps {
  loadedConversation?: Conversation | null;
  conversationUsage?: ConversationUsageSnapshot;
  contextWindow?: ContextWindowStatus;
  navigationPending?: boolean;
  earlierMessagesLoaded?: number;
  onCancelWorkspaceMismatch?: () => void;
  workspaceReference?: WorkspaceReference;
  onWorkspaceReferenceHandled?: () => void;
}

interface WorkspaceMismatch {
  conversationId: string;
  workspaceName: string;
}

function ChatView({
  loadedConversation,
  conversationUsage,
  contextWindow,
  navigationPending = false,
  earlierMessagesLoaded = 0,
  onCancelWorkspaceMismatch,
  workspaceReference,
  onWorkspaceReferenceHandled,
}: ChatViewProps) {
  const [apiKeyStatus, setApiKeyStatus] = useState<ApiKeyStatus>("missing");
  const [isProcessing, setIsProcessing] = useState(false);
  const [draft, setDraft] = useState("");
  const [referencedFiles, setReferencedFiles] = useState<ReferencedFile[]>([]);
  const clipboardUploads = useRef(new ClipboardUploads((uri) => URL.revokeObjectURL(uri)));
  const [pendingImages, setPendingImages] = useState<PendingImagePreview[]>([]);
  const [isUploadingImages, setIsUploadingImages] = useState(false);
  const [imageAttachments, setImageAttachments] = useState<ImageAttachment[]>([]);
  const [messages, setMessages] = useState<ChatMessage[]>(loadedConversation?.messages ?? []);
  const [conversationId, setConversationId] = useState<string | undefined>(loadedConversation?.id);
  const [stateHydrated, setStateHydrated] = useState(false);
  const [attachmentsHydrated, setAttachmentsHydrated] = useState(false);
  const [activeGenerationId, setActiveGenerationId] = useState<string | undefined>();
  const [recoveredDrafts, setRecoveredDrafts] = useState<QueuedGenerationMessage[]>([]);
  const [workspaceContext, setWorkspaceContext] = useState<WorkspaceContextStatus>();
  const [workspaceMismatch, setWorkspaceMismatch] = useState<WorkspaceMismatch | null>(null);
  const [runningTasks, setRunningTasks] = useState<RunningTaskInfo[]>([]);
  const [stoppingTasks, setStoppingTasks] = useState<ReadonlySet<string>>(new Set());
  const conversationIdRef = useRef(conversationId);
  const activeGenerationIdRef = useRef(activeGenerationId);
  const pendingRequestsRef = useRef(new Map<string, PendingChatRequest>());
  const getGenerationScope = useCallback(
    () => ({
      conversationId: conversationIdRef.current,
      activeGenerationId: activeGenerationIdRef.current,
    }),
    [],
  );
  const draftRef = useRef(draft);
  const draftEditedRef = useRef(false);
  const referencedFilesRef = useRef(referencedFiles);
  const imageAttachmentsRef = useRef(imageAttachments);
  const [requestError, setRequestError] = useState<string>();
  const [hostUsage, setHostUsage] = useState(conversationUsage);
  const [contextWindowStatus, setContextWindowStatus] = useState(contextWindow);
  const [compaction, setCompaction] = useState<{
    pending: boolean;
    result?: ContextCompactionResult;
  }>({ pending: false });
  const compactionRequestRef = useRef<string | undefined>(undefined);
  const initialConfigHandledRef = useRef(false);
  const savedDraftIdRef = useRef<string | undefined>(loadedConversation?.id);
  const restorationRequestRef = useRef<string | undefined>(undefined);
  const workspaceRequestIdRef = useRef<string | undefined>(undefined);
  const workspaceMismatchRef = useRef<string | undefined>(undefined);

  const textareaRef = useRef<HTMLTextAreaElement | null>(null);
  const usageSummary = useMemo(() => {
    if (hostUsage) {
      return { total: hostUsage.total, byModel: hostUsage.byModel };
    }
    return summarizeConversationUsage(messages);
  }, [hostUsage, messages]);

  const handleContextWindowUpdated = useCallback((next: ContextWindowStatus) => {
    setContextWindowStatus(next);
  }, []);

  const handleContextCompactionResult = useCallback(
    (result: ContextCompactionResult & { requestId: string }) => {
      if (compactionRequestRef.current !== result.requestId) {
        return;
      }
      compactionRequestRef.current = undefined;
      setCompaction({
        pending: false,
        result: { status: result.status, freedTokens: result.freedTokens, error: result.error },
      });
      if (result.status === "compacted") {
        setMessages((current) => [
          ...current,
          { id: crypto.randomUUID(), role: "context", content: "" },
        ]);
      }
    },
    [],
  );

  const handleCompactContext = useCallback(() => {
    const vscode = getVsCodeApi();
    if (!vscode || compactionRequestRef.current !== undefined) {
      return;
    }
    const requestId = crypto.randomUUID();
    compactionRequestRef.current = requestId;
    setCompaction({ pending: true });
    vscode.postMessage({
      type: "compactContext",
      requestId,
      conversationId: conversationIdRef.current,
    });
  }, []);

  useEffect(() => {
    conversationIdRef.current = conversationId;
  }, [conversationId]);

  useEffect(() => {
    activeGenerationIdRef.current = activeGenerationId;
  }, [activeGenerationId]);

  useEffect(() => {
    draftRef.current = draft;
  }, [draft]);

  useEffect(() => {
    referencedFilesRef.current = referencedFiles;
  }, [referencedFiles]);

  useEffect(() => {
    imageAttachmentsRef.current = imageAttachments;
  }, [imageAttachments]);

  const {
    selectedModel,
    reasoning,
    permissionMode,
    historyEnabled,
    isPermissionUpdatePending,
    configUpdateError,
    selectedModelRef,
    reasoningRef,
    applySavedConfig,
    applyConfigUpdateResult,
    handleReasoningChange,
    handleModelChange,
    handlePermissionModeChange,
    usageBreakdown,
    usageCostCurrency,
  } = useChatConfig();

  const handleConfigLoaded = useMemo(
    () =>
      (config: {
        revision: number;
        reasoning?: string;
        model?: string;
        permissionMode?: PermissionMode;
        historyEnabled?: boolean;
        usageBreakdown?: boolean;
        usageCostCurrency?: UsageCurrency;
      }) => {
        applySavedConfig(config, config.revision);
      },
    [applySavedConfig],
  );

  const handleModelChanged = useMemo(
    () => (modelId: string) => {
      applySavedConfig({ model: modelId });
    },
    [applySavedConfig],
  );

  const clipboard = useChatClipboard(getVsCodeApi());

  const focusInput = useCallback(() => {
    textareaRef.current?.focus();
  }, []);

  const handleReferenceImage = useCallback((number: number) => {
    const input = textareaRef.current;
    const start = input?.selectionStart ?? draftRef.current.length;
    const end = input?.selectionEnd ?? start;
    const { text, caret } = insertImageReference(
      draftRef.current,
      start,
      end,
      t("chat.imageReference", { number }),
    );
    setDraft(text);
    requestAnimationFrame(() => {
      textareaRef.current?.focus();
      textareaRef.current?.setSelectionRange(caret, caret);
    });
  }, []);

  const handleSend = (
    text: string,
    clientRequestId: string,
    submittedImages?: ImageAttachment[],
  ) => {
    pendingRequestsRef.current.set(clientRequestId, {
      text,
      references: [...referencedFilesRef.current],
      images: [...(submittedImages ?? imageAttachmentsRef.current)],
      referenceIds: referencedFilesRef.current.map(referenceIdentity),
      imageIds: (submittedImages ?? imageAttachmentsRef.current).map((attachment) => attachment.id),
    });
    submitChatDraft(
      clientRequestId,
      {
        activeGenerationId: activeGenerationIdRef,
        conversationId: conversationIdRef,
        draft: draftRef,
        imageAttachments: imageAttachmentsRef,
        referencedFiles: referencedFilesRef,
        pendingRequests: pendingRequestsRef,
        workspaceRequestId: workspaceRequestIdRef,
      },
      {
        setActiveGenerationId,
        setConversationId,
        setDraft,
        setImageAttachments,
        setIsProcessing,
        setMessages,
        setRecoveredDrafts,
        setReferencedFiles,
        setRequestError,
        setWorkspaceContext,
      },
    );
    persistSubmittedDraft();
    setRequestError(undefined);
  };

  const removeFile = useCallback((index: number) => {
    setReferencedFiles((files) => files.filter((_, i) => i !== index));
  }, []);

  const removeImageAttachment = useCallback((attachment: ImageAttachment) => {
    imageAttachmentsRef.current = imageAttachmentsRef.current.filter(
      (item) => item.id !== attachment.id,
    );
    setImageAttachments((items) => items.filter((item) => item.id !== attachment.id));
    getVsCodeApi()?.postMessage({
      type: "deleteImageAttachment",
      requestId: crypto.randomUUID(),
      attachment,
    });
  }, []);

  const appendReferencedFiles = useCallback((files: ReferencedFile[]) => {
    setReferencedFiles((currentFiles) => mergeReferencedFiles(currentFiles, files));
    requestAnimationFrame(focusInput);
  }, []);

  useEffect(() => {
    if (!workspaceReference || !stateHydrated) {
      return;
    }
    const binding = workspaceContext?.binding;
    const folder = binding?.folders.find(
      (candidate) => candidate.uri === workspaceReference.rootUri,
    );
    if (!binding || !folder || workspaceContext?.state !== "connected") {
      setRequestError(t("workspace.referenceUnavailable"));
    } else {
      const prefix = binding.folders.length > 1 ? folder.alias + "/" : "";
      appendReferencedFiles([
        {
          path: "./" + prefix + workspaceReference.path,
          name: workspaceReference.path.split("/").at(-1),
          type: "file",
          content: workspaceReference.content,
          scope: "workspace",
          rootUri: folder.uri,
          bindingRevision: binding.revision,
        },
      ]);
    }
    onWorkspaceReferenceHandled?.();
  }, [
    appendReferencedFiles,
    onWorkspaceReferenceHandled,
    stateHydrated,
    workspaceContext,
    workspaceReference,
  ]);

  const handlePendingImage = useCallback((preview: PendingImagePreview) => {
    clipboardUploads.current.add(preview);
    setPendingImages(clipboardUploads.current.previews());
  }, []);

  const removePendingImage = useCallback((requestId: string) => {
    clipboardUploads.current.remove(requestId);
    setPendingImages(clipboardUploads.current.previews());
  }, []);

  const resolveImageUpload = useCallback(
    (requestId: string, attachments: ImageAttachment[], error?: string) => {
      const result = clipboardUploads.current.complete(requestId, attachments, error);
      setPendingImages(clipboardUploads.current.previews());
      imageAttachmentsRef.current = [...imageAttachmentsRef.current, ...result.accepted].slice(
        0,
        8,
      );
      for (const attachment of result.discarded) {
        getVsCodeApi()?.postMessage({
          type: "deleteImageAttachment",
          requestId: crypto.randomUUID(),
          attachment,
        });
      }
      return result.accepted;
    },
    [],
  );

  const prepareImages = useCallback(async () => {
    setIsUploadingImages(true);
    const uploads = clipboardUploads.current;
    try {
      const preparation = uploads.uploadSelected(async (preview) => {
        if (!preview.file) {
          throw new Error("The pasted image is no longer available.");
        }
        const bytes = new Uint8Array(await preview.file.arrayBuffer());
        const chunks: string[] = [];
        for (let offset = 0; offset < bytes.length; offset += 0x8000) {
          chunks.push(String.fromCharCode(...bytes.subarray(offset, offset + 0x8000)));
        }
        getVsCodeApi()?.postMessage({
          type: "uploadClipboardImage",
          requestId: preview.requestId,
          name: preview.name,
          mediaType: preview.file.type,
          size: preview.file.size,
          dataBase64: btoa(chunks.join("")),
        });
      });
      return await preparation;
    } finally {
      setIsUploadingImages(false);
      setPendingImages(uploads.previews());
    }
  }, []);

  useEffect(() => {
    const uploads = clipboardUploads.current;
    return () => {
      uploads.dispose();
      // Keep only a cleanup listener for uploads removed during navigation.
      if (!uploads.outstanding) {
        return;
      }
      const cleanup = (event: MessageEvent) => {
        if (event.data.type !== "imageAttachmentsSelected") {
          return;
        }
        const result = uploads.complete(event.data.requestId, event.data.attachments);
        for (const attachment of result.discarded) {
          getVsCodeApi()?.postMessage({
            type: "deleteImageAttachment",
            requestId: crypto.randomUUID(),
            attachment,
          });
        }
        if (!uploads.outstanding) {
          window.removeEventListener("message", cleanup);
        }
      };
      window.addEventListener("message", cleanup);
    };
  }, []);

  const canSend = useMemo(() => {
    const trimmedDraft = draft.trim();
    const workspaceReady =
      workspaceContext?.state === "connected" || workspaceContext?.state === "empty";
    return (
      stateHydrated &&
      (historyEnabled === false || attachmentsHydrated) &&
      !isUploadingImages &&
      !navigationPending &&
      !isPermissionUpdatePending &&
      (trimmedDraft.length > 0 || imageAttachments.length > 0 || pendingImages.length > 0) &&
      apiKeyStatus === "configured" &&
      workspaceReady
    );
  }, [
    draft,
    imageAttachments,
    pendingImages.length,
    isUploadingImages,
    apiKeyStatus,
    isPermissionUpdatePending,
    navigationPending,
    workspaceContext,
    stateHydrated,
    historyEnabled,
    attachmentsHydrated,
  ]);

  useEffect(() => {
    focusInput();
  }, []);

  useEffect(() => {
    const requestId = crypto.randomUUID();
    workspaceRequestIdRef.current = requestId;
    getVsCodeApi()?.postMessage({ type: "getWorkspaceContext", requestId, conversationId });
  }, [conversationId]);

  const handleStopRunningTask = useCallback(
    (task: RunningTaskInfo) => {
      setStoppingTasks((current) => new Set(current).add(task.id));
      getVsCodeApi()?.postMessage({
        type: "stopRunningTask",
        requestId: crypto.randomUUID(),
        conversationId,
        sessionId: task.id,
      });
    },
    [conversationId],
  );

  useEffect(() => {
    setRunningTasks([]);
    setStoppingTasks(new Set());
    getVsCodeApi()?.postMessage({ type: "getRunningTasks", conversationId });
    const handleRunningTasks = (event: MessageEvent<HandlerToWebviewMessage>) => {
      const message = event.data;
      if (message.type === "requestRejected") {
        if (message.action === "stopRunningTask") {
          setStoppingTasks(new Set());
        }
        return;
      }
      if (message.type !== "runningTasks") {
        return;
      }
      if (conversationId !== undefined && message.conversationId !== conversationId) {
        return;
      }
      setRunningTasks(message.tasks);
      setStoppingTasks(new Set());
    };
    window.addEventListener("message", handleRunningTasks);
    return () => window.removeEventListener("message", handleRunningTasks);
  }, [conversationId]);

  useEffect(() => {
    if (
      !conversationId ||
      !loadedConversation ||
      loadedConversation.id !== conversationId ||
      (workspaceContext?.state !== "changed" && workspaceContext?.state !== "disconnected")
    ) {
      workspaceMismatchRef.current = undefined;
      setWorkspaceMismatch(null);
      return;
    }
    const mismatch = `${conversationId}:${workspaceContext.binding.revision}`;
    if (workspaceMismatchRef.current === mismatch) {
      return;
    }
    workspaceMismatchRef.current = mismatch;
    setWorkspaceMismatch({
      conversationId,
      workspaceName: workspaceContext.binding.name,
    });
  }, [conversationId, workspaceContext, loadedConversation]);

  useEffect(() => {
    const handleRestorationResult = (event: MessageEvent<HandlerToWebviewMessage>) => {
      const message = event.data;
      if (
        message.type !== "historyError" ||
        !message.requestId ||
        message.requestId !== restorationRequestRef.current
      ) {
        return;
      }
      restorationRequestRef.current = undefined;
      if (!isLatestNavigationRequest(message.requestId)) {
        return;
      }
      setRequestError(message.error);
      if (message.error === "Conversation not found") {
        conversationIdRef.current = undefined;
        setConversationId(undefined);
      }
    };
    window.addEventListener("message", handleRestorationResult);
    return () => window.removeEventListener("message", handleRestorationResult);
  }, []);

  useEffect(() => {
    if (historyEnabled === undefined) {
      return;
    }
    let cancelled = false;
    const vscode = getVsCodeApi();
    const restore = async () => {
      if (!initialConfigHandledRef.current) {
        initialConfigHandledRef.current = true;
        if (historyEnabled) {
          const requestedId = loadedConversation?.id ?? getSavedChatState()?.conversationId;
          let restoredFromStorage = true;
          try {
            await hydrateDraftAttachments(requestedId, () => !cancelled);
          } catch {
            restoredFromStorage = false;
            if (!cancelled) {
              setRequestError(t("chat.draftAttachmentsSaveFailed"));
            }
          }
          if (cancelled) {
            return;
          }
          const savedState = getChatDraft(requestedId);
          if (
            savedState &&
            (!loadedConversation || savedState.conversationId === loadedConversation.id)
          ) {
            if (!draftEditedRef.current) {
              setDraft(savedState.draft);
            }
            setReferencedFiles((current) =>
              mergeReferencedFiles(savedState.referencedFiles, current),
            );
            setImageAttachments(savedState.imageAttachments);
            savedDraftIdRef.current = savedState.conversationId;
            conversationIdRef.current = savedState.conversationId;
            setConversationId(savedState.conversationId);
            try {
              if (cancelled) {
                return;
              }
              for (const preview of restorePendingDraftImages(savedState.conversationId)) {
                clipboardUploads.current.add(preview);
              }
              setPendingImages(clipboardUploads.current.previews());
              const restored = getChatDraft(savedState.conversationId);
              if (restored) {
                setReferencedFiles((current) =>
                  mergeReferencedFiles(current, restored.referencedFiles),
                );
              }
              setAttachmentsHydrated(restoredFromStorage);
            } catch {
              if (!cancelled) {
                setRequestError(t("chat.draftAttachmentsSaveFailed"));
              }
            }
            if (cancelled) {
              return;
            }
            if (!loadedConversation && savedState.conversationId) {
              const requestId = beginNavigationRequest();
              restorationRequestRef.current = requestId;
              vscode?.postMessage({
                type: "loadConversation",
                requestId,
                id: savedState.conversationId,
              });
            }
          } else {
            setAttachmentsHydrated(restoredFromStorage);
          }
        }
      }
      if (cancelled) {
        return;
      }
      if (!historyEnabled) {
        clearSavedChatState();
        vscode?.setState<IncognitoChatViewState>({ schemaVersion: 3, mode: "incognito" });
      }
      setStateHydrated(true);
    };
    void restore();
    return () => {
      cancelled = true;
    };
  }, [historyEnabled, loadedConversation]);

  useEffect(() => {
    const report = () => setRequestError(t("chat.draftAttachmentsSaveFailed"));
    window.addEventListener("draft-attachments-error", report);
    return () => window.removeEventListener("draft-attachments-error", report);
  }, []);

  useEffect(() => {
    const vscode = getVsCodeApi();
    if (
      !stateHydrated ||
      historyEnabled === undefined ||
      (historyEnabled && !attachmentsHydrated)
    ) {
      return;
    }
    if (!historyEnabled) {
      vscode?.setState<IncognitoChatViewState>({ schemaVersion: 3, mode: "incognito" });
      return;
    }
    saveChatDraft(
      {
        schemaVersion: 5,
        mode: "persistent",
        draft,
        referencedFiles,
        imageAttachments,
        conversationId,
      },
      { conversationId: savedDraftIdRef.current },
    );
    savedDraftIdRef.current = conversationId;
    savePendingDraftImages(conversationId, pendingImages);
  }, [
    draft,
    referencedFiles,
    imageAttachments,
    pendingImages,
    conversationId,
    historyEnabled,
    stateHydrated,
    attachmentsHydrated,
  ]);

  useEffect(() => {
    if (!stateHydrated || !attachmentsHydrated || !historyEnabled) {
      return;
    }
    void persistDraftAttachments(conversationId).catch(() =>
      setRequestError(t("chat.draftAttachmentsSaveFailed")),
    );
  }, [
    pendingImages,
    referencedFiles,
    conversationId,
    stateHydrated,
    attachmentsHydrated,
    historyEnabled,
  ]);

  useEffect(() => {
    if (stateHydrated) {
      getVsCodeApi()?.postMessage({ type: "getGenerationSnapshot" });
    }
  }, [stateHydrated]);

  const handleConfirmWorkspaceMismatch = useCallback(() => {
    if (!workspaceMismatch) {
      return;
    }
    workspaceMismatchRef.current = undefined;
    setWorkspaceMismatch(null);
    getVsCodeApi()?.postMessage({
      type: "rebindConversationWorkspace",
      conversationId: workspaceMismatch.conversationId,
      workspaceRevision: workspaceContext?.binding.revision,
    });
  }, [workspaceMismatch, workspaceContext]);

  const handleCancelWorkspaceMismatch = useCallback(() => {
    workspaceMismatchRef.current = undefined;
    setWorkspaceMismatch(null);
    onCancelWorkspaceMismatch?.();
  }, [onCancelWorkspaceMismatch]);

  const persistSubmittedDraft = useCallback(() => {
    if (!historyEnabled) {
      return;
    }
    // Commit the cleared draft before a navigation/remount can restore the sent one.
    const id = conversationIdRef.current;
    saveChatDraft(
      {
        schemaVersion: 5,
        mode: "persistent",
        conversationId: id,
        draft: draftRef.current,
        referencedFiles: referencedFilesRef.current,
        imageAttachments: imageAttachmentsRef.current,
      },
      { conversationId: savedDraftIdRef.current },
    );
    savedDraftIdRef.current = id;
    savePendingDraftImages(id, clipboardUploads.current.previews());
    void persistDraftAttachments(id).catch(() =>
      setRequestError(t("chat.draftAttachmentsSaveFailed")),
    );
  }, [historyEnabled]);

  useChatCommandMessages({
    resolveImageUpload,
    onDraftSubmitted: persistSubmittedDraft,
    appendReferencedFiles,
    focusInput,
    refs: {
      activeGenerationId: activeGenerationIdRef,
      conversationId: conversationIdRef,
      draft: draftRef,
      imageAttachments: imageAttachmentsRef,
      pendingRequests: pendingRequestsRef,
      referencedFiles: referencedFilesRef,
      workspaceRequestId: workspaceRequestIdRef,
    },
    setters: {
      setActiveGenerationId,
      setConversationId,
      setDraft,
      setImageAttachments,
      setIsProcessing,
      setMessages,
      setRecoveredDrafts,
      setReferencedFiles,
      setRequestError,
      setWorkspaceContext,
    },
  });

  return (
    <div className="chatView" {...clipboard}>
      {workspaceMismatch ? (
        <WorkspaceMismatchModal
          workspaceName={workspaceMismatch.workspaceName}
          onConfirm={handleConfirmWorkspaceMismatch}
          onCancel={handleCancelWorkspaceMismatch}
        />
      ) : null}
      <MessagesSection
        getGenerationScope={getGenerationScope}
        conversationId={conversationId}
        historyCursor={
          loadedConversation?.hasEarlierMessages ? loadedConversation.historyCursor : undefined
        }
        activeGenerationId={activeGenerationId}
        messages={messages}
        onMessagesChange={setMessages}
        isProcessing={isProcessing}
        onApiKeyStatusChange={setApiKeyStatus}
        onConfigLoaded={handleConfigLoaded}
        onConfigUpdateResult={applyConfigUpdateResult}
        permissionUpdatePending={isPermissionUpdatePending}
        earlierMessagesLoaded={earlierMessagesLoaded}
        onModelChanged={handleModelChanged}
        onProcessingChange={setIsProcessing}
        onConversationUsageUpdated={setHostUsage}
        onContextWindowUpdated={handleContextWindowUpdated}
        onContextCompactionResult={handleContextCompactionResult}
        onFocusInput={focusInput}
        onReferenceImage={handleReferenceImage}
      />
      {apiKeyStatus === "missing" ? (
        <div className="statusMessage warning">{t("chat.apiKeyMissing")}</div>
      ) : null}
      {isPermissionUpdatePending ? (
        <div className="statusMessage" role="status" aria-live="polite">
          {t("chat.applyingPermissions")}
        </div>
      ) : null}
      {configUpdateError ? (
        <div className="statusMessage warning" role="alert">
          {configUpdateError}
        </div>
      ) : null}
      {requestError ? (
        <div className="statusMessage warning" role="alert">
          {requestError}
        </div>
      ) : null}
      {historyEnabled === false ? (
        <div className="statusMessage incognito" role="status">
          {t("chat.incognitoActive")}
        </div>
      ) : null}

      <div className="inputArea">
        <RunningTasks
          tasks={runningTasks}
          stopping={stoppingTasks}
          onStop={handleStopRunningTask}
        />
        {recoveredDrafts.length > 0 ? (
          <div className="statusMessage">
            {t("chat.recoveredDrafts")}
            {recoveredDrafts.map((item, index) => (
              <button
                key={`${index}-${item.text.slice(0, 24)}`}
                type="button"
                onClick={() => {
                  draftRef.current = item.text;
                  setDraft(item.text);
                  if (item.imageAttachments?.length) {
                    setImageAttachments((current) =>
                      [
                        ...current,
                        ...item.imageAttachments!.filter(
                          (image) => !current.some((existing) => existing.id === image.id),
                        ),
                      ].slice(0, 8),
                    );
                  }
                  if (item.referencedFiles?.length) {
                    setReferencedFiles((current) =>
                      mergeReferencedFiles(current, item.referencedFiles!),
                    );
                  }
                  setRecoveredDrafts((current) =>
                    current.filter((_, itemIndex) => itemIndex !== index),
                  );
                  if (conversationId) {
                    getVsCodeApi()?.postMessage({
                      type: "consumeRecoveredDraft",
                      conversationId,
                      clientRequestId: item.clientRequestId,
                    });
                  }
                }}
              >
                {t("chat.restoreDraft")}: {item.text.slice(0, 48)}
              </button>
            ))}
          </div>
        ) : null}
        <InputCtrls
          ref={textareaRef}
          input={draft}
          setInput={(value) => {
            draftEditedRef.current = true;
            draftRef.current = value;
            setDraft(value);
          }}
          isProcessing={isProcessing}
          canSend={canSend}
          selectedModelRef={selectedModelRef}
          reasoningRef={reasoningRef}
          placeholder={
            apiKeyStatus === "configured"
              ? t("chat.askAnythingAboutYourCode")
              : t("chat.configureApiKey")
          }
          rows={1}
          referencedFiles={referencedFiles}
          imageAttachments={imageAttachments}
          pendingImages={pendingImages}
          onPrepareImages={prepareImages}
          onPendingImage={handlePendingImage}
          onRemovePendingImage={removePendingImage}
          onRemoveImageAttachment={removeImageAttachment}
          onImagePasteError={setRequestError}
          conversationId={conversationId}
          workspaceRevision={workspaceContext?.binding.revision}
          activeGenerationId={activeGenerationId}
          onSend={handleSend}
          footer={(suggestions) => (
            <InputFooter
              suggestions={suggestions}
              reasoning={reasoning}
              selectedModel={selectedModel}
              permissionMode={permissionMode}
              permissionUpdatePending={isPermissionUpdatePending}
              onModelChange={handleModelChange}
              onReasoningChange={handleReasoningChange}
              onPermissionModeChange={handlePermissionModeChange}
              referencedFiles={referencedFiles}
              onRemoveReferencedFile={removeFile}
              conversationId={conversationId}
              usage={usageSummary.total}
              usageByModel={usageSummary.byModel}
              usageCurrency={usageCostCurrency}
              showUsage={usageBreakdown}
              contextWindow={contextWindowStatus}
              compaction={{
                pending: compaction.pending,
                result: compaction.result,
                onCompact: handleCompactContext,
              }}
            />
          )}
        />
      </div>
    </div>
  );
}

export default ChatView;
