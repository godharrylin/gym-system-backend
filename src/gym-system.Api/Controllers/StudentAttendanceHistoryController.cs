using System.Globalization;
using gym_system.Application.MembersUseCase.Queries;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace gym_system.Api.Controllers;

[ApiController]
[Route("api/v1/students/{studentId}/attendance-history")]
[Authorize(Roles = "Admin")]
public sealed class StudentAttendanceHistoryController(IStudentAttendanceHistoryQuery query) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(string studentId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(studentId)) return BadRequest();
        var rows = await query.GetAsync(studentId, ct);
        return Ok(rows.Select(row => new
        {
            row.AttendanceSn,
            ClassStartAt = FormatTaipei(row.ClassStartAt),
            row.ClassName,
            row.Status,
            CheckInAt = FormatTaipei(row.CheckInAt),
            row.CheckInEvidenceSource,
            row.CheckInEvidenceSn,
            CheckOutAt = FormatTaipei(row.CheckOutAt),
            row.ContinuedToNextClass,
            row.TicketId,
            row.TicketName,
            row.ConfirmationState,
            row.ConfirmationCode,
            row.ConfirmationMessage,
            row.SettlementState,
            row.SettlementCode,
            row.SettlementMessage
        }));
    }

    private static string? FormatTaipei(DateTime? value) => value is null ? null :
        new DateTimeOffset(DateTime.SpecifyKind(value.Value, DateTimeKind.Unspecified), TimeSpan.FromHours(8))
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture);
}
