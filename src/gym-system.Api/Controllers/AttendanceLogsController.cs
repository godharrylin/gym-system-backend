using System.Globalization;
using gym_system.Application.DevicesUseCase;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace gym_system.Api.Controllers;

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/v1/admin/attendance-logs")]
public sealed class AttendanceLogsController(IAttendanceLogQuery query) : ControllerBase
{
    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Get(string? name, string? cursor, CancellationToken ct)
    {
        DateTime? beforeTime = null;
        int? beforeId = null;
        if (cursor is not null)
        {
            var parts = cursor.Split('_');
            if (parts.Length != 2 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
                return BadRequest();
            beforeId = id;
            if (parts[0] != "null")
            {
                if (!DateTime.TryParseExact(parts[0], "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                    return BadRequest();
                beforeTime = time;
            }
        }
        var rows = await query.ReadAsync(name?.Trim() ?? "", beforeTime, beforeId, ct);
        const int pageSize = 20;
        var items = rows.Take(pageSize);
        string? nextCursor = null;
        if (rows.Count > pageSize)
        {
            var last = rows[pageSize - 1];
            nextCursor = (last.RequestedAt?.ToString("O", CultureInfo.InvariantCulture) ?? "null") + "_" + last.Id.ToString(CultureInfo.InvariantCulture);
        }
        return Ok(new { items, nextCursor });
    }
}
