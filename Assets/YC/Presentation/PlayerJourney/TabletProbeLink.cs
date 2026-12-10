#if UNITY_ANDROID && YC_CROSSPLAY_TABLET
using System;
using System.Collections;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

namespace YC.PlayerJourney
{
    // 专用平板验收包的文件桥。只转发可见 UI 夹具请求及本次运行生成的证据。
    public sealed class TabletProbeLink : MonoBehaviour
    {
        [Serializable] private sealed class Config { public string host, key; public int port; }
        public static readonly string RunId = Guid.NewGuid().ToString("N");
        public static string DirectoryPath => Path.Combine(Application.temporaryCachePath, "CrossplayLab", RunId);
        public static bool ForceRelayForNextRoom { get; internal set; } = true;
        public static bool DirectOnlyForNextRoom { get; internal set; }
        public static bool UseReliableRetryForNextRoom { get; internal set; }
        public static bool MeasureOwnerForNextGame { get; internal set; }
        public static bool MeasureMemoryForNextGame { get; internal set; }

        public static void ConfigureNextRoom(bool forceRelay, bool directOnly, bool measureOwner, bool measureMemory)
        {
            ForceRelayForNextRoom = forceRelay;
            DirectOnlyForNextRoom = directOnly;
            MeasureOwnerForNextGame = measureOwner;
            MeasureMemoryForNextGame = measureMemory;
        }
        private readonly CancellationTokenSource stopping = new CancellationTokenSource();
        private string directory;

        internal static void Attach(string path)
        {
            var go = new GameObject(nameof(TabletProbeLink));
            DontDestroyOnLoad(go);
            var link = go.AddComponent<TabletProbeLink>();
            link.directory = path;
            Application.logMessageReceived += link.RecordRoute;
        }

        private void RecordRoute(string message, string stack, LogType type)
        {
            if (message.StartsWith("Disconnecting connection:", StringComparison.Ordinal))
            {
                // Mirror 错误可包含完整消息内容与异常参数。仅保留失败阶段、消息类型及调用位置。
                var category = message.IndexOf("because ", StringComparison.Ordinal);
                var end = message.IndexOf(" caused an Exception", StringComparison.Ordinal);
                var reason = category >= 0 && end > category ? message.Substring(category, end - category) : "Mirror 主动断线";
                File.AppendAllText(Path.Combine(directory, "route.log"), "[Mirror] " + reason + "\n" + stack + "\n");
                return;
            }
            if (message == "[EOS KCP] 本机请求关闭客户端连接")
            {
                File.AppendAllText(Path.Combine(directory, "route.log"), message + "\n" + stack + "\n");
                return;
            }
            if (message.StartsWith("[EOS P2P]") || message.StartsWith("[EOS KCP]") || message.StartsWith("[跨端房间]"))
                File.AppendAllText(Path.Combine(directory, "route.log"), message + "\n");
        }

        private IEnumerator Start()
        {
            using var request = UnityWebRequest.Get(Application.streamingAssetsPath + "/tablet-lab.json");
            yield return request.SendWebRequest();
            if (request.result != UnityWebRequest.Result.Success) yield break;
            var config = JsonUtility.FromJson<Config>(request.downloadHandler.text);
            if (config == null || !Guid.TryParseExact(config.key, "N", out _) ||
                !IPAddress.TryParse(config.host, out var host) || config.port <= 0 || config.port > 65535) yield break;
            var token = stopping.Token;
            _ = Task.Run(() => Pump(host, config, token));
        }

        private void Pump(IPAddress host, Config config, CancellationToken token)
        {
            int sequence = 0;
            long traceOffset = 0, routeOffset = 0;
            var header = new byte[64];
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var client = new TcpClient { SendTimeout = 5000, ReceiveTimeout = 5000, NoDelay = true };
                    var connect = client.ConnectAsync(host, config.port);
                    if (!connect.Wait(2500, token)) continue;
                    using var stream = client.GetStream();
                    using var reader = new BinaryReader(stream, Encoding.UTF8, true);
                    using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
                    Encoding.ASCII.GetBytes(config.key + RunId, 0, 64, header, 0);
                    while (!token.IsCancellationRequested)
                    {
                        var ackPath = Path.Combine(directory, "ack-" + sequence + ".json");
                        var ack = sequence > 0 && File.Exists(ackPath) ? File.ReadAllBytes(ackPath) : Array.Empty<byte>();
                        writer.Write(header);
                        writer.Write(sequence); writer.Write(ack.Length); writer.Write(ack);
                        int traceBytes = SendChunk(writer, "trace.jsonl", traceOffset);
                        int routeBytes = SendChunk(writer, "route.log", routeOffset);
                        writer.Flush();
                        int next = reader.ReadInt32(), size = reader.ReadInt32();
                        if (size < 0 || size > 8192) throw new IOException("夹具请求大小无效");
                        var data = reader.ReadBytes(size);
                        if (data.Length != size) throw new EndOfStreamException();
                        traceOffset += traceBytes; routeOffset += routeBytes;
                        bool dispatched = false;
                        if (next == sequence + 1 && size > 0)
                        {
                            File.WriteAllBytes(Path.Combine(directory, "request.json"), data);
                            sequence = next;
                            dispatched = true;
                        }
                        if (dispatched || traceBytes > 0 || routeBytes > 0) continue;
                        token.WaitHandle.WaitOne(8);
                    }
                }
                catch (Exception e) when (e is IOException || e is SocketException || e is AggregateException) { }
                token.WaitHandle.WaitOne(15);
            }
        }

        private int SendChunk(BinaryWriter writer, string file, long offset)
        {
            writer.Write(offset);
            var path = Path.Combine(directory, file);
            if (!File.Exists(path)) { writer.Write(0); return 0; }
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            input.Position = offset;
            var bytes = new byte[(int)Math.Min(Math.Max(0, input.Length - offset), 131072)];
            int count = input.Read(bytes, 0, bytes.Length);
            writer.Write(count); writer.Write(bytes, 0, count);
            return count;
        }

        private void OnDestroy()
        {
            Application.logMessageReceived -= RecordRoute;
            stopping.Cancel();
        }
    }
}
#endif
