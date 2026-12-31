using System.Diagnostics;
using System.Security.Principal;

const string usage = """
    pi-web-windows doctor | status | start | stop | restart [--web-only] | repair
    User install:    pi-web-windows activate
    Machine install: pi-web-windows configure service
    Stopping or restarting the daemon interrupts active sessions and terminals.
    """;
if (args is [] or ["--help"] or ["-h"]) { Console.WriteLine(usage); return 0; }
var machine = string.Equals(Environment.ProcessPath,
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PI WEB Windows", "pi-web-windows.exe"),
    StringComparison.OrdinalIgnoreCase);
try
{
    if (args[0] is "register-service" or "service-host" or "service-control" or "service-repair")
    {
        if (!machine) throw new InvalidOperationException("Service operations require the machine MSI in Program Files.");
        return await Services.Dispatch(args);
    }
    if (machine && args is ["uninstall", "--installer"] or ["check-upgrade"])
        return await Services.Dispatch(["service-control", args[0] == "uninstall" ? "remove" : "check-upgrade"]);

    using var identity = WindowsIdentity.GetCurrent();
    if (identity.IsSystem || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
    {
        Console.Error.WriteLine("Use the intended user's unelevated PowerShell session.");
        return args is ["activate", "--installer"] ? 0 : 2;
    }
    if (args is ["doctor"])
    {
        Console.WriteLine($"Checking prerequisites as {identity.Name} ({(machine ? "machine" : "user")} scope)");
        RuntimeConfig? existing = machine
            ? (Services.Installed ? RuntimeConfig.Load(ServiceSecurity.ConfigPath) : null)
            : (UserMode.Configured ? UserMode.Config() : null);
        var config = RuntimeConfig.Discover(existing);
        Console.WriteLine($"Node: {config.Node}\nData: {config.DataDir}\nPort: {config.Port}");
        if (existing != null)
        {
            existing.CheckPaths();
            if (!string.Equals(existing.Node, config.Node, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(existing.Package, config.Package, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(existing.PiPackage, config.PiPackage, StringComparison.OrdinalIgnoreCase) ||
                existing.NodeVersion != config.NodeVersion)
                throw new InvalidOperationException("Runtime changed. Stop PI WEB explicitly and run repair.");
        }
        if (!machine && existing != null && !UserTask.Exists())
            throw new InvalidOperationException("Sign-in task missing. Run repair.");
        Console.WriteLine("Prerequisite checks passed.");
        return 0;
    }
    if (machine)
    {
        if (args is ["configure", "service"])
        {
            if (UserMode.Configured) throw new InvalidOperationException("Remove the user installation before configuring services.");
            return await Services.Dispatch(args);
        }
        if (args is ["repair"]) return await Services.Dispatch(["service-repair"]);
        if (args is ["start" or "stop" or "restart" or "status"] or ["restart", "--web-only"])
        {
            if (!Services.Installed)
            {
                Console.Error.WriteLine("Machine manager installed; services not configured. Run doctor, then configure service.");
                return 1;
            }
            return await Services.Dispatch(["service-control", ..args]);
        }
        throw new ArgumentException(usage);
    }
    if (args is ["configure", "service"]) throw new InvalidOperationException("Install with --scope machine before configuring boot services.");
    if (args[0] is "activate" or "repair" or "start" or "restart" or "user-host")
    {
        if (!Environment.UserInteractive || Process.GetCurrentProcess().SessionId == 0)
            throw new InvalidOperationException("Run activate in the intended desktop session.");
        if (Services.Installed) throw new InvalidOperationException("PI WEB services detected. Remove the machine installation before activating user mode.");
    }
    if (args is ["activate", "--installer"])
    {
        // MSI custom actions can inherit a stale service environment. Read only
        // persistent selectors for the actual interactive user's activation.
        var userPath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User);
        if (!string.IsNullOrEmpty(userPath)) Environment.SetEnvironmentVariable("PATH", userPath + ";" + Environment.GetEnvironmentVariable("PATH"));
        foreach (var key in Environment.GetEnvironmentVariables(EnvironmentVariableTarget.User).Keys.Cast<string>())
            if (key.StartsWith("PI_WEB_", StringComparison.OrdinalIgnoreCase) || key is "PI_CODING_AGENT_DIR" or "PI_OFFLINE")
                Environment.SetEnvironmentVariable(key, Environment.GetEnvironmentVariable(key, EnvironmentVariableTarget.User));
    }
    return await UserMode.Dispatch(args);
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    // Missing prerequisites are not a failed manager installation. Activation is retryable.
    if (args is ["activate", "--installer"])
    {
        UserMode.RecordPending(ex.Message);
        return 0;
    }
    return 1;
}
