using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace LanFlashShare
{
    public static class Protocol
    {
        public const int DiscoveryPort = 45678;
        public const int DefaultHttpPort = 45679;
        public const int BeaconIntervalMs = 1500;
        public const int PeerTimeoutMs = 5500;
        public const int ParallelThresholdBytes = 2 * 1024 * 1024; // 2 MB
        public const int ParallelConnections = 6;
        public const int StreamBufferSize = 1024 * 1024; // 1 MB
        public const int SocketBufferSize = 2 * 1024 * 1024; // 2 MB

        public static string GenerateNodeId()
        {
            return Guid.NewGuid().ToString("N").Substring(0, 8);
        }

        public static string FormatSize(long bytes)
        {
            if (bytes < 0) return "0 B";
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double size = bytes;
            int unit = 0;
            while (size >= 1024.0 && unit < units.Length - 1)
            {
                size /= 1024.0;
                unit++;
            }
            if (unit == 0) return string.Format("{0} B", bytes);
            return string.Format("{0:F2} {1}", size, units[unit]);
        }

        public static string FormatSpeed(double bytesPerSec)
        {
            if (bytesPerSec <= 0) return "0 MB/s";
            if (bytesPerSec >= 1024.0 * 1024.0 * 1024.0)
                return string.Format("{0:F2} GB/s", bytesPerSec / (1024.0 * 1024.0 * 1024.0));
            if (bytesPerSec >= 1024.0 * 1024.0)
                return string.Format("{0:F1} MB/s", bytesPerSec / (1024.0 * 1024.0));
            if (bytesPerSec >= 1024.0)
                return string.Format("{0:F1} KB/s", bytesPerSec / 1024.0);
            return string.Format("{0:F0} B/s", bytesPerSec);
        }

        public static string ToJson<T>(T obj)
        {
            DataContractJsonSerializer ser = new DataContractJsonSerializer(typeof(T));
            using (MemoryStream ms = new MemoryStream())
            {
                ser.WriteObject(ms, obj);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        public static T FromJson<T>(string json) where T : class
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                DataContractJsonSerializer ser = new DataContractJsonSerializer(typeof(T));
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                using (MemoryStream ms = new MemoryStream(bytes))
                {
                    return ser.ReadObject(ms) as T;
                }
            }
            catch
            {
                return null;
            }
        }

        public static List<IPAddress> GetBroadcastAddresses()
        {
            List<IPAddress> result = new List<IPAddress>();
            HashSet<string> seen = new HashSet<string>();

            try
            {
                NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
                for (int i = 0; i < nics.Length; i++)
                {
                    NetworkInterface nic = nics[i];
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    IPInterfaceProperties props = nic.GetIPProperties();
                    UnicastIPAddressInformationCollection unicasts = props.UnicastAddresses;
                    for (int j = 0; j < unicasts.Count; j++)
                    {
                        UnicastIPAddressInformation info = unicasts[j];
                        if (info.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        if (info.IPv4Mask == null) continue;

                        byte[] ipBytes = info.Address.GetAddressBytes();
                        byte[] maskBytes = info.IPv4Mask.GetAddressBytes();
                        byte[] bcastBytes = new byte[4];
                        for (int k = 0; k < 4; k++)
                        {
                            bcastBytes[k] = (byte)(ipBytes[k] | (~maskBytes[k]));
                        }
                        IPAddress bcast = new IPAddress(bcastBytes);
                        string key = bcast.ToString();
                        if (!seen.Contains(key))
                        {
                            seen.Add(key);
                            result.Add(bcast);
                        }
                    }
                }
            }
            catch
            {
                // Fallback below
            }

            if (!seen.Contains("255.255.255.255"))
            {
                result.Add(IPAddress.Broadcast);
            }
            return result;
        }
    }

    [DataContract]
    public class BeaconPacket
    {
        [DataMember(Name = "v")]
        public int Version { get; set; }

        [DataMember(Name = "id")]
        public string Id { get; set; }

        [DataMember(Name = "port")]
        public int Port { get; set; }

        [DataMember(Name = "count")]
        public int Count { get; set; }

        [DataMember(Name = "totalSize")]
        public long TotalSize { get; set; }

        [DataMember(Name = "bye", EmitDefaultValue = false)]
        public bool Bye { get; set; }

        [DataMember(Name = "discover", EmitDefaultValue = false)]
        public bool Discover { get; set; }
    }

    [DataContract]
    public class SharedFileDto
    {
        [DataMember(Name = "fid")]
        public string Fid { get; set; }

        [DataMember(Name = "name")]
        public string Name { get; set; }

        [DataMember(Name = "size")]
        public long Size { get; set; }
    }

    [DataContract]
    public class ManifestResponse
    {
        [DataMember(Name = "files")]
        public List<SharedFileDto> Files { get; set; }
    }

    public class SharedFileEntry
    {
        public string Fid { get; set; }
        public string Name { get; set; }
        public string FullPath { get; set; }
        public long Size { get; set; }
    }

    public class RemoteFileItem
    {
        public string NodeId { get; set; }
        public string Ip { get; set; }
        public int Port { get; set; }
        public string Fid { get; set; }
        public string Name { get; set; }
        public long Size { get; set; }

        public string UniqueKey
        {
            get { return NodeId + ":" + Fid; }
        }
    }
}
