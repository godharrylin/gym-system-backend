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
                   a.sdt_att_record_ticket_id AS TicketId,
                   COALESCE(k.ticket_plan_kind_cname, oi.order_items_name) AS TicketName,
                   ai.processing_state AS ConfirmationState,
                   ai.result_code AS ConfirmationCode,
                   ai.result_message AS ConfirmationMessage,
                   bi.processing_state AS SettlementState,
                   bi.result_code AS SettlementCode,
                   bi.result_message AS SettlementMessage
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
            """;
        using var connection = factory.CreateConnection();
        var rows = await connection.QueryAsync<StudentAttendanceHistoryRow>(
            new CommandDefinition(sql, new { studentId }, cancellationToken: ct));
        return rows.AsList();
    }
}
