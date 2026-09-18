using MultiPcKvm.Common;
using System;
using System.Collections.Generic;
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
        // 이 PC를 구분하기 위한 ID
        private readonly Guid _deviceId = Guid.NewGuid();

        // UDP 통신 객체
        private UdpClient? _udpClient;

        // 검색 대기 취소용
        private CancellationTokenSource? _cts;

        // 프로그램이 사용하는 TCP 포트
        private int _tcpPort;

        // 검색된 PC가 발견될 때 발생
        public event Action<DiscoveredPc>? PcDiscovered;

        // ---------------------------------------------------------
        // Discovery 시작
        // ---------------------------------------------------------
        public async Task StartAsync(int tcpPort)
        {
            if (_udpClient != null)
                return;

            _tcpPort = tcpPort;
            _cts = new CancellationTokenSource();

            try
            {
                _udpClient = new UdpClient();

                _udpClient.EnableBroadcast = true;

                // Windows 전용:
                // UDP Broadcast 후 상대 포트가 닫혀 있어도
                // SIO_UDP_CONNRESET 때문에 소켓이 망가지는 것을 방지
                _udpClient.Client.IOControl(
                    (IOControlCode)(-1744830452),
                    new byte[] { 0, 0, 0, 0 },
                    null);

                // 브로드캐스트 허용
                _udpClient.EnableBroadcast = true;

                // DiscoveryPort(45001)에서 수신
                _udpClient.Client.SetSocketOption(
                    SocketOptionLevel.Socket,
                    SocketOptionName.ReuseAddress,
                    true);

                _udpClient.Client.Bind(
                    new IPEndPoint(
                        IPAddress.Any,
                        Constants.DiscoveryPort));

                // 계속 검색 요청을 받는다.
                _ = ListenLoopAsync(_cts.Token);

                // 프로그램 시작 시 다른 PC 검색
                await DiscoverAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"LAN Discovery 시작 실패: {ex.Message}");

                Stop();
            }
        }

        // ---------------------------------------------------------
        // LAN에 검색 요청 보내기
        // ---------------------------------------------------------
        public async Task DiscoverAsync()
        {
            if (_udpClient == null)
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
                await _udpClient.SendAsync(
                    data,
                    data.Length,
                    broadcastEndpoint);

                Console.WriteLine(
                    "LAN PC 검색 요청 전송");
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"Discovery 전송 실패: {ex.Message}");
            }
        }

        // ---------------------------------------------------------
        // Discovery 메시지 수신
        // ---------------------------------------------------------
        private async Task ListenLoopAsync(
            CancellationToken cancellationToken)
        {
            if (_udpClient == null)
                return;

            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    UdpReceiveResult result =
                        await _udpClient.ReceiveAsync();

                    string message =
                        Encoding.UTF8.GetString(
                            result.Buffer);

                    string[] parts =
                        message.Split('|');

                    if (parts.Length < 1)
                        continue;

                    // 다른 PC가 검색 요청을 보냈을 때
                    if (parts[0] == "DISCOVER")
                    {
                        await HandleDiscoveryRequestAsync(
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
            }
            catch (ObjectDisposedException)
            {
                // Discovery 종료 시 정상적으로 발생
            }
            catch (SocketException)
            {
                // 소켓 종료 시 발생 가능
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"Discovery 수신 오류: {ex.Message}");
            }
        }

        // ---------------------------------------------------------
        // 검색 요청을 받으면 응답한다.
        // ---------------------------------------------------------
        private async Task HandleDiscoveryRequestAsync(
            string[] parts,
            IPEndPoint remoteEndPoint)
        {
            if (_udpClient == null)
                return;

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

            try
            {
                await _udpClient.SendAsync(
                    data,
                    data.Length,
                    remoteEndPoint);
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"Discovery 응답 실패: {ex.Message}");
            }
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

        public string ComputerName { get; set; } = string.Empty;

        public string IpAddress { get; set; } = string.Empty;

        public int TcpPort { get; set; }
    }
}
