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

    internal void Merge(PhaseUsage other)
    {
        Requests += other.Requests;
        Reported += other.Reported;
        ReasoningReported += other.ReasoningReported;
        CacheHitReported += other.CacheHitReported;
        CacheMissReported += other.CacheMissReported;
        if (other.InputTokens != null) InputTokens = (InputTokens ?? 0) + other.InputTokens;
        if (other.OutputTokens != null) OutputTokens = (OutputTokens ?? 0) + other.OutputTokens;
        if (other.TotalTokens != null) TotalTokens = (TotalTokens ?? 0) + other.TotalTokens;
        if (other.ReasoningTokens != null) ReasoningTokens = (ReasoningTokens ?? 0) + other.ReasoningTokens;
        if (other.CacheHitTokens != null) CacheHitTokens = (CacheHitTokens ?? 0) + other.CacheHitTokens;
        if (other.CacheMissTokens != null) CacheMissTokens = (CacheMissTokens ?? 0) + other.CacheMissTokens;
    }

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

    public int? PriceCatalogVersion { get; set; }
    public string? Currency { get; set; }
    public decimal? CostUsd { get; set; }
    public string? PricedAt { get; set; }
    public UsageAggregate[]? ByModel { get; set; }

    public static object ConversationTotals(IEnumerable<Turn> turns)
    {
        var all = turns.Select(t => t.Usage).OfType<UsageAggregate>().Where(u => u.Count > 0)
            .SelectMany(u => u.ByModel ?? [u]).ToArray();
        var byModel = all.GroupBy(u => (u.Model, u.OfficialEndpoint)).Select(g => Combine(g.ToArray())).ToArray();
        return new { byModel, total = byModel.Length == 0 ? null : Combine(byModel) };
    }

    public static UsageAggregate Combine(params UsageAggregate[] entries)
    {
        if (entries.Length == 1) return entries[0];
        var grouped = new UsageAggregate { Model = entries.Select(u => u.Model).Distinct().Count() == 1
            ? entries[0].Model : "multiple", OfficialEndpoint = entries.All(u => u.OfficialEndpoint) };
        if (grouped.Model == "multiple") grouped.ByModel = entries;
        foreach (var item in entries)
        {
            grouped.Merge(item);
            grouped.Count += item.Count;
            foreach (var (phase, value) in item.ByPhase)
            {
                if (!grouped.ByPhase.ContainsKey(phase)) grouped.ByPhase[phase] = new();
                grouped.ByPhase[phase].Merge(value);
            }
        }
        if (entries.All(u => u.CostUsd != null))
        {
            grouped.PriceCatalogVersion = 2;
            grouped.Currency = "USD";
            grouped.CostUsd = entries.Sum(u => u.CostUsd);
            grouped.PricedAt = entries.Last().PricedAt;
        }
        return grouped;
    }

    public void Record(int round, TokenCounts? counts) => RecordPhase(round == 1 ? "primary" : "tool_round", counts);

    public void RecordPhase(string phase, TokenCounts? counts)
    {
        if (!ByPhase.ContainsKey(phase)) ByPhase[phase] = new();
        ByPhase[phase].Add(counts);
        Add(counts);
        Count++;
        if (!OfficialEndpoint || Model is not ("deepseek-flash" or "deepseek-v4-pro") ||
            CacheHitReported != Count || CacheMissReported != Count || Reported != Count)
        {
            CostUsd = null;
            return;
        }
        // Mirror the repository's version 2 USD catalog. Keep historical estimates at request time.
        var instant = DateTime.UtcNow;
        var peak = instant.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) &&
            instant.Hour is (>= 1 and < 4) or (>= 6 and < 10);
        var (miss, hit, output) = Model == "deepseek-flash" ? (.15m, .003m, .6m) : (.66m, .022m, 1.98m);
        var amount = (counts!.Miss!.Value * miss + counts.Hit!.Value * hit + counts.Output * output) *
            (peak ? 2 : 1) / 1_000_000;
        PriceCatalogVersion = 2;
        Currency = "USD";
        PricedAt = instant.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        CostUsd = (CostUsd ?? 0) + Math.Round(amount, 6, MidpointRounding.AwayFromZero);
    }
}
