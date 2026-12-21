namespace gym_system.Domain.ClassAttendanceProcessing;

public sealed record SettlementProgress(string State, string? Code, string? Message, bool Running);
public sealed record ClassJobIntegrityReview(string Code, string Message);

public interface IClassProcessingRepository
{
    Task<bool> IsImmediateSettlementStartedAsync(int sessionSn, CancellationToken ct);
    Task DiscoverJobsAsync(DateOnly startDate, DateTime now, CancellationToken ct);
    Task<IReadOnlyList<long>> GetDueJobsAsync(DateTime now, CancellationToken ct);
    Task<ClassWorkJob?> TryLeaseAsync(long jobSn, Guid token, string owner, DateTime now, CancellationToken ct);
    Task<ClassWorkJob> VerifyAndRenewLeaseAsync(long jobSn, Guid token, DateTime now, CancellationToken ct);
    Task MarkJobNeedsReviewAsync(long jobSn, Guid token, string code, string message, DateTime now, CancellationToken ct);
    Task<bool> DeferTransientJobAsync(long jobSn, DateTime now, CancellationToken ct);
    Task<ClassJobIntegrityReview?> GetSessionIntegrityReviewAsync(int sessionSn, CancellationToken ct);
    Task<IReadOnlyList<ClassWorkItem>> EnsureItemsAsync(long jobSn, IReadOnlyList<string> users, DateTime now, CancellationToken ct);
    Task<(ClassWorkJob Job, ClassWorkItem Item)?> LockSettlementAsync(long itemSn, string userId, CancellationToken ct);
    Task<ClassWorkItem?> BeginItemAsync(ClassWorkItem original, DateTime now, CancellationToken ct);
    Task<SettlementProgress?> GetSettlementProgressAsync(long itemSn, string userId, DateTime now, CancellationToken ct);
    Task CompleteItemAsync(ClassWorkItem original, string state, int? attendanceSn, string code,
        string message, long? blockedBy, DateTime now, CancellationToken ct);
    Task FinishBatchAsync(long jobSn, Guid token, DateTime now, CancellationToken ct);
}
