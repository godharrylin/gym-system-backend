using Dapper;
using gym_system.Application.TicketsUseCase.Queries;
using gym_system.Application.TicketsUseCase.Services;
using gym_system.Domain.Repositories;
using gym_system.Infrastructures.Connections;

namespace gym_system.Infrastructures.Queries.TicketPasses;

internal sealed class DapperStudentTicketAccountQueryService(ISqlConnectionFactory factory)
    : IStudentTicketAccountQueryService
{
    public async Task<StudentTicketAccountResult> GetByStudentIdAsync(string studentId, CancellationToken ct)
    {
        // Keep the owner set in SQL, including original entry evidence and malformed order links.
        const string sql = """
            SELECT orders_sn, orders_id, orders_buyer_id, orders_overall_payment_state,
                   orders_actual_amount, orders_create_dt
            FROM dbo.orders WHERE orders_buyer_id = @studentId;

            SELECT i.orders_sn AS OrderSn, i.order_items_sn AS OrderItemSn, i.order_items_type AS [Type],
                   i.order_items_payment_state AS PaymentState, i.order_items_paid_at AS PaidAt,
                   i.order_items_quantity AS Quantity, i.order_items_unit_price AS UnitPrice,
                   i.order_items_total_amount AS TotalAmount, i.order_items_actual_amount AS ActualAmount
            FROM dbo.order_items i JOIN dbo.orders o ON o.orders_sn = i.orders_sn
            WHERE o.orders_buyer_id = @studentId;

            SELECT p.pass_sn, p.pass_id, p.orders_sn, p.order_items_sn, p.owner_id, p.valid_status,
                   p.renewed_from_pass_sn, p.credits_total, p.credits_remaining, p.ticket_plan_kind_code,
                   COALESCE(k.ticket_plan_kind_cname, i.order_items_name), p.ticket_plan_kind_type,
                   p.valid_sdate, p.valid_edate
            FROM dbo.sdt_ticket_pass p
            LEFT JOIN dbo.ticket_plan_kind k ON k.ticket_plan_kind_code = p.ticket_plan_kind_code
            LEFT JOIN dbo.order_items i ON i.order_items_sn = p.order_items_sn
            LEFT JOIN dbo.orders o ON o.orders_sn = p.orders_sn
            LEFT JOIN dbo.orders parent ON parent.orders_sn = i.orders_sn
            LEFT JOIN dbo.sdt_ticket_pass source ON source.pass_sn = p.renewed_from_pass_sn
            WHERE p.owner_id = @studentId OR o.orders_buyer_id = @studentId
               OR parent.orders_buyer_id = @studentId OR source.owner_id = @studentId;

            SELECT d.ticket_pass_id, d.usr_id, d.outcome, d.device_record_dt, d.is_simulated, d.affects_presence,
                   CASE WHEN d.ticket_pass_id IS NOT NULL AND (p.owner_id IS NULL OR p.owner_id <> d.usr_id) THEN 1 ELSE 0 END
            FROM dbo.device_record d
            LEFT JOIN dbo.sdt_ticket_pass p ON p.pass_id = d.ticket_pass_id
            WHERE d.direction = 1 AND (d.usr_id = @studentId OR p.owner_id = @studentId)
              AND d.outcome IN ('Succeeded','Requested','Unknown')
            UNION ALL
            SELECT a.sdt_att_record_ticket_id, a.user_id, a.sdt_att_record_status,
                   COALESCE(a.sdt_att_record_chk_in_time,a.sdt_att_record_chk_out_time,a.sdt_att_record_create_dt), 0, 1,
                   CASE WHEN a.sdt_att_record_ticket_id IS NOT NULL AND (p.owner_id IS NULL OR p.owner_id <> a.user_id) THEN 1 ELSE 0 END
            FROM dbo.sdt_att_record a
            LEFT JOIN dbo.sdt_ticket_pass p ON p.pass_id = a.sdt_att_record_ticket_id
            WHERE (a.user_id = @studentId OR p.owner_id = @studentId) AND a.sdt_att_record_status IN ('CheckIn','CheckOut')
            UNION ALL
            SELECT u.pass_id, p.owner_id, u.usage_action, u.usage_dt, 0, 1, 0
            FROM dbo.sdt_ticket_usage_log u JOIN dbo.sdt_ticket_pass p ON p.pass_id = u.pass_id
            WHERE p.owner_id = @studentId AND u.usage_action = 'Consume'
            UNION ALL
            SELECT p.pass_id, p.owner_id, r.reservation_state, p.create_dt, 0, 1, 0
            FROM dbo.sdt_ticket_credit_reservation r JOIN dbo.sdt_ticket_pass p ON p.pass_sn = r.pass_sn
            WHERE p.owner_id = @studentId;
            """;
        using var connection = factory.CreateConnection();
        using var batch = await connection.QueryMultipleAsync(new CommandDefinition(sql, new { studentId }, cancellationToken: ct));
        var orders = await batch.ReadAsync<(int Sn, string Id, string Buyer, string State, decimal Amount, DateTime Created)>();
        var lines = await batch.ReadAsync<OrderLine>();
        var passes = await batch.ReadAsync<(int Sn, string Id, int Order, int Item, string Owner, string Status,
            int? Source, int? Total, int? Remaining, string Code, string Name, string Type, DateTime? Start, DateTime? End)>();
        var evidence = await batch.ReadAsync<(string? Id, string? Owner, string Kind, DateTime At,
            bool Simulated, bool Presence, bool Conflict)>();

        return StudentTicketAccountPolicy.Evaluate(studentId,
            orders.Select(o => new AccountPurchase(new(o.Sn, o.Id, o.Buyer, o.State, o.Amount), o.Created)), lines,
            passes.Select(p => new AccountPass(new(p.Sn, p.Id, p.Order, p.Item, p.Owner, p.Status, p.Source,
                p.Total, p.Remaining, p.Type == "PACK"), p.Code, p.Name, p.Type, p.Start, p.End)).ToArray(),
            evidence.Select(e => new UsageEvidence(e.Id, e.Owner, e.Kind, e.At, e.Simulated, e.Presence, e.Conflict)).ToArray());
    }
}
