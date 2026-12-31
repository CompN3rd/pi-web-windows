# PI WEB on Windows

A community PowerShell example for running [PI WEB](https://github.com/jmfederico/pi-web) while signed in. It starts the existing npm commands with Git Bash available to the terminal. It doesn't install a service, change your permanent PATH, or require administrator access.

**Preview:** requires the Windows runtime changes in [upstream PR #634](https://github.com/jmfederico/pi-web/pull/634). The npm command below is for a release containing those changes. This example has not yet been verified on Windows.

## Run it

Use the same standard Windows account in both PowerShell windows. Install Node.js 22.19 or newer, npm, Git for Windows and [Pi](https://pi.dev/). Configure Pi under that account. If you tried earlier Windows service or scheduled-task builds, uninstall them using the original build before switching. Keep your config and data, and don't run a second daemon against the same state.

Install PI WEB once:

```powershell
npm.cmd install -g @jmfederico/pi-web --allow-scripts=node-pty
```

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
