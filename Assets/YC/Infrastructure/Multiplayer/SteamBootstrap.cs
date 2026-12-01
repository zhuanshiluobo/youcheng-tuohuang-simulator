#if !UNITY_ANDROID || UNITY_EDITOR
using System;
using Steamworks;
using UnityEngine;
namespace YC.Infrastructure.Multiplayer
{
    [DefaultExecutionOrder(-25000)]
    public sealed class SteamBootstrap : MonoBehaviour
    {
        public static SteamBootstrap Instance { get; private set; }
        public static bool IsInitialized { get; private set; }
        internal ulong CrossplayLobbyId;
        internal static readonly LobbyJoinRequestInbox CrossplayInvites = new LobbyJoinRequestInbox();
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
        private Callback<GameLobbyJoinRequested_t> crossplayInvite;
        private float nextInviteProbe;
        private bool readLaunchInvite;
#endif
        public event Action<string> InitializationFailed;
        public static SteamBootstrap Ensure()
        {
            if (Instance == null)
            {
                throw new InvalidOperationException(
                    "缺少预接线的 SteamBootstrap。请重建 NetworkRuntimeRoot Prefab 并确认 StartScene 接线完整。");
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
        }
        public bool Initialize()
        {
            bool previouslyInitialized = IsInitialized;
            if (!InitializeApi()) return false;
            if (SteamUtils.GetAppID().m_AppId == SteamLobbyPolicy.AppId) return true;
            if (!previouslyInitialized) Shutdown();
            Fail("Steam 测试房间需要 AppID 480，请检查 steam_appid.txt。");
            return false;
        }
        // EOS 采用 Steam 实际启动的 AppID，正式发布时由发行商 AppID 验票。
        internal bool InitializeForEos()
        {
            try { return SteamAPI.IsSteamRunning() && InitializeApi() && SteamUser.BLoggedOn(); }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
        }

        private bool InitializeApi()
        {
            if (IsInitialized) return true;
            try
            {
                IsInitialized = SteamAPI.Init();
                if (!IsInitialized)
                {
                    Fail("Steam 初始化失败。请先启动 Steam 客户端并登录，再重新启动游戏。");
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                IsInitialized = false;
                Fail("Steam 初始化失败：" + ex.Message);
                return false;
            }
        }
        private void Update()
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            if (OnlineRoomServiceProvider.UseEos && crossplayInvite == null && Time.unscaledTime >= nextInviteProbe)
            {
                nextInviteProbe = Time.unscaledTime + 10;
                if (InitializeForEos())
                {
                    crossplayInvite = Callback<GameLobbyJoinRequested_t>.Create(v => RecordInvite(v.m_steamIDLobby.m_SteamID));
                    if (!readLaunchInvite)
                    {
                        readLaunchInvite = true;
                        var args = Environment.GetCommandLineArgs();
                        int i = Array.IndexOf(args, "+connect_lobby");
                        if (i >= 0 && i + 1 < args.Length && SteamCrossplayLobby.IsInvite(args[i + 1], out ulong id)) RecordInvite(id);
                    }
                }
            }
#endif
            if (IsInitialized) SteamAPI.RunCallbacks();
        }
        private void RecordInvite(ulong id)
        {
            if (id != 0 && id != CrossplayLobbyId) CrossplayInvites.Record(id.ToString());
        }
        // 正式退出由 MirrorNetworkRuntime 的 Application.quitting 回调按传输、SDK 的顺序释放。
        private void OnDestroy()
        {
            if (Instance == this)
            {
                Shutdown();
                Instance = null;
            }
        }
        public void Shutdown()
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            crossplayInvite?.Dispose();
            crossplayInvite = null;
#endif
            if (!IsInitialized) return;
            IsInitialized = false;
            SteamAvatarCache.Clear();
            SteamAPI.Shutdown();
        }
        private void Fail(string message)
        {
            Debug.LogWarning(message);
            InitializationFailed?.Invoke(message);
        }
    }
}
#else
namespace YC.Infrastructure.Multiplayer { public sealed class SteamBootstrap : UnityEngine.MonoBehaviour { } }
#endif
