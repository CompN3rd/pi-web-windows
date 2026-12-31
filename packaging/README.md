# Windows installer preview

Build on a Windows x64 CI runner with PowerShell 7, the .NET 10 SDK and NuGet access. Run from the repository root. The script restores the local [WiX 6.0.2 tool](https://github.com/wixtoolset/wix/tree/v6.0.2) (review its maintenance fee terms before commercial use). It does not install the product or publish anything.

```powershell
$publish = Join-Path $PWD 'out/publish'
$dist = Join-Path $PWD 'out/dist'
dotnet publish src/PiWebWindows.csproj -c Release -r win-x64 --self-contained -p:Version=0.1.0 -o $publish
if ($LASTEXITCODE) { throw 'Publish failed' }
./packaging/Build.ps1 -PublishDir $publish -OutputDir $dist -Version 0.1.0
```

Use a clean output folder and a trusted, standalone `pi-web-windows.exe`: only that file is packaged. Verify the installed executable works without the publish directory. Both paths must be absolute. Use a three-field MSI version (maximum `255.255.65535`); increment it for each new build to be distributed. Keep the original artifacts: each build generates new product codes, and a second build at the same version is not an upgrade.

## Artifacts and lifecycle

- `PiWebWindows-user.msi`: `%LOCALAPPDATA%\Programs\PI WEB Windows`. Install, upgrade and remove in the original user's standard session. Only a fresh, unelevated install attempts `activate --installer` after MSI commit. The manager checks for an interactive desktop and safe token; silent UI alone does not imply a background session. An elevated fresh install skips activation. Missing tools or failed activation leave the manager installed: run `pi-web-windows doctor`, fix the issue and retry `pi-web-windows activate`. Elevated maintenance is blocked to avoid running a user-writable executable as administrator.
- `PiWebWindows-machine.msi`: `%ProgramFiles%\PI WEB Windows` (64-bit). No activation or service registration at install time. Run `pi-web-windows configure service` separately as the intended standard account. Machine removal and upgrade checks run elevated via the installed file ID under the fixed Program Files tree, never via PATH, a shell, a public directory property or a user-supplied argument. Preserve normal administrator-only write access there; do not deploy over a writable or redirected tree.
- Both append **only the manager directory** to the corresponding PATH and remove that entry on uninstall. Open a new terminal to pick up the change. Uninstall the other scope first: the marker check covers HKLM and the installing account's HKCU, not every profile. Use the original uninstaller for legacy packages.
- Each scope has a separate upgrade code. On major upgrade the departing MSI runs `check-upgrade` instead of deregistering anything; Restart Manager auto-shutdown is disabled. If blocked, warn users about session interruption, run `pi-web-windows stop` explicitly, then retry. On actual removal the installed `uninstall --installer` must succeed before MSI deletes the manager. If cleanup fails, check `status` and permissions, restore a missing binary with the original MSI if necessary, and retry. MSI rollback cannot itself recreate external task or service registrations if a later uninstall step fails.

## Local WinGet candidate

The `winget` directory contains version, default-locale and installer manifests with two x64 installers, product and upgrade identifiers, and SHA-256 hashes of the generated MSIs. On a Windows CI image with WinGet, use `winget validate --manifest "$dist\winget"`. Validation does **not** make the proposed GitHub `v0.1.0` release URLs available. To exercise a local manifest in an isolated VM, serve these exact MSIs from a trusted test HTTPS origin, change only the two `InstallerUrl` fields in a copy, and explicitly select `--scope user` or `--scope machine` with `winget install --manifest <copy> --silent`. Local manifest installation must be enabled in the VM.

Before release, verify silent install without prerequisites, interactive activation and retry, scope selection including omitted scope, repair, running-host upgrade refusal, stopped upgrades, rollback and removal through both WinGet and Windows Settings. Use disposable Windows CI environments, never the active development host. Confirm publisher, license, ID and release URLs; arrange signing and regenerate hashes after signing. No public submission is part of this build.
