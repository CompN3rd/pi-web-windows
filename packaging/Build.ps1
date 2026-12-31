#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $PublishDir,
    [Parameter(Mandatory)][string] $OutputDir,
    [Parameter(Mandatory)][ValidatePattern('\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z')][string] $Version
)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Build the MSIs on Windows with the .NET SDK.' }
if (![IO.Path]::IsPathFullyQualified($PublishDir) -or ![IO.Path]::IsPathFullyQualified($OutputDir)) {
    throw 'PublishDir and OutputDir must be absolute paths.'
}
$msiVersion = [version]$Version
if ($msiVersion.Major -gt 255 -or $msiVersion.Minor -gt 255 -or $msiVersion.Build -gt 65535) {
    throw 'MSI version fields must be within 255.255.65535.'
}
$exe = Join-Path $PublishDir 'pi-web-windows.exe'
if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw "Missing published manager: $exe" }
[void][IO.Directory]::CreateDirectory($OutputDir)

# Keep each scope's upgrade identity stable across all versions.
$upgradeCodes = [ordered]@{
    user    = '{BD4A848A-0FF3-43A4-B049-8E88F1297A2B}'
    machine = '{ACD3927A-621C-456B-9867-6B7890DB706F}'
}
$installerEntries = @()
Push-Location $PSScriptRoot
try {
    dotnet tool restore
    if ($LASTEXITCODE -ne 0) { throw 'Could not restore WiX.' }
    foreach ($scope in $upgradeCodes.Keys) {
        $productCode = [guid]::NewGuid().ToString('B').ToUpperInvariant()
        $upgradeCode = $upgradeCodes[$scope]
        $name = "PiWebWindows-$scope.msi"
        $msi = Join-Path $OutputDir $name
        dotnet wix build Manager.wxs -arch x64 -pdbtype none -o $msi `
            -d "ManagerExe=$exe" -d "Version=$Version" -d "Scope=$scope" `
            -d "ProductCode=$productCode" -d "UpgradeCode=$upgradeCode"
        if ($LASTEXITCODE -ne 0) { throw "WiX failed to build $name." }

        $hash = (Get-FileHash -LiteralPath $msi -Algorithm SHA256).Hash
        $elevation = if ($scope -eq 'user') { 'elevationProhibited' } else { 'elevationRequired' }
        $installerEntries += @"
  - Architecture: x64
    Scope: $scope
    ElevationRequirement: $elevation
    InstallerUrl: https://github.com/CompN3rd/pi-web-windows/releases/download/v$Version/$name
    InstallerSha256: $hash
    ProductCode: '$productCode'
    AppsAndFeaturesEntries:
      - DisplayName: PI WEB Windows
        Publisher: CompN3rd
        ProductCode: '$productCode'
        UpgradeCode: '$upgradeCode'
"@
    }
}
finally {
    Pop-Location
}

# Local candidate only: the proposed release URLs are not created by this build.
# The singleton schema allows exactly one installer. Both scopes share a multi-file package.
$dir = Join-Path $OutputDir 'winget'
[void][IO.Directory]::CreateDirectory($dir)
function Write-Manifest($Suffix, $Kind, $Fields) {
    $manifest = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.$Kind.1.9.0.schema.json
PackageIdentifier: CompN3rd.PiWebWindows
PackageVersion: '$Version'
$Fields
ManifestType: $Kind
ManifestVersion: 1.9.0
"@
    Set-Content -LiteralPath (Join-Path $dir "CompN3rd.PiWebWindows$Suffix.yaml") -Value $manifest -Encoding utf8NoBOM
}
Write-Manifest '' version 'DefaultLocale: en-US'
Write-Manifest '.locale.en-US' defaultLocale @'
PackageLocale: en-US
Publisher: CompN3rd
PackageName: PI WEB Windows
License: No license specified
ShortDescription: Windows startup and process manager for PI WEB.
'@
Write-Manifest '.installer' installer @"
InstallerType: wix
UpgradeBehavior: install
Commands:
  - pi-web-windows
Installers:
$($installerEntries -join "`n")
"@
