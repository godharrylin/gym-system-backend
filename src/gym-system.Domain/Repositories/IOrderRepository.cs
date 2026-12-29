using gym_system.Domain.Entities.Orders;

namespace gym_system.Domain.Repositories
{
    public interface IOrderRepository
    {
        Task<OrderPersistenceResult> AddAsync(Order order, CancellationToken ct);

        Task<OrderBuyer?> FindBuyerAsync(string orderId, CancellationToken ct);
        Task<OrderHeader?> LockOrderAsync(string orderId, CancellationToken ct);
        Task<IReadOnlyList<OrderLine>> LockItemsAsync(int orderSn, CancellationToken ct);
        Task<IReadOnlyList<OrderPass>> ReadPassesAsync(int orderSn, CancellationToken ct);
        Task MarkPaidAsync(LockedOrder order, DateTime paidAt, string operatorId, CancellationToken ct);
    }

    public sealed class OrderPersistenceResult
    {
        public required int OrderSn { get; init; }
        public required string OrderId { get; init; }
        public IReadOnlyList<OrderItemPersistenceResult> Items { get; init; } = Array.Empty<OrderItemPersistenceResult>();
    }

    public sealed class OrderItemPersistenceResult
    {
        public required string ClientItemId { get; init; }
        public required int OrderItemSn { get; init; }
        public required string OrderItemId { get; init; }
    }

    public sealed record OrderBuyer(string? BuyerId);
    public sealed record OrderHeader(int OrderSn, string OrderId, string? BuyerId, string PaymentState, decimal ActualAmount);
    public sealed record OrderLine(int OrderSn, int OrderItemSn, string Type, string PaymentState, DateTime? PaidAt,
        int Quantity, decimal UnitPrice, decimal TotalAmount, decimal ActualAmount);
    public sealed record OrderPass(int OrderSn, int OrderItemSn, string OwnerId);
    public sealed record LockedOrder(OrderHeader Header, IReadOnlyList<OrderLine> Items);
}
