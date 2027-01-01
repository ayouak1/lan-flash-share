using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LanFlashShare;

class ProtocolTests
{
    static int Main()
    {
        try
        {
            RunAllAsync().GetAwaiter().GetResult();
            Console.WriteLine("[PASS] All tests passed!");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[FAIL] " + ex);
            return 1;
        }
    }

    static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception("Assertion failed: " + msg);
    }

    static string ComputeSha256(string path)
    {
        using (SHA256 sha = SHA256.Create())
        using (FileStream fs = File.OpenRead(path))
        {
            byte[] hash = sha.ComputeHash(fs);
            return BitConverter.ToString(hash).Replace("-", "");
        }
    }

    static async Task RunAllAsync()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "LanFlashTest_" + Guid.NewGuid().ToString("N").Substring(0, 8));
        string srcDir = Path.Combine(tempRoot, "src");
        string dstDir = Path.Combine(tempRoot, "dst");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(dstDir);

        try
        {
            // 1. Filename sanitization & image extension detection
            Assert(MultiDownloader.SanitizeFileName("../../evil.txt") == "evil.txt", "Sanitize traversal");
            Assert(MultiDownloader.SanitizeFileName("") == "download.bin", "Sanitize empty");
            Assert(Protocol.IsImageFile("photo.webp") && Protocol.IsImageFile("IMG_0001.HEIC") && Protocol.IsImageFile("shot.heif"), "Modern image formats recognized");
            Assert(!Protocol.IsImageFile("archive.zip"), "Non-image rejected");

            // 2. Create test files: 0-byte, 128KB, 16MB random, Unicode name
            string emptyFile = Path.Combine(srcDir, "empty.bin");
            File.WriteAllBytes(emptyFile, new byte[0]);

            string smallFile = Path.Combine(srcDir, "测试文档_128KB.dat");
            byte[] smallData = new byte[128 * 1024 + 37];
            new Random(42).NextBytes(smallData);
            File.WriteAllBytes(smallFile, smallData);

            string bigFile = Path.Combine(srcDir, "big_16mb.bin");
            byte[] bigData = new byte[16 * 1024 * 1024 + 123];
            new Random(99).NextBytes(bigData);
            File.WriteAllBytes(bigFile, bigData);

            using (HttpFileServer server = new HttpFileServer())
            {
                server.Start(0);
                server.AddFiles(new[] { emptyFile, smallFile, bigFile });
                List<SharedFileEntry> shared = server.GetSharedFilesSnapshot();
                Assert(shared.Count == 3, "Expected 3 shared files");

                // 3. Manifest test
                string manifestJson = await MultiDownloader.HttpGetStringAsync("127.0.0.1", server.Port, "/manifest");
                ManifestResponse manifest = Protocol.FromJson<ManifestResponse>(manifestJson);
                Assert(manifest != null && manifest.Files != null && manifest.Files.Count == 3, "Manifest count == 3");

                // 4. Download 0-byte file
                RemoteFileItem itemEmpty = new RemoteFileItem
                {
                    NodeId = "test",
                    Ip = "127.0.0.1",
                    Port = server.Port,
                    Fid = shared[0].Fid,
                    Name = shared[0].Name,
                    Size = shared[0].Size
                };
                string savedEmpty = await MultiDownloader.DownloadFileAsync(itemEmpty, dstDir, null, CancellationToken.None);
                Assert(new FileInfo(savedEmpty).Length == 0, "Empty file length == 0");

                // 5. Download small file + collision rename test
                RemoteFileItem itemSmall = new RemoteFileItem
                {
                    NodeId = "test",
                    Ip = "127.0.0.1",
                    Port = server.Port,
                    Fid = shared[1].Fid,
                    Name = shared[1].Name,
                    Size = shared[1].Size
                };
                string savedSmall1 = await MultiDownloader.DownloadFileAsync(itemSmall, dstDir, null, CancellationToken.None);
                string savedSmall2 = await MultiDownloader.DownloadFileAsync(itemSmall, dstDir, null, CancellationToken.None);
                Assert(savedSmall1 != savedSmall2, "Collision rename creates distinct file");
                Assert(ComputeSha256(smallFile) == ComputeSha256(savedSmall1), "Small file SHA256 mismatch");
                Assert(ComputeSha256(smallFile) == ComputeSha256(savedSmall2), "Small file #2 SHA256 mismatch");

                // 6. Download 16MB file with 6 parallel Range connections
                RemoteFileItem itemBig = new RemoteFileItem
                {
                    NodeId = "test",
                    Ip = "127.0.0.1",
                    Port = server.Port,
                    Fid = shared[2].Fid,
                    Name = shared[2].Name,
                    Size = shared[2].Size
                };
                double maxSpeed = 0;
                string savedBig = await MultiDownloader.DownloadFileAsync(
                    itemBig,
                    dstDir,
                    delegate(long done, long total, double speed) { if (speed > maxSpeed) maxSpeed = speed; },
                    CancellationToken.None);
                Assert(ComputeSha256(bigFile) == ComputeSha256(savedBig), "Big 16MB parallel file SHA256 mismatch");
                Console.WriteLine("[INFO] 16MB 6-conn loopback speed: " + Protocol.FormatSpeed(maxSpeed));

                // 7. Range 416 & 404 edge cases
                string status404 = await SendRawHttpStatus("127.0.0.1", server.Port, "GET /file/9999 HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
                Assert(status404.Contains("404"), "Expected 404 for unknown fid, got: " + status404);

                bool http404Threw = false;
                try
                {
                    await MultiDownloader.HttpGetStringAsync("127.0.0.1", server.Port, "/nonexistent");
                }
                catch (IOException)
                {
                    http404Threw = true;
                }
                Assert(http404Threw, "HttpGetStringAsync should throw IOException on 404");

                string status416 = await SendRawHttpStatus("127.0.0.1", server.Port,
                    string.Format("GET /file/{0} HTTP/1.1\r\nHost: localhost\r\nRange: bytes=999999999-\r\nConnection: close\r\n\r\n", shared[2].Fid));
                Assert(status416.Contains("416"), "Expected 416 for out-of-bounds range, got: " + status416);

                // 7b. Reject 200 OK when Range start > 0 (prevents silent corruption on 6-conn download)
                TcpListener fakeServer = new TcpListener(System.Net.IPAddress.Loopback, 0);
                try
                {
                    fakeServer.Start();
                    int fakePort = ((System.Net.IPEndPoint)fakeServer.LocalEndpoint).Port;
                    Task fakeTask = Task.Run(async delegate
                    {
                        for (int c = 0; c < 6; c++)
                        {
                            try
                            {
                                using (TcpClient cli = await fakeServer.AcceptTcpClientAsync())
                                using (NetworkStream ns = cli.GetStream())
                                {
                                    byte[] buf = new byte[1024];
                                    await ns.ReadAsync(buf, 0, buf.Length);
                                    byte[] hdr = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 3145728\r\nConnection: close\r\n\r\n");
                                    await ns.WriteAsync(hdr, 0, hdr.Length);
                                }
                            }
                            catch { break; }
                        }
                    });
                    RemoteFileItem fakeItem = new RemoteFileItem
                    {
                        NodeId = "fake",
                        Ip = "127.0.0.1",
                        Port = fakePort,
                        Fid = "1",
                        Name = "fake.bin",
                        Size = 3 * 1024 * 1024
                    };
                    bool rejected200OnRange = false;
                    try
                    {
                        await MultiDownloader.DownloadFileAsync(fakeItem, dstDir, null, CancellationToken.None);
                    }
                    catch (Exception)
                    {
                        rejected200OnRange = true;
                    }
                    Assert(rejected200OnRange, "DownloadFileAsync must reject 200 OK on start > 0 range request");
                    fakeServer.Stop();
                    try { await fakeTask; } catch { }
                }
                finally
                {
                    try { fakeServer.Stop(); } catch { }
                }

                // 8. UDP Discovery loopback test (2 instances on same machine with SO_REUSEADDR)
                using (HttpFileServer emptyServer = new HttpFileServer())
                {
                    emptyServer.Start(0);
                    using (UdpDiscovery sharer = new UdpDiscovery(server, true))
                    using (UdpDiscovery receiver = new UdpDiscovery(emptyServer, true))
                    {
                        ManualResetEventSlim discovered = new ManualResetEventSlim(false);
                        ManualResetEventSlim removed = new ManualResetEventSlim(false);
                        List<RemoteFileItem> latest = null;

                        receiver.RemoteFilesUpdated += delegate(List<RemoteFileItem> items)
                        {
                            latest = items;
                            if (items.Count == 3) discovered.Set();
                            if (discovered.IsSet && items.Count == 0) removed.Set();
                        };

                        sharer.Start();
                        receiver.Start();
                        sharer.BroadcastNow();

                        Assert(discovered.Wait(4000), "UDP discovery did not discover 3 files within 4s");
                        Assert(latest != null && latest.Count == 3, "Discovered file count == 3");

                        sharer.SendBye();
                        Assert(removed.Wait(3000), "UDP bye did not clear peer within 3s");
                    }
                }

                // 9. ChatStore + HTTP /chat + P2P history relay test
                ChatStore store = new ChatStore();
                ChatMessage m1 = new ChatMessage { Id = "n1-100-1", SenderId = "n1", SenderName = "A", Text = "你好", Ts = 100 };
                ChatMessage m2 = new ChatMessage { Id = "n2-200-1", SenderId = "n2", SenderName = "B", Text = "世界", Ts = 200 };
                Assert(store.MergeMessages(new[] { m2, m1 }), "MergeMessages should add 2");
                Assert(!store.MergeMessages(new[] { m1 }), "Duplicate message should be ignored");
                List<ChatMessage> snap = store.GetSnapshot();
                Assert(snap.Count == 2 && snap[0].Id == "n1-100-1" && snap[1].Id == "n2-200-1", "Chat messages sorted by Ts");
                Assert(!string.IsNullOrEmpty(store.ChatHash) && store.ChatHash.Length == 16, "ChatHash is 16-char hex");

                // HTTP POST /chat and GET /chat
                ChatSyncPayload postPayload = new ChatSyncPayload { Messages = new List<ChatMessage> { m1, m2 } };
                await MultiDownloader.HttpPostJsonAsync("127.0.0.1", server.Port, "/chat", Protocol.ToJson(postPayload));
                string chatJson = await MultiDownloader.HttpGetStringAsync("127.0.0.1", server.Port, "/chat");
                ChatSyncPayload gotChat = Protocol.FromJson<ChatSyncPayload>(chatJson);
                Assert(gotChat != null && gotChat.Messages != null && gotChat.Messages.Count == 2, "GET /chat returns 2 messages");

                // P2P relay: Peer A has 2 msgs -> Peer B joins empty and syncs -> Peer A exits -> Peer C joins empty and syncs from B
                using (HttpFileServer serverB = new HttpFileServer())
                {
                    serverB.Start(0);
                    using (UdpDiscovery peerA = new UdpDiscovery(server, true))
                    using (UdpDiscovery peerB = new UdpDiscovery(serverB, true))
                    {
                        ManualResetEventSlim bSynced = new ManualResetEventSlim(false);
                        serverB.Chat.MessagesChanged += delegate(List<ChatMessage> msgs)
                        {
                            if (msgs.Count >= 2) bSynced.Set();
                        };
                        peerA.Start();
                        peerB.Start();
                        peerA.BroadcastNow();
                        Assert(bSynced.Wait(5000), "Peer B did not sync chat history from Peer A within 5s");
                        Assert(serverB.Chat.ChatHash == server.Chat.ChatHash, "Peer B ChatHash matches Peer A");
                    }

                    // Peer A is now closed; Peer B stays online and shares history with newly joined Peer C
                    using (HttpFileServer serverC = new HttpFileServer())
                    {
                        serverC.Start(0);
                        using (UdpDiscovery peerB = new UdpDiscovery(serverB, true))
                        using (UdpDiscovery peerC = new UdpDiscovery(serverC, true))
                        {
                            ManualResetEventSlim cSynced = new ManualResetEventSlim(false);
                            serverC.Chat.MessagesChanged += delegate(List<ChatMessage> msgs)
                            {
                                if (msgs.Count >= 2) cSynced.Set();
                            };
                            peerB.Start();
                            peerC.Start();
                            peerB.BroadcastNow();
                            Assert(cSynced.Wait(5000), "Peer C did not sync chat history from surviving Peer B within 5s");
                            Assert(serverC.Chat.Count == 2 && serverC.Chat.ChatHash == serverB.Chat.ChatHash, "Peer C history matches Peer B");
                        }
                    }
                }
            }
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    static async Task<string> SendRawHttpStatus(string ip, int port, string req)
    {
        using (TcpClient client = new TcpClient())
        {
            await client.ConnectAsync(ip, port);
            using (NetworkStream ns = client.GetStream())
            {
                byte[] b = Encoding.ASCII.GetBytes(req);
                await ns.WriteAsync(b, 0, b.Length);
                byte[] buf = new byte[512];
                int n = await ns.ReadAsync(buf, 0, buf.Length);
                string s = Encoding.ASCII.GetString(buf, 0, n);
                int eol = s.IndexOf('\r');
                return eol > 0 ? s.Substring(0, eol) : s;
            }
        }
    }
}
