namespace gym_system.Application.ScheduleSessionsUseCase.Queries;

public sealed record SessionAttendee(string StudentId, string? Name, string? Phone,
    string? TicketName, string? CheckInTime, string? CheckOutTime);

public interface ISessionAttendeesQuery
{
    Task<IReadOnlyList<SessionAttendee>> GetAsync(string sessionId, CancellationToken ct);
}
