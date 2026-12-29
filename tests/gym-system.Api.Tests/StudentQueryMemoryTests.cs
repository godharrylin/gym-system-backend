using System.Text.Json;
using gym_system.Application.MembersUseCase.Queries.GetStudentMemberList;
using gym_system.Application.TicketsUseCase.Queries;
using gym_system.Domain.Repositories;
using gym_system.Infrastructures;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace gym_system.Api.Tests;

[Collection("Ticket SQL")]
public sealed class StudentQueryMemoryTests
{
    [Theory]
    [InlineData(nameof(IStudentMemberListQueryService), "InMemoryStudentMemberListQueryService")]
    [InlineData("IStudentTicketAccountQueryService", "InMemoryStudentTicketAccountQueryService")]
    [InlineData(nameof(IStudentTicketPassQueryService), "InMemoryStudentTicketPassQueryService")]
    public void Memory_07_24_ShouldResolveWithoutSql(string contract, string implementation)
    {
        var services = new ServiceCollection().AddInfrastructureInMemory();
        var registration = services.LastOrDefault(d => d.ServiceType.Name == contract);
        Assert.True(registration != null, $"Missing registration: {contract}");
        Assert.Equal(implementation, registration.ImplementationType?.Name);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var service = scope.ServiceProvider.GetService(registration.ServiceType);
        Assert.NotNull(service);
        Assert.Equal(implementation, service.GetType().Name);
    }

    [Fact]
    public async Task Memory_07_24_ShouldMatchSqlForUnpaidThenPaid()
    {
        var services = new ServiceCollection().AddInfrastructureInMemory();
        Assert.Contains(services, d => d.ImplementationType?.Name == "InMemoryStudentTicketAccountQueryService");
        await using var f = new TicketSqlFixture();
        await using var sql = new StudentQueryScenario(f.Clock);
        await using var memory = new StudentQueryScenario(f.Clock, memory: true);
        using var scope = memory.Services.CreateScope();
        var (order, actor) = await PaymentMemoryTests.Seed(scope.ServiceProvider);
        using var memClient = memory.Client(actor);
        var admin = await f.Operator();
        using var sqlClient = sql.Client(admin);
        var user = await f.AddStudent();
        var id = await f.Buy(f.Cart(user, await f.AddPlan(price: order.ActualAmount)));

        static async Task<string> Shape(HttpClient client, string student, string keyword)
        {
            var account = await client.Account(student);
            var page = await client.StudentsPage(keyword);
            var ticket = Assert.Single(account.Rows("ticketPasses"));
            var summary = Assert.Single(account.Rows("orders"));
            return JsonSerializer.Serialize(new
            {
                count = page.Field("totalCount"), state = ticket.Field("validStatus"),
                payment = ticket.Field("paymentStatus"), cancel = ticket.Field("canCancel"),
                amount = account.Field("totalOutstandingAmount"), canPay = summary.Field("canPay"),
                cancelOrder = summary.Field("canCancelOrder"), tickets = summary.Field("ticketCount")
            });
        }

        async Task Compare() => Assert.Equal(await Shape(sqlClient, user, f.Marker),
            await Shape(memClient, order.BuyerId, "0900000000"));
        await Compare();
        await f.Pay(id, admin);
        using var paid = await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(memClient,
            $"/api/v1/orders/{order.Id}/pay", new { paymentMethod = "Cash" });
        Assert.Equal(204, (int)paid.StatusCode);
        await Compare();
    }
}
