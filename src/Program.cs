using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json;

if (args is not ["doctor"])
{
    Console.Error.WriteLine("Usage: pi-web-windows doctor");
    return 2;
}

using var identity = WindowsIdentity.GetCurrent();
if (identity.IsSystem || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
{
    Console.Error.WriteLine("Run doctor in the intended user's unelevated PowerShell session.");
    return 2;
}

Console.WriteLine($"Runtime prerequisites for {identity.Name} (no startup registration checks yet)");
var failures = 0;
var search = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')
    .Select(p => p.Trim().Trim('"')).Where(Path.IsPathFullyQualified).ToArray();
string? Find(string name) => search.Select(dir => Path.Combine(dir, name)).FirstOrDefault(File.Exists);
void Check(bool ok, string description)
{
    Console.WriteLine($"{(ok ? "OK" : "MISSING")}  {description}");
    if (!ok) failures++;
}

var git = Find("git.exe");
Check(git != null, git ?? "Install Git for Windows and add git.exe to PATH.");
var gitDirs = new List<string>();
if (git != null) gitDirs.Add(Path.GetFullPath(Path.Combine(git, "..", "..", "bin")));
gitDirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin"));
var gitBin = gitDirs.FirstOrDefault(dir => File.Exists(Path.Combine(dir, "bash.exe")) && File.Exists(Path.Combine(dir, "sh.exe")));
Check(gitBin != null, gitBin ?? "Install Git Bash with bash.exe and sh.exe.");

var node = Find("node.exe");
Check(node != null, node ?? "Install Node.js 22.19.0 or newer and add it to PATH.");
var npm = Find("npm.cmd");
Check(npm != null, npm ?? "Install npm and add npm.cmd to PATH.");
var pi = Find("pi.cmd");
Check(pi != null, pi ?? "Install Pi under this account and add its npm prefix to PATH.");
var launcher = Find("pi-web-sessiond.cmd");
Check(launcher != null, launcher ?? "Install @jmfederico/pi-web with node-pty enabled and add the global npm prefix to PATH.");
var minimum = new Version(22, 19, 0);
if (launcher != null)
{
    string package;
    try { package = ResolvePackage(launcher); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
    {
        Check(false, $"Cannot resolve PI WEB launcher: {ex.Message}");
        return 1;
    }
    Console.WriteLine($"PI WEB package: {package}");
    foreach (var entry in new[] { "sessiond.js", "index.js" })
    {
        var path = Path.Combine(package, "dist", "server", entry);
        Check(File.Exists(path), path);
    }
    try
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(package, "package.json")));
        if (manifest.RootElement.GetProperty("name").GetString() != "@jmfederico/pi-web")
            throw new InvalidDataException("Unexpected package name");
        var range = manifest.RootElement.GetProperty("engines").GetProperty("node").GetString();
        if (range == null || !range.StartsWith(">=", StringComparison.Ordinal) || !Version.TryParse(range[2..], out var floor))
            throw new InvalidDataException($"Unsupported Node requirement: {range}");
        if (floor > minimum) minimum = floor;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException or InvalidDataException)
    {
        Check(false, $"Cannot verify PI WEB manifest: {ex.Message}");
    }
}
if (node != null)
{
    var start = new ProcessStartInfo(node) { UseShellExecute = false, RedirectStandardOutput = true };
    start.Environment.Remove("NODE_OPTIONS");
    start.ArgumentList.Add("-p");
    start.ArgumentList.Add("JSON.stringify([process.versions.node,require('node:fs').realpathSync.native(process.execPath)])");
    try
    {
        using var probe = Process.Start(start)!;
        var output = probe.StandardOutput.ReadToEndAsync();
        if (!probe.WaitForExit(5000))
        {
            probe.Kill(entireProcessTree: true);
            throw new TimeoutException("Node probe timed out");
        }
        var result = JsonSerializer.Deserialize<string[]>(await output.WaitAsync(TimeSpan.FromSeconds(2)));
        if (probe.ExitCode != 0 || result is not [var version, var executable] || !Version.TryParse(version, out var actual))
            throw new InvalidDataException("Invalid Node probe response");
        Check(actual >= minimum && File.Exists(executable), $"Node {actual} at {executable} (requires >= {minimum})");
    }
    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or JsonException or InvalidDataException or TimeoutException or InvalidOperationException)
    {
        Check(false, $"Cannot verify Node: {ex.Message}");
    }
}
return failures == 0 ? 0 : 1;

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
