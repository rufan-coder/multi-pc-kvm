using MultiPcKvm.Common;

namespace MultiPcKvm.Wpf
{
    // ─────────────────────────────────────────────────────────────
    //  화면 보기·파일 전송 기능을 만드는 곳. (김기령님 코드와 WPF 를 잇는 한 지점)
    //
    //  지금은 영상·파일 전송 기능(김기령님)이 아직 없어서 null 을 돌려준다.
    //  null 이면 WPF 는
    //    · 조종하는 쪽: 화면 창에 "영상 기능이 아직 없습니다" 를 띄운다. (창 위 마우스·키보드 전달은 된다)
    //    · 조종당하는 쪽: 화면 보내기를 시작하지 않는다.
    //    · 파일 버튼: "파일 전송 기능이 아직 연결되지 않았습니다" 를 띄운다.
    //
    //  영상 기능이 들어오면 여기 두 줄만 바꾸면 된다.
    //    예) return new MultiPcKvm.Video.ScreenViewer();
    //        return new MultiPcKvm.Video.ScreenSharer();
    //        return new MultiPcKvm.Video.FileTransfer();   (실제 이름은 김기령님이 정한 것으로)
    //  그때 MultiPcKvm.Wpf.csproj 에 MultiPcKvm.Video 참조도 추가한다.
    //  (Video 는 net10.0-windows10.0.19041.0 이라 Wpf 의 TargetFramework 도 같이 올려야 한다)
    // ─────────────────────────────────────────────────────────────
    public static class ScreenShareFactory
    {
        // 조종하는 쪽: 상대 화면 받기. 없으면 null.
        public static IScreenViewer? CreateViewer() => null;

        // 조종당하는 쪽: 내 화면 보내기. 없으면 null.
        public static IScreenSharer? CreateSharer() => null;

        // 파일 보내기·받기 (양쪽 PC 공용). 없으면 null.
        public static IFileTransfer? CreateFileTransfer() => null;
    }
}
