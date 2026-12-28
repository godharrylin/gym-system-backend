using Serilog;
using Serilog.Extensions.Logging;

namespace gym_system.Api.Logging;

public static class BackendLogging
{
    public static ILoggingBuilder AddBackendLogging(this ILoggingBuilder builder,
        IHostEnvironment environment, IConfiguration configuration, TextWriter? console = null)
    {
        var root = environment.ContentRootPath;
        var project = Path.GetFullPath(Path.Combine(root, "..", ".."));
        if (File.Exists(Path.Combine(project, "gym-system-backend.slnx")))
            root = project;
        var directory = Path.GetFullPath(configuration["BackendLogging:Directory"] ?? "logs", root);

        // Keep the host's Logging:LogLevel rules. Each host owns and disposes its own provider.
        builder.ClearProviders();
        builder.Services.AddSingleton<ILoggerProvider>(_ =>
        {
            var logger = new LoggerConfiguration()
                .MinimumLevel.Verbose()
                .WriteTo.Sink(new BackendLogSink(directory, environment.EnvironmentName, console ?? Console.Out))
                .CreateLogger();
            return new SerilogLoggerProvider(logger, dispose: true);
        });
        return builder;
    }
}
