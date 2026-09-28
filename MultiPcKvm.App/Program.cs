using System.Net;
using System.Net.Sockets;
using MultiPcKvm.App;
using MultiPcKvm.App.Storage;
using MultiPcKvm.Common;
using MultiPcKvm.Network.Configuration;
using MultiPcKvm.Network.Connection;
using MultiPcKvm.Windows;

// ─────────────────────────────────────────────────────────────
//  두 PC 연결 테스트
//
//  두 PC 모두 이 프로그램을 실행하고, 역할만 다르게 고른다.
//
//    조종하는 쪽   : 내 키보드·마우스로 상대 PC를 조작한다
//    조종당하는 쪽 : 받아서 실행하기만 한다
//
//  왜 역할을 나누는가:
//    양쪽 다 후킹을 켜면, 상대 PC에서 우리가 움직인 커서를
//    그 PC의 후킹이 "사용자가 움직였다" 고 오해한다.
//    그 커서가 화면 끝에 닿으면 반대로 이쪽을 조종하려 들어서
//    서로 뺏고 뺏기는 상태가 된다.
//
//    제대로 고치려면 우리가 주입한 입력에 표식을 달아야 하는데,
//    그건 다음 단계다. 지금은 한 방향으로만 확인한다.
// ─────────────────────────────────────────────────────────────

Console.OutputEncoding = System.Text.Encoding.UTF8;

int screenW = Screen.Width;
int screenH = Screen.Height;

Console.WriteLine();
Console.WriteLine("========================================");
Console.WriteLine("  MultiPcKvm  두 PC 연결 테스트");
Console.WriteLine("========================================");
Console.WriteLine($"  내 IP   : {GetLocalIp()}");
Console.WriteLine($"  내 화면 : {screenW} x {screenH}");
Console.WriteLine("========================================");
Console.WriteLine();
Console.WriteLine("  [1] 조종하는 쪽   (내 마우스로 상대를 조작)");
Console.WriteLine("  [2] 조종당하는 쪽 (받아서 실행만)");
Console.WriteLine("  [3] 저장된 기기 DB 시연 (4주차 CRUD)");
Console.WriteLine();
Console.Write("번호 선택: ");

string role = Console.ReadLine()?.Trim() ?? "2";
Console.WriteLine();


// ═════════════════════════════════════════════════════════════
//  DB 시연 — 네트워크·후킹 없이 저장소만 확인한다.
//  자세한 내용은 Storage/DeviceStoreDemo.cs 참고.
// ═════════════════════════════════════════════════════════════
if (role == "3")
{
    DeviceStoreDemo.Run();
    return;
}

// 두 PC 모두 45000 / 45001 을 쓴다.
var config = new NetworkConfig();


// ═════════════════════════════════════════════════════════════
//  조종당하는 쪽
// ═════════════════════════════════════════════════════════════
if (role == "2")
{
    Console.WriteLine("── 조종당하는 쪽으로 실행합니다 ──");
    Console.WriteLine();
    Console.WriteLine($"조종하는 PC 에 이 IP 를 입력하세요: {GetLocalIp()}");
    Console.WriteLine();

    // ★ 받는 쪽도 상대 IP 를 알아야 한다.
    //
    //   UDP 는 아무나 보낼 수 있어서, "지정한 상대가 보낸 것만 받는다" 는
    //   규칙이 걸려 있다. 상대를 모르면 마우스 이동이 전부 거부된다.
    //   (TCP 는 연결 자체가 상대를 특정하므로 이 문제가 없다)
    //
    //   나중에 LanDiscovery 로 자동으로 찾게 되면 이 입력은 없어진다.
    Console.Write("조종하는 PC 의 IP 주소: ");
    string controllerIp = Console.ReadLine()?.Trim() ?? "";

    if (string.IsNullOrWhiteSpace(controllerIp))
    {
        Console.WriteLine("IP 를 입력해야 마우스 이동을 받을 수 있습니다.");
        return;
    }

    Console.WriteLine();

    // ★ SafeInputSender 로 감싼다.
    //
    //   키는 누름과 뗌이 짝인데, 상대가 키를 누른 채로 연결이 끊기면
    //   뗌이 영영 안 온다. 그러면 이 PC 는 그 키가 눌린 상태로 남는다.
    //   Ctrl 이나 Alt 가 걸리면 이 PC 로 아무것도 못 하게 된다.
    //
    //   감싸두면 눌린 목록을 기억했다가 연결이 끊길 때 전부 떼준다.
    var sender = new SafeInputSender(new WindowsInputSender());

    // 후킹은 켜지 않는다. 받아서 실행만 한다.
    var peer = new PeerConnection(
        config, Guid.NewGuid(), "조종하는PC", controllerIp);

    int received = 0;

    peer.MessageReceived += (msg) =>
    {
        // Ping 이 오면 Pong 으로 답한다. 그래야 상대가 "살아있다" 고 판단한다.
        if (msg.Type == MessageType.Ping)
        {
            _ = peer.SendAsync(new InputMessage
            {
                Type = MessageType.Pong,
                Value1 = msg.Value1
            });
            return;
        }

        if (msg.Type == MessageType.Pong)
            return;

        // 진짜 입력이다. 이 PC에서 실행한다.
        received++;
        sender.Apply(msg);
    };

    peer.StartListening();

    Console.WriteLine("대기 중... (ESC 를 누르면 종료)");
    Console.WriteLine();

    bool wasConnected = false;

    while (true)
    {
        if (Console.KeyAvailable &&
            Console.ReadKey(true).Key == ConsoleKey.Escape)
        {
            break;
        }

        bool nowConnected = peer.IsTcpConnected;

        // ★ 연결되어 있다가 끊긴 순간
        //
        //   상대가 전원이 나갔거나 랜선이 빠졌으면
        //   "떼주세요" 를 보내줄 사람이 없다. 스스로 정리해야 한다.
        if (wasConnected && !nowConnected)
        {
            sender.ReleaseAll();
            Console.WriteLine("  연결이 끊겼습니다. 다시 기다립니다.");
        }

        wasConnected = nowConnected;

        Console.Write(
            $"\r  받은 입력 {received,6} 개   " +
            $"연결 {(nowConnected ? "O" : "X")}   " +
            $"눌린 채 남은 것 {sender.PressedCount}    ");

        Thread.Sleep(150);
    }

    // 끝낼 때도 정리한다.
    sender.ReleaseAll();
    peer.StopListening();
    Console.WriteLine();
    Console.WriteLine("종료합니다.");
    return;
}


// ═════════════════════════════════════════════════════════════
//  조종하는 쪽
// ═════════════════════════════════════════════════════════════

Console.WriteLine("── 조종하는 쪽으로 실행합니다 ──");
Console.WriteLine();
Console.Write("상대 PC 의 IP 주소: ");
string remoteIp = Console.ReadLine()?.Trim() ?? "";

if (string.IsNullOrWhiteSpace(remoteIp))
{
    Console.WriteLine("IP 를 입력해야 합니다.");
    return;
}

Console.Write($"상대 화면 가로 (그냥 엔터 = {screenW}): ");
string rw = Console.ReadLine()?.Trim() ?? "";
int remoteW = int.TryParse(rw, out int pw) ? pw : screenW;

Console.Write($"상대 화면 세로 (그냥 엔터 = {screenH}): ");
string rh = Console.ReadLine()?.Trim() ?? "";
int remoteH = int.TryParse(rh, out int ph) ? ph : screenH;

Console.WriteLine();
Console.WriteLine("어떻게 테스트할까요?");
Console.WriteLine("  [1] 안전 모드 — 가짜 입력으로 연결만 확인 (권장, 먼저 이걸로)");
Console.WriteLine("  [2] 실제 모드 — 진짜 내 마우스로 조작");
Console.Write("번호 선택: ");
string mode = Console.ReadLine()?.Trim() ?? "1";
Console.WriteLine();


// ── 연결 ─────────────────────────────────────────────────────

var realSender = new WindowsInputSender();

var peerConn = new PeerConnection(
    config, Guid.NewGuid(), "상대", remoteIp);

peerConn.StartListening();
await Task.Delay(300);

Console.WriteLine($"{remoteIp} 에 연결 중...");

bool connected = await peerConn.ConnectAsync();

if (!connected)
{
    Console.WriteLine();
    Console.WriteLine("연결 실패. 아래를 확인하세요.");
    Console.WriteLine("  · 상대 PC 에서 이 프로그램을 [2] 로 먼저 실행했는가");
    Console.WriteLine("  · IP 주소가 맞는가");
    Console.WriteLine("  · 방화벽에서 차단하지 않았는가 (45000 포트)");
    Console.WriteLine("  · 두 PC 가 같은 공유기에 있는가");
    Console.WriteLine();
    Console.WriteLine("아무 키나 누르면 종료합니다.");
    Console.ReadKey();
    return;
}

Console.WriteLine("연결 성공");
Console.WriteLine();


// ── 조립 ─────────────────────────────────────────────────────

// 안전 모드면 가짜 입력, 실제 모드면 진짜 후킹
IInputCapture capture = (mode == "2")
    ? new WindowsInputCapture()
    : new FakeCapture();

using var session = new KvmSession(capture, realSender, peerConn);

session.Router.LocalWidth = screenW;
session.Router.LocalHeight = screenH;
session.Router.RemoteAt = RemotePosition.Right;   // 상대가 오른쪽에 있다고 가정
session.Router.RemoteWidth = remoteW;
session.Router.RemoteHeight = remoteH;

session.Router.LocationChanged += (prev, next, why) =>
{
    Console.WriteLine();
    Console.WriteLine($"  >> 커서: {prev} → {next}");
};

session.Start();

// 하트비트가 자리잡을 시간
await Task.Delay(1500);

Console.WriteLine($"연결 상태 : {session.Monitor.State}");
Console.WriteLine($"왕복 시간 : {session.Monitor.AvgRttMs:F1} ms");
Console.WriteLine();


// ── 안전 모드 ────────────────────────────────────────────────

if (mode != "2")
{
    var fake = (FakeCapture)capture;

    Console.WriteLine("── 안전 모드 ──");
    Console.WriteLine("3초 뒤 상대 PC 의 커서가 저절로 사각형을 그립니다.");
    Console.WriteLine("상대 PC 화면을 보세요.");
    await Task.Delay(3000);

    // 화면 오른쪽 끝에 닿았다고 알린다 → 상대로 넘어간다
    fake.Move(screenW - 1, screenH / 2);
    await Task.Delay(500);

    await Draw(+8, 0, 60);
    await Draw(0, +6, 60);
    await Draw(-8, 0, 60);
    await Draw(0, -6, 60);

    await Task.Delay(500);
    session.Router.ForceComeBack();

    Console.WriteLine();
    Console.WriteLine("끝났습니다. 상대 PC 커서가 사각형을 그렸으면 성공입니다.");
    Console.WriteLine($"왕복 시간: {session.Monitor.AvgRttMs:F1} ms");
    Console.WriteLine();
    Console.WriteLine("아무 키나 누르면 종료합니다.");
    Console.ReadKey();

    session.Stop();
    peerConn.StopListening();
    return;

    async Task Draw(int dx, int dy, int times)
    {
        for (int i = 0; i < times; i++)
        {
            fake.MoveDelta(dx, dy);
            await Task.Delay(8);
        }
        Console.WriteLine($"    한 변 완료 ({dx}, {dy})");
    }
}


// ── 실제 모드 ────────────────────────────────────────────────

Console.WriteLine("── 실제 모드 ──");
Console.WriteLine();
Console.WriteLine("  마우스를 화면 오른쪽 끝까지 밀면 상대 PC 로 넘어갑니다.");
Console.WriteLine("  돌아오려면 상대 화면의 왼쪽 끝까지 미세요.");
Console.WriteLine();
Console.WriteLine("  ※ 상대에게 넘어가 있는 동안에는 이 PC 의");
Console.WriteLine("     키보드·마우스가 동작하지 않습니다. 정상입니다.");
Console.WriteLine("  ※ 연결이 끊기면 2초 안에 저절로 돌아옵니다.");
Console.WriteLine();
Console.WriteLine("  종료: 커서가 이 PC 에 있는 상태에서 ESC");
Console.WriteLine();

while (true)
{
    if (Console.KeyAvailable &&
        Console.ReadKey(true).Key == ConsoleKey.Escape)
    {
        break;
    }

    // 보낸 이동 / 버린 이동 을 같이 보여준다.
    //
    // 버린 수가 많은 건 정상이다. 오히려 좋은 신호다.
    // 네트워크가 감당할 만큼만 보내고 나머지는 최신 값으로 덮어썼다는 뜻이고,
    // 그래서 커서가 밀리지 않는다.
    // 흔들림(DevRtt)이 부드러움을 좌우한다.
    //   왕복 평균이 같아도 흔들림이 크면 커서가 뚝뚝 튄다.
    //   흔들림이 왕복의 절반을 넘으면 체감이 확 나빠진다.
    Console.Write(
        $"\r  {session.Monitor.State,-8} " +
        $"왕복 {session.Monitor.AvgRttMs,5:F1}ms " +
        $"흔들림 {session.Monitor.DevRttMs,5:F1}ms " +
        $"커서 {session.Router.Location,-6} " +
        $"보냄 {session.MovesSent,6} 합침 {session.MovesDropped,7}   ");

    Thread.Sleep(300);
}

Console.WriteLine();
session.Stop();
peerConn.StopListening();
Console.WriteLine("종료합니다.");


// ─────────────────────────────────────────────────────────────
//  도우미
// ─────────────────────────────────────────────────────────────

// 이 PC 의 랜 IP 를 찾는다.
static string GetLocalIp()
{
    try
    {
        // 실제로 연결하지는 않는다.
        // "이 주소로 나가려면 어느 랜카드를 쓸까" 를 OS 에 물어보는 수법이다.
        using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0);
        s.Connect("8.8.8.8", 65530);
        return (s.LocalEndPoint as IPEndPoint)?.Address.ToString() ?? "?";
    }
    catch
    {
        return "(알 수 없음 - ipconfig 로 확인하세요)";
    }
}

// 안전 모드용 가짜 입력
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
