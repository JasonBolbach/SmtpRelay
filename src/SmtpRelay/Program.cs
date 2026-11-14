using Microsoft.Extensions.Hosting.WindowsServices;
using SmtpRelay;
using SmtpRelay.Cli;
using SmtpRelay.Config;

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

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = "SmtpRelay");
builder.Services.AddHostedService<Worker>();

builder.Build().Run();
return Environment.ExitCode;
