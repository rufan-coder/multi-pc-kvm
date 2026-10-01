using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;    // Path, File, FileInfo (진단 기록 파일). WPF 프로젝트는 System.IO 를 자동으로 넣어주지 않는다
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using MultiPcKvm.App;
using MultiPcKvm.App.Storage;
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

        // 신뢰 기기 저장소 (SQLite). 열기에 실패하면 null 이고,
        // 그래도 연결 기능은 그대로 동작한다. 저장만 안 될 뿐이다.
        private DeviceRepository? _store;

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

        // 이 PC 를 조종하려면 입력해야 하는 4자리 코드.
        //
        // 프로그램을 켤 때마다 새로 뽑는다.
        // 같은 공유기에 붙은 사람이면 누구나 검색에 잡히기 때문에,
        // 이게 없으면 남의 PC 를 마음대로 조종할 수 있게 된다.
        private readonly int _myCode = Random.Shared.Next(1000, 10000);

        // 코드를 보내고 답을 기다릴 때 쓴다.
        //
        // TaskCompletionSource = "나중에 채워질 결과 상자".
        //   답이 올 때까지 기다리다가, 네트워크 스레드에서 답이 도착하면
        //   그때 결과를 넣어준다. 기다리던 쪽이 깨어난다.
        private TaskCompletionSource<int>? _pairWaiter;

        // 안내 문구를 잠깐 붙잡아두는 시각.
        // 오류 메시지가 0.3초마다 덮어써져 사라지는 걸 막는다.
        private DateTime _hintHoldUntil = DateTime.MinValue;

        // 상대가 나에게 걸어와서 코드까지 통과한 상태인지.
        //
        // 이게 켜져 있는 동안 내가 반대로 연결을 걸면 그 줄이 끊긴다.
        // 이유는 ConnectTo 안에 적어뒀다.
        private bool _incomingPaired;

        // 마지막으로 통과한 확인 수단 (코드 또는 저장된 기기 열쇠). 끊겼을 때 다시 붙는 데 쓴다.
        // null 은 아직 없다는 뜻. (일부러 끊었을 때도 null 로 지워서 다시 붙지 않게 한다)
        private PairAuth? _lastAuth;

        // 연결 확인에 쓴 것. 코드(4자리)이거나 저장된 기기 열쇠(64비트)다.
        private sealed record PairAuth(bool IsToken, long Value);

        // ── 저장된 기기 열쇠 (코드 없이 연결) ──
        //
        // 상대가 Hello 로 알려준 기기 ID. 앞쪽 절반이 먼저 오고, 뒤쪽 절반이 오면 완성된다.
        // 네트워크 스레드가 쓰고 읽는다. 화면 스레드도 읽으므로 잠금을 건다.
        private readonly object _helloLock = new();
        private long? _helloHigh;
        private Guid? _claimedPeerId;

        // 내가 코드를 보낸 상대. 이 상대가 보내준 열쇠만 받는다.
        // (아무 데서나 온 열쇠를 저장하지 않도록. 화면 스레드에서만 쓴다)
        private Guid? _expectGrantFrom;

        // 열쇠가 기기 저장보다 먼저 도착했을 때 잠시 들고 있는다. (저장 직후 넣는다)
        private (Guid Id, long Token)? _pendingGrant;

        // 지금 떠 있는 코드 입력 창. 없으면 null.
        // 다른 기기가 먼저 이 PC 에 연결하면 이 창을 닫는다. (HandleIncomingPair)
        private PairCodeWindow? _pairDialog;

        // 대기 중에 상대가 알려준 상대 화면 크기. 0 이면 아직 모름.
        // 네트워크 스레드가 쓰고 화면 스레드가 읽는다. (int 하나씩이라 찢어져 읽힐 일은 없다)
        private volatile int _peerScreenWidth;
        private volatile int _peerScreenHeight;

        // 화면 배치를 DB 에서 매번 읽지 않도록 들고 있는다. (키: 기기 ID)
        // 저장된 배치가 없는 기기는 null 로 기억한다. (없다는 것도 매번 확인하지 않게)
        private readonly Dictionary<Guid, SavedLayout?> _layoutCache = new();

        // 재연결이 진행 중인지. 0.3초마다 겹쳐서 도는 걸 막는다.
        private bool _reconnecting;
        private int _reconnectCount;

        public MainWindow()
        {
            InitializeComponent();

            _myWidth = GetSystemMetrics(0);
            _myHeight = GetSystemMetrics(1);

            MyNameText.Text = Environment.MachineName;
            MyInfoText.Text = $"{_myWidth} × {_myHeight}";
            MyCodeText.Text = _myCode.ToString();

            DeviceList.ItemsSource = _devices;

            // 0.3초마다 상태를 갱신한다.
            //
            // DispatcherTimer 를 쓰는 이유:
            //   화면의 글자를 바꾸는 일은 반드시 화면 담당 스레드에서 해야 한다.
            //   다른 스레드에서 건드리면 프로그램이 죽는다.
            _timer.Interval = TimeSpan.FromMilliseconds(300);
            _timer.Tick += (s, e) => Tick();
            _timer.Start();

            // 트레이 아이콘. 왼쪽 클릭 → 창 띄우기, 오른쪽 클릭 메뉴 [종료] → 프로그램 종료
            _tray = new TrayIcon();
            _tray.ShowRequested += ShowFromTray;
            _tray.ExitRequested += ExitApp;

            // 창이 처음 화면에 뜰 때 준비 작업을 한다.
            // (트레이에 숨긴 채로 시작하면 창이 안 뜨므로, 그때는 App 이 StartServices 를 직접 부른다)
            Loaded += (s, e) => StartServices();

            // 창이 완전히 닫히면 프로그램을 끝낸다.
            // App.xaml 의 ShutdownMode 가 OnExplicitShutdown 이라 직접 불러야 한다.
            // (트레이로 숨기는 동안 창이 없어도 프로그램이 꺼지지 않게 하려고 그렇게 했다)
            Closed += (s, e) => ExitApp();
        }


        // ── 검색 시작 ─────────────────────────────────────────

        // 이미 준비했는가. (창을 숨겼다 다시 띄우면 Loaded 가 또 오므로 한 번만 하게)
        private bool _started;

        // 준비 작업: 기록 시작 → DB → 설정 → 방화벽 확인 → 검색 시작
        //
        // 예전에는 창이 뜰 때(Loaded) 했는데, 트레이에 숨긴 채로 시작하면 창이 뜨지 않는다.
        // 그래서 따로 빼서, 창이 뜰 때도 부르고 숨긴 채 시작할 때도 App 이 직접 부른다.
        //
        // async void 지만 DB 열기(OpenStore)와 설정 읽기는 첫 await 전에 끝난다.
        // 그래서 이 함수가 돌아온 직후 App 이 StartHiddenEnabled 를 읽어도 된다.
        public async void StartServices()
        {
            if (_started)
                return;

            _started = true;

            // 저장된 기기를 먼저 목록에 띄운다. (검색보다 먼저)
            //
            // 순서가 중요한 이유:
            //   검색이 먼저 돌면 같은 기기가 "새로 찾은 기기" 로 먼저 들어가고,
            //   그다음 저장된 기기가 또 들어가서 두 줄이 된다.
            DiagLog.Start();

            OpenStore();

            // 설정(자동 실행·트레이·마지막 연결 기기)을 읽어 화면 체크박스에 반영한다.
            LoadSettings();

            // 방화벽이 우리 포트를 막고 있는지 확인한다. (화면 아래 "방화벽: ..." 줄)
            // 규칙을 수백 개 읽느라 시간이 걸릴 수 있어서 기다리지 않고 따로 돌린다.
            _ = CheckFirewallAsync();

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

                // 검색 도중 오류가 나면 화면에 띄운다.
                //
                // 예전에는 검색이 조용히 실패해서 화면에 "검색 중..." 만 떠 있었다.
                // 원인을 알 수가 없어서 cmd 로 포트를 직접 확인해야 했다.
                // 김기령님이 오류를 밖으로 알려주게 바꿔줘서 여기서 받는다.
                //
                // 이것도 네트워크 스레드에서 오므로 화면 담당 스레드로 넘긴다.
                _discovery.ErrorOccurred += (where, ex) =>
                {
                    DiagLog.Write($"검색 오류 | {where} | {ex.GetType().Name}: {ex.Message}");

                    Dispatcher.InvokeAsync(() =>
                        ShowHint($"{where}: {ex.Message}", 8));
                };

                // StartAsync 는 실패하면 예외를 던진다. (아래 catch 로 온다)
                // 흔한 원인: 45001 포트를 다른 프로그램이 쓰는 중
                await _discovery.StartAsync(Constants.InputPort);

                DiagLog.Write($"검색 시작 | 내 ID {_discovery.DeviceId}");

                // 이 PC 의 고정 ID 를 파일에 저장하지 못했으면 알려준다.
                // 동작은 하지만, 다음에 켤 때 ID 가 바뀌어서
                // 상대 목록에 이 PC 가 새 기기처럼 뜰 수 있다.
                if (DeviceIdentity.LastError != null)
                    ShowHint(DeviceIdentity.LastError, 8);
            }
            catch (Exception ex)
            {
                DiagLog.Write($"검색 시작 실패 | {ex.GetType().Name}: {ex.Message}");
                ShowHint("기기 검색을 시작하지 못했습니다: " + ex.Message, 10);
            }
        }

        private void OnDeviceFound(DiscoveredPc pc)
        {
            // 이미 목록에 있으면 정보만 갱신한다.
            DeviceItem? found = _devices.FirstOrDefault(d => d.DeviceId == pc.DeviceId);

            // ID 로 못 찾았으면 IP 로 한 번 더 찾는다. (예비 장치)
            //
            // 예전에는 LanDiscovery 가 켤 때마다 DeviceId 를 새로 뽑아서
            // 상대가 프로그램을 껐다 켜면 같은 PC 가 목록에 두 번 떴다.
            // 지금은 DeviceIdentity 가 ID 를 파일에 저장해서 매번 같은 값을 쓰므로
            // 대부분 위의 ID 검색에서 찾는다.
            //
            // 그래도 남겨두는 경우:
            //   · 상대 PC 가 아직 예전 버전일 때
            //   · 상대 PC 가 ID 파일 저장에 실패했을 때 (DeviceIdentity.LastError)
            //
            // 같은 공유기 안에서 한 IP 는 한 PC 만 쓸 수 있으니,
            // IP 가 같으면 같은 PC 가 다시 켜진 것으로 본다.
            //
            // ★ 단, 저장된 기기는 IP 로 찾지 않는다.
            //   저장된 기기의 IP 는 "마지막으로 봤을 때" 의 값이다.
            //   그 PC 가 꺼진 사이 공유기가 같은 IP 를 다른 PC 에 줬을 수 있다.
            //   IP 로 합치면 남의 PC 가 내 신뢰 기기의 ID 를 덮어쓰게 된다.
            found ??= _devices.FirstOrDefault(d => !d.IsSaved && d.IpAddress == pc.IpAddress);

            if (found != null)
            {
                bool wasOffline = !found.IsOnline;
                string oldIp = found.IpAddress;

                // 이번 대답의 주소를 쓸지, 지금 주소를 계속 쓸지 고른다.
                // (같은 기기가 랜선·와이파이 두 주소로 대답하는 경우. 아래 ChooseAddress)
                string ip = ChooseAddress(found, pc.IpAddress, wasOffline);

                // 이름이나 IP 가 바뀌었는지 덮어쓰기 전에 확인해둔다.
                bool changed = found.Name != pc.ComputerName ||
                               oldIp != ip;

                // 새 ID 로 갈아끼운다.
                // 새 항목을 만드는 게 아니라 같은 항목을 고치는 것이라,
                // 이 항목을 붙잡고 있는 연결(_peerItem, _connectedItem)도 그대로 유지된다.
                found.DeviceId = pc.DeviceId;
                found.Name = pc.ComputerName;
                found.IpAddress = ip;
                found.TcpPort = pc.TcpPort;
                found.LastSeen = DateTime.Now;
                found.IsOnline = true;

                // 지금 쓰는 주소로 대답이 왔으면 "살아 있음" 시각을 갱신한다.
                if (ip == pc.IpAddress)
                    found.IpLastSeen = DateTime.Now;

                DiagLog.Write($"대답 받음 | {pc.ComputerName} {pc.IpAddress} {pc.DeviceId}" +
                              (wasOffline ? " | 오프라인 → 온라인" : "") +
                              (oldIp != ip ? $" | IP 바뀜 {oldIp} → {ip}" : "") +
                              (ip != pc.IpAddress ? $" | 지금 주소 {ip} 유지" : ""));

                // ★ 상대 IP 가 바뀌었는데, 연결 준비(대기 상태)가 옛 IP 로 되어 있으면 새로 만든다.
                //
                // 대기 상태(PeerConnection)는 만들 때의 IP 를 계속 쓴다.
                // 그대로 두면 [연결] 은 옛 IP 로 붙으려다 실패하고,
                // 조종당하는 쪽은 옛 IP 에서 온 마우스 이동만 받고 새 IP 에서 온 건 버린다.
                // (와이파이 ↔ 핫스팟처럼 네트워크를 바꾸면 IP 가 바뀐다)
                //
                // 지금 줄이 이어져 있으면 건드리지 않는다. 쓰고 있는 연결을 끊게 되기 때문이다.
                if (_peer != null &&
                    found == _peerItem &&
                    _peer.IpAddress != found.IpAddress &&
                    _session == null &&
                    !_peer.IsTcpConnected)
                {
                    DiagLog.Write($"대기 상태 다시 만듦 | {_peer.IpAddress} → {found.IpAddress}");
                    TearDownPeer();
                }

                // 저장된 기기인데 이름·IP 가 바뀌었으면 DB 도 고친다. (U)
                // 매번 쓰지 않고 바뀌었을 때만 쓴다. 검색 대답은 3초마다 오기 때문이다.
                if (found.IsSaved && changed)
                    UpdateSavedDevice(found);

                // 꺼져 있던 저장된 기기가 방금 켜졌다면 대기 상태로 들어간다.
                // (처음 찾은 기기는 아래에서 들어가는데, 저장된 기기는 여기로 온다)
                if (_peer == null)
                    EnsureStandby(found);

                return;
            }

            var item = new DeviceItem
            {
                DeviceId = pc.DeviceId,
                Name = pc.ComputerName,
                IpAddress = pc.IpAddress,
                TcpPort = pc.TcpPort,
                LastSeen = DateTime.Now,
                IpLastSeen = DateTime.Now,
                StatusText = pc.IpAddress
            };

            _devices.Add(item);

            DiagLog.Write($"새 기기 | {pc.ComputerName} {pc.IpAddress} {pc.DeviceId}");

            // 첫 기기를 찾았으면 대기 상태로 들어간다.
            // 이래야 상대가 연결해 왔을 때 받아줄 수 있다.
            EnsureStandby(item);
        }


        // ── 같은 기기가 여러 주소로 대답할 때 ─────────────────
        //
        // 검색은 켜져 있는 네트워크마다 따로 외친다. (랜선 직결 지원)
        // 그래서 두 PC 가 같은 와이파이에 붙은 채 랜선까지 꽂혀 있으면
        // 상대가 랜선 주소(169.254.x.x)와 와이파이 주소로 두 번 대답한다.
        //
        // 대답이 올 때마다 주소를 바꾸면 3초마다 왔다 갔다 하고,
        // 연결을 누르는 순간 느린 와이파이 쪽으로 잡힐 수 있다.
        //
        // 규칙:
        //   1. 더 좋은 경로면 바로 바꾼다.        (유선 > 무선 > 가상·알 수 없음)
        //   2. 같거나 나쁜 경로면, 지금 주소가 10초 넘게 대답이 없을 때만 바꾼다.
        //      (랜선을 뽑으면 10초 뒤 와이파이로 넘어간다)
        //   3. 꺼져 있다가 다시 잡힌 기기는 새 주소를 그대로 쓴다.
        //      (저장된 주소는 옛날 값이라 믿을 수 없다)

        private string ChooseAddress(DeviceItem item, string answeredIp, bool wasOffline)
        {
            string current = item.IpAddress;

            if (answeredIp == current || string.IsNullOrEmpty(current) || wasOffline)
                return answeredIp;

            int newRank = PathRank(answeredIp);
            int currentRank = PathRank(current);

            if (newRank > currentRank)
            {
                DiagLog.Write($"경로 바꿈 | {item.Name} {current}({RankName(currentRank)}) → {answeredIp}({RankName(newRank)}) | 더 좋은 경로");
                return answeredIp;
            }

            bool currentAlive = (DateTime.Now - item.IpLastSeen).TotalSeconds < 10;

            if (!currentAlive)
            {
                DiagLog.Write($"경로 바꿈 | {item.Name} {current} → {answeredIp} | 지금 주소가 10초 넘게 대답 없음");
                return answeredIp;
            }

            return current;
        }

        // 상대 주소가 내 PC 의 어느 어댑터 쪽 망에 있는지 보고 경로의 좋고 나쁨을 매긴다.
        //   2 = 유선 (랜선)
        //   1 = 무선 (와이파이)
        //   0 = 가상 어댑터(VPN, Hyper-V, VMware 등) 또는 알 수 없음
        //
        // 주소가 바뀔 때만 불리므로(3초마다 전부가 아니라) 어댑터를 매번 읽어도 부담이 없다.
        private static int PathRank(string ip)
        {
            if (!System.Net.IPAddress.TryParse(ip, out System.Net.IPAddress? peer) ||
                peer.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            {
                return 0;
            }

            uint p = ToUInt32(peer);

            try
            {
                foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up)
                        continue;

                    foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                            continue;

                        int prefix = ua.PrefixLength;

                        if (prefix < 1 || prefix > 32)
                            continue;

                        uint mask = uint.MaxValue << (32 - prefix);

                        // 상대 주소가 이 어댑터의 망 안에 있으면 이 어댑터로 가는 경로다.
                        if ((ToUInt32(ua.Address) & mask) == (p & mask))
                            return RankOf(nic);
                    }
                }
            }
            catch
            {
                // 어댑터 정보를 못 읽으면 판단하지 않는다.
            }

            return 0;
        }

        private static int RankOf(System.Net.NetworkInformation.NetworkInterface nic)
        {
            // 이름이나 설명에 가상 어댑터 표시가 있으면 종류와 상관없이 가장 낮게 본다.
            // Hyper-V 같은 가상 어댑터는 종류가 "Ethernet" 으로 나와서 유선으로 오해하기 쉽다.
            string text = (nic.Name + " " + nic.Description).ToLowerInvariant();

            if (text.Contains("virtual") || text.Contains("hyper-v") || text.Contains("vmware") ||
                text.Contains("virtualbox") || text.Contains("vpn") || text.Contains("loopback"))
            {
                return 0;
            }

            return nic.NetworkInterfaceType switch
            {
                System.Net.NetworkInformation.NetworkInterfaceType.Ethernet => 2,
                System.Net.NetworkInformation.NetworkInterfaceType.GigabitEthernet => 2,
                System.Net.NetworkInformation.NetworkInterfaceType.FastEthernetT => 2,
                System.Net.NetworkInformation.NetworkInterfaceType.FastEthernetFx => 2,
                System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211 => 1,
                _ => 0,
            };
        }

        private static string RankName(int rank) => rank switch
        {
            2 => "유선",
            1 => "무선",
            _ => "기타",
        };

        private static uint ToUInt32(System.Net.IPAddress address)
        {
            byte[] b = address.GetAddressBytes();
            return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        }


        // ── 저장된 기기 (DB) ──────────────────────────────────
        //
        // 여기 있는 함수들이 화면과 DeviceRepository 를 잇는다.
        // SQL 은 전부 DeviceRepository 안에 있고, 여기서는 결과만 받아서 화면에 반영한다.
        //
        //   켤 때           OpenStore          → R (목록)
        //   연결 코드 통과   SaveTrustedDevice  → C 또는 U
        //   이름·IP 변경    UpdateSavedDevice  → R (한 대) + U
        //   [삭제] 버튼     DeleteDevice_Click → D

        // DB 를 열고 저장된 기기를 목록에 "오프라인" 으로 띄운다.
        private void OpenStore()
        {
            try
            {
                var db = new KvmDatabase(KvmDatabase.DefaultPath);
                db.EnsureCreated();
                _store = new DeviceRepository(db);

                List<TrustedDevice> savedList = _store.GetAll();
                DiagLog.Write($"저장된 기기 {savedList.Count}대 불러옴");

                foreach (TrustedDevice saved in savedList)
                {
                    DiagLog.Write($"  저장됨 | {saved.DeviceName} {saved.LastIp} {saved.DeviceId} 신뢰={(saved.IsTrusted ? 1 : 0)}");

                    // 신뢰가 취소된 기기(is_trusted = 0)는 띄우지 않는다.
                    if (!saved.IsTrusted)
                        continue;

                    _devices.Add(new DeviceItem
                    {
                        DeviceId = saved.DeviceId,
                        Name = saved.DeviceName,
                        IpAddress = saved.LastIp ?? "",
                        TcpPort = Constants.InputPort,
                        IsSaved = true,
                        IsOnline = false,       // 검색에 잡히기 전까지는 꺼진 걸로 본다
                        LastSeen = DateTime.MinValue,
                        StatusText = OfflineText(saved.LastSeenAt),
                    });
                }
            }
            catch (Exception ex)
            {
                // DB 가 없어도 연결 기능은 돌아가야 한다. 저장만 포기한다.
                _store = null;
                ShowHint("저장된 기기 목록을 열지 못했습니다: " + ex.Message, 8);
            }
        }

        // 연결 코드를 통과한 기기를 저장한다.
        //
        // 조종하는 쪽: 내가 코드를 넣어 통과했을 때
        // 조종당하는 쪽: 상대가 내 코드를 맞혔을 때
        // 둘 다 저장한다. 서로 한 번 확인한 사이이기 때문이다.
        private void SaveTrustedDevice(DeviceItem item)
        {
            if (_store == null)
                return;

            StoreResult result = _store.SavePaired(item.DeviceId, item.Name, item.IpAddress);

            if (result == StoreResult.Created || result == StoreResult.Ok)
                item.IsSaved = true;
            else
                ShowHint("기기를 저장하지 못했습니다: " + _store.LastMessage, 5);
        }

        // 저장된 기기의 이름·IP 가 바뀌었을 때 DB 를 고친다.
        private void UpdateSavedDevice(DeviceItem item)
        {
            if (_store == null)
                return;

            // 먼저 DB 의 현재 값을 읽어온다. (R)
            // 바뀐 칸만 고치고 나머지(처음 연결한 날 등)는 그대로 두기 위해서다.
            TrustedDevice? saved = _store.Find(item.DeviceId);

            if (saved == null)
                return;         // 그사이 삭제됐다

            saved.DeviceName = item.Name;
            saved.LastIp = item.IpAddress;

            _store.Update(saved);
        }

        // [삭제] 버튼
        private void DeleteDevice_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement fe || fe.Tag is not DeviceItem item)
                return;

            if (_store == null)
                return;

            // 연결 중인 기기는 못 지운다.
            // 지우는 순간 상대가 "저장 안 된 기기" 가 되는데, 연결은 살아 있어서 헷갈린다.
            //
            // "연결 중" 은 조종이 실제로 걸려 있을 때만이다. (IsLinkBusy)
            //   · 내가 조종 중 (_session)
            //   · 상대가 나를 조종 중 (_incomingPaired)
            //
            // 예전에는 TCP 줄이 살아 있는지(IsTcpConnected)로 봤는데, 그게 버그였다.
            // [연결 끊기] 는 조종만 멈추고 TCP 줄은 일부러 남겨둔다. (Disconnect 참고)
            // 그래서 끊은 뒤에도 "연결 중" 으로 판단돼서 삭제가 안 됐다.
            if (item.IsConnected || (item == _peerItem && IsLinkBusy()))
            {
                DiagLog.Write($"삭제 거절 | {item.Name} | 조종 중");
                ShowHint("연결 중인 기기는 삭제할 수 없습니다. 먼저 연결을 끊으세요.", 4);
                return;
            }

            MessageBoxResult answer = MessageBox.Show(
                $"{item.Name} 을(를) 저장된 기기에서 삭제할까요?\n다음에 연결할 때 코드를 다시 입력해야 합니다.",
                "기기 삭제",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (answer != MessageBoxResult.Yes)
                return;

            StoreResult result = _store.Delete(item.DeviceId);

            // 404 여도 화면에서는 지운다. 어차피 DB 에 없다는 뜻이다.
            if (result != StoreResult.Ok && result != StoreResult.NotFound)
            {
                ShowHint("삭제하지 못했습니다: " + _store.LastMessage, 5);
                return;
            }

            item.IsSaved = false;
            DiagLog.Write($"삭제함 | {item.Name} {item.DeviceId} | 결과 {result}");

            // 화면 배치도 DB 에서 같이 지워졌다. (ON DELETE CASCADE) 기억해 둔 것도 버린다.
            _layoutCache.Remove(item.DeviceId);

            // 마지막으로 연결한 기기였으면 자동 연결 대상에서도 뺀다.
            if (ReadSetting(SettingKeys.LastTarget) == item.DeviceId.ToString())
                WriteSetting(SettingKeys.LastTarget, null);

            if (_autoTarget == item.DeviceId)
                CancelAutoConnect("자동 연결 대상 기기를 삭제함");

            // 꺼져 있는 기기면 목록에서도 뺀다.
            // 켜져 있는 기기는 검색에 잡히고 있으니 "저장 안 된 기기" 로 남긴다.
            if (!item.IsOnline)
                _devices.Remove(item);

            ShowHint($"{item.Name} 을(를) 저장된 기기에서 삭제했습니다.", 4);
        }

        // ── 화면 배치 ─────────────────────────────────────────
        //
        //   [배치] 버튼      LayoutButton_Click → 배치 창 → DB 저장 (+ 연결 중이면 바로 적용)
        //   연결할 때        LoadPlacement / KnownRemoteSize → InputRouter 에 넣음
        //   크기를 받으면     PersistRemoteSize (Tick, 2초마다) → DB 에 크기 저장
        //
        // 계산은 전부 MultiPcKvm.App 의 ScreenLayout 이 한다.

        // DB 에 저장된 배치 (기억해 둔 것 우선). 없으면 null.
        private SavedLayout? GetSavedLayout(Guid deviceId)
        {
            if (_store == null)
                return null;

            if (_layoutCache.TryGetValue(deviceId, out SavedLayout? cached))
                return cached;

            SavedLayout? saved = null;

            try
            {
                saved = _store.GetLayout(deviceId);
            }
            catch (Exception ex)
            {
                // 읽기 실패해도 연결은 되어야 한다. 기본 배치로 간다.
                DiagLog.Write($"배치 읽기 실패 | {ex.Message}");
            }

            _layoutCache[deviceId] = saved;
            return saved;
        }

        // 저장된 배치. 없으면 null → 처음 위치(내 화면 왼쪽, 가운데 맞춤)를 쓴다.
        //
        // 처음 위치를 여기서 계산하지 않고 null 로 넘기는 이유:
        //   가운데 맞춤은 상대 화면 크기에 따라 달라진다. 연결 직후에는 아직 크기를 모를 수 있다.
        //   null 이면 InputRouter 가 실제 크기를 받는 순간 다시 가운데로 맞춘다.
        private ScreenPlacement? LoadPlacement(DeviceItem item) =>
            GetSavedLayout(item.DeviceId)?.Placement;

        // 상대 화면 크기로 쓸 값과, 그게 실제 값인지.
        //   1) 지금 대기 상태로 이어진 상대가 방금 알려준 크기 (가장 최신)
        //   2) DB 에 저장해 둔 크기 (지난번 연결 때 받은 값)
        //   3) 둘 다 없으면 내 화면과 같다고 짐작
        private (int Width, int Height, bool Known) KnownRemoteSize(DeviceItem item)
        {
            if (_peerItem != null && _peerItem.DeviceId == item.DeviceId &&
                _peerScreenWidth > 0 && _peerScreenHeight > 0)
            {
                return (_peerScreenWidth, _peerScreenHeight, true);
            }

            SavedLayout? saved = GetSavedLayout(item.DeviceId);

            if (saved != null && saved.ScreenWidth > 0 && saved.ScreenHeight > 0)
                return (saved.ScreenWidth, saved.ScreenHeight, true);

            return (_myWidth, _myHeight, false);
        }

        // [배치] 버튼
        private void LayoutButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement fe || fe.Tag is not DeviceItem item)
                return;

            if (_store == null)
            {
                ShowHint("저장소를 열지 못해서 배치를 저장할 수 없습니다.", 5);
                return;
            }

            // 지금 이 기기를 조종 중인가. 그렇다면 연결에서 받은 실제 크기·배치를 쓴다.
            bool controllingIt = _session != null && _connectedItem == item;

            (int width, int height, bool known) =
                controllingIt && _session!.Router.RemoteSizeKnown
                    ? (_session.Router.RemoteWidth, _session.Router.RemoteHeight, true)
                    : KnownRemoteSize(item);

            ScreenPlacement? current = controllingIt
                ? _session!.Router.Placement
                : LoadPlacement(item);

            var window = new LayoutWindow(
                item.Name, _myWidth, _myHeight, width, height, known, current)
            {
                Owner = this
            };

            if (window.ShowDialog() != true)
                return;

            var layout = new SavedLayout
            {
                DeviceId = item.DeviceId,
                Placement = window.Result,
                ScreenWidth = width,
                ScreenHeight = height,
            };

            StoreResult result = _store.SaveLayout(layout);

            DiagLog.Write($"배치 저장 | {item.Name} | {DescribePlacement(window.Result)} | 결과 {result}");

            if (result != StoreResult.Ok && result != StoreResult.Created)
            {
                ShowHint("배치를 저장하지 못했습니다: " + _store.LastMessage, 6);
                return;
            }

            _layoutCache[item.DeviceId] = layout;

            // 지금 조종 중이면 바로 적용한다. 다시 연결할 필요 없다.
            // (커서가 상대 화면에 가 있으면 다음에 넘어갈 때부터 새 배치로 간다)
            if (_session != null && _connectedItem == item)
            {
                _session.Router.Placement = window.Result;
                ShowHint("배치를 바꿨습니다. " + CrossHint(window.Result.Side), 6);
            }
            else
            {
                ShowHint($"{item.Name} 의 화면 배치를 저장했습니다. 다음 연결부터 적용됩니다.", 5);
            }
        }

        // 상대 화면 크기를 새로 알게 됐으면 DB 에 저장한다. (Tick 에서 2초마다)
        //
        // 다음에 배치 창을 열 때 연결 전이라도 실제 비율로 그리고,
        // 다음에 연결할 때 처음부터 맞는 크기로 시작하려는 것이다.
        // 저장된 크기와 같으면 아무것도 안 한다. (DB 에 2초마다 쓰지 않도록)
        private void PersistRemoteSize()
        {
            if (_store == null)
                return;

            DeviceItem? target = _connectedItem ?? _peerItem;

            if (target == null || !target.IsSaved)
                return;

            int width, height;

            if (_session != null && _connectedItem == target && _session.Router.RemoteSizeKnown)
            {
                width = _session.Router.RemoteWidth;
                height = _session.Router.RemoteHeight;
            }
            else if (_peerItem == target && _peerScreenWidth > 0 && _peerScreenHeight > 0)
            {
                width = _peerScreenWidth;
                height = _peerScreenHeight;
            }
            else
            {
                return;     // 아직 실제 크기를 모른다
            }

            SavedLayout? saved = GetSavedLayout(target.DeviceId);

            if (saved != null && saved.ScreenWidth == width && saved.ScreenHeight == height)
                return;

            var layout = new SavedLayout
            {
                DeviceId = target.DeviceId,
                // 배치를 정한 적이 없으면 처음 위치(왼쪽, 가운데)를 실제 크기로 계산해 저장한다.
                Placement = saved?.Placement ??
                    ScreenLayout.DefaultPlacement(_myWidth, _myHeight, width, height),
                ScreenWidth = width,
                ScreenHeight = height,
            };

            try
            {
                StoreResult result = _store.SaveLayout(layout);

                if (result == StoreResult.Ok || result == StoreResult.Created)
                {
                    _layoutCache[target.DeviceId] = layout;
                    DiagLog.Write($"상대 화면 크기 저장 | {target.Name} | {width}×{height}");
                }
            }
            catch (Exception ex)
            {
                DiagLog.Write($"상대 화면 크기 저장 실패 | {ex.Message}");
            }
        }

        // 넘어가는 방법 안내. 예) "마우스를 화면 오른쪽 끝까지 밀면 ..."
        private static string CrossHint(RemotePosition side) =>
            $"마우스를 화면 {ScreenLayout.SideName(side)} 끝까지 밀면 상대 PC 로 넘어갑니다. " +
            $"돌아오려면 상대 화면의 {ScreenLayout.SideName(ScreenLayout.Opposite(side))} 끝까지 미세요.";

        // 기록 파일용 한 줄. 예) "오른쪽 +300"
        private static string DescribePlacement(ScreenPlacement p) =>
            $"{ScreenLayout.SideName(p.Side)} {(p.Offset >= 0 ? "+" : "")}{p.Offset}";


        // 꺼져 있는 저장된 기기의 상태 글자
        private static string OfflineText(DateTime? lastSeenUtc) =>
            lastSeenUtc.HasValue
                ? $"오프라인 · 마지막 연결 {lastSeenUtc.Value.ToLocalTime():M/d HH:mm}"
                : "오프라인";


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

                // UDP 소켓이 열렸는지 확인한다.
                //
                // 마우스 이동만 UDP 로 가고 나머지는 TCP 로 간다.
                // 그래서 UDP 만 실패하면 "연결은 되는데 마우스만 안 움직이는"
                // 헷갈리는 증상이 난다. 키보드와 클릭은 멀쩡하게 먹는다.
                //
                // 가장 흔한 원인은 다른 프로그램이 45000 포트를 잡고 있는 것이다.
                // (예: 예전에 띄워둔 콘솔 테스트 프로그램이 아직 살아있음)
                if (!_peer.IsUdpReady)
                {
                    ShowHint(
                        "UDP 준비에 실패했습니다. 45000 포트를 다른 프로그램이 " +
                        "쓰고 있을 수 있습니다. 이 상태로는 마우스 이동이 전달되지 않습니다.", 15);
                }
            }
            catch (Exception ex)
            {
                ShowHint("대기 상태로 전환하지 못했습니다: " + ex.Message, 10);
                _peer = null;
                _peerItem = null;
            }
        }

        // 대기 상태에서 메시지를 받았을 때.
        //
        // 주의: 네트워크 스레드에서 불린다. 화면을 직접 건드리면 안 된다.
        private void OnPeerMessage(InputMessage message)
        {
            // ── 짝 맺기는 조종 중이어도 여기서 처리한다 ──
            //
            // KvmSession 은 코드를 모른다. 코드는 창이 들고 있다.
            // 그리고 아래 "조종 중이면 나가기" 보다 먼저 와야 하는 이유가 둘 있다.
            //   · 재연결: 조종 중에 줄이 끊겨 다시 붙을 때 답을 받아야 한다.
            //   · 거절:   내가 조종 중인데 상대가 나에게 코드를 보내오면
            //            "안 된다" 고 답해줘야 한다. (한 방향만 허용)
            //            답을 안 하면 상대는 3초 동안 멍하니 기다린다.
            if (message.Type == MessageType.PairResult)
            {
                _pairWaiter?.TrySetResult(message.Value1);
                return;
            }

            if (message.Type == MessageType.PairRequest)
            {
                HandleIncomingPair(code: message.Value1, token: null);
                return;
            }

            // 코드 대신 저장된 기기 열쇠로 연결하려고 한다.
            if (message.Type == MessageType.PairTokenRequest)
            {
                HandleIncomingPair(code: null, token: PairToken.JoinLong(message.Value1, message.Value2));
                return;
            }

            // 연결하려는 쪽이 "나는 이 기기다" 를 알려준다. (두 번에 나눠서 온다)
            if (message.Type == MessageType.HelloIdHigh)
            {
                lock (_helloLock)
                {
                    _helloHigh = PairToken.JoinLong(message.Value1, message.Value2);
                    _claimedPeerId = null;
                }
                return;
            }

            if (message.Type == MessageType.HelloIdLow)
            {
                lock (_helloLock)
                {
                    if (_helloHigh.HasValue)
                    {
                        _claimedPeerId = PairToken.JoinGuid(_helloHigh.Value, PairToken.JoinLong(message.Value1, message.Value2));
                        _helloHigh = null;
                    }
                }
                return;
            }

            // 코드로 연결이 승인된 직후, 상대가 "다음부터는 이 열쇠를 써" 를 보내왔다.
            if (message.Type == MessageType.PairTokenGrant)
            {
                long token = PairToken.JoinLong(message.Value1, message.Value2);
                Dispatcher.InvokeAsync(() => StoreGrantedToken(token));
                return;
            }

            if (message.Type == MessageType.Unpair)
            {
                DiagLog.Write("상대가 연결을 끊음 (Unpair 받음)");

                // 상대가 "이제 그만 조종할게" 라고 알려왔다.
                //
                // 이걸 안 지우면 상대가 끊은 뒤에도 "조종당하는 중" 으로 남아서
                // 내 [연결] 버튼이 계속 잠겨 있다.
                _incomingPaired = false;

                // 상대가 눌러놓고 간 키가 있으면 떼준다.
                _receiver?.ReleaseAll();

                // 화면을 건드리므로 화면 담당 스레드로 넘긴다.
                //
                // Invoke 가 아니라 InvokeAsync 를 쓰는 이유:
                //   Invoke 는 화면 쪽 일이 끝날 때까지 이 네트워크 스레드를 붙잡는다.
                //   아래 Disconnect 는 조종을 멈추느라 1초 가까이 걸릴 수 있어서
                //   그동안 다음 메시지를 못 받게 된다. 맡기기만 하고 바로 돌아간다.
                Dispatcher.InvokeAsync(() =>
                {
                    // 한 방향만 허용하므로 보통은 여기서 내가 조종 중일 일이 없다.
                    // 그래도 양쪽이 거의 같은 순간에 [연결] 을 눌러서
                    // 둘 다 조종 중이 되는 틈이 있을 수 있다. 그때는 같이 멈춘다.
                    //
                    // notifyPeer: false — 상대는 이미 끊었으니 다시 알릴 필요 없다.
                    //                    알리면 서로 "끊어" 를 주고받으며 핑퐁이 된다.
                    if (_session != null)
                        Disconnect(notifyPeer: false);

                    ShowHint($"{_peerItem?.Name} 이(가) 연결을 끊었습니다.");
                });
                return;
            }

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

                case MessageType.ScreenInfo:
                    // 상대가 자기 화면 크기를 알려줬다.
                    // 나도 내 것을 알려준다. 그래야 상대가 좌표를 맞게 환산한다.
                    //
                    // 대기 상태에는 KvmSession 이 없어서 주기적으로 보낼 주체가 없다.
                    // 그래서 받을 때마다 답하는 방식으로 대신한다.
                    _ = SendMyScreenInfoAsync();

                    // 받은 크기는 기억해 둔다. 화면 배치 창에 상대 화면을 실제 비율로 그리고,
                    // 나중에 내가 이 기기를 조종할 때 처음부터 맞는 크기로 시작하려는 것이다.
                    // (DB 저장은 화면 담당 스레드인 Tick 에서 한다)
                    if (message.Value1 > 0 && message.Value2 > 0)
                    {
                        _peerScreenWidth = message.Value1;
                        _peerScreenHeight = message.Value2;
                    }
                    return;

                default:
                    // 코드를 통과해서 조종이 허락된 동안에만 입력을 실행한다.
                    //
                    // 조종당하는 쪽에서 [연결 끊기] 를 누르면 _incomingPaired 가 바로 false 가 된다.
                    // 상대가 끊었다는 신호(Unpair)를 받기 전에 보낸 입력이 조금 더 올 수 있는데,
                    // 그것까지 여기서 버린다. 누른 순간부터 내 PC 는 더 이상 움직이지 않는다.
                    // (예전에는 이 검사가 없어서 코드 확인 없이 들어온 입력도 실행됐다)
                    if (!_incomingPaired)
                        return;

                    _lastInputAt = DateTime.Now;
                    _receiver?.Apply(message);
                    return;
            }
        }

        // 연결 요청(코드 또는 저장된 기기 열쇠)을 확인하고 답한다.
        //
        // code, token 중 하나만 들어온다.
        // 주의: 네트워크 스레드에서 불린다. 화면·DB 는 Dispatcher 로 넘긴다.
        private void HandleIncomingPair(int? code, long? token)
        {
            // Hello 로 알려준 상대 ID. 예전 버전이 보낸 요청이면 없다(null).
            Guid? claimed;

            lock (_helloLock)
                claimed = _claimedPeerId;

            int result;

            // ── 한 방향만 허용한다 ──
            //
            // 내가 이미 조종 중이거나, 지금 막 상대에게 연결을 거는 중이면 거절한다.
            // 코드·열쇠가 맞아도 거절한다.
            //
            // 두 번째 경우(거는 중)는 양쪽이 거의 같은 순간에 [연결] 을 누른 상황이다.
            // 둘 다 거절당하니 한쪽이 다시 누르면 된다.
            // 둘 다 받아주면 서로 조종하는 상태가 되고, 그건 빼기로 했다.
            if (_session != null || _pairWaiter != null)
                result = PairBusy;
            else if (code.HasValue)
                result = code.Value == _myCode ? PairOk : PairWrongCode;
            else
                // 열쇠 비교는 DB 를 읽으므로 화면 담당 스레드에서 한다.
                result = Dispatcher.Invoke(() => IsValidTokenIn(claimed, token!.Value))
                    ? PairOk
                    : PairBadToken;

            _ = SendPairResultAsync(result);

            DiagLog.Write($"{(code.HasValue ? "코드" : "열쇠")} 요청 받음 | 보낸 기기 {claimed?.ToString() ?? "모름"} | " +
                          $"결과 {result} (1 승인, 0 코드 틀림, 2 지금 안 됨, 3 열쇠 틀림)");

            // 승인했으면 "상대가 나에게 붙어 있다" 고 기억해둔다.
            // 이게 켜져 있는 동안 내 [연결] 버튼은 잠긴다.
            if (result == PairOk)
                _incomingPaired = true;

            // 화면 갱신은 화면 담당 스레드에서 해야 한다.
            Dispatcher.Invoke(() =>
            {
                if (result == PairOk)
                {
                    // 누가 연결했는지 Hello 로 알았으면 그 기기를 상대로 삼는다.
                    //
                    // 예전에는 대기 상태가 향하던 기기(처음 검색된 기기)를 상대로 여겼다.
                    // 기기가 둘뿐이면 같지만, 셋 이상이면 엉뚱한 이름이 뜨고 엉뚱한 기기가 저장됐다.
                    DeviceItem? who = claimed.HasValue
                        ? _devices.FirstOrDefault(d => d.DeviceId == claimed.Value)
                        : null;

                    if (who != null && who != _peerItem)
                    {
                        DiagLog.Write($"상대 기기 바로잡음 | {_peerItem?.Name} → {who.Name}");
                        _peerItem = who;
                    }

                    // 상대가 내 코드를 맞혔으면 나도 상대를 신뢰 기기로 저장한다.
                    // (DB 는 화면 담당 스레드에서만 쓰기로 했으므로 여기 안에서 부른다)
                    if (_peerItem != null)
                        SaveTrustedDevice(_peerItem);

                    // 코드로 승인했으면, 다음부터 코드 없이 들어올 열쇠를 만들어 준다.
                    // 누가 보냈는지 모르면(예전 버전) 만들지 않는다. 엉뚱한 기기에 저장될 수 있다.
                    if (code.HasValue && who != null && who.IsSaved)
                        GrantToken(who);

                    // 이제 나는 조종당하는 쪽이다. 다음에 켰을 때 내가 먼저 걸지 않게 "마지막 기기" 를 지운다.
                    // (조종하는 쪽이 자동으로 걸어온다. 둘 다 걸면 서로 거절된다)
                    WriteSetting(SettingKeys.LastTarget, null);
                    CancelAutoConnect("다른 기기가 이 PC 에 연결함");
                }

                // 내가 코드 입력 창을 띄워둔 사이에 상대가 먼저 연결했다.
                // 먼저 연결한 쪽이 이기므로 내 입력 창은 닫는다.
                // (DialogResult 를 넣으면 창이 닫히고 ShowDialog 가 false 를 돌려준다)
                if (result == PairOk && _pairDialog != null)
                {
                    DiagLog.Write("코드 입력 창 닫음 | 상대가 먼저 연결함");
                    _pairDialog.DialogResult = false;
                    _pairDialog = null;
                }

                ShowHint(result switch
                {
                    PairOk when token.HasValue => $"{_peerItem?.Name} 이(가) 이 PC 에 연결했습니다. (저장된 기기)",
                    PairOk => $"{_peerItem?.Name} 이(가) 이 PC 에 연결했습니다.",
                    PairBusy => $"{_peerItem?.Name} 이(가) 연결하려 했지만, 이 PC 가 조종 중이라 거절했습니다.",
                    PairBadToken => "저장되지 않은 기기가 코드 없이 연결하려 해서 거절했습니다.",
                    _ => "잘못된 코드로 연결 시도가 있었습니다."
                });
            });
        }

        // 상대가 낸 열쇠가 내가 그 기기에 만들어 준 열쇠와 같은가. (화면 스레드에서)
        private bool IsValidTokenIn(Guid? claimed, long token)
        {
            if (_store == null || claimed == null)
                return false;

            try
            {
                long? saved = _store.GetTokenIn(claimed.Value);
                return saved.HasValue && saved.Value == token;
            }
            catch (Exception ex)
            {
                DiagLog.Write($"열쇠 확인 실패 | {ex.Message}");
                return false;
            }
        }

        // 코드로 승인한 기기에게 열쇠를 만들어 주고 보낸다. (화면 스레드에서)
        //
        // 이전 열쇠가 있으면 새 것으로 바뀐다. 상대도 새 것으로 덮어쓴다.
        private void GrantToken(DeviceItem who)
        {
            if (_store == null)
                return;

            long token = PairToken.NewToken();

            StoreResult result = _store.SetTokenIn(who.DeviceId, token);

            DiagLog.Write($"열쇠 만들어 줌 | {who.Name} | 결과 {result}");

            if (result == StoreResult.Ok)
                _ = SendPairMessageAsync(MessageType.PairTokenGrant, token);
        }

        // 상대가 보내준 열쇠를 저장한다. (화면 스레드에서)
        //
        // 내가 코드를 보낸 상대(_expectGrantFrom)가 보낸 것만 받는다.
        private void StoreGrantedToken(long token)
        {
            Guid? from = _expectGrantFrom;

            if (from == null || _peerItem == null || _peerItem.DeviceId != from.Value || _store == null)
            {
                DiagLog.Write("열쇠 받음 | 기다리던 열쇠가 아니라 버림");
                return;
            }

            StoreResult result = _store.SetTokenOut(from.Value, token);

            if (result == StoreResult.NotFound)
            {
                // 아직 이 기기를 저장하기 전이다. 저장 직후 넣는다. (ConnectTo)
                _pendingGrant = (from.Value, token);
                return;
            }

            _expectGrantFrom = null;
            DiagLog.Write($"열쇠 받음 | {_peerItem.Name} | 다음부터 코드 없이 연결 | 결과 {result}");
        }

        // 열쇠 만들기, 64비트·기기 ID 나누고 합치기는 MultiPcKvm.App 의 PairToken 에 있다.
        // (양쪽 PC 가 같은 규칙을 써야 하므로 한 곳에 모아 두고 시험했다)

        // 64비트 값을 담은 메시지를 보낸다. (Hello, 열쇠)
        //
        // _peer.SendAsync 가 아니라 _peer.Tcp.SendAsync 로 보내는 이유:
        //   PeerConnection.SendAsync(김기령님)는 아는 종류만 보내고 모르는 종류는 예외를 던진다.
        //   12~15 번은 이번에 새로 만든 종류라 아직 그 목록에 없다.
        //   어차피 TCP 로 보낼 메시지라 TCP 로 바로 보낸다. 받는 쪽은 종류를 따지지 않고 넘겨준다.
        private async Task SendPairMessageAsync(MessageType type, long value)
        {
            try
            {
                if (_peer == null)
                    return;

                (int high, int low) = PairToken.SplitLong(value);

                await _peer.Tcp.SendAsync(new InputMessage
                {
                    Type = type,
                    Value1 = high,
                    Value2 = low
                });
            }
            catch
            {
                // 못 보내면 상대가 답을 못 하고, 보낸 쪽은 시간 초과로 처리한다.
            }
        }

        // "나는 이 기기다" 를 보낸다. 연결 요청(코드·열쇠) 바로 앞에 보낸다.
        private async Task SendHelloAsync()
        {
            (long high, long low) = PairToken.SplitGuid(DeviceIdentity.DeviceId);

            await SendPairMessageAsync(MessageType.HelloIdHigh, high);
            await SendPairMessageAsync(MessageType.HelloIdLow, low);
        }

        // PairResult 의 Value1 에 담는 값. (MessageType.cs 설명 참고)
        private const int PairWrongCode = 0;
        private const int PairOk = 1;
        private const int PairBusy = 2;
        private const int PairBadToken = 3;     // 저장된 기기 열쇠가 맞지 않음 → 코드로 다시

        // 답이 안 왔을 때. 네트워크로 오가는 값은 아니다.
        private const int PairNoAnswer = -1;

        private async Task SendPairResultAsync(int result)
        {
            try
            {
                if (_peer != null)
                {
                    // PeerConnection 이 종류를 보고 알아서 TCP 로 보낸다.
                    await _peer.SendAsync(new InputMessage
                    {
                        Type = MessageType.PairResult,
                        Value1 = result
                    });
                }
            }
            catch
            {
                // 답장이 실패하면 상대가 시간 초과로 처리한다.
            }
        }

        private async Task SendMyScreenInfoAsync()
        {
            try
            {
                if (_peer != null)
                {
                    // PeerConnection 이 종류를 보고 알아서 TCP 로 보낸다.
                    await _peer.SendAsync(new InputMessage
                    {
                        Type = MessageType.ScreenInfo,
                        Value1 = _myWidth,
                        Value2 = _myHeight
                    });
                }
            }
            catch
            {
                // 상대가 주기적으로 다시 물어보므로 실패해도 넘어간다.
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
            // 0) 지금 연결이 살아 있는가. (내가 조종 중이든, 조종당하는 중이든)
            //    이 동안에는 검색을 쉰다. 아래 6) 에 이유를 적어뒀다.
            bool linkBusy = IsLinkBusy();

            // 1) 한동안 응답이 없는 기기는 목록에서 지운다.
            //    PC 가 꺼졌거나 프로그램을 닫았을 수 있다.
            //    단, 지금 연결 중인 기기는 남겨둔다.
            //
            //    연결 중에는 아예 지우지 않는다.
            //    검색을 쉬는 동안에는 대답도 안 오니까, 그대로 두면
            //    12초 뒤 멀쩡한 기기가 목록에서 사라진다.
            //    (특히 조종당하는 쪽은 상대 항목이 "연결됨" 표시가 없어서 지워진다)
            if (!linkBusy)
            {
                DateTime limit = DateTime.Now.AddSeconds(-12);

                for (int i = _devices.Count - 1; i >= 0; i--)
                {
                    DeviceItem d = _devices[i];

                    if (d.IsConnected || d.LastSeen >= limit)
                        continue;

                    // 저장된 기기는 지우지 않고 "오프라인" 으로만 바꾼다.
                    // 다음에 켜지면 검색에 잡혀서 다시 온라인이 된다.
                    if (d.IsSaved)
                    {
                        if (d.IsOnline)
                            DiagLog.Write($"오프라인 처리 | {d.Name} {d.IpAddress} | 12초 넘게 대답 없음");

                        d.IsOnline = false;
                        d.StatusText = "오프라인 · 마지막 IP " + d.IpAddress;
                    }
                    else
                    {
                        DiagLog.Write($"목록에서 뺌 | {d.Name} {d.IpAddress} | 12초 넘게 대답 없음");
                        _devices.RemoveAt(i);
                    }
                }
            }

            EmptyPanel.Visibility = _devices.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;

            SearchingText.Text = linkBusy
                ? "연결 중 · 검색 쉬는 중"
                : _devices.Count == 0
                    ? "검색 중..."
                    : $"{_devices.Count}대 발견";

            // 2) 줄이 끊겼으면 "누가 걸었는지" 기억도 지운다.
            //    안 지우면 상대가 프로그램을 껐는데도 계속 조종당하는 줄 안다.
            if (_peer == null || !_peer.IsTcpConnected)
            {
                _incomingPaired = false;

                // 누가 연결했는지(Hello)도 그 줄과 함께 잊는다.
                // 다음 줄에서 Hello 없이 들어온 요청을 예전 기기로 착각하지 않게.
                lock (_helloLock)
                {
                    _helloHigh = null;
                    _claimedPeerId = null;
                }
            }

            // 3) 상대가 나를 조종 중인지 확인한다.
            bool beingControlled = IsBeingControlled();

            foreach (DeviceItem d in _devices)
            {
                bool isPeer = _peerItem != null && d.DeviceId == _peerItem.DeviceId;

                // 이 기기가 지금 나를 조종 중인가 (코드까지 통과한 상대)
                d.IsControllingMe = isPeer && _incomingPaired && _session == null;

                // 이 줄이 지금 연결 상대인가 (내가 조종 중이든, 나를 조종 중이든)
                bool isMyLink = d.IsConnected || d.IsControllingMe;

                // 버튼을 잠그는 경우 두 가지
                //   · 연결 중(조종하는 쪽·조종당하는 쪽 둘 다) → 연결 상대가 아닌 모든 버튼
                //     연결 상대의 [연결 끊기] 만 열어둔다. 양쪽 다 언제든 끊을 수 있어야 안전하다.
                //     예전에는 조종하는 쪽은 다른 기기를 누르면 지금 연결을 끊고 갈아탔다.
                //     실수로 누르면 조종이 끊기므로 막았다. 다른 기기로 가려면 먼저 끊는다.
                //   · 꺼져 있는 기기(회색) → 그 줄의 [연결] 버튼
                //     마지막으로 저장된 IP 로 붙으려다 실패하기 때문이다.
                //     네트워크를 바꾸면 IP 가 달라져 있다.
                //     검색에 다시 잡히면 새 IP 로 바뀌고 버튼도 풀린다.
                bool anyLink = _session != null || beingControlled;

                d.IsLocked = !isMyLink && (anyLink || !d.IsOnline);

                if (isPeer && beingControlled)
                    d.StatusText = d.IpAddress + " · 이 기기가 내 PC 를 조종 중";
                else if (!d.IsConnected && d.IsOnline)
                    d.StatusText = d.IsSaved
                        ? d.IpAddress + " · 저장된 기기"
                        : d.IpAddress;

                // 꺼진 기기(IsOnline = false)의 글자는 여기서 건드리지 않는다.
                // 켤 때 넣어둔 "마지막 연결 9/28 14:03" 같은 정보가 지워지지 않게 하려는 것이다.
            }

            // 잠깐 보여줘야 할 안내가 있으면 그게 사라질 때까지 덮어쓰지 않는다.
            // 안 그러면 0.3초마다 지워져서 오류 메시지를 볼 수가 없다.
            if (DateTime.Now >= _hintHoldUntil)
            {
                HintText.Text = beingControlled
                        ? "상대가 이 PC 를 조종하고 있습니다. 그 기기의 [연결 끊기] 를 누르면 이 PC 에서도 끊을 수 있습니다."
                        : _session != null
                            ? CrossHint(_session.Router.EffectivePlacement.Side)
                            : "연결할 기기의 [연결] 을 누르세요.";
            }

            // 4) 내가 조종 중이면 상태를 보여준다.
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

                // 상대 화면 크기를 같이 보여준다.
                //
                // 이게 실제 상대 해상도와 다르면 커서가 화면 끝까지 못 가거나
                // 화면 밖으로 나가려 한다. 눈으로 바로 확인할 수 있게 띄운다.
                string screen =
                    $"{_session.Router.RemoteWidth}×{_session.Router.RemoteHeight}";

                // 전송 실패가 있으면 그걸 먼저 보여준다.
                //
                // 삼키기는 켜졌는데 상대가 안 움직이는 증상의 원인이
                // 대부분 여기에 있다. 안 보이면 원인을 못 찾는다.
                string fail = _session.SendFailures > 0
                    ? $" · 전송실패 {_session.SendFailures}"
                    : "";

                _connectedItem.StatusText =
                    $"{screen} · {state} · {latency}{where}{fail}";

                if (_session.SendFailures > 0 &&
                    !string.IsNullOrEmpty(_session.LastSendError) &&
                    DateTime.Now >= _hintHoldUntil)
                {
                    HintText.Text = "전송 오류: " + _session.LastSendError;
                }
            }

            // 5) 조종 중인데 줄이 끊겼으면 알아서 다시 붙는다.
            //
            //    끊기는 이유는 여러 가지다. 공유기가 잠깐 말썽이거나,
            //    상대가 프로그램을 다시 켰거나, 노트북이 잠들었다가 깼거나.
            //    그때마다 사용자가 [연결 끊기] → [연결] → 코드 입력을
            //    다시 하게 만들 이유가 없다.
            if (_session != null &&
                _peer != null &&
                !_peer.IsTcpConnected &&
                !_reconnecting)
            {
                _reconnectCount++;

                if (_reconnectCount >= 7)       // 0.3초 × 7 ≈ 2초마다 한 번
                {
                    _reconnectCount = 0;
                    _ = ReconnectAsync();
                }
            }
            else
            {
                _reconnectCount = 0;
            }

            // 6) 재검색 요청 (LanDiscovery 가 주기적으로 뿌리게 한다)
            _rediscoverCount++;

            if (_rediscoverCount >= 10)     // 0.3초 × 10 = 3초
            {
                _rediscoverCount = 0;

                // 연결이 살아 있는 동안에는 검색을 쉰다.
                //
                // 검색은 이제 브로드캐스트 1개 + 같은 망 IP 250여 개에 하나씩 보낸다.
                // 없는 IP 로 보내면 Windows 가 먼저 "이 IP 누구야?"(ARP) 를
                // 브로드캐스트로 묻는다. 와이파이는 브로드캐스트를 가장 느린 속도로
                // 보내서, 수백 개가 몰리면 그동안 공중을 차지한다.
                // 그 사이 마우스 신호와 Ping 이 줄을 서서 지연이 튄다.
                // (같은 강의실에서 예전 5ms → 검색 추가 후 10~50ms)
                //
                // 연결 중에는 새 기기를 찾을 일이 없으니 쉬어도 잃는 게 없다.
                // 연결이 끊기면(linkBusy = false) 바로 다시 찾기 시작한다.
                //
                // 이전 검색이 아직 돌고 있을 때도 새로 시작하지 않는다.
                // 시험해보니 환경에 따라 한 번에 3초 넘게 걸리기도 했다.
                // 3초마다 무조건 새로 부르면 안 끝난 검색 위에 계속 쌓인다.
                //
                // ★ 단, 10초가 넘도록 안 끝나면 기다리지 않고 새로 시작한다.
                //   예전에는 시간 제한이 없어서, 검색 한 번이 어떤 이유로 끝나지 않으면
                //   그 뒤로 검색이 영영 멈췄다. 그러면 먼저 켠 PC 가
                //   나중에 켠 PC 를 끝까지 못 찾아서 회색으로 남는다.
                bool stuck = _discoverTask != null &&
                             !_discoverTask.IsCompleted &&
                             _discoverWatch.Elapsed.TotalSeconds > 10;

                if (stuck)
                    DiagLog.Write($"검색 #{_discoverRound} 이 {_discoverWatch.Elapsed.TotalSeconds:F0}초째 안 끝남 → 기다리지 않고 새로 시작");

                if (!linkBusy &&
                    _discovery != null &&
                    (_discoverTask == null || _discoverTask.IsCompleted || stuck))
                {
                    StartDiscoverRound();
                }
            }

            // 7) 대기 상태일 때도 내 화면 크기를 주기적으로 알려준다.
            //
            //    상대가 보내온 것에 답만 하면, 그 첫 메시지가 유실됐을 때
            //    영영 서로의 크기를 모르게 된다.
            //    양쪽이 각자 보내면 한쪽만 도착해도 복구된다.
            _screenInfoCount++;

            if (_screenInfoCount >= 7)      // 0.3초 × 7 ≈ 2초
            {
                _screenInfoCount = 0;

                if (_session == null && _peer?.IsTcpConnected == true)
                    _ = SendMyScreenInfoAsync();

                // 상대 화면 크기를 새로 알게 됐으면 화면 배치 DB 에 저장한다.
                PersistRemoteSize();
            }

            // 8) 켜자마자 마지막으로 조종한 기기에 자동 연결 (조건이 맞을 때만)
            TryAutoConnect();

            // 9) 방화벽 상태를 1분마다 다시 확인한다.
            //
            //    와이파이 → 핫스팟처럼 네트워크를 바꾸면 네트워크 종류(개인/공용)가 바뀌어서
            //    아까는 허용이던 게 지금은 막힐 수 있다. 프로그램을 다시 켜지 않아도 알 수 있게 한다.
            _firewallCount++;

            if (_firewallCount >= 200)      // 0.3초 × 200 = 60초
            {
                _firewallCount = 0;
                _ = CheckFirewallAsync();
            }
        }

        private int _rediscoverCount;
        private int _screenInfoCount;
        private int _firewallCount;

        // 지금 돌고 있는 검색. 끝나기 전에는 다음 검색을 시작하지 않는다.
        private Task? _discoverTask;

        // 검색 한 번이 얼마나 걸리는지 재려고 쓴다. (몇 번째 검색인지도)
        private readonly Stopwatch _discoverWatch = new Stopwatch();
        private int _discoverRound;

        // 검색을 한 번 보내고, 끝나면 걸린 시간을 기록한다.
        private void StartDiscoverRound()
        {
            if (_discovery == null)
                return;

            int round = ++_discoverRound;
            _discoverWatch.Restart();

            Task task = _discovery.DiscoverAsync();
            _discoverTask = task;

            // 끝났을 때 기록한다. (화면 스레드를 붙잡지 않으려고 ContinueWith)
            // 10번에 한 번, 또는 3초 넘게 걸렸거나 실패했을 때만 적는다.
            // 3초마다 전부 적으면 기록이 너무 길어져서 정작 중요한 줄을 못 찾는다.
            var watch = Stopwatch.StartNew();
            task.ContinueWith(t =>
            {
                double ms = watch.Elapsed.TotalMilliseconds;

                if (t.IsFaulted)
                    DiagLog.Write($"검색 #{round} 실패 | {ms:F0}ms | {t.Exception?.GetBaseException().Message}");
                else if (ms > 3000 || round % 10 == 1)
                    DiagLog.Write($"검색 #{round} 끝 | {ms:F0}ms");
            });
        }

        // 상대가 지금 내 PC 를 조종 중인가.
        //
        // 두 가지로 판단한다.
        //   · 코드까지 통과해서 상대가 붙어 있다  (_incomingPaired)
        //   · 최근 2초 안에 진짜 입력을 받았다
        //
        // _incomingPaired 를 같이 보는 이유:
        //   입력만으로 판단하면, 붙기는 했는데 아직 마우스를 안 넘긴
        //   2~3초 동안은 버튼이 열려 있다. 그 사이에 누르면 줄이 끊긴다.
        private bool IsBeingControlled() =>
            _session == null &&
            (_incomingPaired ||
             (DateTime.Now - _lastInputAt).TotalSeconds < 2);

        // 두 PC 사이 연결이 실제로 살아 있는가.
        //
        // "조종 관계가 있다" 만 보면 안 되고 줄이 살아 있어야 한다.
        // 줄이 끊겨 재연결 중일 때는 검색을 다시 해야 한다.
        // 상대가 프로그램을 다시 켜서 IP 가 바뀌었을 수도 있기 때문이다.
        private bool IsLinkBusy() =>
            _peer != null &&
            _peer.IsTcpConnected &&
            (_session != null || _incomingPaired);


        // ── 연결 / 연결 끊기 ──────────────────────────────────

        private async void DeviceAction_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement fe || fe.Tag is not DeviceItem item)
                return;

            // 사용자가 직접 눌렀으니 자동 연결은 그만둔다. (사용자 뜻이 먼저)
            CancelAutoConnect("사용자가 직접 [연결]/[연결 끊기] 를 누름");

            // 자동 연결이 진행 중이면 겹치지 않게 막는다.
            if (_autoConnecting)
            {
                ShowHint("자동 연결 중입니다. 잠시만 기다려 주세요.", 3);
                return;
            }

            if (item.IsConnected)
            {
                Disconnect();
                return;
            }

            // 조종당하는 쪽에서 [연결 끊기]
            if (item.IsControllingMe)
            {
                DisconnectIncoming();
                return;
            }

            // 재연결이 돌고 있는 중에 누르면 서로 꼬인다. 잠깐 막는다.
            if (_reconnecting)
            {
                ShowHint("다시 잇는 중입니다. 잠시만 기다려 주세요.", 3);
                return;
            }

            // 꺼져 있는 기기(회색)는 연결하지 않는다.
            // 버튼은 잠겨 있지만, 잠기기 직전(0.3초 틈)에 눌렸을 수 있어서 한 번 더 막는다.
            if (!item.IsOnline)
            {
                ShowHint($"{item.Name} 이(가) 아직 검색되지 않았습니다. " +
                         "상대 프로그램이 켜져 있고 같은 네트워크인지 확인하세요.", 5);
                return;
            }

            // 누가 나를 조종 중이면 연결하지 않는다. (한 방향만)
            //
            // 버튼은 이미 잠겨 있지만, 잠기기 직전(0.3초 틈)에 눌렸을 수 있어서
            // 여기서 한 번 더 막는다.
            if (IsBeingControlled())
            {
                ShowHint("상대가 이 PC 를 조종하고 있어 연결할 수 없습니다.", 4);
                return;
            }

            // 내가 다른 기기를 조종 중이면 연결하지 않는다.
            //
            // 예전에는 지금 조종을 멈추고 이 기기로 갈아탔다.
            // 실수로 누르면 조종이 끊기므로 막았다. 버튼도 잠겨 있지만(Tick),
            // 잠기기 직전(0.3초 틈)에 눌렸을 수 있어서 여기서 한 번 더 막는다.
            if (_session != null)
            {
                ShowHint("다른 기기와 연결 중입니다. 먼저 [연결 끊기] 를 누르세요.", 4);
                return;
            }

            await ConnectTo(item);
        }

        // 저장된 기기 열쇠. 없으면 null → 코드를 입력받는다.
        private long? GetTokenOut(DeviceItem item)
        {
            if (_store == null || !item.IsSaved)
                return null;

            try
            {
                return _store.GetTokenOut(item.DeviceId);
            }
            catch (Exception ex)
            {
                DiagLog.Write($"열쇠 읽기 실패 | {ex.Message}");
                return null;
            }
        }

        // 상대 화면에 뜬 코드를 입력받는다. 취소했거나 그사이 다른 연결이 먼저 됐으면 null.
        private int? AskCode(DeviceItem item)
        {
            var dialog = new PairCodeWindow(item.Name) { Owner = this };

            // 입력하는 사이에 다른 기기가 먼저 이 PC 에 연결하면
            // HandleIncomingPair 에서 이 창을 닫는다. 그래서 들고 있는다.
            _pairDialog = dialog;

            bool? entered;

            try
            {
                entered = dialog.ShowDialog();
            }
            finally
            {
                _pairDialog = null;
            }

            if (entered != true)
                return null;

            // 창이 닫힌 뒤 한 번 더 확인한다. (먼저 연결한 쪽이 이긴다)
            //
            // [확인] 을 누른 것과 거의 같은 순간에 다른 기기가 먼저 연결했을 수 있다.
            // 그대로 진행하면, 다른 기기로 가려던 경우 지금 이 PC 를 조종 중인 줄을 끊어버린다.
            if (IsBeingControlled() || _session != null)
            {
                DiagLog.Write($"연결 취소 | {item.Name} | 코드 입력 중에 다른 연결이 먼저 됨");
                ShowHint("다른 기기가 먼저 연결해서 연결하지 않았습니다.", 5);
                return null;
            }

            return dialog.Code;
        }

        // interactive: 사용자가 [연결] 을 누른 경우 true.
        //              false(켜자마자 자동 연결)면 코드 창을 띄우지 않는다. 열쇠로 안 되면 그냥 그만둔다.
        private async Task ConnectTo(DeviceItem item, bool interactive = true)
        {
            // ── 1) 무엇으로 확인받을지 정한다 ──
            //
            // 저장된 기기 열쇠가 있으면 코드 없이 바로 연결한다.
            // 없으면(처음 연결하는 기기, 열쇠를 지운 기기) 상대 화면의 코드를 입력받는다.
            long? token = GetTokenOut(item);
            int code = -1;

            if (token == null && !interactive)
                return;

            if (token == null)
            {
                int? entered = AskCode(item);

                if (entered == null)
                    return;

                code = entered.Value;
            }

            item.StatusText = "연결 중...";

            try
            {
                // 대기 상태가 다른 기기를 향하고 있으면 그쪽을 정리하고 새로 만든다.
                //
                // IP 도 비교한다. 다른 기기가 나에게 연결했다가 끊고 간 뒤라면,
                // 대기 상태는 그 기기로 바로잡혀 있어도(HandleIncomingPair)
                // 줄은 처음 만들 때의 IP 를 향하고 있을 수 있다. 그러면 마우스 이동(UDP)이 엉뚱한 곳으로 간다.
                // (여기는 내가 조종당하는 중에는 오지 않으므로, 상대가 쓰는 줄을 끊을 일은 없다)
                if (_peer != null && _peerItem != null &&
                    (_peerItem.DeviceId != item.DeviceId || _peer.IpAddress != item.IpAddress))
                {
                    TearDownPeer();
                }

                EnsureStandby(item);

                if (_peer == null)
                    return;

                // ★ 이미 TCP 가 이어져 있으면 다시 걸지 않는다. ★
                //
                // 여기가 "연결 끊기 버튼인데 상태는 끊김" 의 원인이었다.
                //
                // TcpTransport.ConnectAsync() 는 맨 앞에서 Disconnect() 를 부른다.
                // 그래서 상대가 이미 나에게 붙어 있는데 내가 또 걸면:
                //
                //   1. 내 쪽: 상대가 만들어둔 줄을 내가 먼저 끊는다.
                //   2. 새 줄을 상대에게 건다.
                //   3. 상대 쪽 Accept: "이미 연결이 있다" 며 새 줄을 거부한다.
                //      (1:1 이라 두 번째 연결을 안 받는 구조다)
                //   4. 그런데 그 "이미 있는 연결" 은 1번에서 죽은 줄이다.
                //
                //   결과: 양쪽 다 연결이 없어진다. 다시 붙는 코드도 없어서
                //         Ping 도 키도 전부 "TCP 연결이 되어 있지 않습니다" 로 실패한다.
                //
                // TCP 한 줄에는 방향이 없다. 누가 걸었든 양쪽 다 보낼 수 있다.
                // 그러니 있는 줄을 그대로 쓰면 된다.
                //
                // ※ 지금은 김기령님 TcpTransport 도 "이미 연결돼 있으면 안 끊음" 으로
                //    바뀌어서 이 검사가 없어도 줄이 죽지 않는다. 이중 안전장치로 둔다.
                if (!_peer.IsTcpConnected)
                {
                    DiagLog.Write($"연결 시도 | {item.Name} {_peer.IpAddress}:{item.TcpPort}");

                    bool ok = await _peer.ConnectAsync();

                    DiagLog.Write($"연결 결과 | {(ok ? "성공" : "실패")}");

                    if (!ok)
                    {
                        item.StatusText = item.IpAddress + " · 연결 실패";

                        ShowHint(
                            "연결에 실패했습니다. 방화벽에서 45000 포트를 " +
                            "차단하고 있지 않은지 확인하세요.", 8);
                        return;
                    }
                }

                // ── 2) 나를 알리고, 열쇠 또는 코드를 보내 승인을 기다린다 ──
                //
                // Hello(내 기기 ID)를 먼저 보낸다. 상대는 이걸로 누가 연결하는지 알고,
                // 열쇠가 맞는지 확인하고, 코드로 승인하면 나에게 줄 열쇠를 만든다.
                await SendHelloAsync();

                int result = PairNoAnswer;

                if (token != null)
                {
                    item.StatusText = "저장된 기기 확인 중...";

                    result = await RequestTokenPairAsync(token.Value);

                    DiagLog.Write($"열쇠 확인 결과 | {result} (1 승인, 2 지금 안 됨, 3 열쇠 틀림, -1 응답 없음)");

                    // 열쇠로 안 되면 코드로 다시 한다.
                    //   3 (열쇠 틀림)    : 상대가 나를 저장된 기기에서 지웠거나, 상대 DB 가 새로 만들어졌다.
                    //                    이 열쇠는 다시 써도 안 되므로 버린다.
                    //   -1 (답 없음)     : 줄은 살아 있는데 답이 없으면 상대가 예전 버전(열쇠를 모름)이다.
                    //                    줄까지 끊겼으면 상대가 다른 기기와 연결 중이라 받지 않은 것이므로 코드로 가지 않는다.
                    bool badToken = result == PairBadToken;
                    bool oldVersion = result == PairNoAnswer && _peer != null && _peer.IsTcpConnected;

                    if (badToken || oldVersion)
                    {
                        if (badToken)
                        {
                            _store?.SetTokenOut(item.DeviceId, null);
                            DiagLog.Write($"열쇠 버림 | {item.Name} | 상대가 받지 않음");
                        }

                        // 자동 연결이면 코드 창을 띄우지 않고 그만둔다. (사용자가 없을 수 있다)
                        if (!interactive)
                        {
                            if (_peer != null && !_incomingPaired)
                                _peer.Disconnect();

                            if (badToken)
                                CancelAutoConnect($"{item.Name} 이(가) 열쇠를 받지 않음 → [연결] 을 눌러 코드 입력 필요");

                            item.StatusText = item.IpAddress;
                            return;
                        }

                        ShowHint(badToken
                            ? $"{item.Name} 이(가) 이 PC 를 저장된 기기에서 지웠습니다. 코드를 입력하세요."
                            : $"{item.Name} 에 코드 없이 연결하지 못했습니다. 코드를 입력하세요.", 8);

                        int? entered = AskCode(item);

                        if (entered == null || _peer == null)
                        {
                            // 코드 입력을 취소했다. 상대가 나에게 쓰는 줄이 아니면 정리한다.
                            if (_peer != null && !_incomingPaired)
                                _peer.Disconnect();

                            item.StatusText = item.IpAddress;
                            return;
                        }

                        code = entered.Value;
                        token = null;

                        // 코드를 입력하는 사이 줄이 끊겼을 수 있다.
                        if (!_peer.IsTcpConnected && !await _peer.ConnectAsync())
                        {
                            item.StatusText = item.IpAddress + " · 연결 실패";
                            ShowHint("연결에 실패했습니다. 상대 프로그램이 켜져 있는지 확인하세요.", 8);
                            return;
                        }

                        await SendHelloAsync();
                    }
                }

                if (token == null)
                {
                    item.StatusText = "코드 확인 중...";

                    // 코드로 승인되면 상대가 열쇠를 보내준다. 이 기기에서 온 것만 받는다.
                    _expectGrantFrom = item.DeviceId;

                    result = await RequestPairAsync(code);

                    DiagLog.Write($"코드 확인 결과 | {result} (1 승인, 0 코드 틀림, 2 지금 안 됨, -1 응답 없음)");
                }

                // 기다리는 사이 대기 상태가 정리됐으면(다른 일로 TearDownPeer) 더 진행하지 않는다.
                if (_peer == null)
                {
                    _expectGrantFrom = null;
                    item.StatusText = item.IpAddress;
                    return;
                }

                if (result != PairOk)
                {
                    // 거절 이유마다 안내를 다르게 한다.
                    // 전부 "코드가 틀렸다" 로 보여주면 진짜 이유를 못 찾는다.
                    // 답이 없을 때, 줄이 이미 끊겨 있는지 본다.
                    //
                    // 상대가 다른 기기와 연결 중이면 상대 쪽(TcpTransport)이 내 줄을 받자마자 끊는다.
                    // 그래서 코드를 보내도 답이 안 오고, 줄은 끊겨 있다.
                    // 상대 프로그램이 꺼져 있으면 위의 연결 단계에서 이미 실패하므로 여기까지 오지 않는다.
                    bool droppedByPeer = result == PairNoAnswer && !_peer.IsTcpConnected;

                    (string status, string hint) = result switch
                    {
                        PairNoAnswer when droppedByPeer => (
                            "지금 연결할 수 없음",
                            $"{item.Name} 이(가) 연결을 받지 않았습니다. " +
                            "다른 기기와 연결 중일 수 있습니다. 잠시 후 다시 시도하세요."),

                        PairBusy => (
                            "지금 연결할 수 없음",
                            // Busy 는 두 경우다. 상대가 다른 기기와 연결 중이거나,
                            // 상대도 같은 순간 나에게 연결을 거는 중이었거나(동시에 Enter).
                            // 둘 다 맞는 문구로 쓴다.
                            $"{item.Name} 이(가) 지금 다른 연결 중이라 연결할 수 없습니다. " +
                            "잠시 후 다시 시도하세요."),

                        PairNoAnswer => (
                            "응답 없음",
                            "상대 PC 가 응답하지 않습니다. 상대 프로그램이 켜져 있는지 확인하세요."),

                        _ => (
                            "코드가 맞지 않음",
                            "코드가 맞지 않습니다. 상대 PC 화면에 표시된 4자리 숫자를 확인하세요.")
                    };

                    // 코드가 틀렸거나 응답이 없을 때만 줄을 끊는다.
                    //
                    // "지금 안 됨(Busy)" 일 때 끊으면 안 되는 이유:
                    //   상대도 막 나에게 연결을 거는 중일 수 있다.
                    //   그 줄을 끊으면 상대 쪽 시도까지 같이 망가진다.
                    //
                    // 상대가 나에게 걸어온 줄(_incomingPaired)도 끊으면 안 된다.
                    // 그건 상대가 쓰고 있는 줄이다.
                    if (result != PairBusy && !_incomingPaired)
                        _peer.Disconnect();

                    _expectGrantFrom = null;

                    item.StatusText = item.IpAddress + " · " + status;
                    ShowHint(hint, 8);
                    return;
                }

                // ── 3) 승인됐다. 조종을 시작한다 ──
                //
                // 통과한 코드(또는 열쇠)를 기억해둔다. 중간에 줄이 끊기면
                // 사용자에게 다시 묻지 않고 이걸로 조용히 다시 붙는다.
                _lastAuth = token != null
                    ? new PairAuth(IsToken: true, token.Value)
                    : new PairAuth(IsToken: false, code);

                // 신뢰 기기로 저장한다. 다음에 켜면 목록에 미리 떠 있다. (C 또는 U)
                SaveTrustedDevice(item);

                // 다음에 켜면 이 기기에 자동으로 연결한다. (TryAutoConnect)
                WriteSetting(SettingKeys.LastTarget, item.DeviceId.ToString());

                // 열쇠가 기기 저장보다 먼저 도착했으면 지금 넣는다.
                if (_pendingGrant is { } pending && pending.Id == item.DeviceId && _store != null)
                {
                    _store.SetTokenOut(pending.Id, pending.Token);
                    _pendingGrant = null;
                    _expectGrantFrom = null;
                    DiagLog.Write($"열쇠 받음 | {item.Name} | 다음부터 코드 없이 연결");
                }

                _session = new KvmSession(
                    new WindowsInputCapture(),
                    new WindowsInputSender(),
                    _peer);

                _session.Router.LocalWidth = _myWidth;
                _session.Router.LocalHeight = _myHeight;

                // 상대 화면 크기와 배치.
                //
                // 크기: 실제 크기는 연결 직후 상대가 보내준다(ScreenInfo → KvmSession).
                //       그 전까지 쓸 값을 정한다. 아는 값이 있으면 그걸, 없으면 내 크기로 짐작.
                // 배치: [배치] 창에서 저장한 자리. 없으면 내 화면 왼쪽, 가운데 맞춤.
                (int remoteWidth, int remoteHeight, bool sizeKnown) = KnownRemoteSize(item);

                _session.Router.RemoteWidth = remoteWidth;
                _session.Router.RemoteHeight = remoteHeight;
                _session.Router.RemoteSizeKnown = sizeKnown;
                _session.Router.Placement = LoadPlacement(item);

                DiagLog.Write($"배치 적용 | {item.Name} | {DescribePlacement(_session.Router.EffectivePlacement)}{(_session.Router.Placement == null ? " (처음 위치)" : "")} | 상대 크기 {remoteWidth}×{remoteHeight}{(sizeKnown ? "" : " (짐작)")}");

                _session.Start();

                _connectedItem = item;
                item.IsConnected = true;

                HintText.Text = CrossHint(_session.Router.EffectivePlacement.Side) + " " +
                    "넘어가 있는 동안에는 이 PC 의 키보드·마우스가 동작하지 않습니다.";
            }
            catch (Exception ex)
            {
                item.StatusText = item.IpAddress + " · 오류";
                ShowHint("오류: " + ex.Message, 8);
                Disconnect();
            }
        }

        // ── 끊긴 줄 다시 잇기 ────────────────────────────────
        //
        // 조종은 그대로 두고 줄만 다시 잇는다.
        // 조종 자체를 끊어버리면 사용자가 처음부터 다시 해야 한다.
        private async Task ReconnectAsync()
        {
            if (_peer == null || _session == null || _lastAuth == null)
                return;

            _reconnecting = true;

            try
            {
                ShowHint("연결이 끊겼습니다. 다시 잇는 중...", 3);
                DiagLog.Write($"줄 끊김 → 다시 잇기 시도 | {_peer?.IpAddress}");

                // 조금씩 다르게 기다렸다 건다.
                //
                // 양쪽이 동시에 걸면 줄이 또 죽는다.
                // (아래 ConnectTo 의 긴 주석 참고 — 실험에서 20번 중 20번 죽었다)
                // 기다리는 시간을 매번 다르게 하면 한쪽이 먼저 붙고,
                // 나머지 한쪽은 아래 IsTcpConnected 검사에서 그냥 그 줄을 쓴다.
                await Task.Delay(Random.Shared.Next(0, 700));

                if (_peer == null || _session == null)
                    return;

                // 그사이 상대가 나에게 걸어왔으면 그 줄을 쓴다.
                if (!_peer.IsTcpConnected)
                {
                    if (!await _peer.ConnectAsync())
                        return;     // 2초 뒤 Tick 이 다시 부른다
                }

                // 줄만 이어서는 안 된다. 상대는 코드(또는 열쇠)로 확인한 뒤에야
                // 나를 "조종 중인 상대" 로 인정한다.
                PairAuth? auth = _lastAuth;

                if (auth == null)
                    return;

                await SendHelloAsync();

                int result = auth.IsToken
                    ? await RequestTokenPairAsync(auth.Value)
                    : await RequestPairAsync((int)auth.Value);

                // 답이 없으면 포기하지 않는다. 2초 뒤 Tick 이 다시 부른다.
                // (예전에는 이것도 "코드가 바뀌었다" 로 처리해서
                //  잠깐 늦게 답했을 뿐인데 조종이 끊겼다)
                if (result == PairNoAnswer)
                    return;

                if (result != PairOk)
                {
                    // 자동으로는 더 붙을 수 없다. 조종을 멈추고 사용자에게 넘긴다.
                    Disconnect();

                    // 열쇠가 거절됐으면 그 열쇠는 버린다. 다음 [연결] 에서 코드를 묻게 된다.
                    if (result == PairBadToken && _peerItem != null)
                        _store?.SetTokenOut(_peerItem.DeviceId, null);

                    ShowHint(result switch
                    {
                        // 그사이 상대가 이 PC 를 반대로 조종하기 시작했다.
                        PairBusy => "상대 PC 가 지금 다른 쪽을 조종하고 있어 다시 연결하지 못했습니다.",

                        // 상대가 이 PC 를 저장된 기기에서 지웠다.
                        PairBadToken => "상대 PC 가 이 PC 를 저장된 기기에서 지웠습니다. " +
                                        "[연결] 을 다시 눌러 코드를 입력하세요.",

                        // 상대가 프로그램을 다시 켜면 코드가 새로 뽑힌다.
                        _ => "상대 PC 의 연결 코드가 바뀌었습니다. " +
                             "[연결] 을 다시 눌러 새 코드를 입력하세요."
                    }, 10);
                    return;
                }

                // 연결 상태 판정을 처음부터 다시 시작한다.
                // 안 하면 끊겨 있던 동안 쌓인 실패 기록 때문에
                // 한동안 "끊김" 으로 남아서 커서가 안 넘어간다.
                _session?.Monitor.OnConnected();

                ShowHint("다시 연결됐습니다.", 3);
                DiagLog.Write("다시 잇기 성공");
            }
            catch (Exception ex)
            {
                ShowHint("다시 잇기 실패: " + ex.Message, 5);
            }
            finally
            {
                _reconnecting = false;
            }
        }

        // 코드를 보내고 답을 기다린다.
        //
        // 돌려주는 값: PairOk / PairWrongCode / PairBusy / PairNoAnswer
        private Task<int> RequestPairAsync(int code) =>
            RequestPairCoreAsync(peer => peer.SendAsync(new InputMessage
            {
                // PeerConnection 이 종류를 보고 알아서 TCP 로 보낸다.
                Type = MessageType.PairRequest,
                Value1 = code
            }));

        // 저장된 기기 열쇠를 보내고 답을 기다린다.
        //
        // 돌려주는 값: PairOk / PairBusy / PairBadToken / PairNoAnswer
        private Task<int> RequestTokenPairAsync(long token)
        {
            (int high, int low) = PairToken.SplitLong(token);

            // 새 종류(14)라 TCP 로 바로 보낸다. (SendPairMessageAsync 설명 참고)
            return RequestPairCoreAsync(peer => peer.Tcp.SendAsync(new InputMessage
            {
                Type = MessageType.PairTokenRequest,
                Value1 = high,
                Value2 = low
            }));
        }

        // 요청 하나를 보내고 PairResult 를 기다린다. (코드·열쇠 공통)
        private async Task<int> RequestPairCoreAsync(Func<PeerConnection, Task> send)
        {
            if (_peer == null)
                return PairNoAnswer;

            _pairWaiter = new TaskCompletionSource<int>();

            try
            {
                await send(_peer);
            }
            catch
            {
                _pairWaiter = null;
                return PairNoAnswer;
            }

            // 3초 안에 답이 안 오면 "답 없음" 으로 본다.
            //
            // Task.WhenAny = "둘 중 먼저 끝나는 쪽을 기다린다".
            //   답이 먼저 오면 그 답, 시간이 먼저 지나면 시간 초과.
            Task finished = await Task.WhenAny(
                _pairWaiter.Task,
                Task.Delay(3000));

            int result = finished == _pairWaiter.Task
                ? _pairWaiter.Task.Result
                : PairNoAnswer;

            _pairWaiter = null;

            return result;
        }


        // 조종만 멈춘다. 대기 상태는 유지해서 상대가 걸어올 수 있게 둔다.
        //
        // notifyPeer: 상대에게 "그만 조종할게" 를 보낼지.
        //   내가 끊을 때는 보낸다. 상대가 끊어서 따라 끊을 때는 안 보낸다.
        private void Disconnect(bool notifyPeer = true)
        {
            bool wasControlling = _session != null;

            if (wasControlling)
                DiagLog.Write($"조종 멈춤 | 상대에게 알림 {(notifyPeer ? "보냄" : "안 보냄(상대가 먼저 끊음)")}");

            // KvmSession.Stop() 이 삼키기를 풀고 눌린 키를 정리한다.
            _session?.Stop();
            _session = null;

            // 일부러 끊었으니 자동으로 다시 붙으면 안 된다.
            _lastAuth = null;

            // 상대에게 알린다.
            //
            // TCP 줄은 끊지 않는다. 줄을 끊으면 상대가 "사고로 끊겼다" 고 보고
            // 자동으로 다시 붙어버린다. 그리고 상대가 나를 조종하는 줄이기도 하다.
            if (wasControlling && notifyPeer)
            {
                _ = SendUnpairAsync();

                // 한 방향이라 보통은 이미 false 다.
                // 양쪽이 거의 동시에 연결돼서 둘 다 조종 중이 된 틈이 있었다면,
                // 상대도 이 신호를 받고 멈추므로 여기서 같이 정리한다.
                // 안 지우면 내 [연결] 버튼이 잠긴 채로 남는다.
                _incomingPaired = false;
            }

            if (_connectedItem != null)
            {
                _connectedItem.IsConnected = false;
                _connectedItem.StatusText = _connectedItem.IpAddress;
                _connectedItem = null;
            }

            HintText.Text = "연결할 기기의 [연결] 을 누르세요.";
        }

        // 조종당하는 쪽에서 끊는다.
        //
        // 조종하는 쪽의 Disconnect 와 같은 신호(Unpair)를 보낸다.
        // 상대는 Unpair 를 받으면 조종을 멈추고, 자동으로 다시 붙지도 않는다.
        // (OnPeerMessage 의 Unpair 처리 → Disconnect(notifyPeer: false) → _lastAuth = null)
        //
        // 신호가 늦게 도착해도 괜찮다. 여기서 _incomingPaired 를 먼저 내리므로
        // 그사이 들어오는 입력은 OnPeerMessage 에서 버려진다.
        private void DisconnectIncoming()
        {
            DiagLog.Write($"조종당하는 쪽에서 끊음 | {_peerItem?.Name}");

            // 1) 입력 받기를 바로 멈춘다.
            _incomingPaired = false;

            // 2) 상대가 눌러놓은 키·마우스 버튼이 있으면 떼준다.
            //    안 하면 Shift 등이 눌린 채로 남을 수 있다.
            _receiver?.ReleaseAll();

            // 3) "최근 2초 안에 입력을 받았다" 기록도 지운다.
            //    안 지우면 끊은 뒤 2초 동안 버튼이 잠겨 있다. (IsBeingControlled)
            _lastInputAt = DateTime.MinValue;

            // 4) 상대에게 알린다. TCP 줄은 끊지 않는다. (Disconnect 와 같은 이유)
            _ = SendUnpairAsync();

            if (_peerItem != null)
                _peerItem.IsControllingMe = false;

            ShowHint("연결을 끊었습니다.", 4);
        }

        private async Task SendUnpairAsync()
        {
            try
            {
                if (_peer != null)
                {
                    // PeerConnection 이 종류를 보고 알아서 TCP 로 보낸다.
                    await _peer.SendAsync(new InputMessage
                    {
                        Type = MessageType.Unpair
                    });
                }
            }
            catch
            {
                // 못 보내도 괜찮다. 상대는 줄이 끊기면 알아서 정리한다.
            }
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

            // 다른 기기와 대기 상태를 새로 만들 것이므로, 앞 상대의 화면 크기는 잊는다.
            _peerScreenWidth = 0;
            _peerScreenHeight = 0;
        }


        // ── 종료 ──────────────────────────────────────────────

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            // [X] 를 눌렀는데 "닫으면 트레이로 숨기기" 가 켜져 있으면 끄지 않고 숨긴다.
            // 트레이 메뉴 [종료] 로 끄는 중(_exiting)이면 그대로 끈다.
            if (!_exiting && CloseToTrayBox.IsChecked == true)
            {
                e.Cancel = true;
                Hide();
                DiagLog.Write("창 숨김 | 트레이로");
                return;
            }

            Cleanup();
        }

        // 프로그램을 끝낼 때 정리한다. 여러 번 불려도 한 번만 한다.
        //
        // 반드시 해야 한다. 안 하면 후킹이 걸린 채로 프로세스가 남을 수 있고,
        // 트레이 아이콘이 마우스를 올릴 때까지 남아 있다.
        private bool _cleanedUp;

        private void Cleanup()
        {
            if (_cleanedUp)
                return;

            _cleanedUp = true;

            _timer.Stop();
            TearDownPeer();
            _discovery?.Stop();
            _tray.Dispose();
        }

        // ── 트레이 ────────────────────────────────────────────

        private readonly TrayIcon _tray;

        // 트레이 메뉴 [종료] 로 끄는 중인가. (이때는 [X] 와 달리 트레이로 숨기지 않는다)
        private bool _exiting;

        // 트레이 아이콘 왼쪽 클릭 → 숨긴 창을 다시 띄운다.
        private void ShowFromTray()
        {
            Show();

            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;

            // 다른 창 뒤에 숨어 있으면 앞으로 가져온다.
            Activate();
        }

        // 프로그램을 끝낸다. (트레이 메뉴 [종료], 또는 창이 완전히 닫혔을 때)
        //
        // 숨긴 채로 시작해서 창이 한 번도 안 뜬 경우에도 확실히 끝나도록
        // 창 닫기에 기대지 않고 정리 후 바로 Shutdown 한다.
        public void ExitApp()
        {
            // Shutdown 이 창을 닫으면 Closed 에서 또 불린다. 두 번 하지 않는다.
            if (_exiting)
                return;

            _exiting = true;
            Cleanup();
            System.Windows.Application.Current.Shutdown();
        }


        // ── 설정 (자동 실행·트레이·마지막 연결 기기) ───────────
        //
        // 어디에 저장하나
        //   · Windows 시작 시 자동 실행 → 레지스트리 Run (AutoStart.cs). DB 에 따로 적지 않는다.
        //   · 나머지                   → DB 의 app_setting 표 (이름 → 값)

        private static class SettingKeys
        {
            public const string StartHidden = "start_hidden";   // "1" 이면 자동 실행 때 트레이에 숨긴 채로 시작
            public const string CloseToTray = "close_to_tray";  // "1" 이면 [X] 를 눌러도 끄지 않고 트레이로 숨김
            public const string LastTarget = "last_target";     // 마지막으로 내가 조종한 기기 ID. 켜면 이 기기에 자동 연결
            public const string RunAsAdmin = "run_as_admin";    // "1" 이면 켤 때 관리자 권한으로 실행 (App.xaml.cs 도 읽는다)
            public const string AutoStartTask = "autostart_task";       // "1" 이면 자동 실행을 작업 스케줄러로 등록해 둠
            public const string AutoStartTaskPath = "autostart_task_path"; // 그때 등록한 실행 파일 경로 (폴더를 옮겼는지 확인용)
        }

        // App.xaml.cs 가 넣어준다. 켤 때 관리자 권한 확인 창에서 [아니요] 를 눌렀으면 true.
        public bool ElevationDeclined { get; set; }

        // 자동 실행 때 트레이에 숨긴 채로 시작할지. (App.xaml.cs 가 읽는다)
        public bool StartHiddenEnabled => StartHiddenBox.IsChecked == true;

        private void LoadSettings()
        {
            // 자동 실행은 두 가지 방식 중 하나로 켜져 있다.
            //   일반 권한   → 레지스트리 Run      (AutoStart.IsEnabled 가 직접 확인)
            //   관리자 권한 → 작업 스케줄러        (등록했다고 DB 에 적어둔 것으로 판단)
            bool autoStartRun = AutoStart.IsEnabled();
            bool autoStartTask = ReadSetting(SettingKeys.AutoStartTask) == "1";
            bool autoStart = autoStartRun || autoStartTask;

            // 프로그램 폴더를 옮겼으면 자동 실행 경로도 지금 위치로 고친다.
            if (autoStartRun)
                AutoStart.RefreshPathIfEnabled();

            if (autoStartTask)
                RefreshTaskPathIfNeeded();

            AutoStartBox.IsChecked = autoStart;
            StartHiddenBox.IsChecked = ReadSetting(SettingKeys.StartHidden) == "1";
            StartHiddenBox.IsEnabled = autoStart;
            CloseToTrayBox.IsChecked = ReadSetting(SettingKeys.CloseToTray) == "1";
            RunAsAdminBox.IsChecked = ReadSetting(SettingKeys.RunAsAdmin) == "1";

            UpdateAdminState();

            if (ElevationDeclined)
                ShowHint("관리자 권한 확인 창에서 [아니요] 를 눌러 일반 권한으로 실행 중입니다.", 8);

            // 마지막으로 조종한 기기가 있으면, 검색에 잡히는 대로 자동 연결한다. (TryAutoConnect)
            if (Guid.TryParse(ReadSetting(SettingKeys.LastTarget), out Guid target))
            {
                _autoTarget = target;
                _autoConnectPending = true;
                DiagLog.Write($"자동 연결 대기 | 마지막으로 조종한 기기 {target}");
            }

            DiagLog.Write($"설정 | 자동 실행 {autoStart}({(autoStartTask ? "작업 스케줄러" : "레지스트리")}) · 숨긴 채 시작 {StartHiddenBox.IsChecked} · " +
                          $"닫으면 트레이 {CloseToTrayBox.IsChecked} · 관리자로 실행 {RunAsAdminBox.IsChecked} · 지금 관리자 {Elevation.IsElevated}");
        }

        // 지금 권한을 화면에 보여주고, 이미 관리자면 [관리자 권한으로 다시 시작] 을 잠근다.
        private void UpdateAdminState()
        {
            bool elevated = Elevation.IsElevated;

            AdminStateText.Text = elevated ? "지금: 관리자 권한으로 실행 중" : "지금: 일반 권한으로 실행 중";
            RestartAdminButton.IsEnabled = !elevated;
        }

        // 작업 스케줄러에 등록한 경로가 지금 실행 파일과 다르면 다시 등록한다.
        //
        // 관리자 권한으로 실행 중일 때만 한다. (그래야 확인 창 없이 조용히 된다)
        // 일반 권한이면 다음에 관리자 권한으로 켰을 때 고쳐진다.
        private async void RefreshTaskPathIfNeeded()
        {
            string exe = Environment.ProcessPath ?? "";

            if (!Elevation.IsElevated ||
                string.Equals(ReadSetting(SettingKeys.AutoStartTaskPath), exe, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            string? error = await Task.Run(() => AutoStart.RegisterTask(out _));

            if (error == null)
            {
                WriteSetting(SettingKeys.AutoStartTaskPath, exe);
                DiagLog.Write($"자동 실행 경로 고침 (작업 스케줄러) | {exe}");
            }
        }

        // 자동 실행을 원하는 상태로 맞춘다. (켜기/끄기 × 일반/관리자)
        //
        // 레지스트리와 작업 스케줄러 둘 다 켜져 있으면 로그인할 때 두 번 실행된다.
        // 그래서 항상 둘 중 하나만 남긴다.
        //
        // 작업 스케줄러 등록·삭제는 관리자 권한이 필요해서 확인 창이 뜨고 몇 초 걸린다.
        // 그동안 창이 멈추지 않게 화면 스레드 밖에서 한다. DB 는 끝난 뒤 화면 스레드에서 적는다.
        //
        // 성공하면 null, 실패하면 이유.
        private async Task<string?> ApplyAutoStartAsync(bool enable, bool asAdmin)
        {
            bool taskRegistered = ReadSetting(SettingKeys.AutoStartTask) == "1";

            SetSettingsEnabled(false);

            try
            {
                if (!enable)
                {
                    string? runError = AutoStart.Set(false);

                    if (runError != null)
                        return runError;

                    if (taskRegistered)
                    {
                        string? taskError = await Task.Run(() => AutoStart.UnregisterTask(out _));

                        if (taskError != null)
                            return "작업 스케줄러에서 지우지 못했습니다: " + taskError;

                        WriteSetting(SettingKeys.AutoStartTask, null);
                    }

                    return null;
                }

                if (asAdmin)
                {
                    // 관리자 권한 → 작업 스케줄러에 넣고, 레지스트리 쪽은 지운다.
                    string? taskError = await Task.Run(() => AutoStart.RegisterTask(out _));

                    if (taskError != null)
                        return "작업 스케줄러에 등록하지 못했습니다: " + taskError;

                    WriteSetting(SettingKeys.AutoStartTask, "1");
                    WriteSetting(SettingKeys.AutoStartTaskPath, Environment.ProcessPath ?? "");

                    return AutoStart.Set(false);
                }

                // 일반 권한 → 작업 스케줄러 쪽을 먼저 지우고(실패하면 그대로 둔다), 레지스트리에 넣는다.
                if (taskRegistered)
                {
                    string? taskError = await Task.Run(() => AutoStart.UnregisterTask(out _));

                    if (taskError != null)
                        return "작업 스케줄러에서 지우지 못했습니다: " + taskError;

                    WriteSetting(SettingKeys.AutoStartTask, null);
                }

                return AutoStart.Set(true);
            }
            finally
            {
                SetSettingsEnabled(true);
            }
        }

        // 자동 실행을 바꾸는 동안 설정 체크박스를 잠근다. (겹쳐 누르지 못하게)
        private void SetSettingsEnabled(bool enabled)
        {
            AutoStartBox.IsEnabled = enabled;
            RunAsAdminBox.IsEnabled = enabled;
            StartHiddenBox.IsEnabled = enabled && AutoStartBox.IsChecked == true;
        }

        private string? ReadSetting(string key)
        {
            try
            {
                return _store?.GetSetting(key);
            }
            catch (Exception ex)
            {
                DiagLog.Write($"설정 읽기 실패 | {key} | {ex.Message}");
                return null;
            }
        }

        private void WriteSetting(string key, string? value)
        {
            if (_store == null)
            {
                ShowHint("저장소를 열지 못해서 설정을 저장할 수 없습니다.", 5);
                return;
            }

            try
            {
                _store.SetSetting(key, value);
            }
            catch (Exception ex)
            {
                DiagLog.Write($"설정 저장 실패 | {key} | {ex.Message}");
                ShowHint("설정을 저장하지 못했습니다: " + ex.Message, 5);
            }
        }

        // 체크박스는 Click 으로 받는다. (Checked 는 코드에서 값을 넣을 때도 불려서 저장이 되풀이된다)

        private async void AutoStartBox_Click(object sender, RoutedEventArgs e)
        {
            bool enable = AutoStartBox.IsChecked == true;
            bool asAdmin = RunAsAdminBox.IsChecked == true;

            if (enable && asAdmin)
                ShowHint("관리자 권한 자동 실행을 등록합니다. Windows 확인 창에서 [예] 를 눌러주세요.", 10);

            string? error = await ApplyAutoStartAsync(enable, asAdmin);

            if (error != null)
            {
                // 못 바꿨으면 체크도 원래대로 돌린다. (화면과 실제가 달라지지 않게)
                AutoStartBox.IsChecked = !enable;
                ShowHint("자동 실행 설정을 바꾸지 못했습니다: " + error, 8);
            }
            else
            {
                ShowHint(enable ? "Windows 시작 시 자동으로 실행됩니다." : "자동 실행을 껐습니다.", 4);
            }

            // 자동 실행이 꺼져 있으면 "숨긴 채로 시작" 은 의미가 없어서 잠근다.
            StartHiddenBox.IsEnabled = AutoStartBox.IsChecked == true;

            DiagLog.Write($"설정 | 자동 실행 {AutoStartBox.IsChecked} (관리자 {asAdmin}) | {error ?? "성공"}");
        }

        // [관리자 권한으로 실행] 체크
        //
        // 켜면: 다음부터 켤 때 관리자 권한으로 실행한다. (App.xaml.cs 가 확인 창을 띄워 다시 실행)
        //       자동 실행도 켜져 있으면 작업 스케줄러로 옮긴다. (로그인할 때 확인 창 없이 관리자로 켜지게)
        // 끄면: 반대로 되돌린다.
        private async void RunAsAdminBox_Click(object sender, RoutedEventArgs e)
        {
            bool asAdmin = RunAsAdminBox.IsChecked == true;

            if (AutoStartBox.IsChecked == true)
            {
                ShowHint("자동 실행 방식을 바꿉니다. Windows 확인 창에서 [예] 를 눌러주세요.", 10);

                string? error = await ApplyAutoStartAsync(true, asAdmin);

                if (error != null)
                {
                    // 자동 실행 방식을 못 바꿨으면 이 설정도 되돌린다. (둘이 어긋나지 않게)
                    RunAsAdminBox.IsChecked = !asAdmin;
                    ShowHint("설정을 바꾸지 못했습니다: " + error, 8);
                    DiagLog.Write($"설정 | 관리자로 실행 {asAdmin} 실패 | {error}");
                    return;
                }
            }

            WriteSetting(SettingKeys.RunAsAdmin, asAdmin ? "1" : "0");
            DiagLog.Write($"설정 | 관리자로 실행 {asAdmin}");

            ShowHint(asAdmin && !Elevation.IsElevated
                ? "다음에 켤 때부터 관리자 권한으로 실행됩니다. 지금 바로 바꾸려면 [관리자 권한으로 다시 시작] 을 누르세요."
                : asAdmin
                    ? "관리자 권한으로 실행하도록 저장했습니다."
                    : "다음에 켤 때부터 일반 권한으로 실행됩니다.", 8);
        }

        // [관리자 권한으로 다시 시작]
        //
        // 관리자 권한으로 새로 띄우고 지금 프로그램은 끝낸다.
        // 새 프로그램은 지금 프로그램이 끝날 때까지 기다렸다가 시작한다. (포트가 겹치지 않게)
        // 지금 연결은 끊긴다. 마지막으로 조종하던 기기면 새 프로그램이 다시 자동 연결한다.
        private void RestartAdminButton_Click(object sender, RoutedEventArgs e)
        {
            string args = $"{Elevation.WaitPidArgument} {Environment.ProcessId}";

            DiagLog.Write("관리자 권한으로 다시 시작 요청");

            if (Elevation.StartSelfElevated(args, out bool cancelled, out string error))
            {
                ExitApp();
                return;
            }

            ShowHint(cancelled
                ? "관리자 권한 확인 창에서 [아니요] 를 눌러 다시 시작하지 않았습니다."
                : "관리자 권한으로 다시 시작하지 못했습니다: " + error, 6);
        }

        private void StartHiddenBox_Click(object sender, RoutedEventArgs e)
        {
            WriteSetting(SettingKeys.StartHidden, StartHiddenBox.IsChecked == true ? "1" : "0");
        }

        private void CloseToTrayBox_Click(object sender, RoutedEventArgs e)
        {
            WriteSetting(SettingKeys.CloseToTray, CloseToTrayBox.IsChecked == true ? "1" : "0");
        }


        // ── 켜자마자 마지막 기기에 자동 연결 ───────────────────
        //
        // 마지막으로 내가 "조종한" 기기를 기억해 두었다가, 다음에 켰을 때
        // 그 기기가 검색에 잡히면 코드 없이(저장된 기기 열쇠로) 자동으로 연결한다.
        //
        // 조종당하던 쪽은 따로 할 일이 없다. 조종하던 쪽이 자동으로 걸어오면
        // 열쇠를 확인하고 받아준다. 그래서 두 PC 가 어느 순서로 켜지든 같은 방향으로 다시 이어진다.
        //
        // 그래서 "마지막 기기" 는 조종을 시작할 때 적고, 남이 나를 조종하기 시작하면 지운다.
        // (안 지우면 예전에 내가 조종했던 기기와, 지금 나를 조종하던 기기가
        //  켜자마자 서로에게 동시에 걸어서 둘 다 거절된다)
        //
        // 이번 실행에서 사용자가 [연결]·[연결 끊기] 를 직접 누르면 자동 연결은 그만둔다.

        private Guid? _autoTarget;
        private bool _autoConnectPending;
        private bool _autoConnecting;
        private int _autoTries;
        private DateTime _autoNextTry = DateTime.MinValue;

        // 자동 연결을 몇 번까지 해 볼지. 상대가 켜져 있는데도 안 되면(다른 기기와 연결 중 등) 그만둔다.
        private const int AutoConnectMaxTries = 10;

        // Tick 에서 0.3초마다 부른다. 조건이 맞을 때만 실제로 연결을 건다.
        private void TryAutoConnect()
        {
            if (!_autoConnectPending || _autoConnecting || DateTime.Now < _autoNextTry)
                return;

            // 이미 무언가와 연결돼 있거나, 사용자가 코드 창을 띄워 둔 동안은 하지 않는다.
            if (_session != null || IsBeingControlled() || _reconnecting || _pairDialog != null)
                return;

            DeviceItem? item = _devices.FirstOrDefault(d =>
                d.DeviceId == _autoTarget && d.IsOnline && d.IsSaved && !d.IsLocked);

            if (item == null)
                return;     // 아직 상대가 안 켜졌거나 검색 전이다. 잡힐 때까지 기다린다.

            // 열쇠가 없으면 코드를 물어야 하는데, 자동 연결은 창을 띄우지 않는다.
            if (GetTokenOut(item) == null)
            {
                _autoConnectPending = false;
                DiagLog.Write($"자동 연결 안 함 | {item.Name} | 저장된 기기 열쇠 없음 (코드로 한 번 연결해야 함)");
                return;
            }

            _autoConnecting = true;
            _autoTries++;
            _autoNextTry = DateTime.Now.AddSeconds(10);

            DiagLog.Write($"자동 연결 시도 {_autoTries}/{AutoConnectMaxTries} | {item.Name}");
            ShowHint($"마지막으로 연결한 {item.Name} 에 자동으로 연결하는 중...", 4);

            _ = AutoConnectAsync(item);
        }

        private async Task AutoConnectAsync(DeviceItem item)
        {
            try
            {
                await ConnectTo(item, interactive: false);
            }
            finally
            {
                _autoConnecting = false;

                if (_session != null && _connectedItem == item)
                {
                    _autoConnectPending = false;
                    DiagLog.Write($"자동 연결 성공 | {item.Name}");
                }
                else if (_autoTries >= AutoConnectMaxTries)
                {
                    _autoConnectPending = false;
                    DiagLog.Write($"자동 연결 그만둠 | {item.Name} | {AutoConnectMaxTries}번 실패");
                }
            }
        }

        // 사용자가 직접 연결·끊기를 했으면 자동 연결은 그만둔다.
        private void CancelAutoConnect(string why)
        {
            if (!_autoConnectPending)
                return;

            _autoConnectPending = false;
            DiagLog.Write($"자동 연결 취소 | {why}");
        }

        // ── 방화벽 ────────────────────────────────────────────
        //
        //  [방화벽 허용] 버튼은 "규칙 없음" 이나 "차단" 일 때만 누를 수 있다.
        //  이미 허용돼 있으면 버튼을 잠근다. (눌러도 할 일이 없으므로)
        //  확인하지 못했을 때(Unknown)도 잠근다. 원인을 모르는데 규칙을 건드리지 않는다.

        // 확인이 겹쳐 돌지 않게 한다. (1분 주기 확인과 버튼 뒤 확인이 동시에 도는 경우)
        private bool _firewallChecking;

        // [방화벽 허용] 을 눌러서 설정하는 중인가. 이 동안에는 버튼을 다시 열지 않는다.
        private bool _firewallFixing;

        private async Task CheckFirewallAsync()
        {
            // 설정하는 중에는 1분 확인을 건너뛴다. (설정이 끝나면 버튼 쪽에서 다시 확인한다)
            if (_firewallChecking || _firewallFixing)
                return;

            _firewallChecking = true;

            try
            {
                string detail = "";

                // 방화벽 규칙 읽기는 느릴 수 있어서 화면 스레드 밖에서 한다.
                // (화면 스레드에서 하면 그동안 창이 멈춘다)
                FirewallStatus status = await Task.Run(() => FirewallHelper.Check(out detail));

                DiagLog.Write("방화벽 확인 | " + detail);

                // 확인하는 사이에 [방화벽 허용] 을 눌렀으면, 설정 중 문구를 덮어쓰지 않는다.
                if (_firewallFixing)
                    return;

                FirewallText.Text = status switch
                {
                    FirewallStatus.Allowed => "방화벽: 허용됨",
                    FirewallStatus.Missing => "방화벽: 허용 규칙 없음 → 다른 PC 가 이 PC 를 못 찾을 수 있습니다",
                    FirewallStatus.Blocked => "방화벽: 차단됨 → 다른 PC 가 이 PC 를 못 찾습니다",
                    _                      => "방화벽: 확인하지 못했습니다",
                };

                // 규칙이 없거나 막혀 있을 때만 버튼을 누를 수 있다.
                FirewallButton.IsEnabled =
                    status == FirewallStatus.Missing || status == FirewallStatus.Blocked;
            }
            finally
            {
                _firewallChecking = false;
            }
        }

        private async void FirewallButton_Click(object sender, RoutedEventArgs e)
        {
            // 두 번 누르지 못하게 먼저 잠근다.
            _firewallFixing = true;
            FirewallButton.IsEnabled = false;
            FirewallText.Text = "방화벽: 설정 중... Windows 확인 창에서 [예] 를 눌러주세요";

            bool cancelled = false;
            string error = "";

            // 관리자 권한 창(Windows 확인 창)이 떠 있는 동안 기다리므로 화면 스레드 밖에서 한다.
            bool ok = await Task.Run(() => FirewallHelper.Fix(out cancelled, out error));

            DiagLog.Write($"방화벽 허용 시도 | {(ok ? "완료" : cancelled ? "사용자가 취소" : "실패: " + error)}");

            if (cancelled)
                ShowHint("방화벽 설정을 취소했습니다. 다시 하려면 [방화벽 허용] 을 누르세요.", 6);
            else if (!ok)
                ShowHint("방화벽 설정 실패: " + error, 8);

            _firewallFixing = false;

            // 실제로 열렸는지는 다시 읽어서 확인한다. (여기서 버튼 상태도 다시 정해진다)
            // 1분 확인이 막 돌고 있으면 건너뛰어지므로, 끝날 때까지 기다렸다가 확인한다.
            while (_firewallChecking)
                await Task.Delay(100);

            await CheckFirewallAsync();
        }

        // 안내 문구를 몇 초간 붙잡아둔다.
        private void ShowHint(string text, int seconds = 4)
        {
            HintText.Text = text;
            _hintHoldUntil = DateTime.Now.AddSeconds(seconds);
        }

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);
    }


    // ─────────────────────────────────────────────────────────────
    //  진단 기록 (원인 찾기용)
    //
    //  검색·연결에서 무슨 일이 있었는지 시간순으로 텍스트 파일에 남긴다.
    //
    //  왜 필요한가:
    //    "같은 네트워크인데 오프라인", "가끔만 연결됨" 같은 문제는
    //    화면만 봐서는 어디서 막혔는지 알 수 없다.
    //    VS 출력 창에는 우리 코드의 기록이 안 남는다. (예외 이름만 찍힌다)
    //
    //  위치: 실행 파일 옆 (bin\Debug\net10.0-windows\kvm-log.txt)
    //    bin 폴더는 git 에 안 올라가므로 저장소를 더럽히지 않는다.
    //
    //  크기: 1MB 가 넘으면 켤 때 kvm-log.old.txt 로 옮기고 새로 시작한다.
    //
    //  여러 스레드(화면, 네트워크)에서 동시에 불리므로 lock 으로 한 줄씩 쓴다.
    //  기록 실패는 무시한다. 기록 때문에 프로그램이 멈추면 안 된다.
    // ─────────────────────────────────────────────────────────────
    internal static class DiagLog
    {
        public static readonly string FilePath =
            Path.Combine(AppContext.BaseDirectory, "kvm-log.txt");

        private static readonly object _lock = new object();

        public static void Start()
        {
            try
            {
                lock (_lock)
                {
                    if (File.Exists(FilePath) && new FileInfo(FilePath).Length > 1_000_000)
                    {
                        string old = Path.Combine(AppContext.BaseDirectory, "kvm-log.old.txt");
                        File.Copy(FilePath, old, overwrite: true);
                        File.Delete(FilePath);
                    }
                }
            }
            catch
            {
            }

            Write("");
            Write("════════ 프로그램 시작 ════════");
            Write($"PC 이름 {Environment.MachineName}");

            // 이 PC 의 네트워크 주소들. (어느 망에 붙어 있었는지 나중에 확인하려고)
            try
            {
                foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up)
                        continue;

                    foreach (var a in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                            Write($"내 주소 | {nic.Name} | {a.Address}/{a.PrefixLength}");
                    }
                }
            }
            catch (Exception ex)
            {
                Write("내 주소 확인 실패 | " + ex.Message);
            }
        }

        public static void Write(string text)
        {
            try
            {
                lock (_lock)
                {
                    File.AppendAllText(FilePath,
                        $"{DateTime.Now:HH:mm:ss.fff}  {text}{Environment.NewLine}");
                }
            }
            catch
            {
            }
        }
    }
}
