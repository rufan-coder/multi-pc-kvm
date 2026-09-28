using MultiPcKvm.Common;
using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MultiPcKvm.Network.Discovery
{
    // 같은 LAN에 있는 MultiPcKvm 프로그램을 검색한다.
    //
    // 현재는 UDP Broadcast 방식으로 구현한다.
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
        public async Task DiscoverAsync()
        {
            UdpClient? client = _udpClient;

            if (client == null)
                return;

            string message =
                $"DISCOVER|{_deviceId}|{Environment.MachineName}|{_tcpPort}";

            byte[] data =
                Encoding.UTF8.GetBytes(message);

            IPEndPoint broadcastEndpoint =
                new IPEndPoint(
                    IPAddress.Broadcast,
                    Constants.DiscoveryPort);

            try
            {
                await client.SendAsync(
                    data,
                    data.Length,
                    broadcastEndpoint);

                _lastDiscoverFailed = false;

                Console.WriteLine(
                    "LAN PC 검색 요청 전송");
            }
            catch (ObjectDisposedException)
            {
                // Stop() 도중 호출된 경우
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"Discovery 전송 실패: {ex.Message}");

                // 연속 실패는 처음 한 번만 알린다.
                if (!_lastDiscoverFailed)
                {
                    _lastDiscoverFailed = true;

                    RaiseError(
                        "LAN 검색 요청 전송 실패",
                        ex);
                }
            }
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