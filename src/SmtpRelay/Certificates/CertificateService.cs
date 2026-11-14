using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using SmtpRelay.Config;

namespace SmtpRelay.Certificates;

public enum CertExpiryState { None, Ok, ExpiringSoon, Expired }

public static class CertificateService
{
    public const int WarnDays = 30;

    /// <summary>Writes the certificate fields into relay.json, leaving everything else as it was.</summary>
    public static void WriteToConfigFile(string path, GeneratedCertificate cert)
    {
        var text = File.ReadAllText(path);
        var root = JsonNode.Parse(text, null, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
        }) as JsonObject ?? throw new JsonException("relay.json is not a JSON object.");

        var c = root["Certificate"] as JsonObject ?? new JsonObject();
        c["PfxBase64"] = cert.PfxBase64;
        c["PfxPassword"] = cert.PfxPassword;
        c["Thumbprint"] = cert.Thumbprint;
        c["Expires"] = cert.Expires;
        c["Hosts"] = new JsonArray(cert.Hosts.Select(h => (JsonNode?)JsonValue.Create(h)).ToArray());
        c["Ips"] = new JsonArray(cert.Ips.Select(i => (JsonNode?)JsonValue.Create(i)).ToArray());
        root["Certificate"] = c;

        // Write to a temp file and swap, so a watcher never sees a half-written config.
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, root.ToJsonString(ConfigLoader.JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// Spec section 9: if the Certificate section is empty, generate one with the default names,
    /// save it, and return it (null if nothing needed doing).
    /// </summary>
    public static GeneratedCertificate? EnsureCertificate(string path, RelayConfig config, ILogger logger)
    {
        if (ConfigCertificateFactory.HasCertificate(config.Certificate)) return null;
        // Only worth generating if a TLS listener is enabled.
        if (!config.Listen.StartTls.Enabled && !config.Listen.ImplicitTls.Enabled) return null;

        var cert = CertificateGenerator.Generate(CertificateGenerator.DefaultHosts(), [], 10);
        WriteToConfigFile(path, cert);
        config.Certificate = new CertificateConfig
        {
            PfxBase64 = cert.PfxBase64, PfxPassword = cert.PfxPassword, Thumbprint = cert.Thumbprint,
            Expires = cert.Expires, Hosts = cert.Hosts, Ips = cert.Ips,
        };
        logger.LogWarning("No certificate was configured, so a self-signed one was generated (thumbprint {Thumbprint}, expires {Expires}). " +
                          "Windows apps will not trust it until you run: SmtpRelay.exe --regen-cert --trust", cert.Thumbprint, cert.Expires);
        return cert;
    }

    /// <summary>
    /// Imports the public certificate into LocalMachine\Root (needs admin) and removes older
    /// SmtpRelay certificates from that store. Returns the number of old certificates removed.
    /// </summary>
    public static int TrustCertificate(X509Certificate2 cert)
    {
        using var publicOnly = X509CertificateLoader.LoadCertificate(cert.RawData);
        if (OperatingSystem.IsWindows()) publicOnly.FriendlyName = CertificateGenerator.FriendlyName;

        using var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadWrite);
        var removed = 0;
        foreach (var old in store.Certificates.Where(c => c.FriendlyName == CertificateGenerator.FriendlyName && c.Thumbprint != cert.Thumbprint))
        {
            store.Remove(old);
            removed++;
        }
        store.Add(publicOnly);
        return removed;
    }

    public static (CertExpiryState State, int DaysLeft, string Message) CheckExpiry(CertificateConfig c, DateOnly today)
    {
        if (!DateOnly.TryParse(c.Expires, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return (CertExpiryState.None, 0, "No certificate expiry date recorded.");
        var left = date.DayNumber - today.DayNumber;
        if (left < 0) return (CertExpiryState.Expired, left, $"The TLS certificate EXPIRED on {date:yyyy-MM-dd}. Run --regen-cert --trust.");
        if (left <= WarnDays) return (CertExpiryState.ExpiringSoon, left, $"The TLS certificate expires in {left} day(s) on {date:yyyy-MM-dd}. Run --regen-cert --trust.");
        return (CertExpiryState.Ok, left, $"TLS certificate expires on {date:yyyy-MM-dd}.");
    }
}
