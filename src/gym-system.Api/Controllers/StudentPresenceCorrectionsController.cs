using gym_system.Application.ClassAttendanceProcessing;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace gym_system.Api.Controllers;

public sealed record StudentPresenceCorrectionRequest(Guid RequestId, string TargetPresence, string Reason,
    int? AttendanceSn = null);

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/v1/students/{studentId}/presence-corrections")]
public sealed class StudentPresenceCorrectionsController(ManualPresenceCorrectionService corrections) : ControllerBase
{
    [HttpGet("current")]
    public async Task<IActionResult> GetCurrent(string studentId, CancellationToken ct)
    {
        try
        {
            var current = await corrections.GetCurrentAsync(studentId, ct);
            return Ok(new { state = current.State.ToString(), current.Reason });
        }
        catch (ArgumentException error)
        {
            return BadRequest(new { code = "INVALID_STUDENT", message = error.Message });
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    [HttpPost]
    public async Task<IActionResult> Post(string studentId, [FromBody] StudentPresenceCorrectionRequest request,
        CancellationToken ct)
    {
        var operatorId = User.FindFirst("sub")?.Value;
        if (string.IsNullOrWhiteSpace(operatorId)) return Unauthorized();
        try
        {
            var result = await corrections.CorrectAsync(request.RequestId, studentId,
                request.TargetPresence, request.Reason, operatorId, ct, request.AttendanceSn);
            return Ok(result);
        }
        catch (ArgumentException error)
        {
            return BadRequest(new { code = "INVALID_PRESENCE_CORRECTION", message = error.Message });
        }
        catch (KeyNotFoundException error)
        {
            return NotFound(new { code = "ATTENDANCE_NOT_FOUND", message = error.Message });
        }
        catch (InvalidOperationException error)
        {
            return Conflict(new { code = "PRESENCE_CORRECTION_REJECTED", message = error.Message });
        }
    }
}
