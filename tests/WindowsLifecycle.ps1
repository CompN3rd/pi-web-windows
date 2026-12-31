#Requires -Version 7.4
param([Parameter(Mandatory)][string]$Fixture, [Parameter(Mandatory)][string]$Packages)
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or $env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'Only run on a disposable GitHub-hosted Windows runner.'
}
$account = 'PiWebCI-' + [Guid]::NewGuid().ToString('N').Substring(0,8)
$secret = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)) + 'aA1!'
$password = ConvertTo-SecureString $secret -AsPlainText -Force
# Windows Server defaults to managed-only MSI installs. Exercise the normal Windows
# desktop policy only on this disposable VM; neither installer changes system policy.
$policy = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Installer'
$original = Get-ItemPropertyValue $policy DisableMSI -ErrorAction SilentlyContinue
$user = New-LocalUser -Name $account -Password $password
try {
    if ($null -eq $original -and (Get-CimInstance Win32_OperatingSystem).ProductType -ne 1) {
        if (!(Test-Path $policy)) { New-Item $policy -Force | Out-Null }
        New-ItemProperty $policy DisableMSI -Value 0 -PropertyType DWord | Out-Null
    }
    if ($user.SID -notin (Get-LocalGroupMember -SID 'S-1-5-32-545').SID) {
        Add-LocalGroupMember -SID 'S-1-5-32-545' -Member $user
    }
    $work = New-Item -ItemType Directory -Path (Join-Path $Fixture 'work')
    foreach ($v in 'v1','v2') { Copy-Item (Join-Path $Packages $v) -Destination $Fixture -Recurse }
    Copy-Item (Join-Path $PSScriptRoot 'UserLifecycle.ps1') -Destination $Fixture
    $sid = $user.SID.Value
    icacls.exe $Fixture /grant "*${sid}:(OI)(CI)RX" | Out-Null
    if ($LASTEXITCODE) { throw 'Fixture permissions failed' }
    icacls.exe $work.FullName /grant "*${sid}:(OI)(CI)M" | Out-Null
    if ($LASTEXITCODE) { throw 'Working directory permissions failed' }
    $credentials = [PSCredential]::new("$env:COMPUTERNAME\$account", $password)
    $p = Start-Process (Join-Path $PSHOME 'pwsh.exe') -Credential $credentials -LoadUserProfile `
        -WorkingDirectory $Fixture -ArgumentList "-NoProfile -NonInteractive -File `"$Fixture\UserLifecycle.ps1`" -Fixture `"$Fixture`"" -PassThru
    $transcript = Join-Path $work.FullName 'user.log'
    $deadline = [DateTime]::UtcNow.AddMinutes(6)
    while (!$p.WaitForExit(15000)) {
        if (Test-Path $transcript) { Get-Content $transcript -Tail 5 }
        Get-Process -Name 'pi-web-windows','node','msiexec' -ErrorAction SilentlyContinue | ForEach-Object { Write-Host "$($_.Name) pid=$($_.Id) session=$($_.SessionId)" }
        Get-ChildItem (Join-Path $work.FullName 'user data\windows-manager') -Filter '*.log' -ErrorAction SilentlyContinue | ForEach-Object { Get-Content $_ -Tail 2 }
        if ([DateTime]::UtcNow -gt $deadline) { $p.Kill($true); throw 'User lifecycle timed out' }
    }
    if (Test-Path $transcript) { Get-Content $transcript -Tail 100 }
    if ($p.ExitCode) {
        Get-ChildItem $work.FullName -Filter '*.log' | Where-Object Name -ne 'user.log' | ForEach-Object {
            Select-String -Path $_.FullName -Pattern 'DisableMSI|policy prohibits|Return value 3|ManagerInstallDir =|CustomAction .*returned|: Activate\.|LocalAppDataFolder =' | Select-Object -Last 12 | ForEach-Object { Write-Host $_.Line }
        }
        Get-ChildItem (Join-Path $work.FullName 'user data\windows-manager') -Filter '*.log' -ErrorAction SilentlyContinue | ForEach-Object { Get-Content $_ -Tail 10 }
        Get-ChildItem $work.FullName -Filter '*-v*-*.log' | ForEach-Object {
            Select-String -Path $_.FullName -Pattern 'WIX_UPGRADE_DETECTED|UPGRADINGPRODUCTCODE|PreflightUpgrade|Cleanup|FileRemove|RemoveFiles|in use|disallowing|Component: Manager' | ForEach-Object { Write-Host $_.Line }
        }
        if (!(Test-Path (Join-Path $work.FullName 'service-fixture.json'))) { throw "User lifecycle failed ($($p.ExitCode))" }
    }
    & (Join-Path $PSScriptRoot 'MachineLifecycle.ps1') -Packages $Packages -Sid $sid -Password $password -Config (Join-Path $work.FullName 'service-fixture.json')
    if ($p.ExitCode) { throw "User lifecycle failed ($($p.ExitCode))" }
} finally {
    if ($null -eq $original) { Remove-ItemProperty $policy DisableMSI -ErrorAction SilentlyContinue }
    Remove-LocalUser -SID $user.SID
    $password.Dispose()
}
