using System;
using System.Collections.Generic;
using System.Text;

namespace MultiPcKvm.Network.Connection
{
    public class ConnectionManager
    {
        private readonly Dictionary<Guid, PeerConnection> _connections = new();

        public IReadOnlyCollection<PeerConnection> Connections
            => _connections.Values;

        public void Add(PeerConnection connection)
        {
            _connections[connection.PeerId] = connection;
        }

        public void Remove(Guid peerId)
        {
            _connections.Remove(peerId);
        }

        public PeerConnection? Get(Guid peerId)
        {
            return _connections.GetValueOrDefault(peerId);
        }
    }
}
