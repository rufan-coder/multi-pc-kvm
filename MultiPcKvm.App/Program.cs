using System.Collections.Concurrent;
using MultiPcKvm.App;
using MultiPcKvm.Common;
using MultiPcKvm.Network.Transport;
using MultiPcKvm.Windows;

// ─────────────────────────────────────────────────────────────
//  전체 연결 테스트
//
//  지금까지 만든 조각을 전부 이어서 한 번에 돌린다.
//
//    가짜 입력 → InputRouter → TcpTransport ──TCP──→ TcpTransport
//                                                         ↓
//                                              WindowsInputSender
//                                                         ↓
//                                                    진짜 커서
//
//  PC 가 한 대뿐이라 자기 자신에게 연결한다 (127.0.0.1).
//  그래도 진짜 TCP 소켓을 타고 나갔다 들어오므로
//  두 PC 사이의 통신과 구조가 똑같다.
//
//  성공하면 커서가 저절로 움직인다.
// ─────────────────────────────────────────────────────────────

Console.WriteLine();
Console.WriteLine("=== 전체 연결 테스트 ===");
Console.WriteLine();

// 실제 화면 크기를 가져온다.
int screenW = Screen.Width;
int screenH = Screen.Height;
Console.WriteLine($"화면 크기: {screenW} × {screenH}");


// ── 1. 받는 쪽 준비 ──────────────────────────────────────────

WindowsInputSender realSender = new WindowsInputSender();
TcpTransport server = new TcpTransport();

int receivedCount = 0;

// 메시지가 도착하면 실제 입력으로 실행한다.
// 이 한 줄이 "받는 쪽" 전부다. 받는 쪽은 아무 판단도 하지 않는다.
server.MessageReceived += (msg) =>
{
    receivedCount++;
    realSender.Apply(msg);
};

server.StartListening(Constants.InputPort);
Console.WriteLine($"서버 대기 시작 (포트 {Constants.InputPort})");


// ── 2. 보내는 쪽 준비 ────────────────────────────────────────

TcpTransport client = new TcpTransport();

bool connected = await client.ConnectAsync("127.0.0.1", Constants.InputPort);

if (!connected)
{
    Console.WriteLine("연결 실패. 방화벽이 막았거나 포트가 사용 중일 수 있습니다.");
    Console.ReadKey();
    return;
}

// 연결이 실제로 자리잡을 시간을 준다.
await Task.Delay(300);
Console.WriteLine("연결 성공");


// ── 3. 보내기 전용 통 ────────────────────────────────────────
//
// 메시지를 통에 던져넣기만 하고, 실제 전송은 별도 작업이 맡는다.
//
// 왜 이렇게 하는가:
//   입력이 잡히는 곳에서 곧바로 네트워크로 보내면 안 된다.
//   전송은 느릴 수 있고, 그동안 입력 처리가 멈춰버린다.
//   나중에 진짜 후킹을 붙이면 0.3초 제한에 걸려서 후킹이 해제된다.
//
//   그리고 통을 쓰면 보내는 순서가 보장된다.
//   여러 곳에서 동시에 보내면 순서가 뒤바뀔 수 있는데,
//   통에서 하나씩 꺼내 보내면 넣은 순서 그대로 나간다.

BlockingCollection<InputMessage> outbox = new BlockingCollection<InputMessage>();

Task sendLoop = Task.Run(async () =>
{
    // GetConsumingEnumerable = 통에 뭔가 들어올 때까지 기다렸다가 하나씩 꺼낸다.
    foreach (InputMessage msg in outbox.GetConsumingEnumerable())
    {
        try
        {
            await client.SendAsync(msg);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"전송 실패: {ex.Message}");
        }
    }
});


// ── 4. 두뇌 연결 ─────────────────────────────────────────────

FakeCapture capture = new FakeCapture();

InputRouter router = new InputRouter(capture, realSender)
{
    LocalWidth = screenW,
    LocalHeight = screenH,
    RemoteAt = RemotePosition.Right,

    // 상대 화면도 같은 크기로 둔다 (실제로는 같은 PC니까)
    RemoteWidth = screenW,
    RemoteHeight = screenH
};

int sentCount = 0;

// ★ 여기가 두람님 코드와 김기령님 코드가 만나는 지점이다.
router.SendToRemote += (msg) =>
{
    sentCount++;
    outbox.Add(msg);        // 통에 던져넣기만 하고 즉시 돌아온다
};

router.LocationChanged += (prev, next, why) =>
{
    Console.WriteLine($"  >> {prev} → {next}   ({why})");
};


// ── 5. 실행 ──────────────────────────────────────────────────

Console.WriteLine();
Console.WriteLine("3초 뒤에 시작합니다. 커서에서 손 떼고 화면을 보세요.");
Console.WriteLine("커서가 화면 왼쪽으로 점프한 뒤 사각형을 그리면 성공입니다.");
await Task.Delay(3000);

Console.WriteLine();
Console.WriteLine("--- 화면 오른쪽 끝에 닿았다고 알린다 ---");

// 가짜로 "커서가 오른쪽 끝에 있다" 고 알린다.
// → InputRouter 가 상대 PC 로 넘긴다
// → 상대 화면 왼쪽 가운데 좌표가 TCP 로 전송된다
// → 받는 쪽이 실제로 커서를 그리로 옮긴다
capture.Move(screenW - 1, screenH / 2);

await Task.Delay(800);

Console.WriteLine("--- 이동량을 보내서 사각형을 그린다 ---");

// 사각형 한 변씩. 한 번에 크게 움직이지 않고 잘게 나눠 보낸다.
// 실제 마우스도 이렇게 잘게 들어온다.
await DrawLine(+8, 0, 60);    // 오른쪽
await DrawLine(0, +6, 60);    // 아래
await DrawLine(-8, 0, 60);    // 왼쪽
await DrawLine(0, -6, 60);    // 위

await Task.Delay(500);

Console.WriteLine();
Console.WriteLine("--- 커서를 내 PC 로 되찾아온다 ---");
router.ForceComeBack();

await Task.Delay(500);


// ── 6. 결과 ──────────────────────────────────────────────────

Console.WriteLine();
Console.WriteLine("------------------------------------------------");
Console.WriteLine($"  보낸 메시지   : {sentCount} 개");
Console.WriteLine($"  받은 메시지   : {receivedCount} 개");
Console.WriteLine($"  유실          : {sentCount - receivedCount} 개");
Console.WriteLine();

if (receivedCount == sentCount && sentCount > 0)
{
    Console.WriteLine("  [성공] 하나도 안 잃고 전부 도착했습니다.");
    Console.WriteLine("         TCP 이므로 유실이 0이어야 정상입니다.");
}
else
{
    Console.WriteLine("  [확인 필요] 개수가 다릅니다.");
}

Console.WriteLine();
Console.WriteLine("커서가 화면에서 사각형을 그렸다면 전체 연결 성공입니다.");
Console.WriteLine("아무 키나 누르면 종료합니다.");
Console.ReadKey();

// 정리
outbox.CompleteAdding();
await sendLoop;
client.Disconnect();
server.Disconnect();


// ── 도우미 ───────────────────────────────────────────────────

// 한 방향으로 여러 번 조금씩 움직인다.
async Task DrawLine(int dx, int dy, int times)
{
    for (int i = 0; i < times; i++)
    {
        capture.MoveDelta(dx, dy);
        await Task.Delay(8);        // 눈으로 볼 수 있게 천천히
    }
    Console.WriteLine($"    한 변 완료  ({dx}, {dy}) × {times}");
}


// ─────────────────────────────────────────────────────────────
//  보조 클래스
// ─────────────────────────────────────────────────────────────

// 입력을 흉내내는 가짜 가로채기.
// 진짜 후킹 대신 쓰므로 키보드·마우스가 막히지 않는다.
class FakeCapture : IInputCapture
{
    public event Action<InputMessage>? InputCaptured;
    public bool SwallowInput { get; set; }

    public void KeepAlive() { }
    public void Start() { }
    public void Stop() { }

    public void Move(int x, int y) => InputCaptured?.Invoke(new InputMessage
    {
        Type = MessageType.MouseMove, Value1 = x, Value2 = y
    });

    public void MoveDelta(int dx, int dy) => InputCaptured?.Invoke(new InputMessage
    {
        Type = MessageType.MouseMoveDelta, Value1 = dx, Value2 = dy
    });
}

// 화면 크기를 알아내기 위한 최소한의 선언
static class Screen
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    public static int Width => GetSystemMetrics(0);
    public static int Height => GetSystemMetrics(1);
}
