using MultiPcKvm.Common;
using MultiPcKvm.Windows;

// ─────────────────────────────────────────────────────────────
//  확인용: 마우스가 저절로 사각형을 그리며 움직이면 성공
// ─────────────────────────────────────────────────────────────

WindowsInputSender sender = new WindowsInputSender();

Console.WriteLine("3초 뒤에 마우스가 저절로 움직입니다.");
Console.WriteLine("마우스에서 손 떼고 화면을 보세요.");
Thread.Sleep(3000);

// 화면의 네 지점을 순서대로 찍으며 사각형을 그린다.
// (좌표는 화면 왼쪽 위가 0,0 기준)
Move(200, 200);   // 왼쪽 위
Move(900, 200);   // 오른쪽 위
Move(900, 700);   // 오른쪽 아래
Move(200, 700);   // 왼쪽 아래
Move(200, 200);   // 다시 시작점으로

Console.WriteLine("\n끝. 아무 키나 누르세요.");
Console.ReadKey();


// 마우스를 한 지점으로 옮기고 잠깐 쉰다.
// (안 쉬면 너무 빨라서 움직이는 게 안 보인다)
void Move(int x, int y)
{
    sender.Apply(new InputMessage
    {
        Type = MessageType.MouseMove,
        Value1 = x,
        Value2 = y
    });

    Console.WriteLine($"  → ({x}, {y}) 로 이동");
    Thread.Sleep(600);
}
