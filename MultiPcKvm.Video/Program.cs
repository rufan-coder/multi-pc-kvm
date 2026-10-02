// ─────────────────────────────────────────────────────────────
//  영상·파일 전송 (김기령)
//
//  이 프로젝트는 라이브러리다. (예전 콘솔 시험용 Program 은 없앴다)
//  WPF 의 ScreenShareFactory 가 아래 세 클래스를 만들어 쓴다.
//
//    ScreenViewer        : IScreenViewer  — 조종하는 쪽. 상대 화면 받기
//    ScreenSharer        : IScreenSharer  — 조종당하는 쪽. 내 화면 보내기 (포트 45002, TCP)
//    FileTransferEngine  : IFileTransfer  — 양쪽 공용. 파일 하나 보내기/받기 (포트 45003, TCP)
//
//  ─── 화면 보내는 방식 (1차) ───
//
//    캡처   : GDI BitBlt (주 모니터 전체, 실제 픽셀)
//    압축   : 화면을 64×64 칸으로 나눠 "바뀐 칸만" 모아서 Deflate 로 압축
//             → 가만히 있는 화면은 거의 0 바이트, 글자는 깨지지 않음 (무손실)
//    속도   : 초당 최대 15장. 압축·전송이 밀리면 저절로 덜 보낸다.
//
//    동영상처럼 화면 전체가 계속 바뀌면 데이터가 커진다. (유선 LAN 은 충분, 무선은 느릴 수 있음)
//    다음 단계에서 Windows Graphics Capture + H.264 로 바꿀 때는
//    Internal/TileCodec.cs 와 Internal/GdiScreenCapture.cs 만 갈아 끼우면 된다.
//    (ScreenSharer / ScreenViewer 의 연결·약속 부분은 그대로)
// ─────────────────────────────────────────────────────────────
