#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN || UNITY_ANDROID
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Epic.OnlineServices;
using Epic.OnlineServices.Lobby;
using UnityEngine;

namespace YC.Infrastructure.Multiplayer
{
    internal sealed class EosLobby
    {
        private const string BucketPrefix = "NoMadCity-Mirror-";
        internal static readonly string Bucket = BucketPrefix + "Room-" +
            RoomState.CurrentProtocolVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);
        // 四个游戏席位之外留出接入名额，让正在握手的设备可以并行连接房主。
        internal const uint AdmissionCapacity = 8;
        internal bool UsesSeatAdmission { get; private set; }
        internal EosGuestSession Session { get; }
        internal string Id { get; private set; }
        internal ProductUserId Owner { get; private set; }
        private readonly EosLobbyRoster<ProductUserId> roster = new EosLobbyRoster<ProductUserId>();
        internal HashSet<ProductUserId> Members => roster.Members;
        internal event Action Changed;
        private readonly LobbyInterface api;
        private ulong membershipNotification;
        private bool membershipEnded;
        private bool closing;
        private readonly bool host;

        internal EosLobby(EosGuestSession session, bool host)
        {
            Session = session;
            this.host = host;
            api = session.Platform.GetLobbyInterface();
        }

        internal async Task OpenAsync(string roomId)
        {
            var user = await Session.LoginAsync();
            if (closing) throw new OperationCanceledException();
            var opened = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (host)
            {
                var options = new CreateLobbyOptions { LocalUserId = user, MaxLobbyMembers = AdmissionCapacity,
                    BucketId = Bucket, PermissionLevel = LobbyPermissionLevel.Joinviapresence,
                    DisableHostMigration = true };
                api.CreateLobby(ref options, null, (ref CreateLobbyCallbackInfo info) => CompleteOpen(opened, info.ResultCode, info.LobbyId));
            }
            else
            {
                FindAndJoin(roomId, user, opened);
            }
            if (await Task.WhenAny(opened.Task, Task.Delay(EosMirrorTransport.ConnectionTimeoutMs)) != opened.Task)
            {
                Close();
                throw new TimeoutException("EOS 房间请求超时。");
            }
            await opened.Task;
            if (closing) throw new OperationCanceledException();
            var notify = new AddNotifyLobbyMemberStatusReceivedOptions();
            membershipNotification = api.AddNotifyLobbyMemberStatusReceived(ref notify, null, OnMemberChanged);
            if (membershipNotification == 0) throw new InvalidOperationException("无法订阅 EOS 房间成员变化。");
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                if (closing) throw new OperationCanceledException();
                if (membershipEnded) throw new InvalidOperationException("已离开 EOS 房间。");
                if (TryReadRoster()) break;
                if (elapsed.ElapsedMilliseconds >= EosMirrorTransport.ConnectionTimeoutMs)
                    throw new TimeoutException("等待 EOS 确认大厅成员超时。");
                await Task.Delay(500);
            }
        }

        internal static void VerifyRoom(string expectedId, string actualId, string bucket)
        {
            if (actualId != expectedId || bucket == null || !bucket.StartsWith(BucketPrefix, StringComparison.Ordinal))
                throw new InvalidOperationException("房间号与当前游戏不匹配。");
            if (bucket != Bucket)
                throw new InvalidOperationException("房主与当前客户端的联机版本不兼容，请双方更新到同一版本后重新建房。");
        }

        private void FindAndJoin(string roomId, ProductUserId user, TaskCompletionSource<string> opened)
        {
            var create = new CreateLobbySearchOptions { MaxResults = 1 };
            EosGuestSession.Require(api.CreateLobbySearch(ref create, out var search), "创建房间查询");
            var byId = new LobbySearchSetLobbyIdOptions { LobbyId = roomId };
            var result = search.SetLobbyId(ref byId);
            if (result != Result.Success) { search.Release(); EosGuestSession.Require(result, "设置房间号"); }
            var find = new LobbySearchFindOptions { LocalUserId = user };
            search.Find(ref find, null, (ref LobbySearchFindCallbackInfo found) =>
            {
                try
                {
                    if (closing) { opened.TrySetCanceled(); return; }
                    EosGuestSession.Require(found.ResultCode, "查找 EOS 房间");
                    var first = new LobbySearchCopySearchResultByIndexOptions { LobbyIndex = 0 };
                    EosGuestSession.Require(search.CopySearchResultByIndex(ref first, out var details), "按房间号读取 EOS 房间");
                    try
                    {
                        var read = new LobbyDetailsCopyInfoOptions();
                        EosGuestSession.Require(details.CopyInfo(ref read, out var info), "核验 EOS 房间");
                        VerifyRoom(roomId, info?.LobbyId, info?.BucketId);
                        var join = new JoinLobbyOptions { LocalUserId = user, LobbyDetailsHandle = details };
                        api.JoinLobby(ref join, null, (ref JoinLobbyCallbackInfo reply) => CompleteOpen(opened, reply.ResultCode, reply.LobbyId));
                    }
                    finally { details.Release(); }
                }
                catch (Exception error) { opened.TrySetException(error); }
                finally { search.Release(); }
            });
        }

        private void CompleteOpen(TaskCompletionSource<string> done, Result result, string id)
        {
            if (result == Result.LobbyTooManyPlayers)
            { done.TrySetException(new InvalidOperationException("EOS 大厅接入名额暂时用尽，请稍后重试。")); return; }
            if (result != Result.Success) { done.TrySetException(new InvalidOperationException("EOS 房间操作失败（" + result + "）。")); return; }
            if (closing) { Release(id); done.TrySetCanceled(); return; }
            Id = id;
            done.TrySetResult(id);
        }

        private void OnMemberChanged(ref LobbyMemberStatusReceivedCallbackInfo info)
        {
            if (closing || (string)info.LobbyId != Id) return;
            // SDK 的成员事件比缓存的大厅详情更新。读取失败不能被当成全员离房。
            switch (info.CurrentStatus)
            {
                case LobbyMemberStatus.Joined:
                    if (info.TargetUserId == null) return;
                    roster.MemberChanged(info.TargetUserId, true);
                    break;
                case LobbyMemberStatus.Closed:
                    membershipEnded = true;
                    Members.Clear();
                    break;
                case LobbyMemberStatus.Left:
                case LobbyMemberStatus.Disconnected:
                case LobbyMemberStatus.Kicked:
                    if (info.TargetUserId == null) return;
                    if (info.TargetUserId == Session.LocalUserId || info.TargetUserId == Owner) membershipEnded = true;
                    roster.MemberChanged(info.TargetUserId, false);
                    break;
                default:
                    return;
            }
            Changed?.Invoke();
        }

        // 成员通知可能晚于 P2P 请求。补读只补入已获 EOS 核验的成员，离开/踢出通知优先于缓存。
        internal bool TryReadRoster()
        {
            if (closing || membershipEnded || Id == null) return false;
            var options = new CopyLobbyDetailsHandleOptions { LobbyId = Id, LocalUserId = Session.LocalUserId };
            if (api.CopyLobbyDetailsHandle(ref options, out var details) != Result.Success) return false;
            try
            {
                var infoOptions = new LobbyDetailsCopyInfoOptions();
                if (details.CopyInfo(ref infoOptions, out var info) != Result.Success || info == null) return false;
                if ((string)info.Value.BucketId != Bucket || (string)info.Value.LobbyId != Id) return false;
                var ownerOptions = new LobbyDetailsGetLobbyOwnerOptions();
                var owner = details.GetLobbyOwner(ref ownerOptions);
                if (owner == null || (Owner != null && owner != Owner)) return false;
                var members = new HashSet<ProductUserId>();
                var countOptions = new LobbyDetailsGetMemberCountOptions();
                var count = details.GetMemberCount(ref countOptions);
                for (uint i = 0; i < count; i++)
                {
                    var member = new LobbyDetailsGetMemberByIndexOptions { MemberIndex = i };
                    var user = details.GetMemberByIndex(ref member);
                    if (user == null || !members.Add(user)) return false;
                }
                var previousCount = Members.Count;
                if (!roster.TryMerge(members, owner, Session.LocalUserId)) return false;
                Owner = owner;
                UsesSeatAdmission = info.Value.MaxMembers == AdmissionCapacity;
                if (Members.Count != previousCount) Changed?.Invoke();
                return true;
            }
            finally { details.Release(); }
        }

        internal void Close()
        {
            if (closing) return;
            closing = true;
            if (membershipNotification != 0) api.RemoveNotifyLobbyMemberStatusReceived(membershipNotification);
            if (Id != null) Release(Id);
            Id = null;
            Members.Clear();
        }

        private void Release(string id)
        {
            if (Session.Platform == null) return;
            if (host)
            {
                var options = new DestroyLobbyOptions { LocalUserId = Session.LocalUserId, LobbyId = id };
                api.DestroyLobby(ref options, null, (ref DestroyLobbyCallbackInfo info) => LogRelease(info.ResultCode));
            }
            else
            {
                var options = new LeaveLobbyOptions { LocalUserId = Session.LocalUserId, LobbyId = id };
                api.LeaveLobby(ref options, null, (ref LeaveLobbyCallbackInfo info) => LogRelease(info.ResultCode));
            }
        }
        private static void LogRelease(Result result)
        {
            if (result != Result.Success && result != Result.NotFound) Debug.LogWarning("[EOS] 退出房间返回 " + result);
        }
    }
}
#endif
