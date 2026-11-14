using System.Net;
using System.Text.Json;
using SmtpRelay.Config;

namespace SmtpRelay.Tests;

public class ConfigTests
{
    [Theory]
    [InlineData("192.168.50.0/24", "192.168.50.77", true)]
    [InlineData("192.168.50.0/24", "192.168.51.1", false)]
    [InlineData("127.0.0.1", "127.0.0.1", true)]
    [InlineData("127.0.0.1", "127.0.0.2", false)]
    [InlineData("::1", "::1", true)]
    [InlineData("10.0.0.0/12", "10.15.255.255", true)]
    [InlineData("10.0.0.0/12", "10.16.0.0", false)]
    [InlineData("fd00::/8", "fd12::1", true)]
    [InlineData("fd00::/8", "fe80::1", false)]
    [InlineData("127.0.0.1", "::ffff:127.0.0.1", true)]
    [InlineData("192.168.1.0/24", "::1", false)]
    public void Cidr_matches(string rule, string ip, bool expected)
    {
        Assert.True(CidrMatcher.TryParse(rule, out var m));
        Assert.Equal(expected, m!.Contains(IPAddress.Parse(ip)));
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("1.2.3.4/33")]
    [InlineData("1.2.3.4/x")]
    [InlineData("1.2.3.4/8/8")]
    public void Cidr_rejects_bad_input(string rule) => Assert.False(CidrMatcher.TryParse(rule, out _));

    [Fact]
    public void Default_config_matches_spec_defaults()
    {
        var c = new RelayConfig();
        Assert.Equal(25, c.Listen.Plain.Port);
        Assert.Equal(587, c.Listen.StartTls.Port);
        Assert.Equal(465, c.Listen.ImplicitTls.Port);
        Assert.Equal(["*"], c.Listen.Addresses);
        Assert.Equal(30, c.Upstream.TimeoutSeconds);
        Assert.Equal(UpstreamMode.Smtp, c.Upstream.Mode);
        Assert.False(c.Logging.LogCredentials);
        Assert.True(c.Rewrite.AddMissingDate);
    }

    [Fact]
    public void Default_file_round_trips()
    {
        var path = Path.Combine(Path.GetTempPath(), $"relay-{Guid.NewGuid():N}.json");
        try
        {
            ConfigLoader.WriteDefault(path);
            var loaded = ConfigLoader.Load(path);
            Assert.Equal("smtp.example.com", loaded.Upstream.Smtp.Host);
            Assert.Equal(UpstreamSecurity.StartTls, loaded.Upstream.Smtp.Security);
            Assert.Contains("\"Mode\": \"Smtp\"", File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Default_config_is_flagged_as_placeholders_not_errors()
    {
        var r = ConfigValidator.Validate(new RelayConfig());
        Assert.Empty(r.Errors);
        Assert.NotEmpty(r.Placeholders);
        Assert.False(r.IsValid);
    }

    [Fact]
    public void Real_values_validate()
    {
        var c = new RelayConfig();
        c.Upstream.Smtp.Host = "smtp.real.net";
        c.Upstream.Smtp.Password = "secret";
        c.Rewrite.FromAddress = "relay@real.net";
        c.TestAddress = "me@real.net";
        Assert.True(ConfigValidator.Validate(c).IsValid);
    }

    [Fact]
    public void Validator_catches_bad_values()
    {
        var c = new RelayConfig();
        c.Listen.Plain.Port = 70000;
        c.Listen.StartTls.Port = 465; // duplicates ImplicitTls
        c.AllowedClients.Add("nope");
        var errors = ConfigValidator.Validate(c).Errors;
        Assert.Contains(errors, e => e.Contains("Plain.Port"));
        Assert.Contains(errors, e => e.Contains("same port"));
        Assert.Contains(errors, e => e.Contains("'nope'"));
    }

    [Fact]
    public void Loader_tolerates_comments_and_trailing_commas()
    {
        var path = Path.Combine(Path.GetTempPath(), $"relay-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, "{ // c\n \"TestAddress\": \"a@b.c\", }");
            Assert.Equal("a@b.c", ConfigLoader.Load(path).TestAddress);
            File.WriteAllText(path, "{ not json");
            Assert.ThrowsAny<JsonException>(() => ConfigLoader.Load(path));
        }
        finally { File.Delete(path); }
    }
}
