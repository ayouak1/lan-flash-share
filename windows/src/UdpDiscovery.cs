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
        public string ChatHash = string.Empty;
        public string LastFetchedChatHash = string.Empty;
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
        public event Action<int> PeerCountUpdated;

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

        private BeaconPacket BuildBeaconPacket()
        {
            int count;
            long totalSize;
            _server.GetStats(out count, out totalSize);
            return new BeaconPacket
            {
                Version = 1,
                Id = _nodeId,
                Port = _server.Port,
                Count = count,
                TotalSize = totalSize,
                ChatCount = _server.Chat.Count,
                ChatHash = _server.Chat.ChatHash
            };
        }

        public void BroadcastNow()
        {
            if (_udp == null) return;
            BroadcastPacket(BuildBeaconPacket());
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
                        SendPacketTo(BuildBeaconPacket(), res.RemoteEndPoint);
                        continue;
                    }

                    if (pkt.Bye)
                    {
                        bool removed = false;
                        int peerCount = 0;
                        lock (_lock)
                        {
                            removed = _peers.Remove(pkt.Id);
                            peerCount = _peers.Count;
                        }
                        if (removed)
                        {
                            NotifyFilesChanged();
                            NotifyPeerCountChanged(peerCount);
                        }
                        continue;
                    }

                    if (pkt.Port <= 0) continue;

                    string senderIp = res.RemoteEndPoint.Address.ToString();
                    bool needFetchFiles = false;
                    bool filesCleared = false;
                    bool needFetchChat = false;
                    bool peerCountChanged = false;
                    int currentPeerCount = 0;
                    long fetchGen = 0;
                    string peerChatHash = pkt.ChatHash ?? string.Empty;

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
                                ManifestLoaded = pkt.Count <= 0,
                                ChatHash = peerChatHash
                            };
                            _peers[pkt.Id] = state;
                            peerCountChanged = true;
                            currentPeerCount = _peers.Count;
                            if (pkt.Count > 0)
                            {
                                needFetchFiles = true;
                                fetchGen = state.Generation;
                            }
                        }
                        else
                        {
                            state.LastSeenUtc = DateTime.UtcNow;
                            state.ChatHash = peerChatHash;
                            if (pkt.Count <= 0)
                            {
                                if (state.Files.Count > 0)
                                {
                                    state.Files.Clear();
                                    filesCleared = true;
                                }
                                state.Ip = senderIp;
                                state.Port = pkt.Port;
                                state.Count = 0;
                                state.TotalSize = 0;
                                state.ManifestLoaded = true;
                            }
                            else if (!state.ManifestLoaded || state.Ip != senderIp || state.Port != pkt.Port ||
                                state.Count != pkt.Count || state.TotalSize != pkt.TotalSize)
                            {
                                state.Ip = senderIp;
                                state.Port = pkt.Port;
                                state.Count = pkt.Count;
                                state.TotalSize = pkt.TotalSize;
                                state.Generation++;
                                state.ManifestLoaded = false;
                                needFetchFiles = true;
                                fetchGen = state.Generation;
                            }
                        }

                        if (!string.IsNullOrEmpty(peerChatHash) &&
                            peerChatHash != _server.Chat.ChatHash &&
                            peerChatHash != state.LastFetchedChatHash)
                        {
                            state.LastFetchedChatHash = peerChatHash;
                            needFetchChat = true;
                        }
                    }

                    if (peerCountChanged) NotifyPeerCountChanged(currentPeerCount);
                    if (filesCleared) NotifyFilesChanged();

                    if (needFetchFiles)
                    {
                        string peerId = pkt.Id;
                        string ip = senderIp;
                        int port = pkt.Port;
                        long gen = fetchGen;
                        var fetchTask = Task.Run(() => FetchManifestAsync(peerId, ip, port, gen));
                        GC.KeepAlive(fetchTask);
                    }

                    if (needFetchChat)
                    {
                        string peerId = pkt.Id;
                        string ip = senderIp;
                        int port = pkt.Port;
                        string expectedHash = peerChatHash;
                        var chatTask = Task.Run(() => FetchChatAsync(peerId, ip, port, expectedHash));
                        GC.KeepAlive(chatTask);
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
                    int peerCount = 0;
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
                        peerCount = _peers.Count;
                    }
                    if (changed)
                    {
                        NotifyFilesChanged();
                        NotifyPeerCountChanged(peerCount);
                    }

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

        private async Task FetchChatAsync(string peerId, string ip, int port, string expectedHash)
        {
            try
            {
                string json = await MultiDownloader.HttpGetStringAsync(ip, port, "/chat").ConfigureAwait(false);
                ChatSyncPayload payload = Protocol.FromJson<ChatSyncPayload>(json);
                if (payload != null && payload.Messages != null && payload.Messages.Count > 0)
                {
                    _server.Chat.MergeMessages(payload.Messages);
                }
            }
            catch
            {
                lock (_lock)
                {
                    PeerState state;
                    if (_peers.TryGetValue(peerId, out state) && state.LastFetchedChatHash == expectedHash)
                    {
                        state.LastFetchedChatHash = string.Empty;
                    }
                }
            }
        }

        public async Task SendChatMessageAsync(string senderName, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            ChatMessage msg = _server.Chat.CreateLocalMessage(_nodeId, senderName, text.Trim());
            _server.Chat.MergeMessages(new[] { msg });
            BroadcastNow();

            List<IPEndPoint> targets = new List<IPEndPoint>();
            lock (_lock)
            {
                foreach (KeyValuePair<string, PeerState> kv in _peers)
                {
                    IPAddress ip;
                    if (kv.Value.Port > 0 && IPAddress.TryParse(kv.Value.Ip, out ip))
                    {
                        targets.Add(new IPEndPoint(ip, kv.Value.Port));
                    }
                }
            }

            if (targets.Count == 0) return;

            ChatSyncPayload payload = new ChatSyncPayload
            {
                Messages = new List<ChatMessage> { msg }
            };
            string json = Protocol.ToJson(payload);

            List<Task> tasks = new List<Task>();
            for (int i = 0; i < targets.Count; i++)
            {
                string targetIp = targets[i].Address.ToString();
                int targetPort = targets[i].Port;
                tasks.Add(Task.Run(async delegate
                {
                    try
                    {
                        await MultiDownloader.HttpPostJsonAsync(targetIp, targetPort, "/chat", json, 2500).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Anti-entropy beacon will sync any missed peer
                    }
                }));
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        public int GetOnlinePeerCount()
        {
            lock (_lock)
            {
                return _peers.Count;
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

        private void NotifyPeerCountChanged(int count)
        {
            Action<int> handler = PeerCountUpdated;
            if (handler != null)
            {
                handler(count);
            }
        }
    }
}
