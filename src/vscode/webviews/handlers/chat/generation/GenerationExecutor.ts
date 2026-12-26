import { GoalRun } from "@/application/chat/GoalRun";
import { parseGoal } from "@/contracts/Goal";
import { createNativeCaptureImages } from "@/infrastructure/deepseek/provider/NativeCaptureImages";
import { readReusableInstruction } from "@/vscode/configuration/ReusableInstructions";
import { createAutomaticCaptureSession } from "@/infrastructure/capture/AutomaticCaptureSession";
import { CaptureService } from "@/infrastructure/capture/CaptureService";
import { ScreenshotStore } from "@/infrastructure/images/ScreenshotStore";
import { logWarning } from "@/shared/logging/Logger";
import { ManagedApplicationSessions } from "@/infrastructure/tools/builtins/terminal/ManagedApplicationSessions";
import * as vscode from "vscode";
import {
  mapReasoningEffort,
  type AppConfig,
  type ImageAttachment,
  type PermissionSnapshot,
  type StoredToolCall,
} from "@/contracts";
import { ConversationState } from "@/application/chat/ConversationState";
import {
  getGenerationStopReason,
  type GenerationTask,
} from "@/application/chat/GenerationCoordinator";
import { selectGenerationTools } from "@/application/chat/GenerationToolSelection";
import { createDelegatedVisionAnalyzer } from "@/infrastructure/deepseek/provider/DelegatedVisionAnalyzer";
import { createBetaCodeCompleter } from "@/infrastructure/deepseek/provider/features/CodeCompletion";
import { createProviderTranscript } from "@/application/chat/ProviderTranscript";
import { PartialStreamError } from "@/application/errors/PartialStreamError";
import type { ToolRegistry } from "@/application/tools";
import type { ModelProviderFactory, SecretStore, SettingsRepository } from "@/application/ports";
import { runWithToolWorkspaceHost } from "@/infrastructure/tools/ToolWorkspace";
import {
  createUsageAggregate,
  isOfficialDeepSeekEndpoint,
  recordUsage,
  type ProviderUsage,
} from "@/shared/usage/Usage";
import type { GenerationCheckpointStore, HistoryManager } from "@/vscode/storage";
import { createVsCodeToolWorkspace } from "@/vscode/tools/VsCodeToolWorkspace";
import { extractHttpsUrls } from "@/infrastructure/browser/NetworkPolicy";
import { isCancellationError } from "@/shared/utils/Cancellation";
import {
  WorkspaceChangeTracker,
  revertWorkspaceTurn,
} from "@/vscode/workspace/WorkspaceChangeTracker";
import { captureWorkspaceRunSnapshot, type WorkspaceRunSnapshot } from "@/vscode/workspace";
import { StreamEventEmitter } from "../streaming/StreamEventEmitter";
import { sendMessageStreaming } from "../streaming/Streaming";
import type { SendMessagePayload } from "../Types";
import { appendToolAvailabilityContext } from "../prompt/RuntimeContext";
import { getErrorMessage } from "../ChatErrors";
import { buildGenerationMessages, fitGenerationRequestContext } from "./GenerationContext";
import { recordToolCycleCompaction } from "./GenerationCompactionRecorder";
import { GenerationResultStore } from "./GenerationResultStore";
import { createGenerationRunRecord, createGenerationState } from "./GenerationRunFactory";
import { GenerationRunFinalizer } from "./GenerationRunFinalizer";
import {
  createGenerationEventSink,
  publishGenerationTerminal,
  transitionGenerationRun,
  type GenerationEventCallbacks,
  type GenerationRunRecord,
} from "./GenerationRun";

interface GenerationExecutorDependencies {
  historyManager: HistoryManager;
  activeConversationState: ConversationState;
  toolRegistry: ToolRegistry;
  checkpointStore: GenerationCheckpointStore;
  runs: Map<string, GenerationRunRecord>;
  generationEventCallbacks: GenerationEventCallbacks;
  checkpoint: (record: GenerationRunRecord, immediate: boolean) => Promise<void>;
  scheduleCheckpoint: (record: GenerationRunRecord) => void;
  syncSelectedConversation: (state: ConversationState) => void;
  post: (message: Record<string, unknown>) => void;
  settings: SettingsRepository;
  secrets: SecretStore;
  modelProviderFactory: ModelProviderFactory;
  archiveImages: (conversationId: string, attachments: readonly ImageAttachment[]) => Promise<void>;
}

export class GenerationExecutor {
  private readonly resultStore: GenerationResultStore;
  private readonly finalizer: GenerationRunFinalizer;
  private readonly workspaceChanges = new WorkspaceChangeTracker();

  constructor(private readonly dependencies: GenerationExecutorDependencies) {
    this.resultStore = new GenerationResultStore({
      runs: dependencies.runs,
      syncSelectedConversation: dependencies.syncSelectedConversation,
    });
    this.finalizer = new GenerationRunFinalizer({
      checkpoint: dependencies.checkpoint,
      checkpointStore: dependencies.checkpointStore,
      generationEventCallbacks: dependencies.generationEventCallbacks,
      resultStore: this.resultStore,
      runs: dependencies.runs,
    });
  }

  async executeInWorkspace(
    generationId: string,
    task: GenerationTask<SendMessagePayload>,
    signal: AbortSignal,
  ): Promise<void> {
    const { activeConversationState, historyManager } = this.dependencies;
    const conversation =
      (await historyManager.getById(task.conversationId)) ??
      (activeConversationState.getActiveConversationId() === task.conversationId
        ? activeConversationState.getConversation()
        : undefined);

    if (signal.aborted) {
      const generationStopReason = getGenerationStopReason(signal);
      const status = generationStopReason === "user_cancelled" ? "cancelled" : "interrupted";
      this.dependencies.post({
        type: "streamDone",
        generationId,
        conversationId: task.conversationId,
        status,
        generationStopReason,
      });
      return;
    }

    const applications = new ManagedApplicationSessions(signal, task.conversationId);
    try {
      const binding = conversation?.workspaceBinding ?? historyManager.getWorkspaceBinding();
      const workspaceSnapshot = captureWorkspaceRunSnapshot(binding);
      const permissionSnapshot = await this.dependencies.settings.capturePermissionSnapshot(
        vscode.workspace.isTrusted,
      );
      const workspace = createVsCodeToolWorkspace(workspaceSnapshot, {
        conversationId: task.conversationId,
        allowOutsideWorkspace: true,
        unrestricted: permissionSnapshot.permissionMode === "full-access",
      });
      await runWithToolWorkspaceHost(workspace, () =>
        this.execute(
          generationId,
          task,
          signal,
          workspaceSnapshot,
          permissionSnapshot,
          applications,
        ),
      );
    } catch (error: unknown) {
      const record = this.dependencies.runs.get(generationId);
      if (record) {
        const aborted = signal.aborted || isCancellationError(error);
        const status =
          getGenerationStopReason(signal) === "user_cancelled" ? "cancelled" : "interrupted";
        if (aborted) {
          if (status === "cancelled") {
            this.resultStore.logCompletedToolsNotRolledBack(record);
          }
          await this.resultStore.persistTerminalAssistant(
            record,
            task.payload.modelId,
            status,
            getGenerationStopReason(signal),
          );
          this.resultStore.transitionToTerminal(record, status);
        } else {
          transitionGenerationRun(record, "error");
        }
        await this.dependencies.checkpointStore
          .delete(record.conversationId)
          .catch(() => undefined);
        publishGenerationTerminal(
          record,
          this.dependencies.generationEventCallbacks,
          aborted
            ? { type: "streamDone", status, generationStopReason: getGenerationStopReason(signal) }
            : { type: "streamError", error: getErrorMessage(error) },
        );
        this.dependencies.runs.delete(generationId);
      } else {
        this.dependencies.post({
          type: signal.aborted ? "streamDone" : "streamError",
          generationId,
          conversationId: task.conversationId,
          ...(signal.aborted
            ? {
                status:
                  getGenerationStopReason(signal) === "user_cancelled"
                    ? "cancelled"
                    : "interrupted",
                generationStopReason: getGenerationStopReason(signal),
              }
            : { error: getErrorMessage(error) }),
        });
      }
    } finally {
      await applications.dispose();
    }
  }

  private async execute(
    generationId: string,
    task: GenerationTask<SendMessagePayload>,
    signal: AbortSignal,
    workspaceSnapshot: WorkspaceRunSnapshot,
    initialPermissionSnapshot: PermissionSnapshot,
    applications: ManagedApplicationSessions,
  ): Promise<void> {
    const { activeConversationState, historyManager, runs, toolRegistry } = this.dependencies;
    const payload = task.payload;
    const config = this.dependencies.settings.load();
    const runState = await createGenerationState({
      activeConversationState,
      config,
      historyManager,
      task,
      workspaceSnapshot,
    });
    const record = createGenerationRunRecord({
      clientRequestId: task.clientRequestId,
      config,
      conversationId: task.conversationId,
      generationId,
      initialPermissionSnapshot,
      model: payload.modelId || config.model,
      state: runState,
      toolRegistry,
    });
    const session = record.session;
    runs.set(generationId, record);
    const eventSink = createGenerationEventSink(record, this.dependencies.generationEventCallbacks);
    const requestedThinkingMode = payload.reasoning !== "off";
    const requestedModel = payload.modelId || config.model;
    const apiKey = await this.dependencies.secrets.getApiKey(config.baseUrl);

    if (!apiKey) {
      throw new Error("API key is not configured. Open Settings -> API Key.");
    }

    const providerConfig: AppConfig = {
      ...config,
      apiKey,
      model: requestedModel,
      maxTokens: record.budgetManager.effectiveMaxTokens,
      thinkingMode: requestedThinkingMode,
      reasoningEffort: mapReasoningEffort(payload.reasoning),
    };
    const provider = this.dependencies.modelProviderFactory.create(providerConfig);
    const usageAggregate = createUsageAggregate(
      isOfficialDeepSeekEndpoint(providerConfig.baseUrl),
      providerConfig.model,
    );
    const recordPrimaryUsage = (usage: ProviderUsage | undefined): void => {
      recordUsage(usageAggregate, "primary", usage, providerConfig.model);
    };
    const stream = new StreamEventEmitter(eventSink);
    const userMessage = runState.createMessage("user", payload.text, {
      generationId,
      imageAttachments: payload.imageAttachments,
    });
    record.userMessage = userMessage;
    await runState.saveMessages({ messages: [userMessage], model: providerConfig.model });
    if (!runState.isIncognito()) {
      await this.dependencies.archiveImages(task.conversationId, payload.imageAttachments ?? []);
      if (payload.imageAttachments?.length) {
        await runState.updateMessageAttachments(userMessage.id, payload.imageAttachments);
      }
    }
    this.dependencies.syncSelectedConversation(runState);
    await eventSink.publish({
      type: "addMessage",
      message: {
        role: "user",
        content: userMessage.content,
        imageAttachments: userMessage.imageAttachments,
      },
    });
    const workspaceTracking = await this.workspaceChanges.begin(
      task.conversationId,
      generationId,
      runState.isIncognito(),
      workspaceSnapshot,
      signal,
      config.snapshotStorageLimitMb,
    );
    let visionAnalyzer: ReturnType<typeof createDelegatedVisionAnalyzer>;
    let nativeCaptureImages: ReturnType<typeof createNativeCaptureImages>;
    try {
      const tools = selectGenerationTools(toolRegistry, {
        files: workspaceSnapshot.binding.capabilities.files,
        terminal: workspaceSnapshot.binding.capabilities.terminal,
        webSearchEnabled: providerConfig.webSearchEnabled,
        modelId: providerConfig.model,
        betaFeaturesEnabled: providerConfig.betaFeaturesEnabled,
      });
      const goal = parseGoal(payload.text);
      if (goal === null) {
        throw new Error("Use /goal <objective> :: <verification command> on one line.");
      }
      if (
        goal &&
        (!initialPermissionSnapshot.workspaceTrusted ||
          !tools.some((tool) => tool.function.name === "run_terminal_command"))
      ) {
        const content = "Goal paused · Verification requires a terminal in a trusted workspace.";
        stream.chunk(content);
        await this.resultStore.save({
          content,
          timeline: stream.getTimeline(),
          generationId,
          model: providerConfig.model,
          state: runState,
          status: "interrupted",
        });
        stream.done({ status: "interrupted" });
        return;
      }
      if (workspaceTracking.notice) {
        await runState.updateMessageContext(
          userMessage.id,
          `${workspaceTracking.notice}\n\n---\n\n${payload.text}`,
        );
      }
      let messages = await buildGenerationMessages({
        payload,
        config,
        eventSink,
        state: runState,
        workspaceSnapshot,
        excludedGenerationId: generationId,
        signal,
        workspaceChangeNotice: workspaceTracking.notice,
        onUserContext: (context) => runState.updateMessageContext(userMessage.id, context),
      });
      this.dependencies.syncSelectedConversation(runState);
      await this.dependencies.checkpoint(record, true);

      stream.showTyping();

      const imageAttachments = (payload.imageAttachments ?? []).filter(
        (attachment) => attachment.expiresAt > Date.now(),
      );
      visionAnalyzer = createDelegatedVisionAnalyzer({
        attachments: imageAttachments,
        providerConfig,
        modelProviderFactory: this.dependencies.modelProviderFactory,
        usageAggregate,
        screenshots: runState.isIncognito() ? undefined : new ScreenshotStore(task.conversationId),
      });
      if (!runState.isIncognito()) {
        const screenshots = new ScreenshotStore(task.conversationId);
        nativeCaptureImages = createNativeCaptureImages({ config: providerConfig, screenshots });
      }
      appendToolAvailabilityContext(
        messages,
        initialPermissionSnapshot.permissionMode,
        tools,
        workspaceSnapshot,
        providerConfig.privacyMinimizeData,
      );
      if (visionAnalyzer && !runState.isIncognito()) {
        const latest = await new ScreenshotStore(task.conversationId)
          .lookup()
          .catch(() => undefined);
        const system = messages.find((message) => message.role === "system");
        if (latest && system) {
          system.content = `${system.content ?? ""}\nLocal UI screenshot available: ${JSON.stringify({ id: latest.metadata.id, width: latest.metadata.width, height: latest.metadata.height })}. Use analyze_images to inspect it when relevant.`;
        }
      }
      messages = await fitGenerationRequestContext({
        workspaceChangeNotice: workspaceTracking.notice,
        messages,
        payload,
        config: providerConfig,
        provider,
        state: runState,
        eventSink,
        workspaceSnapshot,
        generationId,
        record,
        tools,
        permissionMode: initialPermissionSnapshot.permissionMode,
        enabledTools: tools,
        signal,
        checkpoint: (run) => this.dependencies.checkpoint(run, true),
        onUsage: (phase, usage, model) => recordUsage(usageAggregate, phase, usage, model),
      });

      if (tools.length > 0) {
        const captureStore = new ScreenshotStore(task.conversationId);
        const prepareAutomaticCapture = createAutomaticCaptureSession({
          screenshots: captureStore,
          unavailable: runState.isIncognito()
            ? "Automatic capture is unavailable in incognito conversations"
            : vscode.env.remoteName
              ? "Automatic capture is unavailable in remote workspaces"
              : undefined,
          capture: (request) =>
            new CaptureService(captureStore).capture(request, signal, { limit: 10 }),
          inspect: async (capture) => {
            if (nativeCaptureImages) {
              await nativeCaptureImages.add(capture.id, signal);
            }
            return visionAnalyzer?.(
              {
                question:
                  "Inspect this automatically captured UI after the completed edits. Describe the visible result and any rendering problems. Do not infer missing details.",
                screenshotIds: [capture.id],
              },
              signal,
            );
          },
        });
        const result = await session.run({
          goal: goal
            ? new GoalRun(goal.command, providerConfig.maxTokens, usageAggregate)
            : undefined,
          messages,
          tools,
          providerConfig,
          eventSink,
          permissionSnapshot: initialPermissionSnapshot,
          capturePermissionSnapshot: () =>
            this.dependencies.settings.capturePermissionSnapshot(vscode.workspace.isTrusted),
          onPermissionSnapshot: (snapshot) => {
            record.permissionSnapshot = snapshot;
            this.dependencies.scheduleCheckpoint(record);
          },
          onUsage: (phase, usage, model) => recordUsage(usageAggregate, phase, usage, model),
          onTranscriptUpdate: (transcript) => {
            record.providerTranscript = transcript;
            void this.dependencies.checkpoint(record, true);
          },
          exposeReasoning: providerConfig.thinkingMode,
          signal,
          isCancelling: () => signal.aborted,
          isWorkspaceTrusted: () => vscode.workspace.isTrusted,
          generationId,
          conversationId: task.conversationId,
          trustedUserRequest: payload.text,
          authorizedUserUrls: extractHttpsUrls(payload.text),
          budgetManager: record.budgetManager,
          prepareNativeImages: nativeCaptureImages?.prepare,
          prepareAutomaticCapture,
          captureScreenshot: runState.isIncognito()
            ? undefined
            : async (request, captureSignal) => {
                const capture = await new CaptureService(
                  new ScreenshotStore(task.conversationId),
                ).capture(request, captureSignal);
                try {
                  await nativeCaptureImages?.add(capture.id, captureSignal);
                } catch (error) {
                  throw new Error(
                    `Screenshot ${capture.id} was saved, but its native visual upload failed: ${getErrorMessage(error)}`,
                  );
                }
                return capture;
              },
          applicationSession: (request) => applications.execute(request),
          analyzeImages: nativeCaptureImages
            ? async (request, imageSignal) => {
                const ids = request.screenshotIds ?? [];
                if (!ids.length) {
                  throw new Error("Specify the saved conversation image numbers to reopen.");
                }
                for (const id of ids) {
                  await nativeCaptureImages!.add(id, imageSignal);
                }
                return JSON.stringify({
                  images: ids,
                  status: "loaded",
                  message:
                    "Inspect the native visual file parts supplied in the next round. These are the original stored images, not new captures.",
                });
              }
            : visionAnalyzer,
          completeCode: createBetaCodeCompleter(
            providerConfig,
            () => this.dependencies.settings.load().betaFeaturesEnabled,
            (usage, model) => recordUsage(usageAggregate, "code_completion", usage, model),
          ),
          isBetaFeaturesEnabled: () => this.dependencies.settings.load().betaFeaturesEnabled,
          isStrictToolCallsEnabled: () => this.dependencies.settings.load().strictToolCallsEnabled,
          readInstruction: (id, instructionSignal) =>
            readReusableInstruction(id, workspaceSnapshot, instructionSignal),
          revertWorkspace: async (targetGenerationId) => {
            if (runState.isIncognito()) {
              throw new Error("Persistent recovery snapshots are unavailable in incognito mode");
            }
            return revertWorkspaceTurn(
              task.conversationId,
              workspaceSnapshot,
              targetGenerationId,
              () => {
                if ([...runs.keys()].some((id) => id !== generationId)) {
                  throw new Error("Wait for other active generations to finish before reverting");
                }
              },
            );
          },
          onContextCompacted: ({ estimatedTokensBefore, estimatedTokensAfter }) =>
            recordToolCycleCompaction({
              state: runState,
              generationId,
              model: providerConfig.model,
              estimatedTokensBefore,
              estimatedTokensAfter,
              syncSelectedConversation: this.dependencies.syncSelectedConversation,
            }),
        });
        if (result) {
          await this.resultStore.save({
            content: result.content,
            timeline: result.timeline,
            model: providerConfig.model,
            toolCalls: result.toolCalls as StoredToolCall[] | undefined,
            state: runState,
            generationId,
            status: signal.aborted
              ? getGenerationStopReason(signal) === "user_cancelled"
                ? "cancelled"
                : "interrupted"
              : result.error
                ? "error"
                : result.partial
                  ? "interrupted"
                  : "completed",
            error: signal.aborted ? undefined : result.error,
            providerTranscript: result.providerTranscript,
            usage: usageAggregate,
          });
        }
      } else {
        const result = await sendMessageStreaming({
          onUsage: recordPrimaryUsage,
          messages,
          payload,
          config: providerConfig,
          provider,
          eventSink,
          signal,
          budgetManager: record.budgetManager,
        });
        await this.resultStore.save({
          content: result.content,
          timeline: result.timeline,
          model: providerConfig.model,
          state: runState,
          generationId,
          status: "completed",
          usage: usageAggregate,
          providerTranscript: createProviderTranscript(
            [
              {
                role: "assistant",
                content: result.content,
                reasoning_content: result.reasoning,
              },
            ],
            "complete",
          ),
        });
      }
    } catch (error: unknown) {
      if (error instanceof PartialStreamError) {
        const stopReason = getGenerationStopReason(signal);
        const failed = error.reason === "failed" && !signal.aborted;
        const status = failed
          ? "error"
          : stopReason === "user_cancelled"
            ? "cancelled"
            : "interrupted";
        await this.resultStore.save({
          error: failed ? error.message : undefined,
          content: error.partial.content,
          timeline: error.partial.timeline,
          model: providerConfig.model,
          state: runState,
          generationId,
          status,
          stopReason,
          usage: usageAggregate,
        });
        if (status === "error") {
          stream.error(error.message);
        } else {
          stream.done({ status, generationStopReason: stopReason });
        }
        return;
      }

      const cancelled = signal.aborted || isCancellationError(error);
      this.handleSendError(error, stream, signal);
      if (!cancelled) {
        transitionGenerationRun(record, "error");
      }
      if (!cancelled) {
        await runState.saveMessages({
          messages: [
            runState.createMessage("error", getErrorMessage(error), {
              generationId,
              generationStatus: "error",
            }),
          ],
          model: providerConfig.model,
        });
        record.errorPersisted = true;
      }
    } finally {
      // Stop previews before taking the final workspace state (they may still write files).
      await applications.dispose();
      await nativeCaptureImages?.dispose().catch((error: unknown) => logWarning(String(error)));
      await visionAnalyzer?.dispose().catch((error: unknown) => logWarning(String(error)));
      await workspaceTracking.finish();
      await this.finalizer.finalize({
        eventSink,
        model: providerConfig.model,
        record,
        signal,
        stream,
        usage: usageAggregate,
      });
    }
  }

  private handleSendError(error: unknown, stream: StreamEventEmitter, signal?: AbortSignal): void {
    if (signal?.aborted || isCancellationError(error)) {
      const generationStopReason = signal ? getGenerationStopReason(signal) : undefined;
      stream.done({
        status: generationStopReason === "user_cancelled" ? "cancelled" : "interrupted",
        generationStopReason,
      });
      return;
    }
    stream.error(getErrorMessage(error));
  }
}
