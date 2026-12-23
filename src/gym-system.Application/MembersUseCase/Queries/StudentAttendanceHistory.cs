namespace gym_system.Application.MembersUseCase.Queries;

public sealed class StudentAttendanceHistoryRow
{
    public int AttendanceSn { get; set; }
    public DateTime ClassStartAt { get; set; }
    public string? ClassName { get; set; }
    public string Status { get; set; } = "";
    public DateTime? CheckInAt { get; set; }
    public string? CheckInEvidenceSource { get; set; }
    public long? CheckInEvidenceSn { get; set; }
    public DateTime? CheckOutAt { get; set; }
    public bool IsEligible { get; set; }
    public bool ContinuedToNextClass { get; set; }
    public string? TicketId { get; set; }
    public string? TicketName { get; set; }
    public string? ConfirmationState { get; set; }
    public string? ConfirmationCode { get; set; }
    public string? ConfirmationMessage { get; set; }
    public string? SettlementState { get; set; }
    public string? SettlementCode { get; set; }
    public string? SettlementMessage { get; set; }
}

public interface IStudentAttendanceHistoryQuery
{
    Task<IReadOnlyList<StudentAttendanceHistoryRow>> GetAsync(string studentId, CancellationToken ct);
}
