using MultiPcKvm.Common;
using System;
using System.Collections.Generic;
using System.Text;
using System.Linq;
using System.Threading.Tasks;

namespace MultiPcKvm.Network.Connection
{
    // 여러 PC와의 네트워크 연결을 관리하는 클래스
    //
    // 지금은 ITransport 목록만 관리한다.
    // 나중에 PC가 여러 대가 되면
    // 각 PC마다 TcpTransport를 하나씩 등록할 수 있다.
    public class ConnectionManager
    {
        private readonly List<ITransport> _transports
            = new List<ITransport>();

        // 현재 등록된 연결 목록
        public IReadOnlyList<ITransport> Transports =>
            _transports.AsReadOnly();

        // 메시지를 받을 때마다 외부에 전달
        public event Action<InputMessage>? MessageReceived;

        // ---------------------------------------------------------
        // 연결 추가
        // ---------------------------------------------------------
        public void Add(ITransport transport)
        {
            if (_transports.Contains(transport))
                return;

            _transports.Add(transport);

            // 각 Transport의 메시지를
            // ConnectionManager에서도 받을 수 있도록 연결
            transport.MessageReceived += OnMessageReceived;
        }

        // ---------------------------------------------------------
        // 연결 제거
        // ---------------------------------------------------------
        public void Remove(ITransport transport)
        {
            if (!_transports.Contains(transport))
                return;

            transport.MessageReceived -= OnMessageReceived;

            _transports.Remove(transport);
        }

        // ---------------------------------------------------------
        // 등록된 모든 PC에 메시지 전송
        // ---------------------------------------------------------
        public async Task SendToAllAsync(InputMessage message)
        {
            // 연결된 PC만 선택
            List<ITransport> connected =
                _transports
                    .Where(t => t.IsConnected)
                    .ToList();

            // 각각에게 메시지 전송
            foreach (ITransport transport in connected)
            {
                try
                {
                    await transport.SendAsync(message);
                }
                catch (Exception ex)
                {
                    Console.WriteLine(
                        $"메시지 전송 실패: {ex.Message}");
                }
            }
        }

        // ---------------------------------------------------------
        // Transport에서 메시지가 들어오면
        // ConnectionManager를 사용하는 쪽에도 전달
        // ---------------------------------------------------------
        private void OnMessageReceived(InputMessage message)
        {
            MessageReceived?.Invoke(message);
        }

        // ---------------------------------------------------------
        // 모든 연결 종료
        // ---------------------------------------------------------
        public void DisconnectAll()
        {
            foreach (ITransport transport in _transports)
            {
                try
                {
                    transport.Disconnect();
                }
                catch
                {
                    // 개별 연결 종료 실패는 무시
                }
            }

            _transports.Clear();
        }
    }
}
