# WinAutoTask

[English](README.md) · [주요 화면](#주요-화면) · [설치 파일 받기](https://github.com/godxxy1229/WinAutoTask/releases) · [사용 및 문제 해결](docs/guide.ko.md) · [MIT](LICENSE)

Windows PC에서 모니터 전원, 프로그램 실행, 알림 등을 예약합니다. 설정 창을 닫아도 서비스가 예약을 관리합니다.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/cards-dark-ko.png">
  <img src="docs/images/schedules-ko.png" alt="예약 카드에서 실행 시각, 요일과 켜짐 상태를 확인하는 모습">
</picture>

## 설치 파일 선택

이 소스는 **0.2.0-beta.32** 후보입니다. Windows **설정 → 시스템 → 정보 → 시스템 종류**를 확인한 뒤 [공개된 릴리스](https://github.com/godxxy1229/WinAutoTask/releases)에서 맞는 파일 하나를 선택하세요.

| 설치 방식 | Windows x64 | Windows 11 Arm64 시험판 |
| --- | --- | --- |
| 일반 | `WinAutoTask-Setup-x64.exe` | `WinAutoTask-Setup-arm64.exe` |
| 오프라인 | `WinAutoTask-Offline-x64.exe` | `WinAutoTask-Offline-arm64.exe` |

일반판은 필요할 때 동의 후 같은 아키텍처의 .NET 10 Desktop Runtime을 추가합니다. .NET 8은 유지됩니다. 오프라인판은 기존 런타임을 사용하거나 앱 전용 런타임을 [압축해 설치](docs/guide.ko.md#설치-저장-공간)합니다.

**beta.32**에서는 홈에서 서비스·트레이 응답과 자동화 상태를 따로 확인합니다. 가져오기 전에 [같은 화면의 다음 켜기 시각](docs/images/import-paired-ko.png)을 확인하세요. [중지·복구 안내](docs/guide.ko.md#beta32-사용-팁) · [재개 전 확인](docs/images/resume-warning-ko.png) · [30초 연습](docs/images/practice-result-ko.png)

## 첫 예약 만들기

1. 설치 파일을 더블 클릭하고 관리자 권한을 승인합니다. **운영자 계정**에 예약을 관리할 사용자를 지정하면 로그아웃이나 재부팅 없이 편집할 수 있습니다.
2. [첫 화면](docs/images/start-ko.png)에서 **새 예약 만들기**를 눌러 동작과 시간을 정하고 [다음 세 번의 실행 시각](docs/images/editor-ko.png)을 확인한 뒤 저장합니다.
3. 설치 직후에는 **일시 중지**가 정상입니다. 실행할 예약만 켠 뒤 **자동화 재개**를 누르고 [확인창](docs/images/resume-ko.png)에서 다음 예약과 10분 안의 전원 작업을 확인하세요.

[예약 카드](docs/images/schedules-ko.png)를 누르면 편집할 수 있습니다. 여러 건을 바꾸려면 [목록 보기](docs/images/selection-ko.png)를, [가져오기](docs/images/import-ko.png)와 JSON 내보내기는 상단 **⋯**를 누르세요.

- **오늘만 늦게 끝난다면** 홈의 [오늘만 미루기](docs/images/delay-ko.png)로 원하는 시각까지 모니터 끄기만 건너뛰세요.
- **휴무일이 있다면** 목록에서 예약을 여러 개 선택하고 [휴무일 지정](docs/images/day-off-ko.png)을 누르세요.
- **다른 PC와 예약을 맞추려면** JSON을 가져와 [추가·변경·삭제될 예약](docs/images/match-ko.png)을 확인하세요. [교체 전 백업과 원복 방법](docs/guide.ko.md#예약-목록-교체)도 확인하세요.

> 서명 전 시험판입니다. 별도 PC에서 검증한 뒤 사용하세요. 의료기기, 환자 감시, 생명 유지 등 안전에 직접 영향을 주는 장비에는 사용하지 마세요.

## 주요 화면

모의 예약으로 촬영한 화면입니다. 이미지를 누르면 크게 볼 수 있습니다.

[편집 중 일시 중지 요청](docs/images/waiting-pause-ko.png) · [기존 프로그램 동시 실행 안내](docs/images/legacy-ko.png)

| 홈 · 서비스 상태와 다음 예약 | 타임라인 · 앞으로 24시간 |
| --- | --- |
| [![홈 · 서비스 상태와 다음 예약](docs/images/home-ko.png)](docs/images/home-ko.png) | [![타임라인 · 앞으로 24시간](docs/images/timeline-ko.png)](docs/images/timeline-ko.png) |

<details>
<summary>저장소 보호 중이거나 재개하기 전에 확인할 사항</summary>

| 저장소 보호 중 · 복구 후 동작 | 재개 전 · 전원 작업과 자동 켜기 |
| --- | --- |
| [![저장소 보호와 중지 선택](docs/images/storage-protected-ko.png)](docs/images/storage-protected-ko.png) | [![재개 전 경고 요약](docs/images/resume-warning-ko.png)](docs/images/resume-warning-ko.png) |

</details>

<details>
<summary>일시 중지, 건너뛰기, 휴무일, 다른 PC와 예약 맞추기</summary>

| 재개 시각과 첫 예약 | 같은 시간대의 모니터 끄기 건너뛰기 |
| --- | --- |
| [![재개 시각과 첫 예약](docs/images/timed-pause-ko.png)](docs/images/timed-pause-ko.png) | [![건너뛸 예약 미리보기](docs/images/skip-ko.png)](docs/images/skip-ko.png) |

| 휴일 및 예외 날짜 | 파일과 현재 예약 비교 |
| --- | --- |
| [![휴일 및 예외 날짜](docs/images/editor-dates-ko.png)](docs/images/editor-dates-ko.png) | [![파일과 현재 예약 비교](docs/images/match-ko.png)](docs/images/match-ko.png) |

</details>

<details>
<summary>첫 실행, 편집, 여러 건 선택, 가져오기</summary>

| 첫 예약 만들기 | 편집과 다음 실행 미리보기 |
| --- | --- |
| [![첫 예약 만들기](docs/images/start-ko.png)](docs/images/start-ko.png) | [![편집과 다음 실행 미리보기](docs/images/editor-ko.png)](docs/images/editor-ko.png) |

| 목록과 일괄 변경 | TXT·JSON 가져오기 전 검토 |
| --- | --- |
| [![목록과 일괄 변경](docs/images/selection-ko.png)](docs/images/selection-ko.png) | [![TXT·JSON 가져오기 전 검토](docs/images/import-ko.png)](docs/images/import-ko.png) |

</details>

<details>
<summary>실행 기록, 설정, 진단, 자동화 재개</summary>

| 기록 · 실행 결과 확인 | 설정 · 실행 옵션과 언어 |
| --- | --- |
| [![기록 · 실행 결과 확인](docs/images/history-ko.png)](docs/images/history-ko.png) | [![설정 · 실행 옵션과 언어](docs/images/settings-ko.png)](docs/images/settings-ko.png) |

| 진단 · 리소스와 백업 | 자동화 재개 확인 |
| --- | --- |
| [![진단 · 리소스와 백업](docs/images/diagnostics-ko.png)](docs/images/diagnostics-ko.png) | [![자동화 재개 확인](docs/images/resume-ko.png)](docs/images/resume-ko.png) |

</details>

<details>
<summary>다크 모드, 고대비, 좁은 창</summary>

| 다크 모드 | 고대비 모의 화면 |
| --- | --- |
| [![다크 모드](docs/images/cards-dark-ko.png)](docs/images/cards-dark-ko.png) | [![고대비 모의 화면](docs/images/cards-contrast-ko.png)](docs/images/cards-contrast-ko.png) |

[한 열로 표시되는 좁은 창 보기](docs/images/cards-narrow-ko.png)

</details>
