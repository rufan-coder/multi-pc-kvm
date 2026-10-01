using MultiPcKvm.Common;
using MultiPcKvm.Network.Connection;

namespace MultiPcKvm.App
{
    // ─────────────────────────────────────────────────────────────
    //  상대에게 입력 보내기 (휠 때문에 잠깐 필요한 우회)
    //
    //  PeerConnection.SendAsync(김기령님)는 아는 종류만 보내고 모르는 종류는 예외를 던진다.
    //  MouseWheel(16), FileRequest(17)는 새로 만든 종류라 아직 그 목록에 없다.
    //  그래서 이 둘만 TCP 로 바로 보낸다. 받는 쪽은 종류를 따지지 않고 넘겨준다.
    //
    //  김기령님이 PeerConnection.SendAsync 의 TCP 목록에 MouseWheel, FileRequest 를 넣으면
    //  이 파일은 지우고 전부 peer.SendAsync 로 바꾸면 된다.
    // ─────────────────────────────────────────────────────────────
    public static class PeerSend
    {
        public static Task SendAsync(PeerConnection peer, InputMessage message)
        {
            if (message.Type == MessageType.MouseWheel ||
                message.Type == MessageType.FileRequest)
            {
                return peer.Tcp.SendAsync(message);
            }

            return peer.SendAsync(message);
        }
    }
}
