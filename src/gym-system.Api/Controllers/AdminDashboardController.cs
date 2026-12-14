using System.Globalization;
using gym_system.Application.Dashboard;
using gym_system.Application.ScheduleSessionsUseCase.Command.GetOrEnsureScheduleWeek;
using gym_system.Domain.Repositories;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace gym_system.Api.Controllers;

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/v1/admin/dashboard")]
public sealed class AdminDashboardController(IClock clock, GetOrEnsureScheduleWeekHandler schedule,
    IDashboardRevenueQuery revenueQuery) : ControllerBase
{
    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var asOf = clock.Now();
        var today = DateOnly.FromDateTime(asOf);
        GetOrEnsureScheduleWeekResult week;
        try
        {
            week = await schedule.Handle(new() { WeekStart = today }, ct);
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { code = "SCHEDULE_TEMPLATE_CONFLICT", message = ex.Message });
        }
        var classes = week.Sessions.Where(s => s.Date == today)
            .OrderBy(s => s.StartTime, StringComparer.Ordinal).ThenBy(s => s.ArrangeSn)
            .Select(s => new
            {
                SessionId = string.IsNullOrWhiteSpace(s.ArrangeId) ? s.ArrangeSn.ToString(CultureInfo.InvariantCulture) : s.ArrangeId,
                s.ClassName, s.InstructorName, s.StartTime, s.EndTime, s.Status
            }).ToArray();
        var revenue = await revenueQuery.GetAsync(asOf, ct);
        return Ok(new { BusinessDate = today, ClassesCount = classes.Length, revenue.DailyRevenue, revenue.MonthlyRevenue, Classes = classes });
    }
}
