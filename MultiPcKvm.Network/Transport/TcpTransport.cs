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
    // ITransport의 TCP 구현체
    //
    // 역할:
    // 1. 다른 PC에 TCP 접속
    // 2. 다른 PC의 접속을 기다림
    // 3. InputMessage를 9바이트로 만들어 전송
    // 4. 받은 9바이트를 InputMessage로 복원
    public class TcpTransport : ITransport
    {
        // 클라이언트 연결 객체
        private TcpClient? _client;

        // 실제 데이터를 주고받는 스트림
        private NetworkStream? _stream;

        // 서버 역할을 할 때 사용
        private TcpListener? _listener;

        // ReceiveLoop를 종료하기 위한 취소 토큰
        private CancellationTokenSource? _cts;

        // 동시에 여러 SendAsync가 실행되는 것을 방지
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);

        public event Action<InputMessage>? MessageReceived;

        public bool IsConnected =>
            _client?.Connected == true && _stream != null;

        // ---------------------------------------------------------
        // 서버 역할
        // 다른 PC가 이 PC에 접속하기를 기다린다.
        // ---------------------------------------------------------
        public void StartListening(int port)
        {
            // 이미 서버가 실행 중이면 무시
            if (_listener != null)
                return;

            try
            {
                _cts = new CancellationTokenSource();

                _listener = new TcpListener(
                    IPAddress.Any,
                    port);

                _listener.Start();

                // 비동기로 접속 대기
                _ = AcceptClientAsync(_cts.Token);
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"TCP 서버 시작 실패: {ex.Message}");
            }
        }

        // 실제 접속을 기다리는 부분
        private async Task AcceptClientAsync(
            CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    TcpClient client =
                        await _listener!.AcceptTcpClientAsync();

                    // 현재는 TcpTransport 하나당
                    // 한 개의 연결만 관리하는 구조로 시작한다.
                    if (IsConnected)
                    {
                        client.Close();
                        continue;
                    }

                    _client = client;
                    _stream = client.GetStream();

                    Console.WriteLine(
                        "TCP 클라이언트가 연결되었습니다.");

                    // 받은 데이터 감시 시작
                    _ = ReceiveLoopAsync(
                        _stream,
                        cancellationToken);
                }
            }
            catch (ObjectDisposedException)
            {
                // 서버 종료 시 정상적으로 발생할 수 있음
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"TCP 서버 오류: {ex.Message}");
            }
        }

        // ---------------------------------------------------------
        // 클라이언트 역할
        // 상대 PC에 TCP로 접속한다.
        // ---------------------------------------------------------
        public async Task<bool> ConnectAsync(
            string ip,
            int port)
        {
            try
            {
                // 기존 연결이 있다면 먼저 정리
                Disconnect();

                _cts = new CancellationTokenSource();

                _client = new TcpClient();

                await _client.ConnectAsync(ip, port);

                _stream = _client.GetStream();

                Console.WriteLine(
                    $"TCP 연결 성공: {ip}:{port}");

                // 받은 데이터 감시 시작
                _ = ReceiveLoopAsync(
                    _stream,
                    _cts.Token);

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

        // ---------------------------------------------------------
        // 메시지 전송
        // ---------------------------------------------------------
        public async Task SendAsync(InputMessage message)
        {
            if (!IsConnected || _stream == null)
                throw new InvalidOperationException(
                    "TCP 연결이 되어 있지 않습니다.");

            // InputMessage → 9바이트
            byte[] data = message.ToBytes();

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

        // ---------------------------------------------------------
        // 데이터 수신
        // TCP는 한 번 Read했다고 9바이트가 전부 들어온다는
        // 보장이 없기 때문에 반드시 9바이트를 모아서 읽는다.
        // ---------------------------------------------------------
        private async Task ReceiveLoopAsync(
            NetworkStream stream,
            CancellationToken cancellationToken)
        {
            byte[] buffer = new byte[InputMessage.Size];

            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    int received = 0;

                    // 정확히 9바이트가 될 때까지 계속 읽는다.
                    while (received < InputMessage.Size)
                    {
                        int count = await stream.ReadAsync(
                            buffer,
                            received,
                            InputMessage.Size - received,
                            cancellationToken);

                        // 0이면 상대방이 연결을 끊은 것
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

                    // 메시지 도착 알림
                    MessageReceived?.Invoke(message);
                }
            }
            catch (OperationCanceledException)
            {
                // 정상적인 종료
            }
            catch (IOException)
            {
                // 네트워크 연결 종료
                Disconnect();
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"TCP 수신 오류: {ex.Message}");

                Disconnect();
            }
        }

        // ---------------------------------------------------------
        // 연결 종료
        // ---------------------------------------------------------
        public void Disconnect()
        {
            try
            {
                _cts?.Cancel();

                _stream?.Close();
                _stream?.Dispose();

                _client?.Close();
                _client?.Dispose();

                _listener?.Stop();
            }
            catch
            {
                // 종료 과정의 예외는 무시
            }
            finally
            {
                _stream = null;
                _client = null;
                _listener = null;

                _cts?.Dispose();
                _cts = null;
            }
        }
    }
}
