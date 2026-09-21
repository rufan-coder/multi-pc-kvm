using System.Collections.Concurrent;
using System.Diagnostics;
using MultiPcKvm.Common;
using MultiPcKvm.Network.Connection;

namespace MultiPcKvm.App
{
    // ─────────────────────────────────────────────────────────────
    //  지금까지 만든 부품들을 하나로 잇는다.
    //
    //  각 부품은 서로를 모른다. 알 필요도 없다.
    //  이 클래스가 가운데 서서 중계한다.
    //
    //      WindowsInputCapture ─┐                  ┌─ WindowsInputSender
    //                           │                  │
    //                      [ KvmSession ]──────────┘
    //                           │
    //      InputRouter ─────────┤
    //      ConnectionMonitor ───┤
    //      PeerConnection ──────┘
    //
    //  이렇게 하면 부품 하나를 바꿔도 나머지는 그대로 쓸 수 있다.
    //  예를 들어 나중에 인터넷 연결(WebRTC)을 추가해도
    //  Capture 와 Router 는 손댈 필요가 없다.
    // ─────────────────────────────────────────────────────────────
    public class KvmSession : IDisposable
    {
        private readonly IInputCapture _capture;
        private readonly IInputSender _sender;
        private readonly PeerConnection _peer;

        // 바깥에서 설정을 바꿀 수 있도록 공개한다.
        // (화면 배치, 연결 상태 확인 등)
        public InputRouter Router { get; }
        public ConnectionMonitor Monitor { get; }

        // 얼마나 자주 "살아있냐" 를 물어볼지
        public int HeartbeatIntervalMs { get; set; } = 200;


        // ── 보내기 대기 통 ────────────────────────────────────
        //
        // 입력이 잡힌 자리에서 바로 네트워크로 보내면 안 된다.
        // 그 자리가 결국 후킹 함수 안이고, Windows 는 후킹 함수가
        // 0.3초 안에 안 끝나면 경고 없이 후킹을 해제해버린다.
        //
        // 그래서 통에 던져넣기만 하고 즉시 돌아온다.
        // 실제 전송은 아래 SendLoop 가 따로 맡는다.
        //
        // 덤으로 순서도 보장된다. 통에서 하나씩 꺼내 보내므로
        // 넣은 순서 그대로 나간다.
        private readonly BlockingCollection<InputMessage> _outbox =
            new BlockingCollection<InputMessage>();

        private Task? _sendLoop;
        private Task? _heartbeatLoop;
        private CancellationTokenSource? _cts;


        // ── 하트비트 추적 ─────────────────────────────────────

        // 다음에 보낼 질문 번호
        private int _nextPingId;

        // 보낸 질문들: 번호 → 보낸 시각
        //
        // 시각을 여기에 보관하는 이유:
        //   두 PC의 시계가 다를 수 있으므로 메시지에 시각을 담으면 안 된다.
        //   번호만 주고받고, 계산은 내 PC 안에서 한다.
        private readonly ConcurrentDictionary<int, long> _pingSentAt =
            new ConcurrentDictionary<int, long>();


        public KvmSession(
            IInputCapture capture,
            IInputSender sender,
            PeerConnection peer)
        {
            _capture = capture;
            _sender = sender;
            _peer = peer;

            Router = new InputRouter(capture, sender);
            Monitor = new ConnectionMonitor();
        }


        // ── 시작 / 종료 ───────────────────────────────────────

        public void Start()
        {
            _cts = new CancellationTokenSource();

            // ── 선 1: 판단 결과를 통에 넣는다 ──
            Router.SendToRemote += OnSendToRemote;

            // ── 선 2: 받은 메시지를 실행한다 ──
            _peer.MessageReceived += OnPeerMessage;

            // ── 연결 상태가 바뀌면 알림 ──
            Monitor.StateChanged += OnLinkStateChanged;

            _capture.Start();

            _sendLoop = Task.Run(() => SendLoopAsync(_cts.Token));
            _heartbeatLoop = Task.Run(() => HeartbeatLoopAsync(_cts.Token));

            // 연결됨 상태로 시작한다. 첫 응답이 오면 정상으로 바뀐다.
            Monitor.OnConnected();
        }

        public void Stop()
        {
            // 순서가 중요하다.
            // 삼키기부터 풀어야 입력이 막힌 채로 남지 않는다.
            Router.ForceComeBack();

            _cts?.Cancel();

            try
            {
                _outbox.CompleteAdding();
            }
            catch
            {
            }

            Router.SendToRemote -= OnSendToRemote;
            _peer.MessageReceived -= OnPeerMessage;
            Monitor.StateChanged -= OnLinkStateChanged;

            _capture.Stop();

            // 루프가 정리될 시간을 잠깐 준다.
            try { _sendLoop?.Wait(1000); } catch { }
            try { _heartbeatLoop?.Wait(1000); } catch { }

            _cts?.Dispose();
            _cts = null;
        }

        public void Dispose() => Stop();


        // ── 선 1: 보내기 ──────────────────────────────────────

        // ★ 이 함수는 후킹 함수 안에서 실행된다.
        //   절대 오래 걸리는 일을 하면 안 된다. 통에 넣고 바로 나간다.
        private void OnSendToRemote(InputMessage message)
        {
            try
            {
                if (!_outbox.IsAddingCompleted)
                    _outbox.Add(message);
            }
            catch (InvalidOperationException)
            {
                // 종료 중이라 통이 닫힌 경우. 무시해도 된다.
            }
        }

        // 통에서 하나씩 꺼내 실제로 보낸다.
        private async Task SendLoopAsync(CancellationToken token)
        {
            try
            {
                // GetConsumingEnumerable = 통에 뭔가 들어올 때까지 기다렸다가 꺼낸다.
                // 비어 있으면 여기서 잠들어 있으므로 CPU를 쓰지 않는다.
                foreach (InputMessage message in
                         _outbox.GetConsumingEnumerable(token))
                {
                    try
                    {
                        await _peer.SendAsync(message);
                    }
                    catch (Exception ex)
                    {
                        // 전송 하나가 실패해도 루프는 계속 돌아야 한다.
                        // 연결이 정말 끊겼는지는 하트비트가 판단한다.
                        Console.WriteLine($"전송 실패: {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 정상 종료
            }
        }


        // ── 선 2: 받기 ────────────────────────────────────────

        private void OnPeerMessage(InputMessage message)
        {
            switch (message.Type)
            {
                case MessageType.Ping:
                    // "살아있냐?" → 받은 번호 그대로 돌려준다.
                    //
                    // 여기는 후킹 함수 안이 아니므로 바로 보내도 된다.
                    // _ = 는 "결과를 기다리지 않는다" 는 뜻이다.
                    _ = ReplyPongAsync(message.Value1);
                    return;

                case MessageType.Pong:
                    // 답이 왔다. 보낸 시각을 꺼내서 왕복 시간을 계산한다.
                    if (_pingSentAt.TryRemove(message.Value1, out long sentAt))
                    {
                        double rttMs = ElapsedMs(
                            sentAt,
                            Stopwatch.GetTimestamp());

                        Monitor.OnPongReceived(rttMs);
                    }
                    return;

                default:
                    // 진짜 입력이다. 이 PC에서 실행한다.
                    //
                    // 받는 쪽은 아무 판단도 하지 않는다.
                    // 판단은 전부 보내는 쪽에서 끝냈다.
                    _sender.Apply(message);
                    return;
            }
        }

        private async Task ReplyPongAsync(int pingId)
        {
            try
            {
                // 하트비트는 PeerConnection 이 알아서 TCP로 보낸다.
                // 유실되면 "죽었다" 고 오판하게 되므로 반드시 도착해야 하고,
                // 그래서 UDP가 아니라 신뢰 채널을 쓴다.
                await _peer.SendAsync(new InputMessage
                {
                    Type = MessageType.Pong,
                    Value1 = pingId
                });
            }
            catch
            {
                // 답장 실패는 상대가 알아서 시간 초과로 처리한다.
            }
        }


        // ── 선 3, 4: 하트비트와 자동 복구 ─────────────────────

        private async Task HeartbeatLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(HeartbeatIntervalMs, token);

                    if (_peer.IsTcpConnected)
                    {
                        await SendPingAsync();
                        CheckPingTimeouts();
                    }
                    else
                    {
                        // 소켓이 이미 끊긴 걸 확인했다. 추측할 필요가 없다.
                        Monitor.OnHardFailure("TCP 연결 없음");
                    }

                    // ★ 선 4 — 자동 복구의 핵심
                    //
                    // 연결이 살아있을 때만 "아직 정상입니다" 신호를 보낸다.
                    // 끊겼으면 아무것도 안 한다.
                    // 그러면 2초 뒤 WindowsInputCapture 가 알아서 삼키기를 푼다.
                    //
                    // 이 한 줄이 "고장을 감지" 가 아니라
                    // "정상임을 증명" 하는 구조를 만든다.
                    if (Monitor.CanKeepSwallowing)
                        _capture.KeepAlive();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"하트비트 오류: {ex.Message}");
                }
            }
        }

        private async Task SendPingAsync()
        {
            int id = Interlocked.Increment(ref _nextPingId);

            _pingSentAt[id] = Stopwatch.GetTimestamp();

            try
            {
                await _peer.SendAsync(new InputMessage
                {
                    Type = MessageType.Ping,
                    Value1 = id
                });
            }
            catch
            {
                // 보내기 자체가 실패했다. 답이 올 리 없으므로 기록을 지운다.
                _pingSentAt.TryRemove(id, out _);
                Monitor.OnPingTimedOut();
            }
        }

        // 답이 안 온 질문들을 확인한다.
        private void CheckPingTimeouts()
        {
            long now = Stopwatch.GetTimestamp();

            // 기다릴 시간은 고정값이 아니다.
            // ConnectionMonitor 가 평소 응답 속도에 맞춰 계산해준다.
            int timeoutMs = Monitor.TimeoutMs;

            foreach (var pair in _pingSentAt)
            {
                if (ElapsedMs(pair.Value, now) <= timeoutMs)
                    continue;

                // 시간 초과. 목록에서 빼고 Monitor 에 알린다.
                //
                // TryRemove 로 확인하는 이유:
                //   바로 이 순간에 답이 도착해서 다른 스레드가 먼저
                //   꺼내갔을 수 있다. 그러면 시간 초과로 세면 안 된다.
                if (_pingSentAt.TryRemove(pair.Key, out _))
                    Monitor.OnPingTimedOut();
            }
        }

        private void OnLinkStateChanged(
            LinkState prev,
            LinkState next,
            string reason)
        {
            Console.WriteLine($"[연결] {prev} → {next}   ({reason})");

            if (next == LinkState.Lost)
            {
                // 커서를 즉시 내 PC로 되찾아온다.
                //
                // 이걸 안 해도 2초 뒤 감시 스레드가 삼키기를 풀지만,
                // 여기서 미리 알았으니 기다릴 이유가 없다.
                Router.ForceComeBack();
            }
        }


        // ── 도우미 ────────────────────────────────────────────

        // Stopwatch 눈금 차이를 밀리초로 바꾼다.
        //
        // DateTime 대신 Stopwatch 를 쓰는 이유:
        //   DateTime 은 사용자가 시계를 바꾸거나 시간 동기화가 일어나면
        //   값이 튄다. Stopwatch 는 그런 영향을 받지 않는다.
        private static double ElapsedMs(long startTicks, long nowTicks)
        {
            return (nowTicks - startTicks) * 1000.0 / Stopwatch.Frequency;
        }
    }
}
