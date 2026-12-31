using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

internal static class RuntimeHost
{
    public static async Task<int> RunComponent(RuntimeConfig config, string component, CancellationToken stop)
    {
        if (RuntimeConfig.CurrentSid() != config.Sid)
            throw new InvalidOperationException("Start PI WEB under the configured Windows account.");
        config.CheckPaths();
        var start = config.Launch(component);
        if (stop.IsCancellationRequested) return 0;
        Directory.CreateDirectory(config.LogDir);
        using var lease = Acquire(config, component);
        var log = new ComponentLog(Path.Combine(config.LogDir, component + ".log"));
        if (component == "sessiond")
        {
            CheckDaemon(config);
            // During independent daemon recovery our own web child can still be listening.
            CheckPort(config, ReadOwner(config, "server")?.Pid);
        }
        else
        {
            CheckPort(config, null);
            if (!await Healthy(config, "sessiond"))
                throw new InvalidOperationException(ReadOwner(config, "sessiond") == null
                    ? "Cannot verify sessiond host and child ownership. Check service account and process permissions."
                    : "Managed sessiond is not responding on its pipe. Start the daemon and wait for readiness.");
        }
        if (stop.IsCancellationRequested) return 0;

        // The enclosing host job covers even the interval between CreateProcess and
        // assignment to this component's job. Closing just the latter leaves its sibling alive.
        _ = HostJob.Value;
        using var job = CreateKillJob();
        using var child = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {component}.");
        if (!AssignProcessToJobObject(job, child.SafeHandle))
        {
            var error = new Win32Exception(Marshal.GetLastWin32Error());
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            throw new InvalidOperationException($"Cannot supervise {component}: {error.Message}", error);
        }
        var output = Task.WhenAll(log.Drain(child.StandardOutput), log.Drain(child.StandardError));
        var exit = child.WaitForExitAsync();
        try
        {
            using var host = Process.GetCurrentProcess();
            var owner = new Owner(config.Sid, host.Id, Started(host), child.Id, Started(child), Environment.ProcessPath!);
            JsonSerializer.Serialize(lease, owner);
            lease.Flush();
            log.Event($"Started {component} PID {child.Id}");
            var startup = Stopwatch.StartNew();
            while (!stop.IsCancellationRequested && !child.HasExited)
            {
                if (await Healthy(config, component))
                {
                    log.Event($"{component} ready");
                    await exit.WaitAsync(stop);
                    break;
                }
                if (startup.Elapsed >= TimeSpan.FromSeconds(45))
                {
                    log.Event($"{component} readiness timed out; check the configured endpoints and run doctor");
                    break;
                }
                await Task.Delay(250, stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            if (!child.HasExited)
            {
                try
                {
                    using var input = child.StandardInput;
                    input.WriteLine(); // Both upstream entrypoints consume one stdin data event.
                }
                catch (IOException) { /* Already closing. */ }
                try { await exit.WaitAsync(TimeSpan.FromSeconds(15)); }
                catch (TimeoutException) { log.Event("Graceful stop timed out; closing the component job"); }
            }
            job.Dispose();
            // Descendants may inherit stdio. Never let a held pipe delay SCM stop indefinitely.
            try { await Task.WhenAll(exit, output).WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (TimeoutException) { log.Event("Timed out waiting for exit or log drain"); }
            catch (IOException ex) { log.Event($"Child output stream closed: {ex.Message}"); }
        }
        var code = child.HasExited ? child.ExitCode : 1;
        log.Event($"{component} exited with code {code}");
        return code == 0 && !stop.IsCancellationRequested ? 1 : code;
    }

    static string LeasePath(RuntimeConfig config, string component) => Path.Combine(config.LogDir, component + ".owner");

    static FileStream Acquire(RuntimeConfig config, string component)
    {
        try
        {
            // One writer per state/component across both Windows sessions and hosts.
            return new FileStream(LeasePath(config, component), FileMode.Create, FileAccess.Write, FileShare.Read, 4096, FileOptions.DeleteOnClose);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) == 32)
        {
            throw new InvalidOperationException($"Another manager already owns {component} for {config.DataDir}. Stop it first.", ex);
        }
    }

    sealed record Owner(string Sid, int Host, long HostStarted, int Pid, long ChildStarted, string Manager);
    static long Started(Process process) => process.StartTime.ToUniversalTime().Ticks;

    static Owner? ReadOwner(RuntimeConfig config, string component)
    {
        try
        {
            var path = LeasePath(config, component);
            using var lease = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // A stale/copied JSON file is not a lease: the host must still hold the writer.
            try { using var unlocked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); return null; }
            catch (IOException ex) when ((ex.HResult & 0xffff) == 32) { }
            var owner = JsonSerializer.Deserialize<Owner>(lease);
            if (owner == null || owner.Sid != config.Sid || !string.Equals(owner.Manager, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) return null;
            if (owner.Host != Environment.ProcessId && string.Equals(owner.Manager, ServiceSecurity.Exe, StringComparison.OrdinalIgnoreCase))
            {
                // SCM creates each service under a different logon token. Its process
                // ACL can deny even the same user's other service PROCESS_QUERY_*.
                return Services.IsRunningHost(component, owner.Sid, owner.Host) && IsNodeChild(owner, config.Node) ? owner : null;
            }
            using var host = Process.GetProcessById(owner.Host);
            using var child = Process.GetProcessById(owner.Pid);
            return Started(host) == owner.HostStarted && Started(child) == owner.ChildStarted &&
                string.Equals(host.ProcessName, Path.GetFileNameWithoutExtension(owner.Manager), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(child.ProcessName, Path.GetFileNameWithoutExtension(config.Node), StringComparison.OrdinalIgnoreCase) ? owner : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or ArgumentException or InvalidOperationException or Win32Exception or UnauthorizedAccessException)
        {
            return null;
        }
    }

    static bool IsNodeChild(Owner owner, string node)
    {
        using var snapshot = CreateToolhelp32Snapshot(2, 0); // TH32CS_SNAPPROCESS
        var entry = new ProcessEntry { Size = Marshal.SizeOf<ProcessEntry>() };
        if (snapshot.IsInvalid || !Process32First(snapshot, ref entry)) return false;
        do
        {
            if (entry.Pid == owner.Pid)
                return entry.Parent == owner.Host && string.Equals(entry.Name, Path.GetFileName(node), StringComparison.OrdinalIgnoreCase);
        } while (Process32Next(snapshot, ref entry));
        return false;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ProcessEntry
    {
        public int Size, Usage, Pid;
        public nint Heap;
        public int Module, Threads, Parent, Priority, Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string? Name;
    }
    [DllImport("kernel32.dll")]
    static extern SafeFileHandle CreateToolhelp32Snapshot(int flags, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool Process32First(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool Process32Next(SafeFileHandle snapshot, ref ProcessEntry entry);

    static int? StateOwner(RuntimeConfig config)
    {
        var path = Path.Combine(config.DataDir, "sessiond-owner.json");
        try
        {
            using var marker = JsonDocument.Parse(File.ReadAllBytes(path));
            var pid = marker.RootElement.GetProperty("pid").GetInt32();
            if (pid <= 0) throw new InvalidDataException($"Invalid PID in {path}. Verify state ownership before starting.");
            try { using var process = Process.GetProcessById(pid); return process.Id; }
            catch (ArgumentException) { return null; } // Upstream replaces stale markers itself.
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException($"Cannot verify {path}. Check sessiond ownership before starting.", ex);
        }
    }

    internal static void CheckConflicts(RuntimeConfig config, RuntimeConfig? running)
    {
        if (running?.Sid != config.Sid || !string.Equals(running?.DataDir, config.DataDir, StringComparison.OrdinalIgnoreCase)) running = null;
        if (running == null || !string.Equals(running.Pipe, config.Pipe, StringComparison.OrdinalIgnoreCase) || !Healthy(running, "sessiond").GetAwaiter().GetResult())
        {
            if (ReadOwner(config, "sessiond") != null)
                throw new InvalidOperationException($"A manager is already starting or running sessiond for {config.DataDir}. Stop it before reconfiguring.");
            CheckDaemon(config);
        }
        var web = running != null && running.Port == config.Port && Healthy(running, "server").GetAwaiter().GetResult()
            ? ReadOwner(running, "server") : null;
        CheckPort(config, web?.Pid);
    }

    static void CheckDaemon(RuntimeConfig config)
    {
        if (StateOwner(config) is int pid)
            throw new InvalidOperationException($"PID {pid} already owns {config.DataDir}. Stop that daemon first or choose a separate PI_WEB_DATA_DIR.");
        // A busy or inaccessible pipe is a conflict too. Only ERROR_FILE_NOT_FOUND is safe.
        if (WaitNamedPipe(config.Pipe, 1) || Marshal.GetLastWin32Error() != 2)
            throw new InvalidOperationException($"Session daemon pipe {config.Pipe} is in use or inaccessible. Stop the other instance or change PI_WEB_SESSIOND_SOCKET.");
    }

    static void CheckPort(RuntimeConfig config, int? allowedPid)
    {
        if (Listeners(config.Port).Any(pid => pid != allowedPid))
            throw new InvalidOperationException($"Port {config.Port} is in use. Stop the conflicting listener or set a different PI_WEB_PORT.");
    }

    public static async Task<bool> Healthy(RuntimeConfig config, string component)
    {
        if (component is not ("sessiond" or "server")) throw new ArgumentOutOfRangeException(nameof(component));
        var owner = ReadOwner(config, component);
        if (owner == null) return false;
        try
        {
            var daemon = component == "sessiond";
            using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(1) };
            Uri uri;
            if (daemon)
            {
                if (StateOwner(config) != owner.Pid) return false;
                handler.ConnectCallback = async (_, token) =>
                {
                    var pipe = new NamedPipeClientStream(".", config.Pipe[RuntimeConfig.PipePrefix.Length..], PipeDirection.InOut,
                        PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
                    try
                    {
                        await pipe.ConnectAsync(token);
                        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid) || pid != owner.Pid)
                            throw new IOException("Session daemon pipe is not owned by the managed child.");
                        return pipe;
                    }
                    catch { pipe.Dispose(); throw; }
                };
                uri = new Uri("http://localhost/health");
            }
            else
            {
                if (!Listeners(config.Port).SetEquals([owner.Pid]) || !await Healthy(config, "sessiond")) return false;
                var host = config.Host switch { "0.0.0.0" => "127.0.0.1", "::" => "::1", _ => config.Host };
                uri = new UriBuilder("http", host, config.Port, "/api/pi-web/version").Uri;
            }
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2), MaxResponseContentBufferSize = 1024 * 1024 };
            using var response = JsonDocument.Parse(await http.GetByteArrayAsync(uri));
            if (ReadOwner(config, component) != owner) return false;
            if (daemon) return response.RootElement.GetProperty("ok").GetBoolean() && StateOwner(config) == owner.Pid;
            var components = response.RootElement.GetProperty("components");
            return components.GetProperty("web").GetProperty("available").GetBoolean() &&
                components.GetProperty("sessiond").GetProperty("available").GetBoolean() && Listeners(config.Port).SetEquals([owner.Pid]);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException
            or InvalidOperationException or Win32Exception or UnauthorizedAccessException or InvalidDataException) { return false; }
    }

    // TCP_TABLE_OWNER_PID_LISTENER is a count followed by MIB_TCPROW_OWNER_PID or
    // MIB_TCP6ROW_OWNER_PID rows. Port fields occupy a DWORD but use network byte order.
    static HashSet<int> Listeners(int port)
    {
        var owners = new HashSet<int>();
        foreach (var (family, stride, portOffset) in new[] { (2, 24, 8), (23, 56, 20) })
        {
            byte[] table = [];
            var size = 0;
            int error;
            while ((error = GetExtendedTcpTable(table, ref size, false, family, 3, 0)) == 122) // ERROR_INSUFFICIENT_BUFFER
                table = new byte[size];
            if (error != 0) throw new Win32Exception(error, "Cannot verify TCP listener ownership.");
            var count = BitConverter.ToInt32(table, 0);
            for (int i = 0, offset = 4; i < count; i++, offset += stride)
            {
                var p = offset + portOffset;
                if ((table[p] << 8 | table[p + 1]) == port) owners.Add(BitConverter.ToInt32(table, offset + stride - 4));
            }
        }
        return owners;
    }

    sealed class ComponentLog(string path)
    {
        readonly Lock gate = new();
        public void Event(string text) => Write($"{DateTimeOffset.UtcNow:O} {text}{Environment.NewLine}");

        public async Task Drain(StreamReader reader)
        {
            var buffer = new char[4096];
            int n;
            while ((n = await reader.ReadAsync(buffer)) > 0) Write(new string(buffer, 0, n));
        }

        void Write(string text)
        {
            lock (gate)
            {
                try
                {
                    var file = new FileInfo(path);
                    if (file.Exists && file.Length >= 4 * 1024 * 1024) File.Move(path, path + ".1", overwrite: true);
                    File.AppendAllText(path, text, Encoding.UTF8);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A locked log or full disk must not block either redirected stream.
                    Console.Error.WriteLine($"Cannot write {path}: {ex.Message}");
                }
            }
        }
    }

    // Non-inheritable, kept open for the entire lifetime of this dedicated task/SCM host.
    static readonly Lazy<SafeFileHandle> HostJob = new(() =>
    {
        using var host = Process.GetCurrentProcess();
        var job = CreateKillJob();
        if (AssignProcessToJobObject(job, host.SafeHandle)) return job;
        var error = new Win32Exception(Marshal.GetLastWin32Error());
        job.Dispose();
        throw new InvalidOperationException($"Cannot attach the PI WEB host to a Windows job: {error.Message}", error);
    });

    static SafeFileHandle CreateKillJob()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION, Windows x64; all limits except LimitFlags are zero.
        var limits = new JobLimits { LimitFlags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if (SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<JobLimits>())) return job;
        var error = new Win32Exception(Marshal.GetLastWin32Error());
        job.Dispose();
        throw error;
    }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    struct JobLimits { [FieldOffset(16)] public uint LimitFlags; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref JobLimits limits, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool WaitNamedPipe(string name, int timeout);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);
    [DllImport("iphlpapi.dll")]
    static extern int GetExtendedTcpTable([Out] byte[] table, ref int size, bool sort, int family, int tableClass, int reserved);
}
