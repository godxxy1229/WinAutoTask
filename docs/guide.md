# WinAutoTask user guide

[Quick start](../README.md) · [한국어](guide.ko.md) · [Troubleshooting](#first-launch-and-connection-problems) · [Build](#build-and-verify)

## Before you install

Windows 11 x64 is the primary target. Use a local interactive session. Interactive actions may be skipped while signed out, locked or using a remote desktop. The installer requires Windows build 17763 or later. Runtime support also depends on the OS edition. See [Microsoft's support matrix](https://learn.microsoft.com/dotnet/core/install/windows).

Download the installer and `SHA256SUMS` from the same release. Compare the published hash with `Get-FileHash .\WinAutoTask-Setup-x64.exe` using the filename you chose. For releases with GitHub attestations, check provenance with `gh attestation verify <file> --repo godxxy1229/WinAutoTask`. The installers are unsigned. Follow your organization's software approval policy.

To explore safely, run `WinAutoTask.Desktop.exe --demo` from the installation folder. Keep the window open during simulation. The examples below use isolated schedules with simulated outcomes. Device, input and power commands are never sent in demo mode.

## Installation storage

Starting with beta.5, **Automatic** in the Offline installer reuses the x64 .NET 10 Desktop Runtime if its patch is at least as recent as the bundled one. Otherwise it bundles the runtime and uses LZX compression. No internet access is required. The small Standard installer still asks before downloading a missing runtime.

| Unattended Offline option | Behavior |
| --- | --- |
| `/Storage=auto` (default) | Prefer the shared runtime, otherwise LZX |
| `/Storage=lzx` | Bundle the runtime and favor disk savings |
| `/Storage=xpress4k` | Bundle the runtime and favor decompression speed |
| `/Storage=none` | Bundle the runtime without compression |

Automatic rechecks on upgrades. Choose a manual option to remain independent of the shared runtime. Bundled runtime patches require a new installer. Only app binaries on supported NTFS volumes are compressed. If compression fails, setup keeps a file only if it matches the source. Leave room for uncompressed files, staging and rollback during setup.

## First schedule

1. In **New schedule**, type the hour, minute and second or use the arrows. You can also paste a 24-hour time such as `18:30` or `18:30:15` into any time field.
2. Choose **Weekly** and select **Daily**, **Weekdays** or **Weekends**. Use the round day buttons to add or remove individual days.
3. Choose an action such as **Turn displays off** and check the upcoming dates. Leave the top-right switch on to enable the schedule when you select **Save** or press **Ctrl+S**.
4. Saving leaves paused automation paused. Check for overlapping tasks in Windows or other apps before selecting **Resume automation**.

![Schedule editor with weekdays, time and upcoming dates in demo mode](images/editor-en.png)

## Schedules and imports

![Demo schedule cards showing times and weekdays](images/schedules-en.png)

- Select a **card** to edit it. Use **⋯** on the card to duplicate or delete it. Click its **switch** or focus it and press **Space** to change one schedule while keeping time order.
- Use **⋯** at the top to turn all schedules on or off, import or export. Select the **magnifying glass** or press **Ctrl+F** to search and filter. Select the magnifying glass again to clear filters. Bulk changes only affect matching schedules. A row can disappear when it no longer matches the status filter.
- In **[list view](images/selection-en.png)**, select a column header to sort or use **Ctrl** or **Shift** to select multiple rows. Newly imported schedules are selected here.
- Select the **[clock icon](images/timeline-en.png)** to see the next 24 hours. A number groups nearby times on the timeline. For example, select **2** to highlight both the 21:00 and 21:25 rows. Each schedule keeps its own time.
- Press **Esc** to cancel a confirmation. Switches, checkboxes and tabs change instantly when Windows animations are off or high contrast is on.
- **Export** saves all schedules and shared preferences as JSON, even with filters applied. History and display approvals are excluded. Files may contain paths, key combinations and notifications. Keep secrets and personal information out of schedules.
- **Import** adds TXT or JSON schedules to your current list. Duplicates are excluded. Expired or conflicting schedules stay off. Check for separate Windows tasks left by an earlier program.

![Import preview and settings changes in demo mode](images/import-en.png)

| Import mode | Eligible schedules |
| --- | --- |
| Preserve original states | Keeps the saved JSON states. TXT has no per-schedule state, so eligible schedules start on. |
| Enable all eligible | Turns on eligible schedules, including ones saved as off. |
| Add all turned off | Leaves all new schedules off for later review. |

Display power, display hotkeys, notifications, volume and WAV playback are eligible. Other actions require individual review in the editor. If automation is active, newly enabled schedules can run immediately after import. A paused service stays paused.

Importing program settings is optional and off by default. The preview shows only the differences in startup delay, tray double-click behavior, 10-minute shutdown and restart reminders, and exclusion of the Korean language toggle key from hotkeys. These settings apply to the whole PC. When nothing would change, the option is hidden.

## Using the app

- **Schedules** supports weekdays, every N days, one time, idle time and time after boot. Hotkeys are available for display power. Use the 24-hour view to check timing.
- **Actions** include display on/off, wake, sleep, hibernate, shut down, restart, delayed shutdown, sign out, start/close/restart a program, keyboard combinations, clicks, volume, WAV playback, notifications and time synchronization.
- **Power actions** with warnings wait 60 seconds, with cancellation or one 10-minute deferral. Disabling the warning can allow unattended actions. Pausing cannot reverse a command already accepted by Windows. An elevation prompt still requires user approval and may outlive the reported timeout.
- **History** shows the latest 500 completed entries from the past seven days. Filters apply within this window.
- **Display control** targets all connected screens. The command result cannot confirm physical power. Unattended DDC/CI is blocked until approved for that device configuration. Test both power directions independently at least ten times per session state with a manual recovery method. Never approve an untested device.
- **Diagnostics** shows service process metrics, service and PC uptime, recovery status and backups. After low disk space or repeated failures, only previously active time-based display schedules may resume automatically. Other jobs require operator review. Missed occurrences are skipped. Clock rollback blocks automation until the clock is verified.
- **Language** follows Windows by default. Select Korean or English from Settings. Schedule names and custom text are preserved.

## Administration

Only grant membership of `WinAutoTask Operators` to trusted administrators of this PC. Members can schedule actions that affect the active console. The service runs as LocalSystem. User programs run interactively as the logged-on user. The app has no automatic update or telemetry service. Explicit time synchronization uses the configured Windows time service.

Live data resides in `%ProgramData%\WinAutoTask\Data`. Demo data resides in `%LOCALAPPDATA%\WinAutoTask\Sandbox`.

### Retention and recovery

| Data | Retention |
| --- | --- |
| History | Up to 500 completed entries within seven days. Maintenance removes older entries and preserves in-flight actions. |
| Duplicate prevention | Schedule and occurrence identifiers with timestamps for 400 days, without result details. |
| Diagnostics | About five minutes after service start and every 24 hours thereafter. Automatic and manual backups share one verified snapshot. |
| Recovery copies | One pre-install data folder and one pre-restore database, stored separately. These can include earlier history. |
| App logs | Two 512 KiB service files, two 256 KiB agent files and two 256 KiB setup files. |

A manual backup in Diagnostics verifies a database copy before replacing the previous snapshot. It includes schedules, preferences, execution records and duplicate prevention data. External programs, WAV files, Windows settings and personal documents are excluded. Restoring while paused replaces schedules, preferences and history, clears hardware approvals and keeps automation paused until explicit review and resume.

Older records and copies beyond these limits are cleaned up after upgrading. Export settings you need to keep first. SQLite reuses free space, so disk usage may not shrink immediately.

Run setup again to upgrade. Use Windows **Installed apps** to uninstall. Data is preserved. Review group membership before reinstalling. For managed deployment, use `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART` with `/Operator="DOMAIN\account"` or `/Operator=none`. For unattended Lite setup with a missing runtime, explicitly add `/DownloadRuntime=yes`. No automatic restart is required by WinAutoTask itself.

### First launch and connection problems

| What you see | What to do |
| --- | --- |
| **Connected**, no schedules | Create a schedule or import settings. Setup pauses automation, including on upgrades. Review enabled schedules before resuming. |
| The [resume dialog](images/resume-en.png) says no schedules are on | **Resume** clears the pause without enabling any schedules. To prepare schedules first, choose **Cancel**, turn them on in **Schedules**, then resume. |
| The standard edition asks for .NET at launch | Repair .NET 10 Desktop Runtime (x64) or install the offline edition. The standard edition needs the desktop runtime for the settings window and tray, and the base .NET 10 runtime for the service and setup helper. |
| **Read-only** | Ask an administrator to add your account directly to the local `WinAutoTask Operators` group. Select **Check again**. Beta 3 checks direct assignments on each request. |
| Tray unavailable | Start the tray from Home as the user signed into the local console. Do not elevate the tray. |
| **Disconnected** | Check the WinAutoTask service in Windows Services. If using an older beta, close the app and upgrade the service and desktop together. |
| Pause record mismatch or clock warning | Keep automation paused. Review Diagnostics, the system clock and enabled schedules before resuming. |

Closing the settings window leaves the service and tray running. To stop scheduled actions, choose **Pause all → Until resumed manually**. **Add schedule → Close program** requests that programs matching the selected EXE path close. Allowing forced termination can discard unsaved work.

Double-click the installer and approve the prompt. Setup suggests the user signed into this Windows session when available. Verify that this person should manage automation on this PC. If the field is empty or another user needs access, enter their `PC\name` or `DOMAIN\name`. Existing operators keep access. Direct assignments work in the current session. Changes inside a nested group may still depend on a refreshed Windows token.

To check the installed service from PowerShell without changing settings or showing any schedule details, run `& "$env:ProgramFiles\WinAutoTask\WinAutoTask.Service.exe" --check` (beta 2 or later).

### Recovery behavior

The Service Control Manager retries after 5, 30 and 120 seconds. The health task checks for an unresponsive running service and respects an intentional stop. Three abnormal restarts within ten minutes of the same boot restrict execution to existing enabled calendar schedules for display power. Below 100 MiB free the engine blocks new dispatches. It checks storage again at 500 MiB free and resumes only eligible display schedules after a successful check. A manual pause remains in effect. Inspect Diagnostics and explicitly resume to re-enable other schedules. A damaged or inconsistent database requires operator review.

Run the tray as a standard user. An elevated tray exits to prevent automation inheriting administrator privileges.

## Build and verify

Use Windows x64, PowerShell 7.4+, .NET 10 SDK and Inno Setup 6.7.4. Run the commands from a fresh checkout. The compiler bootstrap step installs a verified copy under the current user's local build tools. If you already have ISCC, skip that step and pass `-Compiler <path-to-ISCC.exe>` to the build script.

```powershell
./scripts/Get-Compiler.ps1
./scripts/Build.ps1
./scripts/Test-Package.ps1
./scripts/Test-Transport.ps1 -AppDirectory artifacts/beta5/Offline/app
```

The build uses locked NuGet dependencies, runs tests, and places both installers in `artifacts/beta5/release`. For another run choose a new directory with `-Output artifacts/trial2` for build and package tests. `Check-Installer.ps1` is restricted to a disposable GitHub-hosted Windows runner. Use `Measure.ps1 -Hours 72` and later `-Hours 720` on a dedicated test machine for long-duration observation.

Source code is provided under [MIT](../LICENSE). See [third-party notices](../THIRD-PARTY-NOTICES.txt). Please remove identifying information from reports and never attach live configurations, database files or full logs.
