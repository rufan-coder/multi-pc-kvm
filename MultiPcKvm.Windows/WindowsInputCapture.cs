using MultiPcKvm.Common;

namespace MultiPcKvm.Windows
{
    // 내 PC의 마우스/키보드 움직임을 가로채서 메시지로 바꾼다.
    // Common 의 IInputCapture 설계도를 따른다.
    //
    // WindowsInputSender 와 정반대 역할이다.
    //   이 클래스           : 내 입력      → InputMessage
    //   WindowsInputSender : InputMessage → 이 PC의 입력
    public class WindowsInputCapture : IInputCapture
    {
        // 마우스가 움직이거나 키를 누를 때마다 발생한다.
        // (아직 아무도 안 쓰니까 "사용되지 않음" 경고가 뜰 수 있다. 정상이다)
        public event Action<InputMessage>? InputCaptured;

        // true 면 입력을 이 PC에 전달하지 않고 삼켜버린다.
        // 커서가 상대 PC로 넘어가 있는 동안 필요하다.
        public bool SwallowInput { get; set; }

        public void Start()
        {
            // TODO: 마우스/키보드 후킹 시작
        }

        public void Stop()
        {
            // TODO: 후킹 중지
        }
    }
}
