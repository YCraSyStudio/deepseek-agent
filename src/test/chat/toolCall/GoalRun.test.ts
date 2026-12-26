import assert from "node:assert/strict";
import { GoalPause } from "@/application/errors/GoalPause";
import { GoalRun } from "@/application/chat/GoalRun";
import { parseGoal } from "@/contracts/Goal";
import type { ToolCall } from "@/contracts";
import type {
  ProgressReviewContext,
  ProgressReviewResult,
} from "@/application/chat/toolCall/ToolCallTypes";

const command = "npm run build";
const makeRun = () => new GoalRun(command, 16384, {});
const context: ProgressReviewContext = {
  messages: [],
  completedRounds: 1,
  toolCallsExecuted: 1,
  reviewsCompleted: 0,
};
function call(args: Record<string, unknown> = {}, name = "run_terminal_command"): ToolCall {
  return {
    id: "call",
    type: "function",
    function: { name, arguments: JSON.stringify({ command, ...args }) },
  };
}
function result(patch: Record<string, unknown> = {}): string {
  return JSON.stringify({
    kind: "command_result",
    command,
    exitCode: 0,
    timedOut: false,
    cancelled: false,
    signal: null,
    stdout: "",
    stderr: "",
    ...patch,
  });
}

suite("Goal verification and continuity", () => {
  test("requires a standalone objective and exact check, without opting in ordinary chat", () => {
    assert.deepEqual(parseGoal("  /goal Compilar la extensión :: npm run build  "), {
      objective: "Compilar la extensión",
      command,
    });
    for (const text of [
      "/goal",
      "/goal task",
      "/goal  :: command",
      "/goal task :: ",
      "/goal task :: run\nmore",
    ]) {
      assert.equal(parseGoal(text), null);
    }
    for (const text of ["Explain /goal", "/goals", "ordinary chat"]) {
      assert.equal(parseGoal(text), undefined);
    }
  });

  test("accepts only the requested foreground check in the default working directory", () => {
    for (const [tool, output] of [
      [call({ command: "npm test" }), result()],
      [call(), result({ command: "npm test" })],
      [call({ cwd: "other" }), result()],
      [call({ keepAlive: true }), result()],
      [call({}, "read_file"), result()],
    ] as const) {
      const goal = makeRun();
      goal.observe(tool, output, "completed");
      assert.equal(goal.verified, false);
    }
    const goal = makeRun();
    goal.observe(call(), result({ stderr: "warning" }), "completed");
    assert.equal(goal.verified, true);
    assert.match(goal.summary(), /npm run build/);
    assert.equal(makeRun().verified, false);
  });

  test("rejects uncertain command exits, timeouts, permission refusals and fake output", () => {
    for (const output of [
      "success exit 0",
      "null",
      result({ kind: "application_session" }),
      result({ timedOut: true }),
      result({ signal: "SIGTERM" }),
      result({ cancelled: true }),
      result({ terminationConfirmed: false }),
      result({ exitCode: null }),
    ]) {
      const goal = makeRun();
      assert.throws(() => goal.observe(call(), output, "completed"), GoalPause);
      assert.equal(goal.verified, false);
    }
    assert.throws(() => makeRun().summary(), GoalPause);
    for (const status of ["rejected", "cancelled", "pending", "running", "error", undefined]) {
      assert.throws(() => makeRun().observe(call(), result(), status), GoalPause);
    }
  });

  test("refuses persistent terminals and operations following a successful check", () => {
    assert.throws(() => makeRun().checkBatch([call({ keepAlive: true })]), GoalPause);
    assert.throws(() => makeRun().checkBatch([call(), call({}, "edit_file")]), GoalPause);
  });

  test("bounds repeated failed checks despite changing durations or intervening work", () => {
    const run = makeRun();
    const attempt = (durationMs: number) =>
      run.observe(call(), result({ exitCode: 1, stderr: "syntax error", durationMs }), "error");
    attempt(4);
    run.observe(call({}, "edit_file"), "edited line 1", "completed");
    attempt(5);
    run.observe(call({}, "edit_file"), "edited line 2", "completed");
    assert.throws(() => attempt(8), /recurring/);
    assert.equal(run.verified, false);
  });

  test("pauses redundant reads and invalid or skipped rounds without limiting productive attempts", () => {
    const run = makeRun();
    for (let i = 0; i < 30; i++) {
      run.observe(call(), result({ exitCode: 1, stderr: "error " + i }), "error");
      run.endRound();
    }
    for (let i = 0; i < 3; i++) {
      run.observe(call({ offset: i }, "read_file"), "same observation", "completed");
      run.endRound();
    }
    assert.throws(() => run.endRound(), /No new tool evidence/);
  });

  test("requires fresh results before any review or extra request", async () => {
    const run = makeRun();
    await assert.rejects(
      run.continueTurn(context, { reviewProgress: async () => assert.fail("unexpected review") }),
      GoalPause,
    );
  });

  test("a reviewer cannot verify the goal, ignore a blocker or authorize speculative work", async () => {
    const reviews: ProgressReviewResult[] = [
      { decision: "finalize", confidence: "high", reason: "Looks good" },
      { decision: "blocked", confidence: "high", reason: "Choose a target" },
      { decision: "continue", confidence: "low", reason: "Unsure", nextAction: "Retry" },
      { decision: "continue", confidence: "high", reason: "Nothing concrete" },
      { decision: "unknown", confidence: "low", reason: "Unavailable" },
    ];
    for (const review of reviews) {
      const run = makeRun();
      run.observe(call(), result({ exitCode: 1 }), "error");
      await assert.rejects(
        run.continueTurn(context, { reviewProgress: async () => review }),
        GoalPause,
      );
      assert.equal(run.verified, false);
    }
  });

  test("an aborted progress review cannot queue another turn", async () => {
    const controller = new AbortController();
    const run = makeRun();
    run.observe(call(), result({ exitCode: 1 }), "error");
    await assert.rejects(
      run.continueTurn(context, {
        signal: controller.signal,
        onStreamChunk: () => assert.fail("late continuation"),
        reviewProgress: async () => {
          controller.abort();
          return { decision: "continue", confidence: "high", reason: "error", nextAction: "fix" };
        },
      }),
      { name: "AbortError" },
    );
  });

  test("uses a cumulative reservation without raising configured limits or relying on reported usage", () => {
    const usage = { totalTokens: 0 };
    const run = new GoalRun(command, 4000, usage);
    assert.equal(run.outputLimit, 4000);
    run.reserve(240000);
    assert.throws(() => run.reserve(253000), GoalPause);
    const fresh = makeRun();
    assert.equal(fresh.outputLimit, 8192);
    fresh.reserve(1);
    usage.totalTokens = 499999;
    assert.throws(() => new GoalRun(command, 4000, usage).reserve(1000), GoalPause);
    assert.throws(() => new GoalRun(command, 4000, { saturated: true }).reserve(1), GoalPause);
  });
});
