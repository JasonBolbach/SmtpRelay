using Microsoft.Extensions.Hosting.WindowsServices;
using SmtpRelay;
using SmtpRelay.Cli;
using SmtpRelay.Config;
using SmtpRelay.Logging;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]

// Admin switches run and exit; they never start the host.
if (args.Length > 0 && args[0].StartsWith("--", StringComparison.Ordinal))
{
    return CommandLine.Run(args);
}

var configPath = ConfigLoader.DefaultPath;
var isService = WindowsServiceHelpers.IsWindowsService();

if (!File.Exists(configPath))
{
    ConfigLoader.WriteDefault(configPath);
    if (!isService)
    {
        Console.WriteLine($"No config file was found, so a default one was written to:\n  {configPath}");
        Console.WriteLine("Edit it with your upstream settings, then run again.");
        return 2;
    }
    // As a service: fall through so the host can log the error and stop (see Worker).
}

// Logging settings come from relay.json; fall back to defaults if it can't be read
// (the Worker reports the actual problem).
var logging = new LoggingConfig();
try { logging = ConfigLoader.Load(configPath).Logging; } catch (Exception) { }

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = "SmtpRelay");
builder.Logging.ClearProviders(); // also drops the Windows Event Log provider (not used)
// Ignore appsettings/environment log filters: relay.json (Logging.Level) is the only source of truth.
builder.Services.Configure<LoggerFilterOptions>(o => o.Rules.Clear());
builder.Logging.SetMinimumLevel(LogLevel.Trace); // per-provider levels below do the filtering
builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information);
if (!isService)
{
    builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
    builder.Logging.AddFilter<Microsoft.Extensions.Logging.Console.ConsoleLoggerProvider>(null, LogLevel.Information);
}
builder.Logging.AddProvider(new FileLoggerProvider(
    new FileLogWriter(logging.Path, logging.RetentionDays),
    FileLoggerProvider.ParseLevel(logging.Level)));
builder.Services.AddHostedService<Worker>();

builder.Build().Run();
return Environment.ExitCode;
