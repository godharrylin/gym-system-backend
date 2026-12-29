using gym_system.Domain.Repositories;

namespace gym_system.Application.TicketsUseCase.Queries;

public sealed record StudentTicketAccountResult(IReadOnlyList<AccountTicket> TicketPasses,
    IReadOnlyList<AccountOrder> Orders)
{
    public decimal TotalOutstandingAmount => Orders.Sum(o => o.OutstandingAmount);
}

public sealed record AccountTicket(AccountPass Pass, string OrderId, DateTime PurchasedAt,
    string PaymentStatus, decimal UnitPrice, DateTime? PaidAt, bool CanCancel);

public sealed record AccountOrder(string OrderId, DateTime PurchasedAt, string PaymentStatus,
    decimal ActualAmount, decimal OutstandingAmount, int TicketCount, bool CanPay,
    bool CanCancelOrder, string? CancellationReasonCode, string[] RelatedPassIds);

public sealed record AccountPass(CancellationPass Ticket, string PlanCode, string PlanName,
    string PlanType, DateTime? ValidStartDate, DateTime? ValidEndDate);

public sealed record AccountPurchase(OrderHeader Header, DateTime CreatedAt);
