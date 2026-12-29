using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Xunit;

namespace gym_system.Api.Tests;

[Collection("Ticket SQL")]
public sealed class TicketPurchaseOperatorSqlTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Purchase_09_14_02_01_02_05_ShouldPersistJwtSubject(bool registration)
    {
        await using var f = new TicketSqlFixture();
        var actor = await f.Operator();
        var plan = await f.AddPlan();
        await using var host = new CancellationHost(f.Clock);
        using var client = host.Client(actor, "Admin");
        using var db = f.Open();
        string user;
        if (registration)
        {
            var phone = f.NewPhone();
            using var response = await client.PostAsJsonAsync("/api/v1/users/register", new
            {
                members = new[] { new { name = f.Marker, phone } },
                ticketPurchase = new { ticketPlanKindId = plan, quantity = 1, paymentStatus = "UnPaid" },
                operatorId = "SPOOFED"
            });
            var created = await db.QuerySingleOrDefaultAsync<string>(
                "SELECT usr_id FROM dbo.users WHERE usr_name=@Marker AND usr_phone=@phone", new { f.Marker, phone });
            if (created != null) f.TrackUser(created);
            Assert.Equal(200, (int)response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            user = Assert.Single(json.RootElement.GetProperty("memberIds").EnumerateArray()).GetString()!;
            Assert.Equal(created, user);
        }
        else
        {
            user = await f.AddStudent();
            using var response = await TicketPurchaseAuthorizationHttpTests.Purchase(client, user, plan);
            Assert.Equal(200, (int)response.StatusCode);
        }

        var row = Assert.Single(await f.Issuance(user));
        var audit = await db.QuerySingleAsync<(string Header, string HeaderUpdate, string Item,
            string ItemUpdate, string Ticket)>("""
            SELECT o.orders_create_pn,o.orders_up_pn,i.order_items_create_pn,i.order_items_up_pn,p.create_pn
            FROM dbo.orders o JOIN dbo.order_items i ON i.orders_sn=o.orders_sn
            JOIN dbo.sdt_ticket_pass p ON p.orders_sn=o.orders_sn AND p.order_items_sn=i.order_items_sn
            WHERE o.orders_id=@OrderId AND o.orders_buyer_id=@user AND p.owner_id=@user
            """, new { row.OrderId, user });
        Assert.Equal(0, await f.AuditCount(row.OrderId));
        Assert.Equal((actor, actor, actor, actor, actor), audit);
    }
}
