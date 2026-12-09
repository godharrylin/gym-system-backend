namespace gym_system.Application.InstructorsUseCase.Queries;

public sealed record HistoryInstructor(string Id, string Name, string? Phone, bool IsActive);

public sealed class InstructorClassRow
{
    public int SessionSn { get; init; }
    public string? ClassName { get; init; }
    public DateTime StartAt { get; init; }
    public DateTime EndAt { get; init; }
    public int ConfirmedCount { get; init; }
    // Null means A has not established a final headcount or a known pending count.
    public int? PendingCount { get; init; }
    public bool InstructorPresent { get; init; }
}

public sealed record InstructorHistory(HistoryInstructor Instructor, IReadOnlyList<InstructorClassRow> Classes)
{
    public int ClassCount => Classes.Count;
    public int TotalAttendance => Classes.Sum(row => row.ConfirmedCount);
    public bool HasPending => Classes.Any(row => row.PendingCount != 0);
}

public interface IInstructorHistoryQuery
{
    Task<InstructorHistory?> GetAsync(string instructorId, DateTime start, DateTime endExclusive,
        DateTime now, CancellationToken ct);
}
