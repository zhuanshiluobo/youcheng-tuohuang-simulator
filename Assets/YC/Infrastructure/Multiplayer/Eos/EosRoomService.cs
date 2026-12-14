#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN || UNITY_ANDROID
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Epic.OnlineServices;
using YC.Application.Sessions;

namespace YC.Infrastructure.Multiplayer
{
    internal sealed class EosRoomService : IResumableOnlineRoomService, IPreconfiguredRoomHost, IRoomBotControl, IRoomConnectionProgress
    {
        private readonly IRoomContentCapabilityProvider content;
        private readonly RoomConfigurationService rules;
        private MirrorNetworkRuntime runtime;
        private EosMirrorTransport transport;
        private EosLobby lobby;
        private RoomState room;
        private TaskCompletionSource<RoomState> joined;
        private bool host, launched, disposed;
        private int nextPlayerId;
        private readonly HashSet<int> receivedProfiles = new HashSet<int>();
        private readonly HashSet<int> avatarSubscribers = new HashSet<int>();
        private bool subscribedToAvatars;
        private readonly Dictionary<int, ProductUserId> eosConnections = new Dictionary<int, ProductUserId>();
        private readonly Dictionary<int, RoomMember> waitingConnections = new Dictionary<int, RoomMember>();
        private readonly Dictionary<string, (int id, int slot)> previousSeats = new Dictionary<string, (int, int)>();
        private object operation;
        private string expectedRoomId, localIdentity;
        private string lastProgress = string.Empty;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
        private const int SteamSeatWaitTimeoutMs = 5_000;
        private const float SteamMembershipWaitSeconds = 6f;
        private const float SteamFallbackWaitSeconds = 4f;
        private readonly Dictionary<int, (ulong steamId, float deadline)> pendingSteamPeers = new Dictionary<int, (ulong, float)>();
        private readonly Dictionary<ProductUserId, float> pendingFallbackVerification = new Dictionary<ProductUserId, float>();
        private string sentName, sentAvatar;
        private SteamCrossplayLobby steam;
        private bool tryingSteam;
#endif
        internal EosRoomService(IRoomContentCapabilityProvider content)
        { this.content = content; rules = new RoomConfigurationService(content); }

        public bool SupportsFriendInvites
        {
            get
            {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                return steam?.Joined == true;
#else
                return false;
#endif
            }
        }
        public bool HasPendingLobbyJoinRequest => false;
        public event Action<RoomState> RoomUpdated;
        public event Action<RoomState> GameStarted;
        public event Action RoomDisbanded;
        public event Action<string> ErrorOccurred;
        public event Action<string> LobbyJoinRequested { add {} remove {} }
        public event Action<string> ConnectionProgressChanged;
        private void ReportProgress(string status)
        {
            if (string.IsNullOrEmpty(status) || status == lastProgress) return;
            lastProgress = status;
            ConnectionProgressChanged?.Invoke(status);
        }
        public void Initialize() { if (disposed) throw new ObjectDisposedException(nameof(EosRoomService)); }
        public void InviteFriends()
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            if (SupportsFriendInvites) { steam.Invite(); return; }
#endif
            ErrorOccurred?.Invoke("请将 EOS 房间号发给其他玩家。");
        }
        public bool TryConsumePendingLobbyJoinRequest(out string id) { id = null; return false; }
        public RoomState GetCurrentRoom() => room?.Clone();

        public async Task<RoomState> CreateRoomAsync(string name, int players)
        {
            using var offline = new RoomSessionService(content, () => throw new InvalidOperationException());
            return await CreateRoomFromSnapshotAsync(await offline.CreateRoomAsync(name, players));
        }

        public Task<RoomState> CreateRoomFromSnapshotAsync(RoomState source) => Open(true, null, source, null);
        // 单次进房总预算：覆盖登录/查房短重试与弱网建链，超出预算立即收束并报告最后阶段。
        internal const int JoinBudgetMs = 60_000;
        public async Task<RoomState> JoinRoomAsync(string id, string name)
        {
            var join = Open(false, NormalizeRoomInput(id), null, null);
            if (await Task.WhenAny(join, Task.Delay(JoinBudgetMs)) == join) return await join;
            string stage = lastProgress;
            _ = join.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
            Shutdown();
            throw new TimeoutException(string.IsNullOrEmpty(stage)
                ? $"进房超过 {JoinBudgetMs / 1000} 秒仍未完成，请检查网络后重试。"
                : $"进房超过 {JoinBudgetMs / 1000} 秒仍未完成（最后阶段：{stage}）。");
        }

        // 兼容粘贴时夹带的“房间号：”等中文前缀、空格与换行；优先提取 32 位 EOS 房间号，其次 Steam 大厅号。
        internal static string NormalizeRoomInput(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return input?.Trim();
            string trimmed = input.Trim();
            var eos = System.Text.RegularExpressions.Regex.Match(trimmed, @"(?<![0-9A-Fa-f])[0-9A-Fa-f]{32}(?![0-9A-Fa-f])");
            if (eos.Success) return eos.Value;
            var steamLobby = System.Text.RegularExpressions.Regex.Match(trimmed, @"(?<!\d)\d{17,20}(?!\d)");
            if (steamLobby.Success) return steamLobby.Value;
            return System.Text.RegularExpressions.Regex.Replace(trimmed, @"\s+", string.Empty);
        }
        public Task<RoomState> CreateResumeRoomAsync(ResumeRoomOptions resume)
        {
            resume.Validate();
            return Open(true, null, null, resume);
        }

        private async Task<RoomState> Open(bool hosting, string id, RoomState source, ResumeRoomOptions resume)
        {
            Initialize();
            if (operation != null) throw new InvalidOperationException("已有联机房间。");
            if (!hosting && string.IsNullOrWhiteSpace(id)) throw new ArgumentException("请输入 EOS 房间号。");
            host = hosting;
            var current = operation = new object();
            try
            {
                runtime = MirrorNetworkRuntime.Ensure();
                transport = runtime.EosTransport;
                lastProgress = string.Empty;
                runtime.ServerClientConnected += OnConnected;
                runtime.ServerClientDisconnected += OnDisconnected;
                runtime.ServerIdentityRetryRequested += OnPendingSteamRetry;
                runtime.LocalClientConnected += OnLocalClientConnected;
                runtime.LocalClientDisconnected += OnClientTransportDisconnected;
                runtime.ClientDisconnected += OnTerminalDisconnect;
                runtime.WaitingRoomStateReceived += OnSnapshot;
                runtime.WaitingRoomCommandReceived += OnCommand;
                runtime.WaitingRoomProfileReceived += OnProfile;
                runtime.WaitingRoomAvatarReceived += OnAvatar;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                SteamAvatarCache.Changed += OnAvatarChanged;
                bool useSteamLobby = true;
#if DEVELOPMENT_BUILD || YC_EOS_ACCEPTANCE || YC_CROSSPLAY_FIXTURE
                // 仅用于按房间号对照 EOS 数据线路。中继或直连仍由 EOS 的策略决定。
                useSteamLobby = hosting || Array.IndexOf(Environment.GetCommandLineArgs(), "--yc-test-eos-data") < 0;
#endif
                if (useSteamLobby && SteamCrossplayLobby.Available)
                {
                    steam = new SteamCrossplayLobby();
                    if (!hosting)
                    {
                        // 尝试 Steam 通道的同时后台预热 EOS 登录，回退时免去重复认证耗时。
                        runtime.WarmupEosSession();
                        try
                        {
                            ReportProgress("正在查找房间的 Steam 入口…");
                            var steamJoin = steam.JoinAsync(id);
                            if (!SteamCrossplayLobby.IsInvite(id, out _))
                            {
                                // 并行竞速：EOS 先确认房主未开 Steam 入口（移动端房主）时立即放弃 Steam 列表搜索。
                                var probe = EosLobby.ProbeHostSteamLobbyAsync(runtime.OpenEosSession(), id);
                                if (await Task.WhenAny(steamJoin, probe) == probe && probe.Result == EosLobby.NoSteamLobby)
                                {
                                    _ = steamJoin.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
                                    throw new SteamEntryAbsentException();
                                }
                            }
                            await steamJoin;
                            CheckCurrent();
                            SteamBootstrap.Instance.CrossplayLobbyId = steam.LobbyId;
                            expectedRoomId = steam.RoomId;
                            localIdentity = "steam:" + steam.Local;
                            tryingSteam = true;
                            joined = NewJoin();
                            ReportProgress("正在通过 Steam 连接房主…");
                            runtime.SelectSteamClient();
                            runtime.StartClient(steam.Owner);
                            var connected = await WaitForSeat(joined.Task, SteamSeatWaitTimeoutMs, "等待 Steam 房主席位确认超时。");
                            bool returnViaEos = await HasSavedEosSeat(connected);
                            CheckCurrent();
                            if (!returnViaEos)
                            {
                                tryingSteam = false;
                                return room.Clone();
                            }
                            // 原 EOS 玩家（包括上局房主）可能先经 Steam 进入替补区，用本人 PUID 重新入座。
                            id = steam.RoomId;
                            runtime.ShutdownNetwork();
                            tryingSteam = false;
                        }
                        catch (Exception ex)
                        {
                            CheckCurrent();
                            UnityEngine.Debug.LogWarning("[跨端房间] Steam 未接通，改用 EOS：" + ex.Message);
                            if (tryingSteam) runtime.ShutdownNetwork();
                            tryingSteam = false;
                            joined?.TrySetCanceled();
                            if (SteamCrossplayLobby.IsInvite(id, out _))
                                id = steam.RoomId ?? throw new InvalidOperationException("无法读取 Steam 邀请中的 EOS 房间号，请输入房主显示的房间号。");
                            if (!steam.Joined) { steam.Dispose(); steam = null; }
                            ReportProgress(ex is SteamEntryAbsentException ? "房主未开启 Steam 入口，正在直接使用 EOS 通道…" : "Steam 未接通，正在切换 EOS 通道…");
                        }
                    }
                }
#endif
                runtime.SelectEosTransport();
                var active = lobby = new EosLobby(runtime.OpenEosSession(), host);
                await active.OpenAsync(id, ReportProgress);
                CheckCurrent();
                expectedRoomId = active.Id;
                localIdentity = "eos:" + active.Session.LocalUserId;
                transport.Configure(active);
                transport.CheckSeat = CheckSeat;
                transport.SeatRejected += OnSeatRejected;
                transport.HandshakeProgress += ReportProgress;
                active.Changed += OnMembership;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                if (host && steam != null)
                {
                    try
                    {
                        await steam.CreateAsync(active.Id);
                        CheckCurrent();
                        SteamBootstrap.Instance.CrossplayLobbyId = steam.LobbyId;
                        runtime.SelectCrossplayHost();
                        active.PublishHostSteamLobby(steam.LobbyId);
                        UnityEngine.Debug.Log("[跨端房间] 房主已开启 Steam 和 EOS，Steam 大厅 " + steam.LobbyId);
                    }
                    catch (Exception ex)
                    {
                        CheckCurrent();
                        steam.Dispose(); steam = null;
                        active.PublishHostSteamLobby(0);
                        UnityEngine.Debug.LogWarning("[跨端房间] Steam 邀请入口未开启，房间可通过 EOS 加入：" + ex.Message);
                    }
                }
                else if (host) active.PublishHostSteamLobby(0);
                else if (steam?.OwnerPresent == true)
                {
                    steam.PublishEosIdentity(active.Session.LocalUserId.ToString());
                    transport.LocalFallbackSteamAccount = steam.Local;
                    localIdentity = "steam:" + steam.Local;
                }
#else
                if (host) active.PublishHostSteamLobby(0);
#endif
                if (host)
                {
                    if (resume != null)
                    {
                        resume = EosSeatAdmission.SelectResumeHost(resume, localIdentity, active.Session.ProfileSteamId);
                        localIdentity = resume.HostSeat.OperatorId;
                    }
                    var playerId = resume?.HostPlayerId ?? source.HostPlayerId;
                    var seat = NewSeat(playerId, localIdentity, "房主");
                    if (resume == null)
                    {
                        seat.PlayerName = source.Seats.Single(s => s.PlayerId == playerId).PlayerName;
                        room = RoomHostSnapshot.Create(source, lobby.Id, seat, content);
                    }
                    else
                    {
                        seat.PlayerName = resume.HostSeat.PlayerName;
                        room = new RoomState { RoomId = lobby.Id };
                        resume.ApplyTo(room, seat, content);
                    }
                    room.SupportsSeatProfiles = true;
                    UpdateLocalProfile();
                    nextPlayerId = room.Seats.Max(s => s.PlayerId) + 1;
                    runtime.StartHost();
                    return GetCurrentRoom();
                }
                joined = NewJoin();
                var pending = joined.Task;
                ReportProgress("正在建立 EOS P2P / 中继连接…");
                runtime.StartEosClient(active.Owner.ToString());
                return await WaitForSeat(pending, EosMirrorTransport.SeatAdmissionTimeoutMs,
                    string.IsNullOrEmpty(lastProgress) ? "等待房主席位确认超时。" : $"连接超时（最后阶段：{lastProgress}）。");
            }
            catch (Exception error)
            {
                if (!hosting && !(error is OperationCanceledException))
                    UnityEngine.Debug.LogWarning("[EOS 进房] " + error.Message);
                if (operation == current) Shutdown();
                throw;
            }
            void CheckCurrent() { if (operation != current) throw new OperationCanceledException(); }
        }
        private static TaskCompletionSource<RoomState> NewJoin() =>
            new TaskCompletionSource<RoomState>(TaskCreationOptions.RunContinuationsAsynchronously);
        private sealed class SteamEntryAbsentException : Exception
        {
            internal SteamEntryAbsentException() : base("房主未开启 Steam 入口（移动端房主），直接使用 EOS 通道。") { }
        }
        private static async Task<RoomState> WaitForSeat(Task<RoomState> pending, int timeout, string timeoutMessage = "等待房主席位确认超时。")
        {
            if (await Task.WhenAny(pending, Task.Delay(timeout)) != pending) throw new TimeoutException(timeoutMessage);
            return await pending;
        }

        // 数值字段是局内席位绑定键，跨端账号以带平台前缀的 OperatorId 识别。
        private static PlayerSeat NewSeat(int id, string identity, string name) => new PlayerSeat
        {
            PlayerId = id, SteamId = LocalMirrorIdentity.ForPlayer(id), OperatorId = identity,
            LobbyMemberPresent = true, PlayerName = name
        };

        private EosSeatSignal CheckSeat(ProductUserId user)
        {
            if (room == null || !lobby.Members.Contains(user)) return EosSeatSignal.Wait;
            string identity = EosIdentity(user);
            if (identity == null) return EosSeatSignal.Wait;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            var existing = room.Seats.Find(s => s.OperatorId == identity && s.TransportConnected);
            if (!room.HasStarted && ((existing != null && runtime.SteamPeer((int)existing.NetworkClientId)) ||
                WaitingSteamConnection(identity) > 0))
                return EosSeatSignal.Granted;
#endif
            return EosSeatAdmission.Availability(room, identity, Confirmed);
        }
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
        private async Task<bool> HasSavedEosSeat(RoomState connected)
        {
            if (connected.LocalPlayerId != 0 || connected.Resume == null ||
                !connected.Seats.Exists(s => !s.LobbyMemberPresent && s.OperatorId?.StartsWith("eos:", StringComparison.Ordinal) == true)) return false;
            ProductUserId user;
            try
            {
                var login = runtime.OpenEosSession().LoginAsync();
                if (await Task.WhenAny(login, Task.Delay(5000)) != login) return false;
                user = await login;
            }
            catch (Exception) { return false; } // 可继续使用已接通的 Steam 替补席位。
            return room?.LocalPlayerId == 0 && EosSeatAdmission.ResumePeerIdentity(room, localIdentity, "eos:" + user) != localIdentity;
        }

        private int WaitingSteamConnection(string identity) => waitingConnections.FirstOrDefault(pair =>
            pair.Value.MemberId == identity && runtime.SteamPeer(pair.Key)).Key;
#endif
        private string EosIdentity(ProductUserId user)
        {
            if (user == null || !lobby.Members.Contains(user)) return null;
            ulong account = transport.FallbackAccount(user);
            if (account == 0) return "eos:" + user;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            if (steam == null) return "eos:" + user;
            if (steam.MatchesEos(account, user.ToString()))
            {
                pendingFallbackVerification.Remove(user);
                return EosSeatAdmission.ResumePeerIdentity(room, "steam:" + account, "eos:" + user);
            }
            float now = UnityEngine.Time.unscaledTime;
            if (!pendingFallbackVerification.TryGetValue(user, out float started))
            {
                pendingFallbackVerification[user] = now;
                return null;
            }
            if (now - started >= SteamFallbackWaitSeconds)
            {
                pendingFallbackVerification.Remove(user);
                UnityEngine.Debug.LogWarning($"[跨端房间] Steam 回退成员数据同步超时，降级为 EOS 身份入座：{user}");
                return "eos:" + user;
            }
            return null;
#else
            return "eos:" + user;
#endif
        }
        private bool Confirmed(int connectionId)
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            if (runtime.SteamPeer(connectionId)) return avatarSubscribers.Contains(connectionId);
#endif
            return runtime.ConfirmedEosSeat(connectionId);
        }

        private void OnSeatRejected(EosSeatSignal signal)
        {
            string message = signal switch
            {
                EosSeatSignal.Full => "房间已满，4 位玩家均已入座。",
                EosSeatSignal.NoOpenSeat => "房主没有开放可加入的席位。",
                EosSeatSignal.Started => "对局已经开始。",
                EosSeatSignal.Reserved => "续局房间暂不能接收更多替补玩家。",
                EosSeatSignal.Duplicate => "此 EOS 玩家已在房间内。",
                _ => "房主席位确认失败。"
            };
            joined?.TrySetException(new InvalidOperationException(message));
        }

        private void OnConnected(MirrorServerConnectionInfo connection)
        {
            if (!host || room == null) return;
            string identity = localIdentity;
            ProductUserId eosPeer = null;
            if (!connection.IsLocal)
            {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                if (runtime.SteamPeer(connection.ConnectionId))
                {
                    if (!SteamIdentityAddress.TryParse(connection.Address, out ulong id) || steam == null)
                    {
                        runtime.RequestServerDisconnect(connection.ConnectionId);
                        return;
                    }
                    if (!steam.Contains(id))
                    {
                        // FizzySteamworks 可能早于 Steam 大厅成员缓存同步完成；短暂缓冲复查，避免误踢合法玩家。
                        pendingSteamPeers[connection.ConnectionId] = (id, UnityEngine.Time.unscaledTime + SteamMembershipWaitSeconds);
                        runtime.RequestServerIdentityRetry(0.25f);
                        UnityEngine.Debug.Log("[跨端房间] Steam 连接等待大厅成员同步，连接=" + connection.ConnectionId);
                        return;
                    }
                    identity = "steam:" + id;
                }
                else
#endif
                {
                    eosPeer = ProductUserId.FromString(connection.Address);
                    identity = EosIdentity(eosPeer);
                }
            }
            if (identity == null) { runtime.RequestServerDisconnect(connection.ConnectionId); return; }
            AcceptVerifiedConnection(connection.ConnectionId, identity, eosPeer);
        }

        private void OnPendingSteamRetry()
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            if (!host || room == null || runtime == null || pendingSteamPeers.Count == 0) return;
            float now = UnityEngine.Time.unscaledTime;
            foreach (var entry in pendingSteamPeers.ToArray())
            {
                int connectionId = entry.Key;
                if (!runtime.IsServerClientActive(connectionId))
                {
                    pendingSteamPeers.Remove(connectionId);
                    continue;
                }
                if (steam != null && steam.Contains(entry.Value.steamId))
                {
                    pendingSteamPeers.Remove(connectionId);
                    AcceptVerifiedConnection(connectionId, "steam:" + entry.Value.steamId, null);
                }
                else if (now >= entry.Value.deadline)
                {
                    pendingSteamPeers.Remove(connectionId);
                    UnityEngine.Debug.LogWarning("[跨端房间] Steam 连接未通过大厅成员复核，已断开连接=" + connectionId);
                    runtime.RequestServerDisconnect(connectionId);
                }
            }
            if (pendingSteamPeers.Count > 0) runtime.RequestServerIdentityRetry(0.3f);
#endif
        }

        private void OnLocalClientConnected()
        {
            if (host || room != null) return;
            ReportProgress("已连接房主，正在获取房间信息…");
        }

        private void AcceptVerifiedConnection(int connectionId, string identity, ProductUserId eosPeer)
        {
            var seat = room.Seats.Find(s => s.OperatorId == identity);
            if (seat == null)
            {
                if (room.HasStarted) { runtime.RequestServerDisconnect(connectionId); return; }
                if (room.Resume != null)
                {
                    RoomMember member;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                    int previousConnection = eosPeer == null ? 0 : WaitingSteamConnection(identity);
                    if (previousConnection > 0)
                    {
                        member = waitingConnections[previousConnection];
                        waitingConnections.Remove(previousConnection);
                        runtime.RequestServerDisconnect(previousConnection);
                    }
                    else
#endif
                    {
                        if (EosSeatAdmission.Availability(room, identity, Confirmed) != EosSeatSignal.Granted)
                        { runtime.RequestServerDisconnect(connectionId); return; }
                        member = new RoomMember { MemberId = identity, PlayerName = WaitingMemberName(identity) };
                        room.WaitingMembers.Add(member);
                    }
                    waitingConnections.Add(connectionId, member);
                    if (eosPeer != null) eosConnections[connectionId] = eosPeer;
                    runtime.BindCrossplaySeat(connectionId, identity);
                    room.StateRevision++;
                    Publish();
                    return;
                }
                bool returning = previousSeats.TryGetValue(identity, out var previous);
                while (!returning && RoomConfigurationService.FindSlot(room, nextPlayerId) != null) ++nextPlayerId;
                int player = returning ? previous.id : nextPlayerId;
                var candidate = NewSeat(player, identity, "玩家 " + player);
                if (!rules.TryOccupySeat(room, candidate, out _, returning ? previous.slot : -1)) { runtime.RequestServerDisconnect(connectionId); return; }
                if (!returning) ++nextPlayerId;
                seat = room.Seats.Single(s => s.PlayerId == candidate.PlayerId);
            }
            if (seat.TransportConnected && seat.NetworkClientId != (ulong)connectionId)
            {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                if (eosPeer != null && !room.HasStarted && runtime.SteamPeer((int)seat.NetworkClientId))
                    runtime.RequestServerDisconnect((int)seat.NetworkClientId);
                else
#endif
                { runtime.RequestServerDisconnect(connectionId); return; }
            }
            if (eosPeer != null) eosConnections[connectionId] = eosPeer;
            runtime.BindCrossplaySeat(connectionId, identity);
            ConnectSeat(seat, connectionId);
        }

        // 续局替补先显示可读的默认名，收到对方资料后再替换，避免把 36 位平台身份串直接展示给玩家。
        private string WaitingMemberName(string identity) => "替补玩家 " + ((room?.WaitingMembers.Count ?? 0) + 1);

        private void ConnectSeat(PlayerSeat seat, int connectionId)
        {
            seat.LobbyMemberPresent = seat.TransportConnected = seat.IdentityVerified = seat.IsReady = true;
            seat.NetworkClientId = (ulong)connectionId;
            room.StateRevision++;
            if (connectionId != 0) UnityEngine.Debug.Log("[跨端房间] 玩家 " + seat.PlayerId +
                (eosConnections.ContainsKey(connectionId) ? " 通过 EOS 入座。" : " 通过 Steam 入座。"));
            Publish();
            runtime.RequestServerIdentityRetry();
        }

        private void OnDisconnected(int connectionId)
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            pendingSteamPeers.Remove(connectionId);
#endif
            eosConnections.Remove(connectionId);
            receivedProfiles.Remove(connectionId);
            avatarSubscribers.Remove(connectionId);
            if (!host || room == null || connectionId == 0) return;
            if (waitingConnections.TryGetValue(connectionId, out var waiting))
            {
                waitingConnections.Remove(connectionId);
                room.WaitingMembers.Remove(waiting);
                room.StateRevision++;
                Publish();
                return;
            }
            var seat = room.Seats.Find(s => s.TransportConnected && s.NetworkClientId == (ulong)connectionId);
            if (seat == null) return;
            if (room.HasStarted || room.Resume != null) ResumeRoomOptions.SetAbsent(room, seat.PlayerId);
            else
            {
                // Steam 与 EOS（含手机）玩家重进等待房时均回到原座位并保持原 PlayerId。
                previousSeats[seat.OperatorId] = (seat.PlayerId, RoomConfigurationService.FindSlot(room, seat.PlayerId).SeatIndex);
                rules.VacateSeat(room, seat.PlayerId);
            }
            Publish();
        }

        private void OnMembership()
        {
            if (lobby == null) return;
            if (!lobby.Members.Contains(lobby.Owner) || !lobby.Members.Contains(lobby.Session.LocalUserId)) OnTerminalDisconnect();
            else if (host && room != null)
                foreach (var pair in eosConnections.ToArray())
                    if (!lobby.Members.Contains(pair.Value)) runtime.RequestServerDisconnect(pair.Key);
        }
        private void OnTerminalDisconnect()
        {
            joined?.TrySetException(new InvalidOperationException("EOS 房间连接已结束。"));
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            if (tryingSteam) return;
#endif
            Shutdown(); RoomDisbanded?.Invoke();
        }

        private void OnClientTransportDisconnected()
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            if (!host && tryingSteam)
            {
                joined?.TrySetException(new InvalidOperationException("Steam 传输连接已断开。"));
                return;
            }
#endif
            if (!host && launched && room?.HasStarted == true && runtime != null &&
                MirrorCommandTransport.Instance != null && !MirrorCommandTransport.Instance.HasCompletedSettlement)
                runtime.TryBeginClientReconnect();
        }

        private void ConfigureStartedClientReconnect()
        {
            if (host || room == null || !room.HasStarted) return;
            var seat = room.Seats.Find(s => s.PlayerId == room.LocalPlayerId && s.OperatorId == localIdentity);
            if (seat == null || !seat.IdentityVerified || !seat.TransportConnected) return;
            string game = room.GameId;
            if (lobby != null)
            {
                var original = lobby;
                var owner = original.Owner;
                var local = original.Session.LocalUserId;
                string roomId = room.RoomId, account = localIdentity;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                ulong originalSteam = account.StartsWith("steam:", StringComparison.Ordinal) && steam?.Joined == true ? steam.Local : 0;
                if (account.StartsWith("steam:", StringComparison.Ordinal) && (originalSteam == 0 || account != "steam:" + originalSteam)) return;
#endif
                bool SameMembership()
                {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                    if (originalSteam != 0 && (steam?.Joined != true || steam.Local != originalSteam)) return false;
#endif
                    return !disposed && lobby == original && room?.GameId == game && original.Id == roomId &&
                        owner != null && local != null && owner != local && original.Owner == owner && original.Session.LocalUserId == local &&
                        original.Members.Contains(owner) && original.Members.Contains(local) && localIdentity == account;
                }
                if (SameMembership()) runtime.ConfigureEosClientReconnect(game, owner.ToString(), SameMembership);
            }
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            else if (steam?.Joined == true && steam.OwnerPresent && steam.RoomId == room.RoomId &&
                seat.OperatorId == "steam:" + steam.Local && HasMatchingSteamCrossplayHost(room, steam.Owner))
                runtime.ConfigureSteamClientReconnect(steam.LobbyId, steam.Owner, steam.Local, game);
#endif
        }

        internal static bool HasMatchingSteamCrossplayHost(RoomState currentRoom, ulong steamOwner)
        {
            if (currentRoom == null || steamOwner == 0 || currentRoom.Seats == null) return false;
            var hostSeat = currentRoom.Seats.Find(s => s != null && s.PlayerId == currentRoom.HostPlayerId);
            if (hostSeat == null || string.IsNullOrEmpty(hostSeat.OperatorId)) return false;
            if (hostSeat.OperatorId.StartsWith("steam:", StringComparison.Ordinal))
                return hostSeat.OperatorId == "steam:" + steamOwner;
            // 跨端双通道房主在房间状态中以 EOS PUID 作为权威身份，Steam 大厅房主已在调用处核验匹配同一房间号。
            return hostSeat.OperatorId.StartsWith("eos:", StringComparison.Ordinal);
        }

        private void OnSnapshot(RoomState snapshot)
        {
            if (host || snapshot == null || snapshot.RoomId != expectedRoomId || snapshot.StateRevision < (room?.StateRevision ?? -1)) return;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            if (lobby != null && transport.LocalFallbackSteamAccount != 0)
            {
                string eosId = "eos:" + lobby.Session.LocalUserId;
                string preferred = EosSeatAdmission.ResumePeerIdentity(snapshot, "steam:" + transport.LocalFallbackSteamAccount, eosId);
                bool hasPreferred = snapshot.Seats.Exists(s => s.OperatorId == preferred) || snapshot.WaitingMembers.Exists(m => m.MemberId == preferred);
                bool hasEos = snapshot.Seats.Exists(s => s.OperatorId == eosId) || snapshot.WaitingMembers.Exists(m => m.MemberId == eosId);
                localIdentity = !hasPreferred && hasEos ? eosId : preferred;
            }
#endif
            var seat = snapshot.Seats.SingleOrDefault(s => s.OperatorId == localIdentity);
            if (seat == null && (snapshot.Resume == null || snapshot.HasStarted ||
                !snapshot.WaitingMembers.Exists(m => m.MemberId == localIdentity))) return;
            var previous = room;
            room = snapshot.Clone();
            if (previous != null)
                foreach (var occupant in room.Seats)
                    occupant.RoomAvatar = previous.Seats.Find(s => s.OperatorId == occupant.OperatorId)?.RoomAvatar;
            room.LocalPlayerId = seat?.PlayerId ?? 0;
            if (lobby != null) transport.ConfirmLocalSeat();
            if (seat != null && room.SupportsSeatProfiles && !subscribedToAvatars)
            {
                subscribedToAvatars = true;
                runtime.SendWaitingRoomProfile(default);
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                sentName = sentAvatar = null;
#endif
            }
            UpdateLocalProfile();
            joined?.TrySetResult(room.Clone());
            Notify();
        }

#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
        private void OnAvatarChanged(ulong id)
        {
            if (steam?.Joined == true && steam.Local == id || lobby?.Session.ProfileSteamId == id) UpdateLocalProfile();
        }
#endif
        private void UpdateLocalProfile()
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            if (room == null || room.HasStarted || !room.SupportsSeatProfiles) return;
            ulong id = steam?.Joined == true ? steam.Local : lobby?.Session.ProfileSteamId ?? 0;
            if (id == 0 || !SteamBootstrap.IsInitialized || !Steamworks.SteamUser.BLoggedOn() || Steamworks.SteamUser.GetSteamID().m_SteamID != id) return;
            var name = RoomSteamProfile.DisplayName(Steamworks.SteamFriends.GetPersonaName());
            if (name.Length == 0) return;
            var avatar = SteamAvatarCache.GetThumbnail(id);
            if (name == sentName && avatar == sentAvatar) return;
            sentName = name;
            sentAvatar = avatar;
            if (host)
            {
                var seat = room.Seats.Single(s => s.PlayerId == room.HostPlayerId);
                seat.PlayerName = name;
                seat.RoomAvatar = avatar;
                room.StateRevision++;
                if (seat.TransportConnected)
                {
                    Publish();
                    SendAvatarToSubscribers(seat);
                }
            }
            else runtime.SendWaitingRoomProfile(new WaitingRoomProfileMessage { Name = name, Avatar = avatar });
#endif
        }

        private void OnProfile(int connectionId, WaitingRoomProfileMessage profile)
        {
            if (!host || room == null || room.HasStarted || connectionId <= 0) return;
            var seat = room.Seats.Find(s => s.IdentityVerified && s.TransportConnected && s.NetworkClientId == (ulong)connectionId);
            if (seat == null)
            {
                if (waitingConnections.TryGetValue(connectionId, out var member))
                {
                    string name = RoomSteamProfile.DisplayName(profile.Name);
                    if (name.Length > 0 && receivedProfiles.Add(connectionId) && member.PlayerName != name)
                    { member.PlayerName = name; room.StateRevision++; Publish(); }
                }
                return;
            }
            if (avatarSubscribers.Add(connectionId))
                foreach (var member in room.Seats.Where(s => s.RoomAvatar != null))
                    runtime.SendWaitingRoomAvatar(connectionId, member);
            // 只接受本连接自己的展示资料；首次无头像时允许 Steam 稍后补齐。
            if (!RoomSteamProfile.TryApply(seat, profile.Name, profile.Avatar, receivedProfiles.Contains(connectionId))) return;
            receivedProfiles.Add(connectionId);
            room.StateRevision++;
            Publish();
            if (seat.RoomAvatar != null) SendAvatarToSubscribers(seat);
        }
        private void SendAvatarToSubscribers(PlayerSeat seat)
        {
            foreach (int id in avatarSubscribers) runtime.SendWaitingRoomAvatar(id, seat);
        }

        private void OnAvatar(WaitingRoomAvatarMessage message)
        {
            if (host || room == null || !subscribedToAvatars) return;
            var seat = room.Seats.Find(s => s.PlayerId == message.PlayerId);
            if (seat == null || seat.RoomAvatar == message.Avatar) return;
            if (message.Avatar != null && RoomSteamProfile.DecodeAvatar(message.Avatar) == null) return;
            seat.RoomAvatar = message.Avatar;
            if (!launched) Notify();
        }
        private void Publish()
        {
            runtime.BroadcastWaitingRoomState(room);
            Notify();
        }
        private void Notify()
        {
            if (room.HasStarted && !launched)
            {
                ConfigureStartedClientReconnect();
                launched = true;
                GameStarted?.Invoke(room.Clone());
            }
            else RoomUpdated?.Invoke(room.Clone());
        }

        public void AssignResumeSeat(string memberId, int playerId)
        {
            if (!host || room?.Resume == null || room.HasStarted || playerId == room.HostPlayerId)
                throw new InvalidOperationException("此席位不可替补。");
            var slot = RoomConfigurationService.FindSlot(room, playerId);
            var waiting = waitingConnections.FirstOrDefault(pair => pair.Value.MemberId == memberId);
            if (slot?.Occupant == null || slot.Occupant.LobbyMemberPresent || waiting.Value == null ||
                runtime.CrossplaySeat(waiting.Key) != memberId ||
                (eosConnections.TryGetValue(waiting.Key, out var peer) && EosIdentity(peer) != memberId))
                throw new InvalidOperationException("席位或等待成员已经变化。");
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            if (runtime.SteamPeer(waiting.Key) && (!ulong.TryParse(memberId.Substring("steam:".Length), out var account) || steam?.Contains(account) != true))
                throw new InvalidOperationException("等待成员已经离开房间。");
#endif
            var seat = slot.Occupant;
            seat.OperatorId = memberId;
            seat.PlayerName = waiting.Value.PlayerName;
            seat.RoomAvatar = null;
            seat.GameStateSynchronized = false;
            seat.ContentPackHash = seat.RuleContractVersion = string.Empty;
            slot.IsUserReady = false;
            slot.ReadyConfigurationRevision = -1;
            waitingConnections.Remove(waiting.Key);
            room.WaitingMembers.Remove(waiting.Value);
            receivedProfiles.Remove(waiting.Key);
            ConnectSeat(seat, waiting.Key);
        }
        public Task<RoomConfigurationResult> ChangeConfigurationAsync(ChangeRoomConfigurationRequest r) => Send(r);
        public Task<RoomConfigurationResult> SetReadyAsync(SetRoomReadyRequest r) => Send(r);
        public Task<RoomConfigurationResult> SetSeatStatusAsync(SetRoomSeatStatusRequest r) => Send(r);
        public Task<RoomConfigurationResult> RequestSeatSwapAsync(RequestRoomSeatSwapRequest r) => Send(r);
        public Task<RoomConfigurationResult> ConfirmSeatSwapAsync(ConfirmRoomSeatSwapRequest r) => Send(r);
        public bool SupportsBots => true;
        public Task<RoomConfigurationResult> AddBotPlayerAsync(AddBotRoomPlayerRequest r) => Send(r);
        public Task<RoomConfigurationResult> RemoveBotPlayerAsync(RemoveBotRoomPlayerRequest r) => Send(r);
        public Task<RoomConfigurationResult> UpdateBotPlayerAsync(UpdateBotRoomPlayerRequest r) => Send(r);
        public Task<RoomConfigurationResult> StartConfiguredGameAsync(StartConfiguredGameRequest r) => Send(r);
        public async Task StartGameAsync()
        {
            var result = await Send(new StartConfiguredGameRequest { CommandId = Guid.NewGuid().ToString("N"),
                RoomId = room.RoomId, RequestingPlayerId = room.LocalPlayerId, ExpectedConfigurationRevision = room.Configuration.ConfigurationRevision });
            if (!result.Success) throw new InvalidOperationException(result.ReasonCode);
        }
        private async Task<RoomConfigurationResult> Send(RoomConfigurationRequest request)
        {
            if (room == null || room.LocalPlayerId <= 0 || request?.RequestingPlayerId != room.LocalPlayerId) return RoomConfigurationService.Result(room, "room_protocol_mismatch");
            var msg = RoomConfigurationMessage.Create(request, content, room.Configuration);
            if (host) return Execute(msg, room.LocalPlayerId);
            var result = await runtime.SendWaitingRoomCommandAsync(msg);
            if (result.Snapshot != null) { OnSnapshot(result.Snapshot); result.Snapshot = GetCurrentRoom(); }
            return result;
        }
        private void OnCommand(int connectionId, RoomConfigurationMessage msg)
        {
            var seat = room?.Seats.Find(s => s.TransportConnected && s.IdentityVerified && s.NetworkClientId == (ulong)connectionId);
            if (!host || seat == null) { runtime.RequestServerDisconnect(connectionId); return; }
            var result = Execute(msg, seat.PlayerId);
            runtime.SendWaitingRoomCommandReply(connectionId, new RoomConfigurationReply { CommandId = msg.ReadRequest().CommandId, Result = result });
        }
        private RoomConfigurationResult Execute(RoomConfigurationMessage msg, int player)
        {
            if (room == null || lobby.Owner != lobby.Session.LocalUserId) return RoomConfigurationService.Result(room, "not_room_host");
            if (msg.ReadRequest() is StartConfiguredGameRequest && room.Seats.Any(s => !s.IsBot && (!s.TransportConnected ||
                !runtime.IsServerClientActive((int)s.NetworkClientId) || !Confirmed((int)s.NetworkClientId))))
                return RoomConfigurationService.Result(room, "player_not_ready");
            var result = msg.Execute(room, player, rules);
            if (result.Success)
            {
                if (room.HasStarted && waitingConnections.Count > 0)
                {
                    foreach (var id in waitingConnections.Keys) runtime.RequestServerDisconnect(id);
                    waitingConnections.Clear();
                    room.WaitingMembers.Clear();
                    result.Snapshot = room.Clone();
                }
                Publish();
            }
            return result;
        }
        public void Shutdown()
        {
            if (operation == null) return;
            operation = null;
            var active = lobby;
            lobby = null;
            if (active != null) active.Changed -= OnMembership;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            SteamAvatarCache.Changed -= OnAvatarChanged;
            sentName = sentAvatar = null;
            tryingSteam = false;
            pendingSteamPeers.Clear();
            pendingFallbackVerification.Clear();
#endif
            lastProgress = string.Empty;
            receivedProfiles.Clear();
            previousSeats.Clear();
            eosConnections.Clear();
            waitingConnections.Clear();
            avatarSubscribers.Clear();
            subscribedToAvatars = false;
            if (transport != null)
            {
                transport.SeatRejected -= OnSeatRejected;
                transport.HandshakeProgress -= ReportProgress;
                transport.CheckSeat = null;
                transport = null;
            }
            if (runtime != null)
            {
                runtime.ServerClientConnected -= OnConnected;
                runtime.ServerClientDisconnected -= OnDisconnected;
                runtime.ServerIdentityRetryRequested -= OnPendingSteamRetry;
                runtime.LocalClientConnected -= OnLocalClientConnected;
                runtime.LocalClientDisconnected -= OnClientTransportDisconnected;
                runtime.ClientDisconnected -= OnTerminalDisconnect;
                runtime.WaitingRoomStateReceived -= OnSnapshot;
                runtime.WaitingRoomCommandReceived -= OnCommand;
                runtime.WaitingRoomProfileReceived -= OnProfile;
                runtime.WaitingRoomAvatarReceived -= OnAvatar;
                runtime.ShutdownNetwork();
            }
            active?.Close();
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            steam?.Dispose();
            steam = null;
#endif
            joined?.TrySetCanceled();
            joined = null; room = null; launched = false; runtime = null;
        }
        public void Dispose() { if (!disposed) Shutdown(); disposed = true; }
    }
}
#endif
