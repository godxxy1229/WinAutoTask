# WinAutoTask user guide

[Quick start](../README.md) · [한국어](guide.ko.md) · [Troubleshooting](#first-launch-and-connection-problems) · [Build](#build-and-verify)

## Before you install

- **Downgrades** · Setup refuses to overwrite a known newer version. Older installers may still allow this. Save current data separately and verify the old data copy on an isolated machine before rolling back.
- **Mouse clicks** · The top left of the primary screen is `0.0`. When scaling could change the target, edit the schedule, verify the physical pixel location and save. JSON transfer clears this confirmation.
- **Service recovery** · The health task retries a failed start up to five times by default after its own recovery stop. Check event 102 if the service stays offline. Intentional stops are preserved. To cancel pending recovery when the service is already stopped, disable its startup type.

Choose the x64 installer or the Windows 11 Arm64 preview (build 22000 or later). An x64 runtime cannot satisfy the Arm64 installer. Use a local interactive session. Interactive actions may be skipped while signed out, locked or using a remote desktop. The x64 installer requires Windows build 17763 or later. Runtime support also depends on the OS edition. See [Microsoft's support matrix](https://learn.microsoft.com/dotnet/core/install/windows).

Download the installer and `SHA256SUMS` from the same release. Compare the published hash with `Get-FileHash .\WinAutoTask-Setup-x64.exe` using the filename you chose. For releases with GitHub attestations, check provenance with `gh attestation verify <file> --repo godxxy1229/WinAutoTask`. The installers are unsigned. Follow your organization's software approval policy.

To explore safely, run `WinAutoTask.Desktop.exe --demo` from the installation folder. Keep the window open during simulation. The examples below use isolated schedules with simulated outcomes. Device, input and power commands are never sent in demo mode.

## Using beta.32

Check **Service response**, **Tray response** and **Automation** separately on [Home](images/home-en.png). A service response does not cancel a pause. If the connection drops while you edit preferences, discard the draft or compare it with the latest settings after reconnecting.

| What you see | What to do |
| --- | --- |
| Running · no reply | The service process is running. Automation status is still unknown. Wait for the automatic check or refresh the status. |
| Resume settings saved | If the service cannot confirm the final step, schedules may still run after recovery. Refresh the status and check the history before sending another request. |
| Timed pause | Occurrences through the resume time are skipped. If automation resumes at exactly 08:00, an 08:00 display-on action will be skipped. Check the next on time. |
| [Next display-on run](images/import-paired-en.png) | Compare the affected display and **date** before and after a change. When a day off delays the on time or coverage is uncertain, leave the off schedule disabled and check the next on action for the same display first. |
| Interrupted input or unconfirmed delivery | Some inputs or close requests may already have reached the application. Check its state before completing any remaining steps manually. |
| Diagnostics → Past automatic health checks | Review the first and third failures, stop and start stages, and recorded responses. A running Windows service can still be waiting to process requests. |
| Review recovery copies | Keep automation paused while an administrator preserves the original and recovery copies separately and verifies the last good state. Avoid overwriting or deleting copies based on filenames or dates alone. |
| [Storage protection](images/storage-protected-en.png) | Display schedules may start again when storage recovers. To prevent that, choose **Keep paused** and check whether the pause was saved. |
| Pending pause | Compare the previous saved end with the new requested end. Checking again only reads the status. Choose an indefinite pause to cancel a pending timed request. |
| [Resume](images/resume-warning-en.png) | Review the counts of power actions and displays without automatic on times. Use Tab to focus a long message, the arrow keys or Page Down to read it and Esc to cancel. A change to the first run or power actions within ten minutes prompts a new review. |
| [Display off held during import](images/import-repair-en.png) | Compare **both dates and times** for turning the display off and back on. If an earlier start is available, check the proposed change and choose it explicitly. When in doubt, leave the off schedule disabled and review it separately. |
| Next time unknown | Some prior occurrences could not be checked. Treat the list as partial. Pause automation and verify the system clock and both schedules for the affected display. |

- **Schedule controls** exclude consumed times and runs blocked by the startup delay when skipping an occurrence or postponing display off. Clearing a skip on a disabled schedule keeps it disabled. Review holidays again after changing dates or targets.
- **Import** retains program settings omitted from the file. Importing settings alone preserves schedule order and the protected backup. Replacement and multi-delete publish a verified backup only after the change commits. If that file is busy, the prior copy is retained and publication is retried.
- **History** flags incomplete 24-hour summaries when the 500-entry limit intervenes. **Diagnostics** shows the database plus its write-ahead log, backup file size and the last backup duration measured by this service instance.

### Common operating tasks

- If [storage is unavailable](images/storage-unavailable-en.png), retry or open Diagnostics. Schedule creation and JSON export are blocked until the configuration can be read. A valid empty database still shows onboarding.
- The schedule review buttons on Home clear filters. Check display approvals before resuming. [Practice](images/practice-result-en.png) only simulates the outcome.
- If a timed pause needs confirmation from the tray, restarting the service keeps that hold until acknowledgment or manual resume. A change of session or lock state can cancel a pending power warning.
- When a JSON item lacks required time or recurrence fields, review it in the editor before enabling it. Repeat the review if the file changes or a previewed run expires.
- Restore preserves verifiable recent execution keys for duplicate prevention. When prior runs cannot be verified, **all restored schedules are switched off and automation stays paused**. Check the system clock and prior runs before enabling the required schedules and resuming. Recovery copies are retained until a successful restore is verified.

- [Compare concurrent edits](images/conflict-en.png) against the original and current schedule. If you only renamed a schedule, you can keep a colleague’s new time and off switch. Pick a value when you changed the same field differently. A deleted schedule can only be added as a new, disabled schedule after confirmation.
- The [pause after setup](images/upgrade-paused-en.png) stays visible across service restarts and repair installs. Check the enabled count and first run before resuming. Select **Pause until I resume** in the tray flow to cancel timed resumption.
- Check the next scheduled display-on time. A hotkey requires a person, and idle and boot conditions have no fixed time.
- If the combined list exceeds the storage limit, the import preview shows the excess. Reduce the number of schedules or exception dates and try again.
- The service retries a locked database at increasing intervals. After an interrupted restore it checks the original database and companion files or the verified replacement before opening them. Keep the entire data folder together if the check fails. Restoring a backup preserves any pending clock review.

- Try the [30-second practice](images/practice-en.png) from an empty Home page or **Settings → Help**. Toggle a schedule, pause all automation or lock the simulated PC. Nothing is saved or sent to your devices.
- Setup leaves automation paused. Review the previous state and the enabled schedules on Home before resuming. A previously timed pause becomes indefinite.
- If you requested a pause from the tray while editing, choose **Pause all now** in the waiting strip for an indefinite pause. Wait for confirmation. Work already dispatched might still finish. If settings changed, confirm a timed pause again and review any unsaved schedule draft.
- Power actions with a warning skip the run if the PC is locked when the warning is due. Display-off schedules warn about missing display-on schedules. Check the actual panel separately.
- Removing two or more schedules together protects one verified snapshot for 24 hours, even after a service restart. A second deletion renews the 24 hours and keeps the first protected snapshot if it includes the removed schedules unchanged. Otherwise it replaces that snapshot. A manual backup or a list replacement can replace it. Pause and use **Diagnostics → Restore backup** to recover the saved list.
- After brief database contention, only an unclaimed display-on can run late, once and strictly within two seconds of its original time. Sleep or changed conditions prevent delivery. Power, program and input actions never catch up. Maintenance and the daily backup may wait up to an hour to avoid upcoming work.
- **Additional recovery for unattended PCs** is off by default. An administrator can set the DWORD `HourlyRecovery` to 1 under `HKLM\SOFTWARE\Policies\WinAutoTask` before an incident. After five unsuccessful starts, the health task can retry once an hour for up to 24 attempts, starting an hour after the last attempt. This only applies to an automatic service the task stopped itself, with matching boot and service evidence. Delete the value or set it to 0 to withdraw the policy. This never resumes paused automation. Set the service startup type to **Disabled** if it must remain stopped.
- When disconnected, check Home and Diagnostics for the last attempt and any scheduled retry. Tray exit code 13 indicates an elevated token. Start the tray in a regular user session.
- Review [long-run measurements](measurement.md) for recent growth, CPU, restarts and the combined service and tray budget alongside the overall trend.
- If WindowexeTaskOnOff is also running, check both sets of schedules for duplicate actions. The warning leaves the older app and its settings alone.
- A monitor can accept a request without reporting its physical state. Home and History distinguish this from a timeout or failure. Check unattended control again after replacing a display. Closing the power countdown or pressing Esc cancels that occurrence.

- **Home** shows service connectivity and readiness separately. Check for a missing tray, a locked session, a missing screen approval or a delayed automatic resume. Older results have a date or a Yesterday label. Use **Apply** to confirm a language change.
- **Pause all** previews the scheduled runs you will skip, including a run at the end time. An indefinite pause previews the next 24 hours. Turning everything off can lose the mix of enabled and disabled schedules.
- **Change pause duration** extends an existing timed pause without briefly resuming. **Extend by 1 hour** adds time to the current deadline. **Cancel automatic resume** keeps automation paused until you resume it. **Go back** leaves the timer unchanged.
- **Skip** shows the number of affected schedules, the number of skipped runs and the first run afterwards. Dates in another year include the year. Undo and the accompanying message disappear together after 60 seconds.
- **Import** can map all schedules for a missing screen to one local screen. Approvals stay on the original PC. Check locked use separately and verify that the same screen has a way to turn back on.

- **Settings** keeps unsaved edits across tabs. Save becomes available after a change. Resolve edits to the same field by loading the latest values. Closing or changing language offers Save, Don't save, or Keep editing.
- **Resume automation** previews the next schedule and power actions due within ten minutes. When automatic resume is on hold, check the last response time and start the tray at the local console. Missed schedules stay skipped.
- **Home → Postpone for today** skips display-off runs through a chosen time. Earlier times mean tomorrow. Cancel restores only skips changed by this delay. Separate skips and later edits are kept. Select any older skips of unknown origin individually. Midnight belongs to tomorrow.
- In list view select schedules and set a day or range of days off. Review flagged items separately. Undo is available for 60 seconds.
- **Target screen** defaults to all screens. Individual control is experimental and uses DDC/CI. Approve only after testing both directions on isolated equipment. Missing or duplicate serials, unavailable displays and unresponsive hardware limit support. A missing target skips the action. Individual power-on does not wake the Windows desktop. Clear screen approvals before replacing hardware. Unattended control requires separate verification of the entire setup.
- **Diagnostics** lists OS build, native and app architecture, runtime, session and power capabilities reported by Windows. See the [environment test matrix](compatibility.md) for LTSC, IoT, RDP, lock, docks, unattended control and wake.

### Saving and recovering settings

- If the schedule size limit is reached, **turn schedules off and save separately**. Reduce an oversized list before editing or re-enabling schedules. Importing the JSON into an empty list can preserve disabled schedules.
- Automatic health checks keep failure details in one 88-byte file. Entries older than seven days are hidden. Some steps may be missing. Check Home for the current automation state.
- Copies with uncertain origins remain separate from ordinary backups and require review. Operations that would take recovery files over 32 files or 512 MiB are held. Existing copies are preserved and history cleanup continues.
- If the tray log falls behind, it summarizes the omitted events. The total includes the last transitions shown. Check the current status on Home after gaps in the log.

## Installation storage

The final installation screen shows the shared or private runtime. For a private runtime it checks compression on two key Core and WPF files and flags mixed or unknown results. **Settings** shows the running app's runtime and folder size.

After an interrupted update check the reported app, service and automation states. For silent setup read the last `Result:` line in `%ProgramData%\WinAutoTask\setup.log`. If paused, review schedules before resuming manually.

Setup shows the matching Windows Desktop Runtime it detected and what it plans to install. **Settings** shows the .NET version in use, whether it's shared or private to the app, and the app folder size. This figure excludes shared runtimes. Screenshots show the demo folder.

| Installed runtime | Standard | Offline with Automatic selected |
| --- | --- | --- |
| Only .NET 8 or no usable .NET 10 | Asks before adding 10.0.16. Keeps .NET 8. | Includes a private .NET 10 runtime with LZX compression. |
| Compatible 10.0.x with an earlier patch than the bundled runtime | Uses the shared runtime. | Includes a private runtime with LZX compression. |
| Same or newer 10.0.x patch | Uses the shared runtime. | Uses the shared runtime without a download. |

Removing a shared runtime can prevent the next app launch or service recovery. Repair the matching .NET 10 Desktop Runtime or reinstall with a private runtime using Offline setup. See [Microsoft's guide to .NET version selection](https://learn.microsoft.com/dotnet/core/versions/selection).

| Unattended Offline option | Behavior |
| --- | --- |
| `/Storage=auto` (explicit) | Prefer the shared runtime, otherwise LZX |
| `/Storage=lzx` | Bundle the runtime and favor disk savings |
| `/Storage=xpress4k` | Bundle the runtime and favor decompression speed |
| `/Storage=none` | Bundle the runtime without compression |

An offline upgrade with no storage option keeps a recognized private runtime and compression setting. Pass `/Storage=auto` to reevaluate available runtimes. Choose a private option to remain independent of the shared runtime. Bundled runtime patches require a new installer. Only app binaries on supported NTFS volumes are compressed. If compression fails, setup keeps a file only if it matches the source. Leave room for uncompressed files, staging and rollback during setup.

## First schedule

1. In **New schedule**, type the hour, minute and second or use the arrows. You can also paste a 24-hour time such as `18:30` or `18:30:15` into any time field.
2. Choose **Weekly** and select **Daily**, **Weekdays** or **Weekends**. Use the round day buttons to add or remove individual days.
3. Choose an action such as **Turn displays off** and check the upcoming dates. Leave the top-right switch on to enable the schedule when you select **Save** or press **Ctrl+S**.
4. Saving leaves paused automation paused. Check for overlapping tasks in Windows or other apps before selecting **Resume automation**.

![Schedule editor with weekdays, time and upcoming dates in demo mode](images/editor-en.png)

## Pauses, skips and holidays

| What to change | How |
| --- | --- |
| One run | On an enabled time-based schedule, select **⋯ → Skip next run**. The normal pattern continues after that slot. |
| Today or a longer period | Select **⋯ → Skip today or until…** and [review the times and targets](images/skip-en.png). The selected end time is inclusive. |
| All automation | **Pause all** lets you choose a manual resume, one hour or the end of today. Check [Home](images/timed-pause-en.png) for the planned resume time and first run. **Cancel auto-resume** keeps automation paused until you resume it yourself. |
| Holidays or special hours | In [Holidays and exceptions](images/editor-dates-en.png), choose **Skip these dates** or **Only on these dates**. The schedule's starting date, weekday or interval still applies. |

For example, if you are working late, set a display-off card to skip through 22:00 today. Select **Include all display-off schedules in this period**. This skips both 21:00 and 21:25 while keeping display-on schedules, other actions, hotkeys and idle triggers unchanged.

After a skip, deletion or bulk switch, **Undo** restores the last change once within 60 seconds. Leaving Schedules or changing the configuration clears it. Actions that require individual approval return disabled. You can also clear an active skip later from the card. Missed actions are never replayed.

Add up to 128 dates from 2000 to 2099 per schedule. Paste a list or load a TXT file up to 64 KiB. Text following `#` is a comment. Loading dates changes only the draft you are editing.

```text
2027-01-01
2027-02-06~2027-02-08  # Closed
```

## Schedules and imports

![Demo schedule cards showing times and weekdays](images/schedules-en.png)

- Select a **card** to edit it. Use **⋯** on the card to duplicate or delete it. Click its **switch** or focus it and press **Space** to change one schedule while keeping time order.
- Use **⋯** at the top to turn all schedules on or off, import or export. Select the **magnifying glass** or press **Ctrl+F** to search and filter. Select the magnifying glass again to clear filters. Bulk changes only affect matching schedules. A row can disappear when it no longer matches the status filter.
- In **[list view](images/selection-en.png)**, select a column header to sort or use **Ctrl** or **Shift** to select multiple rows. Newly imported schedules are selected here.
- Select the **[clock icon](images/timeline-en.png)** to see the next 24 hours. A number groups nearby times on the timeline. For example, select **2** to highlight both the 21:00 and 21:25 rows. Each schedule keeps its own time.
- Press **Esc** to cancel a confirmation. Switches, checkboxes and tabs change instantly when Windows animations are off or high contrast is on.
- **Export** saves all schedules, date exceptions and shared preferences as JSON. Temporary skips, pause state, history, display approvals and display recovery preferences stay on this PC. Files can contain paths, key combinations and notices. Keep secrets and personal information out of schedules.
- **Import** defaults to adding schedules from a TXT or JSON file up to 1 MiB. Duplicates are excluded. Expired or conflicting schedules stay off. Check for separate Windows tasks left by an earlier program.

![Import preview and settings changes in demo mode](images/import-en.png)

| Import mode | Eligible schedules |
| --- | --- |
| Preserve original states | Keeps the saved JSON states. TXT has no per-schedule state, so eligible schedules start on. |
| Enable all eligible | Turns on eligible schedules, including ones saved as off. |
| Add all turned off | Leaves all new schedules off for later review. |

Display power, display hotkeys, notifications, volume and WAV playback are eligible. Other actions require individual review in the editor. If automation is active, newly enabled schedules can run immediately after import. A paused service stays paused.

Importing program settings is optional and off by default. The preview shows only the differences in startup delay, tray double-click behavior, 10-minute shutdown and restart reminders, and exclusion of the Korean language toggle key from hotkeys. These settings apply to the whole PC. When nothing would change, the option is hidden.

### Replacing the schedule list

1. Export JSON on the source PC. On the destination PC choose **Pause all → Until resumed manually**. If a timer is already set, choose **Cancel auto-resume** on Home.
2. Import the JSON file and select **Match this file**. [Compare the lists](images/match-en.png) to see additions, changes, deletions and unchanged schedules. **Schedules missing from the file will be deleted.** Select **Add to list** to keep the existing list.
3. Confirm changes and deletions. Review new or changed power actions, programs and simulated input individually before turning them on. Unchanged schedules keep their local IDs and skips. Review again if the file or PC settings changed during preview.
4. The service verifies a backup before replacing the list. Automation remains paused. Review the result before resuming, or use **Diagnostics → Restore backup** to go back. Scheduled backups leave this copy intact for 24 hours. A new manual backup or another replacement supersedes it.

## Recovery and clock changes

When the live database is missing or empty and a backup remains, runs and new backups are suspended. Check the backup time and schedule count in **Diagnostics** before restoring. Restore pauses automation and clears local device approvals. Use a pre-upgrade copy for a downgrade. Databases with new delay metadata are unreadable by beta.11.

A forward jump at least five minutes beyond elapsed uptime puts scheduling, automatic backups and cleanup on hold. Startup also compares uptime with the last checkpoint. A lower uptime indicates a reboot. Clock changes during a power outage can be ambiguous. Sleep counts toward elapsed uptime. Correct the clock, accept the time in **Diagnostics**, check the next run and resume. After a backward change you can also wait for the previous time.

When `--check --strict` returns 5, read `reason=` for the hold cause. Values include `tray-confirmation`, `cancel-unconfirmed`, `task-scheduler` and `pending`.

## Using the app

- **Schedules** supports weekdays, every N days, one time, idle time and time after boot. Hotkeys are available for display power. Use the 24-hour view to check timing.
- **Actions** include display on/off, wake, sleep, hibernate, shut down, restart, delayed shutdown, sign out, start/close/restart a program, keyboard combinations, clicks, volume, WAV playback, notifications and time synchronization.
- **Power actions** with warnings wait 60 seconds, with cancellation or one 10-minute deferral. Disabling the warning can allow unattended actions. Pausing cannot reverse a command already accepted by Windows. An elevation prompt still requires user approval and may outlive the reported timeout.
- **History** shows up to 500 completed entries from the last seven days. Select the 24-hour summary on Home to review failures, unexpected skips and unconfirmed results. Planned skips, pauses and routine display requests do not raise an alert.
- **Results** distinguish notifications shown from those only submitted, silent or unavailable audio output, and programs that exit within about three seconds of launch. A display or playback event cannot verify that a person read or heard the message.
- **Display control** targets all connected screens. The command result cannot confirm physical power. Unattended DDC/CI is blocked until approved for that device configuration. Test both power directions independently at least ten times per session state with a manual recovery method. Never approve an untested device.
- **Diagnostics** shows service process metrics, service and PC uptime, recovery status and backups. After low disk space or repeated failures, only previously active time-based display schedules may resume automatically. Other jobs require operator review. Missed occurrences are skipped. Clock rollback blocks automation until the clock is verified.
- **Language** follows Windows by default. Select Korean or English from Settings. Schedule names and custom text are preserved.

### Display recovery on startup and wake

In **Settings**, **Restore the display when the PC starts or wakes** is off by default. When enabled on this PC, startup or wake can apply the last recurring display setting from the previous 24 hours once. A service restart or wall clock change alone does not trigger it. Other missed jobs remain skipped.

Recovery ignores display slots before the last relevant edit or resume, one-time actions and a skipped final slot. It avoids turning off a display when input was detected or cannot be verified. Unattended display-on requires separate hardware approval. Check the last recovery request in **Diagnostics** and verify the physical screen.

## Administration

Only grant membership of `WinAutoTask Operators` to trusted administrators of this PC. Members can schedule actions that affect the active console. The service runs as LocalSystem. User programs run interactively as the logged-on user. The app has no automatic update or telemetry service. Explicit time synchronization uses the configured Windows time service.

Live data resides in `%ProgramData%\WinAutoTask\Data`. Demo data resides in `%LOCALAPPDATA%\WinAutoTask\Sandbox`.

### Retention and recovery

| Data | Retention |
| --- | --- |
| History | Up to 500 completed entries within seven days. Maintenance removes older entries and preserves in-flight actions. |
| Schedule changes | Up to 256 last edits within seven days, one per schedule. Only ID, time and type are retained. See the card menu or select a list row. |
| Duplicate prevention | Schedule and occurrence identifiers with timestamps for 400 days, without result details. |
| Diagnostics | About five minutes after service start and every 24 hours thereafter. Automatic and manual backups share one verified snapshot. |
| Recovery copies | One pre-install data folder and one pre-restore database, stored separately. These can include earlier history. |
| Previous version | One extra copy of existing data under `%ProgramData%\WinAutoTask\Backup\previous-<version>-<time>\Data`. Reinstalling the same version preserves this copy. |
| App logs | Two 512 KiB service files, two 256 KiB agent files and two 256 KiB setup files. |

When version metadata is damaged or locked, unresolved rollback copies are retained separately. The count may temporarily exceed the limits above. If recovery requires review, preserve the copies, close any open backup files and check the setup log and previous version. File times alone cannot identify the right copy.

A manual backup in Diagnostics verifies a database copy before replacing the previous snapshot. It includes schedules, preferences, execution records and duplicate prevention data. External programs, WAV files, Windows settings and personal documents are excluded. Restoring while paused replaces schedules, preferences and history, clears hardware approvals and keeps automation paused until explicit review and resume.

Export JSON from your previous version before upgrading. Older builds may be unable to open a database or file with new options or date exceptions. Review the local display recovery choice after restoring. SQLite reuses free space, so disk usage may not shrink immediately.

Run setup again to upgrade. Use Windows **Installed apps** to uninstall. Data is preserved. Review group membership before reinstalling. For managed deployment, use `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART` with `/Operator="DOMAIN\account"` or `/Operator=none`. For unattended Lite setup with a missing runtime, explicitly add `/DownloadRuntime=yes`. This permits one repair with the verified Microsoft installer only if installation returns 0 but required files are still missing. No automatic restart is required by WinAutoTask itself.

### First launch and connection problems

| What you see | What to do |
| --- | --- |
| **Connected**, no schedules | Create a schedule or import settings. Setup pauses automation, including on upgrades. Review enabled schedules before resuming. |
| The [resume dialog](images/resume-en.png) says no schedules are on | **Resume** clears the pause without enabling any schedules. To prepare schedules first, choose **Cancel**, turn them on in **Schedules**, then resume. |
| The standard edition asks for .NET at launch | Repair .NET 10 Desktop Runtime or install the offline edition. The standard edition needs the desktop runtime for the settings window and tray, and the base .NET 10 runtime for the service and setup helper. |
| **Read-only** | Ask an administrator to add your account directly to the local `WinAutoTask Operators` group. Select **Check again**. Beta 3 checks direct assignments on each request. |
| Tray unavailable | Start the tray from Home as the user signed into the local console. Do not elevate the tray. |
| **Disconnected** | Check the WinAutoTask service in Windows Services. If using an older beta, close the app and upgrade the service and desktop together. |
| Pause record mismatch or clock warning | Keep automation paused. Review Diagnostics, the system clock and enabled schedules before resuming. |

Closing the settings window leaves the service and tray running. To stop scheduled actions, choose **Pause all → Until resumed manually**. **Add schedule → Close program** requests that programs matching the selected EXE path close. Allowing forced termination can discard unsaved work.

Double-click the installer and approve the prompt. Setup suggests the user signed into this Windows session when available. Verify that this person should manage automation on this PC. If the field is empty or another user needs access, enter their `PC\name` or `DOMAIN\name`. Existing operators keep access. Direct assignments work in the current session. Changes inside a nested group may still depend on a refreshed Windows token.

To check the installed service from PowerShell without changing settings or showing any schedule details, run `& "$env:ProgramFiles\WinAutoTask\WinAutoTask.Service.exe" --check` (beta 2 or later).

Add `--strict` to read exit codes. 0 means normal, 2 disconnected, 3 rejected, 4 planned pause, 5 resume held and 6 protected or restricted. Application log events 200–204 record settled transitions (10 seconds, at most 12 per hour per service instance). See [idle measurement](measurement.md).

### Interrupted updates

- If setup detects a file lock, close the program using the file and retry. Check `State` and `Result` in `%ProgramData%\WinAutoTask\setup.log` for the service and recovery status.
- Data changed after a snapshot is copied to `Backup\changed-*\Data` before rollback. Copies are not merged automatically. Recovery keeps all copies until complete, then keeps the first and, if different, the last copy from that recovery. Regular backup limits are unchanged.
- Non-interactive setup, including SSH, uses a temporary local SYSTEM task to verify the paused service. Task Scheduler must be available. Regular control permissions stay in place.
- If the shared .NET 10 runtime is removed, run the Offline installer to repair the app. If the missing runtime prevents the uninstall helper from starting, setup checks ownership and can remove the app using Windows functions. Save your edits first. Data and backups are retained.

### Recovery behavior

If a database write temporarily fails, the service retries saving the result. Pending results are in memory and may be reported as unknown after a crash. Actions with uncertain outcomes are never automatically resent. If the database cannot be reopened with consistent settings and integrity, protection remains active.

The Service Control Manager retries after 5, 30 and 120 seconds. The health task checks for an unresponsive running service and respects an intentional stop. Three abnormal restarts within ten minutes of the same boot restrict execution to existing enabled calendar schedules for display power. Below 100 MiB free the engine blocks new dispatches. It checks storage again at 500 MiB free and resumes only eligible display schedules after a successful check. A manual pause remains in effect. Inspect Diagnostics and explicitly resume to re-enable other schedules. A damaged or inconsistent database requires operator review.

Run the tray as a standard user. An elevated tray exits to prevent automation inheriting administrator privileges.

## Build and verify

Use Windows x64 / Arm64, PowerShell 7.4+, .NET 10 SDK and Inno Setup 6.7.4. Run the commands from a fresh checkout. The compiler bootstrap step installs a verified copy under the current user's local build tools. If you already have ISCC, skip that step and pass `-Compiler <path-to-ISCC.exe>` to the build script.

```powershell
./scripts/Get-Compiler.ps1
$arch = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
./scripts/Test-RuntimeCheck.ps1 -Arch $arch
./scripts/Build.ps1 -Arch $arch
./scripts/Test-Package.ps1 -Arch $arch
./scripts/Test-Transport.ps1 -AppDirectory "artifacts/beta32/$arch/Offline/app" -Schedules 9 -Requests 100000 -TraceGc
```

The build uses locked NuGet dependencies, runs tests, and places both installers in `artifacts/beta32/<arch>/release`. For another run choose a new directory with `-Output artifacts/trial2` for build and package tests.

- To check **data migration** with a previous service build, run `./scripts/Test-SandboxUpgrade.ps1 -PreviousApp artifacts/beta8/Offline/app`. Each version opens the same disposable database, isolated from your installation.
- To measure **low load**, replace `-Requests 100000 -TraceGc` above with `-Requests 1 -ObserveSeconds 360`. The test reads the paused demo service every six seconds and checks for its first automatic backup.
- **Installation tests** run only on disposable GitHub-hosted Windows runners. Use `Measure.ps1 -Hours 72` and later `-Hours 720` on a dedicated test machine for long-duration observation.

Source code is provided under [MIT](../LICENSE). See [third-party notices](../THIRD-PARTY-NOTICES.txt). Please remove identifying information from reports and never attach live configurations, database files or full logs.
