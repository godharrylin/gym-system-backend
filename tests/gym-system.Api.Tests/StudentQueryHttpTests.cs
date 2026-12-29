using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using gym_system.Domain.Enums;
using Xunit;

namespace gym_system.Api.Tests;

[Collection("Ticket SQL")]
public sealed class StudentQueryHttpTests
{
    [Theory]
    [InlineData("anonymous", 401)]
    [InlineData("missing-sub", 403)]
    [InlineData("unknown", 403)]
    [InlineData("Student", 403)]
    [InlineData("disabled", 403)]
    [InlineData("inactive-role", 403)]
    [InlineData("Admin", 200)]
    [InlineData("Staff", 200)]
    public async Task Authorization_07_22_ShouldCheckBothReads(string scenario, int expected)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var role = scenario is "Student" or "Staff" ? scenario : "Admin";
        var actor = scenario switch
        {
            "anonymous" => null,
            "missing-sub" => "",
            "unknown" => "missing-" + f.Marker,
            _ => await f.Operator(role, scenario != "disabled")
        };
        if (scenario == "inactive-role")
        {
            using var db = f.Open();
            Assert.Equal(1, await db.ExecuteAsync("UPDATE dbo.user_role SET user_role_is_active=0 WHERE usr_id=@actor", new { actor }));
        }
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(actor, role);
        using var list = await client.GetAsync($"{StudentQueryScenario.Students}?Keyword={f.Marker}");
        using var detail = await client.GetAsync(StudentQueryScenario.Detail(user));
        Assert.Equal((expected, expected), ((int)list.StatusCode, (int)detail.StatusCode));
    }

    [Theory]
    [InlineData(null, 401)]
    [InlineData("Staff", 403)]
    [InlineData("Admin", 204)]
    public async Task Authorization_07_22_ShouldKeepPatchAdminOnly(string? role, int status)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(role == null ? null : await f.Operator(role), role ?? "");
        using var response = await client.PatchAsJsonAsync($"{StudentQueryScenario.Students}/{user}",
            new { name = f.Marker, phone = f.NewPhone() });
        Assert.Equal(status, (int)response.StatusCode);
    }

    [Fact]
    public async Task Authorization_07_22_ShouldReturn404ForMissingProfile()
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        using var db = f.Open();
        Assert.Equal(1, await db.ExecuteAsync("DELETE dbo.sdt_profile WHERE usr_id=@user", new { user }));
        var error = await client.ReadQuery(StudentQueryScenario.Detail(user), 404);
        Assert.Equal("STUDENT_NOT_FOUND", error.Field("code").GetString());
    }

    [Fact]
    public async Task Account_07_18_ShouldExposeCompletePaidContract()
    {
        await using var f = new TicketSqlFixture();
        await using var host = new StudentQueryScenario(f.Clock);
        using var client = host.Client(await f.Operator());
        var user = await f.AddStudent();
        var code = await f.AddPlan();
        var pass = await f.SeedPass(user, code, "Active", f.Clock.Now().Date, f.Clock.Now().Date.AddDays(29));
        var result = await client.Account(user);
        var ticket = Assert.Single(result.Rows("ticketPasses"));
        Assert.Equal(pass.Id, ticket.Field("passId").GetString());
        Assert.Equal(code, ticket.Field("planCode").GetString());
        Assert.Equal(f.Marker, ticket.Field("planName").GetString());
        Assert.Equal("M_PASS", ticket.Field("planType").GetString());
        Assert.Equal("Active", ticket.Field("validStatus").GetString());
        Assert.Equal(100m, ticket.Field("unitPrice").GetDecimal());
        Assert.Equal("2026-09-06", ticket.Field("validStartDate").GetString());
        Assert.Equal("2026-10-05", ticket.Field("validEndDate").GetString());
        Assert.Equal(JsonValueKind.Null, ticket.Field("creditsTotal").ValueKind);
        Assert.Equal(JsonValueKind.Null, ticket.Field("creditsRemaining").ValueKind);
        Assert.False(ticket.Field("canCancel").GetBoolean());
        Assert.Equal("2026-09-06", ticket.Field("paidAt").GetString());
        Assert.Equal("2026-09-06T10:00:00+08:00", ticket.Field("paidAtTimestamp").GetString());
        var order = Assert.Single(result.Rows("orders"));
        var id = await f.OrderId(pass);
        foreach (var row in new[] { ticket, order })
        {
            Assert.Equal(id, row.Field("orderId").GetString());
            Assert.Equal("Paid", row.Field("paymentStatus").GetString());
            Assert.Equal("2026-09-06", row.Field("purchasedAt").GetString());
            Assert.Equal("2026-09-06T10:00:00+08:00", row.Field("purchasedAtTimestamp").GetString());
        }
        Assert.Equal(1, order.Field("ticketCount").GetInt32());
        Assert.Equal(100m, order.Field("actualAmount").GetDecimal());
        Assert.Equal(0m, order.Field("outstandingAmount").GetDecimal());
        Assert.False(order.Field("canPay").GetBoolean());
        Assert.False(order.Field("canCancelOrder").GetBoolean());
        Assert.True(order.Field("cancellationReasonCode").ValueKind is JsonValueKind.Null or JsonValueKind.String);
        Assert.Empty(order.Rows("relatedPassIds"));
        Assert.Equal(0m, result.Field("totalOutstandingAmount").GetDecimal());
    }
}
