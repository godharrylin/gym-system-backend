using gym_system.Domain.Entities.Orders;
using gym_system.Domain.Entities.Tickets;
using gym_system.Domain.Enums;
using Xunit;

namespace gym_system.Application.Tests;

public sealed class TicketPassDomainTests
{
    private static readonly DateTime Bought = new(2026, 12, 1, 9, 0, 0);
    private static readonly DateTime Issued = Bought.AddSeconds(2);
    private static readonly DateOnly Start = new(2026, 12, 2);
    private static readonly DateOnly End = new(2026, 12, 31);
    private static readonly DateTime Used = new(2026, 12, 3, 10, 0, 0);

    private static TicketPass Issue(PaymentState state, DateTime? paidAt, int? source = null)
    {
        var plan = new TicketPlanKind
        {
            Id = "PACK1", Name = "One credit", Type = TicketPlanType.Pack,
            Price = 300m, DefaultCredit = 1, DefaultExpireDays = 30, IsActive = true
        };
        return TicketPass.IssueQueued("P1", "U1", "O1", "I1", plan,
            paymentState: state, issuedAt: Issued, renewedFromPassSn: source, paidAt: paidAt);
    }

    [Theory]
    [InlineData(PaymentState.Paid)]
    [InlineData(PaymentState.UnPaid)]
    public void IssueQueued_01_04_ShouldPreservePaymentAndIssueTime_WhenConsistent(PaymentState state)
    {
        DateTime? paidAt = state == PaymentState.Paid ? Bought : null;
        var pass = Issue(state, paidAt);
        Assert.Equal(TicketValidStatus.UnActive, pass.ValidStatus);
        Assert.Equal(state, pass.PaymentState);
        Assert.Equal(paidAt, pass.PaidAt);
        Assert.Equal(Issued, pass.IssuedAt);
        Assert.Null(pass.ValidStartDate);
        Assert.Null(pass.ValidEndDate);
    }

    [Fact]
    public void IssueQueued_01_04_ShouldReject_WhenPaidWithoutPaidAt() =>
        Assert.Throws<InvalidOperationException>(() => Issue(PaymentState.Paid, null));

    [Fact]
    public void IssueQueued_01_04_ShouldReject_WhenUnpaidWithPaidAt() =>
        Assert.Throws<InvalidOperationException>(() => Issue(PaymentState.UnPaid, Bought));

    [Fact]
    public void TicketPass_01_05_ShouldBlockUsageAndCollection_WhenQueuedPaid() =>
        VerifyRights(TicketValidStatus.UnActive, OrderItemPaymentState.Paid, false, false);

    [Fact]
    public void TicketPass_01_06_ShouldAllowOnlyCollection_WhenQueuedUnpaid() =>
        VerifyRights(TicketValidStatus.UnActive, OrderItemPaymentState.UnPaid, false, true);

    [Fact]
    public void TicketPass_01_07_ShouldAllowOnlyUsage_WhenActivePaid() =>
        VerifyRights(TicketValidStatus.Active, OrderItemPaymentState.Paid, true, false);

    [Fact]
    public void TicketPass_01_08_ShouldAllowUsageAndCollection_WhenActiveUnpaid() =>
        VerifyRights(TicketValidStatus.Active, OrderItemPaymentState.UnPaid, true, true);

    [Fact]
    public void TicketPass_01_09_ShouldBlockUsageAndCollection_WhenExpiredPaid() =>
        VerifyRights(TicketValidStatus.Expire, OrderItemPaymentState.Paid, false, false);

    [Fact]
    public void TicketPass_01_10_ShouldCollectWithoutExtending_WhenExpiredUnpaid() =>
        VerifyRights(TicketValidStatus.Expire, OrderItemPaymentState.UnPaid, false, true);

    [Fact]
    public void TicketPass_01_11_ShouldBlockUsageAndCollection_WhenDepletedPaid() =>
        VerifyRights(TicketValidStatus.Depleted, OrderItemPaymentState.Paid, false, false);

    [Fact]
    public void TicketPass_01_12_ShouldCollectWithoutRestoringCredits_WhenDepletedUnpaid() =>
        VerifyRights(TicketValidStatus.Depleted, OrderItemPaymentState.UnPaid, false, true);

    [Fact]
    public void TicketPass_01_13_ShouldBlockUsageCollectionAndRepeatCancellation_WhenCancelled() =>
        VerifyRights(TicketValidStatus.Cancelled, OrderItemPaymentState.Cancel, false, false);

    // Use a one-credit pass so eligibility is observable through the domain's
    // actual redemption operation, independent of the Phase 04 door checks.
    private static void VerifyRights(TicketValidStatus status, OrderItemPaymentState payment,
        bool canUse, bool canCollect)
    {
        var overall = payment switch
        {
            OrderItemPaymentState.Paid => OrderOverallPaymentState.Paid,
            OrderItemPaymentState.UnPaid => OrderOverallPaymentState.UnPaid,
            OrderItemPaymentState.Cancel => OrderOverallPaymentState.Cancel,
            _ => throw new ArgumentOutOfRangeException(nameof(payment))
        };
        var order = Order.Create("O1", "U1", "Test", 300m, 300m, overall, "tester", Bought);
        var item = OrderItem.CreateTicketItem("I1", order.Id, "PACK1", "One credit",
            300m, 300m, 300m, UnitType.Pieces, 1, 0, null, null, null,
            OrderItemPaymentMethod.Cash, payment, Bought);
        order.AddItem(item);

        var paid = payment == OrderItemPaymentState.Paid;
        var pass = Issue(paid ? PaymentState.Paid : PaymentState.UnPaid,
            paid ? Bought : null, status == TicketValidStatus.Cancelled ? 42 : null);
        var now = Used;
        if (status == TicketValidStatus.Cancelled)
        {
            // A cancelled order/item is read in its terminal state. Exercise
            // the existing queued renewal cancellation transition on its pass.
            pass.Cancel(now);
            Assert.Throws<InvalidOperationException>(() => pass.Cancel(now.AddMinutes(1)));
            Assert.Equal(TicketEndReason.Cancelled, pass.EndReason);
        }
        else if (status != TicketValidStatus.UnActive)
        {
            pass.Activate(Start);
            if (status == TicketValidStatus.Depleted) pass.UseCredit(Used);
            if (status == TicketValidStatus.Expire) now = new DateTime(2027, 1, 1, 9, 0, 0);
            pass.RefreshStatus(DateOnly.FromDateTime(now));
            Assert.Equal(Start, pass.ValidStartDate);
            Assert.Equal(End, pass.ValidEndDate);
        }

        var snapshot = pass.ToSnapshot(now);
        Assert.Equal(status.ToString(), snapshot.TicketValidState);
        if (payment != OrderItemPaymentState.Cancel)
            Assert.Equal(payment.ToString(), snapshot.TicketPaymentState);
        Assert.Equal(overall, order.PaymentState);
        Assert.Equal(payment, item.PaymentState);
        Assert.Equal(paid ? Bought : (DateTime?)null, item.PaidAt);
        Assert.Equal(item.PaidAt, pass.PaidAt);
        Assert.Equal(status == TicketValidStatus.Depleted ? 0 : 1, pass.CreditsRemaining);
        Assert.Equal(canCollect ? 300m : 0m, order.Items
            .Where(i => i.PaymentState == OrderItemPaymentState.UnPaid).Sum(i => i.ActualAmount));

        // Redeem before collection, especially for the active unpaid case.
        if (canUse)
        {
            pass.UseCredit(now);
            Assert.Equal(0, pass.CreditsRemaining);
            Assert.Equal(TicketValidStatus.Depleted, pass.ValidStatus);
        }
        else
        {
            Assert.Throws<InvalidOperationException>(() => pass.UseCredit(now));
            Assert.Equal(status, pass.ValidStatus);
        }

        var before = (pass.ValidStatus, pass.ValidStartDate, pass.ValidEndDate,
            pass.CreditsRemaining, pass.EndedAt, pass.EndReason);
        var collected = now.AddMinutes(5);
        if (canCollect)
        {
            order.MarkPaid();
            item.MarkPaid(collected);
            Assert.Equal(OrderOverallPaymentState.Paid, order.PaymentState);
            Assert.Equal(OrderItemPaymentState.Paid, item.PaymentState);
            Assert.Equal(collected, item.PaidAt);
        }
        Assert.Throws<InvalidOperationException>(() => order.MarkPaid());
        Assert.Throws<InvalidOperationException>(() => item.MarkPaid(collected.AddMinutes(1)));
        Assert.DoesNotContain(order.Items, i => i.PaymentState == OrderItemPaymentState.UnPaid);
        Assert.Equal(before, (pass.ValidStatus, pass.ValidStartDate, pass.ValidEndDate,
            pass.CreditsRemaining, pass.EndedAt, pass.EndReason));
    }
}
