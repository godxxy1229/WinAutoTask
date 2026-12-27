# WinAutoTask beta.32 · 환경별 검증 / Compatibility

서로 다른 승인 화면은 같은 시각에 예약할 수 있습니다. 전체 화면 명령은 모든 화면과 충돌합니다. 절전 복귀 시 개별 화면의 새 예약이나 의도한 건너뛰기와 충돌하는 과거 전체 화면 명령은 생략합니다. 이때 나머지 화면도 해당 전체 명령을 받지 않습니다. 두 대 이상의 실물 장비에서 복귀 순서와 입력 후 끄기 차단을 확인하세요.

Distinct approved screens may run concurrently. An all-screen command conflicts with every target. Recovery drops a prior all-screen command if it would override a newer schedule or intentional skip for one screen. Other screens also miss that command. Verify wake order and suppression after input on physical panels.

[한국어 안내](guide.ko.md) · [English guide](guide.md) · [GitHub Actions](https://github.com/godxxy1229/WinAutoTask/actions/workflows/windows.yml)

| 환경 / Environment | 검증 범위 / Coverage |
| --- | --- |
| Windows 11 x64 | 주 배포 대상 · Primary client. Installer minimum for x64 is build 17763. |
| Windows 11 Arm64 | 시험판 · Native preview, build 22000+. Windows Arm64 CI checks native execution and installers. An x64-only .NET installation does not satisfy Arm64 setup. |
| Windows Server 2022 / 2025 x64 | CI 환경 · Installation and upgrade checks. No general Server Core or multi-user RDS support claim. |
| Windows 10 Enterprise LTSC 2019 / 2021 x64 | 현장 검증 대상 · Check the exact build and edition before use. |
| Windows 11 IoT Enterprise LTSC 2024 | 현장 검증 대상 · Test on the actual kiosk image, including write filters and shell policies. |
| Ubuntu 24.04 Arm64 | 공용 규칙 시험 · Core library CI only. No Linux desktop, tray or service package. |

[Microsoft .NET operating system support](https://learn.microsoft.com/en-us/dotnet/core/install/windows#supported-versions) · [GitHub runners](https://docs.github.com/en/actions/reference/runners/github-hosted-runners)

### beta.32 설치와 이전 / Installation and migration

- beta.26과 beta.29에서 업데이트할 때 일반판과 오프라인판, x64와 Arm64, 실행 중·무기한 중지·시간제 중지를 모두 조합해 검사합니다. 업그레이드 후에는 예약과 설정을 검토하고 직접 재개하세요.
- Each beta.26 and beta.29 upgrade is checked across both installer types, both native architectures and running, indefinite or timed pause states. Automation stays paused after upgrade. Review schedules and settings before resuming.
- 전용 런타임 시험은 격리된 러너에서 공용 Desktop 10 검색만 차단합니다. 오프라인판 자동 선택과 실제로 불러온 CLR을 확인한 뒤 공용 런타임을 복구하고 서비스를 다시 시작합니다. 기본 .NET과 SDK는 유지합니다.
- The private-runtime test hides shared Desktop 10 on an isolated runner, checks Offline automatic selection and the loaded CLR, restores Desktop 10, then restarts the service. The base .NET runtime and SDK remain installed.
- x64에서 Arm64 패키지를 빌드해도 Arm64에서 실행한 결과는 별도로 확인해야 합니다. 실제 설치와 복구 시험은 업무용 PC와 분리한 장비에서 진행하세요.
- Cross-building an Arm64 package on x64 still requires native validation on Arm64. Use a separate test PC for real installation and recovery checks.

## 격리 장비 점검 / Isolated hardware checklist

아래는 실제 장비별 미확인 항목입니다. 운영 장비에서 시험하지 마세요. 진단 화면의 OS 빌드와 아키텍처, 연결 방식, 시험 결과를 함께 기록하세요. 작업 요청 성공만으로 물리 화면의 반응을 판단할 수 없습니다.

Record build, architecture, session, display connection and actual result. Leave the feature unapproved until every applicable check passes on an isolated device.

- [ ] 런타임 변경과 PC 재부팅 · Start with no .NET installed. Verify Offline Auto on an isolated Windows client. Add and remove the matching shared runtime, reboot after each change and check the service, tray, desktop and pause state.

- [ ] 일반 계정과 UAC · Install with a standard operator account and elevation. Confirm access without signing out.
- [ ] 원격·잠금 · During a timed pause, switch between the console, RDP, lock and sign-out. Verify the reason for a hold, then one resume after acknowledgment. Confirm no replay.
- [ ] 개별 모니터 · Test both power directions with two displays. Swap ports, disconnect the dock and replace the selected display. A missing or ambiguous target must never power off another screen. Some identical displays report the same serial even after replacement. Clear approvals before replacing a screen.
- [ ] 무인 제어 · Verify at least ten off/on cycles per supported state, including before sign-in and while locked. Confirm non-target screens remain unchanged.
- [ ] 절전·복귀 · Test wake timers with each available sleep mode and the actual AC/battery policy. Confirm late power actions stay skipped.
- [ ] 장기 안정성 · Compare the three [measurement profiles](measurement.md) over 24 hours. Inspect process uptime, CPU, memory and handles at 72 hours and 30 days. Retain only de-identified summaries.
