using System.Data;
using Dapper;
using gym_system.Application.Dashboard;
using gym_system.Infrastructures.Connections;

namespace gym_system.Infrastructures.Queries.Dashboard;

internal sealed class DapperDashboardRevenueQuery(ISqlConnectionFactory factory) : IDashboardRevenueQuery
{
    public async Task<DashboardRevenue> GetAsync(DateTime asOf, CancellationToken ct)
    {
        const string sql = """
            SELECT COALESCE(SUM(CASE WHEN i.order_items_paid_at >= @dayStart
                                     THEN i.order_items_actual_amount ELSE 0 END), 0) AS DailyRevenue,
                   COALESCE(SUM(i.order_items_actual_amount), 0) AS MonthlyRevenue
            FROM dbo.order_items i
            JOIN dbo.orders o ON o.orders_sn = i.orders_sn
            WHERE o.orders_overall_payment_state = 'Paid'
              AND i.order_items_payment_state = 'Paid' AND i.order_items_type = 'Ticket'
              AND i.order_items_paid_at >= @monthStart AND i.order_items_paid_at <= @asOf;
            """;
        var parameters = new DynamicParameters();
        parameters.Add("monthStart", new DateTime(asOf.Year, asOf.Month, 1), DbType.DateTime2);
        parameters.Add("dayStart", asOf.Date, DbType.DateTime2);
        parameters.Add("asOf", asOf, DbType.DateTime2);
        using var connection = factory.CreateConnection();
        return await connection.QuerySingleAsync<DashboardRevenue>(new CommandDefinition(sql, parameters, cancellationToken: ct));
    }
}
