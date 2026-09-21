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
    /// TCP:
    /// - KeyDown
    /// - KeyUp
    /// - MouseButton
    ///
    /// Disconnect()
    ///     현재 연결만 종료한다.
    ///
    /// StopListening()
    ///     서버 Listen만 종료한다.
    /// </summary>
    public class TcpTransport : ITransport
    {
        private readonly NetworkConfig _config;

        // 서버 Listener
        private TcpListener? _listener;

        // Listen 전용 취소 토큰
        private CancellationTokenSource? _listenCts;

        // 현재 연결 정보
        private ConnectionContext? _connection;

        // 여러 송신이 동시에 수행되지 않도록 보호
        private readonly SemaphoreSlim _sendLock =
            new SemaphoreSlim(1, 1);

        /// <summary>
        /// TCP 연결 하나에 필요한 객체를 묶는다.
        ///
        /// 이렇게 하면 재연결 과정에서
        /// 이전 연결의 CancellationTokenSource가
        /// 새 연결에 의해 덮어써지는 문제를 막을 수 있다.
        /// </summary>
        private sealed class ConnectionContext : IDisposable
        {
            public TcpClient Client { get; }

            public NetworkStream Stream { get; }

            public CancellationTokenSource Cts { get; }

            public ConnectionContext(
                TcpClient client,
                NetworkStream stream)
            {
                Client = client;
                Stream = stream;
                Cts = new CancellationTokenSource();
            }

            public void Dispose()
            {
                try
                {
                    Cts.Cancel();
                }
                catch
                {
                }

                try
                {
                    Stream.Close();
                    Stream.Dispose();
                }
                catch
                {
                }

                try
                {
                    Client.Close();
                    Client.Dispose();
                }
                catch
                {
                }

                try
                {
                    Cts.Dispose();
                }
                catch
                {
                }
            }
        }


        public event Action<InputMessage>? MessageReceived;


        public bool IsConnected =>
            _connection?.Client.Connected == true;


        // =========================================================
        // 생성자
        // =========================================================

        public TcpTransport()
            : this(new NetworkConfig())
        {
        }

        public TcpTransport(NetworkConfig config)
        {
            _config =
                config
                ?? throw new ArgumentNullException(
                    nameof(config));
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

                TcpListener listener =
                    new TcpListener(
                        IPAddress.Any,
                        port);

                _listener = listener;

                listener.Start();

                Console.WriteLine(
                    $"TCP Listen 시작: {port}");

                _ = AcceptClientAsync(
                    listener,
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
        // TCP 클라이언트 접속
        // =========================================================

        public async Task<bool> ConnectAsync(
            string ip,
            int port)
        {
            TcpClient? client = null;

            try
            {
                // 현재 연결만 종료한다.
                // Listen은 유지된다.
                Disconnect();

                client = new TcpClient();
                client.NoDelay = true;


                using CancellationTokenSource timeoutCts =
                    new CancellationTokenSource(
                        _config.ConnectTimeout);

                await client.ConnectAsync(
                    ip,
                    port,
                    timeoutCts.Token);

                NetworkStream stream =
                    client.GetStream();

                ConnectionContext context =
                    new ConnectionContext(
                        client,
                        stream);

                // 소유권을 ConnectionContext로 넘겼다.
                client = null;

                // 혹시 순간적으로 다른 연결이 생겼다면
                // 현재 연결을 정리하고 새 연결을 등록한다.
                ConnectionContext? oldConnection =
                    Interlocked.Exchange(
                        ref _connection,
                        context);

                oldConnection?.Dispose();

                Console.WriteLine(
                    $"TCP 연결 성공: {ip}:{port}");

                _ = ReceiveLoopAsync(context);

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

                    client.NoDelay = true;

                    NetworkStream stream =
                        client.GetStream();

                    ConnectionContext context =
                        new ConnectionContext(
                            client,
                            stream);

                    // 이미 연결된 상대가 있으면
                    // 현재 프로젝트는 1:1이므로 새 연결을 거부한다.
                    ConnectionContext? existing =
                        Interlocked.CompareExchange(
                            ref _connection,
                            context,
                            null);

                    if (existing != null)
                    {
                        context.Dispose();
                        continue;
                    }

                    Console.WriteLine(
                        "TCP 클라이언트 연결 성공");

                    _ = ReceiveLoopAsync(context);
                }
            }
            catch (OperationCanceledException)
            {
                // 정상적인 Listen 종료
            }
            catch (ObjectDisposedException)
            {
                // Listener 종료 과정
            }
            catch (SocketException)
            {
                // Listener 종료 과정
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
            ConnectionContext? context =
                _connection;

            if (context == null)
            {
                throw new InvalidOperationException(
                    "TCP 연결이 되어 있지 않습니다.");
            }

            byte[] data =
                message.ToBytes();

            await _sendLock.WaitAsync();

            try
            {
                await context.Stream.WriteAsync(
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
            ConnectionContext context)
        {
            byte[] buffer =
                new byte[InputMessage.Size];

            try
            {
                while (
                    !context.Cts.IsCancellationRequested)
                {
                    int received = 0;

                    // InputMessage는 항상 9바이트
                    //
                    // TCP는 한 번 ReadAsync했다고
                    // 9바이트가 모두 들어온다는 보장이 없다.
                    while (
                        received < InputMessage.Size)
                    {
                        int count =
                            await context.Stream.ReadAsync(
                                buffer,
                                received,
                                InputMessage.Size - received,
                                context.Cts.Token);

                        // 0이면 상대방 연결 종료
                        if (count == 0)
                        {
                            return;
                        }

                        received += count;
                    }

                    InputMessage message =
                        InputMessage.FromBytes(buffer);

                    try
                    {
                        MessageReceived?.Invoke(
                            message);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(
                            $"TCP 메시지 처리 오류: {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 정상적인 연결 종료
            }
            catch (IOException)
            {
                // 네트워크 연결 종료
            }
            catch (ObjectDisposedException)
            {
                // Stream 종료
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"TCP 수신 오류: {ex.Message}");
            }
            finally
            {
                // 현재 Context가 아직 이 연결이라면
                // 현재 연결만 제거한다.
                Interlocked.CompareExchange(
                    ref _connection,
                    null,
                    context);

                context.Dispose();
            }
        }


        // =========================================================
        // 현재 연결 종료
        // =========================================================

        public void Disconnect()
        {
            ConnectionContext? context =
                Interlocked.Exchange(
                    ref _connection,
                    null);

            context?.Dispose();
        }


        // =========================================================
        // 서버 Listen 종료
        // =========================================================

        public void StopListening()
        {
            try
            {
                _listenCts?.Cancel();

                _listener?.Stop();
            }
            catch
            {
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