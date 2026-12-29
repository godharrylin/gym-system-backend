using gym_system.Application.Common;
using gym_system.Application.Common.Authorization;
using gym_system.Application.TicketsUseCase.Services;
using gym_system.Domain.Enums;
using gym_system.Domain.Repositories;

namespace gym_system.Application.OrdersUseCase.Services;

public sealed class UnpaidTicketOrderCancellationService(
    IUserRepository users, IUserPermissionService permissions, IOrderRepository orders,
    ITicketPassRepository passes, IOrderCancellationRepository cancellation,
    ICurrentTicketService current, IUnitOfWork work, IClock clock)
{
    internal static async Task AuthorizeAsync(IUserRepository users, IUserPermissionService permissions,
        string actor, CancellationToken ct)
    {
        await permissions.EnsureHasAnyRoleAsync(actor, [UserRoleCode.Admin, UserRoleCode.Staff], ct);
        if (await users.FindUserByIdAsync(actor, ct) is not { IsActive: true })
            throw new ForbiddenException("操作者帳號不存在或已停用");
    }

    public async Task CancelAsync(string orderId, string? reason, string actor, CancellationToken ct = default)
    {
        await AuthorizeAsync(users, permissions, actor, ct);
        if (string.IsNullOrWhiteSpace(reason))
            throw new OrderCancellationRejectedException("CANCELLATION_REASON_REQUIRED", "請填寫取消原因");

        var buyer = await orders.FindBuyerAsync(orderId, ct) ?? throw Missing();
        if (string.IsNullOrWhiteSpace(buyer.BuyerId)) throw Inconsistent();
        var owner = buyer.BuyerId;

        await work.BeginAsync(ct);
        try
        {
            await passes.LockOwnerAsync(owner, ct);
            var header = await orders.LockOrderAsync(orderId, ct) ?? throw Missing();
            if (header.BuyerId != owner)
                throw new OrderCancellationRejectedException("ORDER_OWNER_CHANGED", "訂單購買人已變更");
            var items = await orders.LockItemsAsync(header.OrderSn, ct);
            if (header.PaymentState == "Cancel") throw Cancelled();
            if (header.PaymentState is "Paid" or "PartialPaid")
                throw new OrderCancellationRejectedException("ORDER_NOT_UNPAID", "僅能取消整筆未付款訂單");
            try { UnpaidTicketOrderPaymentService.ValidateOrder(header, items); }
            catch (InvalidOperationException) { throw Inconsistent(); }

            var order = new LockedOrder(header, items);
            var set = await cancellation.LockPassesAsync(order, ct);
            if (set.ForeignPass) throw Inconsistent();
            var keys = items.Select(i => i.OrderItemSn).ToHashSet();
            var targets = set.Passes.Where(p => p.OrderSn == header.OrderSn || keys.Contains(p.ItemSn)).ToArray();
            try
            {
                UnpaidTicketOrderPaymentService.ValidatePasses(header, items,
                    targets.Select(p => new OrderPass(p.OrderSn, p.ItemSn, p.OwnerId)).ToArray());
            }
            catch (InvalidOperationException) { throw Inconsistent(); }

            if (targets.Any(p => p.Status == "Cancelled")) throw Cancelled();
            if (targets.Any(p => p.Status is not ("Active" or "UnActive" or "Expire" or "Depleted")))
                throw Inconsistent();
            var targetKeys = targets.Select(p => p.Sn).ToHashSet();
            var children = set.Passes.Where(p => p.SourceSn is int sn && targetKeys.Contains(sn)
                && p.Status != "Cancelled").Select(p => p.Id).ToArray();
            if (children.Length > 0)
                throw new OrderCancellationRejectedException("ORDER_RENEWAL_BOUND", "請先處理關聯續約票", children);

            var evidence = await cancellation.ReadEvidenceAsync(owner, targets, ct);
            switch (CancellationUsage.Evaluate(owner, set.CreatedAt, targets, evidence))
            {
                case UsageDecision.Used:
                    throw new OrderCancellationRejectedException("ORDER_TICKET_USED", "訂單內有已使用的票券");
                case UsageDecision.Pending:
                    throw new OrderCancellationRejectedException("ORDER_USAGE_PENDING", "使用紀錄處理中，請稍後重試");
                case UsageDecision.Review:
                    throw new OrderCancellationRejectedException("ORDER_USAGE_REVIEW_REQUIRED", "使用紀錄需人工核對");
            }

            var change = new CancellationWrite(order, targets, reason.Trim(), actor, clock.Now(), Guid.NewGuid());
            await cancellation.CancelAsync(change, ct);
            await current.ReconcileLockedAsync(owner, change.At, actor, ct);
            await cancellation.AuditAsync(change, ct);
            await work.CommitAsync(ct);
        }
        catch
        {
            await work.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private static OrderCancellationRejectedException Missing() => new("ORDER_NOT_FOUND", "訂單不存在");
    private static OrderCancellationRejectedException Cancelled() => new("ORDER_ALREADY_CANCELLED", "訂單或票券已取消");
    private static OrderCancellationRejectedException Inconsistent() => new("ORDER_INCONSISTENT", "訂單、明細或票券資料不一致");
}
