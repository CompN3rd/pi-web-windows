using System.Diagnostics;
using System.Net;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

internal sealed record RuntimeConfig(
    string Sid, string Profile, string Node, string NodeVersion, string Npm, string Pi, string PiPackage,
    string Git, string GitBin, string Package, string AgentDir, string ConfigPath, string DataDir,
    string Pipe, string Host, int Port, Dictionary<string, string> Overrides)
{
    [JsonIgnore] public string LogDir => Path.Combine(DataDir, "windows-manager");
    internal const string PipePrefix = @"\\.\pipe\";

    // Only deployment selectors and non-secret runtime switches belong in the plan.
    // In particular, never persist PATH, provider credentials or arbitrary plugin settings.
    static readonly string[] PathOverrides = ["PI_WEB_DEFAULTS_CONFIG", "PI_WEB_SESSION_ARCHIVE_DIR", "PI_CODING_AGENT_SESSION_DIR"];
    static readonly string[] Switches = ["PI_WEB_OFFLINE", "PI_WEB_SKIP_VERSION_CHECK", "PI_OFFLINE", "PI_SKIP_VERSION_CHECK",
        "PI_WEB_ALLOWED_HOSTS", "PI_WEB_HOST_ACCESS", "PI_WEB_LOG_LEVEL", "PI_WEB_HTTP_ACCESS_LOG"];

    internal static string CurrentSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User == null || identity.IsSystem || identity.IsAnonymous ||
            identity.User.IsWellKnown(WellKnownSidType.LocalServiceSid) || identity.User.IsWellKnown(WellKnownSidType.NetworkServiceSid) ||
            new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("Run PI WEB under the intended user account without elevation.");
        return identity.User.Value;
    }

    public static RuntimeConfig Discover() => Discover(null);

    public static RuntimeConfig Discover(RuntimeConfig? running)
    {
        var sid = CurrentSid();
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!Directory.Exists(profile)) throw new InvalidOperationException("Sign in with a loaded Windows user profile before configuring PI WEB.");
        if (new[] { "PI_WEB_SESSIOND_PORT", "PI_WEB_SESSIOND_HOST", "PI_WEB_SESSIOND_URL" }.Any(key => Env(key) != null))
            throw new InvalidOperationException("Unset PI_WEB_SESSIOND_PORT, PI_WEB_SESSIOND_HOST and PI_WEB_SESSIOND_URL. Managed sessiond requires a local named pipe.");

        var search = (Env("PATH") ?? "").Split(';').Select(p => p.Trim().Trim('"')).Where(Path.IsPathFullyQualified).ToArray();
        string Find(string name, string remedy) => search.Select(dir => Path.GetFullPath(Path.Combine(dir, name))).FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException($"Missing {name} on PATH. {remedy}");
        var git = Find("git.exe", "Install Git for Windows and add it to PATH.");
        var gitBin = new[] { Path.GetFullPath(Path.Combine(git, "..", "..", "bin")),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin") }
            .FirstOrDefault(dir => File.Exists(Path.Combine(dir, "bash.exe")) && File.Exists(Path.Combine(dir, "sh.exe")))
            ?? throw new FileNotFoundException("Install Git Bash with bash.exe and sh.exe.");
        var node = Find("node.exe", "Install Node.js 22.19.0 or newer.");
        var npm = Find("npm.cmd", "Install npm and add it to PATH.");
        var pi = Find("pi.cmd", "Install Pi under this account and add its npm prefix to PATH.");
        var launcher = Find("pi-web-sessiond.cmd", "Install @jmfederico/pi-web with node-pty enabled and add the global npm prefix to PATH.");
        var package = ResolvePackage(launcher);
        var minimum = MinimumNode(package);
        var result = Probe<string[]>(node, "console.log(JSON.stringify([process.versions.node,require('node:fs').realpathSync.native(process.execPath)]))", 5000);
        if (result is not [var version, var executable] || !Version.TryParse(version, out var actual) || actual < minimum || !File.Exists(executable))
            throw new InvalidOperationException($"Install Node.js >= {minimum} and check the active version manager shim at {node}.");

        var overrides = new Dictionary<string, string>();
        foreach (var key in Switches)
            if (Env(key) is string value) overrides.Add(key, value);
        foreach (var key in PathOverrides)
            if (Env(key) is string value) overrides.Add(key, Path.GetFullPath(value));
        if (Env("PI_WEB_AGENT_SESSION_DIR") is string sessionDir)
            overrides["PI_CODING_AGENT_SESSION_DIR"] = Path.GetFullPath(sessionDir);

        var settings = Probe<Settings>(executable, SettingsProbe, 25000, package, Path.Combine(gitBin, "bash.exe"));
        var config = new RuntimeConfig(sid, profile, executable, version, npm, pi, settings.PiPackage, git, gitBin,
            package, settings.AgentDir, settings.ConfigPath, settings.DataDir, settings.Pipe, settings.Host, settings.Port, overrides);
        config.Validate();
        config.CheckPaths();
        RuntimeHost.CheckConflicts(config, running);
        return config;
    }

    static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

    sealed record Settings(string AgentDir, string PiPackage, string ConfigPath, string DataDir, string Pipe, string Host, int Port);

    // Resolve upstream's own defaults, aliases and Windows pipe identity. Do not call
    // loadPiWebConfig: its legacy config migration can write files during doctor.
    const string SettingsProbe = """
        const [root, bash] = process.argv.slice(1);
        const { join, resolve } = require('node:path');
        const load = name => import(require('node:url').pathToFileURL(join(root, 'dist', name + '.js')).href);
        async function check() {
          const c = await load('config');
          const { readConfigDocument } = await load('configFileStorage');
          const { sessiondSocketPath } = await load('sessiond/config');
          const { selectPiRuntimePackageDir, stablePiPackageSelection } = await load('piRuntime');
          const read = path => {
            const { content, record } = readConfigDocument(path);
            if (content === undefined && path === defaults) throw Error('Missing PI_WEB_DEFAULTS_CONFIG: ' + path);
            delete record.sessionNaming;
            return c.parsePiWebConfig(record, path);
          };
          const defaults = process.env.PI_WEB_DEFAULTS_CONFIG && resolve(process.env.PI_WEB_DEFAULTS_CONFIG);
          const path = resolve(c.piWebConfigPath());
          const { config } = c.resolveEffectivePiWebConfig({ path, config: read(path), defaultsConfig: defaults ? read(defaults) : {} });
          const settings = { AgentDir: config.agent.dir, PiPackage: stablePiPackageSelection(await selectPiRuntimePackageDir()),
            ConfigPath: path, DataDir: c.piWebDataDir(), Pipe: sessiondSocketPath(), Host: config.host ?? '127.0.0.1', Port: config.port ?? 8504 };
          const pty = require('node:module').createRequire(join(root, 'package.json'))('node-pty');
          const terminal = pty.spawn(bash, ['--noprofile', '--norc', '-c', 'echo READY; read -r line; echo PI_WEB_PTY_OK'],
            { cwd: root, env: { ...process.env, BASH_ENV: '', SHELL: bash } });
          let output = '';
          let ready = false;
          terminal.onData(data => {
            output += data;
            if (!ready && output.includes('READY')) { ready = true; terminal.write('continue\r'); }
          });
          terminal.onExit(({ exitCode }) => {
            if (!ready || exitCode !== 0 || !output.includes('PI_WEB_PTY_OK')) throw Error('Git Bash terminal probe failed');
            process.stdout.write(JSON.stringify(settings), () => process.exit(0));
          });
        }
        check().catch(error => { console.error(error.message); process.exitCode = 1; });
        """;

    static T Probe<T>(string node, string script, int timeout, params string[] args) where T : class
    {
        var start = new ProcessStartInfo(node) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        start.Environment.Remove("NODE_OPTIONS");
        start.ArgumentList.Add("-e");
        start.ArgumentList.Add(script);
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var probe = Process.Start(start)!;
        var output = probe.StandardOutput.ReadToEndAsync();
        var errors = probe.StandardError.ReadToEndAsync();
        if (!probe.WaitForExit(timeout))
        {
            probe.Kill(entireProcessTree: true);
            throw new TimeoutException($"Node probe timed out at {node}. Check Node, Git Bash and the installed node-pty binding.");
        }
        Task.WhenAll(output, errors).WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        if (probe.ExitCode != 0)
            throw new InvalidOperationException($"Node probe failed at {node}: {errors.Result.Trim()}\nCheck Pi and PI WEB configuration; for native module errors reinstall @jmfederico/pi-web with --allow-scripts=node-pty.");
        return JsonSerializer.Deserialize<T>(output.Result) ?? throw new InvalidDataException($"Invalid Node probe response at {node}.");
    }

    internal string Entry(string component) => Path.Combine(Package, "dist", "server", component switch
    {
        "sessiond" => "sessiond.js", "server" => "index.js", _ => throw new ArgumentOutOfRangeException(nameof(component))
    });

    internal void CheckPaths()
    {
        foreach (var path in new[] { Node, Npm, Pi, Git, Path.Combine(GitBin, "bash.exe"), Path.Combine(GitBin, "sh.exe"), Entry("sessiond"), Entry("server") })
            if (!File.Exists(path)) throw new FileNotFoundException($"Missing {path}. Restore the installation and run repair.");
        if (!Directory.Exists(Profile)) throw new DirectoryNotFoundException($"Load the configured user's profile at {Profile}.");
        if (!Directory.Exists(AgentDir)) throw new DirectoryNotFoundException($"Configure Pi under this account or set PI_CODING_AGENT_DIR. Missing {AgentDir}.");
        if (!Directory.Exists(PiPackage)) throw new DirectoryNotFoundException($"Restore the Pi SDK at {PiPackage} and run repair.");
        if (File.Exists(DataDir)) throw new InvalidDataException($"PI_WEB_DATA_DIR must be a directory: {DataDir}.");
    }

    void Validate()
    {
        if (string.IsNullOrEmpty(Sid) || !Version.TryParse(NodeVersion, out _) || Overrides == null ||
            Overrides.Keys.Any(key => !Switches.Contains(key) && !PathOverrides.Contains(key)) ||
            Overrides.Values.Any(value => string.IsNullOrEmpty(value) || value.Contains('\0')))
            throw new InvalidDataException("Invalid manager settings. Run repair under the configured user.");
        foreach (var value in new[] { Profile, Node, Npm, Pi, PiPackage, Git, GitBin, Package, AgentDir, ConfigPath, DataDir }
            .Concat(Overrides.Where(p => PathOverrides.Contains(p.Key)).Select(p => p.Value)))
            if (string.IsNullOrEmpty(value) || !Path.IsPathFullyQualified(value) || value.Contains('\0'))
                throw new InvalidDataException("Manager paths must be absolute. Run repair.");
        if (string.IsNullOrEmpty(Pipe) || !Pipe.StartsWith(PipePrefix, StringComparison.OrdinalIgnoreCase) ||
            Pipe.Length <= PipePrefix.Length || Pipe.Length > 256 || Pipe[PipePrefix.Length..].IndexOfAny(['\\', '/', '\0', ':']) >= 0)
            throw new InvalidDataException(@"PI_WEB_SESSIOND_SOCKET must be a local \\.\pipe\name.");
        if (Port is < 1 or > 65535 || (!string.Equals(Host, "localhost", StringComparison.OrdinalIgnoreCase) && !IPAddress.TryParse(Host, out _)))
            throw new InvalidDataException("Set PI_WEB_HOST to an IP address or localhost and PI_WEB_PORT to 1–65535.");
    }

    internal ProcessStartInfo Launch(string component)
    {
        var start = new ProcessStartInfo(Node) { WorkingDirectory = Profile, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Entry(component));
        start.ArgumentList.Add("--shutdown-on-stdin");
        var env = start.Environment;
        foreach (var key in env.Keys.Where(k => k.StartsWith("PI_WEB_", StringComparison.OrdinalIgnoreCase)).ToArray()) env.Remove(key);
        foreach (var key in new[] { "NODE_OPTIONS", "PORT", "PI_CODING_AGENT_SESSION_DIR", "PI_OFFLINE", "PI_SKIP_VERSION_CHECK" }) env.Remove(key);
        foreach (var pair in Overrides) env[pair.Key] = pair.Value;
        env["HOME"] = env["USERPROFILE"] = Profile;
        env["PI_WEB_DATA_DIR"] = DataDir;
        env["PI_WEB_CONFIG"] = ConfigPath;
        env["PI_WEB_SESSIOND_SOCKET"] = Pipe;
        env["PI_WEB_HOST"] = Host;
        env["PI_WEB_PORT"] = Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        env["PI_CODING_AGENT_DIR"] = AgentDir;
        env["PI_WEB_PI_PACKAGE_DIR"] = PiPackage;
        env["SHELL"] = Path.Combine(GitBin, "bash.exe");
        env["PATH"] = string.Join(";", Path.GetDirectoryName(Node), GitBin, Path.GetDirectoryName(Git), Path.GetDirectoryName(Pi),
            Path.GetDirectoryName(Npm), Env("PATH"));
        return start;
    }

    public void Save(string path)
    {
        Validate();
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, this);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public static RuntimeConfig Load(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var config = JsonSerializer.Deserialize<RuntimeConfig>(stream) ?? throw new InvalidDataException($"Empty manager settings at {path}. Run repair.");
        config.Validate();
        return config;
    }

    static Version MinimumNode(string package)
    {
        var path = Path.Combine(package, "package.json");
        using var manifest = JsonDocument.Parse(File.ReadAllText(path));
        var root = manifest.RootElement;
        if (!root.TryGetProperty("name", out var name) || name.GetString() != "@jmfederico/pi-web" ||
            !root.TryGetProperty("engines", out var engines) || !engines.TryGetProperty("node", out var requirement) ||
            requirement.GetString() is not string range || !range.StartsWith(">=", StringComparison.Ordinal) || !Version.TryParse(range[2..], out var floor))
            throw new InvalidDataException($"Cannot verify PI WEB and its Node requirement at {path}. Reinstall @jmfederico/pi-web.");
        var minimum = new Version(22, 19, 0);
        return floor > minimum ? floor : minimum;
    }

    // Read generated npm/pnpm shims as data. Never execute a batch file to discover its target.
    static string ResolvePackage(string launcher)
    {
        var bin = Path.GetDirectoryName(launcher)!;
        const string suffix = @"\dist\bin\pi-web-sessiond.sh";
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in File.ReadAllText(launcher).Split('"'))
        {
            var path = token.Replace('/', '\\');
            if (!path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            var relative = path[..^suffix.Length];
            if (!relative.StartsWith("%~dp0", StringComparison.OrdinalIgnoreCase) &&
                !relative.StartsWith("%dp0%", StringComparison.OrdinalIgnoreCase)) continue;
            relative = relative[5..].TrimStart('\\');
            if (relative.Contains('%') || relative.Contains(':')) continue;
            targets.Add(Path.GetFullPath(relative, bin));
        }
        return targets.Count switch
        {
            0 => Path.Combine(bin, "node_modules", "@jmfederico", "pi-web"),
            1 => targets.Single(),
            _ => throw new InvalidDataException("Ambiguous PI WEB launcher targets")
        };
    }
}
