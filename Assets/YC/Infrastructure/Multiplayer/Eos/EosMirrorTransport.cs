#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN || UNITY_ANDROID
using System;
using System.Collections.Generic;
using System.Linq;
using Epic.OnlineServices;
using Epic.OnlineServices.P2P;
using kcp2k;
using Mirror;
using UnityEngine;

namespace YC.Infrastructure.Multiplayer
{
    // EOS 提供已认证的 PUID、NAT 穿透和中继。复用 Mirror 自带 KCP 的握手、分片、限流和超时。
    internal sealed partial class EosMirrorTransport : Transport
    {
        // 仅在 Steam 大厅已证实对方支持双通道时使用。普通 EOS 客户端仍发送原单字节请求。
        private const byte SteamFallbackRequest = 0xC7;
        internal ulong LocalFallbackSteamAccount;
        internal ulong FallbackAccount(ProductUserId user) => peers.TryGetValue(user, out var peer) ? peer.SteamClaim : 0;
        private const int Mtu = 1150;
        private const int SendWindow = 256;
        private const byte Channel = 18;
        internal const int ConnectionTimeoutMs = 45_000;
        internal const int LobbyOpenTimeoutMs = 20_000;
        internal const int SeatAdmissionTimeoutMs = 35_000;
        internal const long RelayUpgradeDelayMs = 6_000;
        internal const long QuietPeerWarningIntervalMs = 15_000;
        internal const long InterruptedGraceMs = 20_000;
        internal const long ClosedRecoveryGraceMs = 12_000;
        internal const long ReconnectReplaceQuietMs = 3_000;
        private readonly KcpConfig config = new KcpConfig(Mtu: Mtu, ReceiveWindowSize: 256, SendWindowSize: SendWindow,
            FastResend: 2, Timeout: ConnectionTimeoutMs, MaxRetransmits: 32);
        private readonly Dictionary<ProductUserId, Peer> peers = new Dictionary<ProductUserId, Peer>();
        private readonly Dictionary<int, Peer> connections = new Dictionary<int, Peer>();
        private readonly List<Peer> ticking = new List<Peer>();
        private readonly byte[] buffer = new byte[P2PInterface.MAX_PACKET_SIZE];
        private readonly HashSet<ProductUserId> accepted = new HashSet<ProductUserId>();
        private readonly HashSet<(ProductUserId, uint)> retiredAttempts = new HashSet<(ProductUserId, uint)>();
        private EosLobby lobby;
        private P2PInterface p2p;
        private SocketId socket;
        private uint cookie;
        private Peer client;
        private int sequence;
        private bool server;
        private float nextAcceptRetry = float.PositiveInfinity;
        internal Func<ProductUserId, EosSeatSignal> CheckSeat;
        internal event Action<EosSeatSignal> SeatRejected;
        internal event Action<string> HandshakeProgress;

        internal void Configure(EosLobby value)
        {
            Shutdown();
            lobby = value;
            p2p = lobby.Session.Platform.GetP2PInterface();
            // 一局使用唯一 Socket，防止上一间房的排队包进入新房间。
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                var digest = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(lobby.Id));
                socket = new SocketId { SocketName = "NMC" + BitConverter.ToString(digest, 0, 12).Replace("-", "") };
                cookie = BitConverter.ToUInt32(digest, 0) | 1u;
            }
            SubscribeConnections();
            lobby.Changed += RefreshMembers;
            enabled = true;
        }

        private void RefreshMembers()
        {
            if (lobby == null) return;
            nextAcceptRetry = float.PositiveInfinity;
            foreach (var user in lobby.Members)
            {
                if (user == null || user == lobby.Session.LocalUserId || (!server && user != lobby.Owner) || accepted.Contains(user)) continue;
                var options = new AcceptConnectionOptions { LocalUserId = lobby.Session.LocalUserId, RemoteUserId = user, SocketId = socket };
                var result = p2p.AcceptConnection(ref options);
                if (result == Result.Success) accepted.Add(user);
                else
                {
                    Debug.LogWarning($"[EOS P2P] 接纳连接失败 {ConnectionLabel(user)} EOS={result}");
                    nextAcceptRetry = Time.unscaledTime + 1f;
                }
            }
            foreach (var user in accepted.Where(user => !lobby.Members.Contains(user) && !IsPreAccepted(user)).ToArray())
            {
                accepted.Remove(user);
                preAccepted.Remove(user);
                if (peers.TryGetValue(user, out var peer)) peer.Disconnect();
                if (lobby == null) return;
                var close = new CloseConnectionOptions { LocalUserId = lobby.Session.LocalUserId, RemoteUserId = user, SocketId = socket };
                p2p.CloseConnection(ref close);
            }
            pendingMembers.ExceptWith(lobby.Members);
        }

        private sealed class Peer : KcpServerConnection
        {
            internal readonly int Id;
            internal readonly ProductUserId User;
            internal readonly uint Attempt;
            internal bool Ready;
            internal bool Published;
            internal readonly EosSeatAdmission Admission = new EosSeatAdmission();
            internal bool LocalSeatReceived;
            internal bool Legacy;
            internal bool SentLegacySnapshot;
            // 旧客户端在大厅成员通知到达前先发来的 Mirror 可靠消息；入座后按原序交付。
            private List<byte[]> legacyBacklog;
            internal bool QueueLegacy(ArraySegment<byte> bytes)
            {
                legacyBacklog ??= new List<byte[]>();
                if (legacyBacklog.Count >= 32) return false;
                var copy = new byte[bytes.Count];
                Buffer.BlockCopy(bytes.Array, bytes.Offset, copy, 0, bytes.Count);
                legacyBacklog.Add(copy);
                return true;
            }
            internal List<byte[]> TakeLegacyBacklog()
            {
                var backlog = legacyBacklog;
                legacyBacklog = null;
                return backlog;
            }
            private readonly EosMirrorTransport link;
            private readonly string logContext;
            private readonly System.Diagnostics.Stopwatch elapsed = System.Diagnostics.Stopwatch.StartNew();
            private bool traceHandshake = true;
            private uint? helloSequence;
            private int helloSends;
            private bool receivedPacket;
            private long lastReceiveMs;
            private long nextQuietWarningMs = QuietPeerWarningIntervalMs;
            private long closedDeadline = long.MaxValue;
            private long interruptedDeadline = long.MaxValue;
            private readonly RetryDelivery retryDelivery;
            private byte[] lastHelloPacket;
            private bool p2pEstablished;
            private bool promoteNextSendReliable;
            private int reliableRetries;
            internal bool AdmissionExpired => elapsed.ElapsedMilliseconds >= ConnectionTimeoutMs;
            internal bool ClosedWithoutRecovery => elapsed.ElapsedMilliseconds >= closedDeadline || elapsed.ElapsedMilliseconds >= interruptedDeadline;
            internal long ElapsedMs => elapsed.ElapsedMilliseconds;
            internal long SilentMs => elapsed.ElapsedMilliseconds - lastReceiveMs;
            internal bool HasReceivedPacket => receivedPacket;
            internal bool P2pEstablished => p2pEstablished;
            internal ulong SteamClaim;

            internal void Signal(EosSeatSignal signal) =>
                SendData(new ArraySegment<byte>(new[] { (byte)signal }), KcpChannel.Reliable);

            internal Peer(EosMirrorTransport link, ProductUserId user, int id, uint attempt) : base(
                _ => { }, (bytes, channel) => link.Deliver(id, bytes, channel), () => link.Disconnected(user, id),
                (code, message) => Debug.LogWarning($"[EOS KCP] {link.ConnectionLabel(user)} {code} {message}"),
                null, link.config, attempt, null)
            {
                this.link = link;
                bool disableRetryDelivery = Array.IndexOf(Environment.GetCommandLineArgs(), "--yc-eos-no-retry-delivery") >= 0;
                if (!disableRetryDelivery) retryDelivery = new RetryDelivery();
                User = user;
                Id = id;
                Attempt = attempt;
                logContext = $"{link.ConnectionLabel(user)} 连接={attempt:x8}";
            }

            internal void Receive(ArraySegment<byte> packet)
            {
                // Pump 已核对房间、用户和本次 KCP 握手号。给关闭回调前在途的数据留足三个心跳。
                if (closedDeadline != long.MaxValue) WaitForRecoveryAfterClose();
                interruptedDeadline = long.MaxValue;
                long now = elapsed.ElapsedMilliseconds;
                lastReceiveMs = now;
                nextQuietWarningMs = now + QuietPeerWarningIntervalMs;
                if (!receivedPacket)
                {
                    receivedPacket = true;
                    Debug.Log($"[EOS KCP] 首次收到对端数据 {logContext} 耗时={now}ms");
                }
                RawInput(packet);
            }

            internal void CheckQuietLink()
            {
                if (!Published) return;
                long now = elapsed.ElapsedMilliseconds;
                if (now < nextQuietWarningMs) return;
                long silentSec = Math.Max(1, (now - lastReceiveMs) / 1000);
                nextQuietWarningMs = now + QuietPeerWarningIntervalMs;
                Debug.LogWarning($"[EOS KCP] 弱网预警：已连续 {silentSec}s 未收到对端数据 {logContext}");
            }

            internal void WaitForRecoveryAfterClose()
            {
                if (!Published) return;
                long grace = Math.Max(ClosedRecoveryGraceMs, 3L * KcpPeer.PING_INTERVAL);
                closedDeadline = elapsed.ElapsedMilliseconds + grace;
            }

            internal void PromoteNextSendReliable()
            {
                if (Published) promoteNextSendReliable = true;
            }

            internal void WaitForRecoveryAfterInterrupted()
            {
                if (!Published) return;
                long target = elapsed.ElapsedMilliseconds + InterruptedGraceMs;
                if (target < interruptedDeadline) interruptedDeadline = target;
            }

            internal void ConnectionEstablished()
            {
                closedDeadline = long.MaxValue;
                interruptedDeadline = long.MaxValue;
                p2pEstablished = true;
                // EOS 打洞/中继刚建链时，KCP RTO 可能已被退避到 2~4s；尚未入座发布前（含房主回发的 Hello）立即用可靠投递补发。
                // 房主侧 OnAuthenticated 先置 Ready 再发 Hello，故这里必须以 Published 而非 Ready 判断。
                if (!Published && lastHelloPacket != null)
                {
                    var result = link.SendDatagram(User, new ArraySegment<byte>(lastHelloPacket), true);
                    Debug.Log($"[EOS KCP] 链路就绪立即补发握手 {logContext} 耗时={elapsed.ElapsedMilliseconds}ms EOS={result}");
                }
            }

            internal void ReplayOpeningHelloForRelay()
            {
                if (Published || lastHelloPacket == null) return;
                var result = link.SendDatagram(User, new ArraySegment<byte>(lastHelloPacket), true);
                Debug.Log($"[EOS KCP] 切换中继后立即补发握手 {logContext} 耗时={elapsed.ElapsedMilliseconds}ms EOS={result}");
            }

            protected override void RawSend(ArraySegment<byte> data)
            {
                // 入座发布前只有 KCP 握手与 1~9B 席位信号等少量小包，全程交给 EOS 可靠投递，避免建链切换瞬间丢包后等 KCP 退避。
                bool observed = retryDelivery != null && retryDelivery.Observe(data);
                bool promoted = promoteNextSendReliable;
                promoteNextSendReliable = false;
                bool retry = observed || promoted || !Published;
                var result = link.SendDatagram(User, data, retry);
                if (observed && (++reliableRetries & (reliableRetries - 1)) == 0)
                    Debug.Log($"[EOS KCP] 重传数据报提交可靠投递 {logContext} 次数={reliableRetries} 字节={data.Count} EOS={result}");
                if (!traceHandshake || !TryFindHello(data, helloSequence, out var sequence)) return;
                lastHelloPacket = new byte[data.Count];
                Buffer.BlockCopy(data.Array, data.Offset, lastHelloPacket, 0, data.Count);
                helloSequence = sequence;
                ++helloSends;
                var action = helloSends == 1 ? "首次发送握手" : $"握手重发 #{helloSends - 1}";
                Debug.Log($"[EOS KCP] {action} {logContext} 序号={sequence} 耗时={elapsed.ElapsedMilliseconds}ms EOS={result}");
            }

            public override void TickOutgoing()
            {
                base.TickOutgoing();
                if (traceHandshake && Ready && helloSends > 0 && SendBufferCount == 0 && SendQueueCount == 0)
                    traceHandshake = false;
            }

            protected override void OnAuthenticated()
            {
                Ready = true;
                Debug.Log($"[EOS KCP] 已收到对端握手 {logContext} 耗时={elapsed.ElapsedMilliseconds}ms");
                if (link.server)
                {
                    SendHello();
                }
                else if (link.lobby.UsesSeatAdmission)
                {
                    link.HandshakeProgress?.Invoke("已建立连接，正在等待房主确认席位…");
                    if (link.LocalFallbackSteamAccount == 0) Signal(EosSeatSignal.Request);
                    else
                    {
                        var request = new byte[9];
                        request[0] = SteamFallbackRequest;
                        BitConverter.GetBytes(link.LocalFallbackSteamAccount).CopyTo(request, 1);
                        SendData(new ArraySegment<byte>(request), KcpChannel.Reliable);
                    }
                }
                else { Published = true; link.OnClientConnected?.Invoke(); }
            }
        }

        // 一个可靠数据报可合并 ACK、Hello 和普通数据段；只统计实际发送的同一条 Hello。
        internal static bool TryFindHello(ArraySegment<byte> packet, uint? expectedSequence, out uint sequence)
        {
            sequence = 0;
            var buffer = packet.Array;
            if (packet.Count < KcpPeer.METADATA_SIZE + Kcp.OVERHEAD || buffer[packet.Offset] != (byte)KcpChannel.Reliable)
                return false;
            int end = packet.Offset + packet.Count;
            for (int offset = packet.Offset + KcpPeer.METADATA_SIZE; offset <= end - Kcp.OVERHEAD;)
            {
                int payload = offset + Kcp.OVERHEAD;
                kcp2k.Utils.Decode32U(buffer, payload - sizeof(uint), out uint size);
                if (size > end - payload) return false;
                kcp2k.Utils.Decode32U(buffer, offset, out var conversation);
                if (conversation != 0) return false;
                if (buffer[offset + 4] == Kcp.CMD_PUSH && buffer[offset + 5] == 0 && size == 1 &&
                    buffer[payload] == (byte)KcpHeaderReliable.Hello)
                {
                    kcp2k.Utils.Decode32U(buffer, offset + 12, out sequence);
                    if (!expectedSequence.HasValue || sequence == expectedSequence.Value) return true;
                }
                offset = payload + (int)size;
            }
            return false;
        }

        internal static uint ReadAttempt(ArraySegment<byte> packet)
        {
            if (packet.Count <= KcpPeer.METADATA_SIZE) return 0;
            kcp2k.Utils.Decode32U(packet.Array, packet.Offset + 1, out var attempt);
            return attempt;
        }

        internal static bool TryReadOpeningAttempt(ArraySegment<byte> packet, out uint attempt)
        {
            attempt = ReadAttempt(packet);
            return attempt != 0 && TryFindHello(packet, 0, out _);
        }

        // 仅供对照实验。每个 KCP PUSH 首次重传时把原数据报交给 EOS 可靠投递一次。
        // 不复制载荷或生成新命令；KCP 继续负责同一连接内的序号、去重、排序和流控。
        internal sealed class RetryDelivery
        {
            private readonly uint[] sequences = new uint[SendWindow];
            private readonly byte[] transmissions = new byte[SendWindow];

            internal bool Observe(ArraySegment<byte> data)
            {
                if (data.Count < KcpPeer.METADATA_SIZE + Kcp.OVERHEAD || data.Array[data.Offset] != (byte)KcpChannel.Reliable)
                    return false;
                bool retry = false;
                int end = data.Offset + data.Count;
                for (int header = data.Offset + KcpPeer.METADATA_SIZE; header <= end - Kcp.OVERHEAD;)
                {
                    kcp2k.Utils.Decode32U(data.Array, header + 20, out uint size);
                    int payload = header + Kcp.OVERHEAD;
                    if (size > end - payload) return false;
                    if (data.Array[header + 4] == Kcp.CMD_PUSH)
                    {
                        kcp2k.Utils.Decode32U(data.Array, header + 12, out uint sn);
                        int index = (int)(sn % SendWindow);
                        if (transmissions[index] == 0 || sequences[index] != sn)
                        {
                            sequences[index] = sn;
                            transmissions[index] = 1;
                        }
                        else if (transmissions[index] == 1)
                        {
                            transmissions[index] = 2;
                            retry = true;
                        }
                    }
                    header = payload + (int)size;
                }
                return retry;
            }
        }

        private Result SendDatagram(ProductUserId remote, ArraySegment<byte> bytes, bool retry)
        {
            if (lobby == null) return Result.InvalidState;
            var send = new SendPacketOptions { LocalUserId = lobby.Session.LocalUserId, RemoteUserId = remote,
                SocketId = socket, Data = bytes, Channel = Channel,
                Reliability = retry ? PacketReliability.ReliableUnordered : PacketReliability.UnreliableUnordered,
                AllowDelayedDelivery = true, DisableAutoAcceptConnection = true };
            // KCP 会重传拥塞时被丢弃的可靠帧。
            return p2p.SendPacket(ref send);
        }

        private void Deliver(int id, ArraySegment<byte> bytes, KcpChannel channel)
        {
            if (!connections.TryGetValue(id, out var peer)) return;
            if (server && !peer.Published && peer.Admission.Connecting && channel == KcpChannel.Reliable &&
                bytes.Count == 9 && bytes.Array[bytes.Offset] == SteamFallbackRequest)
            {
                peer.SteamClaim = BitConverter.ToUInt64(bytes.Array, bytes.Offset + 1);
                peer.Admission.Request();
                return;
            }
            // Mirror 批次至少含 8 字节时间戳，单字节可靠消息只用于进房确认。
            if (lobby.UsesSeatAdmission && channel == KcpChannel.Reliable && bytes.Count == 1)
            {
                var signal = (EosSeatSignal)bytes.Array[bytes.Offset];
                if (server)
                {
                    if (signal == EosSeatSignal.Request) peer.Admission.Request();
                    else if (signal == EosSeatSignal.Claim) peer.Admission.Claim();
                    else if (signal == EosSeatSignal.Received) peer.Admission.Confirm();
                }
                else if (!peer.Published)
                {
                    if (signal == EosSeatSignal.Offer) { peer.Signal(EosSeatSignal.Claim); return; }
                    if (signal == EosSeatSignal.Granted) { peer.Published = true; OnClientConnected?.Invoke(); }
                    else SeatRejected?.Invoke(signal);
                }
                return;
            }
            if (server && !peer.Published)
            {
                // R968 客户端收到房主 Hello 后才发送 Mirror 的 Ready；单向 Hello 不能占席。
                if (channel != KcpChannel.Reliable) return;
                if (peer.Admission.Connecting)
                {
                    peer.Legacy = true;
                    peer.Admission.LegacyReady();
                }
                else if (!peer.Legacy || !peer.Admission.Pending) return;
                if (!Admit(peer))
                {
                    // 预接纳后大厅成员通知可能晚到：待定时暂存消息，入座后按序交付；明确拒绝才断开。
                    if (!peer.Admission.Pending || !peer.QueueLegacy(bytes)) peer.Disconnect();
                    return;
                }
            }
            if (!peer.Published) return;
            var mirrorChannel = channel == KcpChannel.Reliable ? Channels.Reliable : Channels.Unreliable;
            if (server) OnServerDataReceived?.Invoke(id, bytes, mirrorChannel);
            else OnClientDataReceived?.Invoke(bytes, mirrorChannel);
        }

        private bool Admit(Peer peer)
        {
            var decision = peer.Admission.Decide(CheckSeat?.Invoke(peer.User) ?? EosSeatSignal.Wait);
            if (decision == EosSeatSignal.Wait) return false;
            if (!peer.Legacy) peer.Signal(decision);
            if (decision != EosSeatSignal.Granted) return false;
            peer.Published = true;
            OnServerConnectedWithAddress?.Invoke(peer.Id, peer.User.ToString());
            var backlog = peer.TakeLegacyBacklog();
            if (backlog != null)
                foreach (var message in backlog)
                {
                    if (!connections.ContainsKey(peer.Id)) break;
                    OnServerDataReceived?.Invoke(peer.Id, new ArraySegment<byte>(message), Channels.Reliable);
                }
            return true;
        }

        internal bool HasConfirmedSeat(int connectionId) => connectionId == 0 ||
            (connections.TryGetValue(connectionId, out var peer) && peer.Admission.Confirmed);

        internal void ConfirmLocalSeat()
        {
            if (lobby?.UsesSeatAdmission != true || client == null || !client.Published || client.LocalSeatReceived) return;
            client.LocalSeatReceived = true;
            client.Signal(EosSeatSignal.Received);
        }

        private void Disconnected(ProductUserId user, int id)
        {
            if (!peers.TryGetValue(user, out var peer) || peer.Id != id) return;
            peers.Remove(user);
            connections.Remove(id);
            if (server)
            {
                retiredAttempts.Add((user, peer.Attempt));
                if (peer.Published) OnServerDisconnected?.Invoke(id);
            }
            else
            {
                client = null;
                if (lobby != null && p2p != null && lobby.Owner != null && accepted.Remove(lobby.Owner))
                {
                    var close = new CloseConnectionOptions { LocalUserId = lobby.Session.LocalUserId, RemoteUserId = lobby.Owner, SocketId = socket };
                    if (lobby.Session.Platform != null) p2p.CloseConnection(ref close);
                }
                relayUpgradeAttempted = false;
                OnClientDisconnected?.Invoke();
            }
        }

        private Peer AddPeer(ProductUserId user, uint attempt)
        {
            var peer = new Peer(this, user, ++sequence, attempt);
            peers.Add(user, peer);
            connections.Add(peer.Id, peer);
            return peer;
        }

        private void Pump()
        {
            if (lobby == null) return;
            CheckPendingMembers();
            if (lobby == null) return;
            ExpirePreAccepted();
            if (lobby == null) return;
            if (Time.unscaledTime >= nextAcceptRetry) RefreshMembers();
            if (lobby == null) return;
            var receive = new ReceivePacketOptions { LocalUserId = lobby.Session.LocalUserId, MaxDataSizeBytes = (uint)buffer.Length, RequestedChannel = Channel };
            var packet = new ArraySegment<byte>(buffer);
            var sourceSocket = SocketId.Empty;
            for (int i = 0; i < 1024 && lobby != null; ++i)
            {
                ProductUserId sender = null;
                if (p2p.ReceivePacket(ref receive, ref sender, ref sourceSocket, out _, packet, out var size) != Result.Success) break;
                if (sourceSocket.SocketName != socket.SocketName || sender == null) continue;
                var data = new ArraySegment<byte>(buffer, 0, (int)size);
                if (!peers.TryGetValue(sender, out var peer))
                {
                    // KCP 退出时连发五个断开包，只有本房间的新 Hello 可以创建连接。
                    if (!server || !TryReadOpeningAttempt(data, out var attempt) || retiredAttempts.Contains((sender, attempt))) continue;
                    if (!accepted.Contains(sender))
                    {
                        QueueMemberCheck(sender);
                        CheckPendingMembers();
                        if (!accepted.Contains(sender)) PreAccept(sender);
                        if (!accepted.Contains(sender)) continue;
                    }
                    peer = AddPeer(sender, attempt);
                }
                else if (ReadAttempt(data) != peer.Attempt)
                {
                    // 客户端先检测断线并带着新握手号重连时，若房主侧旧连接尚未超时但已静默，立即清理旧连接以接纳重连。
                    if (!server || !TryReadOpeningAttempt(data, out var nextAttempt) || retiredAttempts.Contains((sender, nextAttempt)) ||
                        (peer.Published && peer.SilentMs < ReconnectReplaceQuietMs))
                        continue;
                    Debug.LogWarning($"[EOS KCP] 收到同成员新握手，替换静默旧连接 {ConnectionLabel(sender)} 旧={peer.Attempt:x8} 新={nextAttempt:x8} 静默={peer.SilentMs}ms");
                    peer.Disconnect();
                    if (lobby == null || peers.ContainsKey(sender)) continue;
                    if (!accepted.Contains(sender))
                    {
                        QueueMemberCheck(sender);
                        CheckPendingMembers();
                        if (!accepted.Contains(sender)) PreAccept(sender);
                        if (!accepted.Contains(sender)) continue;
                    }
                    peer = AddPeer(sender, nextAttempt);
                }
                if (accepted.Contains(sender)) peer.Receive(data);
            }
            if (!server && client != null && !client.HasReceivedPacket && !client.P2pEstablished && client.ElapsedMs >= RelayUpgradeDelayMs)
                TryUpgradeToForceRelays();
            ticking.Clear();
            ticking.AddRange(peers.Values);
            foreach (var peer in ticking)
            {
                peer.TickIncoming();
                if (lobby == null || !peers.ContainsKey(peer.User)) continue;
                if (peer.ClosedWithoutRecovery) { peer.Disconnect(); continue; }
                peer.CheckQuietLink();
                if (server && !peer.Admission.Confirmed && peer.AdmissionExpired) { peer.Disconnect(); continue; }
                if (server && peer.Admission.Pending) Admit(peer);
                if (server && peer.SentLegacySnapshot && peer.SendQueueCount == 0 && peer.SendBufferCount == 0)
                    peer.Admission.Confirm();
                peer.TickOutgoing();
            }
        }

        public override bool Available() => Environment.Is64BitProcess;
        public override void ClientEarlyUpdate() { if (!server && client != null) Pump(); }
        public override void ServerEarlyUpdate() { if (server) Pump(); }
        public override bool ClientConnected() => client?.Published == true;
        internal static uint NextAttempt(uint previous = 0)
        {
            uint attempt;
            do { attempt = BitConverter.ToUInt32(Guid.NewGuid().ToByteArray(), 0); } while (attempt == 0 || attempt == previous);
            return attempt;
        }

        public override void ClientConnect(string address)
        {
            if (lobby?.Owner == null || lobby.Owner.ToString() != address) throw new InvalidOperationException("EOS 房主身份不匹配。");
            RefreshMembers();
            // 房间用 EOS Socket 隔离，同一游客在本房间的每次拨号再用独立 KCP cookie 隔离。
            client = AddPeer(lobby.Owner, NextAttempt());
            client.SendHello();
        }
        public override void ClientSend(ArraySegment<byte> data, int channelId)
        {
            client?.SendData(data, channelId == Channels.Reliable ? KcpChannel.Reliable : KcpChannel.Unreliable);
            OnClientDataSent?.Invoke(data, channelId);
        }
        public override void ClientDisconnect()
        {
#if UNITY_ANDROID && YC_CROSSPLAY_TABLET
            if (client != null) Debug.Log("[EOS KCP] 本机请求关闭客户端连接");
#endif
            client?.Disconnect();
        }
        public override bool ServerActive() => server;
        public override Uri ServerUri() => new Uri("eos://" + (lobby?.Owner?.ToString() ?? "localhost"));
        public override void ServerStart() { server = true; RefreshMembers(); }
        public override void ServerSend(int id, ArraySegment<byte> data, int channelId)
        {
            if (!connections.TryGetValue(id, out var peer)) return;
            peer.SendData(data, channelId == Channels.Reliable ? KcpChannel.Reliable : KcpChannel.Unreliable);
            if (peer.Legacy && !peer.SentLegacySnapshot && channelId == Channels.Reliable)
                peer.SentLegacySnapshot = ContainsRoomSnapshot(data);
            OnServerDataSent?.Invoke(id, data, channelId);
        }

        // 旧客户端没有席位回执，以发给它的席位快照被 KCP 完整确认作为兼容依据。
        private static bool ContainsRoomSnapshot(ArraySegment<byte> data)
        {
            var batch = new Unbatcher();
            if (!batch.AddBatch(data)) return false;
            bool found = false;
            while (batch.GetNextMessage(out var message, out _))
            {
                using var reader = NetworkReaderPool.Get(message);
                if (NetworkMessages.UnpackId(reader, out var id) && id == NetworkMessages.GetId<WaitingRoomStateMessage>())
                    found = true;
            }
            return found;
        }
        public override void ServerDisconnect(int id) { if (connections.TryGetValue(id, out var peer)) peer.Disconnect(); }
        public override string ServerGetClientAddress(int id) => connections.TryGetValue(id, out var peer) ? peer.User.ToString() : "";
        public override int GetMaxPacketSize(int channelId) => channelId == Channels.Reliable
            ? KcpPeer.ReliableMaxMessageSize(Mtu, config.ReceiveWindowSize) : KcpPeer.UnreliableMaxMessageSize(Mtu);
        public override int GetBatchThreshold(int channelId) => KcpPeer.UnreliableMaxMessageSize(Mtu);
        public override void ServerStop() { foreach (var peer in peers.Values.ToArray()) peer.Disconnect(); server = false; }
        public override void Shutdown()
        {
            if (lobby != null)
            {
                lobby.Changed -= RefreshMembers;
                UnsubscribeConnections();
                var options = new CloseConnectionsOptions { LocalUserId = lobby.Session.LocalUserId, SocketId = socket };
                if (lobby.Session.Platform != null) p2p.CloseConnections(ref options);
            }
            lobby = null; p2p = null; client = null; server = false;
            peers.Clear(); connections.Clear(); accepted.Clear(); retiredAttempts.Clear();
            LocalFallbackSteamAccount = 0;
        }
    }
}
#endif
