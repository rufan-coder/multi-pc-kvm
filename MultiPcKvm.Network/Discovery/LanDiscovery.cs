using MultiPcKvm.Common;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MultiPcKvm.Network.Discovery
{
    // 같은 LAN에 있는 MultiPcKvm 프로그램을 검색한다.
    //
    // 현재는 UDP 방식으로 구현한다.
    //   1) Broadcast (255.255.255.255)
    //   2) 어댑터마다 그 망의 Broadcast (예: 192.168.0.255, 169.254.255.255)
    //      → 랜선 직결(169.254.x.x)처럼 와이파이와 동시에 켜진 망 대응
    //   3) 같은 망 IP 전부에 직접 전송 (Unicast Sweep)
    //      → 학교/회사 와이파이처럼 공유기가 Broadcast 를 막는 환경 대응
    //
    // 나중에 필요하면 이 부분을 mDNS 방식으로 교체할 수 있다.
    public class LanDiscovery
    {
        // 수신 오류가 연속으로 이 횟수 이상 나면 조금 길게 쉰다.
        private const int MaxConsecutiveReceiveErrors = 5;

        // 이 PC를 구분하기 위한 고정 ID
        //
        // DeviceIdentity 가 %AppData%\MultiPcKvm\device-id.txt 에
        // 저장해 두고 매번 같은 값을 돌려준다.
        private readonly Guid _deviceId;

        // UDP 통신 객체
        private UdpClient? _udpClient;

        // 검색 대기 취소용
        private CancellationTokenSource? _cts;

        // 프로그램이 사용하는 TCP 포트
        private int _tcpPort;

        // 검색 요청 전송이 직전에 실패했는지
        // (같은 오류를 3초마다 계속 알리지 않기 위해 사용)
        private bool _lastDiscoverFailed;

        // 검색된 PC가 발견될 때 발생
        public event Action<DiscoveredPc>? PcDiscovered;

        /// <summary>
        /// 검색 도중 오류가 났을 때 발생한다.
        ///
        /// 인자: (어디서 난 오류인지 설명, 원래 예외)
        ///
        /// 주의:
        ///   네트워크 스레드에서 발생한다.
        ///   WPF 화면을 바꿀 때는 Dispatcher 로 넘겨야 한다.
        ///
        /// ※ StartAsync 자체의 실패는 이벤트가 아니라 예외로 던진다.
        /// </summary>
        public event Action<string, Exception>? ErrorOccurred;

        /// <summary>
        /// 이 PC의 고정 DeviceId
        /// </summary>
        public Guid DeviceId =>
            _deviceId;

        /// <summary>
        /// 검색이 동작 중인지 (소켓이 열려 있는지)
        /// </summary>
        public bool IsRunning =>
            _udpClient != null;


        // ---------------------------------------------------------
        // 생성자
        // ---------------------------------------------------------
        public LanDiscovery()
        {
            _deviceId = DeviceIdentity.DeviceId;
        }


        // ---------------------------------------------------------
        // Discovery 시작
        // ---------------------------------------------------------

        /// <summary>
        /// LAN 검색을 시작한다.
        ///
        /// 실패하면 소켓을 정리한 뒤 예외를 그대로 던진다.
        /// (예: 45001 포트를 다른 프로그램이 사용 중, 방화벽 등)
        /// </summary>
        public async Task StartAsync(int tcpPort)
        {
            if (_udpClient != null)
                return;

            _tcpPort = tcpPort;
            _cts = new CancellationTokenSource();

            try
            {
                UdpClient client = new UdpClient();

                _udpClient = client;

                // 브로드캐스트 허용
                client.EnableBroadcast = true;

                // Windows 전용:
                // UDP Broadcast 후 상대 포트가 닫혀 있어도
                // SIO_UDP_CONNRESET 때문에 소켓이 망가지는 것을 방지
                if (OperatingSystem.IsWindows())
                {
                    client.Client.IOControl(
                        (IOControlCode)(-1744830452),
                        new byte[] { 0, 0, 0, 0 },
                        null);
                }

                // DiscoveryPort(45001)에서 수신
                client.Client.SetSocketOption(
                    SocketOptionLevel.Socket,
                    SocketOptionName.ReuseAddress,
                    true);

                client.Client.Bind(
                    new IPEndPoint(
                        IPAddress.Any,
                        Constants.DiscoveryPort));

                // 계속 검색 요청을 받는다.
                //
                // 소켓을 인자로 넘겨서
                // Stop() 이 _udpClient 를 null 로 바꿔도
                // 루프가 NullReferenceException 으로 죽지 않게 한다.
                _ = ListenLoopAsync(
                    client,
                    _cts.Token);

                // 프로그램 시작 시 다른 PC 검색
                await DiscoverAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"LAN Discovery 시작 실패: {ex.Message}");

                Stop();

                // 호출한 쪽(WPF)이 화면에 띄울 수 있도록 다시 던진다.
                throw;
            }
        }


        // ---------------------------------------------------------
        // LAN에 검색 요청 보내기
        // ---------------------------------------------------------
        /// <summary>
        /// 검색 요청(DISCOVER)을 보낸다.
        ///
        /// 1) 255.255.255.255 Broadcast
        /// 2) 켜져 있는 IPv4 어댑터마다 그 망의 Broadcast 주소로 전송
        ///    (내 IP | ~마스크. 예: 192.168.0.255, 169.254.255.255)
        /// 3) 켜져 있는 IPv4 어댑터마다, 같은 망의 IP 전부에 하나씩 직접 전송
        ///
        /// 받는 쪽은 보낸 사람 주소로 직접 RESPONSE 를 보내므로
        /// 어느 쪽으로 도착해도 검색된다.
        /// (같은 PC 가 두 번 응답할 수 있지만 DeviceId 가 같으므로 목록은 하나)
        /// </summary>
        public async Task DiscoverAsync()
        {
            UdpClient? client = _udpClient;

            if (client == null)
                return;

            string message =
                $"DISCOVER|{_deviceId}|{Environment.MachineName}|{_tcpPort}";

            byte[] data =
                Encoding.UTF8.GetBytes(message);


            // -----------------------------------------------------
            // 1) Broadcast
            //
            // 막는 공유기가 많지만, 되는 환경에서는 가장 빠르다.
            // 실패해도 아래 직접 전송은 계속한다.
            // -----------------------------------------------------

            Exception? broadcastError = null;

            try
            {
                await client.SendAsync(
                    data,
                    data.Length,
                    new IPEndPoint(
                        IPAddress.Broadcast,
                        Constants.DiscoveryPort));
            }
            catch (ObjectDisposedException)
            {
                // Stop() 도중 호출된 경우
                return;
            }
            catch (Exception ex)
            {
                broadcastError = ex;

                Console.WriteLine(
                    $"Discovery Broadcast 실패: {ex.Message}");
            }


            // -----------------------------------------------------
            // 어댑터 정보는 한 번만 읽어서 2), 3) 에 같이 쓴다.
            // -----------------------------------------------------

            LocalNetworks networks;

            try
            {
                networks = GetLocalNetworks();
            }
            catch (Exception ex)
            {
                // 어댑터 정보를 못 읽으면 2), 3) 만 건너뛴다.
                Console.WriteLine(
                    $"네트워크 어댑터 조회 실패: {ex.Message}");

                networks = new LocalNetworks();
            }

            Exception? lastSendError = null;


            // -----------------------------------------------------
            // 2) 어댑터마다 그 망의 Broadcast 주소로 전송
            //
            // 255.255.255.255 는 Windows 가 어댑터 하나(보통 우선순위가
            // 높은 와이파이)로만 내보낸다. 그래서 랜선 직결(169.254.x.x)처럼
            // 와이파이와 동시에 켜진 망에는 도착하지 않는다.
            //
            // 169.254.255.255 처럼 그 망의 주소로 보내면
            // Windows 가 주소에 맞는 어댑터로 내보낸다.
            // -----------------------------------------------------

            List<IPAddress> subnetBroadcasts =
                GetSubnetBroadcasts(networks);

            int subnetSent =
                await SendToAllAsync(
                    client,
                    data,
                    subnetBroadcasts,
                    ex => lastSendError = ex);

            if (subnetSent < 0)
                return;     // Stop() 도중


            // -----------------------------------------------------
            // 3) 같은 망 IP 전부에 직접 전송
            // -----------------------------------------------------

            List<IPAddress> targets =
                GetUnicastTargets(networks);

            int sent =
                await SendToAllAsync(
                    client,
                    data,
                    targets,
                    ex => lastSendError = ex);

            if (sent < 0)
                return;     // Stop() 도중

            Console.WriteLine(
                $"LAN PC 검색 요청 전송 " +
                $"(Broadcast {(broadcastError == null ? "성공" : "실패")}, " +
                $"망별 Broadcast {subnetSent}/{subnetBroadcasts.Count}, " +
                $"직접 {sent}/{targets.Count})");


            // -----------------------------------------------------
            // 3) 결과 판단
            //
            // 한 곳이라도 보냈으면 성공으로 본다.
            // 전부 실패했을 때만 오류를 알린다. (연속 실패는 처음 한 번만)
            // -----------------------------------------------------

            bool anySent =
                broadcastError == null ||
                subnetSent > 0 ||
                sent > 0;

            if (anySent)
            {
                _lastDiscoverFailed = false;
                return;
            }

            if (!_lastDiscoverFailed)
            {
                _lastDiscoverFailed = true;

                RaiseError(
                    "LAN 검색 요청 전송 실패",
                    lastSendError
                    ?? broadcastError
                    ?? new InvalidOperationException(
                        "검색 요청을 보낼 네트워크가 없습니다."));
            }
        }


        // ---------------------------------------------------------
        // 주소 목록에 하나씩 전송
        //
        // 반환: 보낸 개수. Stop() 도중이면 -1.
        // 주소 하나 실패는 흔하다 (예: 경로 없음).
        // 하나씩 알리지 않고 마지막 오류만 onError 로 넘긴다.
        // ---------------------------------------------------------
        private static async Task<int> SendToAllAsync(
            UdpClient client,
            byte[] data,
            List<IPAddress> addresses,
            Action<Exception> onError)
        {
            int sent = 0;

            foreach (IPAddress address in addresses)
            {
                try
                {
                    await client.SendAsync(
                        data,
                        data.Length,
                        new IPEndPoint(
                            address,
                            Constants.DiscoveryPort));

                    sent++;
                }
                catch (ObjectDisposedException)
                {
                    return -1;
                }
                catch (Exception ex)
                {
                    onError(ex);
                }
            }

            return sent;
        }


        // ---------------------------------------------------------
        // 내 PC 의 IPv4 망 목록
        // ---------------------------------------------------------

        // 한 어댑터에서 직접 훑는 범위의 최대 크기 (/24 = 254개)
        private const int MinSweepPrefixLength = 24;

        /// <summary>
        /// 켜져 있는 IPv4 어댑터의 (내 IP, prefix 길이) 목록과
        /// 내 IP 전체.
        /// </summary>
        private sealed class LocalNetworks
        {
            // 내 IP 들 (모든 어댑터)
            public HashSet<uint> MyAddresses { get; } =
                new HashSet<uint>();

            // (내 IP, prefix 길이). 169.254.x.x 도 포함, 127.x 는 제외
            public List<(uint Address, int PrefixLength)> Networks { get; } =
                new List<(uint, int)>();
        }

        private static LocalNetworks GetLocalNetworks()
        {
            LocalNetworks result =
                new LocalNetworks();

            foreach (NetworkInterface nic in
                     NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;

                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                IPInterfaceProperties properties;

                try
                {
                    properties = nic.GetIPProperties();
                }
                catch (NetworkInformationException)
                {
                    continue;
                }

                foreach (UnicastIPAddressInformation info in
                         properties.UnicastAddresses)
                {
                    if (info.Address.AddressFamily !=
                        AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    uint address =
                        ToUInt32(info.Address);

                    result.MyAddresses.Add(address);

                    if (IsLoopback(address))
                        continue;

                    result.Networks.Add(
                        (address, GetPrefixLength(info)));
                }
            }

            return result;
        }


        // ---------------------------------------------------------
        // 망별 Broadcast 주소 목록
        // ---------------------------------------------------------

        /// <summary>
        /// 어댑터마다 (내 IP | ~마스크) 를 만든다.
        ///
        /// 예: 192.168.0.12/24   → 192.168.0.255
        ///     169.254.37.5/16   → 169.254.255.255  (랜선 직결)
        ///
        /// 여기서는 마스크를 /24 로 줄이지 않는다.
        /// Broadcast 는 한 번만 보내면 되므로 망이 넓어도 괜찮고,
        /// 줄이면 169.254 망에서 상대에게 도착하지 않는다.
        /// </summary>
        private static List<IPAddress> GetSubnetBroadcasts(
            LocalNetworks local)
        {
            HashSet<uint> seen =
                new HashSet<uint>();

            List<IPAddress> result =
                new List<IPAddress>();

            foreach ((uint address, int prefixLength) in local.Networks)
            {
                // /31, /32 는 Broadcast 주소가 없다.
                if (prefixLength < 1 || prefixLength > 30)
                    continue;

                uint mask =
                    uint.MaxValue << (32 - prefixLength);

                uint broadcast =
                    address | ~mask;

                // 255.255.255.255 는 1) 에서 이미 보냈다.
                if (broadcast == uint.MaxValue)
                    continue;

                if (seen.Add(broadcast))
                {
                    result.Add(
                        FromUInt32(broadcast));
                }
            }

            return result;
        }


        // ---------------------------------------------------------
        // 직접 전송할 IP 목록 계산
        // ---------------------------------------------------------

        /// <summary>
        /// 켜져 있는 IPv4 어댑터마다 (내 IP + 서브넷 마스크)로
        /// 같은 망의 호스트 IP 목록을 만든다.
        ///
        /// - 내 IP, 127.x, 169.254.x 제외
        ///   (169.254 는 /16 이라 /24 로 줄이면 상대의 세 번째 자리를
        ///    거의 맞히지 못한다 → 망별 Broadcast 로 찾는다)
        /// - 마스크가 /24 보다 넓으면 (예: 255.255.0.0)
        ///   내 IP 기준 /24 만 사용 (65,000개씩 보내지 않도록)
        /// - 망이 두 개(예: 와이파이 + 핫스팟)면 양쪽 모두 포함
        /// </summary>
        private static List<IPAddress> GetUnicastTargets(
            LocalNetworks local)
        {
            // 망마다 호스트 IP 나열 (중복 제거)
            HashSet<uint> seen =
                new HashSet<uint>();

            List<IPAddress> targets =
                new List<IPAddress>();

            foreach ((uint address, int prefixLength) in local.Networks)
            {
                // 169.254.x.x 망은 직접 탐색하지 않는다.
                if (IsExcluded(address))
                    continue;

                // /31, /32 는 같은 망에 다른 PC 가 없다.
                if (prefixLength > 30)
                    continue;

                // /24 보다 넓으면 /24 로 줄인다.
                int effectivePrefix =
                    Math.Max(
                        prefixLength,
                        MinSweepPrefixLength);

                uint mask =
                    uint.MaxValue << (32 - effectivePrefix);

                uint network =
                    address & mask;

                uint broadcast =
                    network | ~mask;

                // network 주소와 broadcast 주소는 제외
                for (uint host = network + 1; host < broadcast; host++)
                {
                    if (local.MyAddresses.Contains(host))
                        continue;

                    if (IsExcluded(host))
                        continue;

                    if (!seen.Add(host))
                        continue;

                    targets.Add(
                        FromUInt32(host));
                }
            }

            return targets;
        }


        // 어댑터의 prefix 길이 (/24 등)
        //
        // PrefixLength 를 못 읽는 환경이면 IPv4Mask 로 계산하고,
        // 그것도 없으면 /24 로 본다.
        private static int GetPrefixLength(
            UnicastIPAddressInformation info)
        {
            try
            {
                int prefixLength = info.PrefixLength;

                if (prefixLength > 0 &&
                    prefixLength <= 32)
                {
                    return prefixLength;
                }
            }
            catch (PlatformNotSupportedException)
            {
            }

            IPAddress? mask = info.IPv4Mask;

            if (mask == null ||
                mask.Equals(IPAddress.Any))
            {
                return MinSweepPrefixLength;
            }

            uint maskValue =
                ToUInt32(mask);

            return System.Numerics.BitOperations.PopCount(
                maskValue);
        }


        // 127.x.x.x (Loopback)
        private static bool IsLoopback(
            uint address)
        {
            return (byte)(address >> 24) == 127;
        }


        // 127.x.x.x (Loopback), 169.254.x.x (APIPA, DHCP 실패) 제외
        private static bool IsExcluded(
            uint address)
        {
            byte first = (byte)(address >> 24);
            byte second = (byte)(address >> 16);

            if (first == 127)
                return true;

            if (first == 169 && second == 254)
                return true;

            return false;
        }


        // IPAddress ↔ uint (네트워크 순서, 192.168.0.1 → 0xC0A80001)
        private static uint ToUInt32(
            IPAddress address)
        {
            byte[] bytes =
                address.GetAddressBytes();

            return
                ((uint)bytes[0] << 24) |
                ((uint)bytes[1] << 16) |
                ((uint)bytes[2] << 8) |
                (uint)bytes[3];
        }

        private static IPAddress FromUInt32(
            uint value)
        {
            return new IPAddress(
                new[]
                {
                    (byte)(value >> 24),
                    (byte)(value >> 16),
                    (byte)(value >> 8),
                    (byte)value
                });
        }


        // ---------------------------------------------------------
        // Discovery 메시지 수신
        //
        // 패킷 하나 단위로 try/catch 한다.
        // → 오류가 나도 그 패킷만 버리고 루프는 계속 돈다.
        //
        // 루프가 끝나는 경우는 Stop() 했을 때뿐이다.
        // ---------------------------------------------------------
        private async Task ListenLoopAsync(
            UdpClient client,
            CancellationToken cancellationToken)
        {
            int consecutiveErrors = 0;

            while (!cancellationToken.IsCancellationRequested)
            {
                UdpReceiveResult result;


                // -------------------------------------------------
                // 1) 수신
                // -------------------------------------------------

                try
                {
                    result =
                        await client.ReceiveAsync(
                            cancellationToken);

                    consecutiveErrors = 0;
                }
                catch (OperationCanceledException)
                {
                    // Stop() → 정상 종료
                    break;
                }
                catch (ObjectDisposedException)
                {
                    // Stop() 에서 소켓을 닫음 → 정상 종료
                    break;
                }
                catch (Exception ex)
                {
                    if (cancellationToken.IsCancellationRequested)
                        break;

                    consecutiveErrors++;

                    Console.WriteLine(
                        $"Discovery 수신 오류: {ex.Message}");

                    // 같은 오류가 연속으로 나면 처음 한 번만 알린다.
                    if (consecutiveErrors == 1)
                    {
                        RaiseError(
                            "LAN 검색 수신 오류",
                            ex);
                    }

                    // 바로 다시 시도하면 CPU 를 잡아먹는 바쁜 루프가 된다.
                    // 연속 오류가 많으면 조금 더 길게 쉰다.
                    int delayMs =
                        consecutiveErrors >= MaxConsecutiveReceiveErrors
                            ? 1000
                            : 50;

                    try
                    {
                        await Task.Delay(
                            delayMs,
                            cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    continue;
                }


                // -------------------------------------------------
                // 2) 패킷 하나 처리
                // -------------------------------------------------

                try
                {
                    await HandlePacketAsync(
                        client,
                        result);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // 이 패킷만 버리고 계속 받는다.
                    Console.WriteLine(
                        $"Discovery 패킷 처리 오류: {ex.Message}");

                    RaiseError(
                        "LAN 검색 패킷 처리 오류",
                        ex);
                }
            }
        }


        // ---------------------------------------------------------
        // 받은 패킷 하나 처리
        // ---------------------------------------------------------
        private async Task HandlePacketAsync(
            UdpClient client,
            UdpReceiveResult result)
        {
            string message =
                Encoding.UTF8.GetString(
                    result.Buffer);

            string[] parts =
                message.Split('|');

            if (parts.Length < 1)
                return;


            // 다른 PC가 검색 요청을 보냈을 때
            if (parts[0] == "DISCOVER")
            {
                await HandleDiscoveryRequestAsync(
                    client,
                    parts,
                    result.RemoteEndPoint);
            }


            // 다른 PC가 검색 응답을 보냈을 때
            else if (parts[0] == "RESPONSE")
            {
                HandleDiscoveryResponse(
                    parts,
                    result.RemoteEndPoint);
            }
        }


        // ---------------------------------------------------------
        // 검색 요청을 받으면 응답한다.
        // ---------------------------------------------------------
        private async Task HandleDiscoveryRequestAsync(
            UdpClient client,
            string[] parts,
            IPEndPoint remoteEndPoint)
        {
            if (parts.Length < 4)
                return;

            string senderId = parts[1];


            // 내가 보낸 검색 요청이라면 무시
            if (senderId == _deviceId.ToString())
                return;


            string response =
                $"RESPONSE|{_deviceId}|{Environment.MachineName}|{_tcpPort}";

            byte[] data =
                Encoding.UTF8.GetBytes(response);

            // 전송 실패는 HandlePacketAsync 바깥의
            // 패킷 단위 try/catch 에서 처리한다.
            await client.SendAsync(
                data,
                data.Length,
                remoteEndPoint);
        }


        // ---------------------------------------------------------
        // 다른 PC의 응답 처리
        // ---------------------------------------------------------
        private void HandleDiscoveryResponse(
            string[] parts,
            IPEndPoint remoteEndPoint)
        {
            if (parts.Length < 4)
                return;

            string deviceIdText = parts[1];
            string computerName = parts[2];
            string portText = parts[3];


            // 혹시 내 응답이면 무시
            if (deviceIdText == _deviceId.ToString())
                return;


            if (!Guid.TryParse(
                    deviceIdText,
                    out Guid deviceId))
            {
                return;
            }


            if (!int.TryParse(
                    portText,
                    out int tcpPort))
            {
                return;
            }


            DiscoveredPc pc = new DiscoveredPc
            {
                DeviceId = deviceId,
                ComputerName = computerName,
                IpAddress = remoteEndPoint.Address.ToString(),
                TcpPort = tcpPort
            };


            Console.WriteLine(
                $"PC 발견: {pc.ComputerName} " +
                $"({pc.IpAddress}:{pc.TcpPort})");


            PcDiscovered?.Invoke(pc);
        }


        // ---------------------------------------------------------
        // 오류 알림
        //
        // 구독한 쪽 코드에서 예외가 나도
        // 수신 루프가 죽지 않도록 감싼다.
        // ---------------------------------------------------------
        private void RaiseError(
            string context,
            Exception exception)
        {
            try
            {
                ErrorOccurred?.Invoke(
                    context,
                    exception);
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"Discovery 오류 이벤트 처리 실패: {ex.Message}");
            }
        }


        // ---------------------------------------------------------
        // Discovery 종료
        // ---------------------------------------------------------
        public void Stop()
        {
            try
            {
                _cts?.Cancel();

                _udpClient?.Close();

                _udpClient?.Dispose();
            }
            catch
            {
                // 종료 과정의 예외는 무시
            }
            finally
            {
                _udpClient = null;

                _cts?.Dispose();
                _cts = null;
            }
        }
    }


    // 검색된 PC의 정보를 담는 클래스
    public class DiscoveredPc
    {
        public Guid DeviceId { get; set; }

        public string ComputerName { get; set; } =
            string.Empty;

        public string IpAddress { get; set; } =
            string.Empty;

        public int TcpPort { get; set; }
    }
}