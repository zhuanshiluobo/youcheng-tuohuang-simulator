#if UNITY_EDITOR || DEVELOPMENT_BUILD || YC_CROSSPLAY_FIXTURE
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using YC.Infrastructure.Multiplayer;

namespace YC.Presentation.Validation
{
    public sealed partial class HotseatUiValidationDriver
    {
        [Serializable]
        private sealed class TabletLabConfig
        {
            public string host;
            public int port;
            public string key;
        }

        [Serializable]
        private sealed class CrossplaySessionConfig
        {
            public string runId;
            public string role;
            public string ruleMode;
            public string expansions;
            public int botCount;
            public string botDifficulty;
            public bool eosForceRelay;
            public bool eosDirectOnly;
            public bool skipRoutineCaptures;
            public int? validationFrameRate;
        }

        private bool CrossplayEosMode => Argument("--yc-crossplay-eos=") == "true";

        private string crossplayHost;
        private int crossplayPort;
        private string crossplayKey;
        private volatile bool crossplayWorkersStarted;
        private volatile bool crossplayStopping;
        private Task crossplayWorkerTask;
        private volatile string crossplayPendingPeerStatusJson;
        private string crossplayLastSentPeerStatusJson;
        private volatile string crossplayPendingRoomCode;
        private volatile bool crossplayRoomCodeUploaded;
        private volatile string crossplayResolvedRoomCode;
        private volatile bool crossplayFinalFlushRequested;
        private volatile bool crossplayFinalFlushDone;
        private bool crossplayRouteLogAttached;
        private string crossplayRouteLogPath;
        private readonly object crossplayRouteLogLock = new object();
        private readonly object crossplayCacheLock = new object();
        private readonly Dictionary<string, NetworkPeerStatus> crossplayPeerStatuses = new Dictionary<string, NetworkPeerStatus>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> crossplayPeerFiles = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly HashSet<string> crossplayRequestedPeerFiles = new HashSet<string>(StringComparer.Ordinal);
        private readonly ConcurrentQueue<(string fileKey, byte[] data)> crossplayPeerFileUploadQueue = new ConcurrentQueue<(string, byte[])>();
        private readonly Dictionary<string, long> crossplayUploadOffsets = new Dictionary<string, long>(StringComparer.Ordinal);
        private readonly ConcurrentQueue<BotHostDecisionMetric> crossplayHostBotMetrics = new ConcurrentQueue<BotHostDecisionMetric>();
        private bool crossplayHostBotSubscribed;

        private static readonly string[] CrossplayUploadFileNames =
        {
            "训练人机决策.jsonl",
            "正式人机决策.jsonl",
            "验证结果.json",
            "首失败.json",
            "运行身份.json",
            "联机运行身份.json",
            "联机正式终局规则状态.json",
            "联机终局确认边界.json",
            "联机终局原回执清单.json",
            "终局导出与严格联机核验.json",
            "终局确认事实核验.json",
            "本机最后确认事实.json",
            "本地控件返回摘要.jsonl",
            "原控件逐命令等待.jsonl",
            "命令与准确回执.jsonl",
            "原步骤正式窗口许可.jsonl",
            "四端全局应用回执.jsonl",
            "原UI命令提交前.jsonl",
            "原提案等待状态.jsonl",
            "本机原控件提案.jsonl",
            "本机实际首提案.jsonl",
            "本人原控件后继就绪.jsonl",
            "Host真实编序原件.jsonl",
            "Host原Pending最终准入.jsonl",
            "房间人机添加记录.jsonl",
            "正常流程轨迹.jsonl",
            "route.log",
            "正常退出请求.json",
            "终局保留后正常退出.json",
            "房主退出后正常返回主页.json",
            "正常退出等待失败.json",
            "正常退出尚未完成.json"
        };

#if UNITY_ANDROID && YC_CROSSPLAY_FIXTURE
        private static void StartCrossplayTabletBootstrapIfConfigured()
        {
#if YC_CROSSPLAY_TABLET
            YC.PlayerJourney.TabletProbeLink.ConfigureNextRoom(false, false, true, false);
#endif
            if (FindObjectOfType<HotseatUiValidationDriver>() != null) return;
            var config = ReadTabletLabConfig();
            if (config == null || string.IsNullOrWhiteSpace(config.host) || config.port <= 0 || string.IsNullOrWhiteSpace(config.key))
                return;

            var hostObj = new GameObject("热座真实UI验证驱动");
            DontDestroyOnLoad(hostObj);
            var driver = hostObj.AddComponent<HotseatUiValidationDriver>();
            driver.crossplayHost = config.host.Trim();
            driver.crossplayPort = config.port;
            driver.crossplayKey = config.key.Trim();
            driver.StartCoroutine(driver.RunCrossplayTabletBootstrap());
        }

        private static TabletLabConfig ReadTabletLabConfig()
        {
            try
            {
#if !UNITY_EDITOR
                using var apk = System.IO.Compression.ZipFile.OpenRead(UnityEngine.Application.dataPath);
                var entry = apk.GetEntry("assets/tablet-lab.json");
                if (entry == null) return null;
                using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                return JsonConvert.DeserializeObject<TabletLabConfig>(reader.ReadToEnd());
#else
                var path = Path.Combine(UnityEngine.Application.streamingAssetsPath, "tablet-lab.json");
                if (!File.Exists(path)) return null;
                return JsonConvert.DeserializeObject<TabletLabConfig>(File.ReadAllText(path, Encoding.UTF8));
#endif
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[CrossplayFixture] 读取 tablet-lab.json 失败：" + ex.Message);
                return null;
            }
        }

        private System.Collections.IEnumerator RunCrossplayTabletBootstrap()
        {
            CrossplaySessionConfig sessionCfg = null;
            while (sessionCfg == null && !crossplayStopping)
            {
                string body = null;
                var fetchTask = Task.Run(() =>
                {
                    try
                    {
                        var resp = CrossplayHttpRequest(crossplayHost, crossplayPort, crossplayKey, "GET", "/session?device=tablet", null, 3000);
                        if (resp.statusCode == 200 && resp.body != null && resp.body.Length > 0)
                            return Encoding.UTF8.GetString(resp.body);
                    }
                    catch
                    {
                        // 等待本机协调器启动会话。
                    }
                    return null;
                });
                while (!fetchTask.IsCompleted) yield return null;
                body = fetchTask.Result;
                if (!string.IsNullOrEmpty(body))
                {
                    try
                    {
                        var parsed = JsonConvert.DeserializeObject<CrossplaySessionConfig>(body);
                        if (parsed != null && !string.IsNullOrWhiteSpace(parsed.runId) && !string.IsNullOrWhiteSpace(parsed.role))
                            sessionCfg = parsed;
                    }
                    catch
                    {
                        sessionCfg = null;
                    }
                }
                if (sessionCfg == null) yield return new WaitForSecondsRealtime(1.0f);
            }

            if (sessionCfg == null) yield break;

#if YC_CROSSPLAY_TABLET
            YC.PlayerJourney.TabletProbeLink.ConfigureNextRoom(sessionCfg.eosForceRelay, sessionCfg.eosDirectOnly, true, false);
#endif

            string runDir = Path.Combine(UnityEngine.Application.temporaryCachePath, "CrossplayFixture",
                sessionCfg.runId + "-" + Guid.NewGuid().ToString("N").Substring(0, 6));
            Directory.CreateDirectory(runDir);
            string netDir = Path.Combine(runDir, "net-root");
            Directory.CreateDirectory(netDir);

            crossplayArguments["--yc-hotseat-ui-validation-output="] = runDir;
            crossplayArguments["--yc-hotseat-ui-validation-case="] = "network-full-game";
            crossplayArguments["--yc-crossplay-eos="] = "true";
            crossplayArguments["--yc-crossplay-coordinator="] = "http://" + crossplayHost + ":" + crossplayPort;
            crossplayArguments["--yc-crossplay-key="] = crossplayKey;
            crossplayArguments["--yc-network-ui-root="] = netDir;
            crossplayArguments["--yc-network-ui-role="] = sessionCfg.role;
            crossplayArguments["--yc-network-bot-count="] = sessionCfg.botCount.ToString();
            crossplayArguments["--yc-network-bot-difficulty="] = string.IsNullOrWhiteSpace(sessionCfg.botDifficulty) ? "hard" : sessionCfg.botDifficulty;
            crossplayArguments["--yc-ui-rule-mode="] = string.IsNullOrWhiteSpace(sessionCfg.ruleMode) ? "standard" : sessionCfg.ruleMode;
            crossplayArguments["--yc-campaign-expansions="] = sessionCfg.expansions ?? "enterprise";
            crossplayArguments["--yc-ui-defer-content-differences="] = "true";
            crossplayArguments["--yc-amiya-original-viewer="] = "true";
            crossplayArguments["--yc-skip-routine-captures="] = sessionCfg.skipRoutineCaptures ? "true" : "false";
            crossplayArguments["--yc-ui-campaign-path="] = Path.Combine(runDir, "campaign.json");

            output = runDir;
            selectedCase = "network-full-game";
            deferContentDifferencesRequested = true;
            started = Time.realtimeSinceStartup;
            UnityEngine.Application.runInBackground = true;
            if (sessionCfg.validationFrameRate.HasValue && sessionCfg.validationFrameRate.Value > 0)
            {
                QualitySettings.vSyncCount = 0;
                UnityEngine.Application.targetFrameRate = sessionCfg.validationFrameRate.Value;
            }
            UnityEngine.Application.logMessageReceived += OnLog;
            CrossplayAttachRouteLog();
            CrossplayStartCoordinatorWorkers();
            StartCoroutine(Guarded(Run()));
        }
#endif

        private void CrossplayAttachRouteLog()
        {
            if (crossplayRouteLogAttached || string.IsNullOrEmpty(output)) return;
            crossplayRouteLogPath = Path.Combine(output, "route.log");
            crossplayRouteLogAttached = true;
            UnityEngine.Application.logMessageReceived += CrossplayOnRouteLog;
        }

        private void CrossplayDetachRouteLog()
        {
            if (!crossplayRouteLogAttached) return;
            crossplayRouteLogAttached = false;
            UnityEngine.Application.logMessageReceived -= CrossplayOnRouteLog;
        }

        private void CrossplayOnRouteLog(string message, string stack, LogType type)
        {
            if (string.IsNullOrEmpty(message) || string.IsNullOrEmpty(crossplayRouteLogPath)) return;
            string line = null;
            if (message.StartsWith("Disconnecting connection:", StringComparison.Ordinal))
            {
                var category = message.IndexOf("because ", StringComparison.Ordinal);
                var end = message.IndexOf(" caused an Exception", StringComparison.Ordinal);
                var reason = category >= 0 && end > category ? message.Substring(category, end - category) : "Mirror 主动断线";
                line = "[Mirror] " + reason + "\n" + stack + "\n";
            }
            else if (message == "[EOS KCP] 本机请求关闭客户端连接")
            {
                line = message + "\n" + stack + "\n";
            }
            else if (message.StartsWith("[EOS P2P]", StringComparison.Ordinal) ||
                     message.StartsWith("[EOS KCP]", StringComparison.Ordinal) ||
                     message.StartsWith("[EOS]", StringComparison.Ordinal) ||
                     message.StartsWith("[跨端房间]", StringComparison.Ordinal))
            {
                line = message + "\n";
            }
            if (line == null) return;
            lock (crossplayRouteLogLock)
            {
                try { File.AppendAllText(crossplayRouteLogPath, line, new UTF8Encoding(false)); }
                catch { }
            }
        }

        private void CrossplaySubscribeHostBotMetrics()
        {
            string role = Argument("--yc-network-ui-role=") ?? networkRole;
            if (crossplayHostBotSubscribed || !string.Equals(role, "host", StringComparison.Ordinal)) return;
            crossplayHostBotSubscribed = true;
            GameplayBotDriver.DecisionObserved += OnHostBotDecisionObserved;
        }

        private void CrossplayUnsubscribeHostBotMetrics()
        {
            if (!crossplayHostBotSubscribed) return;
            crossplayHostBotSubscribed = false;
            GameplayBotDriver.DecisionObserved -= OnHostBotDecisionObserved;
        }

        private void OnHostBotDecisionObserved(BotHostDecisionMetric metric)
        {
            if (metric == null) return;
            crossplayHostBotMetrics.Enqueue(metric);
        }

        private void CrossplayDrainHostBotMetrics()
        {
            while (crossplayHostBotMetrics.TryDequeue(out var metric))
            {
                Append("正式人机决策.jsonl", metric);
            }
        }

        private void CrossplayStartCoordinatorWorkers()
        {
            if (!CrossplayEosMode || crossplayWorkersStarted) return;
            if (string.IsNullOrEmpty(crossplayHost) || crossplayPort <= 0)
            {
                string coord = Argument("--yc-crossplay-coordinator=");
                string key = Argument("--yc-crossplay-key=");
                Require(!string.IsNullOrEmpty(coord) && !string.IsNullOrEmpty(key), "跨端EOS模式缺少协调器地址或密钥参数");
                var uri = new Uri(coord);
                crossplayHost = uri.Host;
                crossplayPort = uri.Port;
                crossplayKey = key;
            }
            CrossplayAttachRouteLog();
            crossplayWorkersStarted = true;
            crossplayStopping = false;
            crossplayFinalFlushRequested = false;
            crossplayFinalFlushDone = false;
            string role = Argument("--yc-network-ui-role=") ?? networkRole;
            if (string.Equals(role, "host", StringComparison.Ordinal)) CrossplaySubscribeHostBotMetrics();
            string outDir = output;
            string obsPath = Argument("--yc-network-observation-output=");
#if UNITY_ANDROID && YC_CROSSPLAY_TABLET
            string androidTracePath = Path.Combine(YC.PlayerJourney.TabletProbeLink.DirectoryPath, "trace.jsonl");
#else
            string androidTracePath = null;
#endif
            crossplayWorkerTask = Task.Run(() => CrossplayWorkerLoop(role, outDir, obsPath, androidTracePath));
        }

        private void CrossplayStopCoordinatorWorkers()
        {
            crossplayStopping = true;
            CrossplayUnsubscribeHostBotMetrics();
            CrossplayDetachRouteLog();
        }

        private void CrossplayPublishRoomCode(string roomCode)
        {
            if (string.IsNullOrEmpty(roomCode)) return;
            crossplayPendingRoomCode = roomCode;
            crossplayRoomCodeUploaded = false;
        }

        private bool CrossplayTryGetRoomCode(out string roomCode)
        {
            roomCode = crossplayResolvedRoomCode;
            return !string.IsNullOrEmpty(roomCode);
        }

        private void CrossplayPublishPeerStatus(string statusJson)
        {
            if (!string.IsNullOrEmpty(statusJson))
                crossplayPendingPeerStatusJson = statusJson;
        }

        private bool CrossplayTryReadPeerStatus(string role, out NetworkPeerStatus status)
        {
            lock (crossplayCacheLock)
            {
                return crossplayPeerStatuses.TryGetValue(role, out status) && status != null;
            }
        }

        private void CrossplayUploadPeerFile(string fileKey, string content)
        {
            if (string.IsNullOrEmpty(fileKey) || content == null) return;
            crossplayPeerFileUploadQueue.Enqueue((fileKey, Encoding.UTF8.GetBytes(content)));
        }

        private void CrossplayRequestPeerFile(string fileKey)
        {
            if (string.IsNullOrEmpty(fileKey)) return;
            lock (crossplayCacheLock)
            {
                crossplayRequestedPeerFiles.Add(fileKey);
            }
        }

        private bool CrossplayFileExists(string fileKey)
        {
            lock (crossplayCacheLock)
            {
                return crossplayPeerFiles.ContainsKey(fileKey);
            }
        }

        private T CrossplayReadPeerFile<T>(string fileKey) where T : class
        {
            string raw;
            lock (crossplayCacheLock)
            {
                if (!crossplayPeerFiles.TryGetValue(fileKey, out raw) || string.IsNullOrEmpty(raw))
                    return null;
            }
            try { return JsonConvert.DeserializeObject<T>(raw); }
            catch { return null; }
        }

        private System.Collections.IEnumerator CrossplayFlushBeforeQuit(float timeoutSeconds = 20f)
        {
            if (!CrossplayEosMode || !crossplayWorkersStarted) yield break;
            CrossplayDrainHostBotMetrics();
            foreach (var writer in appendLogs.Values)
            {
                try { writer.Flush(); } catch { }
            }
            crossplayFinalFlushRequested = true;
            float began = Time.realtimeSinceStartup;
            while (!crossplayFinalFlushDone && Time.realtimeSinceStartup - began < timeoutSeconds)
            {
                yield return new WaitForSecondsRealtime(0.1f);
            }
            CrossplayStopCoordinatorWorkers();
        }

        private void CrossplayWorkerLoop(string role, string outDir, string obsPath, string androidTracePath)
        {
            var statusWatch = new System.Diagnostics.Stopwatch();
            statusWatch.Start();
            long lastPollMs = -1000;
            long lastChunkMs = -1000;
            while (!crossplayStopping)
            {
                bool finalPass = crossplayFinalFlushRequested;
                try
                {
                    if (!string.IsNullOrEmpty(crossplayPendingRoomCode) && !crossplayRoomCodeUploaded)
                    {
                        var payload = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new NetworkRoomCode { RoomCode = crossplayPendingRoomCode }));
                        var resp = CrossplayHttpRequest(crossplayHost, crossplayPort, crossplayKey, "POST", "/room-code", payload, 4000);
                        if (resp.statusCode == 200) crossplayRoomCodeUploaded = true;
                    }

                    if (role != "host" && string.IsNullOrEmpty(crossplayResolvedRoomCode))
                    {
                        var resp = CrossplayHttpRequest(crossplayHost, crossplayPort, crossplayKey, "GET", "/room-code", null, 3000);
                        if (resp.statusCode == 200 && resp.body != null && resp.body.Length > 0)
                        {
                            var rc = JsonConvert.DeserializeObject<NetworkRoomCode>(Encoding.UTF8.GetString(resp.body));
                            if (!string.IsNullOrEmpty(rc?.RoomCode)) crossplayResolvedRoomCode = rc.RoomCode;
                        }
                    }

                    string latestStatus = crossplayPendingPeerStatusJson;
                    if (!string.IsNullOrEmpty(latestStatus) && !string.Equals(latestStatus, crossplayLastSentPeerStatusJson, StringComparison.Ordinal))
                    {
                        var resp = CrossplayHttpRequest(crossplayHost, crossplayPort, crossplayKey, "POST", "/peer-status/" + Uri.EscapeDataString(role),
                            Encoding.UTF8.GetBytes(latestStatus), 4000);
                        if (resp.statusCode == 200) crossplayLastSentPeerStatusJson = latestStatus;
                    }

                    while (crossplayPeerFileUploadQueue.TryPeek(out var item))
                    {
                        var resp = CrossplayHttpRequest(crossplayHost, crossplayPort, crossplayKey, "POST",
                            "/peer-file/" + CrossplayEncodePath(item.fileKey), item.data, 15000);
                        if (resp.statusCode == 200)
                        {
                            crossplayPeerFileUploadQueue.TryDequeue(out _);
                        }
                        else
                        {
                            break;
                        }
                    }

                    long nowMs = statusWatch.ElapsedMilliseconds;
                    if (finalPass || nowMs - lastPollMs >= 200)
                    {
                        lastPollMs = nowMs;
                        var resp = CrossplayHttpRequest(crossplayHost, crossplayPort, crossplayKey, "GET", "/peer-status", null, 3000);
                        if (resp.statusCode == 200 && resp.body != null && resp.body.Length > 0)
                        {
                            var map = JsonConvert.DeserializeObject<Dictionary<string, NetworkPeerStatus>>(Encoding.UTF8.GetString(resp.body));
                            if (map != null)
                            {
                                lock (crossplayCacheLock)
                                {
                                    foreach (var pair in map)
                                    {
                                        if (pair.Value != null) crossplayPeerStatuses[pair.Key] = pair.Value;
                                    }
                                }
                            }
                        }

                        string[] neededFiles;
                        lock (crossplayCacheLock)
                        {
                            var list = new List<string>();
                            if (!crossplayPeerFiles.ContainsKey("首个实例失败.json")) list.Add("首个实例失败.json");
                            foreach (var f in crossplayRequestedPeerFiles)
                            {
                                if (!crossplayPeerFiles.ContainsKey(f)) list.Add(f);
                            }
                            neededFiles = list.ToArray();
                        }
                        foreach (var key in neededFiles)
                        {
                            var fResp = CrossplayHttpRequest(crossplayHost, crossplayPort, crossplayKey, "GET",
                                "/peer-file/" + CrossplayEncodePath(key), null, 8000);
                            if (fResp.statusCode == 200 && fResp.body != null && fResp.body.Length > 0)
                            {
                                string text = Encoding.UTF8.GetString(fResp.body);
                                lock (crossplayCacheLock) { crossplayPeerFiles[key] = text; }
                            }
                        }
                    }

                    if (finalPass || nowMs - lastChunkMs >= 500)
                    {
                        lastChunkMs = nowMs;
                        CrossplayUploadDirectoryArtifacts(role, outDir, obsPath, androidTracePath);
                    }

                    if (finalPass && crossplayPeerFileUploadQueue.IsEmpty)
                    {
                        CrossplayUploadDirectoryArtifacts(role, outDir, obsPath, androidTracePath);
                        crossplayFinalFlushDone = true;
                    }
                }
                catch
                {
                    // 网络暂态抖动由后台线程自动重试，不中断主线程。
                }
                Thread.Sleep(finalPass ? 50 : 100);
            }
        }

        private void CrossplayUploadDirectoryArtifacts(string role, string outDir, string obsPath, string androidTracePath)
        {
            if (string.IsNullOrEmpty(outDir)) return;
            for (int i = 0; i < CrossplayUploadFileNames.Length; i++)
            {
                string fileName = CrossplayUploadFileNames[i];
                string fullPath = Path.Combine(outDir, fileName);
                CrossplayUploadFileIncremental(role, fileName, fullPath);
            }
            if (!string.IsNullOrEmpty(androidTracePath))
                CrossplayUploadFileIncremental(role, "trace.jsonl", androidTracePath);
            else if (!string.IsNullOrEmpty(obsPath))
                CrossplayUploadFileIncremental(role, "trace.jsonl", obsPath);

            try
            {
                foreach (var png in Directory.GetFiles(outDir, "*.png"))
                {
                    CrossplayUploadFileIncremental(role, Path.GetFileName(png), png);
                }
            }
            catch { }
        }

        private void CrossplayUploadFileIncremental(string role, string remoteName, string localPath)
        {
            if (string.IsNullOrEmpty(localPath) || !File.Exists(localPath)) return;
            crossplayUploadOffsets.TryGetValue(remoteName, out long offset);
            long length;
            try { length = new FileInfo(localPath).Length; }
            catch { return; }
            if (length <= offset) return;

            const int MaxChunk = 262144;
            using var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            fs.Position = offset;
            while (offset < fs.Length)
            {
                int toRead = (int)Math.Min(MaxChunk, fs.Length - offset);
                var buf = new byte[toRead];
                int read = fs.Read(buf, 0, toRead);
                if (read <= 0) break;
                if (read != buf.Length)
                {
                    var trimmed = new byte[read];
                    Buffer.BlockCopy(buf, 0, trimmed, 0, read);
                    buf = trimmed;
                }
                var resp = CrossplayHttpRequest(crossplayHost, crossplayPort, crossplayKey, "POST",
                    "/upload-chunk/" + Uri.EscapeDataString(role) + "/" + Uri.EscapeDataString(remoteName) + "?offset=" + offset,
                    buf, 8000);
                if (resp.statusCode != 200) break;
                offset += read;
                crossplayUploadOffsets[remoteName] = offset;
            }
        }

        private static string CrossplayEncodePath(string raw)
        {
            var parts = raw.Split('/');
            for (int i = 0; i < parts.Length; i++) parts[i] = Uri.EscapeDataString(parts[i]);
            return string.Join("/", parts);
        }

        private static (int statusCode, byte[] body) CrossplayHttpRequest(
            string host, int port, string key, string method, string path, byte[] bodyBytes, int timeoutMs)
        {
            using var client = new TcpClient { NoDelay = true, SendTimeout = timeoutMs, ReceiveTimeout = timeoutMs };
            var connectTask = client.ConnectAsync(host, port);
            if (!connectTask.Wait(timeoutMs))
                throw new TimeoutException("Crossplay coordinator connect timeout");
            using var stream = client.GetStream();
            int len = bodyBytes?.Length ?? 0;
            var header = $"{method} {path} HTTP/1.1\r\nHost: {host}:{port}\r\nX-Crossplay-Key: {key}\r\nConnection: close\r\nContent-Length: {len}\r\n\r\n";
            var headerBytes = Encoding.ASCII.GetBytes(header);
            stream.Write(headerBytes, 0, headerBytes.Length);
            if (len > 0) stream.Write(bodyBytes, 0, len);
            stream.Flush();

            using var ms = new MemoryStream();
            var buffer = new byte[8192];
            int n;
            while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                ms.Write(buffer, 0, n);
            }
            var raw = ms.ToArray();
            int sep = FindHttpHeaderEnd(raw);
            if (sep < 0) return (0, Array.Empty<byte>());
            string headerText = Encoding.ASCII.GetString(raw, 0, sep);
            int firstSpace = headerText.IndexOf(' ');
            int statusCode = 0;
            if (firstSpace > 0 && firstSpace + 4 <= headerText.Length)
                int.TryParse(headerText.Substring(firstSpace + 1, 3), out statusCode);
            int bodyOffset = sep + 4;
            int bodyLen = raw.Length - bodyOffset;
            if (bodyLen <= 0) return (statusCode, Array.Empty<byte>());
            var body = new byte[bodyLen];
            Buffer.BlockCopy(raw, bodyOffset, body, 0, bodyLen);
            return (statusCode, body);
        }

        private static int FindHttpHeaderEnd(byte[] data)
        {
            for (int i = 0; i <= data.Length - 4; i++)
            {
                if (data[i] == 13 && data[i + 1] == 10 && data[i + 2] == 13 && data[i + 3] == 10)
                    return i;
            }
            return -1;
        }
    }
}
#endif
