using gym_system.Application.OrdersUseCase.Services;
using gym_system.Application.TicketsUseCase.Queries;
using gym_system.Domain.Repositories;

namespace gym_system.Application.TicketsUseCase.Services;

public static class StudentTicketAccountPolicy
{
    public static bool Visible(string payment, OrderLine line, CancellationPass pass) =>
        line.Type == "Ticket" && line.OrderSn == pass.OrderSn && line.OrderItemSn == pass.ItemSn
        && line.PaymentState == payment && (pass.Status switch
        {
            "Cancelled" => payment is "Paid" or "Cancel",
            "Active" or "UnActive" or "Expire" or "Depleted" => payment is "Paid" or "UnPaid",
            _ => false
        });

    public static StudentTicketAccountResult Evaluate(string owner, IEnumerable<AccountPurchase> purchases,
        IEnumerable<OrderLine> lines, IReadOnlyList<AccountPass> passes, IReadOnlyList<UsageEvidence> evidence)
    {
        var items = lines.ToLookup(i => i.OrderSn);
        var byOrder = passes.ToLookup(p => p.Ticket.OrderSn);
        var byItem = passes.ToLookup(p => p.Ticket.ItemSn);
        var owned = passes.Where(p => p.Ticket.OwnerId == owner).Select(p => p.Ticket.Sn).ToHashSet();
        var children = passes.Where(p => p.Ticket.Status != "Cancelled").ToLookup(p => p.Ticket.SourceSn);
        var tickets = new List<AccountTicket>();
        var orders = new List<AccountOrder>();
        foreach (var purchase in purchases.Where(o => o.Header.BuyerId == owner)
            .OrderByDescending(o => o.CreatedAt).ThenByDescending(o => o.Header.OrderSn)
            .DistinctBy(o => o.Header.OrderId))
        {
            var (header, created) = purchase;
            var orderLines = items[header.OrderSn].ToDictionary(i => i.OrderItemSn);
            var issued = byOrder[header.OrderSn];
            var before = tickets.Count;
            foreach (var pass in issued)
            {
                var p = pass.Ticket;
                if (p.OwnerId != owner || !orderLines.TryGetValue(p.ItemSn, out var line)
                    || !Visible(header.PaymentState, line, p)) continue;

                var canCancel = header.PaymentState == "Paid" && line.PaidAt.HasValue
                    && p.Status == "UnActive" && p.SourceSn is int source && owned.Contains(source)
                    && !children.Contains(p.Sn)
                    && CancellationUsage.Evaluate(owner, created, [p], evidence) == UsageDecision.Clear;
                tickets.Add(new(pass, header.OrderId, created, header.PaymentState, line.UnitPrice,
                    header.PaymentState == "Paid" ? line.PaidAt : null, canCancel));
            }
            if (tickets.Count == before) continue;

            // Include malformed cross-order references in validation, never in the displayed ticket rows.
            var targets = issued.Concat(orderLines.Keys.SelectMany(key => byItem[key]))
                .Select(p => p.Ticket).DistinctBy(p => p.Sn).ToArray();
            var unpaid = header.PaymentState == "UnPaid";
            var canPay = unpaid && Consistent(header, orderLines.Values.ToArray(), targets);
            string? reason = null;
            string[] related = [];
            if (unpaid && !canPay) reason = "ORDER_INCONSISTENT";
            else if (canPay)
            {
                related = targets.SelectMany(p => children[p.Sn]).OrderBy(p => p.Ticket.Sn)
                    .Select(p => p.Ticket.Id).ToArray();
                reason = related.Length > 0 ? "ORDER_RENEWAL_BOUND" :
                    CancellationUsage.Evaluate(owner, created, targets, evidence) switch
                    {
                        UsageDecision.Used => "ORDER_TICKET_USED",
                        UsageDecision.Pending => "ORDER_USAGE_PENDING",
                        UsageDecision.Review => "ORDER_USAGE_REVIEW_REQUIRED",
                        _ => null
                    };
            }
            orders.Add(new(header.OrderId, created, header.PaymentState, header.ActualAmount,
                unpaid ? header.ActualAmount : 0, issued.Count(), canPay, canPay && reason == null, reason, related));
        }
        return new(tickets.OrderByDescending(t => t.PurchasedAt).ThenByDescending(t => t.Pass.Ticket.Sn).ToArray(), orders);
    }

    private static bool Consistent(OrderHeader header, OrderLine[] lines, CancellationPass[] targets)
    {
        if (targets.Any(p => p.Status is not ("Active" or "UnActive" or "Expire" or "Depleted"))) return false;
        try
        {
            UnpaidTicketOrderPaymentService.ValidateOrder(header, lines);
            UnpaidTicketOrderPaymentService.ValidatePasses(header, lines,
                targets.Select(p => new OrderPass(p.OrderSn, p.ItemSn, p.OwnerId)).ToArray());
            return true;
        }
        catch (InvalidOperationException) { return false; }
    }
}
