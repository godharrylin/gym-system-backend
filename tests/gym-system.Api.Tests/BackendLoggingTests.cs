using System.Text.Json;
using gym_system.Application.ClassAttendanceProcessing;
using gym_system.Api.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace gym_system.Api.Tests;

public sealed class BackendLoggingTests : IDisposable
{
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("GymBackendLogs-");
    private readonly StringWriter console = new();

    private void Run(Action<ILogger> write, string category = "Example.Api")
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration["BackendLogging:Directory"] = temp.FullName;
        builder.Logging.AddBackendLogging(builder.Environment, builder.Configuration, console);
        using var host = builder.Build();
        write(host.Services.GetRequiredService<ILoggerFactory>().CreateLogger(category));
    }

    [Fact]
    public void WritesErrorsOnceToBothOutputsAndDrainsAtShutdown()
    {
        Run(log =>
        {
            log.LogInformation("Normal request");
            log.LogWarning("Ordinary warning");
            log.LogError(new InvalidOperationException("失敗\n第二行"), "Work failed. JobSn={JobSn} ItemSn={ItemSn}", 31, 224);
            log.LogCritical("Critical failure");
        });

        var text = console.ToString();
        Assert.Contains("Normal request", text);
        Assert.Contains("Ordinary warning", text);
        Assert.Equal(2, text.Split("Work failed.").Length);
        Assert.Equal(2, text.Split("Critical failure").Length);
        var file = Assert.Single(temp.GetFiles("*.log", SearchOption.AllDirectories));
        Assert.Equal("errorLog_001.log", file.Name);
        var lines = File.ReadAllLines(file.FullName);
        Assert.Equal(2, lines.Length);
        var error = JsonSerializer.Deserialize<JsonElement>(lines[0]);
        Assert.Equal("Error", error.GetProperty("Level").GetString());
        Assert.Equal(31, error.GetProperty("JobSn").GetInt32());
        Assert.Equal(224, error.GetProperty("ItemSn").GetInt32());
        Assert.Equal("失敗\n第二行", error.GetProperty("ExceptionMessage").GetString());
        var time = error.GetProperty("Timestamp").GetDateTimeOffset();
        Assert.Equal(TimeSpan.FromHours(8), time.Offset);
        Assert.Equal(time.ToString("yyyy-MM-dd"), file.Directory!.Name);
        Assert.Equal("Fatal", JsonSerializer.Deserialize<JsonElement>(lines[1]).GetProperty("Level").GetString());
    }

    [Fact]
    public void PersistsSelectedSchedulerEventsAtWarningAndInformationLevels()
    {
        Run(log =>
        {
            var id = new EventId(ClassProcessingCoordinator.DiagnosticEventId, "ClassProcessing");
            log.LogWarning(id, "{EventType} {ItemSn} {BlockedByItemSn}", "ClassWorkBlocked", 337, 270);
            log.LogInformation(id, "{EventType} {ItemSn}", "ClassWorkUnblocked", 337);
            log.LogWarning("Ordinary scheduler warning");
        }, typeof(ClassProcessingCoordinator).FullName!);
        var file = Assert.Single(temp.GetFiles("*.log", SearchOption.AllDirectories));
        var lines = File.ReadAllLines(file.FullName).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        Assert.Equal(2, lines.Length);
        Assert.Equal(270, lines[0].GetProperty("BlockedByItemSn").GetInt32());
        Assert.Equal("ClassWorkUnblocked", lines[1].GetProperty("EventType").GetString());
        Assert.Contains("Ordinary scheduler warning", console.ToString());
    }

    [Fact]
    public void RedactsArgumentsAndExceptionDetailsInBothOutputs()
    {
        Run(log =>
        {
            log.LogError(new Exception("Server=private-db;Password=private-pwd"), "Failed {AccessToken} {Phone}",
                "private-token", "0912345678");
            log.LogError("Lookup failed for {Value}", "0912345678");
        });
        var file = Assert.Single(temp.GetFiles("*.log", SearchOption.AllDirectories));
        var output = console.ToString() + File.ReadAllText(file.FullName);
        Assert.DoesNotContain("private-", output);
        Assert.DoesNotContain("0912345678", output);
    }

    public void Dispose()
    {
        console.Dispose();
        temp.Delete(recursive: true);
    }
}
