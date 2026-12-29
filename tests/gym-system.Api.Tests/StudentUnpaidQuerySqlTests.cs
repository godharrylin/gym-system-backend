using gym_system.Application.TicketsUseCase.Services;
using Microsoft.Extensions.DependencyInjection;
using Dapper;
using gym_system.Domain.Enums;
using Xunit;

namespace gym_system.Api.Tests;

[Collection("Ticket SQL")]
public sealed class StudentUnpaidQuerySqlTests
{
    [Fact]
    public Task List_07_01_ShouldKeepCurrent() => CheckCurrent("PaymentStates=Paid");

    [Fact]
    public Task List_07_02_ShouldKeepCurrent() => CheckCurrent("PaymentStates=UnPaid");

    [Fact]
    public Task List_07_03_ShouldKeepCurrent() => CheckCurrent("PaymentStates=Paid&PaymentStates=UnPaid");

    [Fact]
    public Task List_07_04_ShouldKeepCurrent() => CheckCurrent("PaymentStates=UnPaid&ValidStates=Active");

    [Fact]
    public Task List_07_05_ShouldKeepCurrent() => CheckCurrent("PaymentStates=UnPaid&ValidStates=Expire");

    private static async Task CheckCurrent(string filters)
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        var a = await f.SeedPass(user, plan, "Active", end: f.Clock.Now().AddDays(20));
        var b = await f.SeedPass(user, plan, paymentState: PaymentState.UnPaid);
        if (filters.Contains("UnPaid"))
            await f.SeedPass(await f.AddStudent(), plan, "Active");
        var row = (await client.StudentsPage(f.Marker, filters)).OnlyStudent(user);
        Assert.Equal(a.Id, row.Field("currentPassId").GetString());
        Assert.Equal("Active", row.Field("displayValidState").GetString());
        Assert.Equal("Paid", row.Field("paymentState").GetString());
        if (filters == "PaymentStates=UnPaid")
            Assert.Equal("UnPaid", (await client.Account(user)).PassRow(b.Id).Field("paymentStatus").GetString());
    }

    [Fact]
    public async Task Queue_07_06_ShouldKeepEarlierDebtorQueued()
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        var current = await f.SeedPass(user, plan, "Active");
        var b = await f.SeedPass(user, plan, orderCreatedAt: f.Clock.Now().AddSeconds(-1), paymentState: PaymentState.UnPaid);
        var c = await f.SeedPass(user, plan);
        var row = (await client.StudentsPage(f.Marker)).OnlyStudent(user);
        Assert.Equal(current.Id, row.Field("currentPassId").GetString());
        var account = await client.Account(user);
        Assert.Equal(100m, account.Field("totalOutstandingAmount").GetDecimal());
        Assert.Equal(100m, account.OrderRow(await f.OrderId(b)).Field("outstandingAmount").GetDecimal());
        Assert.Equal("UnActive", (await f.Pass(b.Sn)).Status);
        Assert.Equal("UnActive", (await f.Pass(c.Sn)).Status);
    }

    [Fact]
    public async Task Queue_07_07_ShouldRemoveDebtAndPromoteEarlierPurchase()
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        await f.Buy(f.Cart(user, plan, PaymentState.Paid));
        f.Clock.Value = f.Clock.Now().AddHours(1);
        var b = await f.SeedPass(user, plan, paymentState: PaymentState.UnPaid);
        f.Clock.Value = f.Clock.Now().AddHours(1);
        await f.SeedPass(user, plan);
        await f.CollectOriginal(user, await f.OrderId(b));
        Assert.Empty((await client.StudentsPage(f.Marker)).Rows());
        f.Clock.Value = f.Clock.Now().AddDays(31);
        var next = await f.Transaction(sp => sp.GetRequiredService<ICurrentTicketService>()
            .ReconcileAsync(user, f.Clock.Now(), f.Marker));
        Assert.Equal(b.Id, next?.TicketId);
        var row = (await client.StudentsPage(f.Marker, "")).OnlyStudent(user);
        Assert.Equal(b.Id, row.Field("currentPassId").GetString());
        Assert.Equal("Paid", row.Field("paymentState").GetString());
    }

    [Fact]
    public async Task List_07_08_ShouldCountOnceUntilLastCollection()
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        var old = await f.SeedPass(user, plan, "Expire", paymentState: PaymentState.UnPaid);
        var last = await f.SeedPass(user, await f.AddPlan(type: "PACK"), "Depleted", remaining: 0, paymentState: PaymentState.UnPaid);
        (await client.StudentsPage(f.Marker)).OnlyStudent(user);
        await f.CollectOriginal(user, await f.OrderId(last));
        (await client.StudentsPage(f.Marker)).OnlyStudent(user);
        await f.CollectOriginal(user, await f.OrderId(old));
        Assert.Equal(0, (await client.StudentsPage(f.Marker)).Field("totalCount").GetInt32());
    }

    [Theory]
    [InlineData("ValidStates=Active")]
    [InlineData("ValidStates=Expire")]
    [InlineData("PaymentStates=Paid")]
    public async Task List_07_09_ShouldExcludeSettledMembers(string extra)
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        await f.SeedPass(user, plan, "Active");
        await f.SeedPass(await f.AddStudent(), plan, "Expire");
        var page = await client.StudentsPage(f.Marker, "PaymentStates=UnPaid&" + extra);
        Assert.Equal(0, page.Field("totalCount").GetInt32());
        Assert.Empty(page.Rows());
    }

    [Fact]
    public async Task List_07_10_ShouldRestoreValidityFilter()
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        await f.SeedPass(user, plan, "Expire", paymentState: PaymentState.UnPaid);
        (await client.StudentsPage(f.Marker, "ValidStates=Active&PaymentStates=UnPaid")).OnlyStudent(user);
        Assert.Empty((await client.StudentsPage(f.Marker, "ValidStates=Active")).Rows());
    }

    [Fact]
    public async Task List_07_11_ShouldRequireOnlyDebt()
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        await f.SeedPass(user, plan, paymentState: PaymentState.UnPaid);
        await f.SeedPass(await f.AddStudent(), plan);
        (await client.StudentsPage(f.Marker, "PaymentStates=Paid&PaymentStates=UnPaid")).OnlyStudent(user);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task List_07_12_ShouldIntersectLiteralSearch(bool paidCurrent)
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        await f.SeedPass(user, plan, paymentState: PaymentState.UnPaid);
        await f.SeedPass(await f.AddStudent(), plan);
        if (paidCurrent) await f.SeedPass(user, plan, "Active");
        using var db = f.Open();
        var phone = await db.QuerySingleAsync<string>("SELECT usr_phone FROM dbo.users WHERE usr_id=@user", new { user });
        foreach (var key in new[] { f.Marker, phone })
            (await client.StudentsPage(" " + key + " ")).OnlyStudent(user);
        foreach (var key in new[] { f.Marker + "%", f.Marker[..^1] + "_", f.Marker + "[" })
            Assert.Empty((await client.StudentsPage(key)).Rows());
    }

    [Fact]
    public async Task List_07_13_ShouldOverrideCancelAndAllStates()
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        await f.SeedPass(user, plan, "Expire", paymentState: PaymentState.UnPaid);
        var other = await f.AddStudent();
        var cancelled = await f.SeedPass(other, plan, paymentState: PaymentState.UnPaid);
        using var response = await client.Cancel(await f.OrderId(cancelled));
        Assert.Equal(204, (int)response.StatusCode);
        const string mixed = "PaymentStates=Cancel&PaymentStates=UnPaid";
        (await client.StudentsPage(f.Marker, mixed)).OnlyStudent(user);
        (await client.StudentsPage(f.Marker, mixed + "&PaymentStates=Paid&ValidStates=Expiring")).OnlyStudent(user);
        (await client.StudentsPage(f.Marker, "PaymentStates=Cancel")).OnlyStudent(other);
    }

    [Theory]
    [InlineData("ValidStates=Expired")]
    [InlineData("PaymentStates=Unknown")]
    [InlineData("PageSize=101")]
    [InlineData("Page=0")]
    [InlineData("Keyword=")]
    public async Task List_07_13_ShouldValidateBeforeOverride(string input)
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        if (input == "Keyword=") input += new string('a', 101);
        var error = await client.ReadQuery($"{StudentQueryScenario.Students}?PaymentStates=UnPaid&{input}", 400);
        Assert.Equal("INVALID_STUDENT_QUERY", error.Field("code").GetString());
    }

    [Theory]
    [InlineData("Paid", "UnPaid", "Active")]
    [InlineData("UnPaid", "Paid", "Active")]
    [InlineData("PartialPaid", "Paid", "Active")]
    [InlineData(null, "Paid", "Active")]
    [InlineData("Cancel", "Cancel", "Active")]
    [InlineData("UnPaid", "UnPaid", "Cancelled")]
    public async Task List_07_14_ShouldRejectInvalidPairs(string? header, string item, string status)
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        var pass = await f.SeedPass(user, plan, status);
        using var db = f.Open();
        await db.ExecuteAsync("""
            UPDATE dbo.orders SET orders_overall_payment_state=@header WHERE orders_sn=@OrderSn AND orders_buyer_id=@user;
            UPDATE dbo.order_items SET order_items_payment_state=@item,
                order_items_paid_at=CASE WHEN @item='Paid' THEN order_items_paid_at END
            WHERE order_items_sn=@ItemSn AND orders_sn=@OrderSn
            """, new { header, item, pass.OrderSn, pass.ItemSn, user });
        var row = (await client.StudentsPage(f.Marker, "")).OnlyStudent(user);
        Assert.Null(row.Field("currentPassId").GetString());
        Assert.Empty((await client.StudentsPage(f.Marker)).Rows());
        var detail = await client.Account(user);
        Assert.Empty(detail.Rows("ticketPasses"));
        Assert.Empty(detail.Rows("orders"));
    }

    [Theory]
    [InlineData("cross-order")]
    [InlineData("foreign")]
    public async Task List_07_14_ShouldExcludeCrossOrderAndForeignPasses(string defect)
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        var other = await f.AddStudent();
        var one = await f.SeedPass(user, plan, paymentState: PaymentState.UnPaid);
        var two = await f.SeedPass(other, plan, paymentState: PaymentState.UnPaid);
        using var db = f.Open();
        var keys = new { one.Sn, one.ItemSn, second = two.ItemSn, user, other };
        try
        {
            var sql = defect == "cross-order"
                ? "UPDATE dbo.sdt_ticket_pass SET order_items_sn=@second WHERE pass_sn=@Sn AND owner_id=@user"
                : "UPDATE dbo.sdt_ticket_pass SET owner_id=@other WHERE pass_sn=@Sn AND owner_id=@user";
            Assert.Equal(1, await db.ExecuteAsync(sql, keys));
            var page = await client.StudentsPage(f.Marker);
            page.OnlyStudent(other);
            var visible = (await client.StudentsPage(f.Marker, "")).Rows();
            Assert.DoesNotContain(visible, row => row.Field("currentPassId").GetString() == one.Id);
            var account = await client.Account(other);
            Assert.DoesNotContain(account.Rows("ticketPasses"), t => t.Field("passId").GetString() == one.Id);
            Assert.Equal(100m, account.Field("totalOutstandingAmount").GetDecimal());
        }
        finally
        {
            await db.ExecuteAsync("UPDATE dbo.sdt_ticket_pass SET order_items_sn=@ItemSn,owner_id=@user WHERE pass_sn=@Sn", keys);
        }
    }

    [Fact]
    public async Task List_07_14_ShouldExcludeNonTicketLines()
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var p = await f.SeedPass(user, await f.AddPlan(), paymentState: PaymentState.UnPaid);
        using var db = f.Open();
        Assert.Equal(1, await db.ExecuteAsync("""
            UPDATE dbo.order_items SET order_items_type='Other'
            WHERE orders_sn=@OrderSn AND order_items_sn=@ItemSn AND order_items_name=@Marker
            """, new { p.OrderSn, p.ItemSn, f.Marker }));
        Assert.Empty((await client.StudentsPage(f.Marker)).Rows());
        Assert.Null((await client.StudentsPage(f.Marker, "")).OnlyStudent(user).Field("currentPassId").GetString());
        Assert.Empty((await client.Account(user)).Rows("ticketPasses"));
    }

    [Theory]
    [InlineData("Active")]
    [InlineData("Expire")]
    public async Task List_07_15_ShouldUseFullOrderTime(string state)
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        var now = f.Clock.Now();
        var early = await f.SeedPass(user, plan, state, orderCreatedAt: now.AddSeconds(-2), issuedAt: now);
        var late = await f.SeedPass(user, plan, state, orderCreatedAt: now.AddSeconds(-1), issuedAt: now.AddSeconds(-1));
        var row = (await client.StudentsPage(f.Marker, "")).OnlyStudent(user);
        Assert.Equal(state == "Active" ? early.Id : late.Id, row.Field("currentPassId").GetString());
    }

    [Fact]
    public async Task List_07_15_ShouldKeepEmptyProfilesAndHistoricalDebt()
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        var empty = (await client.StudentsPage(f.Marker, "")).OnlyStudent(user);
        Assert.Null(empty.Field("currentPassId").GetString());
        var account = await client.Account(user);
        Assert.Empty(account.Rows("ticketPasses"));
        Assert.Empty(account.Rows("orders"));
        Assert.Equal(0m, account.Field("totalOutstandingAmount").GetDecimal());
        await f.SeedPass(user, plan, "Expire", paymentState: PaymentState.UnPaid);
        (await client.StudentsPage(f.Marker)).OnlyStudent(user);
    }

    [Fact]
    public async Task List_07_25_ShouldShowPromotedTicketBeforeAndAfterPayment()
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        await f.Buy(f.Cart(user, plan, PaymentState.Paid));
        f.Clock.Value = f.Clock.Now().AddDays(1);
        var b = await f.SeedPass(user, plan, paymentState: PaymentState.UnPaid);
        f.Clock.Value = f.Clock.Now().AddDays(30);
        var next = await f.Transaction(sp => sp.GetRequiredService<ICurrentTicketService>()
            .ReconcileAsync(user, f.Clock.Now(), f.Marker));
        Assert.Equal(b.Id, next?.TicketId);
        var unpaid = (await client.StudentsPage(f.Marker)).OnlyStudent(user);
        Assert.Equal(b.Id, unpaid.Field("currentPassId").GetString());
        Assert.Equal("UnPaid", unpaid.Field("paymentState").GetString());
        await f.CollectOriginal(user, await f.OrderId(b));
        Assert.Empty((await client.StudentsPage(f.Marker)).Rows());
        var paid = (await client.StudentsPage(f.Marker, "")).OnlyStudent(user);
        Assert.Equal(b.Id, paid.Field("currentPassId").GetString());
        Assert.Equal("Paid", paid.Field("paymentState").GetString());
    }

    [Fact]
    public async Task List_07_25_ShouldPageDistinctDebtorsUntilLastCancellation()
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var plan = await f.AddPlan();
        var ids = new[] { user, await f.AddStudent(), await f.AddStudent() };
        foreach (var id in ids) await f.SeedPass(id, plan, paymentState: PaymentState.UnPaid);
        var last = await f.SeedPass(user, plan, paymentState: PaymentState.UnPaid);
        var first = (await f.Issuance(user))[0].OrderId;
        const string filter = "PaymentStates=UnPaid&PageSize=2&Page=";
        var a = await client.StudentsPage(f.Marker, filter + "1");
        var b = await client.StudentsPage(f.Marker, filter + "2");
        Assert.Equal(3, a.Field("totalCount").GetInt32());
        Assert.Equal(ids.OrderBy(x => x, StringComparer.Ordinal), a.Rows().Concat(b.Rows()).Select(x => x.Field("id").GetString()!));
        Assert.Empty((await client.StudentsPage(f.Marker, filter + "3")).Rows());
        using var cancel1 = await client.Cancel(first);
        Assert.Equal(204, (int)cancel1.StatusCode);
        Assert.Equal(3, (await client.StudentsPage(f.Marker)).Field("totalCount").GetInt32());
        using var cancel2 = await client.Cancel(await f.OrderId(last));
        Assert.Equal(204, (int)cancel2.StatusCode);
        var remaining = await client.StudentsPage(f.Marker);
        Assert.Equal(2, remaining.Field("totalCount").GetInt32());
        Assert.DoesNotContain(remaining.Rows(), row => row.Field("id").GetString() == user);
        Assert.Equal(2, (await client.Account(user)).Rows("orders").Length);
    }
}
