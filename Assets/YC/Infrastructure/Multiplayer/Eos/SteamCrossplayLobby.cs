#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
using System;
using System.Threading.Tasks;
using Steamworks;

namespace YC.Infrastructure.Multiplayer
{
    // Steam 大厅只做发现、邀请和成员身份核对。房间状态始终由同一个 Mirror 房主管理。
    internal sealed class SteamCrossplayLobby : IDisposable
    {
        private const string RoomKey = "nomad_eos_room";
        private const string ProtocolKey = "nomad_dual_transport";
        private const string OwnerKey = "nomad_dual_owner";
        private static string Protocol => "1." + RoomState.CurrentProtocolVersion;
        private CSteamID lobby;
        private bool closed;
        internal string RoomId { get; private set; }
        internal ulong Owner { get; private set; }
        internal ulong Local => SteamUser.GetSteamID().m_SteamID;
        internal bool Joined => lobby.IsValid() && Owner != 0 && RoomId != null && !closed;
        internal bool OwnerPresent => Joined && SteamMatchmaking.GetLobbyOwner(lobby).m_SteamID == Owner;
        internal ulong LobbyId => lobby.m_SteamID;
        internal static bool Available => SteamBootstrap.Instance != null && SteamBootstrap.Instance.InitializeForEos();

        internal async Task CreateAsync(string roomId)
        {
            var created = await Await<LobbyCreated_t>(SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypePublic, 8),
                v => v.m_eResult == EResult.k_EResultOK ? v.m_ulSteamIDLobby : 0);
            if (created.m_eResult != EResult.k_EResultOK) throw new InvalidOperationException("Steam 建房失败：" + created.m_eResult);
            lobby = new CSteamID(created.m_ulSteamIDLobby);
            Owner = Local;
            if (!SteamMatchmaking.SetLobbyData(lobby, RoomKey, roomId) ||
                !SteamMatchmaking.SetLobbyData(lobby, OwnerKey, Local.ToString()) ||
                !SteamMatchmaking.SetLobbyData(lobby, ProtocolKey, Protocol))
                throw new InvalidOperationException("Steam 房间信息发布失败。");
            RoomId = roomId;
        }

        internal static bool IsInvite(string input, out ulong id) =>
            ulong.TryParse(input, out id) && new CSteamID(id).IsLobby();

        internal async Task JoinAsync(string input)
        {
            bool invite = IsInvite(input, out ulong id);
            if (!invite)
            {
                SteamMatchmaking.AddRequestLobbyListDistanceFilter(ELobbyDistanceFilter.k_ELobbyDistanceFilterWorldwide);
                SteamMatchmaking.AddRequestLobbyListStringFilter(RoomKey, input, ELobbyComparison.k_ELobbyComparisonEqual);
                SteamMatchmaking.AddRequestLobbyListStringFilter(ProtocolKey, Protocol, ELobbyComparison.k_ELobbyComparisonEqual);
                SteamMatchmaking.AddRequestLobbyListResultCountFilter(1);
                var found = await Await<LobbyMatchList_t>(SteamMatchmaking.RequestLobbyList());
                if (found.m_nLobbiesMatching == 0) throw new InvalidOperationException("未发现这个房间的 Steam 入口。");
                id = SteamMatchmaking.GetLobbyByIndex(0).m_SteamID;
            }
            var target = new CSteamID(id);
            if (invite && string.IsNullOrEmpty(SteamMatchmaking.GetLobbyData(target, ProtocolKey)))
                await ReadInvitation(target);
            if (SteamMatchmaking.GetLobbyData(target, ProtocolKey) == Protocol)
            {
                RoomId = SteamMatchmaking.GetLobbyData(target, RoomKey);
                if (SteamMatchmaking.GetLobbyData(target, OwnerKey) == Local.ToString())
                    throw new InvalidOperationException("两端使用同一 Steam 账号。");
            }
            var enter = await Await<LobbyEnter_t>(SteamMatchmaking.JoinLobby(target), v =>
                v.m_EChatRoomEnterResponse == (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess ? v.m_ulSteamIDLobby : 0);
            if (enter.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
                throw new InvalidOperationException("Steam 未能加入受邀大厅。");
            lobby = new CSteamID(enter.m_ulSteamIDLobby);
            string code = SteamMatchmaking.GetLobbyData(lobby, RoomKey);
            if (lobby != target || SteamMatchmaking.GetLobbyData(lobby, ProtocolKey) != Protocol ||
                string.IsNullOrEmpty(code) || (!invite && code != input))
                throw new InvalidOperationException("Steam 邀请与当前游戏房间不匹配。");
            ulong owner = SteamMatchmaking.GetLobbyOwner(lobby).m_SteamID;
            if (owner == 0 || owner == Local) throw new InvalidOperationException("Steam 房主身份无效。");
            Owner = owner;
            RoomId = code;
        }

        private async Task ReadInvitation(CSteamID target)
        {
            var updated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var callback = Callback<LobbyDataUpdate_t>.Create(v =>
            {
                if (v.m_ulSteamIDLobby == target.m_SteamID && v.m_ulSteamIDMember == target.m_SteamID)
                    updated.TrySetResult(v.m_bSuccess != 0);
            });
            if (SteamMatchmaking.RequestLobbyData(target))
                await Task.WhenAny(updated.Task, Task.Delay(5000));
            if (closed) throw new OperationCanceledException();
        }

        internal bool Contains(ulong account)
        {
            if (!OwnerPresent) return false;
            int count = SteamMatchmaking.GetNumLobbyMembers(lobby);
            for (int i = 0; i < count; i++)
                if (SteamMatchmaking.GetLobbyMemberByIndex(lobby, i).m_SteamID == account) return true;
            return false;
        }
        internal void Invite() => SteamFriends.ActivateGameOverlayInviteDialog(lobby);
        internal void PublishEosIdentity(string puid) => SteamMatchmaking.SetLobbyMemberData(lobby, "nomad_eos_user", puid);
        internal bool MatchesEos(ulong account, string puid) => Contains(account) &&
            SteamMatchmaking.GetLobbyMemberData(lobby, new CSteamID(account), "nomad_eos_user") == puid;

        private async Task<T> Await<T>(SteamAPICall_t call, Func<T, ulong> entered = null) where T : struct
        {
            if (call == SteamAPICall_t.Invalid) throw new InvalidOperationException("Steam 大厅请求未发出。");
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool expired = false;
            CallResult<T> callback = null;
            callback = CallResult<T>.Create((value, failed) =>
            {
                callback.Dispose();
                if (expired || closed)
                {
                    ulong stale = failed ? 0 : entered?.Invoke(value) ?? 0;
                    if (stale != 0 && !IsCurrentLobby(stale)) SteamMatchmaking.LeaveLobby(new CSteamID(stale));
                    completion.TrySetCanceled();
                }
                else if (failed) completion.TrySetException(new InvalidOperationException("Steam 大厅请求失败。"));
                else completion.TrySetResult(value);
            });
            callback.Set(call);
            if (await Task.WhenAny(completion.Task, Task.Delay(5000)) != completion.Task)
            {
                expired = true;
                if (entered == null) callback.Dispose();
                throw new TimeoutException("Steam 大厅请求超时。");
            }
            var result = await completion.Task;
            if (closed)
            {
                ulong stale = entered?.Invoke(result) ?? 0;
                if (stale != 0 && !IsCurrentLobby(stale)) SteamMatchmaking.LeaveLobby(new CSteamID(stale));
                throw new OperationCanceledException();
            }
            return result;
        }
        private static bool IsCurrentLobby(ulong id) => SteamBootstrap.Instance?.CrossplayLobbyId == id;

        public void Dispose()
        {
            closed = true;
            if (lobby.IsValid() && SteamBootstrap.IsInitialized) SteamMatchmaking.LeaveLobby(lobby);
            if (SteamBootstrap.Instance != null && IsCurrentLobby(lobby.m_SteamID)) SteamBootstrap.Instance.CrossplayLobbyId = 0;
            lobby = CSteamID.Nil;
        }
    }
}
#endif
