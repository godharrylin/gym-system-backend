using gym_system.Application.InstructorsUseCase.Queries;
using gym_system.Domain.Repositories;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace gym_system.Api.Controllers;

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/v1/instructors/{instructorId}/class-history")]
public sealed class InstructorHistoryController(IInstructorHistoryQuery query, IClock clock) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(string instructorId, [FromQuery] DateOnly? from,
        [FromQuery] DateOnly? to, CancellationToken ct)
    {
        var now = clock.Now();
        var last = to ?? DateOnly.FromDateTime(now);
        var first = from ?? DateOnly.FromDateTime(now).AddDays(-29);
        if (first > last || last == DateOnly.MaxValue) return BadRequest();
        var result = await query.GetAsync(instructorId, first.ToDateTime(TimeOnly.MinValue),
            last.AddDays(1).ToDateTime(TimeOnly.MinValue), now, ct);
        if (result is null) return NotFound();
        return Ok(new { from = first, to = last, result.Instructor, result.Classes,
            result.ClassCount, result.TotalAttendance, result.HasPending });
    }
}
