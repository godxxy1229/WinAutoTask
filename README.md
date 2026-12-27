# WinAutoTask

[한국어](README.ko.md) · [Screenshots](#screenshots) · [Download](https://github.com/godxxy1229/WinAutoTask/releases) · [User guide and troubleshooting](docs/guide.md) · [MIT](LICENSE)

Schedule display power, programs and reminders on Windows. The service keeps track of schedules after you close the settings window.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/cards-dark-en.png">
  <img src="docs/images/schedules-en.png" alt="Schedule cards showing times, weekdays and on/off switches">
</picture>

## Choose an installer

This source tree targets **0.2.0-beta.32**. Check **Settings → System → About → System type** and choose one matching installer from the [published releases](https://github.com/godxxy1229/WinAutoTask/releases).

| Installer | Windows x64 | Windows 11 Arm64 preview |
| --- | --- | --- |
| Standard | `WinAutoTask-Setup-x64.exe` | `WinAutoTask-Setup-arm64.exe` |
| Offline | `WinAutoTask-Offline-x64.exe` | `WinAutoTask-Offline-arm64.exe` |

Standard asks before adding the matching .NET 10 Desktop Runtime and keeps .NET 8. Offline reuses a compatible runtime or [compresses a private copy](docs/guide.md#installation-storage).

**beta.32** shows service, tray and automation status separately. Before importing a display-off schedule, check [when the same display is scheduled to turn on again](docs/images/import-paired-en.png). [Pause and recovery guide](docs/guide.md#using-beta32) · [Resume preview](docs/images/resume-warning-en.png) · [30-second practice](docs/images/practice-result-en.png)

## Create your first schedule

1. Double-click the installer and approve the administrator prompt. Choose the Windows user who will manage schedules as the **operator account**. That user can edit without signing out or restarting.
2. Select **Create schedule** on the [Home screen](docs/images/start-en.png). Choose an action and time, [preview the next three runs](docs/images/editor-en.png) and save.
3. Automation starts **paused**. Turn on only the schedules you want, select **Resume automation** and check the next run and upcoming power actions in the [confirmation dialog](docs/images/resume-en.png).

Select a [schedule card](docs/images/schedules-en.png) to edit it. Use [list view](docs/images/selection-en.png) for multiple selections or **⋯** at the top to [preview an import](docs/images/import-en.png) or export JSON.

- **Working late today?** Use [Postpone for today](docs/images/delay-en.png) on Home to skip display-off runs until a chosen time.
- **Closed for a holiday?** Select schedules in list view and [set days off together](docs/images/day-off-en.png).
- **Setting up another PC?** Import JSON to [compare schedules](docs/images/match-en.png). Review [replacement and recovery](docs/guide.md#replacing-the-schedule-list) before applying changes.

> This is an unsigned beta. Test it on a spare PC. Never use it for medical equipment, patient monitoring, life support or other safety-critical systems.

## Screenshots

These screenshots use demo schedules. Select an image to view it at full size.

[Pause requested during editing](docs/images/waiting-pause-en.png) · [Another automation app is running](docs/images/legacy-en.png)

| Home · Service status and next run | Timeline · Next 24 hours |
| --- | --- |
| [![Home · Service status and next run](docs/images/home-en.png)](docs/images/home-en.png) | [![Timeline · Next 24 hours](docs/images/timeline-en.png)](docs/images/timeline-en.png) |

<details>
<summary>What happens after recovery or when you resume</summary>

| Storage protection and recovery | Power actions and display warnings |
| --- | --- |
| [![Pause options during storage recovery](docs/images/storage-protected-en.png)](docs/images/storage-protected-en.png) | [![Resume warning summary](docs/images/resume-warning-en.png)](docs/images/resume-warning-en.png) |

</details>

<details>
<summary>Timed pauses, skips, holidays and matching another PC</summary>

| Resume time and first run | Skip display-off schedules together |
| --- | --- |
| [![First run after resume](docs/images/timed-pause-en.png)](docs/images/timed-pause-en.png) | [![Preview a skip](docs/images/skip-en.png)](docs/images/skip-en.png) |

| Holiday dates | Compare the file with this PC |
| --- | --- |
| [![Holiday dates](docs/images/editor-dates-en.png)](docs/images/editor-dates-en.png) | [![Compare schedules](docs/images/match-en.png)](docs/images/match-en.png) |

</details>

<details>
<summary>First run, editor, multiple selection and import</summary>

| First schedule | Editor and upcoming runs |
| --- | --- |
| [![First schedule](docs/images/start-en.png)](docs/images/start-en.png) | [![Editor and upcoming runs](docs/images/editor-en.png)](docs/images/editor-en.png) |

| List and bulk changes | TXT and JSON import preview |
| --- | --- |
| [![List and bulk changes](docs/images/selection-en.png)](docs/images/selection-en.png) | [![TXT and JSON import preview](docs/images/import-en.png)](docs/images/import-en.png) |

</details>

<details>
<summary>History, settings, diagnostics and resuming automation</summary>

| History · Results | Settings · Options and language |
| --- | --- |
| [![History · Results](docs/images/history-en.png)](docs/images/history-en.png) | [![Settings · Options and language](docs/images/settings-en.png)](docs/images/settings-en.png) |

| Diagnostics · Resources and backup | Resume confirmation |
| --- | --- |
| [![Diagnostics · Resources and backup](docs/images/diagnostics-en.png)](docs/images/diagnostics-en.png) | [![Resume confirmation](docs/images/resume-en.png)](docs/images/resume-en.png) |

</details>

<details>
<summary>Dark mode, high contrast and narrow windows</summary>

| Dark mode | Simulated high contrast |
| --- | --- |
| [![Dark mode](docs/images/cards-dark-en.png)](docs/images/cards-dark-en.png) | [![Simulated high contrast](docs/images/cards-contrast-en.png)](docs/images/cards-contrast-en.png) |

[See the single-column layout in a narrow window](docs/images/cards-narrow-en.png)

</details>
