#Requires -Version 7.4
# Runs only as the disposable standard account created by WindowsLifecycle.ps1.
param([string] $Fixture)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if ($env:GITHUB_ACTIONS -ne 'true' -or $identity.Name -notlike '*\PiWebCI-*' -or
    ([Security.Principal.WindowsPrincipal]$identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Expected a disposable CI standard user'
}
$logDir = Join-Path $Fixture 'work'
Start-Transcript -Path (Join-Path $logDir 'user.log') | Out-Null
# CreateProcessWithLogonW can inherit the runner's environment even with LoadUserProfile.
$env:USERPROFILE = Get-ItemPropertyValue "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\$($identity.User.Value)" ProfileImagePath
$env:LOCALAPPDATA = Join-Path $env:USERPROFILE 'AppData\Local'
$env:APPDATA = Join-Path $env:USERPROFILE 'AppData\Roaming'
$env:HOME = $env:USERPROFILE
$env:TEMP = $env:TMP = $logDir
$env:PI_CODING_AGENT_DIR = Join-Path $logDir 'pi agent'
$env:PI_WEB_DATA_DIR = Join-Path $logDir 'user data'
$env:PI_WEB_CONFIG = Join-Path $logDir 'config.json'
$env:PI_WEB_PORT = '18504'
$env:PI_WEB_HOST = '127.0.0.1'
$env:PI_WEB_OFFLINE = $env:PI_OFFLINE = $env:PI_WEB_SKIP_VERSION_CHECK = '1'
$exe = Join-Path $env:LOCALAPPDATA 'Programs\PI WEB Windows\pi-web-windows.exe'
$config = Join-Path $env:LOCALAPPDATA 'PiWebWindows\user.json'
$task = "PI WEB Windows - $($identity.User.Value)"
function Msi($action, $version, $expected = 0) {
    $msi = Join-Path $Fixture "$version\PiWebWindows-user.msi"
    $log = Join-Path $logDir "$action-$version-$expected.log"
    Write-Host "User MSI $action $version"
    $p = Start-Process msiexec.exe -ArgumentList "/$action `"$msi`" /qn /norestart /l*v `"$log`"" -PassThru
    if (!$p.WaitForExit(150000)) { throw 'User MSI timed out' }
    if ($p.ExitCode -ne $expected) {
        Select-String -Path $log -Pattern 'Return value 3|Error [0-9]+|CustomAction .*returned' -Context 3,1
        throw "User MSI $action $version exited $($p.ExitCode), expected $expected"
    }
}
function Manager {
    Write-Host "Manager: $args"
    & $exe @args 2>&1 | ForEach-Object { Write-Host $_ }
    if ($LASTEXITCODE) { throw "Manager $args failed ($LASTEXITCODE)" }
}
function Daemon {
    $processes = @(Get-CimInstance Win32_Process -Filter "Name='node.exe'" | Where-Object { $_.CommandLine -like '*dist*server*sessiond.js*--shutdown-on-stdin*' })
    if ($processes.Count -ne 1) { throw "Expected one daemon; found $($processes.Count)" }
    $processes[0].ProcessId
}
try {
    Write-Host "Standard user $($identity.Name), session $([Diagnostics.Process]::GetCurrentProcess().SessionId)"
    Msi i v1
    $installed = Get-ItemPropertyValue 'HKCU:\Software\CompN3rd\PiWebWindows' InstallDir
    Write-Host "User package path: $installed; expected executable: $exe"
    if (!(Test-Path $exe)) { throw 'User MSI did not install into the expected profile' }
    if (Test-Path $config) { throw 'Expected pending user install without prerequisites' }
    & $exe status
    if ($LASTEXITCODE -ne 1) { throw 'Unconfigured install should not report ready' }
    $env:PATH = "$Fixture\npm prefix;$env:PATH"
    New-Item -ItemType Directory -Force $env:PI_CODING_AGENT_DIR | Out-Null
    Manager doctor
    $occupied = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, [int]$env:PI_WEB_PORT)
    $occupied.Start()
    try {
        & $exe activate
        if ($LASTEXITCODE -ne 1 -or (Test-Path $config)) { throw 'Activation must reject a port conflict without leaving settings' }
    } finally { $occupied.Stop() }
    Manager activate
    Manager status
    $daemon = Daemon
    Manager doctor
    Manager activate
    Manager restart --web-only
    if ((Daemon) -ne $daemon) { throw 'Web restart or repeated activation replaced the daemon' }
    $marker = Join-Path $env:PI_WEB_DATA_DIR 'sessiond-owner.json'
    if ((Get-Content $marker -Raw | ConvertFrom-Json).pid -ne $daemon) { throw 'Refusing to stop a non-fixture daemon' }
    Stop-Process -Id $daemon -Force
    $deadline = [DateTime]::UtcNow.AddSeconds(35)
    do {
        Start-Sleep -Seconds 2
        & $exe status
        if ($LASTEXITCODE -eq 0) { break }
    } while ([DateTime]::UtcNow -lt $deadline)
    if ($LASTEXITCODE -or (Daemon) -eq $daemon) { throw 'No daemon crash recovery' }
    $registration = (New-Object -ComObject Schedule.Service)
    $registration.Connect()
    $definition = $registration.GetFolder('\').GetTask($task).Definition
    if ($definition.Principal.LogonType -ne 3 -or $definition.Principal.RunLevel -ne 0 -or $definition.Triggers.Item(1).Type -ne 9) {
        throw 'Expected a least-privilege interactive logon task'
    }
    Msi i v2 1603
    Manager status
    Manager stop
    Msi i v2
    Manager start
    Manager status
    Manager stop
    Manager repair
    Manager status
    Copy-Item $config (Join-Path $logDir 'service-fixture.json')
    Msi x v2
    foreach ($path in $exe, $config, $env:PI_WEB_DATA_DIR) { Write-Host "After removal: $path present=$(Test-Path $path)" }
    if ((Test-Path $exe) -or (Test-Path $config) -or !(Test-Path $env:PI_WEB_DATA_DIR)) { throw 'User removal failed or deleted PI WEB data' }
    if (@($registration.GetFolder('\').GetTasks(1) | Where-Object Name -eq $task).Count) { throw 'Orphan sign-in task' }
    # MSI activation runs with the profile's persistent environment, not this shell's temporary PATH.
    foreach ($key in 'PI_WEB_PORT','PI_WEB_HOST','PI_WEB_CONFIG','PI_WEB_DATA_DIR','PI_CODING_AGENT_DIR','PI_WEB_OFFLINE','PI_OFFLINE','PI_WEB_SKIP_VERSION_CHECK') {
        [Environment]::SetEnvironmentVariable($key, [Environment]::GetEnvironmentVariable($key), 'User')
    }
    [Environment]::SetEnvironmentVariable('PATH', "$Fixture\npm prefix;$(Split-Path (Get-Command node.exe | Select-Object -First 1).Source)", 'User')
    Msi i v1
    Manager status
    Msi x v1
    Write-Host 'User lifecycle passed'
} catch { Write-Host ($_ | Out-String); exit 1 } finally { Stop-Transcript | Out-Null }
