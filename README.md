# Windows 멀티 PC 통합 제어 및 원격 프로그램

이두람(202295026) · 김기령

## 프로젝트 구조

MultiPcKvm
├─ MultiPcKvm.Common     ← 둘이 같이 개발
│   ├─ DTO / Model
│   ├─ 공통 인터페이스
│   ├─ 상수 / 열거형
│   └─ 공통 유틸리티
│
├─ MultiPcKvm.Network    ← 김기령
│   ├─ LAN Discovery
│   ├─ TCP / UDP
│   ├─ P2P 연결
│   ├─ STUN / TURN
│   ├─ TLS
│   └─ 데이터 송수신
│
├─ MultiPcKvm.Windows    ← 이두람
│   ├─ Low-Level Keyboard Hook
│   ├─ Low-Level Mouse Hook
│   ├─ SendInput
│   ├─ DPI / 좌표 변환
│   ├─ 클립보드
│   └─ Windows Graphics Capture
│
├─ MultiPcKvm.App        ← 둘이 같이 개발 (개발·테스트용 콘솔)
│   ├─ 프로그램 진입점
│   ├─ PC 연결 관리
│   ├─ 입력 공유
│   ├─ 원격 제어
│   └─ 전체 기능 통합
│
└─ MultiPcKvm.UI         ← 나중에 추가 (WPF 최종 화면)

## 협업 규칙

- 서로 다른 프로젝트 폴더만 건드린다
- Common 을 고칠 때는 상대에게 먼저 말한다
- 작업 시작할 때 Pull, 뭐 하나 되면 Commit + Push
- 충돌이 나면 혼자 해결하지 말고 상의한다

## 개발 환경

- Windows 10 / 11
- .NET 10 (LTS)
- Visual Studio 2026