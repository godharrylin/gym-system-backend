namespace gym_system.Application.DevicesUseCase;

public sealed record AttendanceLogRow(int Id, DateTime? RequestedAt, int Direction, string Name,
    string Phone, string Method, string Outcome);

public interface IAttendanceLogQuery
{
    Task<IReadOnlyList<AttendanceLogRow>> ReadAsync(string name, DateTime? beforeTime, int? beforeId, CancellationToken ct);
}

public interface IDeviceTestLog
{
    Task<bool> TryStartAsync(Guid requestId, int direction, string operatorId, bool simulated, CancellationToken ct);
    Task FinishAsync(Guid requestId, string outcome, string code);
}
