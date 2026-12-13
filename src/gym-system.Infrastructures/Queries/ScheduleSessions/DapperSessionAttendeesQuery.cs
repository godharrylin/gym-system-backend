using Dapper;
using gym_system.Application.ScheduleSessionsUseCase.Queries;
using gym_system.Infrastructures.Connections;

namespace gym_system.Infrastructures.Queries.ScheduleSessions;

internal sealed class DapperSessionAttendeesQuery(ISqlConnectionFactory factory) : ISessionAttendeesQuery
{
    public async Task<IReadOnlyList<SessionAttendee>> GetAsync(string sessionId, CancellationToken ct)
    {
        const string sql = """
            SELECT a.user_id AS StudentId, u.usr_name AS Name, u.usr_phone AS Phone,
                   COALESCE(k.ticket_plan_kind_cname, oi.order_items_name) AS TicketName,
                   CONVERT(char(5), times.FirstEntry, 108) AS CheckInTime,
                   CONVERT(char(5), times.LastExit, 108) AS CheckOutTime
            FROM dbo.cls_scdle_arnge c
            JOIN dbo.sdt_att_record a ON a.cls_scdle_arnge_sn = c.cls_scdle_arnge_sn
            LEFT JOIN dbo.users u ON u.usr_id = a.user_id
            LEFT JOIN dbo.sdt_ticket_pass p ON p.pass_id = a.sdt_att_record_ticket_id AND p.owner_id = a.user_id
            LEFT JOIN dbo.ticket_plan_kind k ON k.ticket_plan_kind_code = p.ticket_plan_kind_code
            LEFT JOIN dbo.order_items oi ON oi.order_items_sn = p.order_items_sn
            OUTER APPLY (
                SELECT MIN(CASE WHEN e.direction = 1 THEN e.at_time END) AS FirstEntry,
                       MAX(CASE WHEN e.direction = 2 THEN e.at_time END) AS LastExit
                FROM (
                    SELECT d.direction, d.responded_at AS at_time, d.attendance_sn
                    FROM dbo.device_record d
                    WHERE d.usr_id = a.user_id AND d.outcome = 'Succeeded'
                      AND d.is_simulated = 0 AND d.affects_presence = 1 AND d.direction IN (1, 2)
                    UNION ALL
                    SELECT CASE WHEN m.after_presence = 'Inside' THEN 1 ELSE 2 END,
                           m.corrected_at, m.attendance_sn
                    FROM dbo.sdt_presence_correction_log m
                    WHERE m.user_id = a.user_id AND m.after_presence IN ('Inside', 'Outside')
                ) e
                WHERE e.at_time BETWEEN c.cls_scdle_arnge_st AND c.cls_scdle_arnge_et
                  AND (e.attendance_sn = a.sdt_att_record_sn OR (
                      e.attendance_sn IS NULL AND NOT EXISTS (
                          SELECT 1 FROM dbo.cls_scdle_arnge adjacent
                          WHERE adjacent.cls_scdle_status <> 'Cancel' AND (
                              (e.direction = 1 AND e.at_time = c.cls_scdle_arnge_et
                                  AND adjacent.cls_scdle_arnge_st = e.at_time)
                              OR (e.direction = 2 AND e.at_time = c.cls_scdle_arnge_st
                                  AND adjacent.cls_scdle_arnge_et = e.at_time)
                          )
                      )
                  ))
            ) times
            WHERE (c.cls_scdle_arnge_id = @sessionId OR (
                      NULLIF(TRIM(c.cls_scdle_arnge_id), '') IS NULL
                      AND c.cls_scdle_arnge_sn = TRY_CONVERT(int, @sessionId)))
              AND a.sdt_att_record_status IN ('CheckIn','CheckOut')
              AND a.sdt_att_record_ticket_eligibility_state = 'Eligible'
            ORDER BY times.FirstEntry, a.user_id;
            """;
        using var connection = factory.CreateConnection();
        var rows = await connection.QueryAsync<SessionAttendee>(
            new CommandDefinition(sql, new { sessionId }, cancellationToken: ct));
        return rows.AsList();
    }
}
