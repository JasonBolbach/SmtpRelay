using System.Text.Json;
using SmtpRelay.Config;

namespace SmtpRelay.Cli;

public static class CommandLine
{
    public const string Usage = """
        SmtpRelay - local SMTP relay that forwards mail to an upstream provider.

        Usage: SmtpRelay [switch]

          (no switch)         Run in the foreground as a console app (Ctrl+C stops).
          --validate-config   Load and validate relay.json. Exit 0 = OK, 1 = problems.
          --help              Show this help.

        Not implemented yet: --install --uninstall --start --stop --status
                             --regen-cert --test-upstream
        """;

    public static int Run(string[] args)
    {
        switch (args[0].ToLowerInvariant())
        {
            case "--help":
                Console.WriteLine(Usage);
                return 0;
            case "--validate-config":
                return ValidateConfig();
            default:
                Console.Error.WriteLine($"Unknown or unsupported switch: {args[0]}\n");
                Console.Error.WriteLine(Usage);
                return 1;
        }
    }

    private static int ValidateConfig()
    {
        var path = ConfigLoader.DefaultPath;
        Console.WriteLine($"Config file: {path}");
        if (!File.Exists(path))
        {
            Console.Error.WriteLine("ERROR: file does not exist. Run the exe with no arguments to create a default.");
            return 1;
        }

        RelayConfig config;
        try { config = ConfigLoader.Load(path); }
        catch (JsonException ex)
        {
            Console.Error.WriteLine($"ERROR: relay.json is not valid JSON: {ex.Message}");
            return 1;
        }

        var result = ConfigValidator.Validate(config);
        foreach (var e in result.Errors) Console.Error.WriteLine($"ERROR:       {e}");
        foreach (var p in result.Placeholders) Console.Error.WriteLine($"PLACEHOLDER: {p}");
        if (result.IsValid) Console.WriteLine("Config is valid.");
        return result.IsValid ? 0 : 1;
    }
}
