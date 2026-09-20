using MultiPcKvm.App;
using MultiPcKvm.Common;
using MultiPcKvm.Network.Configuration;
using MultiPcKvm.Network.Connection;
using MultiPcKvm.Windows;

// ─────────────────────────────────────────────────────────────
//  전체 조립 테스트
//
//  두 개의 KvmSession 을 한 PC에 띄운다.
//    A = 보내는 쪽 (내 PC 역할)
//    B = 받는 쪽   (상대 PC 역할)
//
//  실제 TCP/UDP 소켓으로 통신하므로 두 PC와 구조가 같다.
//
//  확인할 것:
//   1) 하트비트가 돌면서 연결 상태가 "정상" 이 되는가
//   2) 커서가 화면 끝에 닿으면 넘어가서 실제로 움직이는가
//   3) 상대를 죽이면 스스로 알아채고 커서를 되찾아오는가
// ─────────────────────────────────────────────────────────────

int screenW = Screen.Width;
int screenH = Screen.Height;

Console.WriteLine();
Console.WriteLine("=== 전체 조립 테스트 ===");
Console.WriteLine($"화면: {screenW} × {screenH}");
Console.WriteLine();

// ── 설정 ─────────────────────────────────────────────────────
// 한 PC에서 두 개를 띄우므로 포트를 다르게 준다.
// 실제 두 PC에서는 양쪽 다 45000 을 쓰면 된다.

var cfgA = new NetworkConfig(45000, 45000, 45001,
    TimeSpan.FromSeconds(5), 3, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5));

var cfgB = new NetworkConfig(45002, 45002, 45003,
    TimeSpan.FromSeconds(5), 3, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5));


// ── 부품 만들기 ──────────────────────────────────────────────

// A 쪽: 입력을 만들어내는 역할 (진짜 후킹 대신 가짜를 쓴다.
//        진짜를 쓰면 테스트하는 동안 키보드·마우스가 막힌다)
var captureA = new FakeCapture();
var senderA = new WindowsInputSender();

var peerA = new PeerConnection(cfgA, Guid.NewGuid(), "A", "127.0.0.1", 45002, 45002);

// B 쪽: 받아서 실제로 실행하는 역할
var captureB = new FakeCapture();
var senderB = new WindowsInputSender();

var peerB = new PeerConnection(cfgB, Guid.NewGuid(), "B", "127.0.0.1", 45000, 45000);


// ── 조립 ─────────────────────────────────────────────────────

using var sessionA = new KvmSession(captureA, senderA, peerA);
using var sessionB = new KvmSession(captureB, senderB, peerB);

// A 의 화면 배치: 상대가 오른쪽에 있다
sessionA.Router.LocalWidth = screenW;
sessionA.Router.LocalHeight = screenH;
sessionA.Router.RemoteAt = RemotePosition.Right;
sessionA.Router.RemoteWidth = screenW;
sessionA.Router.RemoteHeight = screenH;


// ── 연결 ─────────────────────────────────────────────────────

peerA.StartListening();
peerB.StartListening();
await Task.Delay(300);

Console.WriteLine("A → B 연결 시도...");
bool ok = await peerA.ConnectAsync();
Console.WriteLine($"연결: {ok}");
await Task.Delay(300);

sessionA.Start();
sessionB.Start();


// ── 1) 하트비트 확인 ─────────────────────────────────────────

Console.WriteLine();
Console.WriteLine("--- 1) 하트비트 (2초 관찰) ---");
await Task.Delay(2000);

Console.WriteLine($"   연결 상태   : {sessionA.Monitor.State}");
Console.WriteLine($"   평소 왕복   : {sessionA.Monitor.AvgRttMs:F1} ms");
Console.WriteLine($"   판단 기준   : {sessionA.Monitor.TimeoutMs} ms");
Console.WriteLine(sessionA.Monitor.State == LinkState.Healthy
    ? "   → 성공. 하트비트가 돌고 있습니다."
    : "   → 실패. 응답이 안 옵니다.");


// ── 2) 커서 넘기기 ───────────────────────────────────────────

Console.WriteLine();
Console.WriteLine("--- 2) 커서를 상대에게 넘기고 사각형 그리기 ---");
Console.WriteLine("   3초 뒤 시작합니다. 마우스에서 손 떼세요.");
await Task.Delay(3000);

// "커서가 화면 오른쪽 끝에 닿았다" 고 알린다.
captureA.Move(screenW - 1, screenH / 2);
await Task.Delay(600);

Console.WriteLine($"   커서 위치: {sessionA.Router.Location}");
Console.WriteLine($"   상대 화면 좌표: ({sessionA.Router.RemoteX}, {sessionA.Router.RemoteY})");

// 사각형
await Line(+8, 0, 60);
await Line(0, +6, 60);
await Line(-8, 0, 60);
await Line(0, -6, 60);
await Task.Delay(400);


// ── 3) 자동 복구 ─────────────────────────────────────────────

Console.WriteLine();
Console.WriteLine("--- 3) 상대 PC 가 갑자기 사라짐 ---");
Console.WriteLine($"   지금 커서 위치: {sessionA.Router.Location} (삼키는 중 = {captureA.SwallowInput})");
Console.WriteLine("   B 를 강제로 종료합니다...");

peerB.StopListening();
peerB.Disconnect();

// 알아챌 때까지 지켜본다.
for (int i = 0; i < 20; i++)
{
    await Task.Delay(300);

    if (sessionA.Router.Location == CursorLocation.Local)
    {
        Console.WriteLine($"   → {(i + 1) * 0.3:F1}초 만에 커서를 되찾았습니다.");
        break;
    }
}

Console.WriteLine();
Console.WriteLine($"   최종 상태   : {sessionA.Monitor.State}");
Console.WriteLine($"   커서 위치   : {sessionA.Router.Location}");
Console.WriteLine($"   삼키는 중   : {captureA.SwallowInput}");

bool recovered =
    sessionA.Router.Location == CursorLocation.Local &&
    !captureA.SwallowInput;

Console.WriteLine(recovered
    ? "   → 성공. 아무것도 안 했는데 스스로 복구했습니다."
    : "   → 실패. 아직 삼키고 있습니다.");


Console.WriteLine();
Console.WriteLine("아무 키나 누르면 종료합니다.");
Console.ReadKey();

sessionA.Stop();
sessionB.Stop();
peerA.StopListening();


// ── 도우미 ───────────────────────────────────────────────────

async Task Line(int dx, int dy, int times)
{
    for (int i = 0; i < times; i++)
    {
        captureA.MoveDelta(dx, dy);
        await Task.Delay(8);
    }
    Console.WriteLine($"     한 변 완료 ({dx}, {dy}) × {times}");
}


// ─────────────────────────────────────────────────────────────
//  보조 클래스
// ─────────────────────────────────────────────────────────────

// 진짜 후킹 대신 쓰는 가짜.
// 진짜를 쓰면 테스트 도중 키보드·마우스가 막혀서 관찰이 어렵다.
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

static class Screen
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    public static int Width => GetSystemMetrics(0);
    public static int Height => GetSystemMetrics(1);
}
