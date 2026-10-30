using gym_system.Domain.ClassAttendanceProcessing;
using gym_system.Domain.Enums;
using gym_system.Domain.Repositories;

namespace gym_system.Application.ClassAttendanceProcessing;

public sealed record ManualPresenceCorrection(long CorrectionSn, Guid RequestId, string UserId,
    int? AttendanceSn, string BeforePresence, string AfterPresence, string Reason,
    string OperatorId, DateTime CorrectedAt);

public interface IManualPresenceCorrectionRepository
{
    Task<ManualPresenceCorrection?> FindByRequestIdAsync(Guid requestId, CancellationToken ct);
    Task<ManualPresenceCorrection> InsertAsync(Guid requestId, string userId, string beforePresence,
        string afterPresence, string reason, string operatorId, DateTime correctedAt, CancellationToken ct,
        int? attendanceSn = null);
}

public sealed class ManualPresenceCorrectionService(IManualPresenceCorrectionRepository corrections,
    IClassAttendanceRepository attendance, IClassAdmissionService admission,
    IStudentProfileRepository profiles, IUserRoleRepository roles, ITicketPassRepository passes,
    IUnitOfWork unitOfWork, IClock clock)
{
    public async Task<CurrentPresence> GetCurrentAsync(string studentId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(studentId)) throw new ArgumentException("Student ID is required.");
        await unitOfWork.BeginAsync(ct);
        try
        {
            await attendance.LockCalendarAsync(ct);
            await passes.LockOwnerAsync(studentId, ct);
            if (await profiles.FindByUserIdAsync(studentId, ct) is null)
                throw new KeyNotFoundException("Student profile is missing.");
            var now = clock.Now();
            var result = await CurrentAsync(studentId, now, ct);
            await unitOfWork.CommitAsync(ct);
            return result;
        }
        catch
        {
            await unitOfWork.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<ManualPresenceCorrection> CorrectAsync(Guid requestId, string studentId,
        string targetPresence, string reason, string operatorId, CancellationToken ct, int? attendanceSn = null)
    {
        if (requestId == Guid.Empty || string.IsNullOrWhiteSpace(studentId) || studentId.Length > 50
            || targetPresence is not ("Inside" or "Outside")
            || (attendanceSn.HasValue && targetPresence != "Outside")
            || string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 500
            || string.IsNullOrWhiteSpace(operatorId) || operatorId.Length > 50)
            throw new ArgumentException("Invalid manual presence correction.");
        reason = reason.Trim();
        operatorId = operatorId.Trim();
        await unitOfWork.BeginAsync(ct);
        try
        {
            await attendance.LockCalendarAsync(ct);
            await passes.LockOwnerAsync(studentId, ct);
            var existing = await corrections.FindByRequestIdAsync(requestId, ct);
            if (existing is not null)
            {
                if (existing.UserId != studentId || existing.AfterPresence != targetPresence
                    || existing.Reason != reason || existing.OperatorId != operatorId
                    || existing.AttendanceSn != attendanceSn)
                    throw new InvalidOperationException("The same request ID was used for a different correction.");
                await unitOfWork.CommitAsync(ct);
                return existing;
            }
            if (await profiles.FindByUserIdAsync(studentId, ct) is null)
                throw new InvalidOperationException("Student profile is missing.");
            var activeRoles = (await roles.GetActiveRolesAsync(studentId, ct))
                .Where(x => x.IsActive).Select(x => x.RoleCode).ToArray();
            if (!activeRoles.Contains(UserRoleCode.Student)
                || activeRoles.Any(x => x is UserRoleCode.Admin or UserRoleCode.Staff or UserRoleCode.Instructor))
                throw new InvalidOperationException("User does not have a student-only access role.");

            if (attendanceSn is int selectedAttendanceSn)
            {
                var selected = (await attendance.GetAttendancesAsync(studentId, null, ct))
                    .SingleOrDefault(x => x.AttendanceSn == selectedAttendanceSn);
                if (selected is null) throw new KeyNotFoundException("Attendance record was not found for this student.");
                if (selected.Status != "CheckIn")
                    throw new InvalidOperationException("Only an attended class without a recorded exit can be used for a manual exit.");
            }

            var now = clock.Now();
            var current = await CurrentAsync(studentId, now, ct);
            if (current.State == CurrentPresenceState.NeedsReview)
                throw new InvalidOperationException("Current presence has unresolved events: " + current.Reason);
            var before = current.State.ToString();
            if (before == targetPresence)
                throw new InvalidOperationException("Current presence already has the requested state.");

            var created = await corrections.InsertAsync(requestId, studentId, before,
                targetPresence, reason, operatorId, now, ct, attendanceSn);
            if (targetPresence == "Inside")
            {
                var preparation = await admission.PrepareManualEntryAsync(created.CorrectionSn, studentId, ct);
                if (!preparation.Allowed)
                    throw new InvalidOperationException(preparation.Code + ": " + preparation.Message);
            }
            else
                await admission.CompleteManualExitAsync(created.CorrectionSn, studentId, now, ct, attendanceSn);

            var completed = await corrections.FindByRequestIdAsync(requestId, ct)
                ?? throw new InvalidOperationException("Manual correction was not readable after processing.");
            await unitOfWork.CommitAsync(ct);
            return completed;
        }
        catch
        {
            await unitOfWork.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<CurrentPresence> CurrentAsync(string studentId, DateTime now, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(now);
        var today = await attendance.GetEventsAsync(studentId, day, ct);
        var priorUnclosedEntry = await attendance.HadUnclosedEntryBeforeDayAsync(studentId, day, ct);
        return ClassPresenceHistory.CurrentAt(today, now, priorUnclosedEntry);
    }
}
