using SmtpRelay.Cli;
using SmtpRelay.Config;

namespace SmtpRelay.Tests;

[Collection("console")]
public class InstallerTests
{
    [Fact]
    public void Create_is_automatic_delayed_start_with_the_exe_path()
    {
        var a = ServiceInstaller.CreateArgs(@"C:\Program Files\SmtpRelay\SmtpRelay.exe");
        Assert.Equal("create", a[0]);
        Assert.Equal("SmtpRelay", a[1]);
        Assert.Equal(@"C:\Program Files\SmtpRelay\SmtpRelay.exe", a[a.ToList().IndexOf("binPath=") + 1]);
        Assert.Equal("delayed-auto", a[a.ToList().IndexOf("start=") + 1]);
    }

    [Fact]
    public void Recovery_restarts_on_every_failure()
    {
        var a = ServiceInstaller.FailureArgs();
        var actions = a[a.ToList().IndexOf("actions=") + 1];
        Assert.Equal("restart/5000/restart/5000/restart/30000", actions);
    }

    [Fact]
    public void Firewall_rule_covers_enabled_ports_and_allowed_clients_only()
    {
        var cfg = new RelayConfig { AllowedClients = ["127.0.0.1", "::1", "192.168.50.0/24"] };
        cfg.Listen.StartTls.Enabled = false;

        var a = ServiceInstaller.FirewallAddArgs(cfg, @"C:\r\SmtpRelay.exe");

        Assert.Contains("localport=25,465", a);
        Assert.Contains("remoteip=127.0.0.1,::1,192.168.50.0/24", a);
        Assert.Contains("dir=in", a);
        Assert.Contains("action=allow", a);
        Assert.Contains(@"program=C:\r\SmtpRelay.exe", a);
        Assert.Contains("name=SmtpRelay", a);
    }

    [Fact]
    public void Firewall_delete_targets_the_same_rule_name() =>
        Assert.Contains("name=SmtpRelay", ServiceInstaller.FirewallDeleteArgs());

    [Fact]
    public void Status_works_without_admin_and_reports_not_installed_or_state()
    {
        // Read-only: just must not throw. Exit is 1 (not installed) or 0 (installed).
        Assert.Contains(ServiceInstaller.Status(), new[] { 0, 1 });
    }
}
