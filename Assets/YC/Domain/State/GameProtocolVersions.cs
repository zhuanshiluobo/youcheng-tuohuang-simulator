namespace YC.Domain.State
{
    /// <summary>同一正式构建的持久化和房间边界；局部原语协议另由各执行器维护。</summary>
    public static class GameProtocolVersions
    {
        public const int Host = 5;
        public const int Journal = 5;
        public const int Runtime = 4;
        public const int Entity = 2;
        // 联机执行通道不同，不能与旧版房主结算客户端混入同一个房间。
        public const int Room = 7;
        public const string Identity = "yc.game-protocol.5.5.4.2.7";
        // 房间协议变更不改变游戏内容；保留内容指纹，避免仅因传输改动使现有存档失配。
        public const string ContentIdentity = "yc.game-protocol.5.5.4.2.6";
    }
}
