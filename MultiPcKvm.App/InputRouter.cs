using MultiPcKvm.Common;

namespace MultiPcKvm.App
{
    // 커서가 지금 어느 PC에 있는가
    public enum CursorLocation
    {
        Local,      // 내 PC
        Remote      // 상대 PC
    }

    // 상대 PC 화면이 내 화면의 어느 쪽에 붙어 있는가
    public enum RemotePosition
    {
        Left,
        Right,
        Top,
        Bottom
    }

    // ─────────────────────────────────────────────────────────────
    //  입력을 어디로 보낼지 결정한다. 이 프로젝트의 두뇌에 해당한다.
    //
    //  여기까지 만든 조각들을 이어붙이는 자리다.
    //    가로채기(Capture) → [ 여기 ] → 상대 PC로 전송
    //                          ↓
    //                    삼키기 켜고 끄기
    //                    내 커서 위치 되돌리기
    //
    //  ─── 판단을 한쪽에서만 하는 이유 ───
    //
    //  "커서가 지금 어느 PC에 있는가" 를 두 PC가 각자 판단하면,
    //  통신이 한 번만 어긋나도 양쪽 생각이 달라진다.
    //  "둘 다 내 차례다" 또는 "둘 다 상대 차례다" 가 되면 복구가 어렵다.
    //
    //  그래서 판단은 보내는 쪽에서만 한다.
    //  받는 쪽은 전달받은 좌표대로 실행하기만 하고 아무 판단도 하지 않는다.
    // ─────────────────────────────────────────────────────────────
    public class InputRouter
    {
        private readonly IInputCapture _capture;
        private readonly IInputSender _localSender;

        // ── 화면 정보 ─────────────────────────────────────────

        // 내 화면 크기
        public int LocalWidth { get; set; } = 1920;
        public int LocalHeight { get; set; } = 1080;

        // 상대 화면이 어느 쪽에 있는지, 그리고 크기
        public RemotePosition RemoteAt { get; set; } = RemotePosition.Right;
        public int RemoteWidth { get; set; } = 1920;
        public int RemoteHeight { get; set; } = 1080;


        // ── 현재 상태 ─────────────────────────────────────────

        public CursorLocation Location { get; private set; } = CursorLocation.Local;

        // 상대 화면에서 커서가 있다고 계산된 위치.
        // 이동량을 계속 더해서 유지한다.
        public int RemoteX { get; private set; }
        public int RemoteY { get; private set; }


        // ── 바깥으로 내보내는 것 ──────────────────────────────

        // 상대 PC에 보낼 메시지. 네트워크 담당이 이걸 받아서 보내면 된다.
        public event Action<InputMessage>? SendToRemote;

        // 커서가 넘어가거나 돌아올 때 알려준다. (화면 표시용)
        public event Action<CursorLocation, CursorLocation, string>? LocationChanged;


        public InputRouter(IInputCapture capture, IInputSender localSender)
        {
            _capture = capture;
            _localSender = localSender;

            // 가로챈 입력을 전부 이쪽으로 받는다.
            _capture.InputCaptured += OnInput;
        }


        // ── 입력이 들어올 때마다 불린다 ───────────────────────

        private void OnInput(InputMessage msg)
        {
            switch (msg.Type)
            {
                case MessageType.MouseMove:
                    // 화면 좌표가 들어왔다는 건 내 PC에서 커서가 움직였다는 뜻이다.
                    // 경계에 닿았는지만 본다.
                    if (Location == CursorLocation.Local)
                        CheckEdge(msg.Value1, msg.Value2);
                    break;

                case MessageType.MouseMoveDelta:
                    // 이동량이 들어왔다는 건 삼키는 중이라는 뜻이다.
                    if (Location == CursorLocation.Remote)
                        MoveOnRemote(msg.Value1, msg.Value2);
                    break;

                default:
                    // 버튼과 키는 판단할 게 없다.
                    // 커서가 상대에게 있으면 그대로 넘기고, 내 PC에 있으면 아무것도 안 한다.
                    // (내 PC에 있을 때는 삼키지 않으므로 Windows 가 알아서 처리한다)
                    if (Location == CursorLocation.Remote)
                        SendToRemote?.Invoke(msg);
                    break;
            }
        }


        // ── 내 PC → 상대 PC ───────────────────────────────────

        // 커서가 화면 경계에 닿았는지 확인한다.
        private void CheckEdge(int x, int y)
        {
            bool atEdge = RemoteAt switch
            {
                RemotePosition.Right  => x >= LocalWidth - 1,
                RemotePosition.Left   => x <= 0,
                RemotePosition.Top    => y <= 0,
                RemotePosition.Bottom => y >= LocalHeight - 1,
                _ => false
            };

            if (atEdge)
                GoToRemote(x, y);
        }

        // 커서를 상대 PC로 넘긴다.
        private void GoToRemote(int x, int y)
        {
            // ★ 비율 변환은 여기서 딱 한 번만 한다.
            //
            //   내 화면 세로 1080, 상대 1440 이라면
            //   내 화면 540 번째 줄은 상대 화면 720 번째 줄에 해당한다.
            //
            //   매번 환산하면 안 되는 이유:
            //     나눗셈에서 소수점이 잘려나간다. 그게 매번 쌓이면
            //     커서가 미세하게 떨리거나 조금씩 밀린다.
            //   그래서 넘어가는 순간에만 환산하고, 그 뒤로는 이동량만 더한다.
            switch (RemoteAt)
            {
                case RemotePosition.Right:
                    RemoteX = 0;                              // 상대 화면 왼쪽 끝으로 들어간다
                    RemoteY = Map(y, LocalHeight, RemoteHeight);
                    break;

                case RemotePosition.Left:
                    RemoteX = RemoteWidth - 1;                // 상대 화면 오른쪽 끝으로 들어간다
                    RemoteY = Map(y, LocalHeight, RemoteHeight);
                    break;

                case RemotePosition.Top:
                    RemoteX = Map(x, LocalWidth, RemoteWidth);
                    RemoteY = RemoteHeight - 1;               // 상대 화면 아래쪽 끝으로 들어간다
                    break;

                case RemotePosition.Bottom:
                    RemoteX = Map(x, LocalWidth, RemoteWidth);
                    RemoteY = 0;                              // 상대 화면 위쪽 끝으로 들어간다
                    break;
            }

            // 순서가 중요하다. 상태를 먼저 바꾸고 삼키기를 켠다.
            CursorLocation prev = Location;
            Location = CursorLocation.Remote;

            _capture.SwallowInput = true;

            LocationChanged?.Invoke(prev, Location,
                $"내 화면 ({x}, {y}) → 상대 화면 ({RemoteX}, {RemoteY})");

            // 상대에게 첫 좌표를 알려준다.
            SendToRemote?.Invoke(new InputMessage
            {
                Type = MessageType.MouseMove,
                Value1 = RemoteX,
                Value2 = RemoteY
            });
        }


        // ── 상대 PC 위에서 움직이는 중 ────────────────────────

        private void MoveOnRemote(int dx, int dy)
        {
            // ★ 이동량은 더한다. 덮어쓰면 움직인 거리가 사라진다.
            int nx = RemoteX + dx;
            int ny = RemoteY + dy;

            // 상대 화면 밖으로 나가려 하는가? 그렇다면 내 PC로 돌아올 때다.
            //
            // 들어간 쪽의 반대편이 아니라 "들어간 쪽" 으로 되돌아 나온다.
            // 상대가 오른쪽에 있으면 상대 화면 왼쪽 끝으로 나와야 내 화면 오른쪽으로 돌아온다.
            bool leaving = RemoteAt switch
            {
                RemotePosition.Right  => nx < 0,
                RemotePosition.Left   => nx > RemoteWidth - 1,
                RemotePosition.Top    => ny > RemoteHeight - 1,
                RemotePosition.Bottom => ny < 0,
                _ => false
            };

            if (leaving)
            {
                ComeBack(nx, ny);
                return;
            }

            // 상대 화면 안에 머무르도록 자른다.
            RemoteX = Math.Clamp(nx, 0, RemoteWidth - 1);
            RemoteY = Math.Clamp(ny, 0, RemoteHeight - 1);

            SendToRemote?.Invoke(new InputMessage
            {
                Type = MessageType.MouseMove,
                Value1 = RemoteX,
                Value2 = RemoteY
            });
        }


        // ── 상대 PC → 내 PC ───────────────────────────────────

        // 커서를 내 PC로 되찾아온다.
        public void ComeBack(int lastRemoteX, int lastRemoteY)
        {
            if (Location == CursorLocation.Local)
                return;

            // 내 화면 어디로 돌아올지 계산한다. 넘어갈 때의 반대 과정이다.
            int localX, localY;

            switch (RemoteAt)
            {
                case RemotePosition.Right:
                    localX = LocalWidth - 1;
                    localY = Map(lastRemoteY, RemoteHeight, LocalHeight);
                    break;

                case RemotePosition.Left:
                    localX = 0;
                    localY = Map(lastRemoteY, RemoteHeight, LocalHeight);
                    break;

                case RemotePosition.Top:
                    localX = Map(lastRemoteX, RemoteWidth, LocalWidth);
                    localY = 0;
                    break;

                default: // Bottom
                    localX = Map(lastRemoteX, RemoteWidth, LocalWidth);
                    localY = LocalHeight - 1;
                    break;
            }

            localX = Math.Clamp(localX, 0, LocalWidth - 1);
            localY = Math.Clamp(localY, 0, LocalHeight - 1);

            // ★ 삼키기를 먼저 끈다. 켜진 채로 커서를 옮기면 그 이동마저 막힌다.
            _capture.SwallowInput = false;

            CursorLocation prev = Location;
            Location = CursorLocation.Local;

            // 내 커서를 화면 경계에 갖다 놓는다.
            _localSender.Apply(new InputMessage
            {
                Type = MessageType.MouseMove,
                Value1 = localX,
                Value2 = localY
            });

            LocationChanged?.Invoke(prev, Location,
                $"상대 화면 ({lastRemoteX}, {lastRemoteY}) → 내 화면 ({localX}, {localY})");
        }

        // 연결이 끊겼을 때 바깥에서 부른다. 조건 없이 커서를 되찾아온다.
        public void ForceComeBack()
        {
            if (Location == CursorLocation.Remote)
                ComeBack(RemoteX, RemoteY);
        }


        // ── 도우미 ────────────────────────────────────────────

        // 한 화면의 위치를 다른 화면의 같은 비율 위치로 바꾼다.
        //
        // long 으로 바꿔서 곱하는 이유:
        //   int 끼리 곱하면 값이 너무 커져서 넘칠 수 있다.
        //   4K 화면이면 3840 × 2160 = 800만이라 아직 괜찮지만,
        //   나중에 여러 모니터를 합치면 위험해진다. 미리 막아둔다.
        private static int Map(int value, int fromSize, int toSize)
        {
            if (fromSize <= 1)
                return 0;

            return (int)((long)value * (toSize - 1) / (fromSize - 1));
        }
    }
}
