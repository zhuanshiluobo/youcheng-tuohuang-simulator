using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using YC.Application.Sessions;
using YC.Domain.Rules;

namespace YC.Infrastructure.Multiplayer
{
    [Serializable] public sealed class RoomMember { public string MemberId; public string PlayerName; }

    /// <summary>仅广播冻结的开局事实和确认点标识。规则快照、手牌和操作窗口不进入房间消息。</summary>
    [Serializable]
    public sealed class ResumeRoomOptions
    {
        public string MapId, GameId, ContentHash;
        public int Round, HostPlayerId, EventDeckSeed;
        public GameRuleConfiguration Configuration;
        public GameplayRandomState RandomRuntime;
        public List<int> LaunchPlayerOrder = new List<int>();
        public List<MatchSaveSeat> Seats = new List<MatchSaveSeat>();
        public long SimulationEpoch, ConfirmedGlobalSequence;
        public int MembershipVersion;
        public string CommandPrefixDigest, CheckpointId, MetadataDigest;
        public ResumeRoomOptions Clone() => Newtonsoft.Json.JsonConvert.DeserializeObject<ResumeRoomOptions>(Newtonsoft.Json.JsonConvert.SerializeObject(this));
        internal MatchSaveSeat HostSeat => Seats.Single(s => s.PlayerId == HostPlayerId);
        internal ResumeRoomOptions ForHost(Func<MatchSaveSeat, bool> ownsSeat)
        {
            var seats = Seats.Where(ownsSeat).ToArray();
            if (seats.Length != 1) throw new InvalidOperationException("当前账号无法匹配存档中的唯一玩家席位。");
            var roomOptions = Clone();
            roomOptions.HostPlayerId = seats[0].PlayerId;
            return roomOptions;
        }
        public static ResumeRoomOptions FromSave(MatchSaveData save) => FromSaveCore(save, null);
        public static ResumeRoomOptions FromSaveWithValidation(MatchSaveData save, MatchSaveData.ValidationScope validation)
        {
            if (validation == null) throw new ArgumentNullException(nameof(validation));
            return FromSaveCore(save, validation);
        }
        private static ResumeRoomOptions FromSaveCore(MatchSaveData save, MatchSaveData.ValidationScope validation)
        {
            if (validation == null) save.Validate(); else validation.Validate(save);
            if (save.Mode != LaunchMode.Host) throw new InvalidOperationException("只有联机存档可以创建续局房间。");
            var baseline = validation == null ? save.ReadRecoveryBaseline() : validation.ReadRecoveryBaseline(save);
            var metadata = save.ReadLaunchMetadata();
            return new ResumeRoomOptions { MapId = save.MapId, GameId = save.GameId, ContentHash = save.ContentHash,
                Round = save.Round, HostPlayerId = save.LocalPlayerId, Configuration = metadata.Configuration,
                RandomRuntime = metadata.RandomState, EventDeckSeed = metadata.EventDeckSeed, LaunchPlayerOrder = metadata.LaunchPlayerOrder,
                Seats = save.Seats, SimulationEpoch = baseline.SimulationEpoch, MembershipVersion = baseline.MembershipVersion,
                ConfirmedGlobalSequence = baseline.ConfirmedGlobalSequence, CommandPrefixDigest = baseline.CommandPrefixDigest,
                CheckpointId = baseline.CheckpointId, MetadataDigest = baseline.MetadataDigest }.Clone();
        }
        public DeterministicSimulationSessionOptions Options(bool host, int playerId)
        {
            return new DeterministicSimulationSessionOptions {
                IsHost = host, LocalPlayerId = playerId, GameId = GameId, ContentPackHash = ContentHash,
                SimulationEpoch = SimulationEpoch, MembershipVersion = MembershipVersion,
                CheckpointGlobalSequence = ConfirmedGlobalSequence, CheckpointPrefixDigest = CommandPrefixDigest,
                FrozenPlayerIds = Seats.Select(s => s.PlayerId).OrderBy(id => id).ToList(),
                RequiredReplicaIds = Seats.Where(s => !s.IsBot).Select(s => s.PlayerId).OrderBy(id => id).Select(DeterministicSimulationSessionOptions.ReplicaIdForPlayer).ToList(),
                BotPlayerIds = Seats.Where(s => s.IsBot).Select(s => s.PlayerId).OrderBy(id => id).ToList() };
        }
        public void Validate()
        {
            var humanSeats = Seats?.Where(s => s != null && !s.IsBot).ToList();
            if (Seats == null || Seats.Count < 2 || Seats.Count > 4 || Seats.Any(s => s == null || s.PlayerId <= 0) ||
                humanSeats == null || humanSeats.Count == 0 ||
                humanSeats.Any(s => s.SteamId == 0) ||
                Seats.Any(s => s.IsBot && (s.SteamId != 0 || !BotSeatProfileCatalog.TryValidate(s.BotProfile, out _))) ||
                Seats.Select(s => s.PlayerId).Distinct().Count() != Seats.Count ||
                humanSeats.Select(s => s.SteamId).Distinct().Count() != humanSeats.Count ||
                Seats.Select(s => s.Color).Distinct().Count() != Seats.Count ||
                !humanSeats.Any(s => s.PlayerId == HostPlayerId) ||
                Configuration == null || !Configuration.TryValidateFrozenShape(out _) || Configuration.PlayerCount != Seats.Count ||
                Configuration.MapId != MapId || Configuration.ContentPackHash != ContentHash || string.IsNullOrEmpty(ContentHash) ||
                !TurnOrderService.IsValidPlayerOrder(LaunchPlayerOrder, Seats.Select(s => s.PlayerId)) ||
                !GameplayRandomRuntime.TryValidate(RandomRuntime, GameId, EventDeckSeed, out _) ||
                SimulationEpoch <= 1 || MembershipVersion <= 0 || ConfirmedGlobalSequence < 0 ||
                string.IsNullOrEmpty(CommandPrefixDigest) || string.IsNullOrEmpty(CheckpointId) || string.IsNullOrEmpty(MetadataDigest))
                throw new InvalidOperationException("续局房间摘要不完整或与存档配置不一致。");
        }

        public void ApplyTo(RoomState room, PlayerSeat host, IRoomContentCapabilityProvider content)
        {
            Validate();
            if (host == null || host.PlayerId != HostPlayerId || host.SteamId != HostSeat.SteamId)
                throw new InvalidOperationException("建房玩家与续局房主席位不符。");
            if (content == null || !content.TryValidate(Configuration, out _) || content.GetContentPackHash(Configuration) != ContentHash)
                throw new InvalidOperationException("存档的内容版本或扩展配置与本机不一致。");
            room.Resume = Clone(); room.WaitingMembers.Clear(); room.PendingSeatSwaps.Clear();
            room.Configuration = Configuration.Clone(); room.HostPlayerId = room.LocalPlayerId = HostPlayerId;
            foreach (var slot in room.SeatSlots) { slot.Occupant = null; slot.Status = "closed"; slot.IsUserReady = false; slot.ReadyConfigurationRevision = -1; }
            foreach (var saved in Seats)
            {
                var slot = room.SeatSlots.Single(s => RoomConfigurationService.GetSeatColor(s.SeatIndex) == saved.Color);
                slot.Status = "occupied"; slot.Occupant = saved.PlayerId == HostPlayerId ? host.Clone() : saved.ToSeat();
                slot.Occupant.Color = saved.Color; slot.Occupant.ContentPackHash = ContentHash;
                slot.Occupant.RuleContractVersion = Configuration.RuleContractVersion;
                if (saved.IsBot)
                {
                    slot.Occupant.LobbyMemberPresent = true;
                    slot.Occupant.TransportConnected = false;
                    slot.Occupant.IdentityVerified = false;
                    slot.Occupant.IsReady = true;
                    slot.IsUserReady = true;
                    slot.ReadyConfigurationRevision = room.Configuration.ConfigurationRevision;
                }
                else if (saved.PlayerId != HostPlayerId) slot.Occupant.LobbyMemberPresent = false;
            }
            room.StateRevision++;
        }
        public static void SetAbsent(RoomState room, int playerId)
        {
            var slot = RoomConfigurationService.FindSlot(room, playerId);
            if (slot == null) return;
            slot.Occupant.LobbyMemberPresent = slot.Occupant.TransportConnected = slot.Occupant.IdentityVerified = slot.Occupant.IsReady = false;
            slot.IsUserReady = false; slot.ReadyConfigurationRevision = -1; room.StateRevision++;
        }
    }

    public interface IResumableOnlineRoomService : IOnlineRoomService
    {
        Task<RoomState> CreateResumeRoomAsync(ResumeRoomOptions options);
        void AssignResumeSeat(string memberId, int playerId);
    }
}
