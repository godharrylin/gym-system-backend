using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Xunit;

namespace gym_system.Api.Tests;

[Collection("Ticket SQL")]
public sealed class TicketPurchaseAuthorizationHttpTests
{
    internal static Task<HttpResponseMessage> Purchase(HttpClient client, string user, string plan) =>
        client.PostAsJsonAsync("/api/v1/orders", new
        {
            buyerId = user, paymentStatus = "UNPAID", paymentMethod = "Cash", operatorId = "SPOOFED",
            ticketPurchase = new { ticketPlanKindCode = plan, beneficiaryStudentIds = new[] { user }, quantity = 1 }
        });

    public static IEnumerable<object[]> Cases()
    {
        foreach (var method in new[] { "GET", "POST" })
        foreach (var scenario in new[] { "anonymous", "refresh", "Staff", "Student", "Instructor",
                     "revoked", "inactive", "no-sub", "unknown", "Admin" })
            yield return [method, scenario, scenario switch
            {
                "anonymous" or "refresh" => 401, "Admin" => 200, _ => 403
            }];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Purchase_09_13_08_17_ShouldRequireActiveAdmin(string method, string scenario, int expected)
    {
        await using var f = new TicketSqlFixture();
        var student = await f.AddStudent();
        var plan = await f.AddPlan();
        var role = scenario switch
        {
            "anonymous" => null, "Staff" or "Student" or "Instructor" => scenario, _ => "Admin"
        };
        var actor = scenario switch
        {
            "anonymous" or "no-sub" => null,
            "unknown" => Guid.NewGuid().ToString("N"),
            _ => await f.Operator(role!, scenario != "inactive")
        };
        using var db = f.Open();
        if (scenario == "revoked")
            Assert.Equal(1, await db.ExecuteAsync(
                "UPDATE dbo.user_role SET user_role_is_active=0 WHERE usr_id=@actor", new { actor }));

        Task<string> Snapshot() => db.QuerySingleAsync<string>("""
            SELECT (SELECT s.* FROM dbo.sdt_profile s WHERE s.usr_id=@student FOR JSON PATH, INCLUDE_NULL_VALUES)
            """, new { student });
        var snapshot = await Snapshot();
        await using var host = new CancellationHost(f.Clock);
        using var client = host.Client(actor, role, scenario == "refresh" ? "refresh" : "access");
        using var trace = new PaymentLockSqlTests.PaymentTrace();
        using var response = method == "POST" ? await Purchase(client, student, plan)
            : await client.GetAsync($"/api/v1/students/{student}/ticket-plans/purchasable");
        var commands = trace.Commands.ToArray();
        var rows = await f.Issuance(student);
        Assert.True((int)response.StatusCode == expected,
            $"{method} {scenario}: expected {expected}, got {(int)response.StatusCode}, issued rows={rows.Length}");
        if (expected != 200 || method == "GET")
        {
            Assert.Empty(rows);
            Assert.Equal(snapshot, await Snapshot());
            Assert.DoesNotContain(commands, c => c.Sql.Contains("updlock") || c.Sql.Contains("holdlock")
                || System.Text.RegularExpressions.Regex.IsMatch(c.Sql, @"\b(insert|update|delete|merge)\b"));
        }
        if (expected != 200) return;
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (method == "POST")
            Assert.Equal(Assert.Single(rows).OrderId, json.RootElement.GetProperty("orderId").GetString());
        else
        {
            Assert.NotEmpty(commands);
            Assert.Contains(json.RootElement.GetProperty("ticketPlans").EnumerateArray(),
                item => item.GetProperty("id").GetString() == plan);
        }
    }
}
