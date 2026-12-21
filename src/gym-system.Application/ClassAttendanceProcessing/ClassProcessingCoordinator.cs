using gym_system.Domain.ClassAttendanceProcessing;
using gym_system.Domain.Repositories;
using Microsoft.Extensions.Logging;

namespace gym_system.Application.ClassAttendanceProcessing;

public sealed class ClassProcessingCoordinator(IClassAttendanceRepository attendance,
    IClassProcessingRepository work, AttendanceConfirmationService confirmation, ClassSettlementService settlement,
    IUnitOfWork unitOfWork, IClock clock, ClassProcessingSettings settings,
    IClassProcessingErrorPolicy errors, ILogger<ClassProcessingCoordinator> logger)
{
    private readonly string owner = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

    // Call outside the gate transaction. Never acquire or replace a class lease here.
    public async Task<bool> SettleForEntryAsync(long itemSn, string student, CancellationToken ct)
    {
        while (true)
        {
            var result = await TrySettlePendingAsync(itemSn, student, ct);
            if (result != null) return result.State == "Completed";
            await unitOfWork.BeginAsync(ct);
            SettlementProgress? progress;
            try
            {
                progress = await work.GetSettlementProgressAsync(itemSn, student, clock.Now(), ct);
                await unitOfWork.CommitAsync(ct);
            }
            catch { await unitOfWork.RollbackAsync(CancellationToken.None); throw; }
            if (progress?.Running != true) return progress?.State == "Completed";
            await Task.Delay(100, ct);
        }
    }

    public async Task<AttendanceConfirmationResult?> TrySettlePendingAsync(long itemSn, string userId, CancellationToken ct)
    {
        if (!settings.Enabled) return null;
        settings.Validate();
        await unitOfWork.BeginAsync(ct);
        ClassWorkItem? item = null;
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
            return result;
        }
        catch (Exception error)
        {
            await unitOfWork.RollbackAsync(CancellationToken.None);
            if (item != null && (committing || error is DuplicateClassDebitException)
                && await VerifyCommittedAsync(item, ct) is { } existing) return existing;
            if (error is DuplicateClassDebitException)
                return new("NeedsReview", item?.AttendanceSn, "SETTLEMENT_USAGE_CONFLICT",
                    "核銷衝突且無法確認個人結算已完成，請人工核對。");
            throw;
        }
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
            ClassWorkJob? job;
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
                    logger.LogWarning("Class job requires integrity review. JobSn={JobSn} SessionSn={SessionSn} Phase={Phase} Code={Code} JobStart={JobStart} JobEnd={JobEnd} SessionStart={SessionStart} SessionEnd={SessionEnd}",
                        id, job.SessionSn, job.Phase, code, job.StartAt, job.EndAt, course?.StartAt, course?.EndAt);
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
                        logger.LogWarning(error, "Class job initialization deferred after transient failure. JobSn={JobSn}", id);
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
                // Persist the attempt before execution: restarts cannot reset retry counts, and
                // admission can distinguish this student's processing from an idle pending item.
                await unitOfWork.BeginAsync(ct);
                try
                {
                    await attendance.LockCalendarAsync(ct);
                    await work.VerifyAndRenewLeaseAsync(id, token, clock.Now(), ct);
                    if (candidate.Attempts >= 3 || clock.Now().Date != job.StartAt.Date)
                    {
                        await work.CompleteItemAsync(candidate, "NeedsReview", candidate.AttendanceSn,
                            clock.Now().Date != job.StartAt.Date ? "CROSS_DAY_WORK_REVIEW" : "CLASS_WORK_ATTEMPTS_EXHAUSTED",
                            "跨日未完成或自動嘗試已達上限，保留原資料交人工確認。", null, clock.Now(), ct);
                        await unitOfWork.CommitAsync(ct);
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
                    await ProcessItemAsync(course, item, currentJob, ct);
                    committing = true;
                    await unitOfWork.CommitAsync(ct);
                }
                catch (OperationCanceledException) { await unitOfWork.RollbackAsync(CancellationToken.None); throw; }
                catch (Exception error)
                {
                    await unitOfWork.RollbackAsync(CancellationToken.None);
                    if (job.Phase == "B" && (committing || error is DuplicateClassDebitException)
                        && await VerifyCommittedAsync(item, ct) != null) continue;
                    logger.LogError(error, "Class work item failed. JobSn={JobSn} ItemSn={ItemSn}", id, item.ItemSn);
                    await unitOfWork.BeginAsync(ct);
                    try
                    {
                        await attendance.LockCalendarAsync(ct);
                        await work.VerifyAndRenewLeaseAsync(id, token, clock.Now(), ct);
                        var retry = errors.IsTransient(error) && item.Attempts < 3 && clock.Now().Date == job.StartAt.Date;
                        await work.CompleteItemAsync(item, retry ? "Failed" : "NeedsReview", item.AttendanceSn,
                            retry ? "CLASS_WORK_TRANSIENT_FAILURE" : "CLASS_WORK_REVIEW_REQUIRED",
                            retry ? "暫時性技術錯誤，保留未完成進度重試。" : "處理未完成，請核對資料與系統日誌；不視為票券不足。",
                            null, clock.Now(), ct);
                        await unitOfWork.CommitAsync(ct);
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
