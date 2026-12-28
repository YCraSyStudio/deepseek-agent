using System.Collections.Concurrent;
using System.Collections.Immutable;

namespace YCraSy.Agent.Persistent;

/// <summary>One durable, fenced logical turn per conversation. A host schedules subsequent turns.</summary>
public sealed class PersistentCoordinator(IPersistentStore store, IPersistentHost host, TimeProvider? clock = null)
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> running = new();
    private const int MaximumContention = 32;

    private sealed class StopTurn(PersistentPauseReason reason) : Exception
    {
        public PersistentPauseReason Reason { get; } = reason;
    }

    public ValueTask<PersistentState?> ReadAsync(PersistentScope scope, CancellationToken ct = default)
        => store.ReadAsync(scope, ct);

    // The host may keep this running independently of a connected client. No service is
    // started by this library and reconnecting a client does not start a second driver.
    public async ValueTask<PersistentState> RunUntilPausedAsync(PersistentScope scope, Guid goalId,
        CancellationToken ct = default)
    {
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var state = await AdvanceAsync(scope, goalId, ct).ConfigureAwait(false);
                if (state.Status != PersistentStatus.Active || state.AttemptId is not null)
                    return state;
                await Task.Delay(TimeSpan.FromMilliseconds(500), time, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return await RequestStopAsync(scope, goalId, ct: CancellationToken.None).ConfigureAwait(false);
        }
    }

    // Only call for an explicit, authenticated user request, not a model or history message.
    public async ValueTask<PersistentState> StartAsync(PersistentScope scope, PersistentObjective objective,
        PersistentLimits? limits = null, CancellationToken ct = default)
    {
        PersistentValidation.Scope(scope);
        PersistentValidation.Objective(objective);
        limits ??= new();
        PersistentValidation.Limits(limits);
        var authorization = await AuthorizedAsync(scope, ct).ConfigureAwait(false);
        var prior = await store.ReadAsync(scope, ct).ConfigureAwait(false);
        if (prior is not null && (prior.Status is not (PersistentStatus.Completed or PersistentStatus.Cancelled)
            || prior.RequiresReconciliation))
            throw new InvalidOperationException("Finish or cancel and reconcile the existing goal first.");
        var next = new PersistentState(scope, Guid.NewGuid(), checked((prior?.Revision ?? 0) + 1), objective,
            limits, authorization.Revision, PersistentStatus.Active, PersistentPauseReason.None, null, false,
            0, 0, 0, 0, ImmutableHashSet<string>.Empty, ImmutableDictionary<string, int>.Empty, null,
            time.GetUtcNow());
        if (!await store.CompareExchangeAsync(scope, prior?.Revision, next, ct).ConfigureAwait(false))
            throw new InvalidOperationException("The current goal changed; refresh before starting another.");
        return next;
    }

    // Returns the persisted result. A concurrent caller cannot claim the same active goal twice.
    public async ValueTask<PersistentState> AdvanceAsync(PersistentScope scope, Guid goalId,
        CancellationToken ct = default)
    {
        var current = await RequireAsync(scope, goalId, ct).ConfigureAwait(false);
        if (current.Status != PersistentStatus.Active || current.AttemptId is not null)
            return current;
        if (current.ReservedTokens >= current.Limits.TokenBudget || current.Rounds >= current.Limits.MaximumRounds)
            return await ChangeIdleAsync(current, PersistentStatus.Paused,
                current.ReservedTokens >= current.Limits.TokenBudget ? PersistentPauseReason.BudgetExhausted
                    : PersistentPauseReason.RoundLimit, ct).ConfigureAwait(false);
        PersistentAuthorization authorization;
        try { authorization = await host.GetAuthorizationAsync(scope, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            return await ChangeIdleAsync(current, PersistentStatus.Paused, PersistentPauseReason.AuthorizationChanged, ct)
                .ConfigureAwait(false);
        }
        if (!MatchesAuthorization(current, authorization))
            return await ChangeIdleAsync(current, PersistentStatus.Paused, PersistentPauseReason.AuthorizationChanged, ct)
                .ConfigureAwait(false);
        var attempt = Guid.NewGuid();
        var claimed = Next(current with { AttemptId = attempt, Rounds = current.Rounds + 1 });
        if (!await store.CompareExchangeAsync(scope, current.Revision, claimed, ct).ConfigureAwait(false))
            return await RequireAsync(scope, goalId, ct).ConfigureAwait(false);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!running.TryAdd(attempt, cancellation))
            throw new InvalidOperationException("Duplicate attempt identifier.");
        PersistentTurnResult? result = null;
        var reason = PersistentPauseReason.None;
        var dispatched = false;
        try
        {
            var context = new PersistentTurnContext(claimed,
                (input, reported, configured, token) => ReserveAsync(scope, goalId, attempt, input, reported,
                    configured, cancellation.Token, token),
                token => CheckpointAsync(scope, goalId, attempt, cancellation.Token, token));
            await context.EnsureCanContinueAsync(cancellation.Token).ConfigureAwait(false);
            dispatched = true;
            result = await host.ExecuteTurnAsync(context, cancellation.Token).ConfigureAwait(false);
            var finalAuthorization = await host.GetAuthorizationAsync(scope, cancellation.Token).ConfigureAwait(false);
            if (!MatchesAuthorization(claimed, finalAuthorization))
                reason = PersistentPauseReason.AuthorizationChanged;
            cancellation.Token.ThrowIfCancellationRequested();
        }
        catch (StopTurn stop) { reason = stop.Reason; }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { reason = PersistentPauseReason.UserRequested; }
        catch (Exception)
        {
            // No exception text or raw provider output is stored. The host can log redacted diagnostics.
            reason = dispatched ? PersistentPauseReason.UncertainOperation : PersistentPauseReason.ProviderUnavailable;
        }
        finally { running.TryRemove(attempt, out _); }
        // Persist settlement even when the caller disconnected. If this write fails the durable claim
        // remains, and explicit interrupted-attempt recovery is required. Never replay it here.
        return await FinishAsync(claimed, result, reason, dispatched, CancellationToken.None).ConfigureAwait(false);
    }

    // Stop only the explicitly selected goal. A cross-process host must also observe its checkpoints
    // or signal the executing worker. A requested stop is not a claim that the process has terminated.
    public async ValueTask<PersistentState> RequestStopAsync(PersistentScope scope, Guid goalId,
        bool cancel = false, CancellationToken ct = default)
    {
        for (var i = 0; i < MaximumContention; i++)
        {
            var state = await RequireAsync(scope, goalId, ct).ConfigureAwait(false);
            if (state.Status is PersistentStatus.Completed or PersistentStatus.Cancelled)
                return state;
            if (state.Status is PersistentStatus.CancelRequested)
                return state;
            if (!cancel && state.Status is PersistentStatus.Paused or PersistentStatus.PauseRequested)
                return state;
            var status = state.AttemptId is null
                ? cancel ? PersistentStatus.Cancelled : PersistentStatus.Paused
                : cancel ? PersistentStatus.CancelRequested : PersistentStatus.PauseRequested;
            var next = Next(state with { Status = status, Reason = cancel ? PersistentPauseReason.Cancelled : PersistentPauseReason.UserRequested });
            if (!await store.CompareExchangeAsync(scope, state.Revision, next, ct).ConfigureAwait(false))
                continue;
            if (state.AttemptId is Guid id && running.TryGetValue(id, out var signal))
            {
                try { signal.Cancel(); }
                catch (ObjectDisposedException) { }
                catch (AggregateException) { /* Stop is already durable; host must reconcile callbacks. */ }
            }
            return next;
        }
        throw new InvalidOperationException("Concurrent goal changes; refresh and retry.");
    }

    // Only a trusted host that has independently established the old worker is quiescent may
    // recover a persisted in-flight claim. Unknown side effects still require reconciliation.
    public async ValueTask<PersistentState> RecoverInterruptedAsync(PersistentScope scope, Guid goalId,
        Guid attemptId, CancellationToken ct = default)
    {
        var state = await RequireAsync(scope, goalId, ct).ConfigureAwait(false);
        if (state.AttemptId != attemptId || running.ContainsKey(attemptId))
            throw new InvalidOperationException("The interrupted attempt is not available for recovery.");
        return await ReplaceOnceAsync(state, state with
        {
            AttemptId = null, RequiresReconciliation = true,
            Status = state.Status == PersistentStatus.CancelRequested ? PersistentStatus.Cancelled : PersistentStatus.Paused,
            Reason = PersistentPauseReason.Interrupted
        }, ct).ConfigureAwait(false);
    }

    // The host must reconcile real tool/editor/provider state before this explicit operation.
    public async ValueTask<PersistentState> AcknowledgeReconciliationAsync(PersistentScope scope, Guid goalId,
        long expectedRevision, CancellationToken ct = default)
    {
        var state = await RequireAsync(scope, goalId, ct).ConfigureAwait(false);
        if (state.Revision != expectedRevision || state.AttemptId is not null || !state.RequiresReconciliation
            || state.Status is not (PersistentStatus.Paused or PersistentStatus.Cancelled))
            throw new InvalidOperationException("Reconciliation is stale or no longer required.");
        return await ReplaceOnceAsync(state, state with { RequiresReconciliation = false }, ct).ConfigureAwait(false);
    }

    // Explicit resume only; ordinary messages, reconnection and scheduler restarts never call it.
    public async ValueTask<PersistentState> ResumeAsync(PersistentScope scope, Guid goalId, long expectedRevision,
        CancellationToken ct = default)
    {
        var state = await RequireAsync(scope, goalId, ct).ConfigureAwait(false);
        if (state.Revision != expectedRevision || state.Status != PersistentStatus.Paused || state.AttemptId is not null
            || state.RequiresReconciliation || state.ReservedTokens >= state.Limits.TokenBudget
            || state.Rounds >= state.Limits.MaximumRounds)
            throw new InvalidOperationException("Goal cannot resume; check its revision, reconciliation and limits.");
        var authorization = await AuthorizedAsync(scope, ct).ConfigureAwait(false);
        return await ReplaceOnceAsync(state, state with
        {
            Status = PersistentStatus.Active, Reason = PersistentPauseReason.None,
            AuthorizationRevision = authorization.Revision, StalledRounds = 0
        }, ct).ConfigureAwait(false);
    }

    private async ValueTask<PersistentRequestReservation> ReserveAsync(PersistentScope scope, Guid goalId,
        Guid attempt, long input, long? reported, int configured, CancellationToken runToken, CancellationToken ct)
    {
        if (input < 0 || reported < 0 || configured <= 0)
            throw new StopTurn(PersistentPauseReason.InvalidHostResult);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(runToken, ct);
        var token = linked.Token;
        for (var i = 0; i < MaximumContention; i++)
        {
            await CheckpointAsync(scope, goalId, attempt, runToken, token).ConfigureAwait(false);
            var state = await RequireAttemptAsync(scope, goalId, attempt, token).ConfigureAwait(false);
            var output = Math.Min(configured, state.Limits.MaximumOutputTokens);
            var floor = Math.Max(state.ReservedTokens, reported ?? 0);
            var budget = state.Limits.TokenBudget;
            var exhausted = floor > budget || input > budget - floor || output > budget - floor - input;
            var next = Next(exhausted ? state with
            {
                ReservedTokens = floor, Status = PersistentStatus.PauseRequested, Reason = PersistentPauseReason.BudgetExhausted
            } : state with { ReservedTokens = floor + input + output, RequestsReserved = checked(state.RequestsReserved + 1) });
            if (!await store.CompareExchangeAsync(scope, state.Revision, next, token).ConfigureAwait(false))
                continue;
            if (exhausted)
                throw new StopTurn(PersistentPauseReason.BudgetExhausted);
            token.ThrowIfCancellationRequested();
            return new(next.ReservedTokens, output);
        }
        throw new StopTurn(PersistentPauseReason.UncertainOperation);
    }

    private async ValueTask CheckpointAsync(PersistentScope scope, Guid goalId, Guid attempt,
        CancellationToken runToken, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(runToken, ct);
        var token = linked.Token;
        token.ThrowIfCancellationRequested();
        var state = await RequireAttemptAsync(scope, goalId, attempt, token).ConfigureAwait(false);
        var authorization = await host.GetAuthorizationAsync(scope, token).ConfigureAwait(false);
        if (!MatchesAuthorization(state, authorization))
            throw new StopTurn(PersistentPauseReason.AuthorizationChanged);
        token.ThrowIfCancellationRequested();
    }

    private async ValueTask<PersistentState> FinishAsync(PersistentState claimed, PersistentTurnResult? result,
        PersistentPauseReason reason, bool dispatched, CancellationToken ct)
    {
        for (var i = 0; i < MaximumContention; i++)
        {
            var state = await RequireAsync(claimed.Scope, claimed.GoalId, ct).ConfigureAwait(false);
            if (state.AttemptId != claimed.AttemptId)
                return state; // An explicitly fenced recovery won; late result cannot complete the goal.
            var settled = !dispatched || result?.OperationsSettled == true;
            var next = state with { AttemptId = null, RequiresReconciliation = !settled, NextAction = null };
            if (result?.ReportedCumulativeTokens is long reported)
            {
                if (reported < 0 && reason == PersistentPauseReason.None)
                    reason = PersistentPauseReason.InvalidHostResult;
                else if (reported >= 0)
                    next = next with { ReservedTokens = Math.Max(next.ReservedTokens, reported) };
            }
            if (state.Status == PersistentStatus.CancelRequested)
                next = next with { Status = PersistentStatus.Cancelled, Reason = PersistentPauseReason.Cancelled };
            else if (state.Status == PersistentStatus.PauseRequested)
                next = Pause(next, state.Reason);
            else if (!settled)
                next = Pause(next, reason == PersistentPauseReason.None ? PersistentPauseReason.UncertainOperation : reason);
            else if (reason != PersistentPauseReason.None)
                next = Pause(next, reason);
            else if (result is null || (result.Outcome == PersistentTurnOutcome.Completed
                && state.RequestsReserved == claimed.RequestsReserved))
                next = Pause(next, PersistentPauseReason.InvalidHostResult);
            else
                next = Evaluate(next, claimed.AttemptId!.Value, result);
            next = Next(next);
            if (await store.CompareExchangeAsync(state.Scope, state.Revision, next, ct).ConfigureAwait(false))
                return next;
        }
        throw new InvalidOperationException("Unable to record attempt settlement; recovery is required.");
    }

    private static PersistentState Evaluate(PersistentState state, Guid attempt, PersistentTurnResult result)
    {
        if (!Enum.IsDefined(result.Outcome))
            return Pause(state, PersistentPauseReason.InvalidHostResult);
        if (result.Outcome != PersistentTurnOutcome.Completed)
            return Pause(state, result.Outcome switch
            {
                PersistentTurnOutcome.PermissionDenied => PersistentPauseReason.PermissionDenied,
                PersistentTurnOutcome.ProviderUnavailable => PersistentPauseReason.ProviderUnavailable,
                _ => PersistentPauseReason.Blocked
            });
        if (!PersistentValidation.Text(result.WorkspaceRevision, 512) || result.Evidence.IsDefault
            || result.Evidence.Length > 1024 || result.Evidence.Any(x => x is null || !PersistentValidation.Fingerprint(x.Fingerprint)))
            return Pause(state, PersistentPauseReason.InvalidHostResult);
        var fingerprints = state.EvidenceFingerprints.Union(result.Evidence.Select(static x => x.Fingerprint));
        var failures = state.VerificationFailures;
        if (result.Verification is { } verification)
        {
            if (verification.GoalId != state.GoalId || verification.AttemptId != attempt
                || !string.Equals(verification.Command, state.Objective.VerificationCommand, StringComparison.Ordinal)
                || verification.AuthorizationRevision != state.AuthorizationRevision
                || verification.WorkspaceRevisionAtExit != result.WorkspaceRevision
                || !verification.Foreground || !verification.DefaultWorkingDirectory || !verification.LastOperation
                || !verification.TerminationConfirmed || verification.TimedOut || verification.Cancelled
                || verification.Signal is not null || verification.ExitCode is null
                || verification.Outcome != (verification.ExitCode == 0
                    ? PersistentCommandOutcome.Completed : PersistentCommandOutcome.Failed))
                return Pause(state, PersistentPauseReason.Unverified);
            if (verification.ExitCode == 0)
                return state with { Status = PersistentStatus.Completed, Reason = PersistentPauseReason.None };
            if (!PersistentValidation.Fingerprint(verification.FailureFingerprint))
                return Pause(state, PersistentPauseReason.InvalidHostResult);
            var key = verification.FailureFingerprint!;
            fingerprints = fingerprints.Add(key);
            var count = failures.GetValueOrDefault(key) + 1;
            failures = failures.SetItem(key, count);
            if (failures.Count > 4096)
                return Pause(state, PersistentPauseReason.RoundLimit);
            if (count >= state.Limits.MaximumRepeatedFailures)
                return Pause(state with { VerificationFailures = failures }, PersistentPauseReason.RepeatedFailure);
        }
        if (fingerprints.Count > 8192 || failures.Count > 4096)
            return Pause(state, PersistentPauseReason.RoundLimit);
        var fresh = fingerprints.Count > state.EvidenceFingerprints.Count;
        state = state with
        {
            EvidenceFingerprints = fingerprints, VerificationFailures = failures,
            StalledRounds = fresh ? 0 : checked(state.StalledRounds + 1)
        };
        // A logical continuation requires fresh evidence, not merely a different model answer.
        if (!fresh)
            return Pause(state, PersistentPauseReason.NoProgress);
        if (result.Review is not { Decision: PersistentReviewDecision.Continue,
            Confidence: PersistentConfidence.Medium or PersistentConfidence.High } review
            || !PersistentValidation.Text(review.NextAction, 4_096))
            return Pause(state, result.Review?.Decision == PersistentReviewDecision.Blocked
                ? PersistentPauseReason.Blocked : PersistentPauseReason.Unverified);
        if (state.ReservedTokens >= state.Limits.TokenBudget)
            return Pause(state, PersistentPauseReason.BudgetExhausted);
        if (state.Rounds >= state.Limits.MaximumRounds)
            return Pause(state, PersistentPauseReason.RoundLimit);
        return state with { Status = PersistentStatus.Active, Reason = PersistentPauseReason.None, NextAction = review.NextAction };
    }

    private static PersistentState Pause(PersistentState state, PersistentPauseReason reason)
        => state with { Status = PersistentStatus.Paused, Reason = reason, NextAction = null };

    private PersistentState Next(PersistentState state)
        => state with { Revision = checked(state.Revision + 1), UpdatedAt = time.GetUtcNow() };

    private async ValueTask<PersistentState> ChangeIdleAsync(PersistentState state, PersistentStatus status,
        PersistentPauseReason reason, CancellationToken ct)
    {
        var next = Next(state with { Status = status, Reason = reason });
        return await store.CompareExchangeAsync(state.Scope, state.Revision, next, ct).ConfigureAwait(false)
            ? next : await RequireAsync(state.Scope, state.GoalId, ct).ConfigureAwait(false);
    }

    private async ValueTask<PersistentState> ReplaceOnceAsync(PersistentState state, PersistentState replacement,
        CancellationToken ct)
    {
        var next = Next(replacement);
        if (!await store.CompareExchangeAsync(state.Scope, state.Revision, next, ct).ConfigureAwait(false))
            throw new InvalidOperationException("Goal changed; refresh before retrying.");
        return next;
    }

    private async ValueTask<PersistentState> RequireAsync(PersistentScope scope, Guid goalId, CancellationToken ct)
    {
        var state = await store.ReadAsync(scope, ct).ConfigureAwait(false);
        if (state is null || state.GoalId != goalId)
            throw new InvalidOperationException("Goal is missing or stale.");
        PersistentValidation.State(state, scope);
        return state;
    }

    private async ValueTask<PersistentState> RequireAttemptAsync(PersistentScope scope, Guid goalId, Guid attempt,
        CancellationToken ct)
    {
        var state = await RequireAsync(scope, goalId, ct).ConfigureAwait(false);
        if (state.AttemptId != attempt || state.Status != PersistentStatus.Active)
            throw new StopTurn(state.Reason == PersistentPauseReason.None ? PersistentPauseReason.Interrupted : state.Reason);
        return state;
    }

    private async ValueTask<PersistentAuthorization> AuthorizedAsync(PersistentScope scope, CancellationToken ct)
    {
        var authorization = await host.GetAuthorizationAsync(scope, ct).ConfigureAwait(false);
        if (!authorization.Allowed || !PersistentValidation.Text(authorization.Revision, 512))
            throw new UnauthorizedAccessException("Persistent mode is not authorized.");
        return authorization;
    }

    private static bool MatchesAuthorization(PersistentState state, PersistentAuthorization authorization)
        => authorization.Allowed && authorization.Revision == state.AuthorizationRevision;
}
