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
        private readonly Stopwatch roomClock = new Stopwatch();
        private long nextRosterRead, rosterDeadline;
        private ulong requestNotification, establishedNotification, interruptedNotification, closedNotification;

        private void SubscribeConnections()
        {
            roomClock.Restart();
            var forceRelay = Array.IndexOf(Environment.GetCommandLineArgs(), "--yc-eos-force-relay") >= 0 ||
                File.Exists(Path.Combine(UnityEngine.Application.persistentDataPath, "eos-force-relay.txt"));
#if UNITY_ANDROID && YC_CROSSPLAY_TABLET
            forceRelay |= YC.PlayerJourney.TabletProbeLink.ForceRelayForNextRoom;
#endif
            var relay = new SetRelayControlOptions { RelayControl = forceRelay ? RelayControl.ForceRelays : RelayControl.AllowRelays };
#if UNITY_ANDROID && YC_CROSSPLAY_TABLET
            if (YC.PlayerJourney.TabletProbeLink.DirectOnlyForNextRoom) relay.RelayControl = RelayControl.NoRelays;
#elif DEVELOPMENT_BUILD || YC_EOS_ACCEPTANCE || YC_CROSSPLAY_FIXTURE
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "--yc-test-eos-direct") >= 0) relay.RelayControl = RelayControl.NoRelays;
#endif
            EosGuestSession.Require(p2p.SetRelayControl(ref relay), "设置 P2P 中继策略");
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
            nextRosterRead = rosterDeadline = 0;
            roomClock.Reset();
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
            CheckPendingMembers();
        }

        private void QueueMemberCheck(ProductUserId remote)
        {
            if (lobby.Members.Contains(remote) || pendingMembers.Contains(remote) ||
                pendingMembers.Count >= EosLobby.AdmissionCapacity) return;
            pendingMembers.Add(remote);
            rosterDeadline = roomClock.ElapsedMilliseconds + ConnectionTimeoutMs;
        }

        private void CheckPendingMembers()
        {
            long now = roomClock.ElapsedMilliseconds;
            if (pendingMembers.Count != 0 && now >= rosterDeadline) pendingMembers.Clear();
            bool hasRequest = pendingMembers.Count != 0;
            if (!hasRequest && (!server || requestNotification != 0)) return;
            if (now < nextRosterRead) return;
            // 没有请求回调的平台仍可通过成员通知和定期补读接纳后来加入的玩家。
            nextRosterRead = now + (hasRequest ? 1000 : 5000);
            lobby.TryReadRoster();
        }

        private void OnEstablished(ref OnPeerConnectionEstablishedInfo info)
        {
            if (lobby == null || !ReferenceEquals(info.ClientData, lobby)) return;
            if (peers.TryGetValue(info.RemoteUserId, out var peer)) peer.ConnectionEstablished();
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
            Debug.LogWarning($"[EOS P2P] 线路中断，等待恢复 {ConnectionLabel(info.RemoteUserId)} 房间耗时={roomClock.ElapsedMilliseconds}ms");
        }

        private void OnClosed(ref OnRemoteConnectionClosedInfo info)
        {
            if (lobby == null || !ReferenceEquals(info.ClientData, lobby)) return;
            Debug.LogWarning($"[EOS P2P] 线路已关闭 {ConnectionLabel(info.RemoteUserId)} 原因={info.Reason} 房间耗时={roomClock.ElapsedMilliseconds}ms");
            if (peers.TryGetValue(info.RemoteUserId, out var peer)) peer.WaitForRecoveryAfterClose();
        }
    }
}
#endif
