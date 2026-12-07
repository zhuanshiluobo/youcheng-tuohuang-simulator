using YC.Domain.State;

namespace YC.Domain.Presentation
{
    /// <summary>全工程唯一缺省玩家名与显示名解析器，消除各模块“玩家1/玩家 1/P1/Player 2”分裂。</summary>
    public static class PlayerDisplayNameResolver
    {
        public const string DefaultPlayerFormat = "玩家{0}";
        public const string DefaultBotFormat = "人机{0}";
        public const string FallbackPlayerLabel = "玩家";
        public const string FallbackHostLabel = "房主";

        public static string FormatDefault(int playerId)
        {
            return playerId > 0 ? "玩家" + playerId : FallbackPlayerLabel;
        }

        public static string FormatBot(int seatNumber)
        {
            return seatNumber > 0 ? "人机" + seatNumber : "人机";
        }

        public static string Resolve(int playerId, string configuredName)
        {
            return !string.IsNullOrWhiteSpace(configuredName) ? configuredName.Trim() : FormatDefault(playerId);
        }

        public static string Resolve(PlayerState player, int fallbackPlayerId = 0)
        {
            if (player == null)
            {
                return FormatDefault(fallbackPlayerId);
            }

            return Resolve(player.PlayerId > 0 ? player.PlayerId : fallbackPlayerId, player.Name);
        }
    }
}
