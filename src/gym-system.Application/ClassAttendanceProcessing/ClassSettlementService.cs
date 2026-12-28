using gym_system.Domain.ClassAttendanceProcessing;
using gym_system.Domain.Repositories;

namespace gym_system.Application.ClassAttendanceProcessing;

/// <summary>Shared settlement core. Caller atomically completes the B item in the same transaction.
/// Never starts a transaction or activates a successor. Manual callers must use this core too.</summary>
public sealed class ClassSettlementService(IClassAttendanceRepository attendance,
    ICreditReservationRepository reservations, IClassSettlementRepository settlement,
    ITicketPassRepository passes, IClock clock)
{
    internal const string NoConfirmedAttendance = "NO_CONFIRMED_ATTENDANCE";

    public async Task<AttendanceConfirmationResult> SettleAsync(CourseSessionWindow course,
        ClassWorkItem item, CancellationToken ct, string source = "Auto_Settlement", string operatorId = "SYSTEM",
        bool verifyOnly = false, ClassWorkJob? job = null)
    {
        if (source is not ("Auto_Settlement" or "Manual") || string.IsNullOrWhiteSpace(operatorId) || operatorId.Length > 50)
            throw new ArgumentException("Invalid settlement source/operator.");
        var now = clock.Now();
        // Only the matching, locked B schedule can authorize settlement during the return window.
        if (job is null ? now <= course.ReturnUntil :
            job.JobSn != item.JobSn || job.SessionSn != course.SessionSn || job.StartAt != course.StartAt
            || job.EndAt != course.EndAt || !job.SettlementDue(now))
            throw new InvalidOperationException("Settlement is not due for this session and item.");
        await passes.LockOwnerAsync(item.UserId, ct);
        var rows = await attendance.GetAttendancesAsync(item.UserId, DateOnly.FromDateTime(course.StartAt), ct);
        var row = rows.SingleOrDefault(x => x.SessionSn == course.SessionSn);
        if (now.Date != course.StartAt.Date)
            return await Review(row, "CROSS_DAY_SETTLEMENT_REVIEW", "跨日未完成結算，保留原資料交人工確認，不自動補扣。", now, ct);
        var confirmation = await settlement.FindConfirmationAsync(course.SessionSn, item.UserId, ct);
        if (!verifyOnly && !course.Cancelled && row is null && item.AttendanceSn is null
            && confirmation is { State: "Skipped", ResultCode: "NOT_PRESENT_AT_CUTOFF", AttendanceSn: null }
            && !await settlement.HasUnlinkedSettlementHistoryAsync(item.UserId, ct))
            return NoAttendance();

        var dependency = await attendance.GetPriorUnsettledAsync(item.UserId, course.StartAt, ct);
        if (dependency is not null)
            return new("Blocked", row?.AttendanceSn, "PREVIOUS_SETTLEMENT_PENDING", "上一堂結算尚未完成，依原順序暫停此學生。", dependency);
        if (confirmation is null)
            return await Review(row, "ATTENDANCE_CONFIRMATION_MISSING", "找不到原出席確認工作，不推測出席。", now, ct);
        if (confirmation.State is not ("Completed" or "Skipped"))
            return new(confirmation.State == "NeedsReview" ? "NeedsReview" : "Blocked", row?.AttendanceSn,
                "ATTENDANCE_CONFIRMATION_PENDING", "出席確認尚未完成，不推測出席或扣堂。", 
                confirmation.State == "NeedsReview" ? null : confirmation.ItemSn);
        if (row is null)
            return confirmation.State == "Skipped"
                ? NoAttendance()
                : new("NeedsReview", null, "CONFIRMED_ATTENDANCE_MISSING", "已完成出席工作但找不到出席資料。");

        // Validate the entire history even when the initial debit is unique.
        var usage = await settlement.GetUsageAsync(row.AttendanceSn, ct);
        var holds = await reservations.GetByAttendanceAsync(row.AttendanceSn, ct);
        if (item.AttendanceSn is int expected && expected != row.AttendanceSn)
            return await Review(row, "SETTLEMENT_ATTENDANCE_MISMATCH", "工作與出席關聯不一致。", now, ct);
        if (row.Status == "Cancelled" || row.Eligibility == "Ineligible")
        {
            if (usage.Count != 0 || holds.Any(x => x.HoldsCredit || x.State == CreditReservationState.Consumed))
                return await Review(row, "INELIGIBLE_SETTLEMENT_CONFLICT", "無資格／取消出席仍有核銷或有效占用。", now, ct);
            return new("Skipped", row.AttendanceSn, "NO_ELIGIBLE_ATTENDANCE", "不欠堂、不補結算。");
        }
        if (!row.ConfirmedEligible || row.PassId is null || course.Cancelled)
            return await Review(row, "SETTLEMENT_ATTENDANCE_REVIEW", "出席狀態不符合正式結算條件。", now, ct);
        var ticket = await attendance.FindTicketAsync(item.UserId, row.PassId, ct);
        if (ticket is null || ticket.PaymentState != "Paid" || ticket.PaidAt is null
            || ticket.PaidAt > course.CutoffAt || ticket.Type is not ("PACK" or "M_PASS"))
            return await Review(row, "SETTLEMENT_TICKET_CONFLICT", "固定票券、付款或類型不完整，不改扣其他票券。", now, ct);
        if (ticket.Type == "M_PASS")
        {
            if (!ticket.UsableAt(course.CutoffAt) || usage.Count != 0
                || holds.Any(x => x.HoldsCredit || x.State == CreditReservationState.Consumed))
                return await Review(row, "MONTHLY_SETTLEMENT_CONFLICT", "月票資料或堂數占用不一致。", now, ct);
            return new("Completed", row.AttendanceSn, "MONTHLY_SETTLED", "月票結算完成，不新增零堂數核銷。");
        }
        var live = holds.Where(x => x.HoldsCredit || x.State == CreditReservationState.Consumed).ToArray();
        if (live.Length != 1 || live[0].PassSn != ticket.PassSn)
            return await Review(row, "SETTLEMENT_RESERVATION_CONFLICT", "固定占用與原出席票券不一致。", now, ct);
        var hold = live[0];
        if (usage.Count != 0)
        {
            if (hold.State == CreditReservationState.Consumed && hold.UsageSn == usage[0].UsageSn
                && ValidHistory(usage, ticket.PassId, row.AttendanceSn, course.EndAt))
                return new("Completed", row.AttendanceSn, usage[^1].Action == "Reverse"
                    ? "SETTLEMENT_ALREADY_REVERSED" : usage.Count == 1
                    ? "SETTLEMENT_ALREADY_CONSUMED" : "SETTLEMENT_ALREADY_REINSTATED",
                    "沿用既有核銷或沖銷結果，不重複扣堂。");
            return await Review(row, "SETTLEMENT_USAGE_CONFLICT", "既有核銷、沖銷或占用關聯不一致，不重扣。", now, ct);
        }
        if (verifyOnly)
            return new("NeedsReview", row.AttendanceSn, "SETTLEMENT_USAGE_MISSING", "找不到既有核銷，停止重扣。");
        if (hold.State != CreditReservationState.Fixed || !ticket.UsableAt(course.CutoffAt)
            || (await reservations.GetByPassAsync(ticket.PassSn, ct)).Where(x => x.HoldsCredit)
                .Sum(x => (long)x.ReservedCredits) > ticket.CreditsRemaining)
            return await Review(row, "FIXED_CREDIT_CHANGED", "固定後票券或額度有衝突，保留占用交人工，不扣負數。", now, ct);

        var usageSn = await settlement.DebitAsync(ticket, row.AttendanceSn, course.EndAt, now, source, operatorId, ct);
        await reservations.UpdateAsync(hold, hold.Consume(now, usageSn), ct);
        return new("Completed", row.AttendanceSn, "CLASS_SETTLED", "本堂扣除一堂並完成核銷，不啟用後續票券。");
    }

    private static bool ValidHistory(IReadOnlyList<ClassTicketUsage> rows, string passId, int attendanceSn, DateTime end)
    {
        ClassTicketUsage? previous = null;
        foreach (var row in rows)
        {
            // Other classes may change this pass between corrections. Validate each snapshot independently.
            if (row.AttendanceSn != attendanceSn || row.PassId != passId || row.RecordedAt is null
                || row.UsageSn <= (previous?.UsageSn ?? 0) || row.Before is not >= 0 || row.After is not >= 0
                || row.After != (long)row.Before.Value - row.Credits) return false;
            if (previous is null)
            {
                if (row.BusinessAt != end || row.Source is not ("Manual" or "Auto_Settlement")) return false;
            }
            else if (row.Source != "Manual" || row.BusinessAt is null) return false;

            if (previous?.Action == "Consume")
            {
                if (row.Action != "Reverse" || row.Credits != -1 || row.ReversedUsageSn != previous.UsageSn
                    || row.ReinstatesReverseSn != null) return false;
            }
            else if (row.Action != "Consume" || row.Credits != 1 || row.ReversedUsageSn != null
                || row.ReinstatesReverseSn != previous?.UsageSn) return false;
            previous = row;
        }
        return previous != null;
    }

    private static AttendanceConfirmationResult NoAttendance()
        => new("Skipped", null, NoConfirmedAttendance, "原截止未出席，不扣堂。");

    private async Task<AttendanceConfirmationResult> Review(StudentClassAttendance? row,
        string code, string message, DateTime now, CancellationToken ct)
    {
        if (row is not null)
            foreach (var hold in await reservations.GetByAttendanceAsync(row.AttendanceSn, ct))
                if (hold.State is CreditReservationState.Reserved or CreditReservationState.Fixed)
                    await reservations.UpdateAsync(hold, hold.RequireReview(now, code, message), ct);
        return new("NeedsReview", row?.AttendanceSn, code, message);
    }
}
