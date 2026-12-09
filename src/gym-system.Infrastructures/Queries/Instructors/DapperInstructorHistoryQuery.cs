using System.Data;
using Dapper;
using gym_system.Application.InstructorsUseCase.Queries;
using gym_system.Infrastructures.Connections;

namespace gym_system.Infrastructures.Queries.Instructors;

internal sealed class DapperInstructorHistoryQuery(ISqlConnectionFactory factory) : IInstructorHistoryQuery
{
    public async Task<InstructorHistory?> GetAsync(string instructorId, DateTime start, DateTime endExclusive,
        DateTime now, CancellationToken ct)
    {
        const string sql = """
            SELECT u.usr_id AS Id, u.usr_name AS Name, u.usr_phone AS Phone, ur.user_role_is_active AS IsActive
            FROM dbo.users u
            JOIN dbo.user_role ur ON ur.usr_id = u.usr_id
            JOIN dbo.bmc_role br ON br.bmc_role_id = ur.bmc_role_id
            WHERE u.usr_id = @instructorId AND br.bmc_role_code = 'Instructor';

            WITH gate_events AS (
                SELECT responded_at, CONVERT(date, responded_at) AS gate_day,
                       CASE WHEN MIN(direction) = MAX(direction) THEN MIN(direction) END AS direction
                FROM dbo.device_record
                WHERE usr_id = @instructorId AND responded_at >= @start AND responded_at < @endExclusive
                  AND responded_at <= @now AND outcome = 'Succeeded' AND affects_presence = 1
                  AND is_simulated = 0 AND direction IN (1, 2)
                GROUP BY responded_at
            ), gate_intervals AS (
                SELECT gate_day, direction, responded_at,
                       LEAD(responded_at) OVER (PARTITION BY gate_day ORDER BY responded_at) AS next_event
                FROM gate_events
            )
            SELECT s.cls_scdle_arnge_sn AS SessionSn, s.class_name AS ClassName,
                   s.cls_scdle_arnge_st AS StartAt, s.cls_scdle_arnge_et AS EndAt,
                   counts.confirmed AS ConfirmedCount,
                   CASE WHEN counts.pending > 0 THEN counts.pending
                        WHEN j.processing_state = 'Completed' THEN 0 END AS PendingCount,
                   CAST(CASE WHEN EXISTS (
                       SELECT 1 FROM gate_intervals g
                       WHERE g.gate_day = CONVERT(date,s.cls_scdle_arnge_st) AND g.direction = 1
                         AND g.responded_at < s.cls_scdle_arnge_et
                         AND (g.next_event IS NULL OR g.next_event > s.cls_scdle_arnge_st)
                   ) THEN 1 ELSE 0 END AS bit) AS InstructorPresent
            FROM dbo.cls_scdle_arnge s
            LEFT JOIN dbo.class_processing_job j ON j.cls_scdle_arnge_sn = s.cls_scdle_arnge_sn AND j.phase = 'A'
            OUTER APPLY (
                SELECT COUNT(CASE WHEN i.processing_state = 'Completed'
                                    AND a.sdt_att_record_status IN ('CheckIn','CheckOut')
                                    AND a.sdt_att_record_ticket_eligibility_state = 'Eligible' THEN 1 END) AS confirmed,
                       COUNT(CASE WHEN i.processing_state IN ('Pending','Running','Blocked','NeedsReview','Failed') THEN 1 END) AS pending
                FROM dbo.class_processing_item i
                LEFT JOIN dbo.sdt_att_record a ON a.sdt_att_record_sn = i.attendance_sn
                    AND a.user_id = i.user_id AND a.cls_scdle_arnge_sn = s.cls_scdle_arnge_sn
                WHERE i.job_sn = j.job_sn
            ) counts
            WHERE s.cls_scdle_arnge_instructor_id = @instructorId
              AND s.cls_scdle_arnge_st >= @start AND s.cls_scdle_arnge_st < @endExclusive
              AND s.cls_scdle_arnge_et <= @now AND s.cls_scdle_status <> 'Cancel'
            ORDER BY s.cls_scdle_arnge_st DESC, s.cls_scdle_arnge_sn DESC;
            """;
        var args = new DynamicParameters();
        args.Add("instructorId", instructorId);
        args.Add("start", start, DbType.DateTime2);
        args.Add("endExclusive", endExclusive, DbType.DateTime2);
        args.Add("now", now, DbType.DateTime2);
        using var connection = factory.CreateConnection();
        using var results = await connection.QueryMultipleAsync(new CommandDefinition(sql, args, cancellationToken: ct));
        var instructor = await results.ReadSingleOrDefaultAsync<HistoryInstructor>();
        var classes = (await results.ReadAsync<InstructorClassRow>()).AsList();
        return instructor is null ? null : new InstructorHistory(instructor, classes);
    }
}
