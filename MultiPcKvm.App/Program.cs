using MultiPcKvm.Common;

// 1) 보낼 메시지를 하나 만든다 (마우스가 100, 200 으로 움직였다고 가정)
InputMessage 원본 = new InputMessage
{
    Type = MessageType.MouseMove,
    Value1 = 100,
    Value2 = 200
};

// 2) 바이트로 바꾼다 — 실제로는 이 상태로 네트워크를 타고 간다
byte[] 바이트 = 원본.ToBytes();

// 3) 받은 쪽이 하는 일: 바이트를 다시 메시지로 되돌린다
InputMessage 복원 = InputMessage.FromBytes(바이트);

// 4) 보낸 것과 받은 것이 같은지 눈으로 확인
Console.WriteLine($"보낸 것 : {원본.Type}, {원본.Value1}, {원본.Value2}");
Console.WriteLine($"바이트   : {바이트.Length}개");
Console.WriteLine($"받은 것 : {복원.Type}, {복원.Value1}, {복원.Value2}");