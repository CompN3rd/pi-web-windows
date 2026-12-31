# PI WEB on Windows

Community Windows startup and lifecycle manager for [PI WEB](https://github.com/jmfederico/pi-web). The manager is a standalone .NET executable, not an additional npm package.

**Development preview, not a release.** There is no public WinGet package yet. [Windows CI](.github/workflows/windows.yml) uses a pinned build of [upstream PR #634](https://github.com/jmfederico/pi-web/pull/634), not the current npm release. Do not use the unsigned CI test packages on a live installation. See [the release gates](PLAN.md) and [packaging instructions](packaging/README.md).

## Prerequisites

Use the same standard Windows account in both PowerShell windows. Install Node.js 22.19 or newer, npm, Git for Windows and [Pi](https://pi.dev/). Configure Pi under that account. If you tried earlier Windows service or scheduled-task builds, uninstall them using the original build before switching. Keep your config and data, and don't run a second daemon against the same state.

Once a compatible release is available, install PI WEB under the intended runtime account:

```powershell
npm.cmd install -g @jmfederico/pi-web --allow-scripts=node-pty
```

## Choose one startup mode

| Mode | Setup | Runtime identity |
| --- | --- | --- |
| User MSI | Automatically attempts activation in a standard interactive desktop session. Starts again at sign-in. | Current user, least privilege; no saved password. |
| Machine MSI | Installs protected tools only. Open a new standard PowerShell window as the intended account and run `pi-web-windows configure service`. | Two boot services under that standard account, not SYSTEM. |
| Foreground | Run the two commands below manually. No installer required. | Current user, until stopped. |

Service configuration requires separate administrator approval and the account's Windows password (not a PIN). SCM manages service credentials. Mapped drives, desktop prompts and some credential helpers may not work before login. For password rotation, stop the services and repeat configuration. Do not use an administrator account for services.

## Manage an installed preview

Open a new PowerShell window after installation. Run these commands **without elevation** under the configured account:

```powershell
pi-web-windows doctor             # prerequisites and conflicts; does not verify provider sign-in
pi-web-windows status             # startup registration and live health
pi-web-windows activate           # retry user activation if prerequisites were missing
pi-web-windows restart --web-only # preserve sessions
```

A successful MSI install does not mean PI WEB is running. If prerequisites are missing, install them yourself and retry `activate` (user) or `configure service` (machine). Git Bash must include `bash.exe` and `sh.exe`. Use local named pipes for sessiond. Keep the manager and its runtime account on trusted installations of Node, Git, Pi and PI WEB.

`stop` and full `restart` interrupt active sessions and terminals. Use `stop` before upgrading a running manager or changing Node or PI WEB. Reinstall native dependencies as needed under the same account, then run `repair` to rediscover paths and start again. Service repair requires administrator approval and the account password. For unchanged runtime paths use `start`. Check `<PI_WEB_DATA_DIR>\windows-manager` for runtime logs. Uninstall through Windows Settings before switching scopes; PI WEB data and npm packages are retained.

## Run the foreground example

From the directory containing the script, start the session daemon:

```powershell
.\Start-PiWeb.ps1 sessiond
```

Leave that window open. In a second window, run:

```powershell
.\Start-PiWeb.ps1 server
```

Open <http://127.0.0.1:8504> unless you changed the port. If Git is installed elsewhere, append `-GitBin 'D:\Git\bin'` to each command with the correct path.

Use Ctrl+C to stop the web server first, then the daemon. Stopping the daemon interrupts active sessions and terminals. There is no automatic restart or startup before sign-in.
