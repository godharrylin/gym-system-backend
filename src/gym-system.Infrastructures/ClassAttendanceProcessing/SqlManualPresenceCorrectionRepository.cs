using Dapper;
using gym_system.Application.ClassAttendanceProcessing;
using gym_system.Infrastructures.Connections;

namespace gym_system.Infrastructures.ClassAttendanceProcessing;

internal sealed class SqlManualPresenceCorrectionRepository(ISqlSession session)
    : IManualPresenceCorrectionRepository
{
    private CommandDefinition Command(string sql, object? args, CancellationToken ct)
    {
        if (session.Transaction is null)
            throw new InvalidOperationException("Manual correction requires a caller transaction.");
        return new(sql, args, session.Transaction, cancellationToken: ct);
    }

    public Task<ManualPresenceCorrection?> FindByRequestIdAsync(Guid requestId, CancellationToken ct)
        => session.Connection.QuerySingleOrDefaultAsync<ManualPresenceCorrection>(Command("""
            SELECT correction_sn AS CorrectionSn, request_id AS RequestId, user_id AS UserId,
                   attendance_sn AS AttendanceSn, before_presence AS BeforePresence,
                   after_presence AS AfterPresence, reason AS Reason,
                   operator_id AS OperatorId, corrected_at AS CorrectedAt
            FROM dbo.sdt_presence_correction_log WITH (UPDLOCK,HOLDLOCK)
            WHERE request_id=@requestId;
            """, new { requestId }, ct));

    public async Task<ManualPresenceCorrection> InsertAsync(Guid requestId, string userId,
        string beforePresence, string afterPresence, string reason, string operatorId,
        DateTime correctedAt, CancellationToken ct, int? attendanceSn = null)
    {
        var id = await session.Connection.ExecuteScalarAsync<long>(Command("""
            INSERT dbo.sdt_presence_correction_log
                (request_id,user_id,attendance_sn,before_presence,after_presence,reason,operator_id,corrected_at)
            OUTPUT inserted.correction_sn
            VALUES (@requestId,@userId,@attendanceSn,@beforePresence,@afterPresence,@reason,@operatorId,@correctedAt);
            """, new { requestId, userId, attendanceSn, beforePresence, afterPresence, reason, operatorId, correctedAt }, ct));
        var created = await FindByRequestIdAsync(requestId, ct);
        if (created?.CorrectionSn != id) throw new InvalidOperationException("Inserted correction was not readable.");
        return created;
    }
}
