using gym_system.Application.TicketsUseCase.Services;
using gym_system.Domain.ClassAttendanceProcessing;
using gym_system.Domain.Entities.Devices;
using gym_system.Domain.Repositories;

namespace gym_system.Application.ClassAttendanceProcessing;

public sealed record ClassPreparation(bool Allowed, string Code, string Message, long? SettlementItemSn = null,
    int? SessionSn = null, DateTime? CutoffAt = null);
public sealed record ClassCompletion(string? Code = null, string? Message = null);

public interface IClassAdmissionService
{
    Task<ClassPreparation> ResumeEntryAsync(Guid requestId, string studentId, ClassPreparation original, CancellationToken ct)
        => throw new NotSupportedException();
    Task LockAsync(CancellationToken ct);
    Task<ClassPreparation> PrepareEntryAsync(Guid requestId, string studentId, CancellationToken ct);
    Task<ClassPreparation> PrepareManualEntryAsync(long correctionSn, string studentId, CancellationToken ct);
    Task CompleteManualExitAsync(long correctionSn, string userId, DateTime correctedAt, CancellationToken ct,
        int? attendanceSn = null);
    Task<ClassCompletion> CompleteAsync(Guid requestId, string userId, GateDirection direction,
        string outcome, bool simulated, DateTime respondedAt, CancellationToken ct);
}

public sealed class ClassAdmissionService(IClassAttendanceRepository attendance,
    ICreditReservationRepository reservations, CreditReservationService credits,
    ITicketPassRepository passes, ICurrentTicketService currentTickets, IStudentProfileRepository profiles,
    IClock clock, ClassProcessingSettings settings, IClassProcessingRepository work,
    AdjacentSettlementService adjacent) : IClassAdmissionService
{
    public Task LockAsync(CancellationToken ct) => attendance.LockCalendarAsync(ct);

    public Task<ClassPreparation> PrepareEntryAsync(Guid requestId, string studentId, CancellationToken ct)
        => PrepareEntryCoreAsync(requestId, null, studentId, ct);

    public Task<ClassPreparation> PrepareManualEntryAsync(long correctionSn, string studentId, CancellationToken ct)
        => PrepareEntryCoreAsync(null, correctionSn, studentId, ct);

    public Task<ClassPreparation> ResumeEntryAsync(Guid requestId, string studentId, ClassPreparation original, CancellationToken ct)
        => PrepareEntryCoreAsync(requestId, null, studentId, ct, original);

    private async Task<ClassPreparation> PrepareEntryCoreAsync(Guid? requestId, long? correctionSn,
        string studentId, CancellationToken ct, ClassPreparation? original = null)
    {
        if ((requestId is null) == (correctionSn is null)) throw new ArgumentException("Exactly one entry source is required.");
        if (!settings.Enabled) return new(false, "CLASS_PROCESSING_NOT_ENABLED", "課程進場處理尚未啟用，請洽工作人員。");
        await attendance.LockCalendarAsync(ct);
        var now = clock.Now();
        await passes.LockOwnerAsync(studentId, ct);
        var courses = await attendance.GetSessionsAsync(DateOnly.FromDateTime(now), ct);
        var existing = await attendance.GetAttendancesAsync(studentId, DateOnly.FromDateTime(now), ct);
        var decision = ClassAdmissionPolicy.Select(now, courses,
            existing.Select(x => new AttendancePermit(x.SessionSn, x.Status is "CheckIn" or "CheckOut", x.Eligibility == "Eligible")).ToArray());
        if (!decision.Allowed)
        {
            var pendingCourse = courses.FirstOrDefault(c => now > c.CutoffAt && now <= c.ReturnUntil
                && existing.Any(x => x.SessionSn == c.SessionSn && x.Status == "Pending"));
            if (pendingCourse is not null)
            {
                if (await work.GetSessionIntegrityReviewAsync(pendingCourse.SessionSn, ct) is not null)
                    return new(false, "CLASS_SESSION_REVIEW", "場次資料待維運處理，請洽工作人員。");
                return new(false, "CLASS_CONFIRMATION_PENDING", "此堂出席確認中，請稍後再試或洽工作人員。");
            }
            return new(false, decision.Code, "目前不在可進場或回場的課程時段。");
        }
        var course = decision.Session!;
        if (original != null && (course.SessionSn != original.SessionSn || course.CutoffAt != original.CutoffAt
            || now > original.CutoffAt || decision.Kind == ClassAdmissionKind.Return))
            return new(false, "CLASS_WINDOW_CHANGED", "課程時段已變更，請重新確認。");
        var presence = ClassPresenceHistory.At(await attendance.GetEventsAsync(studentId, DateOnly.FromDateTime(now), ct), now, requestId);
        if (original != null && presence.Inside)
            return new(false, "CLASS_ALREADY_INSIDE", "學生已在館內。");
        if (!presence.Known)
            return new(false, "CLASS_GATE_RESULT_REVIEW", "先前進出結果尚未確認，請洽工作人員。");
        await attendance.EnsureJobsAsync(course, now, ct);
        var row = existing.SingleOrDefault(x => x.SessionSn == course.SessionSn);
        if (await work.GetSessionIntegrityReviewAsync(course.SessionSn, ct) is not null)
            return new(false, "CLASS_SESSION_REVIEW", "場次資料待維運處理，請洽工作人員。");
        if (row?.Status == "NeedsReview") return new(false, "CLASS_ATTENDANCE_REVIEW", "此堂出席仍待確認，請洽工作人員。");

        if (decision.Kind == ClassAdmissionKind.Return)
        {
            if (now >= course.EndAt && await work.IsImmediateSettlementStartedAsync(course.SessionSn, ct))
                return new(false, "CLASS_RETURN_CLOSED", "本堂已開始結算，取物請洽工作人員。");
            if (row?.ConfirmedEligible != true || row.PassId is null)
                return new(false, "CLASS_RETURN_NOT_ELIGIBLE", "沒有此堂有效回場資格。");
            var source = await attendance.FindTicketAsync(studentId, row.PassId, ct);
            var holds = await reservations.GetByAttendanceAsync(row.AttendanceSn, ct);
            if (source?.UsableAt(now) != true || holds.Any(x => x.State == CreditReservationState.NeedsReview)
                || (source.Type == "PACK" && !holds.Any(x => x.State == CreditReservationState.Fixed)))
                return new(false, "CLASS_RETURN_REVIEW", "原出席票券或占用有異常，請洽工作人員。");
            await BindEntryAsync(requestId, correctionSn, studentId,
                new(row.AttendanceSn, holds.SingleOrDefault(x => x.State == CreditReservationState.Fixed)?.ReservationSn,
                    "Return", false, false), ct);
            if (correctionSn is not null && row.Status == "CheckOut")
                await attendance.UpdateAttendanceAsync(row, row with {
                    Status = "CheckIn", CheckOutAt = null, UpdatedAt = now }, ct);
            return new(true, decision.Code, "符合原課程回場資格。");
        }

        if (await attendance.GetPriorUnsettledAsync(studentId, course.StartAt, ct) is long priorItem)
        {
            var restriction = await adjacent.CheckAsync(studentId, course, priorItem, now, ct);
            if (restriction != null) return restriction with { SessionSn = course.SessionSn, CutoffAt = course.CutoffAt };
        }
        var current = await currentTickets.ReconcileAsync(studentId, now, "SYSTEM", ct);
        var ticket = current is null ? null : await attendance.FindTicketAsync(studentId, current.TicketId, ct);
        if (ticket?.UsableAt(now) != true) return new(false, "CLASS_NO_USABLE_TICKET", "目前沒有可用票券。");

        var createdPending = row is null || row.Status == "Cancelled";
        if (row is null)
            row = await attendance.InsertAttendanceAsync(new(0, studentId, course.SessionSn,
                "Pending", null, ticket.PassId, now, now), ct);
        else if (row.Status is "Pending" or "Cancelled")
            row = await attendance.UpdateAttendanceAsync(row, row with { Status = "Pending", Eligibility = null,
                PassId = ticket.PassId, UpdatedAt = now }, ct);
        else return new(false, "CLASS_ATTENDANCE_REVIEW", "出席狀態與時段不一致，請洽工作人員。");

        if (correctionSn is long manualCorrectionSn)
            await attendance.BindManualCorrectionAsync(manualCorrectionSn, studentId, row.AttendanceSn, ct);

        var history = await reservations.GetByAttendanceAsync(row.AttendanceSn, ct);
        var live = history.SingleOrDefault(x => x.HoldsCredit);
        if (live?.State is CreditReservationState.Fixed or CreditReservationState.NeedsReview)
            throw new InvalidOperationException("Pending attendance has a fixed/review hold; rollback preparation.");
        if (live is not null && (ticket.Type != "PACK" || live.PassSn != ticket.PassSn))
        {
            await reservations.UpdateAsync(live, live.Release(now, "TICKET_RESELECTED", "啟用順序變更，改以最新可用票券暫占。"), ct);
            live = null;
        }
        var createdHold = false;
        if (ticket.Type == "PACK" && live is null)
        {
            var result = await credits.ReserveAsync(studentId, row.AttendanceSn, ticket.PassSn,
                correctionSn is long manualSn
                    ? $"MANUAL:{manualSn}:{row.AttendanceSn}:{ticket.PassSn}"
                    : $"GATE:{requestId:N}:{row.AttendanceSn}:{ticket.PassSn}", now,
                correctionSn is null ? CreditReservationSource.GateRequest : CreditReservationSource.ManualPresence,
                correctionSn is long keySn ? CreditReservationSource.NumberKey(keySn)
                    : CreditReservationSource.GateKey(requestId!.Value), ct: ct);
            live = result.Reservation;
            createdHold = result.Created;
        }
        if (requestId is not null)
            await BindEntryAsync(requestId, null, studentId,
                new(row.AttendanceSn, live?.ReservationSn, decision.Kind!.Value.ToString(), createdPending, createdHold), ct);
        return new(true, decision.Code, "課程與票券驗證完成，已保留所需額度。");
    }

    private async Task BindEntryAsync(Guid? requestId, long? correctionSn, string studentId,
        ClassGateContext context, CancellationToken ct)
    {
        if (requestId is Guid gateId)
            await attendance.BindRequestAsync(gateId, studentId, context, ct);
        else
            await attendance.BindManualCorrectionAsync(correctionSn!.Value, studentId, context.AttendanceSn, ct);
    }

    public async Task<ClassCompletion> CompleteAsync(Guid requestId, string userId, GateDirection direction,
        string outcome, bool simulated, DateTime respondedAt, CancellationToken ct)
    {
        if (!settings.Enabled) return new();
        await attendance.LockCalendarAsync(ct);
        if (await profiles.FindByUserIdAsync(userId, ct) is null) return new();
        await passes.LockOwnerAsync(userId, ct);
        if (direction == GateDirection.Exit)
        {
            if (outcome != "Succeeded" || simulated) return new();
            await CompleteExitCoreAsync(requestId, null, userId, respondedAt, ct);
            return new();
        }
        var context = await attendance.GetRequestContextAsync(requestId, userId, ct);
        if (context is null) return new();
        context.Validate();
        var original = await attendance.FindAttendanceAsync(context.AttendanceSn, ct)
            ?? throw new InvalidOperationException("Prepared attendance disappeared.");
        if (original.UserId != userId)
            throw new InvalidOperationException("Prepared attendance belongs to a different user.");
        var session = await attendance.LockSessionAsync(original.SessionSn, ct)
            ?? throw new InvalidOperationException("Prepared course disappeared.");
        var holdRecord = context.ReservationSn is long id ? await reservations.FindByIdAsync(id, ct) : null;
        if (context.ReservationSn is not null && (holdRecord is null || holdRecord.AttendanceSn != original.AttendanceSn
            || (context.CreatedReservation && (holdRecord.SourceType != CreditReservationSource.GateRequest
                || holdRecord.SourceKey != CreditReservationSource.GateKey(requestId)))))
            throw new InvalidOperationException("Prepared reservation does not match the attendance or request.");
        var actualNow = clock.Now();
        if (outcome == "Unknown")
        {
            if (context.CreatedReservation && holdRecord?.State == CreditReservationState.Reserved)
                await reservations.UpdateAsync(holdRecord, holdRecord.RequireReview(actualNow, "GATE_RESULT_UNKNOWN", "開門結果不明，保留暫占。"), ct);
            if (original.Status == "Pending")
                await attendance.UpdateAttendanceAsync(original, original with { Status = "NeedsReview", UpdatedAt = actualNow,
                    Remark = "開門結果不明，不推定已入館。" }, ct);
            return new();
        }
        if (outcome != "Succeeded" || simulated)
        {
            if (context.CreatedReservation && holdRecord?.State == CreditReservationState.Reserved)
                await reservations.UpdateAsync(holdRecord, holdRecord.Release(actualNow, "GATE_NOT_OPENED", "此次未實際開門，釋放本次新建占用。"), ct);
            if (context.CreatedPending && original.Status == "Pending")
                await attendance.UpdateAttendanceAsync(original, original with { Status = "Cancelled", Eligibility = null, UpdatedAt = actualNow }, ct);
            return new();
        }
        if (session.Cancelled)
            return new("CLASS_CANCELLED_DURING_DISPATCH", "設備已開門，但課程已取消；不恢復預參加資格，請洽工作人員。");
        var deadline = context.Kind == "Return" ? session.ReturnUntil : session.CutoffAt;
        if (context.Kind == "Return" && respondedAt >= session.EndAt && respondedAt <= deadline)
        {
            var day = await attendance.GetSessionsAsync(DateOnly.FromDateTime(session.StartAt), ct);
            var atResponse = ClassAdmissionPolicy.Select(respondedAt, day, [new(session.SessionSn, true, true)]);
            if (atResponse.Kind != ClassAdmissionKind.Return || atResponse.Session?.SessionSn != session.SessionSn
                || await work.IsImmediateSettlementStartedAsync(session.SessionSn, ct))
                return new("CLASS_RETURN_CLOSED", "設備已開門，本堂回場時段已結束，請洽工作人員。");
        }
        if (context.Kind == "Return" && respondedAt > deadline)
            return new("CLASS_RETURN_LATE", "設備已開門，但已超過原回場期限，請洽工作人員。");
        if (respondedAt > deadline && context.Kind != "Return")
        {
            if (holdRecord?.State == CreditReservationState.Reserved)
                await reservations.UpdateAsync(holdRecord, holdRecord.RequireReview(actualNow, "CLASS_ENTRY_LATE", "截止後才收到開門成功，不能追認截止前出席。"), ct);
            if (original.Status == "Pending")
                await attendance.UpdateAttendanceAsync(original, original with { Status = "NeedsReview", UpdatedAt = actualNow,
                    CheckInAt = respondedAt, Remark = "截止後才成功進場，待確認。" }, ct);
            return new("CLASS_ENTRY_LATE", "設備已開門，但已超過出席截止，請洽工作人員。");
        }
        if (original.Status != "Cancelled")
            await attendance.UpdateAttendanceAsync(original, original with { UpdatedAt = actualNow,
                Status = context.Kind == "Return" ? "CheckIn" : original.Status,
                CheckOutAt = context.Kind == "Return" ? null : original.CheckOutAt,
                CheckInAt = context.Kind == "Return" ? original.CheckInAt : original.CheckInAt ?? respondedAt }, ct);
        return new();
    }

    public async Task CompleteManualExitAsync(long correctionSn, string userId, DateTime correctedAt,
        CancellationToken ct, int? attendanceSn = null)
    {
        await attendance.LockCalendarAsync(ct);
        if (await profiles.FindByUserIdAsync(userId, ct) is null)
            throw new InvalidOperationException("Student profile is missing.");
        await passes.LockOwnerAsync(userId, ct);
        await CompleteExitCoreAsync(null, correctionSn, userId, correctedAt, ct, attendanceSn);
    }

    private async Task CompleteExitCoreAsync(Guid? requestId, long? correctionSn, string userId,
        DateTime respondedAt, CancellationToken ct, int? selectedAttendanceSn = null)
    {
        StudentClassAttendance? confirmedExit = null;
        StudentClassAttendance? pendingExit = null;
        StudentClassAttendance? earlyPending = null;
        foreach (var row in await attendance.GetAttendancesAsync(userId, null, ct))
        {
            if (selectedAttendanceSn is int selectedSn && row.AttendanceSn != selectedSn) continue;
            if (row.Status is not ("Pending" or "NeedsReview" or "CheckIn" or "CheckOut")) continue;
            // A manual presence correction must not resolve a review-only attendance item.
            if (correctionSn is not null && row.Status == "NeedsReview") continue;
            var course = await attendance.LockSessionAsync(row.SessionSn, ct);
            if (course is null) continue;
            if (row.Status is "CheckIn" or "CheckOut")
            {
                if (respondedAt <= course.CutoffAt || respondedAt > course.ReturnUntil) continue;
                if (confirmedExit is not null)
                    throw new InvalidOperationException("Exit matches more than one confirmed class attendance.");
                confirmedExit = row;
                continue;
            }
            if (respondedAt > course.CutoffAt)
            {
                if (row.Status == "Pending" && respondedAt <= course.ReturnUntil)
                {
                    if (pendingExit is not null)
                        throw new InvalidOperationException("Exit matches more than one pending class attendance.");
                    pendingExit = row;
                }
                continue;
            }
            if (respondedAt < course.StartAt.AddMinutes(-10)) continue;
            foreach (var hold in await reservations.GetByAttendanceAsync(row.AttendanceSn, ct))
                if (hold.State == CreditReservationState.Reserved || hold.ReviewFromState == CreditReservationState.Reserved)
                    await reservations.UpdateAsync(hold, hold.Release(clock.Now(), "EXIT_BEFORE_CUTOFF", "截止前成功離場，釋放暫占。"), ct);
            if (earlyPending is not null)
                throw new InvalidOperationException("Exit matches more than one pre-cutoff attendance.");
            earlyPending = row;
            await attendance.UpdateAttendanceAsync(row, row with { Status = "Cancelled", Eligibility = null,
                UpdatedAt = clock.Now(), CheckOutAt = respondedAt }, ct);
        }
        var linkedExit = earlyPending ?? pendingExit ?? confirmedExit;
        if (linkedExit is not null)
        {
            if (requestId is Guid gateId)
                await attendance.BindExitAsync(gateId, userId, linkedExit.AttendanceSn, ct);
            else
                await attendance.BindManualCorrectionAsync(correctionSn!.Value, userId, linkedExit.AttendanceSn, ct);
        }
        if (confirmedExit is not null && linkedExit == confirmedExit && confirmedExit.Status != "CheckOut")
            await attendance.UpdateAttendanceAsync(confirmedExit, confirmedExit with {
                Status = "CheckOut", CheckOutAt = respondedAt, UpdatedAt = clock.Now() }, ct);
    }
}
