# WinAutoTask

[English](README.md) · [설치 파일 받기](https://github.com/godxxy1229/WinAutoTask/releases) · [사용 및 문제 해결](docs/guide.ko.md) · [MIT](LICENSE)

Windows PC에서 모니터 전원, 프로그램 실행, 알림 등을 예약합니다. 설정 창을 닫아도 서비스가 예약을 관리합니다.

![모의 모드의 홈 화면에서 서비스 상태와 다음 예약, 오늘의 일정을 확인하는 모습](docs/images/home-ko.png)

## 설치 파일 선택

이 안내는 **0.2.0-beta.3** 기준입니다. [릴리스](https://github.com/godxxy1229/WinAutoTask/releases)에서 버전을 확인하고 파일 하나를 선택하세요.

| Windows x64 | 설치 파일 |
| --- | --- |
| **일반 설치** · .NET 10 Desktop Runtime이 없으면 동의 후 다운로드 | `WinAutoTask-Setup-x64.exe` |
| **오프라인 설치** · 인터넷 없이 설치할 수 있도록 런타임 포함 | `WinAutoTask-Offline-x64.exe` |

## 첫 예약 만들기

1. 설치 파일을 더블 클릭하고 관리자 권한을 승인합니다. **운영자 계정**에 예약을 관리할 사용자를 지정하면 로그아웃이나 재부팅 없이 편집할 수 있습니다.
2. [첫 화면](docs/images/start-ko.png)에서 **새 예약 만들기**를 눌러 동작과 시간을 정하고 [다음 세 번의 실행 시각](docs/images/editor-ko.png)을 확인한 뒤 저장합니다.
3. 설치 직후에는 **일시 중지**가 정상입니다. 실행할 예약만 켠 뒤 **자동화 재개**를 누르세요.

[예약 탭](docs/images/schedules-ko.png)에서 예약을 켜고 끄거나 전체 설정을 JSON으로 내보낼 수 있습니다. [가져오기 미리보기](docs/images/import-ko.png)에서 켜질 예약과 개별 확인이 필요한 작업을 확인하세요.

> 서명 전 시험판입니다. 별도 PC에서 검증한 뒤 사용하세요. 의료기기, 환자 감시, 생명 유지 등 안전에 직접 영향을 주는 장비에는 사용하지 마세요.
