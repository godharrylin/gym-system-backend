using gym_system.Application.ClassAttendanceProcessing;
using gym_system.Infrastructures.ClassAttendanceProcessing;

namespace gym_system.Api.ClassAttendanceProcessing;

public sealed class ClassProcessingBackgroundService(IServiceScopeFactory scopes,
    ClassProcessingSettings settings, ILogger<ClassProcessingBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.Enabled) return;
        settings.Validate();
        var consecutiveFailures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<ClassProcessingWorker>().RunOnceAsync(stoppingToken);
                consecutiveFailures = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                consecutiveFailures = Math.Min(consecutiveFailures + 1, 5);
                logger.LogError(error, "Class processing tick failed; persisted work remains recoverable. ConsecutiveFailures={ConsecutiveFailures}", consecutiveFailures);
            }
            var delaySeconds = consecutiveFailures == 0 ? settings.PollIntervalSeconds
                : Math.Min(60, settings.PollIntervalSeconds * (1 << consecutiveFailures));
            try { await Task.Delay(TimeSpan.FromSeconds(delaySeconds), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
