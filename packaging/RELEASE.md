# Windows release checklist

Do not promote the test MSIs from Actions. They have synthetic versions, are unsigned and use a preview of the upstream runtime. Keep evidence for each check in the release issue.

## 1. Confirm upstream compatibility

- [ ] Verify [PR #634](https://github.com/jmfederico/pi-web/pull/634) or equivalent changes shipped in `@jmfederico/pi-web`. A merge alone is not a release.
- [ ] Run **Windows integration** on `main` with `upstream_version` set to the exact published version. This bypasses the cached PR package and installs the registry release in a temporary prefix. The Pi SDK remains pinned to the preview lockfile; check and update that pin if needed. Record the successful run and supported versions in the README.
- [ ] Check that the release still exposes the entrypoints, config helpers, pipe identity, ownership marker, health endpoints and `--shutdown-on-stdin` used by `RuntimeConfig` and `RuntimeHost`. Make the tested npm version the CI default before shipping.

## 2. Verify desktop and boot behavior

Use disposable Windows x64 VMs controlled by a separate CI runner that survives VM reboots. Do not do these checks on Aura or any live PI WEB host. Use a standard local test account with Pi configured, a separate administrator for elevation and a second unrelated standard user. Never include a password in arguments, transcripts or artifacts.

- [ ] Install the user package without UAC. Verify initial health, sign out, confirm the old processes exit, sign in again and check `pi-web-windows status` without manually starting anything. Verify the task launches only for the intended user, without a persistent console. Check battery operation and a second sign-in. Uninstall and verify absence after sign-in.
- [ ] Install the machine package. Verify no service runs until `configure service`. Decline UAC once and verify no leftover registration. Reject an administrator runtime account. Complete registration with the intended account; verify the second account cannot start, stop or reconfigure either service.
- [ ] Reboot without desktop auto-logon. Before interactive sign-in, use the VM control channel to verify both `PiWebSessiond` and `PiWebServer` are automatic and running, their hosts and Node children have the intended non-admin SID, and both components report available through the loopback `/api/pi-web/version` endpoint. Verify the same processes survive sign-in and sign-out. Test password rotation, restricted service-logon policy and rollback on partial failure.
- [ ] Verify a live terminal survives `restart --web-only`. Confirm `stop` ends it, `repair` rebinds a moved Node installation, and a failed repair retains the prior settings. Check the actual credential provider, Git and repository access in each mode; do not assume interactive credentials work in a service.

## 3. Package and distribute

- [ ] Confirm publisher, license, package ID and signing credentials. Follow [build instructions](README.md) with a new three-part version. Sign the standalone executable before building both MSIs, sign the MSIs, then refresh both manifest SHA-256 values from the **signed bytes**. Preserve original product codes. Do not regenerate the packages at the same version.
- [ ] Validate the multi-file directory with `winget validate --manifest <directory>` and verify signatures and hashes. Exercise both scopes via a test HTTPS source, including explicit and omitted scope, unattended setup without prerequisites, blocked running upgrade, stopped upgrade, rollback, removal via Windows Settings and WinGet, then scope switching. Check no owned task, service or process remains after removal and user data survives.
- [ ] Publish immutable versioned GitHub release assets, recheck downloaded hashes and URLs, then submit the verified manifests to `microsoft/winget-pkgs`. Only document a public WinGet install after it is discoverable in the community source.
