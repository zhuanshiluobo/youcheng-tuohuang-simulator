#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN || UNITY_ANDROID
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Epic.OnlineServices;
using Epic.OnlineServices.P2P;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace YC.Infrastructure.Multiplayer
{
    internal sealed partial class EosMirrorTransport
    {
        private readonly HashSet<ProductUserId> pendingMembers = new HashSet<ProductUserId>();
        // 房主收到本房间私有 Socket 的连接请求后立即接纳底层 P2P，让 ICE/TURN 建链与大厅成员通知并行。
        // 席位仍由 CheckSeat 严格要求大厅成员身份；超时仍未成为成员则关闭。
        private readonly Dictionary<ProductUserId, long> preAccepted = new Dictionary<ProductUserId, long>();
        internal const long PreAcceptTimeoutMs = SeatAdmissionTimeoutMs;
        private readonly Stopwatch roomClock = new Stopwatch();
        private long nextRosterRead, rosterDeadline, nextServerRosterRefresh;
        private int pendingRosterIntervalMs = 150;
        private const long ServerRosterRefreshIntervalMs = 1_500;
        private RelayControl activeRelayPolicy = RelayControl.AllowRelays;
        private bool relayUpgradeAttempted;
        private ulong requestNotification, establishedNotification, interruptedNotification, closedNotification;

        private void SubscribeConnections()
        {
            roomClock.Restart();
            pendingRosterIntervalMs = 150;
            relayUpgradeAttempted = false;
            var relay = new SetRelayControlOptions { RelayControl = ResolveDefaultRelayPolicy() };
#if UNITY_ANDROID && YC_CROSSPLAY_TABLET
            if (YC.PlayerJourney.TabletProbeLink.DirectOnlyForNextRoom) relay.RelayControl = RelayControl.NoRelays;
#elif DEVELOPMENT_BUILD || YC_EOS_ACCEPTANCE || YC_CROSSPLAY_FIXTURE
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "--yc-test-eos-direct") >= 0) relay.RelayControl = RelayControl.NoRelays;
#endif
            EosGuestSession.Require(p2p.SetRelayControl(ref relay), "设置 P2P 中继策略");
            activeRelayPolicy = relay.RelayControl;
            Debug.Log($"[EOS P2P] 房间={cookie} 中继策略={relay.RelayControl}");
            var local = lobby.Session.LocalUserId;
            var request = new AddNotifyPeerConnectionRequestOptions { LocalUserId = local, SocketId = socket };
            requestNotification = p2p.AddNotifyPeerConnectionRequest(ref request, lobby, OnConnectionRequest);
            var established = new AddNotifyPeerConnectionEstablishedOptions { LocalUserId = local, SocketId = socket };
            establishedNotification = p2p.AddNotifyPeerConnectionEstablished(ref established, lobby, OnEstablished);
            var interrupted = new AddNotifyPeerConnectionInterruptedOptions { LocalUserId = local, SocketId = socket };
            interruptedNotification = p2p.AddNotifyPeerConnectionInterrupted(ref interrupted, lobby, OnInterrupted);
            var closed = new AddNotifyPeerConnectionClosedOptions { LocalUserId = local, SocketId = socket };
            closedNotification = p2p.AddNotifyPeerConnectionClosed(ref closed, lobby, OnClosed);
            if (requestNotification == 0 || establishedNotification == 0 || interruptedNotification == 0 || closedNotification == 0)
                Debug.LogWarning($"[EOS P2P] 部分连接通知未订阅 房间={cookie} 请求={requestNotification != 0} 建链={establishedNotification != 0} 中断={interruptedNotification != 0} 关闭={closedNotification != 0}");
        }

        // EOS 通道默认强制中继：企业域对称 NAT 与鸿蒙容器网桥下 ICE 直连探测常白耗数秒甚至卡死。
        // PC↔PC 有 Steam 时优先走 Steam SDR；保留命令行/文件开关供直连对照测试。
        internal static RelayControl ResolveDefaultRelayPolicy()
        {
#if UNITY_ANDROID && YC_CROSSPLAY_TABLET
            return YC.PlayerJourney.TabletProbeLink.ForceRelayForNextRoom ? RelayControl.ForceRelays : RelayControl.AllowRelays;
#else
            bool allowDirect = Array.IndexOf(Environment.GetCommandLineArgs(), "--yc-eos-allow-direct") >= 0 ||
                File.Exists(Path.Combine(UnityEngine.Application.persistentDataPath, "eos-allow-direct.txt"));
            return allowDirect ? RelayControl.AllowRelays : RelayControl.ForceRelays;
#endif
        }

        private void UnsubscribeConnections()
        {
            if (lobby.Session.Platform != null)
            {
                if (requestNotification != 0) p2p.RemoveNotifyPeerConnectionRequest(requestNotification);
                if (establishedNotification != 0) p2p.RemoveNotifyPeerConnectionEstablished(establishedNotification);
                if (interruptedNotification != 0) p2p.RemoveNotifyPeerConnectionInterrupted(interruptedNotification);
                if (closedNotification != 0) p2p.RemoveNotifyPeerConnectionClosed(closedNotification);
            }
            requestNotification = establishedNotification = interruptedNotification = closedNotification = 0;
            pendingMembers.Clear();
            preAccepted.Clear();
            nextRosterRead = rosterDeadline = nextServerRosterRefresh = 0;
            pendingRosterIntervalMs = 150;
            relayUpgradeAttempted = false;
            roomClock.Reset();
        }

        private void TryUpgradeToForceRelays()
        {
            if (relayUpgradeAttempted || lobby == null || p2p == null || activeRelayPolicy != RelayControl.AllowRelays) return;
            relayUpgradeAttempted = true;
            var relay = new SetRelayControlOptions { RelayControl = RelayControl.ForceRelays };
            var result = p2p.SetRelayControl(ref relay);
            if (result == Result.Success)
            {
                activeRelayPolicy = RelayControl.ForceRelays;
                Debug.Log($"[EOS P2P] 直连探测超过 {RelayUpgradeDelayMs}ms 未建链，自动切换 ForceRelays 房间={cookie}");
                HandshakeProgress?.Invoke("直连探测较慢，正在切换 EOS 中继连接…");
                // SetRelayControl 只对新建 P2P 连接生效：关闭在途 ICE 会话并用新握手号重建未发布 Peer，避免撞上房主侧已退休的旧握手号。
                if (client != null && !client.Published && lobby.Owner != null)
                {
                    var stale = client;
                    peers.Remove(stale.User);
                    connections.Remove(stale.Id);
                    client = null;
                    var close = new CloseConnectionOptions { LocalUserId = lobby.Session.LocalUserId, RemoteUserId = lobby.Owner, SocketId = socket };
                    p2p.CloseConnection(ref close);
                    accepted.Remove(lobby.Owner);
                    RefreshMembers();
                    uint nextAttempt = NextAttempt(stale.Attempt);
                    client = AddPeer(lobby.Owner, nextAttempt);
                    client.SendHello();
                    Debug.Log($"[EOS KCP] 切换中继后使用新握手号重建握手 旧={stale.Attempt:x8} 新={nextAttempt:x8}");
                }
                else
                {
                    client?.ReplayOpeningHelloForRelay();
                }
            }
            else
            {
                Debug.LogWarning($"[EOS P2P] 自动切换 ForceRelays 失败 房间={cookie} EOS={result}");
            }
        }

        private string ConnectionLabel(ProductUserId remote)
        {
            static string ShortId(ProductUserId id)
            {
                var value = id.ToString();
                return value.Substring(Math.Max(0, value.Length - 8));
            }
            return $"房间={cookie} {ShortId(lobby.Session.LocalUserId)}→{ShortId(remote)}";
        }

        private void OnConnectionRequest(ref OnIncomingConnectionRequestInfo info)
        {
            if (lobby == null || !ReferenceEquals(info.ClientData, lobby)) return;
            var remote = info.RemoteUserId;
            if (remote == null || remote == lobby.Session.LocalUserId || (!server && remote != lobby.Owner)) return;
            Debug.Log($"[EOS P2P] 收到连接请求 {ConnectionLabel(remote)} 房间耗时={roomClock.ElapsedMilliseconds}ms");
            if (lobby.Members.Contains(remote))
            {
                // 对端重新请求时，即便曾被接纳也要重新答复。
                accepted.Remove(remote);
                RefreshMembers();
                return;
            }
            QueueMemberCheck(remote);
            if (server) PreAccept(remote);
            CheckPendingMembers();
        }

        // 请求已经房间私有 SocketId（房间号 SHA256 派生）隔离，底层先建链不会绕过席位校验。
        private void PreAccept(ProductUserId remote, long deadline = 0)
        {
            if (lobby == null || remote == null || accepted.Contains(remote) || accepted.Count >= EosLobby.AdmissionCapacity) return;
            var options = new AcceptConnectionOptions { LocalUserId = lobby.Session.LocalUserId, RemoteUserId = remote, SocketId = socket };
            var result = p2p.AcceptConnection(ref options);
            if (result != Result.Success)
            {
                Debug.LogWarning($"[EOS P2P] 预接纳连接失败 {ConnectionLabel(remote)} EOS={result}");
                return;
            }
            accepted.Add(remote);
            preAccepted[remote] = deadline > 0 ? deadline : roomClock.ElapsedMilliseconds + PreAcceptTimeoutMs;
            Debug.Log($"[EOS P2P] 已预接纳连接，等待大厅成员确认 {ConnectionLabel(remote)} 房间耗时={roomClock.ElapsedMilliseconds}ms");
        }

        private bool IsPreAccepted(ProductUserId user) =>
            preAccepted.TryGetValue(user, out long deadline) && roomClock.ElapsedMilliseconds < deadline;

        private void ExpirePreAccepted()
        {
            if (preAccepted.Count == 0 || lobby == null) return;
            long now = roomClock.ElapsedMilliseconds;
            List<ProductUserId> expired = null;
            foreach (var pair in preAccepted)
                if (lobby.Members.Contains(pair.Key) || now >= pair.Value) (expired ??= new List<ProductUserId>()).Add(pair.Key);
            if (expired == null) return;
            foreach (var user in expired)
            {
                preAccepted.Remove(user);
                if (lobby.Members.Contains(user)) continue;
                Debug.LogWarning($"[EOS P2P] 预接纳连接超时仍未成为大厅成员，已关闭 {ConnectionLabel(user)}");
                accepted.Remove(user);
                if (peers.TryGetValue(user, out var peer)) peer.Disconnect();
                if (lobby == null) return;
                var close = new CloseConnectionOptions { LocalUserId = lobby.Session.LocalUserId, RemoteUserId = user, SocketId = socket };
                p2p.CloseConnection(ref close);
            }
        }

        private void QueueMemberCheck(ProductUserId remote)
        {
            if (lobby.Members.Contains(remote) || pendingMembers.Contains(remote) ||
                pendingMembers.Count >= EosLobby.AdmissionCapacity) return;
            pendingMembers.Add(remote);
            pendingRosterIntervalMs = 150;
            nextRosterRead = 0;
            rosterDeadline = roomClock.ElapsedMilliseconds + ConnectionTimeoutMs;
        }

        private void CheckPendingMembers()
        {
            long now = roomClock.ElapsedMilliseconds;
            if (pendingMembers.Count != 0 && now >= rosterDeadline) pendingMembers.Clear();
            bool hasRequest = pendingMembers.Count != 0;
            if (!hasRequest) pendingRosterIntervalMs = 150;
            if (!hasRequest && (!server || requestNotification != 0)) return;
            if (now < nextRosterRead) return;
            // 没有请求回调的平台仍可通过成员通知和定期补读接纳后来加入的玩家；新成员首包到达时快退避补读。
            nextRosterRead = now + (hasRequest ? pendingRosterIntervalMs : 5000);
            if (hasRequest && pendingRosterIntervalMs < 1000)
                pendingRosterIntervalMs = Math.Min(1000, pendingRosterIntervalMs * 2);
            lobby.TryReadRoster();
            if (hasRequest && now >= nextServerRosterRefresh)
            {
                bool stillMissing = false;
                foreach (var pending in pendingMembers)
                {
                    if (!lobby.Members.Contains(pending)) { stillMissing = true; break; }
                }
                if (stillMissing)
                {
                    nextServerRosterRefresh = now + ServerRosterRefreshIntervalMs;
                    lobby.TryRefreshRosterFromServer();
                }
            }
        }

        private void OnEstablished(ref OnPeerConnectionEstablishedInfo info)
        {
            if (lobby == null || !ReferenceEquals(info.ClientData, lobby)) return;
            if (peers.TryGetValue(info.RemoteUserId, out var peer))
            {
                peer.ConnectionEstablished();
                if (!server && !peer.Published)
                    HandshakeProgress?.Invoke(info.NetworkType == NetworkConnectionType.RelayedConnection
                        ? "已通过 EOS 中继建链，正在握手…" : "已建立直连通道，正在握手…");
            }
            Debug.Log($"[EOS P2P] 已建链 {ConnectionLabel(info.RemoteUserId)} 线路={info.NetworkType} 事件={info.ConnectionType} 房间耗时={roomClock.ElapsedMilliseconds}ms");
#if DEVELOPMENT_BUILD || YC_EOS_ACCEPTANCE || YC_CROSSPLAY_TABLET
            var query = new GetRelayControlOptions();
            var result = p2p.GetRelayControl(ref query, out var policy);
            Debug.Log($"[EOS P2P] 建链核对 {ConnectionLabel(info.RemoteUserId)} 线路={info.NetworkType} 策略读回={policy} 结果={result} 单调时钟={Stopwatch.GetTimestamp()} 频率={Stopwatch.Frequency}");
#endif
        }

        private void OnInterrupted(ref OnPeerConnectionInterruptedInfo info)
        {
            if (lobby == null || !ReferenceEquals(info.ClientData, lobby)) return;
            var remote = info.RemoteUserId;
            Debug.LogWarning($"[EOS P2P] 线路中断，等待恢复 {ConnectionLabel(remote)} 房间耗时={roomClock.ElapsedMilliseconds}ms");
            if (remote != null && peers.TryGetValue(remote, out var peer)) peer.WaitForRecoveryAfterInterrupted();
        }

        private void OnClosed(ref OnRemoteConnectionClosedInfo info)
        {
            if (lobby == null || !ReferenceEquals(info.ClientData, lobby)) return;
            var remote = info.RemoteUserId;
            Debug.LogWarning($"[EOS P2P] 线路已关闭 {ConnectionLabel(remote)} 原因={info.Reason} 房间耗时={roomClock.ElapsedMilliseconds}ms");
            if (remote != null && peers.TryGetValue(remote, out var peer))
            {
                peer.WaitForRecoveryAfterClose();
                peer.PromoteNextSendReliable();
            }
            // SendPacket 禁用了自动接纳：底层连接关闭后必须重新 AcceptConnection，宽限期内才能真正自愈。
            if (remote == null || lobby == null || !accepted.Contains(remote)) return;
            if (lobby.Members.Contains(remote))
            {
                accepted.Remove(remote);
                RefreshMembers();
            }
            else if (server && IsPreAccepted(remote))
            {
                accepted.Remove(remote);
                PreAccept(remote, preAccepted[remote]);
            }
        }
    }
}
#endif
