using gym_system.Domain.ClassAttendanceProcessing;

namespace gym_system.Application.ClassAttendanceProcessing;

/// <summary>Called under the calendar and owner locks. Never activates a pass or commits a gate transaction.</summary>
public sealed class AdjacentSettlementService(IClassAttendanceRepository attendance, IClassProcessingRepository work,
    ICreditReservationRepository reservations, IClassSettlementRepository settlement)
{
    // Null allows normal ticket reconciliation and reservation to proceed. Only an eligible successor
    // can produce a settlement item for the separate transaction outside gate preparation.
    public async Task<ClassPreparation?> CheckAsync(string student, CourseSessionWindow next,
        long priorItem, DateTime now, CancellationToken ct)
    {
        var progress = await work.GetSettlementProgressAsync(priorItem, student, now, ct);
        if (progress?.State is "Failed" or "NeedsReview")
            return new(false, "PREVIOUS_SETTLEMENT_REVIEW", "上一堂結算未完成：" + progress.Message + " 請洽工作人員。");
        var blocked = progress?.Running == true
            ? new ClassPreparation(false, "PREVIOUS_SETTLEMENT_PROCESSING", "上一堂結算處理中，請稍後重新輸入電話並確認進場")
            : new ClassPreparation(false, "PREVIOUS_SETTLEMENT_PENDING", "上一堂尚未完成結算，請洽工作人員；不是票券不足。");
        if (progress?.State != "Pending" && progress?.Running != true) return blocked;
        var locked = await work.LockSettlementAsync(priorItem, student, ct);
        if (locked is not { } pair || pair.Item.State != progress.State
            || pair.Job.State is not ("Pending" or "Running" or "Waiting")
            || pair.Item.Attempts >= 3 || pair.Job.ScheduledAt != pair.Job.EndAt || !pair.Job.SettlementDue(now)
            || next.Cancelled || next.StartAt.Date != now.Date || now > next.CutoffAt) return blocked;
        var day = DateOnly.FromDateTime(now);
        var sessions = await attendance.GetSessionsAsync(day, ct);
        var previous = sessions.Where(x => !x.Cancelled && x.StartAt < next.StartAt)
            .OrderByDescending(x => x.StartAt).FirstOrDefault();
        if (!sessions.Contains(next) || previous == null || previous.SessionSn != pair.Job.SessionSn
            || previous.StartAt != pair.Job.StartAt || previous.EndAt != pair.Job.EndAt
            || next.StartAt < previous.EndAt.AddMinutes(gym_system.Domain.Entities.ScheduleRules.ScheduleRule.ChangeoverMinutes) || next.StartAt > previous.ReturnUntil
            || await work.GetSessionIntegrityReviewAsync(previous.SessionSn, ct) != null
            || await attendance.GetPriorUnsettledAsync(student, previous.StartAt, ct) != null) return blocked;

        var rows = await attendance.GetAttendancesAsync(student, day, ct);
        var row = rows.SingleOrDefault(x => x.SessionSn == previous.SessionSn);
        if (row?.ConfirmedEligible != true || row.PassId == null
            || (pair.Item.AttendanceSn is int expected && expected != row.AttendanceSn)) return blocked;
        var confirmed = await settlement.FindConfirmationAsync(previous.SessionSn, student, ct);
        if (confirmed?.State != "Completed" || confirmed.AttendanceSn != row.AttendanceSn
            || (await settlement.GetUsageAsync(row.AttendanceSn, ct)).Count != 0) return blocked;
        var ticket = await attendance.FindTicketAsync(student, row.PassId, ct);
        if (ticket?.UsableAt(now) != true || !ticket.UsableAt(previous.CutoffAt)) return blocked;
        var live = (await reservations.GetByAttendanceAsync(row.AttendanceSn, ct))
            .Where(x => x.HoldsCredit || x.State == CreditReservationState.Consumed).ToArray();
        if (ticket.Type == "M_PASS") return live.Length == 0 ? null : blocked;
        if (live.Length != 1 || live[0].State != CreditReservationState.Fixed || live[0].PassSn != ticket.PassSn)
            return blocked;
        var holds = (await reservations.GetByPassAsync(ticket.PassSn, ct)).Where(x => x.HoldsCredit).ToArray();
        if (holds.Any(x => x.State == CreditReservationState.NeedsReview)
            || !holds.Any(x => x.ReservationSn == live[0].ReservationSn) || holds.Length > ticket.CreditsRemaining)
            return blocked;
        var target = rows.SingleOrDefault(x => x.SessionSn == next.SessionSn);
        if (ticket.CreditsRemaining > holds.Length || holds.Any(x => x.State == CreditReservationState.Reserved
            && x.AttendanceSn == target?.AttendanceSn)) return null;
        if (ticket.CreditsRemaining == 1 && await attendance.HasEligibleSuccessorAsync(student, ticket.PassSn, now, ct))
            return blocked with { SettlementItemSn = priorItem };
        return new(false, "CLASS_NO_USABLE_TICKET", "目前沒有可用堂數或可接續票券。");
    }
}
