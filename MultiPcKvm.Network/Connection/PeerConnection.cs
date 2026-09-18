using MultiPcKvm.Common;
using MultiPcKvm.Network.Configuration;
using MultiPcKvm.Network.Transport;
using System;
using System.Threading.Tasks;

namespace MultiPcKvm.Network.Connection
{
    /// <summary>
    /// 상대 PC 한 대와의 연결을 관리한다.
    ///
    /// TCP:
    /// - KeyDown
    /// - KeyUp
    /// - MouseButton
    ///
    /// UDP:
    /// - MouseMove
    ///
    /// MouseMoveDelta:
    /// - 로컬 InputRouter 전용
    /// - 네트워크로 보내지 않는다.
    /// </summary>
    public class PeerConnection
    {
        private readonly NetworkConfig _config;


        // =========================================================
        // 상대 PC 정보
        // =========================================================

        public Guid DeviceId { get; }

        public string ComputerName { get; }

        public string IpAddress { get; }


        // =========================================================
        // Transport
        // =========================================================

        public TcpTransport Tcp { get; }

        public UdpTransport Udp { get; }


        // =========================================================
        // 연결 상태
        // =========================================================

        public bool IsTcpConnected =>
            Tcp.IsConnected;

        public bool IsUdpReady =>
            Udp.IsConnected;

        /// <summary>
        /// TCP와 UDP가 모두 준비된 상태.
        /// </summary>
        public bool IsConnected =>
            IsTcpConnected &&
            IsUdpReady;


        // =========================================================
        // 수신 이벤트
        // =========================================================

        public event Action<InputMessage>? MessageReceived;


        // =========================================================
        // 생성자
        // =========================================================

        public PeerConnection(
            NetworkConfig config,
            Guid deviceId,
            string computerName,
            string ipAddress)
        {
            _config =
                config
                ?? throw new ArgumentNullException(
                    nameof(config));

            DeviceId = deviceId;
            ComputerName = computerName;
            IpAddress = ipAddress;

            // 실제 프로그램에서는 기본 UDP Port 사용
            Tcp =
                new TcpTransport(_config);

            Udp =
                new UdpTransport(_config);


            // TCP / UDP에서 받은 메시지를
            // PeerConnection 하나의 이벤트로 통합
            Tcp.MessageReceived +=
                OnMessageReceived;

            Udp.MessageReceived +=
                OnMessageReceived;


            // UDP 상대 Endpoint를 미리 설정
            Udp.SetRemoteEndpoint(
                IpAddress,
                _config.UdpPort);
        }


        // =========================================================
        // 수신 대기 시작
        // =========================================================

        /// <summary>
        /// TCP와 UDP의 수신 대기를 시작한다.
        ///
        /// 양쪽 PC 모두 실행하는 것을 권장한다.
        /// </summary>
        public void StartListening()
        {
            Tcp.StartListening(
                _config.TcpPort);

            Udp.StartListening(
                _config.UdpPort);
        }


        // =========================================================
        // 상대 PC 연결
        // =========================================================

        /// <summary>
        /// TCP 연결을 만들고
        /// UDP의 상대 Endpoint를 설정한다.
        /// </summary>
        public async Task<bool> ConnectAsync()
        {
            // -----------------------------------------------------
            // TCP
            // -----------------------------------------------------

            bool tcpConnected =
                await Tcp.ConnectAsync(
                    IpAddress,
                    _config.TcpPort);

            if (!tcpConnected)
            {
                return false;
            }


            // -----------------------------------------------------
            // UDP
            // -----------------------------------------------------

            bool udpReady =
                await Udp.ConnectAsync(
                    IpAddress,
                    _config.UdpPort);

            if (!udpReady)
            {
                Tcp.Disconnect();

                return false;
            }

            return true;
        }


        // =========================================================
        // 메시지 전송
        // =========================================================

        /// <summary>
        /// 메시지 종류에 따라
        /// TCP 또는 UDP를 자동 선택한다.
        ///
        /// MouseMoveDelta는 여기서 차단한다.
        /// </summary>
        public async Task SendAsync(
            InputMessage message)
        {
            switch (message.Type)
            {
                // -------------------------------------------------
                // UDP
                // 절대 좌표 마우스 이동만 전송
                // -------------------------------------------------

                case MessageType.MouseMove:

                    await Udp.SendAsync(
                        message);

                    break;


                // -------------------------------------------------
                // TCP
                // -------------------------------------------------

                case MessageType.MouseButton:

                case MessageType.KeyDown:

                case MessageType.KeyUp:

                    await Tcp.SendAsync(
                        message);

                    break;


                // -------------------------------------------------
                // 로컬 전용
                // -------------------------------------------------

                case MessageType.MouseMoveDelta:

                    throw new InvalidOperationException(
                        "MouseMoveDelta는 로컬 전용 메시지입니다. " +
                        "PeerConnection을 통해 전송할 수 없습니다.");


                default:

                    throw new ArgumentOutOfRangeException(
                        nameof(message.Type),
                        message.Type,
                        "지원하지 않는 메시지 타입입니다.");
            }
        }


        // =========================================================
        // 수신 이벤트
        // =========================================================

        private void OnMessageReceived(
            InputMessage message)
        {
            MessageReceived?.Invoke(
                message);
        }


        // =========================================================
        // 현재 연결 종료
        // =========================================================

        /// <summary>
        /// TCP/UDP의 상대방 연결만 종료한다.
        ///
        /// Listen은 유지한다.
        /// </summary>
        public void Disconnect()
        {
            Tcp.Disconnect();

            // UDP는 Endpoint만 해제
            // 소켓/ReceiveLoop는 유지
            Udp.Disconnect();
        }


        // =========================================================
        // Listen 종료
        // =========================================================

        /// <summary>
        /// TCP와 UDP의 수신 대기를 완전히 종료한다.
        /// </summary>
        public void StopListening()
        {
            Tcp.StopListening();

            Udp.StopListening();
        }
    }
}