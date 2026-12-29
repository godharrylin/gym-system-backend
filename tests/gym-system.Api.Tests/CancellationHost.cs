using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using gym_system.Api.Controllers;
using gym_system.Domain.Repositories;
using gym_system.Infrastructures;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace gym_system.Api.Tests;

// Public API assembly marker: the top-level Program is internal.
internal sealed class CancellationHost(FixedTaipeiClock clock, bool memory = false)
    : WebApplicationFactory<OrdersController>
{
    private readonly SymmetricSecurityKey key = new(RandomNumberGenerator.GetBytes(32));
    public PaymentHooks Hooks { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("Jwt:SecretKey", Convert.ToBase64String(key.Key));
        builder.UseSetting("ConnectionStrings:DefaultConnection", memory ? "" :
            Environment.GetEnvironmentVariable("TEST_DB_CONNECTION") ?? throw new InvalidOperationException());
        builder.ConfigureLogging(log => log.ClearProviders());
        builder.ConfigureServices(services =>
        {
            foreach (var worker in services.Where(s => s.ServiceType == typeof(IHostedService)
                && s.ImplementationType?.Name == "ClassProcessingBackgroundService").ToArray())
                services.Remove(worker);
            if (memory) services.AddInfrastructureInMemory();
            services.AddSingleton<IClock>(clock);
            Hooks.Register(services);
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
            {
                o.TokenValidationParameters.ValidIssuer = "cancel-tests";
                o.TokenValidationParameters.ValidAudience = "cancel-tests";
                o.TokenValidationParameters.IssuerSigningKey = key;
            });
        });
    }

    public HttpClient Client(string? actor, string? role = null, string tokenType = "access")
    {
        Server.PreserveExecutionContext = true;
        var client = CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false
        });
        client.Timeout = TimeSpan.FromSeconds(25);
        if (actor != null || role != null)
        {
            var claims = new List<Claim> { new("token_type", tokenType) };
            if (actor != null) claims.Add(new("sub", actor));
            if (role != null) claims.Add(new("role", role));
            var jwt = new JwtSecurityToken("cancel-tests", "cancel-tests",
                claims,
                expires: DateTime.UtcNow.AddMinutes(5),
                signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
            client.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(jwt));
        }
        return client;
    }
}

internal static class CancellationChecks
{
    public static Task<HttpResponseMessage> Cancel(this HttpClient client, string id, object? body = null) =>
        client.PostAsJsonAsync($"/api/v1/orders/{id}/cancel", body ?? new { reason = "  櫃台誤購  " });

    public static async Task Code(this HttpResponseMessage response, int status, string code,
        string? reason = null, string? related = null)
    {
        Assert.Equal(status, (int)response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.False(string.IsNullOrWhiteSpace(text), $"Expected {code} JSON, got empty HTTP {status}");
        using var json = JsonDocument.Parse(text);
        var root = json.RootElement;
        Assert.Equal(code, root.GetProperty("code").GetString());
        if (reason is null) return;
        Assert.Equal(reason, root.GetProperty("reasonCode").GetString());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("message").GetString()));
        if (related != null)
            Assert.Contains(related, root.GetProperty("relatedPassIds").EnumerateArray().Select(x => x.GetString()));
    }

    public static Task Conflict(this HttpResponseMessage response, string reason, string? related = null) =>
        response.Code(409, "ORDER_CANCELLATION_REJECTED", reason, related);

    public static async Task<int> AuditCount(this TicketSqlFixture f, string order)
    {
        using var db = f.Open();
        return await db.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM dbo.order_audit_logs a JOIN dbo.orders o ON a.orders_sn=CONVERT(nvarchar(50),o.orders_sn)
            WHERE o.orders_id=@order
            """, new { order });
    }

    public static async Task Reject(this TicketSqlFixture f, HttpClient client, string user, string order,
        string reason, string? related = null, object? body = null)
    {
        var before = await f.ReadPayment(user, order);
        using var response = await client.Cancel(order, body);
        await response.Conflict(reason, related);
        Assert.Equal(before, await f.ReadPayment(user, order));
        Assert.Equal(0, await f.AuditCount(order));
    }
}
