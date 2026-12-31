using System.Diagnostics;
using System.Runtime.InteropServices;

internal static class UserMode
{
    static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PiWebWindows");
    static readonly string ConfigPath = Path.Combine(Root, "user.json");
    static readonly string StopFile = Path.Combine(Root, "stop");
    static readonly string WebFile = Path.Combine(Root, "restart-web");
    static readonly string ErrorFile = Path.Combine(Root, "host-error.txt");
    internal static bool Configured => File.Exists(ConfigPath);

    internal static RuntimeConfig Config()
    {
        if (!Configured) throw new InvalidOperationException("Not configured. Run doctor, then activate.");
        var config = RuntimeConfig.Load(ConfigPath);
        if (config.Sid != UserTask.Sid) throw new InvalidOperationException("User configuration belongs to a different account.");
        return config;
    }

    static FileStream? TryLock(string name)
    {
        Directory.CreateDirectory(Root);
        try { return File.Open(Path.Combine(Root, name), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException e) when ((e.HResult & 0xffff) == 32) { return null; }
    }

    static bool Running()
    {
        using var probe = TryLock("host.lock");
        return probe == null;
    }

    static async Task<bool> Ready(RuntimeConfig config) =>
        Running() && await RuntimeHost.Healthy(config, "sessiond") && await RuntimeHost.Healthy(config, "server");

    static async Task WaitReady(RuntimeConfig config, Process? startup = null)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            if (startup?.HasExited == true || (startup == null && !Running())) break;
            if (!File.Exists(WebFile) && await Ready(config)) return;
            await Task.Delay(400);
        } while (timer.Elapsed < TimeSpan.FromSeconds(110));
        var reason = File.Exists(ErrorFile) ? File.ReadAllText(ErrorFile) : $"See {config.DataDir}\\windows-manager logs.";
        throw new InvalidOperationException($"PI WEB did not become ready. {reason}");
    }

    static async Task Start(RuntimeConfig config)
    {
        if (!UserTask.Exists()) throw new InvalidOperationException("Sign-in task missing. Run repair.");
        if (Running()) { await WaitReady(config); return; }
        File.Delete(StopFile);
        File.Delete(WebFile);
        File.Delete(ErrorFile);
        using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "user-host")
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Root,
            // Never retain an installer's or PowerShell pipeline's standard handles.
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        }) ?? throw new InvalidOperationException("Could not start PI WEB supervisor.");
        process.StandardInput.Close();
        process.StandardOutput.Close();
        process.StandardError.Close();
        try { await WaitReady(config, process); }
        catch { await Stop(); throw; }
    }

    static async Task Stop()
    {
        if (!Running()) return;
        Console.Error.WriteLine("Stopping the daemon interrupts active sessions and terminals.");
        File.WriteAllText(StopFile, "stop");
        var timer = Stopwatch.StartNew();
        while (Running())
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(50))
                throw new TimeoutException("The supervisor has not stopped. Registration retained; check logs before retrying.");
            await Task.Delay(250);
        }
        File.Delete(StopFile);
    }

    static async Task Activate(bool repair)
    {
        var existed = UserTask.Exists();
        if (Configured && !repair)
        {
            await Start(Config());
            return;
        }
        if (Running()) throw new InvalidOperationException("Stop PI WEB explicitly before repair; stopping interrupts sessions.");
        var config = RuntimeConfig.Discover();
        var previous = Configured ? File.ReadAllBytes(ConfigPath) : null;
        config.Save(ConfigPath);
        try
        {
            UserTask.Register();
            await Start(config);
        }
        catch
        {
            if (!Running())
            {
                if (!existed) UserTask.Remove();
                if (previous != null) File.WriteAllBytes(ConfigPath, previous);
                else File.Delete(ConfigPath);
            }
            throw;
        }
    }

    internal static async Task<int> Dispatch(string[] args)
    {
        if (args is ["user-host"]) return await Host();
        if (args is ["status"])
        {
            Console.WriteLine($"Manager installed; user {Environment.UserName}; sign-in task: {UserTask.Exists()}");
            if (!Configured) { Console.WriteLine("Not configured. Run doctor, then activate."); return 1; }
            var config = Config();
            Console.WriteLine($"Node: {config.Node}\nPort: {config.Port}\nLogs: {config.DataDir}\\windows-manager");
            foreach (var name in new[] { "sessiond", "server" })
                Console.WriteLine($"{name}: {(await RuntimeHost.Healthy(config, name) ? "ready" : "not ready")}");
            return await Ready(config) ? 0 : 1;
        }
        using var command = TryLock("control.lock") ?? throw new InvalidOperationException("Another lifecycle command is running.");
        switch (args)
        {
            case ["activate"] or ["activate", "--installer"]: await Activate(false); break;
            case ["repair"]: await Activate(true); break;
            case ["start"]: await Start(Config()); break;
            case ["stop"]: await Stop(); break;
            case ["restart"]:
                var config = Config();
                await Stop();
                await Start(config);
                break;
            case ["restart", "--web-only"]:
                var current = Config();
                if (!await Ready(current)) throw new InvalidOperationException("Both components must be running.");
                File.WriteAllText(WebFile, "restart");
                await WaitReady(current);
                break;
            case ["uninstall", "--installer"]:
                _ = UserTask.Exists(); // Verify ownership before stopping anything.
                await Stop();
                UserTask.Remove();
                File.Delete(ConfigPath);
                break;
            case ["check-upgrade"]:
                if (Running()) throw new InvalidOperationException("Stop PI WEB explicitly before upgrading.");
                break;
            default: throw new ArgumentException("Unknown user command. Run pi-web-windows --help.");
        }
        return 0;
    }

    // Only the supervisor owns child handles. Control commands never kill by PID.
    [DllImport("kernel32.dll")]
    static extern bool FreeConsole();

    static async Task<int> Host()
    {
        // Task Scheduler's Hidden setting hides the task listing, not a console window.
        FreeConsole();
        using var lease = TryLock("host.lock");
        if (lease == null) return 0;
        try
        {
            var config = Config();
            using var stop = new CancellationTokenSource();
            var daemon = Supervise(config, "sessiond", stop.Token);
            try
            {
                while (!File.Exists(StopFile) && !daemon.IsCompleted)
                {
                    if (!await RuntimeHost.Healthy(config, "sessiond")) { await Task.Delay(300); continue; }
                    using var webStop = new CancellationTokenSource();
                    var web = Supervise(config, "server", webStop.Token);
                    try
                    {
                        while (!File.Exists(StopFile) && !File.Exists(WebFile) && !daemon.IsCompleted && !web.IsCompleted)
                            await Task.Delay(300);
                    }
                    finally { webStop.Cancel(); await web; }
                    File.Delete(WebFile);
                }
            }
            finally { stop.Cancel(); await daemon; }
            return 0;
        }
        catch (Exception ex) { File.WriteAllText(ErrorFile, ex.Message); return 1; }
    }

    static async Task Supervise(RuntimeConfig config, string name, CancellationToken stop)
    {
        var failures = 0;
        while (!stop.IsCancellationRequested)
        {
            var timer = Stopwatch.StartNew();
            try { await RuntimeHost.RunComponent(config, name, stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            if (stop.IsCancellationRequested) return;
            if (timer.Elapsed > TimeSpan.FromMinutes(5)) failures = 0;
            if (++failures > 3) throw new InvalidOperationException($"{name} exceeded its restart limit.");
            try { await Task.Delay(1000 * failures, stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        }
    }
}
