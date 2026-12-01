#if UNITY_EDITOR_WIN || (DEVELOPMENT_BUILD && UNITY_STANDALONE_WIN)
using System;
using System.Threading.Tasks;
using Epic.OnlineServices;
using Epic.OnlineServices.Lobby;
using UnityEngine;

namespace YC.Infrastructure.Multiplayer
{
    // 开发包的显式服务连通性检查。创建私有测试 Lobby 后读取成员并销毁。
    internal sealed class EosConnectionCheck : MonoBehaviour
    {
        private EosGuestSession session;
        private string stage;
        private float deadline;
        private bool finished;
        private const string Argument = "--yc-eos-check";

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void FromCommandLine()
        {
            if (Array.IndexOf(Environment.GetCommandLineArgs(), Argument) >= 0) Begin();
        }

#if UNITY_EDITOR_WIN
        // 供 Unity -batchmode -executeMethod 调用；进入 Play 后走和开发包相同的入口。
        public static void CheckInEditor()
        {
            if (!UnityEngine.Application.isBatchMode || Array.IndexOf(Environment.GetCommandLineArgs(), Argument) < 0)
                throw new InvalidOperationException("批处理检查需要 -batchmode 和 --yc-eos-check。");
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "--yc-eos-steam-check") >= 0)
                UnityEditor.SceneManagement.EditorSceneManager.OpenScene("Assets/Scenes/StartScene.unity");
            UnityEditor.EditorApplication.EnterPlaymode();
        }

        [UnityEditor.MenuItem("YC/联机测试/检查 EOS 登录和测试房间", true)]
        private static bool CanBegin() => UnityEditor.EditorApplication.isPlaying && !FindObjectOfType<EosConnectionCheck>();
        [UnityEditor.MenuItem("YC/联机测试/检查 EOS 登录和测试房间")]
#endif
        private static void Begin()
        {
            if (FindObjectOfType<EosConnectionCheck>()) return;
            var host = new GameObject(nameof(EosConnectionCheck));
            DontDestroyOnLoad(host);
            host.AddComponent<EosConnectionCheck>();
        }

        private void SetStage(string next)
        {
            stage = next;
            deadline = Time.realtimeSinceStartup + 90f;
            Debug.Log("[EOS] " + next);
        }

        private async void Start()
        {
            try
            {
                SetStage("初始化 EOS SDK");
                session = new EosGuestSession();
                SetStage("登录 EOS");
                var user = await session.LoginAsync();
                if (finished) return;
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                if (Array.IndexOf(Environment.GetCommandLineArgs(), "--yc-eos-steam-check") >= 0)
                {
                    SetStage("核对本机 Steam 会话、头像和面向 EOS 的票据");
                    ulong account = session.ProfileSteamId;
                    if (account == 0 || string.IsNullOrEmpty(Steamworks.SteamFriends.GetPersonaName()))
                        throw new InvalidOperationException("未读到已登录的 Steam 玩家。");
                    using (var ticket = new EosSteamTicket()) await ticket.ReadAsync();
                    for (int i = 0; !finished && i < 100 && SteamAvatarCache.GetThumbnail(account) == null; i++) await Task.Delay(100);
                    if (finished) return;
                    if (RoomSteamProfile.DecodeAvatar(SteamAvatarCache.GetThumbnail(account)) == null)
                        throw new InvalidOperationException("未能读取 Steam 玩家头像。");
                    Debug.Log("[EOS] 已取得本机 Steam 昵称、头像和登录票据，AppID=" + Steamworks.SteamUtils.GetAppID().m_AppId);
                }
#endif
                SetStage("EOS 身份已验证，正在创建私有测试房间");
                var lobbies = session.Platform.GetLobbyInterface();
                var options = new CreateLobbyOptions
                {
                    LocalUserId = user, MaxLobbyMembers = 2, PermissionLevel = LobbyPermissionLevel.Inviteonly,
                    BucketId = "NoMadCity-Crossplay-Test", DisableHostMigration = true
                };
                var created = new TaskCompletionSource<CreateLobbyCallbackInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
                lobbies.CreateLobby(ref options, null, (ref CreateLobbyCallbackInfo info) => created.TrySetResult(info));
                var room = await created.Task;
                if (finished) return;
                EosGuestSession.Require(room.ResultCode, "创建测试房间");
                try
                {
                    SetStage("核对测试房间房主和成员");
                    var copy = new CopyLobbyDetailsHandleOptions { LocalUserId = user, LobbyId = room.LobbyId };
                    EosGuestSession.Require(lobbies.CopyLobbyDetailsHandle(ref copy, out var details), "读取测试房间");
                    try
                    {
                        var owner = new LobbyDetailsGetLobbyOwnerOptions();
                        var count = new LobbyDetailsGetMemberCountOptions();
                        var member = new LobbyDetailsGetMemberByIndexOptions { MemberIndex = 0 };
                        if (details.GetLobbyOwner(ref owner) != user || details.GetMemberCount(ref count) != 1
                            || details.GetMemberByIndex(ref member) != user)
                            throw new InvalidOperationException("测试房间的房主或成员与当前 EOS 玩家不一致。");
                    }
                    finally { details.Release(); }
                }
                finally
                {
                    SetStage("销毁本次测试房间");
                    var destroy = new DestroyLobbyOptions { LocalUserId = user, LobbyId = room.LobbyId };
                    var destroyed = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
                    lobbies.DestroyLobby(ref destroy, null, (ref DestroyLobbyCallbackInfo info) => destroyed.TrySetResult(info.ResultCode));
                    EosGuestSession.Require(await destroyed.Task, "销毁测试房间");
                }
                if (!finished) Finish(true, "EOS 登录、房主与成员校验、测试房间清理均成功。");
            }
            catch (Exception error) { if (!finished) Finish(false, error.Message); }
        }

        private void Update()
        {
            if (finished) return;
            session?.Platform?.Tick();
            if (Time.realtimeSinceStartup > deadline) Finish(false, stage + "超时。");
        }

        private void Finish(bool success, string message)
        {
            finished = true;
            if (success) Debug.Log("[EOS] " + message);
            else Debug.LogError("[EOS] " + message);
#if UNITY_EDITOR_WIN
            if (UnityEngine.Application.isBatchMode)
            {
                session?.Dispose();
                UnityEditor.EditorApplication.Exit(success ? 0 : 1);
            }
#else
            UnityEngine.Application.Quit(success ? 0 : 1);
#endif
            Destroy(gameObject);
        }

        private void OnDestroy()
        {
            finished = true;
            session?.Dispose();
        }
    }
}
#endif
