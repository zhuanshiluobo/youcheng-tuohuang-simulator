using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Mirror;
#if !UNITY_ANDROID || UNITY_EDITOR
using Mirror.FizzySteam;
#endif
using UnityEngine;
using YC.Application.Sessions;

namespace YC.Infrastructure.Multiplayer
{
    public readonly struct MirrorServerConnectionInfo
    {
        public MirrorServerConnectionInfo(int connectionId, string address, bool isLocal)
        {
            ConnectionId = connectionId;
            Address = address ?? string.Empty;
            IsLocal = isLocal;
        }

        public int ConnectionId { get; }
        public string Address { get; }
        public bool IsLocal { get; }
    }

    public struct WaitingRoomLocalIdentityMessage : NetworkMessage
    {
        public string Ticket;
    }

    public struct WaitingRoomStateMessage : NetworkMessage
    {
        public string Json;
    }
    public struct WaitingRoomProfileMessage : NetworkMessage
    {
        public string Name;
        public string Avatar;
    }
    public struct WaitingRoomAvatarMessage : NetworkMessage
    {
        public int PlayerId;
        public string Avatar;
    }
    public struct WaitingRoomCommandMessage : NetworkMessage { public string Json; }
    public struct WaitingRoomCommandReplyMessage : NetworkMessage { public string Json; }

    [DefaultExecutionOrder(-24000)]
    public sealed class MirrorNetworkRuntime : MonoBehaviour
    {
        [SerializeField] private NetworkManager networkManager;
#if !UNITY_ANDROID || UNITY_EDITOR
        [SerializeField] private FizzySteamworks steamTransport;
#endif
        [SerializeField] private TelepathyTransport localTransport;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN || UNITY_ANDROID
        [SerializeField] private EosMirrorTransport eosTransport;
        private EosGuestSession eosSession;
        internal EosGuestSession OpenEosSession() => eosSession ?? (eosSession = new EosGuestSession());
        internal EosMirrorTransport EosTransport => eosTransport;
        internal void SelectEosTransport() => ActiveTransport = eosTransport;
#endif
        public void WarmupEosSession()
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN || UNITY_ANDROID
            if (IsLocalTestMode || !OnlineRoomServiceProvider.UseEos) return;
            try { OpenEosSession().Warmup(); }
            catch (Exception ex) { Debug.LogWarning("[EOS] 预热初始化失败（进房时将重试）：" + ex.Message); }
#endif
        }
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
        [SerializeField] private CrossplayHostTransport dual;
        internal void SelectSteamClient() => ActiveTransport = steamTransport;
        internal void SelectCrossplayHost()
        {
            if (dual == null || dual.transports.Length != 2 || dual.transports[0] != eosTransport || dual.transports[1] != steamTransport)
                throw new InvalidOperationException("网络根缺少 Steam 与 EOS 的双通道接线。");
            ActiveTransport = dual;
            dual.enabled = true;
        }
        internal bool SteamPeer(int connectionId) => dual != null && ActiveTransport == dual &&
            dual.OriginalId(connectionId, out _, out int index) && index == 1;
#endif
        private readonly Dictionary<int, string> roomIdentities = new Dictionary<int, string>();
        internal void BindCrossplaySeat(int connectionId, string identity) => roomIdentities[connectionId] = identity;
        internal string CrossplaySeat(int connectionId) => roomIdentities.TryGetValue(connectionId, out string identity) ? identity : null;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN || UNITY_ANDROID
        internal bool ConfirmedEosSeat(int id)
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            if (id != 0 && dual != null && ActiveTransport == dual)
                return dual.OriginalId(id, out int raw, out int route) && (route == 1 ? roomIdentities.ContainsKey(id) : eosTransport.HasConfirmedSeat(raw));
#endif
            return eosTransport.HasConfirmedSeat(id);
        }
#endif

        private readonly object disconnectQueueLock = new object();
        private readonly object localIdentityLock = new object();
        private readonly Queue<int> pendingServerDisconnects = new Queue<int>();
        private readonly HashSet<int> publishedServerConnections = new HashSet<int>();
        private readonly HashSet<int> disconnectingServerConnections = new HashSet<int>();
        internal const float ClientHeartbeatTimeoutSeconds = 15f;
        internal const float EosClientHeartbeatTimeoutSeconds = 28f;
        internal const float ClientLinkStaleForReconnectSeconds = 4f;
        internal const float ServerClientHeartbeatTimeoutSeconds = 18f;
        internal const float EosServerClientHeartbeatTimeoutSeconds = 32f;
        internal const float ClientReconnectAttemptTimeoutSeconds = 10f;
        internal const float EosClientReconnectAttemptTimeoutSeconds = 22f;
        private const float MaxHeartbeatDeltaSeconds = 0.25f;
        private readonly struct PeerHeartbeatState
        {
            internal readonly NetworkConnectionToClient Connection;
            internal readonly float LastMessageTime;
            internal readonly float SilentSeconds;
            internal PeerHeartbeatState(NetworkConnectionToClient connection, float lastMessageTime, float silentSeconds)
            {
                Connection = connection;
                LastMessageTime = lastMessageTime;
                SilentSeconds = silentSeconds;
            }
        }
        private readonly Dictionary<int, PeerHeartbeatState> serverClientHeartbeats = new Dictionary<int, PeerHeartbeatState>();
        private readonly List<int> staleServerHeartbeatIds = new List<int>();
        private NetworkConnection trackedClientConnection;
        private float lastObservedClientMessageTime;
        private float clientSilentSeconds;
        private bool mirrorCallbacksSubscribed;
        private bool localClientConnectedPublished;
        private bool localClientDisconnectedPublished;
        private string localClientIdentityTicket = string.Empty;
        private bool localIdentitySendPending;
        private bool reconnectLocalClient;
        private bool reconnectWaitingForRetry;
        private float nextLocalReconnectTime;
        private float localReconnectDeadline;
        private float localReconnectAttemptStarted;
        private float localReconnectAttemptDeadline;
        private int localReconnectAttempts;
        private bool networkShutdownRequested;
        private bool serverIdentityRetryPending;
        private float nextServerIdentityRetryTime;
        public event Action ServerIdentityRetryRequested;
        private bool steamReconnectCancelled;
        private ulong steamReconnectLobbyId, steamReconnectHostId, steamReconnectLocalId;
        private string steamReconnectGameId;
        private string eosReconnectGameId, eosReconnectHost;
        private Func<bool> verifyEosReconnectMembership;
        // 默认直接读取SDK；隔离检查只替换平台读取，不替换运行时或重试逻辑。
        private Func<bool> steamReadyProbe;
        private Func<ulong> steamAccountProbe;
        private Func<ulong, ulong> steamOwnerProbe;
        private Func<ulong, int> steamMemberCountProbe;
        private Func<ulong, int, ulong> steamMemberProbe;
        public bool IsReconnectingClient => reconnectLocalClient;
        public bool IsClientReconnectWaitingForRetry => reconnectWaitingForRetry;
        public bool IsReconnectingLocalClient => IsReconnectingClient;
        public bool IsClientTransportConnected => !NetworkServer.active && NetworkClient.isConnected;
        internal float ClientSilentSeconds => clientSilentSeconds;
        internal bool IsClientLinkSuspectedDead => IsClientTransportConnected && clientSilentSeconds >= ClientLinkStaleForReconnectSeconds;
        public bool HasLocalClientIdentityTicket { get { lock (localIdentityLock) return !string.IsNullOrEmpty(localClientIdentityTicket); } }
        public bool HasClientReconnectIdentity => !networkShutdownRequested && (IsLocalTestMode ? HasLocalClientIdentityTicket :
            verifyEosReconnectMembership != null ? verifyEosReconnectMembership() :
            steamReconnectLobbyId != 0 && steamReconnectHostId != 0 && steamReconnectLocalId != 0 && !string.IsNullOrEmpty(steamReconnectGameId) &&
            SteamReady() && ReadSteamAccount() == steamReconnectLocalId);
        public string ClientReconnectGameId => IsLocalTestMode ? string.Empty : eosReconnectGameId ?? steamReconnectGameId ?? string.Empty;
        public event Action LocalClientRestarted;
        public event Action<string> LocalClientReconnectFailed;
        private readonly Dictionary<string, TaskCompletionSource<RoomConfigurationResult>> pendingRoomCommands =
            new Dictionary<string, TaskCompletionSource<RoomConfigurationResult>>(StringComparer.Ordinal);

        public event Action ClientDisconnected;
        public event Action<MirrorServerConnectionInfo> ServerClientConnected;
        public event Action<int> ServerClientDisconnected;
        public event Action LocalClientConnected;
        public event Action LocalClientDisconnected;
        public event Action<int, string> ServerLocalIdentityPresented;
        public event Action<RoomState> WaitingRoomStateReceived;
        internal event Action<int, WaitingRoomProfileMessage> WaitingRoomProfileReceived;
        internal event Action<WaitingRoomAvatarMessage> WaitingRoomAvatarReceived;
        internal void SendWaitingRoomAvatar(int connectionId, PlayerSeat seat)
        {
            if (NetworkServer.connections.TryGetValue(connectionId, out var connection))
                connection.Send(new WaitingRoomAvatarMessage { PlayerId = seat.PlayerId, Avatar = seat.RoomAvatar });
        }
        internal void SendWaitingRoomProfile(WaitingRoomProfileMessage profile)
        {
            if (NetworkClient.isConnected) NetworkClient.Send(profile);
        }
        public event Action<int, RoomConfigurationMessage> WaitingRoomCommandReceived;
        public static MirrorNetworkRuntime Instance { get; private set; }
        public NetworkManager Manager => networkManager;
#if !UNITY_ANDROID || UNITY_EDITOR
        public FizzySteamworks Transport => steamTransport;
#endif
        public TelepathyTransport LocalTransport => localTransport;
        public Mirror.Transport ActiveTransport { get; private set; }
        public bool IsLocalTestMode { get; private set; }
        public bool IsHost => NetworkServer.active && NetworkClient.active;

        public static MirrorNetworkRuntime Ensure()
        {
            if (Instance == null)
            {
                throw new InvalidOperationException(
                    "缺少预接线的 NetworkRuntimeRoot。请重建网络运行时 Prefab 并确认 StartScene 接线完整。");
            }

            return Instance;
        }

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                gameObject.SetActive(false);
                Destroy(gameObject);
                return;
            }
            Instance = this;
            DontDestroyOnLoad(gameObject);
            if (!TryValidatePersistentConfiguration(out var reason))
            {
                throw new InvalidOperationException("NetworkRuntimeRoot 接线无效：" + reason);
            }

            IsLocalTestMode = LocalMirrorTestMode.IsEnabled;
            LocalTransport.enabled = false;
#if !UNITY_ANDROID || UNITY_EDITOR
            Transport.enabled = false;
#endif
            if (IsLocalTestMode)
            {
                LocalTransport.port = LocalMirrorTestMode.RuntimeMirrorPort;
                ActiveTransport = LocalTransport;
            }
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN || UNITY_ANDROID
            else if (OnlineRoomServiceProvider.UseEos)
                ActiveTransport = eosTransport != null ? eosTransport : throw new InvalidOperationException("网络根预制体缺少 EOS 传输引用。");
#endif
#if !UNITY_ANDROID || UNITY_EDITOR
            else
            {
                Transport.AllowSteamRelay = true;
                Transport.UseNextGenSteamNetworking = true;
                ActiveTransport = Transport;
            }
#endif
            Manager.transport = ActiveTransport;
            Manager.maxConnections = 4;
            Manager.autoCreatePlayer = false;
            Mirror.Transport.active = ActiveTransport;
            UnityEngine.Application.quitting += OnApplicationQuitting;
        }

        public bool TryValidatePersistentConfiguration(out string reason)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            if (networkManager == null || eosTransport == null || localTransport == null)
#else
            if (networkManager == null || steamTransport == null || localTransport == null)
#endif
            {
                reason = "NetworkManager、FizzySteamworks 或 TelepathyTransport 引用为空。";
                return false;
            }

            if (networkManager.gameObject != gameObject ||
#if !UNITY_ANDROID || UNITY_EDITOR
                steamTransport.gameObject != gameObject ||
#endif
                localTransport.gameObject != gameObject)
            {
                reason = "核心网络组件必须与 MirrorNetworkRuntime 位于同一持久化根对象。";
                return false;
            }

            if (networkManager.maxConnections != 4 || networkManager.autoCreatePlayer)
            {
                reason = "NetworkManager 必须保持 maxConnections=4 且 autoCreatePlayer=false。";
                return false;
            }

            if (localTransport.port != LocalMirrorTestMode.MirrorPort)
            {
                reason = "TelepathyTransport 端口必须与 LocalMirrorTestMode.MirrorPort 一致。";
                return false;
            }

#if !UNITY_ANDROID || UNITY_EDITOR
            if (!steamTransport.AllowSteamRelay || !steamTransport.UseNextGenSteamNetworking)
            {
                reason = "FizzySteamworks 必须启用 Steam Relay 与 NextGen Steam Networking。";
                return false;
            }
#endif

            reason = string.Empty;
            return true;
        }

        private void OnDestroy()
        {
            if (Instance != this) return;
            UnityEngine.Application.quitting -= OnApplicationQuitting;
            ShutdownNetwork();
            NetworkExecutionObservation.FlushPending();
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN || UNITY_ANDROID
            eosSession?.Dispose();
            eosSession = null;
#endif
            Instance = null;
        }

        private void OnApplicationQuitting()
        {
            // 保存门禁已允许退出后才清理；先断传输，再释放共享房间服务和 Steam API。
            ShutdownNetwork();
            OnlineRoomServiceProvider.DisposeActive();
            NetworkManager.ResetStatics();
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN || UNITY_ANDROID
            eosSession?.Dispose();
            eosSession = null;
#endif
#if !UNITY_ANDROID || UNITY_EDITOR
            SteamBootstrap.Instance?.Shutdown();
#endif
            NetworkExecutionObservation.FlushPending();
        }

        private void Update()
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN || UNITY_ANDROID
            eosSession?.Platform?.Tick();
#endif
            while (true)
            {
                int connectionId;
                lock (disconnectQueueLock)
                {
                    if (pendingServerDisconnects.Count == 0) break;
                    connectionId = pendingServerDisconnects.Dequeue();
                }
                DisconnectServerClientNow(connectionId);
            }
            SendWaitingRoomLocalIdentity();
            if (serverIdentityRetryPending && NetworkServer.active && Time.unscaledTime >= nextServerIdentityRetryTime)
            {
                serverIdentityRetryPending = false;
                ServerIdentityRetryRequested?.Invoke();
            }
            // Mirror 回调可能晚于这一帧；已恢复传输时不能再按旧期限关闭房间。
            if (reconnectLocalClient && NetworkClient.isConnected)
            {
                if (TryValidateReconnectIdentity(out var connectedFailure)) OnLocalNetworkConnected();
                else FailClientReconnect(connectedFailure);
            }
            MonitorHeartbeats(Mathf.Min(Math.Max(0f, Time.unscaledDeltaTime), MaxHeartbeatDeltaSeconds));
            if (reconnectLocalClient && !NetworkClient.isConnected && NetworkClient.isConnecting &&
                localReconnectAttemptDeadline > 0f && Time.unscaledTime >= localReconnectAttemptDeadline &&
                Time.unscaledTime < localReconnectDeadline)
            {
                Debug.LogWarning("[ClientReconnectLifecycle] 单次回连拨号超时，中止挂起尝试并准备下次重试。");
                AbortInFlightReconnectAttempt();
                nextLocalReconnectTime = Time.unscaledTime + 1f;
            }
            if (reconnectLocalClient && Time.unscaledTime >= nextLocalReconnectTime)
            {
                if (Time.unscaledTime >= localReconnectDeadline)
                {
                    if (!TryValidateReconnectIdentity(out var timeoutFailure)) FailClientReconnect(timeoutFailure);
                    else SuspendClientReconnectForRetry();
                }
                else if (!NetworkClient.isConnected && !NetworkClient.isConnecting && NetworkClient.connection == null)
                {
                    if (!TryValidateReconnectIdentity(out var failure)) { FailClientReconnect(failure); return; }
                    float now = Time.unscaledTime;
                    nextLocalReconnectTime = now + 3f;
                    localReconnectAttemptStarted = now;
                    localReconnectAttemptDeadline = now + ResolveClientReconnectAttemptTimeoutSeconds();
                    localReconnectAttempts++;
                    Debug.Log("[LocalMirrorLifecycle] 本地回连尝试=" + localReconnectAttempts + "，地址=" + Manager.networkAddress);
                    UnsubscribeMirrorCallbacks();
                    if (NetworkClient.active) Manager.StopClient();
                    if (IsLocalTestMode) StartLocalClient(Manager.networkAddress);
                    else if (verifyEosReconnectMembership != null) StartEosClient(eosReconnectHost);
                    else StartClient(steamReconnectHostId);
                    LocalClientRestarted?.Invoke();
                }
            }
        }

        internal void MonitorHeartbeats(float step)
        {
            MonitorClientHeartbeat(step);
            MonitorServerHeartbeats(step);
        }

        internal float ResolveClientHeartbeatTimeoutSeconds()
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN || UNITY_ANDROID
            if (IsEosClientTransportActive()) return EosClientHeartbeatTimeoutSeconds;
#endif
            return ClientHeartbeatTimeoutSeconds;
        }

        internal float ResolveServerClientHeartbeatTimeoutSeconds(int connectionId)
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN || UNITY_ANDROID
            if (IsEosServerPeer(connectionId)) return EosServerClientHeartbeatTimeoutSeconds;
#endif
            return ServerClientHeartbeatTimeoutSeconds;
        }

        internal float ResolveClientReconnectAttemptTimeoutSeconds()
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN || UNITY_ANDROID
            if (verifyEosReconnectMembership != null || IsEosClientTransportActive())
                return EosClientReconnectAttemptTimeoutSeconds;
#endif
            return ClientReconnectAttemptTimeoutSeconds;
        }

#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN || UNITY_ANDROID
        private bool IsEosClientTransportActive() => eosTransport != null && ActiveTransport == eosTransport;

        private bool IsEosServerPeer(int connectionId)
        {
            if (eosTransport != null && ActiveTransport == eosTransport) return true;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            if (dual != null && ActiveTransport == dual) return !SteamPeer(connectionId);
#endif
            return false;
        }
#endif

        private void MonitorClientHeartbeat(float step)
        {
            if (networkShutdownRequested || NetworkServer.active || !NetworkClient.isConnected ||
                NetworkClient.connection == null || NetworkClient.connection is LocalConnectionToServer)
            {
                ResetClientHeartbeatTracking();
                return;
            }
            var connection = NetworkClient.connection;
            if (!ReferenceEquals(trackedClientConnection, connection) ||
                !Mathf.Approximately(lastObservedClientMessageTime, connection.lastMessageTime))
            {
                trackedClientConnection = connection;
                lastObservedClientMessageTime = connection.lastMessageTime;
                clientSilentSeconds = 0f;
                return;
            }
            clientSilentSeconds += step;
            float timeout = ResolveClientHeartbeatTimeoutSeconds();
            if (clientSilentSeconds < timeout) return;
            float silent = clientSilentSeconds;
            NetworkExecutionObservation.Event("connection.client.heartbeat_timeout", ObservationContext(),
                NetworkExecutionObservation.Enabled ? "silent_seconds=" + silent.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : null);
            Debug.LogWarning($"[ClientReconnectLifecycle] 客户端连续 {silent:F1}s 未收到房主响应（阈值 {timeout:F0}s），判定连接已断开。");
            DisconnectStaleClient("client_heartbeat_timeout");
        }

        private void MonitorServerHeartbeats(float step)
        {
            if (networkShutdownRequested || !NetworkServer.active)
            {
                serverClientHeartbeats.Clear();
                return;
            }
            staleServerHeartbeatIds.Clear();
            foreach (var id in serverClientHeartbeats.Keys)
                if (!NetworkServer.connections.ContainsKey(id)) staleServerHeartbeatIds.Add(id);
            for (int i = 0; i < staleServerHeartbeatIds.Count; i++)
                serverClientHeartbeats.Remove(staleServerHeartbeatIds[i]);

            foreach (var pair in NetworkServer.connections)
            {
                var connection = pair.Value;
                if (connection == null || connection is LocalConnectionToClient || disconnectingServerConnections.Contains(pair.Key))
                    continue;
                if (!serverClientHeartbeats.TryGetValue(pair.Key, out var state) ||
                    !ReferenceEquals(state.Connection, connection) ||
                    !Mathf.Approximately(state.LastMessageTime, connection.lastMessageTime))
                {
                    serverClientHeartbeats[pair.Key] = new PeerHeartbeatState(connection, connection.lastMessageTime, 0f);
                    continue;
                }
                float silent = state.SilentSeconds + step;
                float timeout = ResolveServerClientHeartbeatTimeoutSeconds(pair.Key);
                if (silent >= timeout)
                {
                    serverClientHeartbeats.Remove(pair.Key);
                    NetworkExecutionObservation.Event("connection.server.heartbeat_timeout", ObservationContext(),
                        NetworkExecutionObservation.Enabled ? $"connection={pair.Key};silent_seconds={silent:F1}" : null);
                    Debug.LogWarning($"[ClientReconnectLifecycle] 房主连续 {silent:F1}s 未收到远端连接 {pair.Key} 响应（阈值 {timeout:F0}s），主动断开失效连接。");
                    RequestServerDisconnect(pair.Key);
                }
                else
                {
                    serverClientHeartbeats[pair.Key] = new PeerHeartbeatState(connection, state.LastMessageTime, silent);
                }
            }
        }

        private void ResetClientHeartbeatTracking()
        {
            trackedClientConnection = null;
            lastObservedClientMessageTime = 0f;
            clientSilentSeconds = 0f;
        }

        private void DisconnectStaleClient(string reason)
        {
            ResetClientHeartbeatTracking();
            localReconnectAttemptStarted = 0f;
            localReconnectAttemptDeadline = 0f;
            if (NetworkClient.active || NetworkClient.connection != null)
            {
                if (Mirror.Transport.active != null) NetworkClient.Disconnect();
                // 部分传输在异常或半开状态下调用 ClientDisconnect 时不会同步回调 OnClientDisconnected；兜底触发标准清理。
                if (NetworkClient.active || NetworkClient.connection != null)
                    (Mirror.Transport.active ?? ActiveTransport)?.OnClientDisconnected?.Invoke();
            }
            if (!localClientDisconnectedPublished) OnLocalNetworkDisconnected();
            Debug.LogWarning("[ClientReconnectLifecycle] 已关闭失效客户端连接，原因=" + reason);
        }

        private void AbortInFlightReconnectAttempt()
        {
            localReconnectAttemptStarted = 0f;
            localReconnectAttemptDeadline = 0f;
            if (NetworkClient.active || NetworkClient.connection != null)
            {
                if (Mirror.Transport.active != null)
                {
                    if (Manager != null && NetworkClient.active) Manager.StopClient();
                    else NetworkClient.Disconnect();
                }
                if (NetworkClient.active || NetworkClient.connection != null)
                    (Mirror.Transport.active ?? ActiveTransport)?.OnClientDisconnected?.Invoke();
            }
        }

        public bool TryBeginLocalClientReconnect() => IsLocalTestMode && TryBeginClientReconnect();

        /// <summary>保留原房间身份，重试已断开的本机客户端连接。</summary>
        public bool TryRequestClientReconnect()
        {
            if (networkShutdownRequested || NetworkServer.active) return false;
            if (reconnectWaitingForRetry)
            {
                if (NetworkClient.isConnected || NetworkClient.isConnecting || !TryValidateReconnectIdentity(out _)) return false;
                reconnectWaitingForRetry = false;
                if (!TryBeginClientReconnect()) { reconnectWaitingForRetry = true; return false; }
                nextLocalReconnectTime = Time.unscaledTime;
                return true;
            }
            if (reconnectLocalClient)
            {
                if (!HasClientReconnectIdentity || !TryValidateReconnectIdentity(out _)) return false;
                if (!NetworkClient.isConnected && NetworkClient.isConnecting &&
                    localReconnectAttemptStarted > 0f && Time.unscaledTime >= localReconnectAttemptStarted + 3f)
                    AbortInFlightReconnectAttempt();
                if (!NetworkClient.isConnected && !NetworkClient.isConnecting) nextLocalReconnectTime = Time.unscaledTime;
                return true;
            }
            // 活跃窗口可能有未确认操作；不能为了重连主动切断健康链路。
            if (NetworkClient.isConnected || NetworkClient.isConnecting || !TryBeginClientReconnect()) return false;
            nextLocalReconnectTime = Time.unscaledTime;
            return true;
        }

        // 仅当链路已持续静默失联时允许跳过协商直接断开并进入重连；健康链路必须走房主安全边界暂停。
        internal bool TryForceDisconnectStaleClientForReconnect()
        {
            if (networkShutdownRequested || NetworkServer.active || !NetworkClient.isConnected || reconnectLocalClient ||
                !IsClientLinkSuspectedDead || !TryBeginClientReconnect()) return false;
            DisconnectStaleClient("manual_stale_reconnect");
            nextLocalReconnectTime = Time.unscaledTime;
            return true;
        }

        // 只由已认证 Host 的安全边界许可调用；普通按钮不能直接切断连接。
        internal bool TryReconnectAfterHostPause()
        {
            if (networkShutdownRequested || NetworkServer.active || !NetworkClient.isConnected || reconnectLocalClient || !TryBeginClientReconnect()) return false;
            DisconnectStaleClient("coordinated_host_pause");
            return true;
        }

        public bool TryBeginClientReconnect()
        {
            if (networkShutdownRequested || NetworkServer.active || !HasClientReconnectIdentity || !TryValidateReconnectIdentity(out _)) return false;
            // 停止旧连接时可能再次收到断线回调；只有玩家主动请求才开启新一轮尝试。
            if (reconnectWaitingForRetry) return true;
            if (reconnectLocalClient) return true;
            reconnectLocalClient = true;
            localReconnectAttempts = 0;
            localReconnectDeadline = Time.unscaledTime + 60f;
            nextLocalReconnectTime = Time.unscaledTime + 1f;
            NetworkExecutionObservation.Event("connection.reconnect.accepted", ObservationContext(), "physical_deadline_seconds=60");
            Debug.Log("[ClientReconnectLifecycle] 已接纳原身份回连，模式=" + (IsLocalTestMode ? "Local" : verifyEosReconnectMembership != null ? "EOS" : "Steam") + "，期限秒=60。");
            return true;
        }

        private void SuspendClientReconnectForRetry()
        {
            reconnectLocalClient = false;
            reconnectWaitingForRetry = true;
            localReconnectAttemptStarted = 0f;
            localReconnectAttemptDeadline = 0f;
            NetworkExecutionObservation.Event("connection.reconnect.waiting_for_retry", ObservationContext(), "physical_deadline_seconds=60");
            Debug.LogWarning("[ClientReconnectLifecycle] 本轮自动回连超时，保留原房间身份以便手动重试。");
            // 在 Update 中停止尚未完成的传输，避免继续占用连接；断线回调不得终结原会话。
            if (NetworkClient.active || NetworkClient.connection != null)
            {
                if (Mirror.Transport.active != null || NetworkClient.connection == null)
                {
                    if (Manager != null && NetworkClient.active) Manager.StopClient();
                    else NetworkClient.Disconnect();
                }
                if (NetworkClient.active || NetworkClient.connection != null)
                    (Mirror.Transport.active ?? ActiveTransport)?.OnClientDisconnected?.Invoke();
            }
        }

        public void ConfigureSteamClientReconnect(ulong lobbyId, ulong hostSteamId, ulong localSteamId, string gameId)
        {
            if (networkShutdownRequested || IsLocalTestMode || NetworkServer.active || verifyEosReconnectMembership != null || lobbyId == 0 || hostSteamId == 0 || localSteamId == 0 ||
                hostSteamId == localSteamId || string.IsNullOrWhiteSpace(gameId) || !SteamReady() || ReadSteamAccount() != localSteamId)
                throw new InvalidOperationException("steam_reconnect_identity_invalid");
            if (steamReconnectLobbyId != 0 && (steamReconnectLobbyId != lobbyId || steamReconnectHostId != hostSteamId ||
                steamReconnectLocalId != localSteamId || steamReconnectGameId != gameId)) throw new InvalidOperationException("steam_reconnect_identity_conflict");
            steamReconnectLobbyId = lobbyId; steamReconnectHostId = hostSteamId; steamReconnectLocalId = localSteamId; steamReconnectGameId = gameId;
            steamReconnectCancelled = false;
        }

        internal void ConfigureEosClientReconnect(string gameId, string hostPuid, Func<bool> verifyMembership)
        {
            if (networkShutdownRequested || IsLocalTestMode || NetworkServer.active || steamReconnectLobbyId != 0 ||
                string.IsNullOrWhiteSpace(gameId) || string.IsNullOrWhiteSpace(hostPuid) || verifyMembership == null || !verifyMembership())
                throw new InvalidOperationException("eos_reconnect_identity_invalid");
            if (verifyEosReconnectMembership != null)
            {
                if (eosReconnectGameId != gameId || eosReconnectHost != hostPuid)
                    throw new InvalidOperationException("eos_reconnect_identity_conflict");
                return;
            }
            eosReconnectGameId = gameId;
            eosReconnectHost = hostPuid;
            verifyEosReconnectMembership = verifyMembership;
            steamReconnectCancelled = false;
        }

        public void ClearSteamClientReconnect()
        {
            if (!IsLocalTestMode) { reconnectLocalClient = false; steamReconnectCancelled = true; }
            reconnectWaitingForRetry = false;
            steamReconnectLobbyId = steamReconnectHostId = steamReconnectLocalId = 0; steamReconnectGameId = null;
        }

        public void RequestServerIdentityRetry() => RequestServerIdentityRetry(3f);

        public void RequestServerIdentityRetry(float delaySeconds)
        {
            if (networkShutdownRequested || !NetworkServer.active) return;
            float targetTime = Time.unscaledTime + Math.Max(0.05f, delaySeconds);
            if (serverIdentityRetryPending && nextServerIdentityRetryTime <= targetTime) return;
            serverIdentityRetryPending = true;
            nextServerIdentityRetryTime = targetTime;
        }

#if !UNITY_ANDROID || UNITY_EDITOR
        private bool SteamReady() => steamReadyProbe?.Invoke() ?? SteamBootstrap.IsInitialized;
        private ulong ReadSteamAccount() => steamAccountProbe?.Invoke() ?? Steamworks.SteamUser.GetSteamID().m_SteamID;
        private bool TryValidateSteamOrLocalReconnect(out string failure)
        {
            failure = IsLocalTestMode ? "simulation_local_reconnect_identity_lost" : "simulation_steam_reconnect_identity_lost";
            if (!HasClientReconnectIdentity) return false;
            if (IsLocalTestMode) return true;
            var lobby = new Steamworks.CSteamID(steamReconnectLobbyId);
            ulong owner = steamOwnerProbe?.Invoke(steamReconnectLobbyId) ?? Steamworks.SteamMatchmaking.GetLobbyOwner(lobby).m_SteamID;
            if (owner != 0 && owner != steamReconnectHostId) { failure = "simulation_steam_host_changed"; return false; }
            int count = steamMemberCountProbe?.Invoke(steamReconnectLobbyId) ?? Steamworks.SteamMatchmaking.GetNumLobbyMembers(lobby);
            // 0表示平台此刻没有可验证读数；不能以此猜换主或踢掉原成员。
            if (count <= 0) return true;
            bool local = false, host = false;
            for (int i = 0; i < count; i++)
            {
                ulong member = steamMemberProbe?.Invoke(steamReconnectLobbyId, i) ?? Steamworks.SteamMatchmaking.GetLobbyMemberByIndex(lobby, i).m_SteamID;
                local |= member == steamReconnectLocalId; host |= member == steamReconnectHostId;
            }
            if (!local || !host) { failure = !host ? "simulation_steam_host_left" : "simulation_steam_lobby_left"; return false; }
            return true;
        }
#else
        private bool SteamReady() => false;
        private ulong ReadSteamAccount() => 0;
        private bool TryValidateSteamOrLocalReconnect(out string failure)
        {
            failure = "simulation_local_reconnect_identity_lost";
            return IsLocalTestMode && HasClientReconnectIdentity;
        }
#endif

        private bool TryValidateReconnectIdentity(out string failure)
        {
            if (verifyEosReconnectMembership == null) return TryValidateSteamOrLocalReconnect(out failure);
            failure = "simulation_eos_reconnect_identity_lost";
            return HasClientReconnectIdentity;
        }

        private void FailClientReconnect(string code)
        {
            NetworkExecutionObservation.Event("connection.reconnect.failed", ObservationContext(), code);
            if (!reconnectLocalClient) return;
            reconnectLocalClient = false;
            if (!IsLocalTestMode) ClearSteamClientReconnect();
            Debug.LogWarning("[ClientReconnectLifecycle] 原身份回连终止，原因=" + code);
            LocalClientReconnectFailed?.Invoke(code); ClientDisconnected?.Invoke();
        }

        public void StartHost()
        {
            if (IsLocalTestMode) throw new InvalidOperationException("本地测试模式必须使用 StartLocalHost。");
#if !UNITY_ANDROID || UNITY_EDITOR
            if (!OnlineRoomServiceProvider.UseEos && !SteamBootstrap.IsInitialized) throw new InvalidOperationException("Steam 尚未初始化。");
#endif
            if (!NetworkServer.active && !NetworkClient.active)
            {
                ActivateConfiguredTransport();
                PrepareForNetworkStart();
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN || UNITY_ANDROID
                if (OnlineRoomServiceProvider.UseEos) Manager.maxConnections = (int)EosLobby.AdmissionCapacity;
#endif
                Manager.StartHost();
                MirrorCommandTransport.RegisterEarlyCheckpointHandler();
                SubscribeMirrorCallbacks();
                PublishExistingConnections();
            }
        }

        public void StartLocalHost()
        {
            if (!IsLocalTestMode) throw new InvalidOperationException("当前未启用 Mirror 本地测试模式。");
            if (!NetworkServer.active && !NetworkClient.active)
            {
                ActivateConfiguredTransport();
                PrepareForNetworkStart();
                Manager.StartHost();
                MirrorCommandTransport.RegisterEarlyCheckpointHandler();
                SubscribeMirrorCallbacks();
                NetworkServer.RegisterHandler<WaitingRoomLocalIdentityMessage>(OnWaitingRoomLocalIdentity, false);
                PublishExistingConnections();
            }
        }

        public void StartClient(ulong hostSteamId)
        {
            if (IsLocalTestMode) throw new InvalidOperationException("本地测试模式必须使用 StartLocalClient。");
            if (!SteamReady()) throw new InvalidOperationException("Steam 尚未初始化。");
            if (hostSteamId == 0) throw new ArgumentOutOfRangeException(nameof(hostSteamId));
            Manager.networkAddress = hostSteamId.ToString();
            StartNetworkClient();
        }

        internal void StartEosClient(string hostPuid)
        {
            if (!OnlineRoomServiceProvider.UseEos || string.IsNullOrWhiteSpace(hostPuid)) throw new InvalidOperationException("缺少 EOS 房主身份。");
            Manager.networkAddress = hostPuid;
            StartNetworkClient();
        }

        private void StartNetworkClient()
        {
            if (!NetworkClient.active && !NetworkServer.active)
            {
                ActivateConfiguredTransport();
                PrepareForNetworkStart();
                Manager.StartClient();
                SubscribeMirrorCallbacks();
                PublishCurrentClientState();
            }
        }

        public void StartLocalClient(string host)
        {
            if (!IsLocalTestMode) throw new InvalidOperationException("当前未启用 Mirror 本地测试模式。");
            if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("本地 Mirror 主机地址不能为空。", nameof(host));
            Manager.networkAddress = host.Trim();
            if (!NetworkClient.active && !NetworkServer.active)
            {
                ActivateConfiguredTransport();
                PrepareForNetworkStart();
                Manager.StartClient();
                SubscribeMirrorCallbacks();
                PublishCurrentClientState();
            }
        }

        public void SetLocalClientIdentityTicket(string ticket)
        {
            lock (localIdentityLock)
            {
                localClientIdentityTicket = ticket ?? string.Empty;
                localIdentitySendPending = !string.IsNullOrEmpty(localClientIdentityTicket);
            }
        }

        public void RequestServerDisconnect(int connectionId)
        {
            if (connectionId < 0) return;
            lock (disconnectQueueLock)
                if (!pendingServerDisconnects.Contains(connectionId)) pendingServerDisconnects.Enqueue(connectionId);
        }

        public bool IsServerClientActive(int connectionId)
        {
            return NetworkServer.active && NetworkServer.connections.ContainsKey(connectionId) &&
                   !disconnectingServerConnections.Contains(connectionId);
        }

        public void BroadcastWaitingRoomState(RoomState room)
        {
            if (!NetworkServer.active || room == null) return;
            var message = new WaitingRoomStateMessage { Json = RoomStateSerializer.Serialize(room) };
            foreach (var connection in NetworkServer.connections.Values)
            {
                if (connection == null || connection is LocalConnectionToClient) continue;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                if (ActiveTransport == dual && !roomIdentities.ContainsKey(connection.connectionId)) continue;
#endif
                connection.Send(message, Channels.Reliable);
            }
        }

        public void ShutdownNetwork()
        {
            networkShutdownRequested = true;
            eosReconnectGameId = eosReconnectHost = null;
            verifyEosReconnectMembership = null;
            serverIdentityRetryPending = false;
            ClearSteamClientReconnect();
            reconnectLocalClient = false;
            localReconnectAttempts = 0;
            NetworkServer.UnregisterHandler<WaitingRoomCommandMessage>();
            NetworkServer.UnregisterHandler<WaitingRoomProfileMessage>();
            NetworkClient.UnregisterHandler<WaitingRoomAvatarMessage>();
            NetworkClient.UnregisterHandler<WaitingRoomCommandReplyMessage>();
            foreach (var completion in pendingRoomCommands.Values)
                completion.TrySetResult(RoomConfigurationService.Result(null, "service_unavailable"));
            pendingRoomCommands.Clear();
            if (NetworkServer.active && IsLocalTestMode)
                NetworkServer.UnregisterHandler<WaitingRoomLocalIdentityMessage>();
            NetworkClient.UnregisterHandler<WaitingRoomStateMessage>();
            UnsubscribeMirrorCallbacks();
            if (NetworkServer.active && NetworkClient.active) Manager.StopHost();
            else if (NetworkClient.active) Manager.StopClient();
            else if (NetworkServer.active) Manager.StopServer();
            if (ActiveTransport != null)
            {
                // 必须在 Steam API 释放前关闭传输层，并取消尚未执行的 Relay 初始化。
                ActiveTransport.CancelInvoke();
                ActiveTransport.Shutdown();
                ActiveTransport.enabled = false;
            }
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN || UNITY_ANDROID
            if (OnlineRoomServiceProvider.UseEos && Manager != null) Manager.maxConnections = 4;
#endif
            publishedServerConnections.Clear();
            roomIdentities.Clear();
            disconnectingServerConnections.Clear();
            serverClientHeartbeats.Clear();
            ResetClientHeartbeatTracking();
            localReconnectAttemptStarted = 0f;
            localReconnectAttemptDeadline = 0f;
            localClientConnectedPublished = false;
            localClientDisconnectedPublished = false;
            lock (localIdentityLock)
            {
                localClientIdentityTicket = string.Empty;
                localIdentitySendPending = false;
            }
            lock (disconnectQueueLock) pendingServerDisconnects.Clear();
        }

        private void SubscribeMirrorCallbacks()
        {
            if (mirrorCallbacksSubscribed) return;
            NetworkServer.OnConnectedEvent += OnServerConnected;
            NetworkServer.OnDisconnectedEvent += OnServerDisconnected;
            NetworkClient.OnConnectedEvent += OnLocalNetworkConnected;
            NetworkClient.OnDisconnectedEvent -= OnLocalNetworkDisconnected;
            NetworkClient.OnDisconnectedEvent += OnLocalNetworkDisconnected;
            if (ActiveTransport != null)
            {
                ActiveTransport.OnClientError += OnTransportClientError;
                ActiveTransport.OnServerError += OnTransportServerError;
            }
            mirrorCallbacksSubscribed = true;
        }

        private void UnsubscribeMirrorCallbacks()
        {
            if (!mirrorCallbacksSubscribed) return;
            NetworkServer.OnConnectedEvent -= OnServerConnected;
            NetworkServer.OnDisconnectedEvent -= OnServerDisconnected;
            NetworkClient.OnConnectedEvent -= OnLocalNetworkConnected;
            NetworkClient.OnDisconnectedEvent -= OnLocalNetworkDisconnected;
            if (ActiveTransport != null)
            {
                ActiveTransport.OnClientError -= OnTransportClientError;
                ActiveTransport.OnServerError -= OnTransportServerError;
            }
            mirrorCallbacksSubscribed = false;
        }

        private void PublishExistingConnections()
        {
            foreach (var connection in NetworkServer.connections.Values) OnServerConnected(connection);
            PublishCurrentClientState();
        }

        private void PublishCurrentClientState()
        {
            if (NetworkClient.isConnected) OnLocalNetworkConnected();
            else if (!NetworkClient.active) OnLocalNetworkDisconnected();
        }

        private void OnServerConnected(NetworkConnectionToClient connection)
        {
            if (connection == null || !publishedServerConnections.Add(connection.connectionId)) return;
            ServerClientConnected?.Invoke(new MirrorServerConnectionInfo(
                connection.connectionId,
                connection.address,
                connection is LocalConnectionToClient));
        }

        private void OnServerDisconnected(NetworkConnectionToClient connection)
        {
            NetworkExecutionObservation.Event("connection.server.disconnected_callback", ObservationContext(),
                NetworkExecutionObservation.Enabled ? "connection=" + (connection?.connectionId ?? -1) : null);
            if (connection == null) return;
            roomIdentities.Remove(connection.connectionId);
            publishedServerConnections.Remove(connection.connectionId);
            disconnectingServerConnections.Remove(connection.connectionId);
            serverClientHeartbeats.Remove(connection.connectionId);
            ServerClientDisconnected?.Invoke(connection.connectionId);
        }

        private void OnLocalNetworkConnected()
        {
            if (networkShutdownRequested || reconnectWaitingForRetry || !IsLocalTestMode && steamReconnectCancelled || localClientConnectedPublished) return;
            NetworkExecutionObservation.Event("connection.client.connected_callback", ObservationContext());
            if (reconnectLocalClient && !TryValidateReconnectIdentity(out var failure)) { FailClientReconnect(failure); return; }
            ResetClientHeartbeatTracking();
            localReconnectAttemptStarted = 0f;
            localReconnectAttemptDeadline = 0f;
            localClientConnectedPublished = true;
            localClientDisconnectedPublished = false;
            bool wasReconnecting = reconnectLocalClient;
            reconnectLocalClient = false;
            if (wasReconnecting) Debug.Log("[LocalMirrorLifecycle] 本地传输已回连，等待原身份认证与会话接续。");
            LocalClientConnected?.Invoke();
            lock (localIdentityLock)
                localIdentitySendPending = !string.IsNullOrEmpty(localClientIdentityTicket);
            SendWaitingRoomLocalIdentity();
        }

        private void OnLocalNetworkDisconnected()
        {
            if (networkShutdownRequested || localClientDisconnectedPublished) return;
            NetworkExecutionObservation.Event("connection.client.disconnected_callback", ObservationContext());
            ResetClientHeartbeatTracking();
            localReconnectAttemptStarted = 0f;
            localReconnectAttemptDeadline = 0f;
            localClientDisconnectedPublished = true;
            localClientConnectedPublished = false;
            LocalClientDisconnected?.Invoke();
            if (networkShutdownRequested) return;
            Debug.LogWarning("[LocalMirrorLifecycle] 本地连接断开，模式=" + IsLocalTestMode + "，回连接纳=" + reconnectLocalClient + "，原票据存在=" + HasLocalClientIdentityTicket);
            // 已接纳的物理断线及等待手动重试均不表示原房间终结。
            if (!reconnectLocalClient && !reconnectWaitingForRetry) ClientDisconnected?.Invoke();
        }

        private void OnTransportClientError(TransportError error, string reason)
        {
            NetworkExecutionObservation.Event("connection.client.transport_error", ObservationContext(),
                NetworkExecutionObservation.Enabled ? error + ":" + reason : null);
            Debug.LogWarning("[LocalMirrorLifecycle] 传输客户端错误；utc=" + DateTime.UtcNow.ToString("O") + "，错误=" + error + "，原因=" + reason);
        }

        private void OnTransportServerError(int connectionId, TransportError error, string reason)
        {
            NetworkExecutionObservation.Event("connection.server.transport_error", ObservationContext(),
                NetworkExecutionObservation.Enabled ? "connection=" + connectionId + ";" + error + ":" + reason : null);
            Debug.LogWarning("[LocalMirrorLifecycle] 传输服务端错误；utc=" + DateTime.UtcNow.ToString("O") + "，连接=" + connectionId + "，错误=" + error + "，原因=" + reason);
        }

        private NetworkExecutionObservation.Context ObservationContext() => !NetworkExecutionObservation.Enabled ? default :
            MirrorCommandTransport.Instance != null ? MirrorCommandTransport.Instance.ReadObservationContext() :
            new NetworkExecutionObservation.Context { Frame = Time.frameCount, GameId = ClientReconnectGameId, Mode = IsHost ? "Host" : "Client" };

        private void PrepareForNetworkStart()
        {
            networkShutdownRequested = false;
            steamReconnectCancelled = false;
            publishedServerConnections.Clear();
            disconnectingServerConnections.Clear();
            serverClientHeartbeats.Clear();
            ResetClientHeartbeatTracking();
            localClientConnectedPublished = false;
            localClientDisconnectedPublished = false;
            NetworkClient.RegisterHandler<WaitingRoomStateMessage>(OnWaitingRoomState, false);
            NetworkClient.RegisterHandler<WaitingRoomCommandReplyMessage>(OnWaitingRoomCommandReply, false);
            NetworkServer.RegisterHandler<WaitingRoomCommandMessage>(OnWaitingRoomCommand, false);
            NetworkServer.RegisterHandler<WaitingRoomProfileMessage>((connection, profile) =>
                WaitingRoomProfileReceived?.Invoke(connection.connectionId, profile), false);
            NetworkClient.RegisterHandler<WaitingRoomAvatarMessage>(avatar => WaitingRoomAvatarReceived?.Invoke(avatar), false);
            lock (disconnectQueueLock) pendingServerDisconnects.Clear();
        }

        private void ActivateConfiguredTransport()
        {
            if (ActiveTransport == null)
            {
                throw new InvalidOperationException("NetworkRuntimeRoot 尚未选择活动 Transport。");
            }

            LocalTransport.enabled = ActiveTransport == LocalTransport;
#if !UNITY_ANDROID || UNITY_EDITOR
            Transport.enabled = ActiveTransport == Transport
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                || (dual != null && ActiveTransport == dual)
#endif
                ;
#endif
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN || UNITY_ANDROID
            if (eosTransport != null) eosTransport.enabled = ActiveTransport == eosTransport
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                || (dual != null && ActiveTransport == dual)
#endif
                ;
#endif
            ActiveTransport.enabled = true;
            Manager.transport = ActiveTransport;
            Mirror.Transport.active = ActiveTransport;
        }

        private void OnWaitingRoomLocalIdentity(
            NetworkConnectionToClient connection,
            WaitingRoomLocalIdentityMessage message)
        {
            if (!IsLocalTestMode || connection == null) return;
            using (NetworkExecutionObservation.Begin("connection.identity_callback", ObservationContext()))
                ServerLocalIdentityPresented?.Invoke(connection.connectionId, message.Ticket);
        }

        private void OnWaitingRoomState(WaitingRoomStateMessage message)
        {
            if (NetworkServer.active || string.IsNullOrEmpty(message.Json)) return;
            if (!RoomStateSerializer.TryDeserialize(message.Json, out var room, out var reason))
            { Debug.LogError(reason); NetworkClient.Disconnect(); return; }
            WaitingRoomStateReceived?.Invoke(room);
        }

        public async Task<RoomConfigurationResult> SendWaitingRoomCommandAsync(RoomConfigurationMessage message)
        {
            if (!NetworkClient.isConnected || pendingRoomCommands.Count >= 32)
                return RoomConfigurationService.Result(null, "service_unavailable");
            var commandId = message.ReadRequest().CommandId;
            if (!pendingRoomCommands.TryGetValue(commandId, out var completion))
            {
                completion = new TaskCompletionSource<RoomConfigurationResult>();
                pendingRoomCommands.Add(commandId, completion);
                NetworkClient.Send(new WaitingRoomCommandMessage { Json = JsonConvert.SerializeObject(message) }, Channels.Reliable);
            }
            if (await Task.WhenAny(completion.Task, Task.Delay(10000)) != completion.Task)
            { pendingRoomCommands.Remove(commandId); return RoomConfigurationService.Result(null, "service_unavailable"); }
            return await completion.Task;
        }

        public void SendWaitingRoomCommandReply(int connectionId, RoomConfigurationReply reply)
        {
            if (NetworkServer.connections.TryGetValue(connectionId, out var connection))
                connection.Send(new WaitingRoomCommandReplyMessage { Json = JsonConvert.SerializeObject(reply) }, Channels.Reliable);
        }

        private void OnWaitingRoomCommand(NetworkConnectionToClient connection, WaitingRoomCommandMessage message)
        {
            if (connection == null) return;
            try
            {
                if (!RoomConfigurationMessage.TryDeserialize(message.Json, out var command)) { connection.Disconnect(); return; }
                WaitingRoomCommandReceived?.Invoke(connection.connectionId, command);
            }
            catch (JsonException) { connection.Disconnect(); }
        }

        private void OnWaitingRoomCommandReply(WaitingRoomCommandReplyMessage message)
        {
            if (NetworkServer.active) return;
            try
            {
                if (!RoomConfigurationReply.TryDeserialize(message.Json, out var reply))
                { Debug.LogError("room_protocol_mismatch"); NetworkClient.Disconnect(); return; }
                if (!pendingRoomCommands.TryGetValue(reply.CommandId, out var completion)) return;
                pendingRoomCommands.Remove(reply.CommandId);
                completion.TrySetResult(reply.Result);
            }
            catch (JsonException) { Debug.LogError("room_protocol_mismatch"); NetworkClient.Disconnect(); }
        }

        private void SendWaitingRoomLocalIdentity()
        {
            if (!IsLocalTestMode || !NetworkClient.isConnected) return;
            string ticket;
            lock (localIdentityLock)
            {
                if (!localIdentitySendPending || string.IsNullOrEmpty(localClientIdentityTicket)) return;
                ticket = localClientIdentityTicket;
                localIdentitySendPending = false;
            }
            NetworkClient.Send(new WaitingRoomLocalIdentityMessage { Ticket = ticket });
        }

        private void DisconnectServerClientNow(int connectionId)
        {
            if (!NetworkServer.connections.TryGetValue(connectionId, out var connection)) return;
            disconnectingServerConnections.Add(connectionId);
            connection.Disconnect();
        }
    }

    // 可选诊断，既不参与规则状态，也不向协议添加字段。关闭时不创建文件或写入任务。
    internal static class NetworkExecutionObservation
    {
        private static readonly string outputPath;
        private static readonly string configurationError;
        private static int disabled, warningPublished;
        private static string failureReason;
        internal static string FailureReason => Volatile.Read(ref failureReason);
        private static long nextId;
        private static readonly int mainThreadId = Thread.CurrentThread.ManagedThreadId;
        private const double LongStageMilliseconds = 100;
        internal static readonly bool ReplayRequested;
        internal static readonly string ReplayOutputDirectory;
        internal static readonly long ReplayTargetSequence = 32;
        private static readonly string replayConfigurationError;

        static NetworkExecutionObservation()
        {
            bool requested = false;
            string path = null;
            string replayOutputArgument = null, replayTargetArgument = null;
            foreach (var argument in Environment.GetCommandLineArgs())
            {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                if (argument == "--yc-performance-replay-capture") ReplayRequested = true;
                if (argument.StartsWith("--yc-performance-replay-output=", StringComparison.Ordinal)) replayOutputArgument = argument;
                if (argument.StartsWith("--yc-performance-replay-target=", StringComparison.Ordinal)) replayTargetArgument = argument;
#endif
                if (argument == "--yc-network-observation") requested = true;
                const string prefix = "--yc-network-observation-output=";
                if (argument.StartsWith(prefix, StringComparison.Ordinal)) path = argument.Substring(prefix.Length);
            }
            if (ReplayRequested)
            {
                try
                {
                    const string outputPrefix = "--yc-performance-replay-output=";
                    string replayPath = replayOutputArgument == null ? null : replayOutputArgument.Substring(outputPrefix.Length);
                    if (string.IsNullOrWhiteSpace(replayPath) || !Path.IsPathRooted(replayPath)) throw new ArgumentException("重放诊断必须提供绝对输出目录。");
                    ReplayOutputDirectory = Path.GetFullPath(replayPath);
                    if (replayTargetArgument != null && (!long.TryParse(replayTargetArgument.Substring("--yc-performance-replay-target=".Length), out ReplayTargetSequence) || ReplayTargetSequence <= 0))
                        throw new ArgumentException("重放目标序号必须为正数。");
                }
                catch (Exception error) { replayConfigurationError = error.Message; }
            }
#if UNITY_ANDROID && YC_CROSSPLAY_TABLET
            requested = true;
            path = Path.Combine(YC.PlayerJourney.TabletProbeLink.DirectoryPath, "trace.jsonl");
#endif
            if (!requested) return;
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
                    throw new ArgumentException("必须提供绝对 JSONL 输出路径。");
                outputPath = Path.GetFullPath(path);
#if UNITY_EDITOR || DEVELOPMENT_BUILD || YC_EOS_ACCEPTANCE || YC_CROSSPLAY_TABLET || YC_CROSSPLAY_FIXTURE
                YC.PlayerJourney.NetworkProbeDiagnostics.PublishObservationState(true);
#endif
            }
            catch (Exception error) { configurationError = error.Message; }
        }

        internal static NetworkPerformanceReplayCapture CreateReplayCapture(YC.Application.Sessions.DeterministicSimulationSessionOptions options)
        {
            if (!ReplayRequested) return null;
            try
            {
                if (replayConfigurationError != null) throw new ArgumentException(replayConfigurationError);
                if (!Enabled) throw new ArgumentException("重放捕获需同时启用有效的--yc-network-observation。");
                return NetworkPerformanceReplayCapture.Create(ReplayOutputDirectory, options, ReplayTargetSequence);
            }
            catch (Exception error) { Debug.LogWarning("[PerformanceReplay] 输入捕获未启用：" + error.Message); return null; }
        }

        internal static bool Enabled
        {
            get
            {
                if (configurationError != null && Volatile.Read(ref warningPublished) == 0) Fail(configurationError);
                return outputPath != null && Volatile.Read(ref disabled) == 0;
            }
        }

        internal struct Context
        {
            public string GameId, Mode, CommandId;
            public int PlayerId, MembershipVersion, Frame, Revision, Slot;
            public long SimulationEpoch, Sequence, OperationId;
        }

        private sealed class Record
        {
            public long Id, UtcTicks, MonotonicTicks, ClockFrequency, ElapsedTicks;
            public int ThreadId, StartedFrame;
            public string Utc => new DateTime(UtcTicks, DateTimeKind.Utc).ToString("O");
            public string Stage, Edge, Detail;
            public Context Context;
            public Dictionary<string, long> CounterDelta;
            public YC.Domain.State.EffectStepTiming.Sample[] EffectSteps;
            public int? OmittedEffectSteps;
            public YC.Domain.State.EffectStepTiming.MemorySample RuleMemory;
        }

        internal struct Span : IDisposable
        {
            internal string Stage, Detail;
            internal Context Context;
            internal long Id, Started;
            internal bool BeginRecorded;
            internal YC.Application.Sessions.ExecutionTimingCounters Counters;
            internal Dictionary<string, long> Before;
            public void Dispose()
            {
                if (Stage == null) return;
                long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - Started;
                if (!BeginRecorded && elapsed * 1000d / System.Diagnostics.Stopwatch.Frequency < LongStageMilliseconds) return;
                try
                {
                    Dictionary<string, long> delta = null;
                    if (Before != null)
                    {
                        delta = new Dictionary<string, long>(StringComparer.Ordinal);
                        foreach (var value in Counters.Snapshot())
                            if (value.Key != "clock.frequency" && Before.TryGetValue(value.Key, out var previous) && value.Value != previous)
                                delta.Add(value.Key, value.Value - previous);
                    }
                    var endContext = Context;
                    endContext.Frame = Context.Frame >= 0 && Thread.CurrentThread.ManagedThreadId == mainThreadId ? Time.frameCount : -1;
                    Enqueue(Stage, "end", endContext, Detail, Id, elapsed, delta, Context.Frame);
                }
                catch (Exception error) { Fail(error.Message); }
            }
        }

        internal static Span Begin(string stage, Context context, bool commandLevel = true,
            YC.Application.Sessions.ExecutionTimingCounters counters = null)
        {
            if (!Enabled) return default;
            try
            {
                var span = new Span { Stage = stage, Context = context, Id = Interlocked.Increment(ref nextId),
                    Started = System.Diagnostics.Stopwatch.GetTimestamp(), BeginRecorded = commandLevel, Counters = counters,
                    Before = commandLevel && counters?.Enabled == true ? counters.Snapshot() : null };
                if (commandLevel) Enqueue(stage, "begin", context, null, span.Id);
                return span;
            }
            catch (Exception error) { Fail(error.Message); return default; }
        }

        internal static void Event(string stage, Context context, string detail = null)
        {
            if (Enabled) Enqueue(stage, "event", context, detail, Interlocked.Increment(ref nextId));
        }

        internal static bool OwnerTimingEnabled
        {
            get
            {
                if (!Enabled) return false;
#if UNITY_ANDROID && YC_CROSSPLAY_TABLET
                return YC.PlayerJourney.TabletProbeLink.MeasureOwnerForNextGame;
#else
                return Array.IndexOf(Environment.GetCommandLineArgs(), "--yc-network-owner-timing") >= 0;
#endif
            }
        }

        internal static bool OwnerMemoryEnabled
        {
            get
            {
#if UNITY_ANDROID && YC_CROSSPLAY_TABLET
                return YC.PlayerJourney.TabletProbeLink.MeasureMemoryForNextGame;
#else
                return Array.IndexOf(Environment.GetCommandLineArgs(), "--yc-network-owner-memory") >= 0;
#endif
            }
        }

        internal sealed class EntranceTiming : IDisposable
        {
            private readonly Context context;
            private readonly YC.Domain.State.EffectStepTiming steps;
            private readonly long start;
            internal bool? Succeeded;

            internal EntranceTiming(string gameId, LaunchMode mode, int playerId, int revision)
            {
                context = new Context { GameId = gameId, Mode = mode.ToString(), PlayerId = playerId,
                    Revision = revision, Slot = -1, Frame = -1 };
                steps = new YC.Domain.State.EffectStepTiming();
                start = System.Diagnostics.Stopwatch.GetTimestamp();
            }

            public void Dispose()
            {
                long end = System.Diagnostics.Stopwatch.GetTimestamp();
                steps.Dispose();
                try
                {
                    string outcome = Succeeded.HasValue ? (Succeeded.Value ? "valid" : "invalid") : "exception";
                    Enqueue("simulation.start_entrance", "end", context,
                        "start=" + start + ";end=" + end + ";outcome=" + outcome,
                        Interlocked.Increment(ref nextId), end - start,
                        effectSteps: steps.ToArray(), omittedEffectSteps: steps.Omitted);
                }
                catch (Exception error) { Fail(error.Message); }
            }
        }

        internal static bool ObserveOwnerApply(DeterministicSimulationCoordinator.PerformanceReplaySample sample, int localPlayer)
        {
            if (sample.DiagnosticError != null || sample.Ordered == null || !Enabled) return false;
            var ordered = sample.Ordered;
            var context = new Context { GameId = ordered.GameId, SimulationEpoch = ordered.SimulationEpoch,
                MembershipVersion = ordered.MembershipVersion, Mode = sample.IsHost ? "Host" : "Client", PlayerId = localPlayer,
                CommandId = ordered.Command.CommandId, Sequence = ordered.GlobalCommandSequence, Frame = -1, Slot = -1 };
            var delta = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var pair in sample.After)
            {
                if (!pair.Key.EndsWith(".ticks", StringComparison.Ordinal) &&
                    !(pair.Key.EndsWith(".calls", StringComparison.Ordinal) &&
                      (pair.Key.StartsWith("executor.", StringComparison.Ordinal) ||
                       pair.Key.StartsWith("event_handler.", StringComparison.Ordinal) ||
                       pair.Key == "handler.clone.calls" || pair.Key == "kernel.reused_submitted_work.calls" ||
                       pair.Key == "recovery.capture.owned_work.calls"))) continue;
                sample.Before.TryGetValue(pair.Key, out long before);
                if (pair.Value > before) delta[pair.Key] = pair.Value - before;
            }
            Enqueue(sample.IsWindowRule ? "simulation.window_rule" : "simulation.owner_apply", "end", context, "start=" + sample.StartedTick + ";end=" + sample.EndedTick,
                Interlocked.Increment(ref nextId), sample.EndedTick - sample.StartedTick, delta,
                effectSteps: sample.EffectSteps, omittedEffectSteps: sample.OmittedEffectSteps, ruleMemory: sample.RuleMemory);
            if (sample.LocalRuleFaultCode != null)
                Event("simulation.rule_fault", context, sample.LocalRuleFaultCode + " · " + sample.LocalRuleFaultMessage);
            return true;
        }

        internal static void ObserveCompletion(Task task, Context context)
        {
            if (!Enabled) return;
            context.Frame = -1; // 后台完成不能读取 Unity Time；await 返回另记主线程帧。
            task.ContinueWith(completed => Event("save.background_task_completed", context, completed.Status.ToString()),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private static void Enqueue(string stage, string edge, Context context, string detail, long id,
            long elapsed = 0, Dictionary<string, long> delta = null, int startedFrame = -1,
            YC.Domain.State.EffectStepTiming.Sample[] effectSteps = null, int? omittedEffectSteps = null,
            YC.Domain.State.EffectStepTiming.MemorySample ruleMemory = null)
        {
            if (!Enabled) return;
            try
            {
                int threadId = Thread.CurrentThread.ManagedThreadId;
                if (threadId != mainThreadId) context.Frame = -1;
                Sink.Add(new Record { Id = id, Stage = stage, Edge = edge, Context = context,
                    UtcTicks = DateTime.UtcNow.Ticks, MonotonicTicks = System.Diagnostics.Stopwatch.GetTimestamp(),
                    ClockFrequency = System.Diagnostics.Stopwatch.Frequency, ElapsedTicks = elapsed,
                    ThreadId = threadId, StartedFrame = startedFrame, CounterDelta = delta,
                    EffectSteps = effectSteps, OmittedEffectSteps = omittedEffectSteps, RuleMemory = ruleMemory,
                    Detail = detail == null || detail.Length <= 512 ? detail : detail.Substring(0, 512) });
            }
            catch (Exception error) { Fail(error.Message); }
        }

        private static void Fail(string reason)
        {
            Interlocked.CompareExchange(ref failureReason, reason, null);
            Interlocked.Exchange(ref disabled, 1);
#if UNITY_EDITOR || DEVELOPMENT_BUILD || YC_EOS_ACCEPTANCE || YC_CROSSPLAY_TABLET || YC_CROSSPLAY_FIXTURE
            YC.PlayerJourney.NetworkProbeDiagnostics.PublishObservationState(false, FailureReason);
#endif
            if (Interlocked.Exchange(ref warningPublished, 1) == 0)
                Debug.LogWarning("[NetworkObservation] 分段观测已关闭，诊断输出失败：" + reason);
        }

        internal static void FlushPending()
        {
            if (ReplayRequested)
                foreach (var error in NetworkPerformanceReplayCapture.FlushPending(2000)) Debug.LogWarning("[PerformanceReplay] " + error);
            if (outputPath != null && !Sink.Idle.Wait(1000))
                Debug.LogWarning("[NetworkObservation] 退出时诊断队列尚未写完，末尾记录可能缺失。");
        }

        private static class Sink
        {
            private static readonly object gate = new object();
            private static readonly Queue<Record> pending = new Queue<Record>();
            internal static readonly ManualResetEventSlim Idle = new ManualResetEventSlim(true);
            private static bool running;
            internal static void Add(Record record)
            {
                lock (gate)
                {
                    if (pending.Count >= 4096) { Fail("诊断队列达到4096项，保留已有记录。"); return; }
                    pending.Enqueue(record);
                    if (running) return;
                    running = true; Idle.Reset();
                    Task.Run(Drain);
                }
            }
            private static void Drain()
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(outputPath));
                    using (var writer = new StreamWriter(new FileStream(outputPath, FileMode.Append, FileAccess.Write, FileShare.Read),
                        new System.Text.UTF8Encoding(false)))
                    {
                        while (true)
                        {
                            Record record;
                            lock (gate)
                            {
                                if (pending.Count == 0) break;
                                record = pending.Dequeue();
                            }
                            writer.WriteLine(JsonConvert.SerializeObject(record, new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore }));
                        }
                    }
                    lock (gate)
                    {
                        if (pending.Count != 0) { Task.Run(Drain); return; }
                        running = false; Idle.Set();
                    }
                }
                catch (Exception error)
                {
                    Fail(error.Message);
                    lock (gate) { pending.Clear(); running = false; Idle.Set(); }
                }
            }
        }
    }
}
