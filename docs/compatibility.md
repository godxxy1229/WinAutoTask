# WinAutoTask beta.11 · 환경별 검증 / Compatibility

[한국어 안내](guide.ko.md) · [English guide](guide.md) · [GitHub Actions](https://github.com/godxxy1229/WinAutoTask/actions/workflows/windows.yml)

| 환경 / Environment | 검증 범위 / Coverage |
| --- | --- |
| Windows 11 x64 | 주 배포 대상 · Primary client. Installer minimum for x64 is build 17763. |
| Windows 11 Arm64 | 시험판 · Native preview, build 22000+. Windows Arm64 CI checks native execution and installers. An x64-only .NET installation does not satisfy Arm64 setup. |
| Windows Server 2025 x64 | CI 환경 · Automated test host. No general Server Core or multi-user RDS support claim. |
| Windows 10 Enterprise LTSC 2019 / 2021 x64 | 현장 검증 대상 · Check the exact build and edition before use. |
| Windows 11 IoT Enterprise LTSC 2024 | 현장 검증 대상 · Test on the actual kiosk image, including write filters and shell policies. |
| Ubuntu 24.04 Arm64 | 공용 규칙 시험 · Core library CI only. No Linux desktop, tray or service package. |

[Microsoft .NET operating system support](https://learn.microsoft.com/en-us/dotnet/core/install/windows#supported-versions) · [GitHub runners](https://docs.github.com/en/actions/reference/runners/github-hosted-runners)

## 격리 장비 점검 / Isolated hardware checklist

아래는 실제 장비별 미확인 항목입니다. 운영 장비에서 시험하지 마세요. 진단 화면의 OS 빌드와 아키텍처, 연결 방식, 시험 결과를 함께 기록하세요. 작업 요청 성공만으로 물리 화면의 반응을 판단할 수 없습니다.

Record build, architecture, session, display connection and actual result. Leave the feature unapproved until every applicable check passes on an isolated device.

- [ ] 일반 계정과 UAC · Install with a standard operator account and elevation. Confirm access without signing out.
- [ ] 원격·잠금 · During a timed pause, switch between the console, RDP, lock and sign-out. Verify the reason for a hold, then one resume after acknowledgment. Confirm no replay.
- [ ] 개별 모니터 · Test both power directions with two displays. Swap ports, disconnect the dock and replace the selected display. A missing or ambiguous target must never power off another screen. Some identical displays report the same serial even after replacement. Clear approvals before replacing a screen.
- [ ] 무인 제어 · Verify at least ten off/on cycles per supported state, including before sign-in and while locked. Confirm non-target screens remain unchanged.
- [ ] 절전·복귀 · Test wake timers with each available sleep mode and the actual AC/battery policy. Confirm late power actions stay skipped.
- [ ] 장기 안정성 · Compare the three [measurement profiles](measurement.md) over 24 hours. Inspect process uptime, CPU, memory and handles at 72 hours and 30 days. Retain only de-identified summaries.
