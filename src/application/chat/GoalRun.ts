import { GoalPause } from "@/application/errors/GoalPause";
import type { ChatMessage, ToolCall } from "@/contracts";
import { getTextContent } from "@/contracts/deepseek/Chat";
import { redactSensitiveText } from "@/shared/security/Redaction";
import type { UsageAggregate } from "@/shared/usage/Usage";
import { createAbortError, throwIfAborted } from "@/shared/utils/Cancellation";
import { isRecord } from "@/shared/utils/TypeGuards";
import type { ProgressReviewContext, ToolCallCycleOptions } from "./toolCall/ToolCallTypes";
import { createProgressReviewCheckpointMessage } from "./toolCall/TurnGuidance";

const TOKEN_ALLOWANCE = 500_000;
const STALLED_ROUNDS = 3;
const CONTINUATION_DELAY_MS = 500;

export class GoalRun {
  readonly outputLimit: number;
  private reserved = 0;
  private readonly evidence = new Set<string>();
  private readonly failures = new Map<string, number>();
  private turnStart = 0;
  private lastRound = 0;
  private stalled = 0;
  private passed = false;

  constructor(
    private readonly command: string,
    maxTokens: number,
    private readonly usage: Pick<UsageAggregate, "totalTokens" | "saturated">,
  ) {
    this.outputLimit = Math.min(maxTokens, 8192);
  }

  get verified(): boolean {
    return this.passed;
  }

  guide(messages: ChatMessage[]): void {
    const index = messages.findIndex((message) => message.role === "system");
    if (index >= 0) {
      messages[index] = {
        ...messages[index],
        content:
          getTextContent(messages[index].content) +
          "\nGoal mode. Work toward the current /goal objective. The text after :: is the user's exact verification command. Run it alone with run_terminal_command in the default workspace directory, foreground, after changes. Never weaken the check or launch keep-alive processes. Only the host can declare success. If blocked or waiting for input, explain what you need and stop.",
      };
    }
  }

  reserve(inputTokens: number): void {
    // Keep a conservative floor even when the endpoint omits usage.
    this.reserved =
      Math.max(this.reserved, this.usage.totalTokens ?? 0) + inputTokens + this.outputLimit;
    if (
      this.usage.saturated ||
      !Number.isSafeInteger(this.reserved) ||
      this.reserved > TOKEN_ALLOWANCE
    ) {
      throw new GoalPause(
        `Usage allowance reached (${TOKEN_ALLOWANCE.toLocaleString("en-US")} tokens). Review usage before restarting.`,
      );
    }
  }

  checkBatch(calls: ToolCall[]): void {
    for (const call of calls) {
      if (call.function.name !== "run_terminal_command") {
        continue;
      }
      const args: unknown = JSON.parse(call.function.arguments);
      if (!isRecord(args) || args.keepAlive === true || args.keepAliveAction !== undefined) {
        throw new GoalPause("Goal requires foreground commands. Review the terminal request.");
      }
      if (args.command === this.command && call !== calls.at(-1)) {
        throw new GoalPause("Verification must be the last operation. Review the proposed batch.");
      }
    }
  }

  observe(call: ToolCall, result: string, status?: string): void {
    if (status === "rejected" || status === "cancelled") {
      throw new GoalPause("Tool permission declined. Review the requested operation.");
    }
    const { name, arguments: raw } = call.function;
    if (name === "run_terminal_command") {
      this.observeCommand(JSON.parse(raw), result, status);
    } else if (status === "completed") {
      this.evidence.add(name + "\n" + result.slice(0, 4096));
    } else {
      throw new GoalPause("Tool failed. Review its result before restarting.");
    }
  }

  private observeCommand(args: Record<string, unknown>, result: string, status?: string): void {
    const output = commandResult(result, status);
    const check =
      args.command === this.command &&
      output.command === this.command &&
      (args.cwd === undefined || args.cwd === ".") &&
      !args.keepAlive &&
      !args.keepAliveAction;
    if (check && status === "completed" && output.exitCode === 0) {
      this.passed = true;
      return;
    }
    const key = JSON.stringify([
      output.command,
      output.exitCode,
      output.stderr,
      output.stdout,
    ]).slice(0, 4096);
    if (check && output.exitCode !== 0) {
      const count = (this.failures.get(key) ?? 0) + 1;
      this.failures.set(key, count);
      if (count >= STALLED_ROUNDS) {
        throw new GoalPause(
          "The same verification failure keeps recurring. Review the diagnostics.",
        );
      }
    }
    this.evidence.add(key);
  }

  endRound(): void {
    this.stalled = this.lastRound === this.evidence.size ? this.stalled + 1 : 0;
    this.lastRound = this.evidence.size;
    if (this.stalled >= STALLED_ROUNDS) {
      throw new GoalPause("No new tool evidence. Review the last results.");
    }
  }

  async continueTurn(
    context: ProgressReviewContext,
    options: Pick<ToolCallCycleOptions, "signal" | "reviewProgress" | "onStreamChunk">,
  ): Promise<ChatMessage> {
    throwIfAborted(options.signal);
    if (this.turnStart === this.evidence.size || !options.reviewProgress) {
      throw new GoalPause("No new tool evidence. Resolve any blocker above before restarting.");
    }
    this.turnStart = this.evidence.size;
    const review = await options.reviewProgress(context);
    throwIfAborted(options.signal);
    if (review.decision === "blocked") {
      throw new GoalPause(review.reason);
    }
    if (
      review.decision !== "continue" ||
      review.confidence === "low" ||
      !review.nextAction?.trim()
    ) {
      throw new GoalPause(
        "Verification pending. No confirmed next step. Review the results before restarting.",
      );
    }
    options.onStreamChunk?.("\n\nGoal · continuing from tool results…\n\n");
    await waitForContinuation(options.signal);
    return createProgressReviewCheckpointMessage(review, context.completedRounds);
  }

  summary(): string {
    if (!this.passed) {
      throw new GoalPause("The verification command has not passed.");
    }
    return "Goal verified · exit 0 · " + redactSensitiveText(this.command);
  }
}

function commandResult(result: string, status?: string) {
  let output: unknown;
  try {
    output = JSON.parse(result);
  } catch {
    throw new GoalPause("Command unavailable. Check permissions and the terminal result.");
  }
  if (
    !isRecord(output) ||
    output.kind !== "command_result" ||
    typeof output.command !== "string" ||
    output.timedOut !== false ||
    output.cancelled !== false ||
    output.signal !== null ||
    output.terminationConfirmed === false ||
    !Number.isInteger(output.exitCode)
  ) {
    throw new GoalPause("No confirmed command exit. Inspect the terminal before restarting.");
  }
  if (status !== "completed" && (status !== "error" || output.exitCode === 0)) {
    throw new GoalPause("The terminal result does not match the recorded tool status.");
  }
  return output;
}

function waitForContinuation(signal?: AbortSignal): Promise<void> {
  throwIfAborted(signal);
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => {
      signal?.removeEventListener("abort", cancel);
      resolve();
    }, CONTINUATION_DELAY_MS);
    function cancel() {
      clearTimeout(timer);
      reject(createAbortError());
    }
    signal?.addEventListener("abort", cancel, { once: true });
  });
}
