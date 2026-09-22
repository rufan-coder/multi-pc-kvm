using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using MultiPcKvm.App;
using MultiPcKvm.Common;
using MultiPcKvm.Network.Configuration;
using MultiPcKvm.Network.Connection;
using MultiPcKvm.Network.Discovery;
using MultiPcKvm.Windows;

namespace MultiPcKvm.Wpf
{
    // ─────────────────────────────────────────────────────────────
    //  창의 동작 부분. 모양은 MainWindow.xaml 에 있다.
    //
    //  1단계 목표: IP 입력 없애기
    //
    //    LanDiscovery 가 같은 공유기 안의 PC 들을 찾아준다.
    //    사용자는 목록에서 [연결] 만 누르면 된다.
    //
    //  아직 남아 있는 손 입력:
    //    · 상대 화면 크기 (2단계에서 자동으로 받아올 예정)
    //    · 상대 위치 (5단계에서 드래그로)
    //  지금은 내 화면과 같다고 가정하고, 오른쪽에 있다고 둔다.
    // ─────────────────────────────────────────────────────────────
    public partial class MainWindow : Window
    {
        // 화면에 보이는 기기 목록.
        //
        // ObservableCollection 을 쓰는 이유:
        //   항목을 넣거나 빼면 화면이 저절로 따라 바뀐다.
        //   일반 List 를 쓰면 매번 직접 다시 그려줘야 한다.
        private readonly ObservableCollection<DeviceItem> _devices = new();

        private LanDiscovery? _discovery;

        // 상대와의 연결.
        //
        // 기기를 발견하면 곧바로 만들어서 "대기 상태" 로 둔다.
        // 대기 상태에서는 후킹을 걸지 않고, 받아서 실행만 한다.
        //
        // 이렇게 해야 상대가 [연결] 을 눌렀을 때 받아줄 사람이 있다.
        // 양쪽 다 [연결] 을 눌러야만 통하는 구조면 아무도 못 붙는다.
        private PeerConnection? _peer;
        private DeviceItem? _peerItem;

        // 대기 상태에서 받은 입력을 실행하는 쪽.
        // SafeInputSender 로 감싸서 연결이 끊기면 눌린 키를 풀어준다.
        private SafeInputSender? _receiver;

        // 마지막으로 진짜 입력을 받은 시각.
        // 최근에 받았다면 상대가 나를 조종 중이라는 뜻이다.
        private DateTime _lastInputAt = DateTime.MinValue;

        // 내가 조종하는 중일 때만 만들어진다. (후킹 포함)
        private KvmSession? _session;
        private DeviceItem? _connectedItem;

        private readonly DispatcherTimer _timer = new DispatcherTimer();

        private int _myWidth;
        private int _myHeight;

        public MainWindow()
        {
            InitializeComponent();

            _myWidth = GetSystemMetrics(0);
            _myHeight = GetSystemMetrics(1);

            MyNameText.Text = Environment.MachineName;
            MyInfoText.Text = $"{_myWidth} × {_myHeight}";

            DeviceList.ItemsSource = _devices;

            // 0.3초마다 상태를 갱신한다.
            //
            // DispatcherTimer 를 쓰는 이유:
            //   화면의 글자를 바꾸는 일은 반드시 화면 담당 스레드에서 해야 한다.
            //   다른 스레드에서 건드리면 프로그램이 죽는다.
            _timer.Interval = TimeSpan.FromMilliseconds(300);
            _timer.Tick += (s, e) => Tick();
            _timer.Start();

            Loaded += MainWindow_Loaded;
        }


        // ── 검색 시작 ─────────────────────────────────────────

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                _discovery = new LanDiscovery();

                // 기기를 찾을 때마다 불린다.
                //
                // 주의: 이 이벤트는 네트워크 스레드에서 발생한다.
                //       화면을 직접 건드리면 안 되므로 Dispatcher 로 넘긴다.
                _discovery.PcDiscovered += pc =>
                {
                    Dispatcher.Invoke(() => OnDeviceFound(pc));
                };

                await _discovery.StartAsync(Constants.InputPort);
            }
            catch (Exception ex)
            {
                HintText.Text = "기기 검색을 시작하지 못했습니다: " + ex.Message;
            }
        }

        private void OnDeviceFound(DiscoveredPc pc)
        {
            // 이미 목록에 있으면 정보만 갱신한다.
            DeviceItem? found = _devices.FirstOrDefault(d => d.DeviceId == pc.DeviceId);

            if (found != null)
            {
                found.Name = pc.ComputerName;
                found.IpAddress = pc.IpAddress;
                found.TcpPort = pc.TcpPort;
                found.LastSeen = DateTime.Now;
                return;
            }

            var item = new DeviceItem
            {
                DeviceId = pc.DeviceId,
                Name = pc.ComputerName,
                IpAddress = pc.IpAddress,
                TcpPort = pc.TcpPort,
                LastSeen = DateTime.Now,
                StatusText = pc.IpAddress
            };

            _devices.Add(item);

            // 첫 기기를 찾았으면 대기 상태로 들어간다.
            // 이래야 상대가 연결해 왔을 때 받아줄 수 있다.
            EnsureStandby(item);
        }


        // ── 대기 상태 ─────────────────────────────────────────

        // 듣기를 시작한다. 후킹은 걸지 않는다.
        private void EnsureStandby(DeviceItem item)
        {
            if (_peer != null)
                return;

            try
            {
                _peer = new PeerConnection(
                    new NetworkConfig(), item.DeviceId, item.Name, item.IpAddress);

                _peerItem = item;

                _receiver = new SafeInputSender(new WindowsInputSender());

                _peer.MessageReceived += OnPeerMessage;
                _peer.StartListening();
            }
            catch (Exception ex)
            {
                HintText.Text = "대기 상태로 전환하지 못했습니다: " + ex.Message;
                _peer = null;
                _peerItem = null;
            }
        }

        // 대기 상태에서 메시지를 받았을 때.
        //
        // 주의: 네트워크 스레드에서 불린다. 화면을 직접 건드리면 안 된다.
        private void OnPeerMessage(InputMessage message)
        {
            // 내가 조종하는 중이면 KvmSession 이 알아서 다 처리한다.
            // 여기서 또 처리하면 입력이 두 번 실행된다.
            if (_session != null)
                return;

            switch (message.Type)
            {
                case MessageType.Ping:
                    // "살아있냐?" → 받은 번호 그대로 돌려준다.
                    _ = ReplyPongAsync(message.Value1);
                    return;

                case MessageType.Pong:
                    return;

                default:
                    _lastInputAt = DateTime.Now;
                    _receiver?.Apply(message);
                    return;
            }
        }

        private async Task ReplyPongAsync(int pingId)
        {
            try
            {
                if (_peer != null)
                {
                    await _peer.SendAsync(new InputMessage
                    {
                        Type = MessageType.Pong,
                        Value1 = pingId
                    });
                }
            }
            catch
            {
                // 답장 실패는 상대가 시간 초과로 알아서 처리한다.
            }
        }


        // ── 주기 작업 ─────────────────────────────────────────

        private void Tick()
        {
            // 1) 한동안 응답이 없는 기기는 목록에서 지운다.
            //    PC 가 꺼졌거나 프로그램을 닫았을 수 있다.
            //    단, 지금 연결 중인 기기는 남겨둔다.
            DateTime limit = DateTime.Now.AddSeconds(-12);

            for (int i = _devices.Count - 1; i >= 0; i--)
            {
                DeviceItem d = _devices[i];

                if (!d.IsConnected && d.LastSeen < limit)
                    _devices.RemoveAt(i);
            }

            EmptyPanel.Visibility = _devices.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;

            SearchingText.Text = _devices.Count == 0
                ? "검색 중..."
                : $"{_devices.Count}대 발견";

            // 2) 상대가 나를 조종 중인지 확인한다.
            //
            //    최근 2초 안에 진짜 입력을 받았다면 조종당하는 중이다.
            //    그 상태에서 내가 반대로 연결을 걸면 서로 조종하게 되어
            //    양쪽 다 입력이 먹통이 된다. 그래서 버튼을 막는다.
            bool beingControlled =
                _session == null &&
                (DateTime.Now - _lastInputAt).TotalSeconds < 2;

            foreach (DeviceItem d in _devices)
            {
                bool isPeer = _peerItem != null && d.DeviceId == _peerItem.DeviceId;
                d.IsControllingMe = isPeer && beingControlled;

                if (d.IsControllingMe)
                    d.StatusText = d.IpAddress + " · 이 기기가 내 PC 를 조종 중";
                else if (!d.IsConnected)
                    d.StatusText = d.IpAddress;
            }

            HintText.Text = beingControlled
                ? "상대가 이 PC 를 조종하고 있습니다. 조종을 멈추면 다시 연결할 수 있습니다."
                : _session != null
                    ? "마우스를 화면 오른쪽 끝까지 밀면 상대 PC 로 넘어갑니다. " +
                      "돌아오려면 상대 화면의 왼쪽 끝까지 미세요."
                    : "연결할 기기의 [연결] 을 누르세요.";

            // 3) 내가 조종 중이면 상태를 보여준다.
            if (_session != null && _connectedItem != null)
            {
                var m = _session.Monitor;

                string state = m.State switch
                {
                    LinkState.Healthy => "연결됨",
                    LinkState.Unstable => "불안정",
                    _ => "끊김"
                };

                string latency = m.AvgRttMs < 0
                    ? "측정 중"
                    : $"{m.AvgRttMs:F1}ms";

                string where = _session.Router.Location == CursorLocation.Remote
                    ? " · 커서가 이 기기에 있음"
                    : "";

                _connectedItem.StatusText =
                    $"{_connectedItem.IpAddress} · {state} · {latency}{where}";
            }

            // 4) 재검색 요청 (LanDiscovery 가 주기적으로 뿌리게 한다)
            _rediscoverCount++;

            if (_rediscoverCount >= 10)     // 0.3초 × 10 = 3초
            {
                _rediscoverCount = 0;
                _ = _discovery?.DiscoverAsync();
            }
        }

        private int _rediscoverCount;


        // ── 연결 / 연결 끊기 ──────────────────────────────────

        private async void DeviceAction_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement fe || fe.Tag is not DeviceItem item)
                return;

            if (item.IsConnected)
            {
                Disconnect();
                return;
            }

            // 이미 조종 중이면 먼저 멈춘다. 지금은 1:1 만 지원한다.
            if (_session != null)
                Disconnect();

            await ConnectTo(item);
        }

        private async Task ConnectTo(DeviceItem item)
        {
            item.StatusText = "연결 중...";

            try
            {
                // 대기 상태가 다른 기기를 향하고 있으면 그쪽을 정리하고 새로 만든다.
                if (_peer != null && _peerItem != null &&
                    _peerItem.DeviceId != item.DeviceId)
                {
                    TearDownPeer();
                }

                EnsureStandby(item);

                if (_peer == null)
                    return;

                bool ok = await _peer.ConnectAsync();

                if (!ok)
                {
                    item.StatusText = item.IpAddress + " · 연결 실패";

                    HintText.Text =
                        "연결에 실패했습니다. 방화벽에서 45000 포트를 " +
                        "차단하고 있지 않은지 확인하세요.";
                    return;
                }

                _session = new KvmSession(
                    new WindowsInputCapture(),
                    new WindowsInputSender(),
                    _peer);

                _session.Router.LocalWidth = _myWidth;
                _session.Router.LocalHeight = _myHeight;

                // TODO(2단계): 상대 화면 크기를 연결 직후 주고받아서 채운다.
                //              지금은 내 것과 같다고 가정한다.
                _session.Router.RemoteWidth = _myWidth;
                _session.Router.RemoteHeight = _myHeight;

                // TODO(5단계): 드래그 배치로 대체한다.
                _session.Router.RemoteAt = RemotePosition.Right;

                _session.Start();

                _connectedItem = item;
                item.IsConnected = true;

                HintText.Text =
                    "마우스를 화면 오른쪽 끝까지 밀면 이 기기로 넘어갑니다. " +
                    "넘어가 있는 동안에는 이 PC 의 키보드·마우스가 동작하지 않습니다. " +
                    "돌아오려면 상대 화면의 왼쪽 끝까지 미세요.";
            }
            catch (Exception ex)
            {
                item.StatusText = item.IpAddress + " · 오류";
                HintText.Text = "오류: " + ex.Message;
                Disconnect();
            }
        }

        // 조종만 멈춘다. 대기 상태는 유지해서 상대가 걸어올 수 있게 둔다.
        private void Disconnect()
        {
            // KvmSession.Stop() 이 삼키기를 풀고 눌린 키를 정리한다.
            _session?.Stop();
            _session = null;

            if (_connectedItem != null)
            {
                _connectedItem.IsConnected = false;
                _connectedItem.StatusText = _connectedItem.IpAddress;
                _connectedItem = null;
            }

            HintText.Text = "연결할 기기의 [연결] 을 누르세요.";
        }

        // 대기 상태까지 완전히 내린다.
        private void TearDownPeer()
        {
            Disconnect();

            _receiver?.ReleaseAll();
            _receiver = null;

            if (_peer != null)
                _peer.MessageReceived -= OnPeerMessage;

            _peer?.Disconnect();
            _peer?.StopListening();
            _peer = null;
            _peerItem = null;
        }


        // ── 종료 ──────────────────────────────────────────────

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            // 창을 닫을 때 반드시 정리한다.
            // 안 하면 후킹이 걸린 채로 프로세스가 남을 수 있다.
            _timer.Stop();
            TearDownPeer();
            _discovery?.Stop();
        }

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);
    }
}
