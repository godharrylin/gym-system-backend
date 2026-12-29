using gym_system.Application.Common;
using gym_system.Application.Common.Authorization;
using gym_system.Domain.Enums;
using gym_system.Domain.Repositories;

namespace gym_system.Application.OrdersUseCase.Services;

public sealed class UnpaidTicketOrderPaymentService(
    IUserRepository users,
    IUserPermissionService permissions,
    IOrderRepository orders,
    ITicketPassRepository passes,
    IUnitOfWork work,
    IClock clock)
{
    public async Task PayAsync(string orderId, string paymentMethod, string operatorId, CancellationToken ct = default)
    {
        await permissions.EnsureHasAnyRoleAsync(operatorId, [UserRoleCode.Admin, UserRoleCode.Staff], ct);
        if (await users.FindUserByIdAsync(operatorId, ct) is not { IsActive: true })
            throw new ForbiddenException("操作者帳號不存在或已停用");

        if (string.IsNullOrWhiteSpace(orderId))
            throw new InvalidOperationException("訂單 ID 必填");
        if (!string.Equals(paymentMethod, "Cash", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("付款方式目前只支援 Cash");

        orderId = orderId.Trim();
        var buyer = await orders.FindBuyerAsync(orderId, ct)
            ?? throw new InvalidOperationException("訂單不存在");
        if (string.IsNullOrWhiteSpace(buyer.BuyerId))
            throw new InvalidOperationException("訂單缺少購買人");

        await work.BeginAsync(ct);
        try
        {
            await passes.LockOwnerAsync(buyer.BuyerId, ct);
            var header = await orders.LockOrderAsync(orderId, ct)
                ?? throw new InvalidOperationException("鎖定時訂單已不存在");
            if (header.BuyerId != buyer.BuyerId)
                throw new InvalidOperationException("訂單購買人已變更");

            var items = await orders.LockItemsAsync(header.OrderSn, ct);
            ValidateOrder(header, items);
            ValidatePasses(header, items, await orders.ReadPassesAsync(header.OrderSn, ct));
            await orders.MarkPaidAsync(new LockedOrder(header, items), clock.Now(), operatorId, ct);
            await work.CommitAsync(ct);
        }
        catch
        {
            await work.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    internal static void ValidateOrder(OrderHeader header, IReadOnlyList<OrderLine> items)
    {
        if (header.PaymentState != "UnPaid")
            throw new InvalidOperationException(header.PaymentState switch
            {
                "Paid" => "訂單已付款",
                "Cancel" => "訂單已取消",
                "PartialPaid" => "訂單已部分付款，不支援補收餘額",
                _ => "訂單付款狀態異常"
            });
        if (items.Count == 0)
            throw new InvalidOperationException("訂單沒有明細");
        if (items.Any(i => i.OrderSn != header.OrderSn))
            throw new InvalidOperationException("明細不屬於此訂單");
        if (items.Any(i => i.Type != "Ticket"))
            throw new InvalidOperationException("訂單含非票券明細");
        if (items.Any(i => i.PaymentState == "Cancel"))
            throw new InvalidOperationException("訂單含已取消明細");
        if (items.Any(i => i.PaymentState == "Paid"))
            throw new InvalidOperationException("訂單含已付款明細");
        if (items.Any(i => i.PaymentState != "UnPaid"))
            throw new InvalidOperationException("訂單明細付款狀態異常");
        if (items.Any(i => i.PaidAt != null))
            throw new InvalidOperationException("未付款明細已有付款時間");
        if (items.Sum(i => i.ActualAmount) != header.ActualAmount)
            throw new InvalidOperationException("明細成交金額合計與訂單不符");
    }

    internal static void ValidatePasses(OrderHeader header, IReadOnlyList<OrderLine> items, IReadOnlyList<OrderPass> tickets)
    {
        var byItem = tickets.ToLookup(t => t.OrderItemSn);
        if (tickets.Any(t => t.OwnerId != header.BuyerId))
            throw new InvalidOperationException("票券持有人與購買人不符");
        if (tickets.Any(t => t.OrderSn != header.OrderSn) || byItem.Select(g => g.Key).Except(items.Select(i => i.OrderItemSn)).Any())
            throw new InvalidOperationException("票券與訂單明細關聯異常");
        if (items.Any(i => !byItem.Contains(i.OrderItemSn)))
            throw new InvalidOperationException("訂單明細缺少票券");
        if (items.Any(i => byItem[i.OrderItemSn].Count() != i.Quantity))
            throw new InvalidOperationException("票券張數與明細數量不符");
    }
}
