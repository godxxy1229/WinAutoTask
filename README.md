# WinAutoTask

[한국어](README.ko.md) · [Download](https://github.com/godxxy1229/WinAutoTask/releases) · [User guide and troubleshooting](docs/guide.md) · [MIT](LICENSE)

Schedule display power, programs and reminders on Windows. The service keeps track of schedules after you close the settings window.

![WinAutoTask Home in demo mode showing service status, the next schedule and today's activity](docs/images/home-en.png)

## Choose an installer

This guide covers **0.2.0-beta.3**. Check the version under [Releases](https://github.com/godxxy1229/WinAutoTask/releases) and download one installer.

| Windows x64 | Installer |
| --- | --- |
| **Standard** · Asks before downloading the .NET 10 Desktop Runtime if needed | `WinAutoTask-Setup-x64.exe` |
| **Offline** · Includes the runtime for PCs without internet access | `WinAutoTask-Offline-x64.exe` |

## Create your first schedule

1. Double-click the installer and approve the administrator prompt. Choose the Windows user who will manage schedules as the **operator account**. That user can edit without signing out or restarting.
2. Select **Create schedule** on the [Home screen](docs/images/start-en.png). Choose an action and time, [preview the next three runs](docs/images/editor-en.png) and save.
3. Automation starts **paused**. Turn on only the schedules you want, then select **Resume automation**.

Use [Schedules](docs/images/schedules-en.png) to switch schedules on or off and export your configuration as JSON. The [import preview](docs/images/import-en.png) shows what will turn on and what needs individual review.

> This is an unsigned beta. Test it on a spare PC. Never use it for medical equipment, patient monitoring, life support or other safety-critical systems.
