#Requires -Version 7.4
param([string]$Packages, [string]$Config, [Security.SecureString]$Password, [string]$Sid)
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or $env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'Only run on a disposable GitHub-hosted Windows runner.'
}
$cli = Join-Path $env:ProgramFiles 'PI WEB Windows\pi-web-windows.exe'
$names = 'PiWebSessiond','PiWebServer'
if (Test-Path $cli) { throw 'Refusing to overwrite an existing installation' }
function Assert-Removed {
    if (Get-Service -Name $names -ErrorAction SilentlyContinue) { throw 'Unexpected PI WEB service registration' }
}
function MachineMsi($action, $version, $expected = 0) {
    $file = Join-Path $Packages "$version\PiWebWindows-machine.msi"
    $log = Join-Path $env:RUNNER_TEMP "machine-$action-$version.log"
    $p = Start-Process msiexec.exe -ArgumentList "/$action `"$file`" /qn /norestart /l*v `"$log`"" -Wait -PassThru
    if ($p.ExitCode -ne $expected) {
        Select-String -Path $log -Pattern 'Return value 3|Error [0-9]+|CustomAction .*returned' -Context 3,1
        throw "Machine MSI $action $version exited $($p.ExitCode), expected $expected"
    }
}
function Register([Security.SecureString]$Credential) {
    $start = [Diagnostics.ProcessStartInfo]::new($cli)
    $start.RedirectStandardInput = $true
    $start.UseShellExecute = $false
    $start.ArgumentList.Add('register-service')
    $start.ArgumentList.Add($Sid)
    $start.ArgumentList.Add([Convert]::ToBase64String([IO.File]::ReadAllBytes($Config)))
    $p = [Diagnostics.Process]::Start($start)
    try {
        $p.StandardInput.WriteLine([Net.NetworkCredential]::new('', $Credential).Password)
        $p.StandardInput.Close()
        if (!$p.WaitForExit(150000)) { throw 'Timed out during privileged registration' }
        $p.ExitCode
    } finally { $p.Dispose() }
}
function OwnerCommand([string]$Command) {
    $name = ([Security.Principal.SecurityIdentifier]::new($Sid)).Translate([Security.Principal.NTAccount]).Value
    $owner = [PSCredential]::new($name, $Password)
    $p = Start-Process $cli -ArgumentList $Command -Credential $owner -LoadUserProfile -WorkingDirectory $env:SystemRoot -PassThru
    if (!$p.WaitForExit(90000) -or $p.ExitCode) { throw "Owner command failed: $Command ($($p.ExitCode))" }
    Write-Host "Service owner command passed: $Command"
}
function ServicePid($name) { (Get-CimInstance Win32_Service -Filter "Name='$name'").ProcessId }
function Check-Identity {
    foreach ($name in $names) {
        $service = Get-CimInstance Win32_Service -Filter "Name='$name'"
        if ($service.StartMode -ne 'Auto' -or $service.State -ne 'Running') { throw "$name not automatically started" }
        $hostProcess = Get-CimInstance Win32_Process -Filter "ProcessId=$($service.ProcessId)"
        $node = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($service.ProcessId) and Name='node.exe'")
        if ($node.Count -ne 1) { throw "$name expected one Node child" }
        foreach ($process in $hostProcess, $node[0]) {
            if ((Invoke-CimMethod -InputObject $process -MethodName GetOwnerSid).Sid -ne $Sid) { throw "$name ran under wrong account" }
        }
        Write-Host "$name and Node child verified under disposable service account"
    }
}
Assert-Removed
MachineMsi i v1
Assert-Removed
if ((Register (ConvertTo-SecureString ([guid]::NewGuid().ToString()) -AsPlainText -Force)) -eq 0) { throw 'Wrong password accepted' }
Assert-Removed
if ((Register $Password) -ne 0) {
    Get-ChildItem (Join-Path (Split-Path $Config) 'user data\windows-manager') -Filter '*.log' | ForEach-Object { Get-Content $_ -Tail 8 }
    throw 'Service configuration failed'
}
Check-Identity
OwnerCommand status
$originalDaemon = ServicePid PiWebSessiond
OwnerCommand 'restart --web-only'
if ((ServicePid PiWebSessiond) -ne $originalDaemon) { throw 'Web restart interrupted the service daemon' }
# Crash only the verified Node child of this test's server. Its SCM host must request recovery.
$originalWeb = ServicePid PiWebServer
$child = Get-CimInstance Win32_Process -Filter "ParentProcessId=$originalWeb and Name='node.exe'"
if (!$child -or (Invoke-CimMethod -InputObject $child -MethodName GetOwnerSid).Sid -ne $Sid) { throw 'Not the test web child' }
Stop-Process -Id $child.ProcessId -Force
$limit = [DateTime]::UtcNow.AddSeconds(60)
do {
    Start-Sleep -Seconds 2
    if ([DateTime]::UtcNow -gt $limit) { throw 'Timed out waiting for SCM recovery' }
} until ((ServicePid PiWebServer) -ne $originalWeb -and (Get-Service PiWebServer).Status -eq 'Running')
if ((ServicePid PiWebSessiond) -ne $originalDaemon) { throw 'Web crash interrupted the daemon' }
OwnerCommand status
MachineMsi i v2 1603
Check-Identity
OwnerCommand stop
MachineMsi i v2
OwnerCommand start
Check-Identity
MachineMsi x v2
Assert-Removed
if (Test-Path $cli) { throw 'Machine executable still installed' }
