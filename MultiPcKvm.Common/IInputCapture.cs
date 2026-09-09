using System;

namespace MultiPcKvm.Common
{
    // ─────────────────────────────────────────────────────────────
    //  Windows 담당(이두람)이 만들 것의 설계도 ① — 입력을 "가로채는" 쪽
    // ─────────────────────────────────────────────────────────────
    //
    // 내 PC의 마우스/키보드 움직임을 붙잡아서 InputMessage 로 바꿔주는 역할.
    // 실제 구현은 Windows 의 Low-Level Hook 을 쓰지만,
    // 이 설계도를 쓰는 쪽은 그런 걸 몰라도 된다.
    //
    // 구현 예정: WindowsInputCapture
    public interface IInputCapture
    {
        // 마우스가 움직이거나 키를 누를 때마다 발생한다.
        event Action<InputMessage>? InputCaptured;

        // true 로 바꾸면 입력을 이 PC에 전달하지 않고 삼켜버린다.
        //
        // 커서가 상대 PC로 넘어가 있는 동안 반드시 true 여야 한다.
        // 안 그러면 내 화면의 커서도 같이 움직여서, 두 PC의 커서가
        // 동시에 움직이는 이상한 상태가 된다.
        bool SwallowInput { get; set; }

        // 가로채기 시작
        void Start();

        // 가로채기 중지
        void Stop();
    }
}
