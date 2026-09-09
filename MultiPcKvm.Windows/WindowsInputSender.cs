using MultiPcKvm.Common;

namespace MultiPcKvm.Windows
{
    // 네트워크로 받은 메시지대로 이 PC에서 실제 마우스/키보드 입력을 만들어낸다.
    // Common 의 IInputSender 설계도를 따른다.
    //
    // 예: 상대가 "마우스를 (500, 400) 으로 옮겨라" 는 메시지를 보내면
    //     이 클래스가 실제로 커서를 그 자리로 옮긴다.
    public class WindowsInputSender : IInputSender
    {
        // 메시지 하나를 받아서 종류에 맞게 처리한다.
        public void Apply(InputMessage message)
        {
            // switch = message.Type 값에 따라 갈라진다.
            //          if 를 여러 번 쓰는 것과 같지만 종류가 많을 때 더 읽기 쉽다.
            switch (message.Type)
            {
                case MessageType.MouseMove:
                    // 마우스 이동일 때는 Value1 이 X, Value2 가 Y 좌표다.
                    // (이 약속은 MessageType.cs 에 표로 적어뒀다)
                    Win32.SetCursorPos(message.Value1, message.Value2);
                    break;

                // TODO: MouseButton (클릭)  ← 다음 단계
                // TODO: KeyDown / KeyUp (키보드)  ← 그다음 단계
            }
        }
    }
}
