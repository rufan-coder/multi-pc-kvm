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
    /// - MouseMoveDelta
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
        // 상태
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
        // 이벤트
        // =========================================================

        /// <summary>
        /// TCP 또는 UDP에서 메시지를 받으면 발생한다.
        /// </summary>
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

            Tcp =
                new TcpTransport(_config);

            Udp =
                new UdpTransport(_config);


            // -----------------------------------------------------
            // TCP / UDP 메시지를 하나로 합친다.
            // -----------------------------------------------------

            Tcp.MessageReceived +=
                OnMessageReceived;

            Udp.MessageReceived +=
                OnMessageReceived;


            // -----------------------------------------------------
            // UDP 상대 PC를 미리 지정한다.
            //
            // 이렇게 하면 이 PC가 TCP 서버 역할만 하고 있어도
            // 상대방의 UDP 메시지를 받을 준비가 된다.
            // -----------------------------------------------------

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
        /// 두 PC 모두 프로그램 시작 시 호출하는 것을 권장한다.
        /// </summary>
        public void StartListening()
        {
            Tcp.StartListening(
                _config.TcpPort);

            Udp.StartListening(
                _config.UdpPort);
        }


        // =========================================================
        // 상대 PC에 연결
        // =========================================================

        /// <summary>
        /// 상대 PC에 TCP 연결을 시도하고
        /// UDP 상대 Endpoint를 준비한다.
        ///
        /// 일반적으로:
        /// - 양쪽 PC → StartListening()
        /// - 연결을 시작하는 PC → ConnectAsync()
        ///
        /// 로 사용한다.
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
        /// TCP 또는 UDP를 자동으로 선택한다.
        /// </summary>
        public async Task SendAsync(
            InputMessage message)
        {
            switch (message.Type)
            {
                // ---------------------------------------------
                // UDP
                // 실시간 마우스 이동
                // ---------------------------------------------

                case MessageType.MouseMove:

                case MessageType.MouseMoveDelta:

                    await Udp.SendAsync(
                        message);

                    break;


                // ---------------------------------------------
                // TCP
                // 상태가 중요한 입력
                // ---------------------------------------------

                case MessageType.MouseButton:

                case MessageType.KeyDown:

                case MessageType.KeyUp:

                    await Tcp.SendAsync(
                        message);

                    break;


                default:

                    throw new ArgumentOutOfRangeException(
                        nameof(message.Type),
                        message.Type,
                        "지원하지 않는 메시지 타입입니다.");
            }
        }


        // =========================================================
        // 메시지 수신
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
        /// 현재 TCP/UDP 연결만 종료한다.
        /// TCP 서버 Listen은 유지한다.
        /// </summary>
        public void Disconnect()
        {
            Tcp.Disconnect();
            Udp.Disconnect();
        }


        // =========================================================
        // Listen 종료
        // =========================================================

        /// <summary>
        /// TCP/UDP의 수신 대기를 종료한다.
        /// </summary>
        public void StopListening()
        {
            Tcp.StopListening();
            Udp.Disconnect();
        }
    }
}