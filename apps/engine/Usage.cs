namespace YCraSy.Agent.Runtime.Model;

public sealed record TokenCounts(int Input, int Output, int Total, int? Reasoning, int? Hit, int? Miss);

public class PhaseUsage
{
    public int Requests { get; set; }
    public int Reported { get; set; }
    public int ReasoningReported { get; set; }
    public int CacheHitReported { get; set; }
    public int CacheMissReported { get; set; }
    public long? InputTokens { get; set; }
    public long? OutputTokens { get; set; }
    public long? TotalTokens { get; set; }
    public long? ReasoningTokens { get; set; }
    public long? CacheHitTokens { get; set; }
    public long? CacheMissTokens { get; set; }

    protected internal void Add(TokenCounts? usage)
    {
        Requests++;
        if (usage == null) return;
        Reported++;
        InputTokens = (InputTokens ?? 0) + usage.Input;
        OutputTokens = (OutputTokens ?? 0) + usage.Output;
        TotalTokens = (TotalTokens ?? 0) + usage.Total;
        if (usage.Reasoning is int reasoning) { ReasoningReported++; ReasoningTokens = (ReasoningTokens ?? 0) + reasoning; }
        if (usage.Hit is int hit) { CacheHitReported++; CacheHitTokens = (CacheHitTokens ?? 0) + hit; }
        if (usage.Miss is int miss) { CacheMissReported++; CacheMissTokens = (CacheMissTokens ?? 0) + miss; }
    }
}

public sealed class UsageAggregate : PhaseUsage
{
    public int SchemaVersion { get; init; } = 1;
    public bool OfficialEndpoint { get; init; }
    public required string Model { get; init; }
    public int Count { get; set; }
    public Dictionary<string, PhaseUsage> ByPhase { get; init; } = [];

    public void Record(int round, TokenCounts? counts) => RecordPhase(round == 1 ? "primary" : "tool_round", counts);

    public void RecordPhase(string phase, TokenCounts? counts)
    {
        if (!ByPhase.ContainsKey(phase)) ByPhase[phase] = new();
        ByPhase[phase].Add(counts);
        Add(counts);
        Count++;
    }
}
