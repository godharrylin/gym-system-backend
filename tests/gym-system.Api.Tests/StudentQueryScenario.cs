using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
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

internal sealed class StudentQueryScenario(FixedTaipeiClock clock, bool memory = false)
    : WebApplicationFactory<StudentsController>
{
    private readonly SymmetricSecurityKey key = new(RandomNumberGenerator.GetBytes(32));
    internal const string Students = "/api/v1/students";
    internal static string Detail(string id) => $"{Students}/{id}/ticket-passes";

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
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                options.TokenValidationParameters.ValidIssuer = "student-query";
                options.TokenValidationParameters.ValidAudience = "student-query";
                options.TokenValidationParameters.IssuerSigningKey = key;
            });
        });
    }

    internal HttpClient Client(string? actor, string role = "Admin")
    {
        Server.PreserveExecutionContext = true;
        var client = CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false
        });
        if (actor is null) return client;
        var claims = new List<Claim> { new("token_type", "access"), new("role", role) };
        if (actor.Length > 0) claims.Add(new("sub", actor));
        var token = new JwtSecurityToken("student-query", "student-query", claims,
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        return client;
    }
}

internal static class StudentQueryChecks
{
    internal static async Task<JsonElement> ReadQuery(this HttpClient client, string url, int status = 200)
    {
        using var response = await client.GetAsync(url);
        Assert.Equal(status, (int)response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    internal static Task<JsonElement> Account(this HttpClient client, string id) =>
        client.ReadQuery(StudentQueryScenario.Detail(id));

    internal static Task<JsonElement> StudentsPage(this HttpClient client, string keyword,
        string filters = "PaymentStates=UnPaid") =>
        client.ReadQuery($"{StudentQueryScenario.Students}?Keyword={Uri.EscapeDataString(keyword)}&{filters}");

    internal static JsonElement Field(this JsonElement row, string name)
    {
        Assert.True(row.TryGetProperty(name, out var value), $"Missing JSON field: {name}");
        return value;
    }

    internal static JsonElement[] Rows(this JsonElement row, string name = "items")
    {
        var value = row.Field(name);
        Assert.Equal(JsonValueKind.Array, value.ValueKind);
        return value.EnumerateArray().ToArray();
    }

    internal static JsonElement OnlyStudent(this JsonElement page, string id)
    {
        Assert.Equal(1, page.Field("totalCount").GetInt32());
        var item = Assert.Single(page.Rows());
        Assert.Equal(id, item.Field("id").GetString());
        return item;
    }

    internal static JsonElement OrderRow(this JsonElement account, string orderId) =>
        Assert.Single(account.Rows("orders"), row => row.Field("orderId").GetString() == orderId);

    internal static JsonElement PassRow(this JsonElement account, string passId) =>
        Assert.Single(account.Rows("ticketPasses"), row => row.Field("passId").GetString() == passId);
}
