using System.Runtime.InteropServices;

namespace MultiPcKvm.Windows
{
    // Windows 가 제공하는 기능(Win32 API)을 C#에서 쓰기 위한 선언 모음.
    //
    // 마우스 조작 같은 건 C#에 기본으로 없다.
    // Windows 안에 이미 들어있는 user32.dll 이라는 파일에 그 기능이 있고,
    // 여기에 "그 함수를 쓰겠다" 고 선언해두면 C#에서 부를 수 있게 된다.
    //
    // 필요한 게 생길 때마다 여기에 하나씩 추가한다.
    internal static class Win32
    {
        // ── 마우스 커서 ────────────────────────────────────────

        // 커서를 지정한 화면 좌표로 즉시 옮긴다.
        // 화면 왼쪽 위 구석이 (0, 0) 이고, 오른쪽·아래로 갈수록 숫자가 커진다.
        //
        // DllImport = "user32.dll 안에 있는 SetCursorPos 함수를 쓰겠다"
        // extern    = "이 함수의 내용은 여기 없다. 밖에 있다"
        //             그래서 중괄호 { } 없이 세미콜론으로 끝난다.
        [DllImport("user32.dll")]
        public static extern bool SetCursorPos(int X, int Y);

        // TODO: 클릭, 키보드 입력에 필요한 선언은 다음 단계에서 추가
    }
}
