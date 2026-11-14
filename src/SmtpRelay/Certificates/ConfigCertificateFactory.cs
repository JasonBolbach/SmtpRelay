using System.Security.Cryptography.X509Certificates;
using SmtpRelay.Config;
using SmtpServer;

namespace SmtpRelay.Certificates;

/// <summary>
/// Serves the PFX from relay.json. Asked per session, so a new certificate written to the config
/// is used by the next connection without restarting listeners.
/// </summary>
public sealed class ConfigCertificateFactory(ConfigHolder config) : ICertificateFactory
{
    private string? _cachedKey;
    private X509Certificate2? _cached;
    private readonly object _lock = new();

    public static bool HasCertificate(CertificateConfig c) => !string.IsNullOrWhiteSpace(c.PfxBase64);

    public X509Certificate GetServerCertificate(ISessionContext context) => Get();

    public X509Certificate2 Get()
    {
        var c = config.Current.Certificate;
        lock (_lock)
        {
            var key = c.PfxBase64 + "|" + c.PfxPassword;
            if (_cached is null || key != _cachedKey)
            {
                _cached = Load(c);
                _cachedKey = key;
            }
            return _cached;
        }
    }

    public static X509Certificate2 Load(CertificateConfig c) =>
        X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(c.PfxBase64), c.PfxPassword,
            X509KeyStorageFlags.EphemeralKeySet);
}
