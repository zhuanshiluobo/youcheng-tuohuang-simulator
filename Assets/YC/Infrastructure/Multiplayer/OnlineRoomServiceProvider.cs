namespace YC.Infrastructure.Multiplayer
{
    public static class OnlineRoomServiceProvider
    {
        public static bool UseEos
        {
            get
            {
#if UNITY_ANDROID && !UNITY_EDITOR
                return !LocalMirrorTestMode.IsEnabled;
#elif UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                return !LocalMirrorTestMode.IsEnabled && (System.Array.IndexOf(System.Environment.GetCommandLineArgs(), "--yc-eos") >= 0 ||
                    System.IO.File.Exists(System.IO.Path.Combine(UnityEngine.Application.streamingAssetsPath, "eos-default.txt")));
#else
                return false;
#endif
            }
        }
        private static IOnlineRoomService active;
        private static IRoomContentCapabilityProvider contentCapabilities;
        public static IRoomContentCapabilityProvider ContentCapabilities =>
            contentCapabilities ?? (contentCapabilities = new BasicRoomContentCapabilityProvider());

        public static IOnlineRoomService GetOrCreate()
        {
            var wantsLocal = LocalMirrorTestMode.IsEnabled;
            if (active != null && (active is LocalMirrorRoomService) == wantsLocal) return active;

            active?.Dispose();
            active = wantsLocal
                ? (IOnlineRoomService)new LocalMirrorRoomService()
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
                : new RoomSessionService(ContentCapabilities, CreateNetworkBackend, UseEos ? SteamBootstrap.CrossplayInvites : null);
#else
                : new RoomSessionService(ContentCapabilities, CreateNetworkBackend);
#endif
            return active;
        }

        private static IOnlineRoomService CreateNetworkBackend()
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            if (UseEos) return new EosRoomService(ContentCapabilities);
#endif
#if UNITY_ANDROID && !UNITY_EDITOR
            return new EosRoomService(ContentCapabilities);
#else
            return new SteamRoomService();
#endif
        }

        public static IOnlineRoomService GetActive() => active;

        public static void ShutdownActive() => active?.Shutdown();

        public static void DisposeActive()
        {
            active?.Dispose();
            active = null;
        }
    }
}
