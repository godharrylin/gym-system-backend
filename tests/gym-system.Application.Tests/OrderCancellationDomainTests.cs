using gym_system.Domain.Entities.Orders;
using gym_system.Domain.Entities.Tickets;
using gym_system.Domain.Enums;
using gym_system.Domain.Repositories;
using Xunit;

namespace gym_system.Application.Tests;

public sealed class OrderCancellationDomainTests
{
    [Fact]
    public void Cancel_06_08_06_15_RejectsRepeatAndPreservesAmounts()
    {
        var at = new DateTime(2026, 9, 6);
        var order = Order.Create("O", "U", "S", 100, 80, OrderOverallPaymentState.UnPaid, "A", at);
        var item = OrderItem.CreateTicketItem("I", "O", "T", "月票", 100, 100, 80, UnitType.Pieces, 1, 0,
            null, null, null, OrderItemPaymentMethod.Cash, OrderItemPaymentState.UnPaid, at);
        order.AddItem(item);
        order.CancelUnpaid(at, "B");
        item.CancelUnpaid(at, "B");
        Assert.Equal(OrderOverallPaymentState.Cancel, order.PaymentState);
        Assert.Equal(OrderItemPaymentState.Cancel, item.PaymentState);
        Assert.Equal(80m, item.ActualAmount);
        Assert.Equal(80m, order.ActualAmount);
        Assert.Null(item.PaidAt);
        Assert.Equal("B", order.UpdatedBy);
        Assert.Equal(at, item.UpdatedAt);
        Assert.Throws<InvalidOperationException>(() => order.CancelUnpaid(at, "C"));
        Assert.Throws<InvalidOperationException>(() => item.CancelUnpaid(at, "C"));
    }
}

public sealed class TicketPassCancellationDomainTests
{
    [Theory]
    [InlineData(TicketValidStatus.UnActive)]
    [InlineData(TicketValidStatus.Active)]
    [InlineData(TicketValidStatus.Expire)]
    public void Cancel_06_03_06_15_PreservesDatesAndSource(TicketValidStatus status)
    {
        var at = new DateTime(2026, 1, 1);
        var pass = TicketPass.IssueQueued("P", "U", "O", "I",
            new TicketPlanKind { Id = "M", Type = TicketPlanType.MPass, DefaultExpireDays = 30 },
            PaymentState.UnPaid, at, 7);
        if (status != TicketValidStatus.UnActive) pass.Activate(DateOnly.FromDateTime(at));
        if (status == TicketValidStatus.Expire) pass.RefreshStatus(new DateOnly(2026, 3, 1));
        Assert.Equal(status, pass.ValidStatus);
        var before = (pass.ValidStartDate, pass.ValidEndDate, pass.RenewedFromPassSn);
        pass.CancelUnpaid(at.AddMonths(5));
        Assert.Equal(before, (pass.ValidStartDate, pass.ValidEndDate, pass.RenewedFromPassSn));
        Assert.Equal(TicketValidStatus.Cancelled, pass.ValidStatus);
        Assert.Equal(TicketEndReason.Cancelled, pass.EndReason);
        Assert.Equal(at.AddMonths(5), pass.EndedAt);
        Assert.Throws<InvalidOperationException>(() => pass.CancelUnpaid(at));
    }
}

public sealed class CancellationEvidenceTests
{
    private static readonly DateTime Created = new(2026, 6, 1, 11, 59, 59, 123);
    private static readonly CancellationPass Target = new(1, "P", 1, 1, "U", "Active", null, 10, 10, true);

    [Theory]
    [InlineData("Succeeded", UsageDecision.Used)]
    [InlineData("CheckIn", UsageDecision.Used)]
    [InlineData("CheckOut", UsageDecision.Used)]
    [InlineData("Consume", UsageDecision.Used)]
    [InlineData("Consumed", UsageDecision.Used)]
    [InlineData("Requested", UsageDecision.Pending)]
    [InlineData("Reserved", UsageDecision.Pending)]
    [InlineData("Unknown", UsageDecision.Review)]
    [InlineData("Fixed", UsageDecision.Review)]
    [InlineData("NeedsReview", UsageDecision.Review)]
    [InlineData("Released", UsageDecision.Clear)]
    [InlineData("Failed", UsageDecision.Clear)]
    [InlineData("Denied", UsageDecision.Clear)]
    public void Evidence_06_04_06_11_06_17_ClassifiesBoundHistory(string kind, UsageDecision decision) =>
        Assert.Equal(decision, CancellationUsage.Evaluate("U", Created, [Target],
            [new("P", "U", kind, Created.AddDays(-1))]));

    [Theory]
    [InlineData(-1, UsageDecision.Clear)]
    [InlineData(0, UsageDecision.Review)]
    [InlineData(1, UsageDecision.Review)]
    public void Evidence_06_06_06_17_UsesFullTimestamp(int ticks, UsageDecision expected)
    {
        foreach (var kind in new[] { "Succeeded", "CheckIn", "CheckOut" })
        {
            var row = new UsageEvidence(null, "U", kind, Created.AddTicks(ticks));
            UsageDecision Check(UsageEvidence e) => CancellationUsage.Evaluate("U", Created, [Target], [e]);
            Assert.Equal(expected, Check(row));
            Assert.Equal(expected, Check(row with { PassId = "X", ConflictingOwner = true }));
            Assert.Equal(UsageDecision.Clear, Check(row with { PassId = "X" }));
            Assert.Equal(UsageDecision.Clear, Check(row with { OwnerId = "V" }));
        }
    }

    [Fact]
    public void Evidence_06_04_06_17_HandlesConflictsAndReversals()
    {
        UsageDecision Check(CancellationPass pass, params UsageEvidence[] rows) =>
            CancellationUsage.Evaluate("U", Created, [pass], rows);
        Assert.Equal(UsageDecision.Review, Check(Target with { Remaining = 11 }));
        Assert.Equal(UsageDecision.Review, Check(Target with { Total = null }));
        Assert.Equal(UsageDecision.Used, Check(Target with { Remaining = 9 }));
        Assert.Equal(UsageDecision.Used, Check(Target with { Status = "Depleted" }));
        Assert.Equal(UsageDecision.Clear, Check(Target, new UsageEvidence("P", "U", "Succeeded", Created, true),
            new("P", "U", "Succeeded", Created, AffectsPresence: false)));
        Assert.Equal(UsageDecision.Used, Check(Target, new("P", "U", "Consume", Created), new("P", "U", "Reverse", Created)));
        Assert.Equal(UsageDecision.Used, Check(Target, new("P", "U", "Fixed", Created), new("P", "U", "CheckIn", Created)));
    }
}
