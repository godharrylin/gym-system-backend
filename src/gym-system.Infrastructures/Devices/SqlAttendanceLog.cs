using System.Data;
using Dapper;
using gym_system.Application.DevicesUseCase;
using gym_system.Domain.Repositories;
using gym_system.Infrastructures.Connections;
using Microsoft.Data.SqlClient;

namespace gym_system.Infrastructures.Devices;

internal sealed class SqlAttendanceLog(ISqlConnectionFactory factory, IClock clock) : IAttendanceLogQuery, IDeviceTestLog
{
    public async Task<IReadOnlyList<AttendanceLogRow>> ReadAsync(string name, DateTime? beforeTime, int? beforeId, CancellationToken ct)
    {
        const string sql = """
            WITH logs AS (
                SELECT d.device_record_sn AS Id, COALESCE(d.requested_at, CONVERT(datetime2(3), d.device_record_dt)) AS RequestedAt,
                    CONVERT(int, d.direction) AS Direction,
                    CASE WHEN d.operation_kind='DeviceTest' THEN N'測試輸入' ELSE COALESCE(NULLIF(u.usr_name,''), N'未知') END AS Name,
                    CASE WHEN d.operation_kind='DeviceTest' THEN N'-' ELSE COALESCE(NULLIF(u.usr_phone,''), N'-') END AS Phone,
                    CASE WHEN d.operation_kind='DeviceTest' THEN N'測試頁面輸入'
                         WHEN d.operation_kind='CustomerGate' OR (d.operation_kind IS NULL AND d.method='Phone') THEN N'電話輸入'
                         WHEN d.operation_kind='ManualGate' OR (d.operation_kind IS NULL AND d.method='Manual_Open') THEN N'手動輸入'
                         ELSE N'未知' END AS Method,
                    COALESCE(d.outcome, CASE WHEN d.is_success=1 THEN 'Succeeded' ELSE 'Unknown' END) AS Outcome,
                    d.result_code AS ResultCode
                FROM dbo.device_record d
                LEFT JOIN dbo.users u ON u.usr_id=d.usr_id
                WHERE d.direction IN (1,2) AND (d.is_simulated=0 OR d.is_simulated IS NULL)
            )
            SELECT TOP (21) Id, RequestedAt, Direction, Name, Phone, Method, Outcome, ResultCode FROM logs
            WHERE (@name='' OR CHARINDEX(@name,Name)>0)
              AND (@beforeId IS NULL OR RequestedAt<@beforeTime
                   OR (RequestedAt IS NULL AND @beforeTime IS NOT NULL)
                   OR ((RequestedAt=@beforeTime OR (RequestedAt IS NULL AND @beforeTime IS NULL)) AND Id<@beforeId))
            ORDER BY RequestedAt DESC, Id DESC;
            """;
        var args = new DynamicParameters(new { name, beforeId });
        args.Add("beforeTime", beforeTime, DbType.DateTime2);
        using var connection = factory.CreateConnection();
        return (await connection.QueryAsync<AttendanceLogRow>(new CommandDefinition(sql, args, cancellationToken: ct))).AsList();
    }

    public async Task<bool> TryStartAsync(Guid requestId, int direction, string operatorId, bool simulated, CancellationToken ct)
    {
        const string sql = """
            INSERT dbo.device_record(request_id,direction,method,operator_id,operation_kind,outcome,result_code,
                requested_at,device_record_dt,is_success,affects_presence,is_simulated)
            VALUES (@requestId,@direction,'System_Open',@operatorId,'DeviceTest','Requested','REQUESTED',
                @at,@at,0,0,@simulated);
            """;
        var args = new DynamicParameters(new { requestId, direction, operatorId, simulated });
        args.Add("at", clock.Now(), DbType.DateTime2);
        using var connection = factory.CreateConnection();
        try
        {
            await connection.ExecuteAsync(new CommandDefinition(sql, args, cancellationToken: ct));
            return true;
        }
        catch (SqlException error) when (error.Number is 2601 or 2627) { return false; }
    }

    public async Task FinishAsync(Guid requestId, string outcome, string code)
    {
        const string sql = """
            UPDATE dbo.device_record SET outcome=@outcome,result_code=@code,
                is_success=CASE WHEN @outcome='Succeeded' THEN 1 ELSE 0 END,responded_at=@at,completed_at=@at
            WHERE request_id=@requestId AND operation_kind='DeviceTest' AND outcome='Requested';
            """;
        var args = new DynamicParameters(new { requestId, outcome, code });
        args.Add("at", clock.Now(), DbType.DateTime2);
        using var connection = factory.CreateConnection();
        if (await connection.ExecuteAsync(sql, args) != 1)
            throw new InvalidOperationException("Could not complete device test log.");
    }
}
