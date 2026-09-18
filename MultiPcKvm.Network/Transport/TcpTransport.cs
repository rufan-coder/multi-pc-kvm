using MultiPcKvm.Common;
using MultiPcKvm.Network.Configuration;
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace MultiPcKvm.Network.Transport
{
    /// <summary>
    /// ITransport의 TCP 구현체.
    ///
    /// 역할:
    /// - TCP 서버 Listen
    /// - TCP 클라이언트 Connect
    /// - InputMessage 송수신
    /// - 연결 종료
    ///
    /// 중요:
    /// Disconnect()       → 현재 연결만 종료
    /// StopListening()    → 서버 Listen만 종료
    /// </summary>
    public class TcpTransport : ITransport
    {
        private readonly NetworkConfig _config;

        // 현재 TCP 연결
        private TcpClient? _client;

        // 현재 연결의 스트림
        private NetworkStream? _stream;

        // 서버 Listener
        private TcpListener? _listener;

        // 서버 Listen 전용 취소 토큰
        private CancellationTokenSource? _listenCts;

        // 현재 연결의 ReceiveLoop 전용 취소 토큰
        private CancellationTokenSource? _connectionCts;

        // 여러 송신이 동시에 실행되지 않도록 보호
        private readonly SemaphoreSlim _sendLock =
            new SemaphoreSlim(1, 1);


        public event Action<InputMessage>? MessageReceived;


        public bool IsConnected =>
            _client?.Connected == true &&
            _stream != null;


        // =========================================================
        // 생성자
        // =========================================================

        public TcpTransport()
            : this(new NetworkConfig())
        {
        }


        public TcpTransport(NetworkConfig config)
        {
            _config = config
                ?? throw new ArgumentNullException(nameof(config));
        }


        // =========================================================
        // TCP 서버 시작
        // =========================================================

        public void StartListening(int port)
        {
            if (_listener != null)
                return;

            try
            {
                _listenCts =
                    new CancellationTokenSource();

                _listener =
                    new TcpListener(
                        IPAddress.Any,
                        port);

                _listener.Start();

                Console.WriteLine(
                    $"TCP Listen 시작: {port}");

                _ = AcceptClientAsync(
                    _listener,
                    _listenCts.Token);
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"TCP Listen 시작 실패: {ex.Message}");

                StopListening();
            }
        }


        // =========================================================
        // 클라이언트 접속
        // =========================================================

        public async Task<bool> ConnectAsync(
            string ip,
            int port)
        {
            TcpClient? client = null;

            try
            {
                // 기존 연결만 종료한다.
                // Listen 상태는 유지된다.
                Disconnect();

                client = new TcpClient();

                // ConnectTimeout 적용
                using CancellationTokenSource timeoutCts =
                    new CancellationTokenSource(
                        _config.ConnectTimeout);

                await client.ConnectAsync(
                    ip,
                    port,
                    timeoutCts.Token);

                _client = client;
                client = null;

                _stream =
                    _client.GetStream();

                _connectionCts =
                    new CancellationTokenSource();

                Console.WriteLine(
                    $"TCP 연결 성공: {ip}:{port}");

                _ = ReceiveLoopAsync(
                    _stream,
                    _connectionCts.Token);

                return true;
            }
            catch (OperationCanceledException)
            {
                Console.WriteLine(
                    $"TCP 연결 시간 초과: {ip}:{port}");

                return false;
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"TCP 연결 실패: {ex.Message}");

                return false;
            }
            finally
            {
                client?.Dispose();

                if (!IsConnected)
                {
                    Disconnect();
                }
            }
        }


        // =========================================================
        // 서버 접속 처리
        // =========================================================

        private async Task AcceptClientAsync(
            TcpListener listener,
            CancellationToken cancellationToken)
        {
            try
            {
                while (
                    !cancellationToken.IsCancellationRequested)
                {
                    TcpClient client =
                        await listener.AcceptTcpClientAsync(
                            cancellationToken);

                    // 현재 다른 PC와 이미 연결되어 있다면
                    // 새로운 연결은 받지 않는다.
                    if (IsConnected)
                    {
                        client.Close();
                        client.Dispose();

                        continue;
                    }

                    _client = client;

                    _stream =
                        client.GetStream();

                    _connectionCts =
                        new CancellationTokenSource();

                    Console.WriteLine(
                        "TCP 클라이언트 연결 성공");

                    _ = ReceiveLoopAsync(
                        _stream,
                        _connectionCts.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // StopListening()으로 정상 종료
            }
            catch (ObjectDisposedException)
            {
                // Listener 종료 과정에서 발생 가능
            }
            catch (SocketException)
            {
                // Listener 종료 과정에서 발생 가능
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"TCP 서버 오류: {ex.Message}");
            }
        }


        // =========================================================
        // 메시지 전송
        // =========================================================

        public async Task SendAsync(
            InputMessage message)
        {
            if (!IsConnected ||
                _stream == null)
            {
                throw new InvalidOperationException(
                    "TCP 연결이 되어 있지 않습니다.");
            }

            byte[] data =
                message.ToBytes();

            await _sendLock.WaitAsync();

            try
            {
                await _stream.WriteAsync(
                    data,
                    0,
                    data.Length);
            }
            finally
            {
                _sendLock.Release();
            }
        }


        // =========================================================
        // 메시지 수신
        // =========================================================

        private async Task ReceiveLoopAsync(
            NetworkStream stream,
            CancellationToken cancellationToken)
        {
            byte[] buffer =
                new byte[InputMessage.Size];

            try
            {
                while (
                    !cancellationToken.IsCancellationRequested)
                {
                    int received = 0;

                    // TCP는 한 번에 9바이트가
                    // 모두 들어온다는 보장이 없다.
                    while (
                        received < InputMessage.Size)
                    {
                        int count =
                            await stream.ReadAsync(
                                buffer,
                                received,
                                InputMessage.Size - received,
                                cancellationToken);

                        // 0 = 상대방 연결 종료
                        if (count == 0)
                        {
                            Disconnect();
                            return;
                        }

                        received += count;
                    }

                    InputMessage message =
                        InputMessage.FromBytes(buffer);

                    try
                    {
                        MessageReceived?.Invoke(message);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(
                            $"메시지 처리 오류: {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 정상 종료
            }
            catch (IOException)
            {
                // 네트워크 연결 종료
                Disconnect();
            }
            catch (ObjectDisposedException)
            {
                // Stream 종료 과정
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"TCP 수신 오류: {ex.Message}");

                Disconnect();
            }
        }


        // =========================================================
        // 현재 연결만 종료
        // =========================================================

        public void Disconnect()
        {
            try
            {
                // ReceiveLoop만 종료
                _connectionCts?.Cancel();

                _stream?.Close();
                _stream?.Dispose();

                _client?.Close();
                _client?.Dispose();
            }
            catch
            {
                // 종료 과정의 예외는 무시
            }
            finally
            {
                _stream = null;
                _client = null;

                _connectionCts?.Dispose();
                _connectionCts = null;
            }
        }


        // =========================================================
        // TCP 서버 Listen 종료
        // =========================================================

        public void StopListening()
        {
            try
            {
                // AcceptLoop만 종료
                _listenCts?.Cancel();

                _listener?.Stop();
            }
            catch
            {
                // 종료 과정의 예외는 무시
            }
            finally
            {
                _listener = null;

                _listenCts?.Dispose();
                _listenCts = null;
            }
        }
    }
}