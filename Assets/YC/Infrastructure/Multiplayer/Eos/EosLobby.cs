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
        private const int MaxFindJoinAttempts = 4;
        private static readonly int[] FindJoinRetryDelaysMs = { 600, 1000, 1500 };
        private ulong membershipNotification;
        private bool membershipEnded;
        private bool closing;
        private bool refreshingRoster;
        private readonly bool host;
        // 关闭房间时立即结束所有挂起等待，点“返回”无需等满登录/建房/查房超时。
        private readonly TaskCompletionSource<bool> closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Windows 房主的 Steam 大厅号；移动端或未开启 Steam 的房主写 none，供客人竞速发现时 0ms 短路 Steam 盲搜。
        internal const string HostSteamLobbyKey = "nmc_host_steam";
        internal const string NoSteamLobby = "none";

        internal EosLobby(EosGuestSession session, bool host)
        {
            Session = session;
            this.host = host;
            api = session.Platform.GetLobbyInterface();
        }

        internal async Task OpenAsync(string roomId, Action<string> progress = null)
        {
            progress?.Invoke("正在登录 EOS 联机服务…");
            var login = Session.LoginAsync();
            if (await Task.WhenAny(login, closed.Task) != login) throw new OperationCanceledException();
            var user = await login;
            if (closing) throw new OperationCanceledException();
            progress?.Invoke(host ? "正在创建 EOS 房间…" : "正在查找并加入 EOS 房间…");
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
                _ = FindAndJoinWithRetryAsync(roomId, user, opened, progress);
            }
            if (await Task.WhenAny(opened.Task, Task.Delay(EosMirrorTransport.LobbyOpenTimeoutMs), closed.Task) != opened.Task)
            {
                if (closing) throw new OperationCanceledException();
                Close();
                throw new TimeoutException(host ? "创建 EOS 房间超时，请检查网络后重试。" : "查找或加入 EOS 房间超时，请核对房间号并检查网络。");
            }
            await opened.Task;
            if (closing) throw new OperationCanceledException();
            var notify = new AddNotifyLobbyMemberStatusReceivedOptions();
            membershipNotification = api.AddNotifyLobbyMemberStatusReceived(ref notify, null, OnMemberChanged);
            if (membershipNotification == 0) throw new InvalidOperationException("无法订阅 EOS 房间成员变化。");
            progress?.Invoke("正在同步 EOS 房间成员…");
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                if (closing) throw new OperationCanceledException();
                if (membershipEnded) throw new InvalidOperationException("已离开 EOS 房间。");
                if (TryReadRoster()) break;
                if (elapsed.ElapsedMilliseconds >= EosMirrorTransport.LobbyOpenTimeoutMs)
                    throw new TimeoutException("等待 EOS 确认大厅成员超时。");
                await Task.WhenAny(Task.Delay(150), closed.Task);
            }
        }

        internal void PublishHostSteamLobby(ulong steamLobby)
        {
            if (!host || closing || Id == null || Session.Platform == null) return;
            string value = steamLobby == 0 ? NoSteamLobby : steamLobby.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var options = new UpdateLobbyModificationOptions { LobbyId = Id, LocalUserId = Session.LocalUserId };
            var result = api.UpdateLobbyModification(ref options, out var modification);
            if (result != Result.Success || modification == null)
            {
                Debug.LogWarning("[EOS] 无法发布房主 Steam 入口属性：" + result);
                return;
            }
            try
            {
                var attribute = new LobbyModificationAddAttributeOptions
                {
                    Attribute = new AttributeData { Key = HostSteamLobbyKey, Value = value },
                    Visibility = LobbyAttributeVisibility.Public
                };
                result = modification.AddAttribute(ref attribute);
                if (result != Result.Success)
                {
                    Debug.LogWarning("[EOS] 无法写入房主 Steam 入口属性：" + result);
                    return;
                }
                var update = new UpdateLobbyOptions { LobbyModificationHandle = modification };
                api.UpdateLobby(ref update, null, (ref UpdateLobbyCallbackInfo info) =>
                {
                    if (info.ResultCode != Result.Success) Debug.LogWarning("[EOS] 房主 Steam 入口属性未生效：" + info.ResultCode);
                });
            }
            finally { modification.Release(); }
        }

        // 只查询不加入：读取房主公开的 Steam 入口属性。属性缺失（旧版房主或尚未写入）与任何失败均返回 null（未知）。
        internal static async Task<string> ProbeHostSteamLobbyAsync(EosGuestSession session, string roomId)
        {
            try
            {
                if (session?.Platform == null || string.IsNullOrWhiteSpace(roomId)) return null;
                var user = await session.LoginAsync();
                if (session.Platform == null || user == null) return null;
                var api = session.Platform.GetLobbyInterface();
                var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                var create = new CreateLobbySearchOptions { MaxResults = 1 };
                if (api.CreateLobbySearch(ref create, out var search) != Result.Success || search == null) return null;
                var byId = new LobbySearchSetLobbyIdOptions { LobbyId = roomId };
                if (search.SetLobbyId(ref byId) != Result.Success) { search.Release(); return null; }
                var find = new LobbySearchFindOptions { LocalUserId = user };
                search.Find(ref find, null, (ref LobbySearchFindCallbackInfo found) =>
                {
                    try { done.TrySetResult(found.ResultCode == Result.Success ? ReadHostSteamLobby(search, roomId) : null); }
                    catch (Exception) { done.TrySetResult(null); }
                    finally { search.Release(); }
                });
                return await done.Task;
            }
            catch (Exception error)
            {
                Debug.Log("[EOS] 房主 Steam 入口探测未完成：" + error.Message);
                return null;
            }
        }

        private static string ReadHostSteamLobby(LobbySearch search, string roomId)
        {
            var first = new LobbySearchCopySearchResultByIndexOptions { LobbyIndex = 0 };
            if (search.CopySearchResultByIndex(ref first, out var details) != Result.Success || details == null) return null;
            try
            {
                var read = new LobbyDetailsCopyInfoOptions();
                if (details.CopyInfo(ref read, out var info) != Result.Success || info == null ||
                    (string)info.Value.LobbyId != roomId || (string)info.Value.BucketId != Bucket) return null;
                var key = new LobbyDetailsCopyAttributeByKeyOptions { AttrKey = HostSteamLobbyKey };
                if (details.CopyAttributeByKey(ref key, out var attribute) != Result.Success || attribute == null ||
                    attribute.Value.Data == null) return null;
                var utf8 = attribute.Value.Data.Value.Value.AsUtf8;
                string value = ReferenceEquals(utf8, null) ? null : (string)utf8;
                return string.IsNullOrEmpty(value) ? null : value;
            }
            finally { details.Release(); }
        }

        internal static void VerifyRoom(string expectedId, string actualId, string bucket)
        {
            if (actualId != expectedId || bucket == null || !bucket.StartsWith(BucketPrefix, StringComparison.Ordinal))
                throw new InvalidOperationException("房间号与当前游戏不匹配。");
            if (bucket != Bucket)
                throw new InvalidOperationException("房主与当前客户端的联机版本不兼容，请双方更新到同一版本后重新建房。");
        }

        internal static bool IsTransientLobbyFindError(Result code) =>
            code == Result.NotFound || code == Result.TimedOut || code == Result.NoConnection ||
            code == Result.TooManyRequests || code == Result.ServiceFailure || code == Result.UnexpectedError ||
            code == Result.OperationWillRetry;

        private async Task FindAndJoinWithRetryAsync(string roomId, ProductUserId user, TaskCompletionSource<string> opened, Action<string> progress)
        {
            for (int attempt = 1; attempt <= MaxFindJoinAttempts; attempt++)
            {
                if (closing || opened.Task.IsCompleted) return;
                if (attempt > 1) progress?.Invoke($"正在重试查找 EOS 房间（第 {attempt}/{MaxFindJoinAttempts} 次）…");
                var single = new TaskCompletionSource<(Result code, string id, Exception fatal)>(TaskCreationOptions.RunContinuationsAsynchronously);
                FindAndJoinOnce(roomId, user, single);
                if (await Task.WhenAny(single.Task, closed.Task) != single.Task)
                {
                    opened.TrySetCanceled();
                    return;
                }
                var (code, id, fatal) = await single.Task;
                if (closing)
                {
                    if (code == Result.Success && !string.IsNullOrEmpty(id)) Release(id);
                    opened.TrySetCanceled();
                    return;
                }
                if (fatal != null) { opened.TrySetException(fatal); return; }
                if (code == Result.Success)
                {
                    CompleteOpen(opened, code, id);
                    return;
                }
                if (attempt < MaxFindJoinAttempts && IsTransientLobbyFindError(code))
                {
                    int delay = FindJoinRetryDelaysMs[Math.Min(attempt - 1, FindJoinRetryDelaysMs.Length - 1)];
                    Debug.LogWarning($"[EOS] 查找/加入房间第 {attempt} 次返回 {code}，{delay}ms 后重试 房间={roomId}");
                    if (await Task.WhenAny(Task.Delay(delay), closed.Task) == closed.Task)
                    {
                        opened.TrySetCanceled();
                        return;
                    }
                    continue;
                }
                CompleteOpen(opened, code, id);
                return;
            }
        }

        private void FindAndJoinOnce(string roomId, ProductUserId user, TaskCompletionSource<(Result code, string id, Exception fatal)> single)
        {
            var create = new CreateLobbySearchOptions { MaxResults = 1 };
            var createResult = api.CreateLobbySearch(ref create, out var search);
            if (createResult != Result.Success || search == null)
            {
                single.TrySetResult((createResult, null, null));
                return;
            }
            var byId = new LobbySearchSetLobbyIdOptions { LobbyId = roomId };
            var setResult = search.SetLobbyId(ref byId);
            if (setResult != Result.Success)
            {
                search.Release();
                single.TrySetResult((setResult, null, null));
                return;
            }
            var find = new LobbySearchFindOptions { LocalUserId = user };
            search.Find(ref find, null, (ref LobbySearchFindCallbackInfo found) =>
            {
                try
                {
                    if (closing) { single.TrySetCanceled(); return; }
                    if (found.ResultCode != Result.Success)
                    {
                        single.TrySetResult((found.ResultCode, null, null));
                        return;
                    }
                    var first = new LobbySearchCopySearchResultByIndexOptions { LobbyIndex = 0 };
                    var copyResult = search.CopySearchResultByIndex(ref first, out var details);
                    if (copyResult != Result.Success || details == null)
                    {
                        single.TrySetResult((copyResult == Result.Success ? Result.NotFound : copyResult, null, null));
                        return;
                    }
                    try
                    {
                        var read = new LobbyDetailsCopyInfoOptions();
                        var infoResult = details.CopyInfo(ref read, out var info);
                        if (infoResult != Result.Success || info == null)
                        {
                            single.TrySetResult((infoResult == Result.Success ? Result.NotFound : infoResult, null, null));
                            return;
                        }
                        VerifyRoom(roomId, info?.LobbyId, info?.BucketId);
                        var join = new JoinLobbyOptions { LocalUserId = user, LobbyDetailsHandle = details };
                        api.JoinLobby(ref join, null, (ref JoinLobbyCallbackInfo reply) =>
                            single.TrySetResult((reply.ResultCode, reply.LobbyId, null)));
                    }
                    finally { details.Release(); }
                }
                catch (Exception error) { single.TrySetResult((Result.UnexpectedError, null, error)); }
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
            if (api.CopyLobbyDetailsHandle(ref options, out var details) != Result.Success || details == null) return false;
            try { return MergeDetails(details); }
            finally { details.Release(); }
        }

        // 当成员加入通知丢失或严重延迟时，向 EOS 服务端主动拉取一次本房间最新成员列表，避免房主本地缓存陈旧导致客人席位确认超时。
        internal void TryRefreshRosterFromServer()
        {
            if (closing || membershipEnded || refreshingRoster || Id == null || Session.Platform == null || Session.LocalUserId == null) return;
            var create = new CreateLobbySearchOptions { MaxResults = 1 };
            if (api.CreateLobbySearch(ref create, out var search) != Result.Success || search == null) return;
            var byId = new LobbySearchSetLobbyIdOptions { LobbyId = Id };
            if (search.SetLobbyId(ref byId) != Result.Success) { search.Release(); return; }
            refreshingRoster = true;
            var find = new LobbySearchFindOptions { LocalUserId = Session.LocalUserId };
            search.Find(ref find, null, (ref LobbySearchFindCallbackInfo found) =>
            {
                refreshingRoster = false;
                try
                {
                    if (closing || membershipEnded || found.ResultCode != Result.Success) return;
                    var first = new LobbySearchCopySearchResultByIndexOptions { LobbyIndex = 0 };
                    if (search.CopySearchResultByIndex(ref first, out var details) != Result.Success || details == null) return;
                    try { MergeDetails(details); }
                    finally { details.Release(); }
                }
                finally { search.Release(); }
            });
        }

        private bool MergeDetails(LobbyDetails details)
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

        internal void Close()
        {
            if (closing) return;
            closing = true;
            closed.TrySetResult(true);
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
