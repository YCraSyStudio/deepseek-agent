using System.Collections.Immutable;

namespace YCraSy.Agent.Persistent;

// Identities must be supplied by the authenticated host, never by model output.
public sealed record PersistentScope(string UserId, string WorkspaceId, string ConversationId);

public sealed record PersistentObjective(string Text, string VerificationCommand)
{
    // Only the current, explicit user submission may be passed here.
    public static PersistentObjective? Parse(string submission)
    {
        ArgumentNullException.ThrowIfNull(submission);
        var text = submission.Trim();
        var prefix = text.StartsWith("/persistent ", StringComparison.Ordinal) ? 12
            : text.StartsWith("/goal ", StringComparison.Ordinal) ? 6 : 0;
        if (prefix == 0 || text.IndexOfAny(['\r', '\n', '\0']) >= 0)
            return null;
        var separator = text.IndexOf(" :: ", prefix, StringComparison.Ordinal);
        if (separator < 0)
            return null;
        var objective = text[prefix..separator].Trim();
        var command = text[(separator + 4)..].Trim();
        return objective.Length is > 0 and <= 16_384 && command.Length is > 0 and <= 4_096
            ? new(objective, command) : null;
    }
}

public sealed record PersistentLimits(
    long TokenBudget = 500_000,
    int MaximumOutputTokens = 8_192,
    int MaximumRounds = 256,
    int MaximumRepeatedFailures = 3);

public enum PersistentStatus
{
    Active, PauseRequested, CancelRequested, Paused, Cancelled, Completed
}

public enum PersistentPauseReason
{
    None, UserRequested, Cancelled, AuthorizationChanged, PermissionDenied, BudgetExhausted,
    RoundLimit, NoProgress, RepeatedFailure, Blocked, Unverified, ProviderUnavailable,
    Interrupted, UncertainOperation, InvalidHostResult
}

public sealed record PersistentAuthorization(bool Allowed, string Revision);

public sealed record PersistentState(
    PersistentScope Scope,
    Guid GoalId,
    long Revision,
    PersistentObjective Objective,
    PersistentLimits Limits,
    string AuthorizationRevision,
    PersistentStatus Status,
    PersistentPauseReason Reason,
    Guid? AttemptId,
    bool RequiresReconciliation,
    long ReservedTokens,
    int RequestsReserved,
    int Rounds,
    int StalledRounds,
    ImmutableHashSet<string> EvidenceFingerprints,
    ImmutableDictionary<string, int> VerificationFailures,
    string? NextAction,
    DateTimeOffset UpdatedAt)
{
    public const int FormatVersion = 1;
}

public enum PersistentReviewDecision { Continue, Blocked, Finished, Unknown }
public enum PersistentConfidence { Low, Medium, High }
public enum PersistentTurnOutcome { Completed, PermissionDenied, ProviderUnavailable, Blocked }
public enum PersistentCommandOutcome { Completed, Failed, Denied, Cancelled, Uncertain }

public sealed record PersistentReview(
    PersistentReviewDecision Decision, PersistentConfidence Confidence, string? NextAction);

// Host-generated digest of a meaningful observation (not a model-generated progress claim).
// Exclude timestamps, call IDs and other incidental differences from the canonical digest.
public sealed record PersistentEvidence(string Fingerprint);

// Produced only by the actual command execution adapter. Do not deserialize from model text.
public sealed record PersistentVerification(
    Guid GoalId, Guid AttemptId, string Command, string AuthorizationRevision,
    string WorkspaceRevisionAtExit, bool DefaultWorkingDirectory, bool Foreground,
    bool LastOperation, bool TerminationConfirmed, bool TimedOut, bool Cancelled,
    PersistentCommandOutcome Outcome, int? ExitCode, string? Signal, string? FailureFingerprint);

public sealed record PersistentTurnResult(
    PersistentTurnOutcome Outcome,
    bool OperationsSettled,
    string WorkspaceRevision,
    ImmutableArray<PersistentEvidence> Evidence,
    PersistentVerification? Verification,
    PersistentReview? Review,
    long? ReportedCumulativeTokens = null);

/// <summary>Trusted host boundary; no provider, shell or ASP.NET dependency in this assembly.</summary>
public interface IPersistentHost
{
    ValueTask<PersistentAuthorization> GetAuthorizationAsync(PersistentScope scope, CancellationToken ct);

    // Execute one logical turn, including any progress review. The host must reserve every
    // provider request (including reviews and retries), checkpoint before each operation,
    // honor cancellation and enforce its normal permissions/sandbox. Return only after all
    // operations settle; report uncertainty instead of retrying an ambiguous mutation.
    ValueTask<PersistentTurnResult> ExecuteTurnAsync(PersistentTurnContext context, CancellationToken ct);
}

public interface IPersistentStore
{
    ValueTask<PersistentState?> ReadAsync(PersistentScope scope, CancellationToken ct = default);

    // Atomically compare the complete scope revision and replace, or return false.
    // expectedRevision=null means create only. No implicit retries or last-writer-wins.
    ValueTask<bool> CompareExchangeAsync(PersistentScope scope, long? expectedRevision,
        PersistentState replacement, CancellationToken ct = default);
}

public sealed record PersistentRequestReservation(long ReservedTokens, int MaximumOutputTokens);

public sealed class PersistentTurnContext
{
    private readonly Func<long, long?, int, CancellationToken, ValueTask<PersistentRequestReservation>> reserve;
    private readonly Func<CancellationToken, ValueTask> checkpoint;

    internal PersistentTurnContext(PersistentState state,
        Func<long, long?, int, CancellationToken, ValueTask<PersistentRequestReservation>> reserve,
        Func<CancellationToken, ValueTask> checkpoint)
    {
        State = state;
        this.reserve = reserve;
        this.checkpoint = checkpoint;
    }

    public PersistentState State { get; }
    public Guid AttemptId => State.AttemptId!.Value;

    public ValueTask<PersistentRequestReservation> ReserveRequestAsync(long estimatedInputTokens,
        long? reportedCumulativeTokens, int configuredMaximumOutputTokens, CancellationToken ct = default)
        => reserve(estimatedInputTokens, reportedCumulativeTokens, configuredMaximumOutputTokens, ct);

    public ValueTask EnsureCanContinueAsync(CancellationToken ct = default) => checkpoint(ct);
}
