using MultiPcKvm.Common;
using MultiPcKvm.Network.Configuration;
using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace MultiPcKvm.Network.Transport
{
    /// <summary>
    /// ITransport의 UDP 구현체.
    ///
    /// 현재 프로젝트에서는 실시간 마우스 이동용으로 사용한다.
    ///
    /// UDP 허용 메시지:
    /// - MouseMove
    /// - MouseMoveDelta
    ///
    /// KeyDown / KeyUp / MouseButton은 TCP를 사용한다.
    /// </summary>
    public class UdpTransport : ITransport
    {
        private readonly NetworkConfig _config;

        // UDP 소켓
        private UdpClient? _udpClient;

        // 수신 루프 취소
        private CancellationTokenSource? _receiveCts;

        // ReceiveLoop 중복 실행 방지
        private bool _receiveLoopStarted;

        // 허용된 상대 PC
        private IPEndPoint? _remoteEndPoint;

        // 상대 PC가 설정되었는지
        private bool _hasRemoteEndPoint;

        // 송신 순서 번호
        private uint _sendSequence;

        // 마지막 수신 Sequence
        private uint _lastReceivedSequence;

        // Sequence를 한 번이라도 받은 적이 있는지
        private bool _hasReceivedSequence;

        // 송신 동시 실행 방지
        private readonly SemaphoreSlim _sendLock =
            new SemaphoreSlim(1, 1);


        // =========================================================
        // UDP Packet 구조
        //
        // [0~1]   Magic       2 byte
        // [2]     Version     1 byte
        // [3~6]   Sequence    4 byte
        // [7~15]  InputMessage 9 byte
        //
        // 총 16 byte
        // =========================================================

        private const ushort PacketMagic = 0x4D50;

        private const byte PacketVersion = 1;

        private const int PacketHeaderSize = 7;

        private const int PacketSize =
            PacketHeaderSize + InputMessage.Size;


        public event Action<InputMessage>? MessageReceived;


        /// <summary>
        /// UDP는 TCP와 달리 실제 연결 상태를
        /// 직접 확인할 수 없다.
        ///
        /// 여기서는:
        /// UDP Socket 존재
        /// +
        /// 상대 Endpoint 설정
        ///
        /// 을 준비 상태로 본다.
        /// </summary>
        public bool IsConnected =>
            _udpClient != null &&
            _hasRemoteEndPoint;


        // =========================================================
        // 생성자
        // =========================================================

        public UdpTransport()
            : this(new NetworkConfig())
        {
        }


        public UdpTransport(NetworkConfig config)
        {
            _config = config
                ?? throw new ArgumentNullException(nameof(config));
        }


        // =========================================================
        // UDP 수신 시작
        // =========================================================

        public void StartListening(int port)
        {
            try
            {
                EnsureSocket(port);

                Console.WriteLine(
                    $"UDP Listen 시작: {port}");
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"UDP Listen 시작 실패: {ex.Message}");

                Disconnect();
            }
        }


        // =========================================================
        // 상대 Endpoint 설정
        // =========================================================

        /// <summary>
        /// 상대 PC의 UDP 주소를 지정한다.
        ///
        /// PeerConnection 생성 시 호출하여
        /// 상대 PC에서 먼저 UDP 데이터를 보내와도
        /// 받을 수 있도록 한다.
        /// </summary>
        public bool SetRemoteEndpoint(
            string ip,
            int port)
        {
            try
            {
                if (!IPAddress.TryParse(
                        ip,
                        out IPAddress? address))
                {
                    Console.WriteLine(
                        $"잘못된 UDP IP 주소: {ip}");

                    return false;
                }

                _remoteEndPoint =
                    new IPEndPoint(
                        address,
                        port);

                _hasRemoteEndPoint = true;

                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"UDP Endpoint 설정 실패: {ex.Message}");

                return false;
            }
        }


        // =========================================================
        // 상대 PC 설정
        // =========================================================

        public Task<bool> ConnectAsync(
            string ip,
            int port)
        {
            try
            {
                // 로컬 UDP 소켓 생성
                //
                // PeerConnection.StartListening()을 먼저 호출했다면
                // 기존 소켓을 그대로 사용한다.
                EnsureSocket(
                    _config.UdpPort);

                bool success =
                    SetRemoteEndpoint(
                        ip,
                        port);

                if (!success)
                    return Task.FromResult(false);

                Console.WriteLine(
                    $"UDP 대상 설정: {ip}:{port}");

                return Task.FromResult(true);
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"UDP 대상 설정 실패: {ex.Message}");

                return Task.FromResult(false);
            }
        }


        // =========================================================
        // UDP 소켓 생성
        // =========================================================

        private void EnsureSocket(
            int localPort)
        {
            if (_udpClient != null)
            {
                StartReceiveLoopIfNeeded();
                return;
            }

            _receiveCts =
                new CancellationTokenSource();

            // 지정한 로컬 포트에 Bind
            _udpClient =
                new UdpClient(localPort);

            ConfigureSocket();

            StartReceiveLoopIfNeeded();
        }


        // =========================================================
        // Windows UDP 설정
        // =========================================================

        private void ConfigureSocket()
        {
            if (_udpClient == null)
                return;

            if (OperatingSystem.IsWindows())
            {
                try
                {
                    // Windows에서 UDP 포트가 닫혀 있을 때
                    // WSAECONNRESET 때문에 수신 루프가
                    // 깨지는 문제를 방지한다.
                    _udpClient.Client.IOControl(
                        (IOControlCode)(-1744830452),
                        new byte[] { 0, 0, 0, 0 },
                        null);
                }
                catch (Exception ex)
                {
                    Console.WriteLine(
                        $"UDP Windows 설정 실패: {ex.Message}");
                }
            }
        }


        // =========================================================
        // ReceiveLoop 시작
        // =========================================================

        private void StartReceiveLoopIfNeeded()
        {
            if (_receiveLoopStarted)
                return;

            if (_udpClient == null ||
                _receiveCts == null)
            {
                return;
            }

            _receiveLoopStarted = true;

            _ = ReceiveLoopAsync(
                _receiveCts.Token);
        }


        // =========================================================
        // 메시지 전송
        // =========================================================

        public async Task SendAsync(
            InputMessage message)
        {
            if (_udpClient == null)
            {
                throw new InvalidOperationException(
                    "UDP 소켓이 생성되지 않았습니다.");
            }

            if (_remoteEndPoint == null ||
                !_hasRemoteEndPoint)
            {
                throw new InvalidOperationException(
                    "UDP 상대 PC가 설정되지 않았습니다.");
            }

            // UDP는 현재 마우스 이동만 담당
            if (message.Type != MessageType.MouseMove &&
                message.Type != MessageType.MouseMoveDelta)
            {
                throw new InvalidOperationException(
                    "UDP에서는 MouseMove 또는 " +
                    "MouseMoveDelta만 전송할 수 있습니다.");
            }

            byte[] packet =
                CreatePacket(message);

            await _sendLock.WaitAsync();

            try
            {
                await _udpClient.SendAsync(
                    packet,
                    packet.Length,
                    _remoteEndPoint);
            }
            finally
            {
                _sendLock.Release();
            }
        }


        // =========================================================
        // UDP Packet 생성
        // =========================================================

        private byte[] CreatePacket(
            InputMessage message)
        {
            byte[] packet =
                new byte[PacketSize];

            // Magic
            BinaryPrimitives.WriteUInt16LittleEndian(
                packet.AsSpan(0, 2),
                PacketMagic);

            // Version
            packet[2] =
                PacketVersion;

            // Sequence
            BinaryPrimitives.WriteUInt32LittleEndian(
                packet.AsSpan(3, 4),
                _sendSequence);

            // InputMessage
            byte[] messageBytes =
                message.ToBytes();

            Buffer.BlockCopy(
                messageBytes,
                0,
                packet,
                PacketHeaderSize,
                InputMessage.Size);

            _sendSequence++;

            return packet;
        }


        // =========================================================
        // 메시지 수신
        // =========================================================

        private async Task ReceiveLoopAsync(
            CancellationToken cancellationToken)
        {
            if (_udpClient == null)
                return;

            try
            {
                while (
                    !cancellationToken.IsCancellationRequested)
                {
                    UdpReceiveResult result =
                        await _udpClient.ReceiveAsync(
                            cancellationToken);

                    // 아직 상대 PC가 설정되지 않았다면
                    // 임의 UDP 패킷은 받지 않는다.
                    if (!_hasRemoteEndPoint ||
                        _remoteEndPoint == null)
                    {
                        continue;
                    }

                    // 지정된 상대 PC가 아닌 경우 무시
                    if (!IsExpectedRemote(
                            result.RemoteEndPoint))
                    {
                        Console.WriteLine(
                            $"허용되지 않은 UDP 패킷 무시: " +
                            $"{result.RemoteEndPoint}");

                        continue;
                    }

                    if (!TryParsePacket(
                            result.Buffer,
                            out uint sequence,
                            out InputMessage message))
                    {
                        Console.WriteLine(
                            "잘못된 UDP 패킷 무시");

                        continue;
                    }

                    // Sequence 검사
                    if (!ValidateSequence(sequence))
                    {
                        continue;
                    }

                    try
                    {
                        MessageReceived?.Invoke(message);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(
                            $"UDP 메시지 처리 오류: {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 정상 종료
            }
            catch (ObjectDisposedException)
            {
                // 종료 과정에서 발생 가능
            }
            catch (SocketException ex)
            {
                Console.WriteLine(
                    $"UDP 소켓 오류: {ex.Message}");
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"UDP 수신 오류: {ex.Message}");
            }
            finally
            {
                _receiveLoopStarted = false;
            }
        }


        // =========================================================
        // 상대 PC 확인
        // =========================================================

        private bool IsExpectedRemote(
            IPEndPoint endpoint)
        {
            if (_remoteEndPoint == null)
                return false;

            return endpoint.Address.Equals(
                       _remoteEndPoint.Address)
                   &&
                   endpoint.Port ==
                       _remoteEndPoint.Port;
        }


        // =========================================================
        // UDP Packet 검증
        // =========================================================

        private bool TryParsePacket(
            byte[] data,
            out uint sequence,
            out InputMessage message)
        {
            sequence = 0;
            message = default;

            // 전체 크기 검사
            if (data.Length != PacketSize)
                return false;

            // Magic 검사
            ushort magic =
                BinaryPrimitives.ReadUInt16LittleEndian(
                    data.AsSpan(0, 2));

            if (magic != PacketMagic)
                return false;

            // Version 검사
            if (data[2] != PacketVersion)
                return false;

            // Sequence
            sequence =
                BinaryPrimitives.ReadUInt32LittleEndian(
                    data.AsSpan(3, 4));

            // InputMessage 추출
            byte[] messageBytes =
                new byte[InputMessage.Size];

            Buffer.BlockCopy(
                data,
                PacketHeaderSize,
                messageBytes,
                0,
                InputMessage.Size);

            // MessageType 검사
            byte rawType =
                messageBytes[0];

            if (!Enum.IsDefined(
                    typeof(MessageType),
                    rawType))
            {
                return false;
            }

            try
            {
                message =
                    InputMessage.FromBytes(
                        messageBytes);
            }
            catch
            {
                return false;
            }

            // UDP는 마우스 이동만 허용
            if (message.Type != MessageType.MouseMove &&
                message.Type != MessageType.MouseMoveDelta)
            {
                return false;
            }

            return true;
        }


        // =========================================================
        // Sequence 검사
        // =========================================================

        private bool ValidateSequence(
            uint sequence)
        {
            // 첫 패킷
            if (!_hasReceivedSequence)
            {
                _hasReceivedSequence = true;
                _lastReceivedSequence = sequence;

                return true;
            }

            // 이전 패킷이거나 중복 패킷
            if (!IsSequenceNewer(
                    sequence,
                    _lastReceivedSequence))
            {
                Console.WriteLine(
                    $"오래된 UDP 패킷 무시: {sequence}");

                return false;
            }

            // 중간 번호가 빠졌는지 확인
            uint expected =
                _lastReceivedSequence + 1;

            if (sequence != expected)
            {
                uint lostCount =
                    sequence - expected;

                Console.WriteLine(
                    $"UDP 패킷 유실 감지: " +
                    $"약 {lostCount}개");
            }

            _lastReceivedSequence =
                sequence;

            return true;
        }


        // =========================================================
        // Sequence 비교
        // =========================================================

        private static bool IsSequenceNewer(
            uint sequence,
            uint previous)
        {
            if (sequence == previous)
                return false;

            // uint overflow 고려
            return (sequence - previous)
                < 0x80000000u;
        }


        // =========================================================
        // 종료
        // =========================================================

        public void Disconnect()
        {
            try
            {
                _receiveCts?.Cancel();

                _udpClient?.Close();
                _udpClient?.Dispose();
            }
            catch
            {
                // 종료 과정 예외 무시
            }
            finally
            {
                _udpClient = null;

                _remoteEndPoint = null;
                _hasRemoteEndPoint = false;

                _receiveCts?.Dispose();
                _receiveCts = null;

                _receiveLoopStarted = false;

                _sendSequence = 0;

                _lastReceivedSequence = 0;
                _hasReceivedSequence = false;
            }
        }
    }
}