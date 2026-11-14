using System.Diagnostics;
using System.Security.Principal;
using System.ServiceProcess;
using SmtpRelay.Config;

namespace SmtpRelay.Cli;

/// <summary>Windows service and firewall management (spec section 8). Uses sc.exe and netsh.exe.</summary>
public static class ServiceInstaller
{
    public const string ServiceName = "SmtpRelay";
    public const string DisplayName = "SMTP Relay";
    public const string Description = "Accepts mail from local legacy clients and forwards it to an upstream provider.";
    public const string FirewallRuleName = "SmtpRelay";

    // ---- Pure command builders (unit tested) ----

    public static string[] CreateArgs(string exePath) =>
        ["create", ServiceName, "binPath=", exePath, "start=", "delayed-auto", "DisplayName=", DisplayName];

    public static string[] ConfigArgs(string exePath) =>
        ["config", ServiceName, "binPath=", exePath, "start=", "delayed-auto", "DisplayName=", DisplayName];

    public static string[] DescriptionArgs() => ["description", ServiceName, Description];

    /// <summary>Restart after 5 s, 5 s, then 30 s; failure counter resets after one day.</summary>
    public static string[] FailureArgs() =>
        ["failure", ServiceName, "reset=", "86400", "actions=", "restart/5000/restart/5000/restart/30000"];

    public static string[] DeleteArgs() => ["delete", ServiceName];

    /// <summary>Inbound allow rule for the enabled ports, limited to the AllowedClients ranges.</summary>
    public static string[] FirewallAddArgs(RelayConfig cfg, string exePath)
    {
        var ports = new[] { cfg.Listen.Plain, cfg.Listen.StartTls, cfg.Listen.ImplicitTls }
            .Where(l => l.Enabled).Select(l => l.Port).Distinct().OrderBy(p => p);
        return
        [
            "advfirewall", "firewall", "add", "rule",
            $"name={FirewallRuleName}", "dir=in", "action=allow", "protocol=TCP",
            $"localport={string.Join(",", ports)}",
            $"remoteip={string.Join(",", cfg.AllowedClients.Select(c => c.Trim()))}",
            $"program={exePath}", "enable=yes", "profile=any",
        ];
    }

    public static string[] FirewallDeleteArgs() => ["advfirewall", "firewall", "delete", "rule", $"name={FirewallRuleName}"];

    // ---- Actions ----

    public static bool IsAdministrator()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static (int Exit, string Output) Run(string file, string[] args)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output.Trim());
    }

    private static ServiceController? Find() =>
        ServiceController.GetServices().FirstOrDefault(s => s.ServiceName.Equals(ServiceName, StringComparison.OrdinalIgnoreCase));

    private static bool NeedAdmin()
    {
        if (IsAdministrator()) return false;
        Console.Error.WriteLine("ERROR: this command needs an elevated (Run as administrator) prompt.");
        return true;
    }

    public static int Install()
    {
        if (NeedAdmin()) return 1;
        var exe = Environment.ProcessPath!;
        var cfgPath = ConfigLoader.DefaultPath;

        if (!File.Exists(cfgPath))
        {
            ConfigLoader.WriteDefault(cfgPath);
            Console.WriteLine($"No relay.json existed; a default was written to {cfgPath}. Edit it before starting the service.");
        }
        RelayConfig cfg;
        try { cfg = ConfigLoader.Load(cfgPath); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ERROR: cannot read {cfgPath}: {ex.Message}");
            return 1;
        }

        using (var existing = Find())
        {
            var exists = existing is not null;
            var r = Run("sc.exe", exists ? ConfigArgs(exe) : CreateArgs(exe));
            if (r.Exit != 0) { Console.Error.WriteLine($"ERROR: sc {(exists ? "config" : "create")} failed: {r.Output}"); return 1; }
            Console.WriteLine(exists ? "Service already existed; updated its settings." : "Service created (automatic, delayed start).");
        }
        Run("sc.exe", DescriptionArgs());
        var f = Run("sc.exe", FailureArgs());
        Console.WriteLine(f.Exit == 0 ? "Recovery: restart on failure (5 s, 5 s, 30 s)." : $"WARNING: could not set recovery actions: {f.Output}");

        Run("netsh.exe", FirewallDeleteArgs()); // replace any earlier rule; "no rules match" is fine
        var fw = Run("netsh.exe", FirewallAddArgs(cfg, exe));
        if (fw.Exit != 0) { Console.Error.WriteLine($"ERROR: firewall rule failed: {fw.Output}"); return 1; }
        Console.WriteLine($"Firewall rule '{FirewallRuleName}' added for the enabled ports, limited to AllowedClients.");

        Console.WriteLine("Done. Start it with: SmtpRelay.exe --start");
        return 0;
    }

    public static int Uninstall()
    {
        if (NeedAdmin()) return 1;
        using (var svc = Find())
        {
            if (svc is null) Console.WriteLine("Service is not installed.");
            else
            {
                if (svc.Status != ServiceControllerStatus.Stopped && !StopController(svc)) return 1;
                var r = Run("sc.exe", DeleteArgs());
                if (r.Exit != 0) { Console.Error.WriteLine($"ERROR: sc delete failed: {r.Output}"); return 1; }
                Console.WriteLine("Service removed.");
            }
        }
        var fw = Run("netsh.exe", FirewallDeleteArgs());
        Console.WriteLine(fw.Exit == 0 ? "Firewall rule removed." : "No firewall rule to remove.");
        return 0;
    }

    public static int Start()
    {
        if (NeedAdmin()) return 1;
        using var svc = Find();
        if (svc is null) { Console.Error.WriteLine("ERROR: service is not installed. Run --install first."); return 1; }
        if (svc.Status == ServiceControllerStatus.Running) { Console.WriteLine("Already running."); return 0; }
        try
        {
            svc.Start();
            svc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            Console.WriteLine("Service started.");
            return 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ServiceProcess.TimeoutException)
        {
            Console.Error.WriteLine($"ERROR: service did not start: {ex.Message}");
            Console.Error.WriteLine("Check the log in the logs folder next to the exe. A placeholder relay.json stops the service on purpose.");
            return 1;
        }
    }

    public static int Stop()
    {
        if (NeedAdmin()) return 1;
        using var svc = Find();
        if (svc is null) { Console.Error.WriteLine("ERROR: service is not installed."); return 1; }
        return svc.Status == ServiceControllerStatus.Stopped ? Print("Already stopped.") : StopController(svc) ? 0 : 1;
    }

    private static int Print(string s) { Console.WriteLine(s); return 0; }

    private static bool StopController(ServiceController svc)
    {
        try
        {
            svc.Stop();
            svc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
            Console.WriteLine("Service stopped.");
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ServiceProcess.TimeoutException)
        {
            Console.Error.WriteLine($"ERROR: could not stop the service: {ex.Message}");
            return false;
        }
    }

    /// <summary>Does not need admin. Exit 0 if installed, 1 if not.</summary>
    public static int Status()
    {
        using var svc = Find();
        if (svc is null) { Console.WriteLine("SmtpRelay service: not installed"); return 1; }
        Console.WriteLine($"SmtpRelay service: {svc.Status}");
        var fw = Run("netsh.exe", ["advfirewall", "firewall", "show", "rule", $"name={FirewallRuleName}"]);
        Console.WriteLine($"Firewall rule: {(fw.Exit == 0 ? "present" : "missing")}");
        return 0;
    }
}
