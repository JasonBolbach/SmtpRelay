using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using SmtpRelay.Config;

namespace SmtpRelay.Certificates;

public sealed record GeneratedCertificate(
    X509Certificate2 Certificate, string PfxBase64, string PfxPassword, string Thumbprint,
    string Expires, List<string> Hosts, List<string> Ips);

/// <summary>Self-signed RSA 2048 server certificate (spec section 9).</summary>
public static class CertificateGenerator
{
    public const string FriendlyName = "SmtpRelay";

    /// <summary>Machine name, its FQDN and localhost. 127.0.0.1 is added by <see cref="Generate"/>.</summary>
    public static List<string> DefaultHosts()
    {
        var hosts = new List<string> { Environment.MachineName.ToLowerInvariant() };
        try
        {
            var fqdn = Dns.GetHostEntry(Environment.MachineName).HostName.ToLowerInvariant();
            if (!hosts.Contains(fqdn)) hosts.Add(fqdn);
        }
        catch (SocketException) { /* no DNS: machine name only */ }
        hosts.Add("localhost");
        return hosts;
    }

    /// <param name="hosts">DNS names. Entries that are IP addresses are moved to the IP list.</param>
    /// <param name="ips">Extra IP addresses; 127.0.0.1 is always included.</param>
    public static GeneratedCertificate Generate(IEnumerable<string> hosts, IEnumerable<string> ips, int years, DateTimeOffset? now = null)
    {
        var start = now ?? DateTimeOffset.UtcNow;
        var dns = new List<string>();
        var ipList = new List<string> { "127.0.0.1" };
        foreach (var h in hosts.Concat(ips).Select(x => x.Trim()).Where(x => x.Length > 0))
        {
            if (IPAddress.TryParse(h, out var ip)) { if (!ipList.Contains(ip.ToString())) ipList.Add(ip.ToString()); }
            else if (!dns.Contains(h, StringComparer.OrdinalIgnoreCase)) dns.Add(h);
        }
        if (dns.Count == 0) dns.Add("localhost");

        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={dns[0]}, O=SmtpRelay", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1")], false)); // serverAuth
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

        var san = new SubjectAlternativeNameBuilder();
        foreach (var d in dns) san.AddDnsName(d);
        foreach (var i in ipList) san.AddIpAddress(IPAddress.Parse(i));
        request.CertificateExtensions.Add(san.Build());

        var notAfter = start.AddYears(Math.Max(1, years));
        using var cert = request.CreateSelfSigned(start.AddDays(-1), notAfter);

        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var pfx = cert.Export(X509ContentType.Pfx, password);
        var loaded = X509CertificateLoader.LoadPkcs12(pfx, password, X509KeyStorageFlags.Exportable);
        return new GeneratedCertificate(loaded, Convert.ToBase64String(pfx), password, cert.Thumbprint,
            notAfter.UtcDateTime.ToString("yyyy-MM-dd"), dns, ipList);
    }
}
