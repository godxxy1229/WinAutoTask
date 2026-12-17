# WinAutoTask

[한국어](README.ko.md) · [Releases](https://github.com/godxxy1229/WinAutoTask/releases) · [MIT](LICENSE)

Schedule display power, programs and other local tasks on a Windows PC. The Windows service keeps time even when the settings window is closed. A small tray agent handles hotkeys and actions in the active desktop session.

**0.2.0 beta** is an unsigned evaluation build for Windows x64. Test on a spare computer before deployment. Continuous operation is a design goal. Long-duration tests, Windows 10 edition coverage and unattended display support still require device-specific verification. Never use this tool to control medical equipment, patient monitoring, life support or safety-critical systems.

## Install

Choose the latest pre-release under [Releases](https://github.com/godxxy1229/WinAutoTask/releases). Download **one** installer and the accompanying `SHA256SUMS` file.

| Installer | When to use |
| --- | --- |
| **WinAutoTask-Setup-x64.exe** | Small download. Uses the shared .NET 10 Desktop Runtime for x64. If missing, setup asks before downloading and installing it from Microsoft. The additional runtime download and disk space are separate. |
| **WinAutoTask-Offline-x64.exe** | Self-contained. Choose this for disconnected PCs or to avoid changing the shared runtime. |

1. Check the file hash with `Get-FileHash .\WinAutoTask-Setup-x64.exe` or the corresponding offline filename. Compare with the published SHA-256. Check build provenance with `gh attestation verify <file> --repo godxxy1229/WinAutoTask`. Windows may warn about an unknown publisher. Follow your organization's software approval policy.
2. Run the installer with administrator approval. Setup registers an automatic service, a logon tray task and a health check. Use the default operator account only if that account should control automation on this PC.
3. Sign out and back in to apply group membership and start the tray. Open WinAutoTask from Start. Confirm the service, tray and permissions. Automation starts **paused**.
4. To explore safely, launch `WinAutoTask.Desktop.exe --demo` from the installation folder. This uses isolated settings and simulated outcomes. It never sends device, input or power commands. Keep the window open during simulation.
5. Add a schedule, check its next three times and resume only when ready. On a real machine, check for overlapping automation from other programs first.

Windows 11 x64 is the primary target. Use a local interactive session. Interactive actions may be skipped while signed out, locked or using a remote desktop. The installer requires Windows build 17763 or later. Runtime support also depends on the OS edition. See [Microsoft's support matrix](https://learn.microsoft.com/dotnet/core/install/windows).

## Using the app

- **Schedules** supports weekdays, every N days, one time, idle time and time after boot. Hotkeys are available for display power. Use the 24-hour view to check timing.
- **Actions** include display on/off, wake, sleep, hibernate, shut down, restart, delayed shutdown, sign out, start/close/restart a program, keyboard combinations, clicks, volume, WAV playback, notifications and time synchronization.
- **Power actions** with warnings wait 60 seconds, with cancellation or one 10-minute deferral. Disabling the warning can allow unattended actions. Pausing cannot reverse a command already accepted by Windows. An elevation prompt still requires user approval and may outlive the reported timeout.
- **Import** reads TXT or WinAutoTask JSON and previews the changes. Imported schedules start disabled. Ambiguous rows and existing Windows tasks need manual review. A JSON export may contain paths, notifications and key combinations. Do not put secrets or personal data in schedules.
- **Display control** targets all connected screens. The command result cannot confirm physical power. Unattended DDC/CI is blocked until approved for that device configuration. Test both power directions independently at least ten times per session state with a manual recovery method. Never approve an untested device.
- **Diagnostics** shows service process metrics, service and PC uptime, recovery status and backups. After low disk space or repeated failures, only previously active time-based display schedules may resume automatically. Other jobs require operator review. Missed occurrences are skipped. Clock rollback blocks automation until the clock is verified.
- **Language** follows Windows by default. Select Korean or English from Settings. Schedule names and custom text are preserved.

## Administration

Only grant membership of `WinAutoTask Operators` to trusted administrators of this PC. Members can schedule actions that affect the active console. The service runs as LocalSystem. User programs run interactively as the logged-on user. The app has no automatic update or telemetry service. Explicit time synchronization uses the configured Windows time service.

Live data resides in `%ProgramData%\WinAutoTask\Data`. Demo data resides in `%LOCALAPPDATA%\WinAutoTask\Sandbox`. Back up before upgrading. Restore a verified snapshot from Diagnostics while paused. Restoring replaces current settings and history, clears device approvals and keeps automation paused. The previous database is retained for recovery. Seven rotating snapshots, a bounded service log and periodic history cleanup limit routine disk usage.

Run setup again to upgrade. Use Windows **Installed apps** to uninstall. Data is preserved. Review group membership before reinstalling. For managed deployment, use `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART` with `/Operator="DOMAIN\account"` or `/Operator=none`. For unattended Lite setup with a missing runtime, explicitly add `/DownloadRuntime=yes`. No automatic restart is required by WinAutoTask itself.

### First launch and connection problems

A successful install shows **Connected** and **Paused**. If beta 1 shows **Disconnected** with the Windows service running, install the updated version over it, then sign out and back in. The previous release could reject a standard user's identity before looking up schedules. A user whose Windows token has no operator membership can still view status. If the app is read-only, check membership of `WinAutoTask Operators` and sign out after changing it. Never run the tray elevated.

To check the installed service from PowerShell without changing settings or showing any schedule details, run `& "$env:ProgramFiles\WinAutoTask\WinAutoTask.Service.exe" --check` (beta 2 or later).

### Recovery behavior

The Service Control Manager retries after 5, 30 and 120 seconds. The health task checks for an unresponsive running service and respects an intentional stop. Three abnormal restarts within ten minutes of the same boot restrict execution to existing enabled calendar schedules for display power. Below 100 MiB free the engine blocks new dispatches. It checks storage again at 500 MiB free and resumes only eligible display schedules after a successful check. A manual pause remains in effect. Inspect Diagnostics and explicitly resume to re-enable other schedules. A damaged or inconsistent database requires operator review.

Run the tray as a standard user. An elevated tray exits to prevent automation inheriting administrator privileges. Sign out and back in after changing operator membership.

## Build and verify

Use Windows x64, PowerShell 7.4+, .NET 10 SDK and Inno Setup 6.7.4. Run the commands from a fresh checkout. The compiler bootstrap step installs a verified copy under the current user's local build tools. If you already have ISCC, skip that step and pass `-Compiler <path-to-ISCC.exe>` to the build script.

```powershell
./scripts/Get-Compiler.ps1
./scripts/Build.ps1
./scripts/Test-Package.ps1
./scripts/Test-Transport.ps1 -AppDirectory artifacts/beta2/Offline/app
```

The build uses locked NuGet dependencies, runs tests, and places both installers in `artifacts/beta2/release`. For another run choose a new directory with `-Output artifacts/trial2` for build and package tests. `Check-Installer.ps1` is restricted to a disposable GitHub-hosted Windows runner. Use `Measure.ps1 -Hours 72` and later `-Hours 720` on a dedicated test machine for long-duration observation.

Source code is provided under [MIT](LICENSE). See [third-party notices](THIRD-PARTY-NOTICES.txt). Please remove identifying information from reports and never attach live configurations, database files or full logs.
