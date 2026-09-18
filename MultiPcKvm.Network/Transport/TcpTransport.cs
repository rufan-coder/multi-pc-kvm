using MultiPcKvm.Common;
using System;
using System.Collections.Generic;
using System.Text;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace MultiPcKvm.Network.Transport
{
    /// <summary>
    /// Common의 ITransport를 TCP로 구현한 클래스.
    ///
    /// 역할
    /// 1. TCP 서버를 열고 다른 PC의 접속을 기다린다.
    /// 2. 다른 PC에 TCP로 접속한다.
    /// 3. InputMessage를 전송한다.
    /// 4. InputMessage를 수신한다.
    ///
    /// 중요:
    /// Disconnect()는 "현재 연결"만 종료한다.
    /// StopListening()은 "서버 대기"만 종료한다.
    /// </summary>
    public class TcpTransport : ITransport
    {
        // 현재 연결된 상대 PC
        private TcpClient? _client;

        // 현재 연결의 데이터 스트림
        private NetworkStream? _stream;

        // 서버 소켓
        private TcpListener? _listener;

        // 연결(ReceiveLoop) 전용 취소 토큰
        private CancellationTokenSource? _connectionCts;

        // 서버(AcceptLoop) 전용 취소 토큰
        private CancellationTokenSource? _listenCts;

        // 여러 SendAsync가 동시에 실행되는 것을 방지
        private readonly SemaphoreSlim _sendLock =
            new SemaphoreSlim(1, 1);

        public event Action<InputMessage>? MessageReceived;

        /// <summary>
        /// 현재 다른 PC와 연결되어 있는지 여부
        /// </summary>
        public bool IsConnected =>
            _client?.Connected == true &&
            _stream != null;


        // =========================================================
        // 서버 시작
        // =========================================================

        /// <summary>
        /// 지정한 포트에서 다른 PC의 접속을 기다린다.
        /// </summary>
        public void StartListening(int port)
        {
            // 이미 서버가 실행 중이면 다시 만들지 않는다.
            if (_listener != null)
                return;

            try
            {
                _listenCts =
                    new CancellationTokenSource();

                _listener = new TcpListener(
                    IPAddress.Any,
                    port);

                _listener.Start();

                Console.WriteLine(
                    $"TCP 서버 대기 시작: {port}");

                // 접속 대기를 비동기로 실행
                _ = AcceptClientAsync(
                    _listener,
                    _listenCts.Token);
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"TCP 서버 시작 실패: {ex.Message}");

                StopListening();
            }
        }


        // =========================================================
        // 클라이언트 접속
        // =========================================================

        /// <summary>
        /// 상대 PC에 TCP로 접속한다.
        /// </summary>
        public async Task<bool> ConnectAsync(
            string ip,
            int port)
        {
            try
            {
                // 주의:
                // 여기서 Disconnect()를 호출하면 안 된다.
                //
                // Disconnect()는 연결만 끊도록 수정했기 때문에
                // 서버(Listen)는 유지된다.

                Disconnect();

                _connectionCts =
                    new CancellationTokenSource();

                TcpClient client = new TcpClient();

                await client.ConnectAsync(ip, port);

                _client = client;
                _stream = client.GetStream();

                Console.WriteLine(
                    $"TCP 연결 성공: {ip}:{port}");

                // 연결된 상대방의 메시지 수신 시작
                _ = ReceiveLoopAsync(
                    _stream,
                    _connectionCts.Token);

                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"TCP 연결 실패: {ex.Message}");

                Disconnect();

                return false;
            }
        }


        // =========================================================
        // 서버의 접속 처리
        // =========================================================

        private async Task AcceptClientAsync(
            TcpListener listener,
            CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    TcpClient client =
                        await listener.AcceptTcpClientAsync();

                    // 이미 다른 PC와 연결되어 있으면
                    // 현재 구조에서는 새 연결을 받지 않는다.
                    if (IsConnected)
                    {
                        client.Close();
                        continue;
                    }

                    _connectionCts =
                        new CancellationTokenSource();

                    _client = client;
                    _stream = client.GetStream();

                    Console.WriteLine(
                        "TCP 클라이언트 연결 성공");

                    // 연결된 상대방의 메시지 수신 시작
                    _ = ReceiveLoopAsync(
                        _stream,
                        _connectionCts.Token);
                }
            }
            catch (ObjectDisposedException)
            {
                // StopListening()에서 정상적으로 발생 가능
            }
            catch (SocketException)
            {
                // 서버 소켓을 닫을 때 발생 가능
            }
            catch (OperationCanceledException)
            {
                // 정상적인 서버 종료 과정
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
            if (!IsConnected || _stream == null)
            {
                throw new InvalidOperationException(
                    "TCP 연결이 되어 있지 않습니다.");
            }

            // InputMessage → 9바이트
            byte[] data = message.ToBytes();

            // 동시에 여러 SendAsync가 실행되는 것을 방지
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
                while (!cancellationToken.IsCancellationRequested)
                {
                    int received = 0;

                    // TCP는 한 번 읽는다고
                    // 9바이트가 전부 들어온다는 보장이 없다.
                    //
                    // 따라서 9바이트가 될 때까지 반복해서 읽는다.
                    while (received < InputMessage.Size)
                    {
                        int count =
                            await stream.ReadAsync(
                                buffer,
                                received,
                                InputMessage.Size - received,
                                cancellationToken);

                        // 0이면 상대방이 연결을 종료한 것
                        if (count == 0)
                        {
                            Disconnect();
                            return;
                        }

                        received += count;
                    }

                    // 9바이트 → InputMessage
                    InputMessage message =
                        InputMessage.FromBytes(buffer);

                    // 수신 이벤트 발생
                    MessageReceived?.Invoke(message);
                }
            }
            catch (OperationCanceledException)
            {
                // 연결 종료 과정에서 정상 발생
            }
            catch (IOException)
            {
                // 네트워크 연결이 끊어진 경우
                Disconnect();
            }
            catch (ObjectDisposedException)
            {
                // 스트림 종료 과정
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"TCP 수신 오류: {ex.Message}");

                Disconnect();
            }
        }


        // =========================================================
        // 연결만 종료
        // =========================================================

        /// <summary>
        /// 현재 연결된 상대 PC와의 연결만 종료한다.
        ///
        /// 중요:
        /// 서버 Listen은 종료하지 않는다.
        /// </summary>
        public void Disconnect()
        {
            try
            {
                // 현재 연결의 ReceiveLoop만 취소
                _connectionCts?.Cancel();

                _stream?.Close();
                _stream?.Dispose();

                _client?.Close();
                _client?.Dispose();
            }
            catch
            {
                // 종료 중 발생한 예외는 무시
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
        // 서버만 종료
        // =========================================================

        /// <summary>
        /// TCP 서버 대기 상태만 종료한다.
        ///
        /// 현재 연결된 상대 PC와의 연결 종료와는 별개다.
        /// </summary>
        public void StopListening()
        {
            try
            {
                // 서버 AcceptLoop만 취소
                _listenCts?.Cancel();

                // 서버 소켓 종료
                _listener?.Stop();
            }
            catch
            {
                // 종료 중 발생한 예외는 무시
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

