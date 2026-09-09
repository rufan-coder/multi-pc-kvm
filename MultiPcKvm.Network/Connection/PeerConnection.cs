using System;
using System.Collections.Generic;
using System.Data;
using System.Text;

namespace MultiPcKvm.Network.Connection
{
    public class PeerConnection
    {
        public Guid PeerId { get; set; }

        public string IpAddress { get; set; } = string.Empty;

        public int Port { get; set; }

        //처리 해놓은것은 enum 으로 추가해야함

        //public ConnectionState State { get; set; }

        //public ConnectionType ConnectionType { get; set; }
    }
}
