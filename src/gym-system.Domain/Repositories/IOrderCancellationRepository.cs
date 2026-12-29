namespace gym_system.Domain.Repositories;

public interface IOrderCancellationRepository
{
    Task<CancellationSet> LockPassesAsync(LockedOrder order, CancellationToken ct);
    Task<IReadOnlyList<UsageEvidence>> ReadEvidenceAsync(string ownerId, IReadOnlyList<CancellationPass> targets, CancellationToken ct);
    Task CancelAsync(CancellationWrite change, CancellationToken ct);
    Task AuditAsync(CancellationWrite change, CancellationToken ct);
}

public sealed record CancellationPass(int Sn, string Id, int OrderSn, int ItemSn, string OwnerId,
    string Status, int? SourceSn, int? Total, int? Remaining, bool IsPack);

public sealed record CancellationSet(DateTime CreatedAt, IReadOnlyList<CancellationPass> Passes, bool ForeignPass);

public sealed record CancellationWrite(LockedOrder Order, IReadOnlyList<CancellationPass> Targets,
    string Reason, string OperatorId, DateTime At, Guid BatchId);

public enum UsageDecision { Clear, Pending, Review, Used }

public sealed record UsageEvidence(string? PassId, string? OwnerId, string Kind, DateTime At,
    bool Simulated = false, bool AffectsPresence = true, bool ConflictingOwner = false)
{
    public UsageDecision Classify(string owner, DateTime created, IReadOnlySet<string> targets)
    {
        if (Simulated) return UsageDecision.Clear;
        var bound = PassId != null && targets.Contains(PassId);
        var actual = Kind is "CheckIn" or "CheckOut" || Kind == "Succeeded" && AffectsPresence;
        if (!bound || OwnerId != owner || ConflictingOwner)
        {
            var ambiguous = OwnerId == owner && (string.IsNullOrWhiteSpace(PassId) || ConflictingOwner)
                || bound && OwnerId != owner;
            return ambiguous && actual && At >= created ? UsageDecision.Review : UsageDecision.Clear;
        }

        if (actual) return UsageDecision.Used;
        return Kind switch
        {
            "Consume" or "Consumed" => UsageDecision.Used,
            "Requested" or "Reserved" => UsageDecision.Pending,
            "Unknown" or "NeedsReview" or "Fixed" => UsageDecision.Review,
            _ => UsageDecision.Clear
        };
    }
}

public static class CancellationUsage
{
    public static UsageDecision Evaluate(string owner, DateTime created, IReadOnlyList<CancellationPass> targets,
        IEnumerable<UsageEvidence> evidence)
    {
        var ids = targets.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = evidence.Select(e => e.Classify(owner, created, ids)).DefaultIfEmpty().Max();
        foreach (var p in targets)
        {
            if (p.Status == "Depleted" || p.Remaining < p.Total) return UsageDecision.Used;
            if (p.IsPack && result != UsageDecision.Used && (p.Total != p.Remaining || p.Total is null or <= 0))
                result = UsageDecision.Review;
        }
        return result;
    }
}
