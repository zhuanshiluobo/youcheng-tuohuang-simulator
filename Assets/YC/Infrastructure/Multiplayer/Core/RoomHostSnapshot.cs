using System;
using YC.Application.Sessions;

namespace YC.Infrastructure.Multiplayer
{
    public static class RoomHostSnapshot
    {
        public static RoomState Create(RoomState source, string roomId, PlayerSeat host,
            IRoomContentCapabilityProvider content)
        {
            if (!RoomStateSerializer.TryValidate(source, out var reason))
                throw new InvalidOperationException(reason);
            if (source.HasStarted) throw new InvalidOperationException("configuration_stale");
            var hostSlot = RoomConfigurationService.FindSlot(source, source.HostPlayerId);
            if (hostSlot == null || host == null) throw new InvalidOperationException("not_room_host");
            var room = source.Clone();
            room.RoomId = roomId;
            room.HostPlayerId = room.LocalPlayerId = host.PlayerId;
            room.PendingSeatSwaps.Clear();
            foreach (var slot in room.SeatSlots)
            {
                if (slot.SeatIndex == hostSlot.SeatIndex)
                    slot.Occupant = host.Clone();
                else if (slot.Occupant != null && slot.Occupant.IsBot)
                {
                    slot.Occupant = slot.Occupant.Clone();
                    slot.Occupant.SteamId = 0UL;
                    slot.Occupant.LobbyMemberPresent = true;
                    slot.Occupant.TransportConnected = false;
                    slot.Occupant.IdentityVerified = false;
                    slot.Occupant.NetworkClientId = 0UL;
                    slot.Occupant.IsReady = true;
                }
                else
                    slot.Occupant = null;
                slot.Status = slot.Occupant != null ? "occupied" : slot.Status == "closed" ? "closed" : "open";
                slot.IsUserReady = slot.Occupant != null && slot.Occupant.IsBot;
                slot.ReadyConfigurationRevision = -1;
            }
            var occupant = room.SeatSlots[hostSlot.SeatIndex].Occupant;
            occupant.Color = RoomConfigurationService.GetSeatColor(hostSlot.SeatIndex);
            room.Configuration.PlayerCount = room.PlayerCount;
            room.Configuration.ConfigurationRevision++;
            room.StateRevision++;
            room.Configuration.ContentPackHash = content.GetContentPackHash(room.Configuration);
            foreach (var slot in room.SeatSlots)
            {
                if (slot.Occupant == null) continue;
                slot.Occupant.Color = RoomConfigurationService.GetSeatColor(slot.SeatIndex);
                slot.Occupant.ContentPackHash = room.Configuration.ContentPackHash;
                slot.Occupant.RuleContractVersion = room.Configuration.RuleContractVersion;
                if (slot.Occupant.IsBot)
                    slot.ReadyConfigurationRevision = room.Configuration.ConfigurationRevision;
            }
            return room;
        }
    }
}
