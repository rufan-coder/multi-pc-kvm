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
    /// 현재 프로젝트에서 UDP는
    /// 절대 좌표 MouseMove만 전송한다.
    ///
    /// MouseMoveDelta는 로컬 InputRouter에서만 사용하는
    /// 로컬 전용 데이터이므로 UDP로 전송하지 않는다.
    /// </summary>
    public class UdpTransport : ITransport
    {
        private readonly NetworkConfig _config;

        // 기본 로컬 포트
        private int _localPort;

        // UDP 소켓
        private UdpClient? _udpClient;

        // ReceiveLoop 취소
        private CancellationTokenSource? _receiveCts;

        // ReceiveLoop 중복 실행 방지
        private bool _receiveLoopStarted;

        // 현재 상대 PC
        private IPEndPoint? _remoteEndPoint;

        private bool _hasRemoteEndPoint;

        // 송신 Sequence
        private uint _sendSequence;

        // 수신 Sequence
        private uint _lastReceivedSequence;

        private bool _hasReceivedSequence;

        // 송신 동시 실행 방지
        private readonly SemaphoreSlim _sendLock =
            new SemaphoreSlim(1, 1);

        // 통계 로그용 Lock
        private readonly object _statisticsLock =
            new object();

        // 1초 단위 통계 출력 Timer
        private Timer? _statisticsTimer;


        // =========================================================
        // 통계
        // =========================================================

        private long _sentPackets;

        private long _sendFailures;

        private long _receivedPackets;

        private long _estimatedLostPackets;

        private long _outOfOrderPackets;

        private long _invalidPackets;

        private long _rejectedPackets;


        // =========================================================
        // UDP Packet
        //
        // [0~1]   Magic        2 byte
        // [2]     Version      1 byte
        // [3~6]   Sequence     4 byte
        // [7~15]  InputMessage 9 byte
        //
        // 총 16 byte
        // =========================================================

        private const ushort PacketMagic =
            0x4D50;

        private const byte PacketVersion =
            1;

        private const int PacketHeaderSize =
            7;

        private const int PacketSize =
            PacketHeaderSize +
            InputMessage.Size;


        public event Action<InputMessage>? MessageReceived;


        /// <summary>
        /// UDP에서는 실제 TCP 연결 상태가 아니라
        /// UDP 소켓 + 상대 Endpoint가 준비된 상태를 의미한다.
        /// </summary>
        public bool IsConnected =>
            _udpClient != null &&
            _hasRemoteEndPoint;


        // =========================================================
        // 생성자
        // =========================================================

        /// <summary>
        /// 실제 프로그램용 기본 생성자.
        ///
        /// 로컬 UDP 포트:
        /// NetworkConfig.UdpPort
        /// </summary>
        public UdpTransport()
            : this(new NetworkConfig())
        {
        }


        public UdpTransport(
            NetworkConfig config)
            : this(
                config,
                config?.UdpPort
                ?? throw new ArgumentNullException(
                    nameof(config)))
        {
        }


        /// <summary>
        /// 로컬 테스트용 생성자.
        ///
        /// 예:
        /// PC 한 대에서 UDP 객체 두 개를
        /// 서로 테스트할 경우
        ///
        /// new UdpTransport(config, 45002)
        /// new UdpTransport(config, 45003)
        /// </summary>
        public UdpTransport(
            NetworkConfig config,
            int localPort)
        {
            _config =
                config
                ?? throw new ArgumentNullException(
                    nameof(config));

            ValidatePort(
                localPort,
                nameof(localPort));

            _localPort = localPort;
        }


        // =========================================================
        // 수신 시작
        // =========================================================

        public void StartListening(int port)
        {
            try
            {
                ValidatePort(
                    port,
                    nameof(port));

                if (_udpClient != null)
                {
                    // 이미 다른 포트에 Bind된 경우
                    if (_localPort != port)
                    {
                        throw new InvalidOperationException(
                            $"UDP 소켓이 이미 {_localPort}번 포트에 " +
                            $"Bind되어 있습니다.");
                    }

                    StartReceiveLoopIfNeeded();

                    return;
                }

                _localPort = port;

                EnsureSocket(_localPort);

                Console.WriteLine(
                    $"UDP Listen 시작: {_localPort}");
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"UDP Listen 시작 실패: {ex.Message}");

                StopListening();
            }
        }


        // =========================================================
        // 상대 PC 설정
        // =========================================================

        public bool SetRemoteEndpoint(
            string ip,
            int port)
        {
            try
            {
                ValidatePort(
                    port,
                    nameof(port));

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

                // 새로운 상대와 연결한 경우
                // Sequence를 새로 시작한다.
                _hasReceivedSequence = false;
                _lastReceivedSequence = 0;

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
        // UDP 대상 설정
        // =========================================================

        public Task<bool> ConnectAsync(
            string ip,
            int port)
        {
            try
            {
                ValidatePort(
                    port,
                    nameof(port));

                // 로컬 UDP 소켓 생성
                EnsureSocket(_localPort);

                // 상대 PC 지정
                bool success =
                    SetRemoteEndpoint(
                        ip,
                        port);

                if (!success)
                {
                    return Task.FromResult(false);
                }

                Console.WriteLine(
                    $"UDP 대상 설정: " +
                    $"{ip}:{port}");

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
        // UDP Socket 생성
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

            // 지정된 로컬 포트에 Bind
            //
            // 기본 프로젝트:
            // 45000
            //
            // 로컬 테스트에서는
            // 생성자에서 다른 포트를 지정할 수 있다.
            _udpClient =
                new UdpClient(localPort);

            ConfigureSocket();

            StartStatisticsTimer();

            StartReceiveLoopIfNeeded();
        }


        // =========================================================
        // Windows UDP 설정
        // =========================================================

        private void ConfigureSocket()
        {
            if (_udpClient == null)
                return;

            if (!OperatingSystem.IsWindows())
                return;

            try
            {
                // Windows에서 상대 UDP 포트가 닫혀 있을 때
                // SIO_UDP_CONNRESET으로 ReceiveLoop가
                // 비정상적으로 종료되는 문제를 방지한다.
                _udpClient.Client.IOControl(
                    (IOControlCode)(-1744830452),
                    new byte[] { 0, 0, 0, 0 },
                    null);
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"UDP Windows 옵션 설정 실패: {ex.Message}");
            }
        }


        // =========================================================
        // 통계 Timer
        // =========================================================

        private void StartStatisticsTimer()
        {
            lock (_statisticsLock)
            {
                if (_statisticsTimer != null)
                    return;

                _statisticsTimer =
                    new Timer(
                        _ => LogStatistics(),
                        null,
                        TimeSpan.FromSeconds(1),
                        TimeSpan.FromSeconds(1));
            }
        }


        private void StopStatisticsTimer()
        {
            lock (_statisticsLock)
            {
                _statisticsTimer?.Dispose();
                _statisticsTimer = null;
            }
        }


        /// <summary>
        /// 1초 동안 누적된 UDP 통계를 한 번만 출력한다.
        ///
        /// 마우스 이동 패킷마다 Console.WriteLine을 하지 않는다.
        /// </summary>
        private void LogStatistics()
        {
            long sent =
                Interlocked.Exchange(
                    ref _sentPackets,
                    0);

            long sendFailures =
                Interlocked.Exchange(
                    ref _sendFailures,
                    0);

            long received =
                Interlocked.Exchange(
                    ref _receivedPackets,
                    0);

            long lost =
                Interlocked.Exchange(
                    ref _estimatedLostPackets,
                    0);

            long outOfOrder =
                Interlocked.Exchange(
                    ref _outOfOrderPackets,
                    0);

            long invalid =
                Interlocked.Exchange(
                    ref _invalidPackets,
                    0);

            long rejected =
                Interlocked.Exchange(
                    ref _rejectedPackets,
                    0);

            // 아무 이벤트도 없으면 로그를 출력하지 않는다.
            if (
                sent == 0 &&
                sendFailures == 0 &&
                received == 0 &&
                lost == 0 &&
                outOfOrder == 0 &&
                invalid == 0 &&
                rejected == 0)
            {
                return;
            }

            Console.WriteLine(
                $"UDP 통계: " +
                $"송신 {sent}, " +
                $"수신 {received}, " +
                $"유실 추정 {lost}, " +
                $"순서역전/중복 {outOfOrder}, " +
                $"잘못된 패킷 {invalid}, " +
                $"거부 {rejected}, " +
                $"송신실패 {sendFailures}");
        }


        // =========================================================
        // ReceiveLoop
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

            if (!_hasRemoteEndPoint ||
                _remoteEndPoint == null)
            {
                throw new InvalidOperationException(
                    "UDP 상대 PC가 설정되지 않았습니다.");
            }

            // -----------------------------------------------------
            // 중요:
            // MouseMoveDelta는 로컬 전용이다.
            //
            // 절대 좌표 MouseMove만 네트워크로 전송한다.
            // -----------------------------------------------------

            if (message.Type != MessageType.MouseMove)
            {
                throw new InvalidOperationException(
                    "UDP에서는 MouseMove만 전송할 수 있습니다. " +
                    "MouseMoveDelta는 로컬 전용입니다.");
            }

            byte[] packet =
                CreatePacket(message);

            await _sendLock.WaitAsync();

            try
            {
                try
                {
                    await _udpClient.SendAsync(
                        packet,
                        packet.Length,
                        _remoteEndPoint);

                    Interlocked.Increment(
                        ref _sentPackets);
                }
                catch (SocketException)
                {
                    // UDP 송신 실패는 발생할 수 있다.
                    //
                    // 이 오류 때문에 TCP나 전체 연결을
                    // 강제로 끊지는 않는다.
                    Interlocked.Increment(
                        ref _sendFailures);
                }
            }
            finally
            {
                _sendLock.Release();
            }
        }


        // =========================================================
        // Packet 생성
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
        // 수신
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

                    // 상대 PC가 설정되지 않았다면
                    // 아무 UDP 패킷도 처리하지 않는다.
                    if (!_hasRemoteEndPoint ||
                        _remoteEndPoint == null)
                    {
                        Interlocked.Increment(
                            ref _rejectedPackets);

                        continue;
                    }

                    // 지정한 상대가 아니면 거부
                    if (!IsExpectedRemote(
                            result.RemoteEndPoint))
                    {
                        Interlocked.Increment(
                            ref _rejectedPackets);

                        continue;
                    }

                    // 패킷 검증
                    if (!TryParsePacket(
                            result.Buffer,
                            out uint sequence,
                            out InputMessage message))
                    {
                        Interlocked.Increment(
                            ref _invalidPackets);

                        continue;
                    }

                    // Sequence 검사
                    if (!ValidateSequence(sequence))
                    {
                        continue;
                    }

                    Interlocked.Increment(
                        ref _receivedPackets);

                    try
                    {
                        MessageReceived?.Invoke(
                            message);
                    }
                    catch (Exception ex)
                    {
                        // 이벤트 처리 오류가
                        // ReceiveLoop를 죽이지 않도록 한다.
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
                // 소켓 종료 과정
            }
            catch (SocketException ex)
            {
                // 소켓 종료가 아닌 실제 오류만 통계로 기록
                if (!cancellationToken.IsCancellationRequested)
                {
                    Console.WriteLine(
                        $"UDP 소켓 오류: {ex.Message}");
                }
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

            return
                endpoint.Address.Equals(
                    _remoteEndPoint.Address)
                &&
                endpoint.Port ==
                    _remoteEndPoint.Port;
        }


        // =========================================================
        // Packet 검증
        // =========================================================

        private bool TryParsePacket(
            byte[] data,
            out uint sequence,
            out InputMessage message)
        {
            sequence = 0;
            message = default;

            // 전체 패킷 길이 확인
            if (data.Length != PacketSize)
                return false;

            // Magic 확인
            ushort magic =
                BinaryPrimitives.ReadUInt16LittleEndian(
                    data.AsSpan(0, 2));

            if (magic != PacketMagic)
                return false;

            // Version 확인
            if (data[2] != PacketVersion)
                return false;

            // Sequence 읽기
            sequence =
                BinaryPrimitives.ReadUInt32LittleEndian(
                    data.AsSpan(3, 4));

            // InputMessage 부분 추출
            byte[] messageBytes =
                new byte[InputMessage.Size];

            Buffer.BlockCopy(
                data,
                PacketHeaderSize,
                messageBytes,
                0,
                InputMessage.Size);

            // MessageType 확인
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

            // -----------------------------------------------------
            // 중요:
            // 네트워크 UDP는 절대 좌표 MouseMove만 허용.
            //
            // MouseMoveDelta는 로컬 전용.
            // -----------------------------------------------------

            if (message.Type != MessageType.MouseMove)
                return false;

            return true;
        }


        // =========================================================
        // Sequence 검사
        // =========================================================

        private bool ValidateSequence(
            uint sequence)
        {
            // 첫 번째 패킷
            if (!_hasReceivedSequence)
            {
                _hasReceivedSequence = true;

                _lastReceivedSequence =
                    sequence;

                return true;
            }

            // 중복 / 오래된 패킷
            if (!IsSequenceNewer(
                    sequence,
                    _lastReceivedSequence))
            {
                Interlocked.Increment(
                    ref _outOfOrderPackets);

                return false;
            }

            // 다음에 와야 하는 번호
            uint expected =
                _lastReceivedSequence + 1;

            // 번호 사이가 벌어졌다면
            // 그만큼 유실되었을 가능성이 있다.
            if (sequence != expected)
            {
                uint lostCount =
                    sequence - expected;

                Interlocked.Add(
                    ref _estimatedLostPackets,
                    lostCount);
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
            return
                (sequence - previous)
                < 0x80000000u;
        }


        // =========================================================
        // 연결 해제
        // =========================================================

        /// <summary>
        /// 현재 상대 Endpoint만 해제한다.
        ///
        /// UDP 소켓과 ReceiveLoop는 유지한다.
        /// TCP의 Disconnect()와 같은 개념이다.
        /// </summary>
        public void Disconnect()
        {
            _remoteEndPoint = null;
            _hasRemoteEndPoint = false;

            _hasReceivedSequence = false;
            _lastReceivedSequence = 0;
        }


        // =========================================================
        // UDP Listen 종료
        // =========================================================

        /// <summary>
        /// UDP 소켓과 ReceiveLoop를 종료한다.
        /// </summary>
        public void StopListening()
        {
            try
            {
                _receiveCts?.Cancel();

                _udpClient?.Close();
                _udpClient?.Dispose();
            }
            catch
            {
            }
            finally
            {
                _udpClient = null;

                _receiveCts?.Dispose();
                _receiveCts = null;

                _receiveLoopStarted = false;

                StopStatisticsTimer();

                _remoteEndPoint = null;
                _hasRemoteEndPoint = false;

                _sendSequence = 0;

                _lastReceivedSequence = 0;
                _hasReceivedSequence = false;
            }
        }


        // =========================================================
        // 포트 검증
        // =========================================================

        private static void ValidatePort(
            int port,
            string parameterName)
        {
            if (port < 1 || port > 65535)
            {
                throw new ArgumentOutOfRangeException(
                    parameterName,
                    port,
                    "포트 번호는 1~65535 범위여야 합니다.");
            }
        }
    }
}