using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using gym_system.Api.Controllers;
using gym_system.Application.DevicesUseCase;
using gym_system.Application.GymAccessUseCase;
using gym_system.Domain.Entities.Devices;
using gym_system.Domain.Entities.Members;
using gym_system.Domain.Enums;
using gym_system.Domain.Repositories;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace gym_system.Api.Tests;

public sealed class ManualPassageHttpTests
{
    [Fact]
    public async Task OnlyAdminCanDispatchWithoutDeviceCookieAndOperatorCannotBeSpoofed()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddControllers().AddApplicationPart(typeof(StudentManualPassagesController).Assembly);
        builder.Services.AddCors();
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuthentication>("Test", _ => { });
        builder.Services.AddAuthorization();
        var records = new Records();
        var hardware = new Commands();
        builder.Services.AddSingleton(new GatePassageService(new Eligibility(), new NoDevices(), records, new Profiles(),
            new Work(), new Clock(), hardware, new TurnstileSettings(), new DeviceTestCommandGate(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<GatePassageService>.Instance));
        await using var app = builder.Build();
        app.UseRouting(); app.UseCors(); app.UseAuthentication(); app.UseAuthorization(); app.MapControllers();
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var path = "/api/v1/students/U1/manual-passages";
            var requestId = Guid.NewGuid();
            var body = new { requestId, direction = "Exit", operatorId = "SPOOFED" };
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(path, body)).StatusCode);
            foreach (var role in new[] { "Student", "Staff", "Device" })
            {
                client.DefaultRequestHeaders.Remove("X-Test-Role");
                client.DefaultRequestHeaders.Add("X-Test-Role", role);
                Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(path, body)).StatusCode);
            }
            Assert.Equal(0, hardware.Calls);
            client.DefaultRequestHeaders.Remove("X-Test-Role");
            client.DefaultRequestHeaders.Add("X-Test-Role", "Admin");
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path, new { requestId, direction = "" })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path, new { requestId = Guid.Empty, direction = "Exit" })).StatusCode);
            using var response = await client.PostAsJsonAsync(path, body); // No reason or device cookie.
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("REAL_ADMIN", records.Row!.OperatorId);
            Assert.Equal("ManualGate", records.Row.OperationKind);
            Assert.Equal("U1", records.Row.UserId);
            Assert.Null(records.Row.DeviceSessionId);
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(path, body)).StatusCode);
            Assert.Equal(1, hardware.Calls);
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(path, new { requestId, direction = "Entry" })).StatusCode);
            Assert.Equal(1, hardware.Calls);
        }
        finally { await app.StopAsync(); }
    }

    private sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var role = Request.Headers["X-Test-Role"].ToString();
            return Task.FromResult(string.IsNullOrWhiteSpace(role) ? AuthenticateResult.NoResult()
                : AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(
                    new[] { new Claim("sub", "REAL_ADMIN"), new Claim(ClaimTypes.Role, role) }, "Test")), "Test")));
        }
    }

    private sealed class Eligibility : IGymAccessEligibilityService
    {
        private static GymAccessEligibilityResult Result() => new() { BasicEligibilityPassed = true,
            Code = "OK", Message = "OK", UserId = "U1", EvaluatedAt = new Clock().Now(),
            IdentityKind = GymAccessIdentityKind.IdentifiedUser, ActiveRoles = [UserRoleCode.Student] };
        public Task<GymAccessEligibilityResult> CheckExitByIdAsync(string id, CancellationToken ct = default) => Task.FromResult(Result());
        public Task<GymAccessEligibilityResult> IdentifyEntryByIdAsync(string id, CancellationToken ct = default) => Task.FromResult(Result());
        public Task<GymAccessEligibilityResult> IdentifyEntryAsync(string? phone, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GymAccessEligibilityResult> CheckEntryAsync(string? phone, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GymAccessEligibilityResult> CheckExitAsync(string? phone, CancellationToken ct = default) => throw new NotSupportedException();
    }
    private sealed class Records : IGatePassageRepository
    {
        public GatePassageRecord? Row;
        public Task<GatePassageRecord?> FindByRequestIdAsync(Guid id, CancellationToken ct) => Task.FromResult(Row?.RequestId == id ? Row : null);
        public Task<bool> TryCreateManualAsync(Guid id, string user, string admin, GateDirection direction,
            string identity, string roles, DateTime at, CancellationToken ct)
        { Row = new(id, null, null, direction, "Requested", "REQUESTED", user, identity, false, at, null, false, "ManualGate", admin); return Task.FromResult(true); }
        public Task<bool> TryCreateAsync(Guid id, GateDeviceAuthorization device, string? user, string identity,
            string roles, DateTime at, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> CompleteAsync(Guid id, string outcome, string code, bool success, bool simulated,
            bool affects, DateTime at, string? remark, CancellationToken ct)
        { Row = Row! with { Outcome = outcome, ResultCode = code, AffectsPresence = affects }; return Task.FromResult(true); }
    }
    private sealed class Commands : ITurnstileCommandClient
    {
        public int Calls;
        public Task<TurnstileCommandResult> OpenDoorAsync(int sn, int door, CancellationToken ct)
        { Calls++; return Task.FromResult(TurnstileCommandResult.Accepted(false)); }
        public Task<TurnstileCommandResult> QueryStatusAsync(int sn, CancellationToken ct) => throw new NotSupportedException();
    }
    private sealed class NoDevices : IGateDeviceRepository
    {
        public Task<GateDeviceAuthorization?> FindAuthorizationAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<GateStation?> FindStationAsync(string code, bool forUpdate, CancellationToken ct) => throw new NotSupportedException();
        public Task ReplaceAsync(GateStation station, Guid id, DateTime now, CancellationToken ct) => throw new NotSupportedException();
        public Task RevokeAsync(GateStation station, string by, DateTime now, CancellationToken ct) => throw new NotSupportedException();
    }
    private sealed class Profiles : IStudentProfileRepository
    {
        public Task AddAsync(StudentProfile profile, CancellationToken ct) => throw new NotSupportedException();
        public Task AddRangeAsync(IReadOnlyList<StudentProfile> profiles, CancellationToken ct) => throw new NotSupportedException();
        public Task<StudentProfile?> FindByUserIdAsync(string user, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> UpdateLastVisitAsync(string user, DateTime at, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> UpdateCurrentTicketAsync(string user, CurrentTicketSnapshot ticket, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> ClearCurrentTicketAsync(string user, DateTime at, CancellationToken ct) => throw new NotSupportedException();
    }
    private sealed class Work : IUnitOfWork
    {
        public Task BeginAsync(CancellationToken ct) => Task.CompletedTask;
        public Task CommitAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RollbackAsync(CancellationToken ct) => Task.CompletedTask;
    }
    private sealed class Clock : IClock
    {
        public DateTime Now() => new(2026, 11, 5, 19, 0, 0);
        public DateOnly Today() => DateOnly.FromDateTime(Now());
    }
}
