using SmtpRelay.Config;

namespace SmtpRelay;

public class Worker(ILogger<Worker> logger, IHostApplicationLifetime lifetime) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var path = ConfigLoader.DefaultPath;
        RelayConfig config;
        try
        {
            config = ConfigLoader.Load(path);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Cannot load {Path}. Stopping.", path);
            Environment.ExitCode = 2;
            lifetime.StopApplication();
            return;
        }

        var result = ConfigValidator.Validate(config);
        foreach (var e in result.Errors) logger.LogError("Config error: {Problem}", e);
        foreach (var p in result.Placeholders) logger.LogError("Config placeholder: {Problem}", p);
        if (!result.IsValid)
        {
            logger.LogError("{Path} has errors or placeholder values; listeners are NOT started. Edit the file and restart.", path);
            Environment.ExitCode = 2;
            lifetime.StopApplication();
            return;
        }

        // TODO: start SMTP listeners.
        logger.LogInformation("Config OK ({Path}); listeners not implemented yet.", path);
        await Task.Delay(Timeout.Infinite, stoppingToken);
    }
}
