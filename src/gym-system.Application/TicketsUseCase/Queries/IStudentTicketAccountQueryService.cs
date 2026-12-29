namespace gym_system.Application.TicketsUseCase.Queries;

public interface IStudentTicketAccountQueryService
{
    Task<StudentTicketAccountResult> GetByStudentIdAsync(string studentId, CancellationToken ct);
}
