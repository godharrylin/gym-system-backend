using Dapper;
using gym_system.Application.MembersUseCase.Queries;
using gym_system.Infrastructures.Connections;

namespace gym_system.Infrastructures.Queries.Students;

internal sealed class DapperStudentAttendanceHistoryQuery(ISqlConnectionFactory factory) : IStudentAttendanceHistoryQuery
{
    public async Task<IReadOnlyList<StudentAttendanceHistoryRow>> GetAsync(string studentId, CancellationToken ct)
    {
        const string sql = """
            SELECT a.sdt_att_record_sn AS AttendanceSn,
                   c.cls_scdle_arnge_st AS ClassStartAt,
                   c.class_name AS ClassName,
                   a.sdt_att_record_status AS Status,
                   a.sdt_att_record_chk_in_time AS CheckInAt,
                   a.sdt_att_record_check_in_evidence_source AS CheckInEvidenceSource,
                   a.sdt_att_record_check_in_evidence_sn AS CheckInEvidenceSn,
                   a.sdt_att_record_chk_out_time AS CheckOutAt,
                   CAST(CASE WHEN a.sdt_att_record_ticket_eligibility_state='Eligible' THEN 1 ELSE 0 END AS bit) AS IsEligible,
                   a.sdt_att_record_ticket_id AS TicketId,
                   COALESCE(k.ticket_plan_kind_cname, oi.order_items_name) AS TicketName,
                   CASE WHEN aj.processing_state='NeedsReview'
                             AND aj.last_error_code IN ('SESSION_MISSING','SESSION_SNAPSHOT_MISMATCH')
                             AND (ai.processing_state IS NULL OR ai.processing_state NOT IN ('Completed','Skipped'))
                        THEN 'NeedsReview' ELSE ai.processing_state END AS ConfirmationState,
                   CASE WHEN aj.processing_state='NeedsReview'
                             AND aj.last_error_code IN ('SESSION_MISSING','SESSION_SNAPSHOT_MISMATCH')
                             AND (ai.processing_state IS NULL OR ai.processing_state NOT IN ('Completed','Skipped'))
                        THEN aj.last_error_code ELSE ai.result_code END AS ConfirmationCode,
                   CASE WHEN aj.processing_state='NeedsReview'
                             AND aj.last_error_code IN ('SESSION_MISSING','SESSION_SNAPSHOT_MISMATCH')
                             AND (ai.processing_state IS NULL OR ai.processing_state NOT IN ('Completed','Skipped'))
                        THEN N'場次資料待維運處理，請洽工作人員。' ELSE ai.result_message END AS ConfirmationMessage,
                   CASE WHEN bj.processing_state='NeedsReview'
                             AND bj.last_error_code IN ('SESSION_MISSING','SESSION_SNAPSHOT_MISMATCH')
                             AND (bi.processing_state IS NULL OR bi.processing_state NOT IN ('Completed','Skipped'))
                        THEN 'NeedsReview' ELSE bi.processing_state END AS SettlementState,
                   CASE WHEN bj.processing_state='NeedsReview'
                             AND bj.last_error_code IN ('SESSION_MISSING','SESSION_SNAPSHOT_MISMATCH')
                             AND (bi.processing_state IS NULL OR bi.processing_state NOT IN ('Completed','Skipped'))
                        THEN bj.last_error_code ELSE bi.result_code END AS SettlementCode,
                   CASE WHEN bj.processing_state='NeedsReview'
                             AND bj.last_error_code IN ('SESSION_MISSING','SESSION_SNAPSHOT_MISMATCH')
                             AND (bi.processing_state IS NULL OR bi.processing_state NOT IN ('Completed','Skipped'))
                        THEN N'場次資料待維運處理，請洽工作人員。' ELSE bi.result_message END AS SettlementMessage
            FROM dbo.sdt_att_record a
            INNER JOIN dbo.cls_scdle_arnge c ON c.cls_scdle_arnge_sn = a.cls_scdle_arnge_sn
            LEFT JOIN dbo.sdt_ticket_pass p ON p.pass_id = a.sdt_att_record_ticket_id
                AND p.owner_id = a.user_id
            LEFT JOIN dbo.ticket_plan_kind k ON k.ticket_plan_kind_code = p.ticket_plan_kind_code
            LEFT JOIN dbo.order_items oi ON oi.order_items_sn = p.order_items_sn
            LEFT JOIN dbo.class_processing_job aj ON aj.cls_scdle_arnge_sn = c.cls_scdle_arnge_sn AND aj.phase = 'A'
            LEFT JOIN dbo.class_processing_item ai ON ai.job_sn = aj.job_sn AND ai.user_id = a.user_id
            LEFT JOIN dbo.class_processing_job bj ON bj.cls_scdle_arnge_sn = c.cls_scdle_arnge_sn AND bj.phase = 'B'
            LEFT JOIN dbo.class_processing_item bi ON bi.job_sn = bj.job_sn AND bi.user_id = a.user_id
            WHERE a.user_id = @studentId
            ORDER BY c.cls_scdle_arnge_st DESC, a.sdt_att_record_sn DESC;

            SELECT responded_at AS EventAt, direction AS Direction, attendance_sn AS AttendanceSn,
                   'Device' AS Source, CAST(device_record_sn AS bigint) AS EvidenceSn, admission_kind AS Kind
            FROM dbo.device_record
            WHERE usr_id=@studentId AND is_simulated=0 AND affects_presence=1
              AND outcome='Succeeded' AND responded_at IS NOT NULL
              AND (result_code IS NULL OR result_code NOT IN ('CLASS_RETURN_CLOSED','CLASS_RETURN_LATE'))
            UNION ALL
            SELECT corrected_at, CASE WHEN after_presence='Inside' THEN 1 ELSE 2 END,
                   attendance_sn, 'Manual', correction_sn, 'Manual'
            FROM dbo.sdt_presence_correction_log
            WHERE user_id=@studentId AND after_presence IN ('Inside','Outside');
            """;
        using var connection = factory.CreateConnection();
        using var results = await connection.QueryMultipleAsync(
            new CommandDefinition(sql, new { studentId }, cancellationToken: ct));
        var rows = (await results.ReadAsync<StudentAttendanceHistoryRow>()).AsList();
        AttendanceExitHistory.Apply(rows, await results.ReadAsync<AttendancePassage>());
        return rows;
    }
}
