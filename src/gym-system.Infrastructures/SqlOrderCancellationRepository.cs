using System.Globalization;
using Dapper;
using gym_system.Domain.Repositories;
using gym_system.Infrastructures.Connections;

namespace gym_system.Infrastructures;

internal sealed class SqlOrderCancellationRepository(ISqlSession session) : IOrderCancellationRepository
{
    private CommandDefinition Command(string sql, object parameters, CancellationToken ct) =>
        new(sql, parameters, transaction: session.Transaction ?? throw new InvalidOperationException("取消需要交易"),
            cancellationToken: ct);

    public async Task<CancellationSet> LockPassesAsync(LockedOrder order, CancellationToken ct)
    {
        var ownerId = order.Header.BuyerId;
        var args = new { ownerId, order.Header.OrderSn };
        var created = await session.Connection.QuerySingleAsync<DateTime>(Command(
            "SELECT orders_create_dt FROM dbo.orders WHERE orders_sn=@OrderSn", args, ct));
        var passes = await session.Connection.QueryAsync<CancellationPass>(Command("""
            SELECT p.pass_sn AS Sn, p.pass_id AS Id, p.orders_sn AS OrderSn, p.order_items_sn AS ItemSn,
                   p.owner_id AS OwnerId, p.valid_status AS Status, p.renewed_from_pass_sn AS SourceSn,
                   p.credits_total AS Total, p.credits_remaining AS Remaining,
                   CAST(CASE WHEN p.ticket_plan_kind_type='PACK' THEN 1 ELSE 0 END AS bit) AS IsPack
            FROM dbo.sdt_ticket_pass AS p WITH (UPDLOCK, HOLDLOCK)
            WHERE p.owner_id = @ownerId
            ORDER BY p.pass_sn ASC
            """, args, ct));

        var foreign = await session.Connection.ExecuteScalarAsync<int>(Command("""
            SELECT COUNT(*) FROM dbo.sdt_ticket_pass AS p
            WHERE p.owner_id <> @ownerId AND (p.orders_sn=@OrderSn OR p.order_items_sn IN
                (SELECT order_items_sn FROM dbo.order_items WHERE orders_sn=@OrderSn))
            """, args, ct));
        return new(created, passes.AsList(), foreign != 0);
    }

    public async Task<IReadOnlyList<UsageEvidence>> ReadEvidenceAsync(string ownerId,
        IReadOnlyList<CancellationPass> targets, CancellationToken ct)
    {
        // Read the original entry independently of any later attendance reassignment.
        var rows = await session.Connection.QueryAsync<(string? Id, string? Owner, string Kind, DateTime At,
            bool Simulated, bool Presence, bool Conflict)>(Command("""
            SELECT d.ticket_pass_id, d.usr_id, d.outcome, d.device_record_dt, d.is_simulated, d.affects_presence,
                   CASE WHEN d.ticket_pass_id IS NOT NULL AND (p.owner_id IS NULL OR p.owner_id<>d.usr_id) THEN 1 ELSE 0 END
            FROM dbo.device_record d
            LEFT JOIN dbo.sdt_ticket_pass p ON p.pass_id=d.ticket_pass_id
            WHERE d.direction=1 AND (d.usr_id=@ownerId OR d.ticket_pass_id IN @ids)
              AND d.outcome IN ('Succeeded','Requested','Unknown')
            UNION ALL
            SELECT a.sdt_att_record_ticket_id, a.user_id, a.sdt_att_record_status,
                   COALESCE(a.sdt_att_record_chk_in_time,a.sdt_att_record_chk_out_time,a.sdt_att_record_create_dt), 0, 1,
                   CASE WHEN a.sdt_att_record_ticket_id IS NOT NULL AND (p.owner_id IS NULL OR p.owner_id<>a.user_id) THEN 1 ELSE 0 END
            FROM dbo.sdt_att_record a
            LEFT JOIN dbo.sdt_ticket_pass p ON p.pass_id=a.sdt_att_record_ticket_id
            WHERE (a.user_id=@ownerId OR a.sdt_att_record_ticket_id IN @ids)
              AND a.sdt_att_record_status IN ('CheckIn','CheckOut')
            UNION ALL
            SELECT u.pass_id, @ownerId, u.usage_action, u.usage_dt, 0, 1, 0
            FROM dbo.sdt_ticket_usage_log u WHERE u.pass_id IN @ids AND u.usage_action='Consume'
            UNION ALL
            SELECT p.pass_id, p.owner_id, r.reservation_state, p.create_dt, 0, 1, 0
            FROM dbo.sdt_ticket_credit_reservation r
            INNER JOIN dbo.sdt_ticket_pass p ON p.pass_sn=r.pass_sn
            WHERE p.pass_id IN @ids
            """, new { ownerId, ids = targets.Select(p => p.Id).ToList() }, ct));
        return rows.Select(r => new UsageEvidence(r.Id, r.Owner, r.Kind, r.At,
            r.Simulated, r.Presence, r.Conflict)).ToArray();
    }

    public async Task CancelAsync(CancellationWrite change, CancellationToken ct)
    {
        var header = change.Order.Header;
        var args = new { header.OrderSn, header.BuyerId, change.OperatorId, change.At,
            keys = change.Targets.Select(t => t.Sn).ToArray() };
        if (await session.Connection.ExecuteAsync(Command("""
            UPDATE dbo.orders SET orders_overall_payment_state='Cancel', orders_up_dt=@At, orders_up_pn=@OperatorId
            WHERE orders_sn=@OrderSn AND orders_buyer_id=@BuyerId AND orders_overall_payment_state='UnPaid'
            """, args, ct)) != 1) throw new InvalidOperationException("訂單更新失敗");

        if (await session.Connection.ExecuteAsync(Command("""
            UPDATE dbo.order_items SET order_items_payment_state='Cancel', order_items_up_dt=@At, order_items_up_pn=@OperatorId
            WHERE orders_sn=@OrderSn AND order_items_payment_state='UnPaid' AND order_items_paid_at IS NULL
            """, args, ct)) != change.Order.Items.Count) throw new InvalidOperationException("明細更新失敗");

        if (await session.Connection.ExecuteAsync(Command("""
            UPDATE dbo.sdt_ticket_pass SET valid_status='Cancelled', end_reason='Cancelled', ended_at=@At,
                update_pn=@OperatorId, update_dt=@At
            WHERE orders_sn=@OrderSn AND owner_id=@BuyerId AND pass_sn IN @keys
              AND valid_status IN ('UnActive','Active','Expire')
            """, args, ct)) != change.Targets.Count) throw new InvalidOperationException("票券更新失敗");
    }

    public async Task AuditAsync(CancellationWrite change, CancellationToken ct)
    {
        var rows = change.Order.Items.Select(i => (int?)i.OrderItemSn).Prepend(null).Select(item => new
        {
            orderSn = change.Order.Header.OrderSn.ToString(CultureInfo.InvariantCulture),
            itemSn = item?.ToString(CultureInfo.InvariantCulture),
            batch = change.BatchId.ToString("N"),
            tableName = item == null ? "orders" : "order_items",
            columnName = item == null ? "orders_overall_payment_state" : "order_items_payment_state",
            change.OperatorId, change.At, change.Reason
        });
        var count = await session.Connection.ExecuteAsync(Command("""
            INSERT INTO dbo.order_audit_logs (orders_sn, order_items_sn, batch_id, target_table, target_column,
                old_value, new_value, operator_id, log_dt, remark)
            VALUES (@orderSn,@itemSn,@batch,@tableName,@columnName,N'UnPaid',N'Cancel',@OperatorId,@At,@Reason)
            """, rows, ct));
        if (count != change.Order.Items.Count + 1) throw new InvalidOperationException("稽核寫入失敗");
    }
}
