using System;
using YC.Domain.Rules;

namespace YC.Application.Sessions
{
    public enum LaunchMode
    {
        Local,
        Host,
        Client
    }

    [Serializable]
    public sealed class PlayerSeat
    {
        public int PlayerId;
        public ulong SteamId;
        public ulong NetworkClientId;
        public string OperatorId = string.Empty; // 本地测试后端的稳定用户标识，不是连接票据。
        public string PlayerName = string.Empty;
        // 仅房间展示，固定 32×32 RGBA 缩略图，不作为身份或存档字段。
        [Newtonsoft.Json.JsonIgnore]
        public string RoomAvatar;
        public PlayerColor Color;
        public bool LobbyMemberPresent;
        public bool TransportConnected;
        public bool IdentityVerified;
        public bool GameStateSynchronized;
        public bool IsReady;
        public string ContentPackHash = string.Empty;
        public string RuleContractVersion = string.Empty;
        public bool IsBot;
        public BotSeatProfile BotProfile;

        public PlayerSeat Clone()
        {
            var copy = (PlayerSeat)MemberwiseClone();
            copy.BotProfile = BotProfile?.Clone();
            return copy;
        }
    }
}
