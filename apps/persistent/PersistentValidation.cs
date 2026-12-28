namespace YCraSy.Agent.Persistent;

internal static class PersistentValidation
{
    internal static void Scope(PersistentScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (!Text(scope.UserId, 512) || !Text(scope.WorkspaceId, 512) || !Text(scope.ConversationId, 512))
            throw new ArgumentException("Invalid persistent scope.", nameof(scope));
    }

    internal static bool Text(string? value, int max) => !string.IsNullOrWhiteSpace(value)
        && value.Length <= max && !value.Contains('\0');

    internal static void Objective(PersistentObjective goal)
    {
        ArgumentNullException.ThrowIfNull(goal);
        if (!Text(goal.Text, 16_384) || !Text(goal.VerificationCommand, 4_096)
            || goal.VerificationCommand.IndexOfAny(['\r', '\n']) >= 0)
            throw new ArgumentException("A bounded objective and exact single-line verification command are required.");
    }

    internal static void Limits(PersistentLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        if (limits.TokenBudget is <= 0 or > 100_000_000
            || limits.MaximumOutputTokens is <= 0 or > 8_192
            || limits.MaximumRounds is <= 0 or > 4_096
            || limits.MaximumRepeatedFailures is <= 0 or > 100)
            throw new ArgumentException("Invalid persistent limits.");
    }

    internal static bool Fingerprint(string? value) => value is { Length: 64 }
        && value.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static void State(PersistentState state, PersistentScope scope)
    {
        Scope(scope);
        ArgumentNullException.ThrowIfNull(state);
        Objective(state.Objective);
        Limits(state.Limits);
        if (state.Scope != scope || state.Revision <= 0 || state.GoalId == Guid.Empty
            || !Text(state.AuthorizationRevision, 512) || !Enum.IsDefined(state.Status)
            || !Enum.IsDefined(state.Reason) || state.AttemptId == Guid.Empty
            || (state.Status is PersistentStatus.PauseRequested or PersistentStatus.CancelRequested && state.AttemptId is null)
            || (state.Status is PersistentStatus.Paused or PersistentStatus.Cancelled or PersistentStatus.Completed && state.AttemptId is not null)
            || (state.Status is PersistentStatus.Active or PersistentStatus.Completed && state.RequiresReconciliation)
            || (state.Status is PersistentStatus.Active or PersistentStatus.Completed) != (state.Reason == PersistentPauseReason.None)
            || state.ReservedTokens < 0 || state.RequestsReserved < 0 || state.Rounds < 0
            || state.Rounds > state.Limits.MaximumRounds || state.StalledRounds < 0
            || state.EvidenceFingerprints is null || state.EvidenceFingerprints.Count > 8192
            || state.EvidenceFingerprints.Any(static x => !Fingerprint(x))
            || state.VerificationFailures is null || state.VerificationFailures.Count > 4096
            || state.VerificationFailures.Any(static x => !Fingerprint(x.Key) || x.Value <= 0)
            || state.NextAction is not null && !Text(state.NextAction, 4_096))
            throw new InvalidDataException("Invalid persistent state. Refusing to resume.");
    }
}
