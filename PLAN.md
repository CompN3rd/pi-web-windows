# PI WEB Windows installation plan

**Approved v1 design, not shipped.** Keep [the foreground example](README.md) usable without installing a manager. Build one Windows manager, `pi-web-windows`, and distribute it through GitHub Releases and WinGet. No additional npm package.

## Preview status

[Windows CI on `448590a`](https://github.com/CompN3rd/pi-web-windows/actions/runs/52998046294) passed against upstream `9b7d222f41941071fa2fff24259ff8d28991138a`. The checks cover both MSI scopes with a disposable standard user, pending and automatic activation, port conflicts, interactive task registration, ownership and readiness, crash recovery, web-only restart, upgrade refusal while running, stopped upgrade, repair, removal and manifest schema/hash validation. CI exercises the elevated registration helper with a disposable credential over stdin, not an interactive UAC prompt.

**Not release proof:** the hosted runner does not log off or reboot. The GitHub Actions test artifacts are unsigned. No published PI WEB version has been verified, no WinGet package has been submitted, and the CLI has not been validated through an actual WinGet upgrade. See [release checklist](packaging/RELEASE.md).

## What gets installed

[Upstream PR #634](https://github.com/jmfederico/pi-web/pull/634) is the runtime boundary: upstream owns PI WEB, its entrypoints, named pipes and graceful shutdown. This repository owns Windows startup, process supervision, diagnostics and packaging. Use the existing `@jmfederico/pi-web` release and Pi configuration under the account that will run them. Do not fork the runtime, invoke Unix service commands or run npm as administrator.

**User scope is the recommended one-command setup.** With prerequisites present and an interactive, unelevated target-user token, activate immediately: register sign-in startup, start PI WEB and verify readiness. **Machine scope always requires a second step** to select the service identity and register credentials. `status` is optional in both examples.

```powershell
# Personal PC: standard PowerShell, no elevation or stored password
winget install --id CompN3rd.PiWebWindows --exact --scope user
pi-web-windows status
```

```powershell
# Always-on PC: install trusted machine binaries, then configure as the intended standard user
winget install --id CompN3rd.PiWebWindows --exact --scope machine
# Required once, from the intended standard user's normal PowerShell session:
pi-web-windows configure service
pi-web-windows status
```

The machine MSI installs only the protected host and CLI. Never infer the runtime identity from the installer. `configure service` validates the invoking standard account, rejects administrator accounts and requests separate administrator approval for registration. SCM needs the run account's password, not a Windows Hello PIN. Never run PI WEB as administrator or LocalSystem.

## Installation and activation

Track three facts separately: manager installed, startup configured, and both components running and healthy. A successful MSI install alone proves only the first. If prerequisites or a safe user context are missing, finish installing the manager without registering startup. Show the reason and next command in `status` and `doctor`. Roll back partial activation without removing the manager or touching existing user data. After correcting the problem, retry `activate` (user) or `configure service` (machine) without reinstalling.

- **No hard WinGet dependencies on Node or Git in v1.** Reuse compatible installations, including version managers. Do not bundle Node, install npm packages automatically or modify permanent PATH. Provide specific remediation instructions for missing or incompatible tools. The user owns Node, Git, Pi and upstream PI WEB installation and updates.
- **Validate as the target user.** Check the upstream Node version requirement, npm prefix, Pi configuration, both PI WEB entrypoints, native terminal support and Git for Windows including `git.exe`, `bash.exe` and `sh.exe`. Resolve version-manager shims to the actual Node executable. Launch both entrypoints with that same executable, not PATH-dependent `.cmd` wrappers.
- **Handle upgrades explicitly.** Detect stale paths and incompatible native modules. `repair` revalidates and rebinds paths after user-managed updates, preserving the previous settings if validation fails. Explain any required npm reinstall rather than running it.

## Runtime design

- **User mode first.** Register a Task Scheduler logon trigger for the current SID, interactive token, least privilege. Start immediately and again at sign-in, without a visible console. Run a supervisor for the session; disable the default task time limit and battery restrictions. Recover from crashes but respect an explicit stop. No service, UAC, password or pre-login availability. Test logoff, not just closing PowerShell.
- **Service mode.** Register two automatic Windows services with the Service Control Manager (SCM), one for `sessiond` and one for `server`, under the same standard account. Start before sign-in, survive logout and recover independently. Never default to LocalSystem. Verify service logon rights, profile, Git Bash, Pi authentication and repository access without an interactive desktop. Explain password rotation and unsupported interactive-only credentials.
- **Shared host.** Prefer one self-contained .NET executable with CLI, task and SCM entry modes. Start with Windows x64. Review the [pre-split service host, registration and tests](https://github.com/CompN3rd/pi-web/tree/67c20d15/src/nativeServices) as reference, not a wholesale port of the TypeScript installer. Prove the current upstream contract before reusing code.
- **Shared launch settings.** Resolve Node, PI WEB entrypoints, Git Bash and Pi as the target user. Pin absolute paths and persist only the required settings (SID, mode, profile, config, data directory, endpoint and executable locations). Set PATH and SHELL only for children. Never depend on an elevated user's npm prefix or an interactive shell profile.
- **Privilege boundary.** Only a machine-installed, administrator-protected binary in Program Files may register services. Elevate that binary by verified absolute path, not a user-installed copy or PATH lookup. Restrict elevated operations to fixed service definitions and validated account information. Never execute user code during elevation. Prompt securely for credentials at registration, pass them to SCM, and never write them to arguments, files or logs. Restrict service control and protect machine settings with ACLs.
- **Lifecycle.** Start `sessiond`, verify its own pipe is ready, then start and health-check `server`. Check process ownership, not just an open port. Stop in reverse order using upstream graceful shutdown with bounded waits and cleanup of owned children only. Cap restart loops and rotate logs. A web-only restart must preserve active sessions. Warn before any daemon interruption.

## Management contract

| Proposed command | Expected effect |
| --- | --- |
| `doctor` | Read-only prerequisite, identity, permission, endpoint and legacy installation checks. |
| `activate` | Retry user activation in the intended interactive session. Repeating activation must not duplicate tasks or processes. |
| `configure service` | Required for initial machine activation. Reuse validation, startup and rollback logic; support password rotation. |
| `repair` | Recheck and rebind runtime paths under the configured identity; require approval before interrupting sessions. |
| `status` | Show mode, account, startup registration, health of both components, versions, paths and log locations. |
| `start`, `stop`, `restart` | Manage the registered pair; `restart --web-only` leaves the daemon alone. |
| `winget uninstall --id CompN3rd.PiWebWindows --exact` | Installer stops and removes owned startup registrations and manager binaries; retain PI WEB, Pi, projects, credentials and session data. |

Require exclusive ownership of the data directory and endpoints. Do not promise machine-wide detection of other users' private tasks from an unelevated installation. Detect conflicting tasks, services, foreground instances and existing state ownership before starting. Serialize setup and startup against the same state; fail closed if ownership is unclear. Never kill unrelated processes. For mode changes, uninstall the old scope first, then install the other scope. Document cleanup with the original installer for legacy builds. No automatic account or data migration.

## Packaging and updates

Produce user and machine installers from the same build (proposed: WiX MSI, distinct scope-specific upgrade identities). User files go under LocalAppData; machine files under Program Files. Verify the user MSI truly works without UAC. Prevent ambiguous CLI selection across scopes. Publish immutable, versioned artifacts, hashes and release notes; arrange code signing before public rollout.

WinGet manages the **manager** only. Publish one proposed package ID with two installer entries selected by scope. Document explicit scope because WinGet preferences can affect selection. Test what happens when scope is omitted; never infer consent to run elevated services from installer selection. Validate local manifests and silent install, upgrade and removal before submitting to [winget-pkgs](https://learn.microsoft.com/windows/package-manager/package/repository). Confirm the publisher, ID and public release URLs before submission.

Prototype servicing early: an upgrade must preserve mode, identity and settings without re-requesting passwords or silently interrupting sessions. If a running host cannot be safely replaced, block with instructions to stop it first. On uninstall, automatically stop and unregister owned tasks or services before deleting binaries. If safe cleanup fails, abort removal with recovery instructions. Distinguish upgrades from removal so upgrades never tear down registration. Verify rollback and removal through both WinGet and Windows Settings. PI WEB updates stay with upstream npm under the run account; document stop, update, revalidate and start, including rollback to the last compatible version.

## Delivery gates

1. **Runtime baseline.** In GitHub Actions on Windows, smoke-test the foreground example and real npm entrypoints, pipe readiness, terminal creation and graceful stop. Use the pinned upstream PR build for preview; record the first verified released version before shipping.
2. **User preview.** Deliver `doctor`, `activate`, `repair`, shared supervision, lifecycle commands and logon registration. Test clean machines without prerequisites, elevated or noninteractive contexts, retry after remediation and version-manager path changes. Verify one-command silent setup in the interactive user's context without elevation, rollback on startup failure, repeated install, custom paths with spaces, crash recovery, conflicting state, logoff/sign-in and uninstall. Prototype both installer scopes and locked-file upgrades here, before committing to MSI design.
3. **Boot-service preview.** Add protected registration and SCM hosting. Verify both services and their children have the intended SID and nonadministrative privileges before login after reboot. Test rejected administrator accounts, denied elevation, wrong password, partial failure, permissions, independent recovery, web-only restart with a live session, mode switching and data retention.
4. **WinGet release.** Test user install → automatic activation and machine install → pending → explicit service configuration. For both, verify readiness, upgrade, rollback and removal. Also test silent installation without prerequisites and recovery without reinstalling. Verify no orphan processes or registrations, including silent failure paths. Publish GitHub release assets, validate hashes and manifests against those assets, then submit to the community repository. Repeat manifest updates per manager release.

Run automated lifecycle tests in GitHub CI, never against the PI WEB instance hosting development. Aura is also approved for native Windows .NET builds and isolated diagnostics; do not change its running PI WEB services. Use disposable Windows VMs orchestrated by CI for real reboot and interactive logon scenarios that a hosted runner cannot demonstrate. Treat those scenarios as release gates, not inferred successes from registration tests.
