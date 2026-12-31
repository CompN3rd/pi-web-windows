# Run one PI WEB component in the foreground. Start the daemon first.
[CmdletBinding()]
param(
    [Parameter(Mandatory, Position = 0)]
    [ValidateSet('sessiond', 'server')]
    [string] $Component,

    [string] $GitBin = (Join-Path $env:ProgramFiles 'Git\bin'),

    # For supervision with a redirected stdin pipe; interactive use keeps Ctrl+C.
    [switch] $ShutdownOnStdin
)

$ErrorActionPreference = 'Stop'
$oldPath = $env:Path
$oldShell = $env:SHELL
try {
    foreach ($tool in 'sh.exe', 'bash.exe') {
        if (!(Test-Path -LiteralPath (Join-Path $GitBin $tool) -PathType Leaf)) {
            throw "Missing $tool in $GitBin. Install Git for Windows or specify -GitBin."
        }
    }
    $env:Path = "$GitBin;$oldPath"
    $env:SHELL = Join-Path $GitBin 'bash.exe'
    $launcher = Get-Command "pi-web-$Component.cmd" -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (!$launcher) { throw 'Install @jmfederico/pi-web and add the global npm prefix to PATH.' }
    if ($ShutdownOnStdin) { & $launcher.Source --shutdown-on-stdin }
    else { & $launcher.Source }
    if ($LASTEXITCODE -ne 0) { throw "PI WEB $Component exited with code $LASTEXITCODE." }
} finally {
    $env:Path = $oldPath
    $env:SHELL = $oldShell
}
