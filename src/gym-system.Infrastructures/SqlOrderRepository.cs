using Dapper;
using gym_system.Domain.Entities.Orders;
using gym_system.Domain.Repositories;
using gym_system.Infrastructures.Connections;

namespace gym_system.Infrastructures
{
    internal sealed class SqlOrderRepository : IOrderRepository
    {
        private readonly ISqlSession _session;

        public SqlOrderRepository(ISqlSession session)
        {
            _session = session;
        }

        public async Task<OrderPersistenceResult> AddAsync(Order order, CancellationToken ct)
        {
            var orderRow = await InsertOrderAsync(order, ct);
            var itemResults = new List<OrderItemPersistenceResult>(order.Items.Count);

            foreach (var item in order.Items)
            {
                var itemRow = await InsertOrderItemAsync(orderRow.orders_sn, order.OperatorId, item, ct);
                itemResults.Add(new OrderItemPersistenceResult
                {
                    ClientItemId = item.Id,
                    OrderItemSn = itemRow.order_items_sn,
                    OrderItemId = itemRow.order_items_id
                });
            }

            return new OrderPersistenceResult
            {
                OrderSn = orderRow.orders_sn,
                OrderId = orderRow.orders_id,
                Items = itemResults
            };
        }

        public Task<OrderBuyer?> FindBuyerAsync(string orderId, CancellationToken ct) =>
            _session.Connection.QuerySingleOrDefaultAsync<OrderBuyer>(new CommandDefinition(
                "SELECT orders_buyer_id AS BuyerId FROM dbo.orders WHERE orders_id = @orderId",
                new
                {
                    orderId = new DbString
                    {
                        Value = orderId, IsAnsi = true, IsFixedLength = false,
                        Length = Math.Max(23, orderId.Length)
                    }
                }, _session.Transaction, cancellationToken: ct));

        public Task<OrderHeader?> LockOrderAsync(string orderId, CancellationToken ct) =>
            _session.Connection.QuerySingleOrDefaultAsync<OrderHeader>(new CommandDefinition("""
                SELECT orders_sn AS OrderSn, orders_id AS OrderId, orders_buyer_id AS BuyerId,
                       orders_overall_payment_state AS PaymentState, orders_actual_amount AS ActualAmount
                FROM dbo.orders WITH (UPDLOCK, HOLDLOCK)
                WHERE orders_id = @orderId
                """, new
                {
                    orderId = new DbString
                    {
                        Value = orderId, IsAnsi = true, IsFixedLength = false,
                        Length = Math.Max(23, orderId.Length)
                    }
                }, _session.Transaction, cancellationToken: ct));

        public async Task<IReadOnlyList<OrderLine>> LockItemsAsync(int orderSn, CancellationToken ct) =>
            (await _session.Connection.QueryAsync<OrderLine>(new CommandDefinition("""
                SELECT orders_sn AS OrderSn, order_items_sn AS OrderItemSn, order_items_type AS [Type],
                       order_items_payment_state AS PaymentState, order_items_paid_at AS PaidAt,
                       order_items_quantity AS Quantity, order_items_unit_price AS UnitPrice,
                       order_items_total_amount AS TotalAmount, order_items_actual_amount AS ActualAmount
                FROM dbo.order_items WITH (UPDLOCK, HOLDLOCK)
                WHERE orders_sn = @orderSn
                ORDER BY order_items_sn
                """, new { orderSn }, _session.Transaction, cancellationToken: ct))).AsList();

        public async Task<IReadOnlyList<OrderPass>> ReadPassesAsync(int orderSn, CancellationToken ct) =>
            (await _session.Connection.QueryAsync<OrderPass>(new CommandDefinition("""
                SELECT orders_sn AS OrderSn, order_items_sn AS OrderItemSn, owner_id AS OwnerId
                FROM dbo.sdt_ticket_pass
                WHERE orders_sn = @orderSn
                   OR order_items_sn IN (SELECT order_items_sn FROM dbo.order_items WHERE orders_sn = @orderSn)
                """, new { orderSn }, _session.Transaction, cancellationToken: ct))).AsList();

        public async Task MarkPaidAsync(LockedOrder order, DateTime paidAt, string operatorId, CancellationToken ct)
        {
            var args = new { order.Header.OrderSn, order.Header.BuyerId, paidAt, operatorId };
            var tx = _session.Transaction ?? throw new InvalidOperationException("收款需要交易");
            var headerCount = await _session.Connection.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.orders
                SET orders_overall_payment_state = 'Paid', orders_up_pn = @operatorId, orders_up_dt = @paidAt
                WHERE orders_sn = @OrderSn AND orders_buyer_id = @BuyerId AND orders_overall_payment_state = 'UnPaid'
                """, args, tx, cancellationToken: ct));
            if (headerCount != 1)
                throw new InvalidOperationException("訂單付款狀態已變更，請重新整理");

            var itemCount = await _session.Connection.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.order_items
                SET order_items_payment_state = 'Paid', order_items_paid_at = @paidAt,
                    order_items_payment_method = 'Cash', order_items_up_pn = @operatorId, order_items_up_dt = @paidAt
                WHERE orders_sn = @OrderSn AND order_items_payment_state = 'UnPaid' AND order_items_paid_at IS NULL
                """, args, tx, cancellationToken: ct));
            if (itemCount != order.Items.Count)
                throw new InvalidOperationException("訂單明細付款狀態已變更，請重新整理");

            await _session.Connection.ExecuteAsync(new CommandDefinition("""
                UPDATE s SET sdt_cur_ticket_payment_state = 'Paid'
                FROM dbo.sdt_profile AS s
                WHERE s.usr_id = @BuyerId AND EXISTS (
                    SELECT 1 FROM dbo.sdt_ticket_pass AS p
                    JOIN dbo.order_items AS i ON i.orders_sn = p.orders_sn AND i.order_items_sn = p.order_items_sn
                    WHERE p.orders_sn = @OrderSn AND p.owner_id = s.usr_id AND p.pass_id = s.sdt_cur_ticket_id
                )
                """, args, tx, cancellationToken: ct));
        }

        private async Task<OrderRow> InsertOrderAsync(Order order, CancellationToken ct)
        {
            const string sql = """
                INSERT INTO dbo.orders
                (
                    order_buy_date,
                    orders_buyer_id,
                    orders_buyer_name,
                    orders_overall_payment_state,
                    orders_total_amount,
                    orders_actual_amount,
                    orders_create_pn,
                    orders_create_dt,
                    orders_up_pn,
                    orders_up_dt
                )
                OUTPUT INSERTED.orders_sn, INSERTED.orders_id
                VALUES
                (
                    @BuyAt,
                    @BuyerId,
                    @BuyerName,
                    @PaymentState,
                    @TotalAmount,
                    @ActualAmount,
                    @OperatorId,
                    @BuyAt,
                    @OperatorId,
                    @BuyAt
                );
                """;

            return await _session.Connection.QuerySingleAsync<OrderRow>(
                new CommandDefinition(
                    sql,
                    new
                    {
                        order.BuyAt,
                        order.BuyerId,
                        order.BuyerName,
                        PaymentState = order.PaymentState.ToString(),
                        order.TotalAmount,
                        order.ActualAmount,
                        order.OperatorId
                    },
                    transaction: _session.Transaction,
                    cancellationToken: ct));
        }

        private async Task<OrderItemRow> InsertOrderItemAsync(
            int orderSn,
            string operatorId,
            OrderItem item,
            CancellationToken ct)
        {
            const string sql = """
                INSERT INTO dbo.order_items
                (
                    orders_sn,
                    order_items_buy_date,
                    order_items_type,
                    order_items_ref_id,
                    order_items_name,
                    order_items_payment_state,
                    order_items_paid_at,
                    order_items_payment_method,
                    order_items_unit_price,
                    order_items_total_amount,
                    order_items_actual_amount,
                    order_items_quantity,
                    bonus_benefit_quantity,
                    bonus_benefit_unit,
                    order_items_create_pn,
                    order_items_create_dt,
                    discount_type,
                    discount_rate,
                    order_items_up_pn,
                    order_items_up_dt
                )
                OUTPUT INSERTED.order_items_sn, INSERTED.order_items_id
                VALUES
                (
                    @OrderSn,
                    @BuyAt,
                    @Type,
                    @RefId,
                    @Name,
                    @PaymentState,
                    @PaidAt,
                    @PaymentMethod,
                    @UnitPrice,
                    @TotalAmount,
                    @ActualAmount,
                    @Quantity,
                    @BonusQuantity,
                    @BonusUnit,
                    @OperatorId,
                    @BuyAt,
                    @DiscountType,
                    @DiscountRate,
                    @OperatorId,
                    @BuyAt
                );
                """;

            return await _session.Connection.QuerySingleAsync<OrderItemRow>(
                new CommandDefinition(
                    sql,
                    new
                    {
                        OrderSn = orderSn,
                        item.BuyAt,
                        Type = item.Type.ToString(),
                        item.RefId,
                        item.Name,
                        PaymentState = item.PaymentState.ToString(),
                        item.PaidAt,
                        PaymentMethod = item.PaymentMethod.ToString(),
                        item.UnitPrice,
                        item.TotalAmount,
                        item.ActualAmount,
                        item.Quantity,
                        item.BonusQuantity,
                        BonusUnit = item.BonusUnit?.ToString(),
                        OperatorId = operatorId,
                        item.DiscountType,
                        item.DiscountRate
                    },
                    transaction: _session.Transaction,
                    cancellationToken: ct));
        }

        private sealed class OrderRow
        {
            public int orders_sn { get; init; }
            public string orders_id { get; init; } = string.Empty;
        }

        private sealed class OrderItemRow
        {
            public int order_items_sn { get; init; }
            public string order_items_id { get; init; } = string.Empty;
        }
    }
}



