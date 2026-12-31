#Requires -Version 7.4
param([Parameter(Mandatory)][string]$Fixture, [Parameter(Mandatory)][string]$Packages)
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or $env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'Only run on a disposable GitHub-hosted Windows runner.'
}
$account = 'PiWebCI-' + [Guid]::NewGuid().ToString('N').Substring(0,8)
$secret = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)) + 'aA1!'
$password = ConvertTo-SecureString $secret -AsPlainText -Force
$user = New-LocalUser -Name $account -Password $password
try {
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
    if (!$p.WaitForExit(360000)) { $p.Kill($true); throw 'User lifecycle timed out' }
    $transcript = Join-Path $work.FullName 'user.log'
    if (Test-Path $transcript) { Get-Content $transcript -Tail 100 }
    if ($p.ExitCode) { throw "User lifecycle failed ($($p.ExitCode))" }
    & (Join-Path $PSScriptRoot 'MachineLifecycle.ps1') -Packages $Packages -Sid $sid -Password $password -Config (Join-Path $work.FullName 'service-fixture.json')
} finally {
    Remove-LocalUser -SID $user.SID
    $password.Dispose()
}
