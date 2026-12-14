namespace gym_system.Application.Dashboard;

public sealed record DashboardRevenue(decimal DailyRevenue, decimal MonthlyRevenue);

public interface IDashboardRevenueQuery
{
    Task<DashboardRevenue> GetAsync(DateTime asOf, CancellationToken ct);
}
