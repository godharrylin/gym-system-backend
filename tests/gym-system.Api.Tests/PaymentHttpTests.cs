using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using gym_system.Api.Controllers;
using gym_system.Application.Common;
using gym_system.Application.OrdersUseCase.Commands.CreateOrder;
using gym_system.Application.OrdersUseCase.Commands.PayOrder;
using gym_system.Domain.Enums;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace gym_system.Api.Tests;

[Collection("Ticket SQL")]
public sealed class PaymentHttpTests
{
    private static async Task<HttpResponseMessage> Post(TicketSqlFixture f, string order, string actor,
        string role, object? body = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddControllers().AddApplicationPart(typeof(OrdersController).Assembly);
        using var scope = f.Provider.CreateScope();
        builder.Services.AddSingleton(scope.ServiceProvider.GetRequiredService<CreateOrderHandler>());
        builder.Services.AddSingleton(scope.ServiceProvider.GetRequiredService<PayOrderHandler>());
        var key = new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32));
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.MapInboundClaims = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidIssuer = "payment-tests", ValidAudience = "payment-tests", IssuerSigningKey = key,
                RoleClaimType = "role", NameClaimType = "sub"
            };
        });
        builder.Services.AddAuthorization();
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        if (role.Length > 0)
        {
            var token = new JwtSecurityToken("payment-tests", "payment-tests",
                [new Claim("sub", actor), new Claim("role", role), new Claim("token_type", "access")],
                expires: DateTime.UtcNow.AddMinutes(2),
                signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
            client.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        }
        return await client.PostAsJsonAsync($"/api/v1/orders/{order}/pay",
            body ?? new { paymentMethod = "Cash", operatorId = "SPOOFED" });
    }

    [Theory]
    [InlineData("", true, 401)]
    [InlineData("Student", true, 403)]
    [InlineData("Instructor", true, 403)]
    [InlineData("Admin", false, 403)]
    [InlineData("Staff", false, 403)]
    [InlineData("Admin", true, 204)]
    [InlineData("Staff", true, 204)]
    public async Task Payment_05_09_ShouldUseAuthenticatedActiveOperator(string role, bool active, int expected)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var order = await f.Buy(f.Cart(user, await f.AddPlan()));
        var actor = role.Length == 0 ? "" : await f.Operator(role, active);
        var before = await f.ReadPayment(user, order);
        using var response = await Post(f, order, actor, role);
        Assert.Equal((HttpStatusCode)expected, response.StatusCode);
        if (expected != 204) Assert.Equal(before, await f.ReadPayment(user, order));
        else
        {
            await f.CheckAudit(order, actor, f.Clock.Now());
            Assert.Equal(before.Passes, (await f.ReadPayment(user, order)).Passes);
        }
    }

    [Theory]
    [InlineData("Student", true)]
    [InlineData("Instructor", true)]
    [InlineData("Admin", false)]
    [InlineData("Staff", false)]
    [InlineData("Admin", true)]
    [InlineData("Staff", true)]
    public async Task Payment_05_09_ShouldEnforcePermissionInHandler(string role, bool active)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var order = await f.Buy(f.Cart(user, await f.AddPlan()));
        var actor = await f.Operator(role, active);
        var before = await f.ReadPayment(user, order);
        if (active && role is "Admin" or "Staff")
        {
            await f.Pay(order, actor);
            await f.CheckAudit(order, actor, f.Clock.Now());
        }
        else
        {
            await Assert.ThrowsAsync<ForbiddenException>(() => f.Pay(order, actor));
            Assert.Equal(before, await f.ReadPayment(user, order));
        }
    }

    [Fact]
    public async Task Payment_05_12_ShouldDistinguishDifferentRejectionReasons()
    {
        await using var f = new TicketSqlFixture();
        var actor = await f.Operator();
        using var db = f.Open();
        var reasons = new HashSet<string>();
        foreach (var state in new[] { "Paid", "Cancel", "PartialPaid" })
        {
            var user = await f.AddStudent();
            var order = await f.Buy(f.Cart(user, await f.AddPlan()));
            Assert.Equal(1, await db.ExecuteAsync(
                "UPDATE dbo.orders SET orders_overall_payment_state=@state WHERE orders_id=@order", new { state, order }));
            using var response = await Post(f, order, actor, "Admin");
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("ORDER_PAYMENT_REJECTED", error.GetProperty("code").GetString());
            Assert.True(reasons.Add(error.GetProperty("message").GetString()!), "Different states returned the same message");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Payment_05_02_ShouldNeverPartiallySettleOneOfThreeTickets(bool keepCatalogPrice)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var order = await PaymentSqlTests.Singles(f, user, false, keepCatalogPrice);
        var total = (await f.Issuance(user))[0].Amount;
        var actor = await f.Operator();
        var before = await f.ReadPayment(user, order);
        using var result = await Post(f, order, actor, "Admin", new { paymentMethod = "Cash", amount = total / 3m });
        if (result.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict)
            Assert.Equal(before, await f.ReadPayment(user, order));
        else
        {
            Assert.Equal(HttpStatusCode.NoContent, result.StatusCode);
            await f.CheckAudit(order, actor, f.Clock.Now());
            var after = await f.ReadPayment(user, order);
            Assert.Equal(before.Amounts, after.Amounts);
            Assert.Equal(before.Passes, after.Passes);
            Assert.All(await f.Issuance(user), x => Assert.Equal(total, x.ItemAmount));
        }
    }

    [Theory]
    [InlineData("mixed")]
    [InlineData("paidAt")]
    [InlineData("nullBuyer")]
    [InlineData("missing")]
    [InlineData("quantity")]
    [InlineData("owner")]
    [InlineData("amount")]
    [InlineData("cancel")]
    [InlineData("partial")]
    [InlineData("paid")]
    [InlineData("noItems")]
    [InlineData("cancelItem")]
    public async Task Payment_05_12_ShouldRejectWholeOrderAndLeaveAllRowsUntouched(string defect)
    {
        await using var f = new TicketSqlFixture();
        var user = await f.AddStudent();
        var actor = await f.Operator();
        var order = defect switch
        {
            "mixed" or "cancelItem" => await PaymentSqlTests.Singles(f, user, true, keepCatalogPrice: true),
            "quantity" => await f.Buy(f.Cart(user, "SINGLE", quantity: 3)),
            _ => await f.Buy(f.Cart(user, await f.AddPlan()))
        };
        var row = (await f.Issuance(user))[^1];
        using var db = f.Open();
        var sql = defect switch
        {
            "mixed" => "UPDATE dbo.order_items SET order_items_payment_state='Paid',order_items_paid_at=@at WHERE order_items_sn=@ItemSn",
            "cancelItem" => "UPDATE dbo.order_items SET order_items_payment_state='Cancel' WHERE order_items_sn=@ItemSn",
            "paidAt" => "UPDATE dbo.order_items SET order_items_paid_at=@at WHERE order_items_sn=@ItemSn",
            "nullBuyer" => "UPDATE dbo.orders SET orders_buyer_id=NULL WHERE orders_sn=@OrderSn",
            "missing" => "DELETE dbo.sdt_ticket_pass WHERE pass_sn=@PassSn AND owner_id=@user",
            "quantity" => """
                DELETE dbo.sdt_ticket_pass WHERE pass_sn=@PassSn AND owner_id=@user
                """,
            "owner" => "UPDATE dbo.sdt_ticket_pass SET owner_id=@actor WHERE pass_sn=@PassSn AND owner_id=@user",
            "amount" => "UPDATE dbo.orders SET orders_actual_amount=99 WHERE orders_sn=@OrderSn",
            "cancel" => "UPDATE dbo.orders SET orders_overall_payment_state='Cancel' WHERE orders_sn=@OrderSn",
            "partial" => "UPDATE dbo.orders SET orders_overall_payment_state='PartialPaid' WHERE orders_sn=@OrderSn",
            "paid" => """
                UPDATE dbo.orders SET orders_overall_payment_state='Paid' WHERE orders_sn=@OrderSn;
                UPDATE dbo.order_items SET order_items_payment_state='Paid',order_items_paid_at=@at WHERE order_items_sn=@ItemSn;
                """,
            "noItems" => """
                DELETE dbo.sdt_ticket_pass WHERE pass_sn=@PassSn AND owner_id=@user;
                DELETE dbo.order_items WHERE order_items_sn=@ItemSn AND orders_sn=@OrderSn;
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        var keys = new { row.OrderSn, row.ItemSn, row.PassSn, user, actor, at = f.Clock.Now(), f.Marker };
        try
        {
            Assert.Equal(defect is "noItems" or "paid" ? 2 : 1, await db.ExecuteAsync(sql, keys));
            var before = await f.ReadPayment(user, order);
            using var response = await Post(f, order, actor, "Admin");
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("ORDER_PAYMENT_REJECTED", error.GetProperty("code").GetString());
            Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("message").GetString()));
            Assert.Equal(before, await f.ReadPayment(user, order));
        }
        finally
        {
            if (defect == "nullBuyer")
                Assert.Equal(1, await db.ExecuteAsync("""
                    UPDATE dbo.orders SET orders_buyer_id=@user
                    WHERE orders_sn=@OrderSn AND orders_buyer_id IS NULL AND orders_buyer_name=@Marker
                    """, keys));
            if (defect == "owner")
                await db.ExecuteAsync("UPDATE dbo.sdt_ticket_pass SET owner_id=@user WHERE pass_sn=@PassSn AND owner_id=@actor", keys);
        }
    }
}
