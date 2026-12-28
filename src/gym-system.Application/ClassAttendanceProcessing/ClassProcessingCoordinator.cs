using gym_system.Domain.ClassAttendanceProcessing;
using gym_system.Domain.Repositories;
using Microsoft.Extensions.Logging;

namespace gym_system.Application.ClassAttendanceProcessing;

public sealed class ClassProcessingCoordinator(IClassAttendanceRepository attendance,
    IClassProcessingRepository work, AttendanceConfirmationService confirmation, ClassSettlementService settlement,
    IUnitOfWork unitOfWork, IClock clock, ClassProcessingSettings settings,
    IClassProcessingErrorPolicy errors, ILogger<ClassProcessingCoordinator> logger)
{
    public const int DiagnosticEventId = 5100;
    private static readonly EventId Diagnostic = new(DiagnosticEventId, "ClassProcessing");
    private readonly string owner = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

    // Call outside the gate transaction. Never acquire or replace a class lease here.
    public async Task<bool> SettleForEntryAsync(long itemSn, string student, CancellationToken ct)
    {
        while (true)
        {
            var result = await TrySettlePendingAsync(itemSn, student, ct);
            if (result != null) return CanRecheckEntry(result.State, result.Code);
            await unitOfWork.BeginAsync(ct);
            SettlementProgress? progress;
            try
            {
                progress = await work.GetSettlementProgressAsync(itemSn, student, clock.Now(), ct);
                await unitOfWork.CommitAsync(ct);
            }
            catch { await unitOfWork.RollbackAsync(CancellationToken.None); throw; }
            if (progress?.Running != true) return CanRecheckEntry(progress?.State, progress?.Code);
            await Task.Delay(100, ct);
        }
    }

    private static bool CanRecheckEntry(string? state, string? code)
        => state == "Completed" || (state == "Skipped" && code == ClassSettlementService.NoConfirmedAttendance);

    public async Task<AttendanceConfirmationResult?> TrySettlePendingAsync(long itemSn, string userId, CancellationToken ct)
    {
        if (!settings.Enabled) return null;
        settings.Validate();
        await unitOfWork.BeginAsync(ct);
        ClassWorkItem? item = null;
        ClassWorkJob? job = null;
        var attemptId = Guid.NewGuid();
        var committing = false;
        try
        {
            await attendance.LockCalendarAsync(ct);
            var locked = await work.LockSettlementAsync(itemSn, userId, ct);
            var now = clock.Now();
            if (locked is not { } pair || pair.Item.State != "Pending" || pair.Item.Attempts >= 3
                || pair.Job.State is not ("Pending" or "Running" or "Waiting")
                || !pair.Job.SettlementDue(now) || pair.Job.StartAt.Date != now.Date
                || DateOnly.FromDateTime(now) < settings.StartDate!.Value)
            {
                await unitOfWork.RollbackAsync(CancellationToken.None);
                return null;
            }
            job = pair.Job;
            var course = await attendance.LockSessionAsync(pair.Job.SessionSn, ct);
            if (course is null || course.Cancelled || course.StartAt != pair.Job.StartAt
                || course.EndAt != pair.Job.EndAt
                || (item = await work.BeginItemAsync(pair.Item, now, ct)) is null)
            {
                await unitOfWork.RollbackAsync(CancellationToken.None);
                return null;
            }
            var result = await ProcessItemAsync(course, item, pair.Job, ct);
            committing = true;
            await unitOfWork.CommitAsync(ct);
            LogResult(pair.Job, pair.Item, item.Attempts, result, attemptId);
            return result;
        }
        catch (Exception error)
        {
            await unitOfWork.RollbackAsync(CancellationToken.None);
            if (item is not null && job is not null && error is not OperationCanceledException)
                LogItemException(job, item, attemptId, error);
            if (item != null && (committing || error is DuplicateClassDebitException)
                && await VerifyCommittedAsync(item, ct) is { } existing)
            {
                LogOutcome(job!, item, item.Attempts, existing, attemptId, "ClassWorkCommitVerified");
                return existing;
            }
            if (error is DuplicateClassDebitException)
                return new("NeedsReview", item?.AttendanceSn, "SETTLEMENT_USAGE_CONFLICT",
                    "核銷衝突且無法確認個人結算已完成，請人工核對。");
            throw;
        }
    }

    private void LogItemException(ClassWorkJob job, ClassWorkItem item, Guid attemptId, Exception error)
        => logger.LogError(Diagnostic, error,
            "{EventType} JobSn={JobSn} ItemSn={ItemSn} SessionSn={SessionSn} Phase={Phase} UserId={UserId} Attempt={Attempt} AttemptId={AttemptId}",
            "ClassWorkException", job.JobSn, item.ItemSn, job.SessionSn, job.Phase, item.UserId, item.Attempts, attemptId);

    private void LogOutcome(ClassWorkJob job, ClassWorkItem previous, int attempt,
        AttendanceConfirmationResult result, Guid attemptId, string eventType)
        => logger.Log(result.State is "NeedsReview" or "Failed" or "Blocked" ? LogLevel.Warning : LogLevel.Information,
            Diagnostic,
            "{EventType} JobSn={JobSn} ItemSn={ItemSn} SessionSn={SessionSn} Phase={Phase} UserId={UserId} Attempt={Attempt} AttemptId={AttemptId} {PreviousState} -> {CurrentState} ResultCode={ResultCode} BlockedByItemSn={BlockedByItemSn} PreviousBlockedByItemSn={PreviousBlockedByItemSn}",
            eventType, job.JobSn, previous.ItemSn, job.SessionSn, job.Phase, previous.UserId, attempt,
            attemptId, previous.State, result.State, result.Code, result.BlockedBy, previous.BlockedByItemSn);

    private void LogResult(ClassWorkJob job, ClassWorkItem previous, int attempt,
        AttendanceConfirmationResult result, Guid attemptId)
    {
        var eventType = result.State switch
        {
            "Blocked" when previous.State == "Blocked" && previous.BlockedByItemSn == result.BlockedBy => null,
            "Blocked" when previous.State == "Blocked" => "ClassWorkDependencyChanged",
            "Blocked" => "ClassWorkBlocked",
            "NeedsReview" => "ClassWorkNeedsReview",
            "Failed" => "ClassWorkRetryScheduled",
            "Completed" or "Skipped" when previous.State == "Blocked" => "ClassWorkUnblocked",
            "Completed" or "Skipped" when previous.State == "Failed" || attempt > 1 => "ClassWorkRecovered",
            _ => null
        };
        if (eventType is not null) LogOutcome(job, previous, attempt, result, attemptId, eventType);
    }

    private async Task<AttendanceConfirmationResult> ProcessItemAsync(CourseSessionWindow course,
        ClassWorkItem item, ClassWorkJob job, CancellationToken ct)
    {
        var result = job.Phase == "B" ? await settlement.SettleAsync(course, item, ct, job: job)
            : await confirmation.ConfirmAsync(course, item, ct);
        await work.CompleteItemAsync(item, result.State, result.AttendanceSn,
            result.Code, result.Message, result.BlockedBy, clock.Now(), ct);
        return result;
    }

    private async Task<AttendanceConfirmationResult?> VerifyCommittedAsync(ClassWorkItem expected, CancellationToken ct)
    {
        await unitOfWork.BeginAsync(ct);
        try
        {
            await attendance.LockCalendarAsync(ct);
            var locked = await work.LockSettlementAsync(expected.ItemSn, expected.UserId, ct);
            if (locked is not { } pair || pair.Job.JobSn != expected.JobSn) return null;
            var course = await attendance.LockSessionAsync(pair.Job.SessionSn, ct);
            if (course is null || course.Cancelled || course.StartAt != pair.Job.StartAt || course.EndAt != pair.Job.EndAt)
                return null;
            if (expected.AttendanceSn is null && pair.Item is { State: "Skipped", AttendanceSn: null,
                    ResultCode: ClassSettlementService.NoConfirmedAttendance })
                return new("Skipped", null, ClassSettlementService.NoConfirmedAttendance, "已確認略過結算。");
            var result = await settlement.SettleAsync(course, pair.Item, ct, verifyOnly: true, job: pair.Job);
            return pair.Item.State == "Completed" && pair.Item.AttendanceSn != null
                && (expected.AttendanceSn == null || expected.AttendanceSn == pair.Item.AttendanceSn)
                && result.State == "Completed" && result.AttendanceSn == pair.Item.AttendanceSn ? result : null;
        }
        finally
        {
            // Verification must never persist review flags or create dependencies.
            await unitOfWork.RollbackAsync(CancellationToken.None);
        }
    }

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        if (!settings.Enabled) return 0;
        settings.Validate();
        IReadOnlyList<long> due;
        await unitOfWork.BeginAsync(ct);
        try
        {
            await attendance.LockCalendarAsync(ct);
            var now = clock.Now();
            // Explicit rollout date avoids inventing attendance for pre-rollout schedules.
            await work.DiscoverJobsAsync(settings.StartDate!.Value, now, ct);
            due = await work.GetDueJobsAsync(now, ct);
            await unitOfWork.CommitAsync(ct);
        }
        catch { await unitOfWork.RollbackAsync(CancellationToken.None); throw; }

        var processed = 0;
        foreach (var id in due)
        {
            ct.ThrowIfCancellationRequested();
            var token = Guid.NewGuid();
            ClassWorkJob? job = null;
            IReadOnlyList<ClassWorkItem> items;
            await unitOfWork.BeginAsync(ct);
            try
            {
                await attendance.LockCalendarAsync(ct);
                job = await work.TryLeaseAsync(id, token, owner, clock.Now(), ct);
                if (job is null) { await unitOfWork.CommitAsync(ct); continue; }
                var course = await attendance.LockSessionAsync(job.SessionSn, ct);
                if (course is null || course.StartAt != job.StartAt || course.EndAt != job.EndAt)
                {
                    var code = course is null ? "SESSION_MISSING" : "SESSION_SNAPSHOT_MISMATCH";
                    var message = course is null
                        ? $"JobSn={job.JobSn} SessionSn={job.SessionSn} Phase={job.Phase} JobStart={job.StartAt:O} JobEnd={job.EndAt:O}; session missing."
                        : $"JobSn={job.JobSn} SessionSn={job.SessionSn} Phase={job.Phase} JobStart={job.StartAt:O} JobEnd={job.EndAt:O} SessionStart={course.StartAt:O} SessionEnd={course.EndAt:O}.";
                    await work.MarkJobNeedsReviewAsync(id, token, code, message, clock.Now(), ct);
                    await unitOfWork.CommitAsync(ct);
                    logger.LogWarning(Diagnostic, "{EventType} JobSn={JobSn} SessionSn={SessionSn} Phase={Phase} ResultCode={ResultCode} {PreviousState} -> {CurrentState}",
                        "ClassJobNeedsReview", id, job.SessionSn, job.Phase, code, job.State, "NeedsReview");
                    continue;
                }
                var candidates = await attendance.GetCandidatesAsync(job.SessionSn, DateOnly.FromDateTime(job.StartAt), ct,
                    includeGateHistory: job.Phase == "A");
                items = await work.EnsureItemsAsync(id, candidates, clock.Now(), ct);
                await unitOfWork.CommitAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await unitOfWork.RollbackAsync(CancellationToken.None);
                throw;
            }
            catch (Exception error)
            {
                await unitOfWork.RollbackAsync(CancellationToken.None);
                if (!errors.IsTransient(error)) throw;
                await unitOfWork.BeginAsync(ct);
                try
                {
                    await attendance.LockCalendarAsync(ct);
                    var deferred = await work.DeferTransientJobAsync(id, clock.Now(), ct);
                    await unitOfWork.CommitAsync(ct);
                    if (deferred)
                        logger.LogWarning(Diagnostic, error, "{EventType} JobSn={JobSn} SessionSn={SessionSn} Phase={Phase}",
                            "ClassJobRetryDeferred", id, job?.SessionSn, job?.Phase);
                    continue;
                }
                catch
                {
                    await unitOfWork.RollbackAsync(CancellationToken.None);
                    throw;
                }
            }

            foreach (var candidate in items.Where(x => x.State is not ("Completed" or "Skipped" or "NeedsReview")))
            {
                ClassWorkItem? item;
                var attemptId = Guid.NewGuid();
                // Persist the attempt before execution: restarts cannot reset retry counts, and
                // admission can distinguish this student's processing from an idle pending item.
                await unitOfWork.BeginAsync(ct);
                try
                {
                    await attendance.LockCalendarAsync(ct);
                    await work.VerifyAndRenewLeaseAsync(id, token, clock.Now(), ct);
                    if (candidate.Attempts >= 3 || clock.Now().Date != job.StartAt.Date)
                    {
                        var review = new AttendanceConfirmationResult("NeedsReview", candidate.AttendanceSn,
                            clock.Now().Date != job.StartAt.Date ? "CROSS_DAY_WORK_REVIEW" : "CLASS_WORK_ATTEMPTS_EXHAUSTED",
                            "跨日未完成或自動嘗試已達上限，保留原資料交人工確認。");
                        await work.CompleteItemAsync(candidate, review.State, review.AttendanceSn,
                            review.Code, review.Message, null, clock.Now(), ct);
                        await unitOfWork.CommitAsync(ct);
                        LogOutcome(job, candidate, candidate.Attempts, review, attemptId, "ClassWorkNeedsReview");
                        continue;
                    }
                    item = await work.BeginItemAsync(candidate, clock.Now(), ct);
                    await unitOfWork.CommitAsync(ct);
                }
                catch { await unitOfWork.RollbackAsync(CancellationToken.None); throw; }
                if (item is null) continue;
                var committing = false;
                await unitOfWork.BeginAsync(ct);
                try
                {
                    await attendance.LockCalendarAsync(ct);
                    var currentJob = await work.VerifyAndRenewLeaseAsync(id, token, clock.Now(), ct);
                    var course = await attendance.LockSessionAsync(currentJob.SessionSn, ct)
                        ?? throw new InvalidOperationException("Class session is missing.");
                    var result = await ProcessItemAsync(course, item, currentJob, ct);
                    committing = true;
                    await unitOfWork.CommitAsync(ct);
                    LogResult(currentJob, candidate, item.Attempts, result, attemptId);
                }
                catch (OperationCanceledException) { await unitOfWork.RollbackAsync(CancellationToken.None); throw; }
                catch (Exception error)
                {
                    await unitOfWork.RollbackAsync(CancellationToken.None);
                    LogItemException(job, item, attemptId, error);
                    if (job.Phase == "B" && (committing || error is DuplicateClassDebitException)
                        && await VerifyCommittedAsync(item, ct) is { } existing)
                    {
                        LogOutcome(job, candidate, item.Attempts, existing, attemptId, "ClassWorkCommitVerified");
                        continue;
                    }
                    await unitOfWork.BeginAsync(ct);
                    try
                    {
                        await attendance.LockCalendarAsync(ct);
                        await work.VerifyAndRenewLeaseAsync(id, token, clock.Now(), ct);
                        var retry = errors.IsTransient(error) && item.Attempts < 3 && clock.Now().Date == job.StartAt.Date;
                        var failure = new AttendanceConfirmationResult(retry ? "Failed" : "NeedsReview", item.AttendanceSn,
                            retry ? "CLASS_WORK_TRANSIENT_FAILURE" : "CLASS_WORK_REVIEW_REQUIRED",
                            retry ? "暫時性技術錯誤，保留未完成進度重試。" : "處理未完成，請核對資料與系統日誌；不視為票券不足。");
                        await work.CompleteItemAsync(item, failure.State, failure.AttendanceSn, failure.Code,
                            failure.Message, null, clock.Now(), ct);
                        await unitOfWork.CommitAsync(ct);
                        LogResult(job, candidate, item.Attempts, failure, attemptId);
                    }
                    catch { await unitOfWork.RollbackAsync(CancellationToken.None); throw; }
                }
            }
            await unitOfWork.BeginAsync(ct);
            try
            {
                await attendance.LockCalendarAsync(ct);
                await work.FinishBatchAsync(id, token, clock.Now(), ct);
                await unitOfWork.CommitAsync(ct);
            }
            catch { await unitOfWork.RollbackAsync(CancellationToken.None); throw; }
            processed++;
        }
        return processed;
    }
}
