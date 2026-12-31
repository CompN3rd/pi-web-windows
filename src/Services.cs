using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using static ServiceNative;
using static ServiceSecurity;

internal static class Services
{
    const string Daemon = "PiWebSessiond", Server = "PiWebServer";
    static string Name(string component) => component switch
    {
        "sessiond" => Daemon, "server" => Server, _ => throw new ArgumentException("Unknown service component.")
    };
    static string Command(string component) => $"\"{Exe}\" service-host {component}";

    // A desktop or sibling service token may not open the SCM-created process for
    // querying start times. Ask SCM for the PID of the verified service definition.
    internal static bool IsRunningHost(string component, string sid, int pid)
    {
        using var manager = Manager(false);
        using var service = new Service(manager, component, QueryConfig | QueryStatus);
        return service.Owner?.Value == sid && service.HasProcess(pid);
    }

    public static bool Installed
    {
        get
        {
            using var manager = Manager(false);
            using var daemon = Open(manager, Daemon, QueryStatus);
            using var server = Open(manager, Server, QueryStatus);
            return daemon != null || server != null;
        }
    }

    public static Task<int> Dispatch(string[] args)
    {
        VerifyMachineHost();
        return args switch
        {
            ["configure", "service"] => Configure(false),
            ["service-repair"] => Configure(true),
            ["service-host", var component] => Task.FromResult(ServiceHost.Run(Name(component), component)),
            ["register-service", var sid, var settings] => Task.FromResult(Register(sid, settings)),
            ["service-control", "restart", "--web-only"] => Task.FromResult(Control("restart", true)),
            ["service-control", var command] when command is "start" or "stop" or "restart" or "status" or "remove" or "check-upgrade"
                => Task.FromResult(Control(command, false)),
            _ => throw new ArgumentException("Invalid service command.")
        };
    }

    static async Task<int> Configure(bool repair)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = StandardUser(identity);
        if (!Environment.UserInteractive || Process.GetCurrentProcess().SessionId == 0)
            throw new InvalidOperationException("Configure services in the intended standard user's desktop session.");
        if (repair && !Installed) throw new InvalidOperationException("Run configure service first.");
        Control("check-upgrade", false);
        var config = RuntimeConfig.Discover();
        if (config.Sid != sid.Value) throw new InvalidOperationException("Unexpected runtime identity.");
        // Transfer only non-secret selectors. The elevated helper never opens a caller-supplied path.
        var payload = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(config));
        if (payload.Length > 30000) throw new InvalidOperationException("Service settings are too large for registration.");
        Console.WriteLine($"Approve registration as an administrator, then enter the Windows password for {identity.Name} in the new console.");
        var start = new ProcessStartInfo(Exe) { UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(Exe)! };
        start.ArgumentList.Add("register-service");
        start.ArgumentList.Add(sid.Value);
        start.ArgumentList.Add(payload);
        using var helper = Process.Start(start) ?? throw new InvalidOperationException("Could not request administrator approval.");
        await helper.WaitForExitAsync();
        if (helper.ExitCode != 0)
            throw new InvalidOperationException($"Service registration failed ({helper.ExitCode}). Check the account password, service logon policy and {config.LogDir}.");
        return Control("status", false);
    }

    static int Register(string accountSid, string payload)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!Elevated(identity) || identity.IsSystem) throw new UnauthorizedAccessException("Administrator approval is required for registration.");
        var sid = new SecurityIdentifier(accountSid);
        if (!sid.IsAccountSid() || payload.Length > 30000) throw new ArgumentException("Invalid registration request.");
        var bytes = Convert.FromBase64String(payload);
        var config = JsonSerializer.Deserialize<RuntimeConfig>(bytes);
        if (config?.Sid != sid.Value) throw new ArgumentException("Configuration SID does not match the service account.");
        string account = sid.Translate(typeof(NTAccount)).Value;
        var password = ReadPassword(account);
        try
        {
            VerifyLogon(account, sid, password, service: false);
            using var lease = new ControlLease();
            using var manager = Manager(true);
            using var daemon = new Service(manager, "sessiond", All);
            using var server = new Service(manager, "server", All);
            daemon.RequireOwner(sid);
            server.RequireOwner(sid);
            RequireStopped(daemon, server);
            PrepareSettings(sid);
            var previous = File.Exists(ConfigPath) ? File.ReadAllBytes(ConfigPath) : null;
            bool granted = false;
            try
            {
                granted = ServiceLogonRight(sid, true);
                VerifyLogon(account, sid, password, service: true);
                WriteSettings(sid, bytes);
                daemon.Install(manager, sid, account, password);
                server.Install(manager, sid, account, password);
                ClearPassword(password);
                password = IntPtr.Zero;
                daemon.StartAndWait();
                server.StartAndWait();
            }
            catch
            {
                // The old password is never retrieved from SCM. Retrying rotation replaces both credentials.
                server.RollBack();
                daemon.RollBack();
                if (previous != null) WriteSettings(sid, previous);
                else RemoveSettings();
                if (granted) ServiceLogonRight(sid, false);
                throw;
            }
        }
        finally { if (password != IntPtr.Zero) ClearPassword(password); }
        return 0;
    }

    static int Control(string command, bool webOnly)
    {
        using var identity = WindowsIdentity.GetCurrent();
        bool remove = command == "remove";
        if (remove && !Elevated(identity)) throw new UnauthorizedAccessException("Use the machine uninstaller to remove services.");
        using var lease = new ControlLease();
        using var manager = Manager(false);
        uint access = remove ? All : QueryConfig | QueryStatus;
        if (command is "start" or "stop" or "restart") access |= Start | Stop;
        using var daemon = new Service(manager, "sessiond", access);
        using var server = new Service(manager, "server", access);
        var sid = daemon.Owner ?? server.Owner;
        if (sid == null)
        {
            if (remove || command == "check-upgrade") return 0;
            throw new InvalidOperationException("Run configure service first.");
        }
        daemon.RequireOwner(sid);
        server.RequireOwner(sid);
        if (command == "check-upgrade") { RequireStopped(daemon, server); return 0; }
        if (remove)
        {
            PrepareSettings(sid);
            if (daemon.State != Stopped) Console.Error.WriteLine("Removing services interrupts active sessions and terminals.");
            server.StopAndWait();
            daemon.StopAndWait();
            server.Delete();
            daemon.Delete();
            RemoveSettings();
            return 0;
        }
        if (StandardUser(identity) != sid) throw new UnauthorizedAccessException($"Run this command as the service account ({sid}).");
        if (command == "status")
        {
            Console.WriteLine($"Machine services: {identity.Name} ({sid})\nSettings: {ConfigPath}");
            var config = RuntimeConfig.Load(ConfigPath);
            if (config.Sid != sid.Value) throw new InvalidOperationException("Service account changed. Run configure service.");
            Console.WriteLine($"Node: {config.NodeVersion} ({config.Node})\nPort: {config.Port}\nLogs: {config.LogDir}");
            return daemon.PrintStatus(config) & server.PrintStatus(config) ? 0 : 1;
        }
        if (command != "stop" && (daemon.Owner == null || server.Owner == null))
            throw new InvalidOperationException("Incomplete service registration. Stop both services and run configure service.");
        if (webOnly && daemon.State != Running) throw new InvalidOperationException("Start the daemon before a web-only restart.");
        if (command is "stop" or "restart")
        {
            if (!webOnly) Console.Error.WriteLine("Stopping the daemon interrupts active sessions and terminals.");
            server.StopAndWait();
            if (!webOnly) daemon.StopAndWait();
        }
        if (command is "start" or "restart")
        {
            if (!webOnly) daemon.StartAndWait();
            server.StartAndWait();
        }
        return 0;
    }

    static void RequireStopped(Service daemon, Service server)
    {
        if (daemon.State != Stopped || server.State != Stopped)
            throw new InvalidOperationException("Run stop explicitly before upgrade, repair or password rotation. Stopping interrupts active sessions.");
    }

    // Serialize the synchronous SCM transaction across desktop sessions and the MSI custom action.
    sealed class ControlLease : IDisposable
    {
        readonly Mutex mutex = new(false, @"Global\PiWebWindows-ServiceControl");

        internal ControlLease()
        {
            try { if (mutex.WaitOne(0)) return; }
            catch (AbandonedMutexException) { return; }
            mutex.Dispose();
            throw new InvalidOperationException("Another service command is running.");
        }

        public void Dispose()
        {
            mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }

    static Handle Manager(bool create)
    {
        var manager = OpenSCManager(null, null, Connect | (create ? Create : 0));
        if (manager.IsInvalid) throw Error("Opening the Service Control Manager");
        return manager;
    }

    static Handle? Open(Handle manager, string name, uint access)
    {
        var service = OpenService(manager, name, access);
        if (!service.IsInvalid) return service;
        var code = Marshal.GetLastWin32Error();
        service.Dispose();
        if (code != NotFound) throw Error($"Opening {name}", code);
        return null;
    }

    sealed class Service : IDisposable
    {
        readonly string component, name;
        Handle? service;
        bool created;
        internal SecurityIdentifier? Owner { get; }
        internal uint State => service == null ? Stopped : Status().State;

        internal Service(Handle manager, string component, uint access)
        {
            this.component = component;
            name = Name(component);
            service = Open(manager, name, access);
            if (service == null) return;
            // QueryServiceConfig documents an 8 KiB maximum buffer.
            var buffer = Marshal.AllocHGlobal(8192);
            try
            {
                if (!QueryServiceConfig(service, buffer, 8192, out _)) throw Error($"Checking {name}");
                var definition = Marshal.PtrToStructure<Definition>(buffer);
                var account = Marshal.PtrToStringUni(definition.Account);
                var dependency = Marshal.PtrToStringUni(definition.Dependencies) ?? "";
                if (definition.Type != OwnProcess || definition.StartType != Automatic || string.IsNullOrEmpty(account) ||
                    !string.Equals(dependency, component == "server" ? Daemon : "", StringComparison.OrdinalIgnoreCase) ||
                    (dependency.Length != 0 && Marshal.ReadInt16(definition.Dependencies, (dependency.Length + 1) * 2) != 0) ||
                    !string.Equals(Marshal.PtrToStringUni(definition.Command), Command(component), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"{name} does not match this installation. Use the original installer to remove it.");
                if (account.StartsWith(@".\", StringComparison.Ordinal)) account = Environment.MachineName + account[1..];
                Owner = (SecurityIdentifier)new NTAccount(account).Translate(typeof(SecurityIdentifier));
                if (!Owner.IsAccountSid()) throw new InvalidOperationException($"Unexpected account for {name}.");
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        public void Dispose() => service?.Dispose();

        internal void RequireOwner(SecurityIdentifier sid)
        {
            if (Owner != null && Owner != sid) throw new InvalidOperationException($"{name} is registered under another account.");
        }

        internal void Install(Handle manager, SecurityIdentifier sid, string account, IntPtr password)
        {
            if (service == null)
            {
                // MULTI_SZ dependencies: SCM waits for the daemon's ready (RUNNING) report at boot.
                service = CreateService(manager, name, $"PI WEB {component}", All, OwnProcess, Automatic, 1, Command(component),
                    null, IntPtr.Zero, component == "server" ? Daemon + "\0\0" : null, account, password);
                if (service.IsInvalid) throw Error($"Creating {name}");
                created = true;
            }
            else if (!ChangeServiceConfig(service, NoChange, NoChange, NoChange, null, null, IntPtr.Zero, null, account, password, null))
                throw Error($"Updating the credentials for {name}");
            GrantControl(service, sid);
            // SC_ACTION_RESTART x3, then SC_ACTION_NONE until a five-minute quiet period.
            var actions = GCHandle.Alloc(new int[] { 1, 5000, 1, 15000, 1, 60000, 0, 0 }, GCHandleType.Pinned);
            try
            {
                var recovery = new FailureActions { ResetSeconds = 300, Count = 4, Actions = actions.AddrOfPinnedObject() };
                if (!ChangeServiceConfig2(service, 2, ref recovery)) throw Error($"Setting recovery for {name}");
            }
            finally { actions.Free(); }
        }

        Status Status()
        {
            if (!QueryServiceStatus(service!, out var status)) throw Error($"Querying {name}");
            return status;
        }

        internal bool HasProcess(int pid) => service != null &&
            QueryServiceStatusEx(service, 0, out var status, Marshal.SizeOf<ProcessStatus>(), out _) &&
            status.Service.State == Running && status.ProcessId == pid;

        internal bool PrintStatus(RuntimeConfig config)
        {
            var state = State;
            bool healthy = state == Running && RuntimeHost.Healthy(config, component).GetAwaiter().GetResult();
            string description = service == null ? "not registered" : state switch
            {
                Running => healthy ? "ready" : "running, not healthy", Starting => "starting", Stopping => "stopping",
                Stopped => "stopped", _ => $"SCM state {state}"
            };
            Console.WriteLine($"{name}: {description}");
            return healthy;
        }

        internal void StartAndWait()
        {
            if (State == Running) return;
            if (State != Starting && !StartService(service!, 0, IntPtr.Zero))
            {
                int code = Marshal.GetLastWin32Error();
                if (code != AlreadyRunning) throw Error($"Starting {name}", code);
            }
            WaitFor(Running, 125);
        }

        internal void StopAndWait()
        {
            if (service == null) return;
            if (State == Starting) WaitFor(Running, 125, allowStopped: true);
            if (State == Stopped) return;
            if (State != Stopping && !ControlService(service, StopControl, out _))
            {
                int code = Marshal.GetLastWin32Error();
                if (code != NotActive) throw Error($"Stopping {name}", code);
            }
            WaitFor(Stopped, 50);
        }

        void WaitFor(uint expected, int seconds, bool allowStopped = false)
        {
            var timer = Stopwatch.StartNew();
            do
            {
                var status = Status();
                if (status.State == expected || (allowStopped && status.State == Stopped)) return;
                if (expected == Running && status.State == Stopped)
                    throw new InvalidOperationException($"{name} failed to become ready (SCM {status.Error}). Check the Windows service logon and runtime logs.");
                Thread.Sleep(300);
            } while (timer.Elapsed < TimeSpan.FromSeconds(seconds));
            throw new TimeoutException($"{name} did not finish its transition. Check status and the runtime logs before retrying.");
        }

        internal void Delete()
        {
            if (service != null && !DeleteService(service)) throw Error($"Removing {name}");
        }

        internal void RollBack()
        {
            if (service == null || service.IsInvalid) return;
            StopAndWait();
            if (created) Delete();
        }
    }
}
