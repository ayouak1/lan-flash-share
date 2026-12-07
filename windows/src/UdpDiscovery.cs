using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LanFlashShare
{
    public class PeerState
    {
        public string NodeId;
        public string Ip;
        public int Port;
        public int Count;
        public long TotalSize;
        public DateTime LastSeenUtc;
        public long Generation;
        public bool ManifestLoaded;
        public List<RemoteFileItem> Files = new List<RemoteFileItem>();
    }

    public class UdpDiscovery : IDisposable
    {
        private readonly string _nodeId;
        private readonly HttpFileServer _server;
        private readonly bool _ignoreSelf;
        private readonly object _lock = new object();
        private readonly Dictionary<string, PeerState> _peers = new Dictionary<string, PeerState>();

        private UdpClient _udp;
        private CancellationTokenSource _cts;

        public event Action<List<RemoteFileItem>> RemoteFilesUpdated;

        public string NodeId
        {
            get { return _nodeId; }
        }

        public UdpDiscovery(HttpFileServer server, bool ignoreSelf = true)
        {
            _nodeId = Protocol.GenerateNodeId();
            _server = server;
            _ignoreSelf = ignoreSelf;
        }

        public void Start()
        {
            if (_udp != null) return;

            _udp = new UdpClient();
            _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udp.Client.Bind(new IPEndPoint(IPAddress.Any, Protocol.DiscoveryPort));
            _udp.EnableBroadcast = true;

            _cts = new CancellationTokenSource();
            var rxTask = Task.Run(delegate { ReceiveLoopAsync(_cts.Token); });
            var txTask = Task.Run(delegate { BeaconAndExpiryLoopAsync(_cts.Token); });
            GC.KeepAlive(rxTask);
            GC.KeepAlive(txTask);

            SendDiscoverProbe();
        }

        public void Stop()
        {
            SendBye();
            if (_cts != null)
            {
                _cts.Cancel();
                _cts.Dispose();
                _cts = null;
            }
            if (_udp != null)
            {
                try { _udp.Close(); } catch { }
                _udp = null;
            }
        }

        public void Dispose()
        {
            Stop();
        }

        public void SendDiscoverProbe()
        {
            BeaconPacket probe = new BeaconPacket
            {
                Version = 1,
                Id = _nodeId,
                Discover = true
            };
            BroadcastPacket(probe);
        }

        public void BroadcastNow()
        {
            int count;
            long totalSize;
            _server.GetStats(out count, out totalSize);
            if (count <= 0) return;

            BeaconPacket pkt = new BeaconPacket
            {
                Version = 1,
                Id = _nodeId,
                Port = _server.Port,
                Count = count,
                TotalSize = totalSize
            };
            BroadcastPacket(pkt);
        }

        public void SendBye()
        {
            if (_udp == null) return;
            BeaconPacket bye = new BeaconPacket
            {
                Version = 1,
                Id = _nodeId,
                Bye = true
            };
            BroadcastPacket(bye);
        }

        private void BroadcastPacket(BeaconPacket pkt)
        {
            if (_udp == null) return;
            try
            {
                string json = Protocol.ToJson(pkt);
                byte[] data = Encoding.UTF8.GetBytes(json);
                List<IPAddress> targets = Protocol.GetBroadcastAddresses();
                for (int i = 0; i < targets.Count; i++)
                {
                    try
                    {
                        IPEndPoint ep = new IPEndPoint(targets[i], Protocol.DiscoveryPort);
                        _udp.Send(data, data.Length, ep);
                    }
                    catch
                    {
                        // Ignore per-interface send failure
                    }
                }
            }
            catch
            {
                // Ignore
            }
        }

        private void SendPacketTo(BeaconPacket pkt, IPEndPoint target)
        {
            if (_udp == null) return;
            try
            {
                string json = Protocol.ToJson(pkt);
                byte[] data = Encoding.UTF8.GetBytes(json);
                _udp.Send(data, data.Length, target);
            }
            catch
            {
                // Ignore
            }
        }

        private async Task ReceiveLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _udp != null)
            {
                bool errorDelay = false;
                try
                {
                    UdpReceiveResult res = await _udp.ReceiveAsync().ConfigureAwait(false);
                    string json = Encoding.UTF8.GetString(res.Buffer);
                    BeaconPacket pkt = Protocol.FromJson<BeaconPacket>(json);
                    if (pkt == null || string.IsNullOrEmpty(pkt.Id)) continue;
                    if (_ignoreSelf && pkt.Id == _nodeId) continue;

                    if (pkt.Discover)
                    {
                        int count;
                        long totalSize;
                        _server.GetStats(out count, out totalSize);
                        if (count > 0)
                        {
                            BeaconPacket reply = new BeaconPacket
                            {
                                Version = 1,
                                Id = _nodeId,
                                Port = _server.Port,
                                Count = count,
                                TotalSize = totalSize
                            };
                            SendPacketTo(reply, res.RemoteEndPoint);
                        }
                        continue;
                    }

                    if (pkt.Bye || pkt.Count <= 0)
                    {
                        bool removed = false;
                        lock (_lock)
                        {
                            removed = _peers.Remove(pkt.Id);
                        }
                        if (removed) NotifyFilesChanged();
                        continue;
                    }

                    string senderIp = res.RemoteEndPoint.Address.ToString();
                    bool needFetch = false;
                    long fetchGen = 0;
                    lock (_lock)
                    {
                        PeerState state;
                        if (!_peers.TryGetValue(pkt.Id, out state))
                        {
                            state = new PeerState
                            {
                                NodeId = pkt.Id,
                                Ip = senderIp,
                                Port = pkt.Port,
                                Count = pkt.Count,
                                TotalSize = pkt.TotalSize,
                                LastSeenUtc = DateTime.UtcNow,
                                Generation = 1,
                                ManifestLoaded = false
                            };
                            _peers[pkt.Id] = state;
                            needFetch = true;
                            fetchGen = state.Generation;
                        }
                        else
                        {
                            state.LastSeenUtc = DateTime.UtcNow;
                            if (!state.ManifestLoaded || state.Ip != senderIp || state.Port != pkt.Port ||
                                state.Count != pkt.Count || state.TotalSize != pkt.TotalSize)
                            {
                                state.Ip = senderIp;
                                state.Port = pkt.Port;
                                state.Count = pkt.Count;
                                state.TotalSize = pkt.TotalSize;
                                state.Generation++;
                                state.ManifestLoaded = false;
                                needFetch = true;
                                fetchGen = state.Generation;
                            }
                        }
                    }

                    if (needFetch)
                    {
                        string peerId = pkt.Id;
                        string ip = senderIp;
                        int port = pkt.Port;
                        long gen = fetchGen;
                        var fetchTask = Task.Run(() => FetchManifestAsync(peerId, ip, port, gen));
                        GC.KeepAlive(fetchTask);
                    }
                }
                catch
                {
                    if (ct.IsCancellationRequested) break;
                    errorDelay = true;
                }
                if (errorDelay)
                {
                    try { await Task.Delay(100, ct).ConfigureAwait(false); } catch { break; }
                }
            }
        }

        private async Task BeaconAndExpiryLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    BroadcastNow();

                    bool changed = false;
                    DateTime cutoff = DateTime.UtcNow.AddMilliseconds(-Protocol.PeerTimeoutMs);
                    lock (_lock)
                    {
                        List<string> expired = new List<string>();
                        foreach (KeyValuePair<string, PeerState> kv in _peers)
                        {
                            if (kv.Value.LastSeenUtc < cutoff)
                            {
                                expired.Add(kv.Key);
                            }
                        }
                        for (int i = 0; i < expired.Count; i++)
                        {
                            _peers.Remove(expired[i]);
                            changed = true;
                        }
                    }
                    if (changed) NotifyFilesChanged();

                    await Task.Delay(Protocol.BeaconIntervalMs, ct).ConfigureAwait(false);
                }
                catch
                {
                    if (ct.IsCancellationRequested) break;
                }
            }
        }

        private async Task FetchManifestAsync(string peerId, string ip, int port, long expectedGen)
        {
            try
            {
                string json = await MultiDownloader.HttpGetStringAsync(ip, port, "/manifest").ConfigureAwait(false);
                ManifestResponse manifest = Protocol.FromJson<ManifestResponse>(json);
                if (manifest == null || manifest.Files == null) return;

                List<RemoteFileItem> items = new List<RemoteFileItem>();
                for (int i = 0; i < manifest.Files.Count; i++)
                {
                    SharedFileDto dto = manifest.Files[i];
                    items.Add(new RemoteFileItem
                    {
                        NodeId = peerId,
                        Ip = ip,
                        Port = port,
                        Fid = dto.Fid,
                        Name = dto.Name,
                        Size = dto.Size
                    });
                }

                bool updated = false;
                lock (_lock)
                {
                    PeerState state;
                    if (_peers.TryGetValue(peerId, out state) && state.Generation == expectedGen)
                    {
                        state.Files = items;
                        state.ManifestLoaded = true;
                        updated = true;
                    }
                }

                if (updated) NotifyFilesChanged();
            }
            catch
            {
                // Manifest fetch failed; ManifestLoaded stays false so next beacon retries
            }
        }

        public List<RemoteFileItem> GetAllRemoteFiles()
        {
            List<RemoteFileItem> all = new List<RemoteFileItem>();
            lock (_lock)
            {
                foreach (KeyValuePair<string, PeerState> kv in _peers)
                {
                    all.AddRange(kv.Value.Files);
                }
            }
            return all;
        }

        private void NotifyFilesChanged()
        {
            Action<List<RemoteFileItem>> handler = RemoteFilesUpdated;
            if (handler != null)
            {
                handler(GetAllRemoteFiles());
            }
        }
    }
}
