#Requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string] $Source, [switch] $KeepFixture, [switch] $Cached, [string] $ReleaseVersion)
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or $env:GITHUB_ACTIONS -ne 'true') { throw 'Run only on Windows in GitHub Actions.' }
$Source = (Resolve-Path -LiteralPath $Source).Path
# Node resolves each ancestor of its entrypoint. A second account cannot traverse the runner's private profile.
$root = if ($KeepFixture) { 'C:\PI WEB fixture' } else { Join-Path $env:SystemDrive "PI WEB baseline $([guid]::NewGuid())" }
if (!$Cached) { New-Item -ItemType Directory -Path $root | Out-Null }
$prefix = Join-Path $root 'npm prefix'
$package = Join-Path $prefix 'node_modules\@jmfederico\pi-web'
$node = (Get-Command node.exe -CommandType Application | Select-Object -First 1).Source
$gitBin = Join-Path $env:ProgramFiles 'Git\bin'

function Install-Preview {
    Push-Location -LiteralPath $Source
    try {
        if ($ReleaseVersion) {
            if ($ReleaseVersion -notmatch '\A\d+\.\d+\.\d+\z') { throw 'Specify an exact stable release version' }
            $archive = "@jmfederico/pi-web@$ReleaseVersion"
            Write-Host "Verifying registry release $archive"
        } else {
            npm.cmd pack --ignore-scripts --silent --pack-destination $root
            if ($LASTEXITCODE) { throw 'npm pack failed' }
            $archive = (Get-ChildItem -LiteralPath $root -Filter '*.tgz').FullName
        }
        $lock = Get-Content -LiteralPath package-lock.json -Raw | ConvertFrom-Json -AsHashtable
        $pi = $lock.packages['node_modules/@earendil-works/pi-coding-agent'].version
        if (!$pi) { throw 'Missing locked Pi SDK version' }
        npm.cmd install --global --prefix $prefix --allow-scripts=node-pty --no-audit --no-fund --prefer-offline --fetch-retries=1 $archive "@earendil-works/pi-coding-agent@$pi"
        if ($LASTEXITCODE) { throw 'Isolated preview install failed' }
    } finally { Pop-Location }
}

function Start-Component($mode, $component, $homeDir, $port) {
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.WorkingDirectory = $homeDir
    $start.RedirectStandardInput = $true
    $start.UseShellExecute = $false
    foreach ($key in @($start.Environment.Keys)) {
        if ($key -like 'PI_*') { [void]$start.Environment.Remove($key) }
    }
    $environment = @{
        HOME = $homeDir; USERPROFILE = $homeDir; PATH = "$prefix;$env:PATH"
        PI_CODING_AGENT_DIR = Join-Path $homeDir 'agent'
        PI_WEB_DATA_DIR = Join-Path $homeDir 'data'
        PI_WEB_CONFIG = Join-Path $homeDir 'config.json'
        PI_WEB_HOST = '127.0.0.1'; PI_WEB_PORT = [string]$port
        PI_WEB_OFFLINE = '1'; PI_OFFLINE = '1'; PI_WEB_SKIP_VERSION_CHECK = '1'
    }
    foreach ($key in $environment.Keys) { $start.Environment[$key] = $environment[$key] }
    if ($mode -eq 'foreground') {
        $start.FileName = Join-Path $PSHOME 'pwsh.exe'
        $arguments = '-NoProfile', '-NonInteractive', '-File', (Join-Path $PSScriptRoot '..\Start-PiWeb.ps1'), $component, '-ShutdownOnStdin'
    } else {
        $start.FileName = $node
        $entry = if ($component -eq 'server') { 'index.js' } else { 'sessiond.js' }
        $arguments = (Join-Path $package "dist\server\$entry"), '--shutdown-on-stdin'
        $start.Environment['PATH'] = "$gitBin;$prefix;$env:PATH"
        $start.Environment['SHELL'] = Join-Path $gitBin 'bash.exe'
    }
    foreach ($argument in $arguments) { $start.ArgumentList.Add($argument) }
    [Diagnostics.Process]::Start($start)
}

function Stop-Component($child) {
    try {
        if ($child.HasExited) { throw "Unexpected exit: $($child.ExitCode)" }
        $child.StandardInput.WriteLine()
        $child.StandardInput.Close()
        if (!$child.WaitForExit(15000)) { throw 'Graceful stop timed out' }
        if ($child.ExitCode) { throw "Shutdown failed: $($child.ExitCode)" }
    } finally {
        if (!$child.HasExited) { $child.Kill($true); [void]$child.WaitForExit(5000) }
        $child.Dispose()
    }
}

function Test-Launch($mode) {
    Write-Host "Checking $mode startup, web-to-daemon communication and graceful stop"
    $homeDir = [IO.Directory]::CreateDirectory((Join-Path $root $mode)).FullName
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    try { $port = $listener.LocalEndpoint.Port } finally { $listener.Stop() }
    $base = "http://127.0.0.1:$port"
    $daemon = Start-Component $mode sessiond $homeDir $port
    try {
        $web = Start-Component $mode server $homeDir $port
        try {
            $deadline = [DateTime]::UtcNow.AddSeconds(45)
            $request = @{ NoProxy = $true; ConnectionTimeoutSeconds = 3; OperationTimeoutSeconds = 5 }
            while ($true) {
                if ($daemon.HasExited -or $web.HasExited) { throw 'Component exited during startup' }
                try {
                    $version = Invoke-RestMethod "$base/api/pi-web/version" @request
                    if ($version.components.web.available -and $version.components.sessiond.available) { break }
                    $reason = $version.components.sessiond.error
                } catch { $reason = $_.Exception.Message }
                if ([DateTime]::UtcNow -ge $deadline) { throw "Readiness timeout: $reason" }
                Start-Sleep -Milliseconds 250
            }
            Invoke-WebRequest "$base/" @request | Out-Null
        } finally { Stop-Component $web }
    } finally { Stop-Component $daemon }
}

try {
    if (!$Cached) { Install-Preview }
    Test-Launch direct
    Test-Launch foreground
    Write-Host 'Checking Git Bash input/output through the installed node-pty binding'
    $start = [Diagnostics.ProcessStartInfo]::new($node)
    $start.ArgumentList.Add((Join-Path $PSScriptRoot 'terminal.cjs'))
    $start.ArgumentList.Add($package)
    $start.ArgumentList.Add((Join-Path $gitBin 'bash.exe'))
    $probe = [Diagnostics.Process]::Start($start)
    try {
        if (!$probe.WaitForExit(30000)) {
            $probe.Kill($true)
            throw 'Native terminal probe timed out'
        }
        if ($probe.ExitCode) { throw 'Native terminal probe failed' }
    } finally { $probe.Dispose() }
} finally {
    if (!$KeepFixture) { Remove-Item -LiteralPath $root -Recurse -Force }
}
