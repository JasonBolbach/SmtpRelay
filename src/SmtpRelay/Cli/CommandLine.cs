using System.Security.Cryptography;
using System.Text.Json;
using SmtpRelay.Certificates;
using SmtpRelay.Config;

namespace SmtpRelay.Cli;

public static class CommandLine
{
    public const string Usage = """
        SmtpRelay - local SMTP relay that forwards mail to an upstream provider.

        Usage: SmtpRelay [switch]

          (no switch)         Run in the foreground as a console app (Ctrl+C stops).
          --validate-config   Load and validate relay.json. Exit 0 = OK, 1 = problems.
          --install           Install as a Windows service (auto start, delayed), restart on failure,
                              and add a firewall rule for the enabled ports. Needs admin.
          --uninstall         Stop and remove the service and the firewall rule. Needs admin.
          --start / --stop    Start or stop the service. Needs admin.
          --status            Show whether the service is installed and running.
          --regen-cert [--hosts a,b] [--ips x,y] [--years N] [--trust]
                              Generate a new self-signed certificate and write it into relay.json.
                              --trust also imports it into LocalMachine\Root (needs admin).
          --test-upstream [--to addr] [--subject text]
                              Send one test message upstream with verbose diagnostics. Opens no ports,
                              needs no admin, works whether the service is running or not.
                              Exit 0 = sent, 1 = failed, 2 = config missing or invalid.
          --help              Show this help.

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
            case "--install": return ServiceInstaller.Install();
            case "--uninstall": return ServiceInstaller.Uninstall();
            case "--start": return ServiceInstaller.Start();
            case "--stop": return ServiceInstaller.Stop();
            case "--status": return ServiceInstaller.Status();
            case "--test-upstream":
            {
                var o = new Options(args.Skip(1).ToArray());
                return TestUpstream.RunAsync(ConfigLoader.DefaultPath, o.Value("--to"), o.Value("--subject")).GetAwaiter().GetResult();
            }
            case "--regen-cert":
                return RegenCert(new Options(args.Skip(1).ToArray()));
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

    private static int RegenCert(Options o)
    {
        var path = ConfigLoader.DefaultPath;
        if (!File.Exists(path))
        {
            Console.Error.WriteLine($"ERROR: {path} does not exist. Run the exe with no arguments to create it first.");
            return 2;
        }

        var years = 10;
        if (o.Value("--years") is { } y && (!int.TryParse(y, out years) || years < 1 || years > 50))
        {
            Console.Error.WriteLine("ERROR: --years must be a whole number from 1 to 50.");
            return 1;
        }

        var hosts = o.List("--hosts");
        if (hosts.Count == 0) hosts = CertificateGenerator.DefaultHosts();
        var cert = CertificateGenerator.Generate(hosts, o.List("--ips"), years);

        try { CertificateService.WriteToConfigFile(path, cert); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Console.Error.WriteLine($"ERROR: could not update {path}: {ex.Message}");
            return 1;
        }

        Console.WriteLine($"Certificate written to {path}");
        Console.WriteLine($"  Thumbprint: {cert.Thumbprint}");
        Console.WriteLine($"  Expires:    {cert.Expires}");
        Console.WriteLine($"  Names:      {string.Join(", ", cert.Hosts.Concat(cert.Ips))}");

        if (o.Has("--trust"))
        {
            try
            {
                var removed = CertificateService.TrustCertificate(cert.Certificate);
                Console.WriteLine("  Trusted:    imported into LocalMachine\\Root" +
                                  (removed > 0 ? $" ({removed} older SmtpRelay certificate(s) removed)" : ""));
            }
            catch (Exception ex) when (ex is CryptographicException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"ERROR: could not import into LocalMachine\\Root (run from an elevated prompt): {ex.Message}");
                return 1;
            }
        }
        else
        {
            Console.WriteLine("  Not trusted yet. Windows apps such as QuickBooks need: SmtpRelay.exe --regen-cert --trust (as admin).");
        }
        Console.WriteLine("A running service picks up the new certificate automatically.");
        return 0;
    }

    /// <summary>Tiny parser for "--name value" and "--flag" arguments.</summary>
    public sealed class Options(string[] args)
    {
        public bool Has(string name) => args.Contains(name, StringComparer.OrdinalIgnoreCase);

        public string? Value(string name)
        {
            var i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[i + 1] : null;
        }

        public List<string> List(string name) =>
            (Value(name) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }
}
