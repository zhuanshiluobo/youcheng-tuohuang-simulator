using System;

namespace YC.Infrastructure.Multiplayer
{
    internal enum EosSeatSignal : byte { Request = 1, Offer, Claim, Granted, Received, Full, NoOpenSeat, Started, Reserved, Duplicate, Wait }

    internal sealed class EosSeatAdmission
    {
        private enum Stage { Connecting, Requested, Offered, Claimed, Granted, Confirmed, Rejected }
        private Stage stage;
        internal bool Pending => stage == Stage.Requested || stage == Stage.Claimed;
        internal bool Confirmed => stage == Stage.Confirmed;
        internal bool Connecting => stage == Stage.Connecting;

        internal void Request() { if (Connecting) stage = Stage.Requested; }
        internal void Claim() { if (stage == Stage.Offered) stage = Stage.Claimed; }
        internal void LegacyReady() { if (Connecting) stage = Stage.Claimed; }
        internal void Confirm() { if (stage == Stage.Granted) stage = Stage.Confirmed; }

        internal static ResumeRoomOptions SelectResumeHost(ResumeRoomOptions resume, string eosIdentity, ulong steamAccount)
        {
            if (resume.Seats.Exists(s => !s.IsBot && s.OperatorId?.StartsWith("eos:", StringComparison.Ordinal) != true &&
                s.OperatorId?.StartsWith("steam:", StringComparison.Ordinal) != true))
                throw new InvalidOperationException("此存档缺少跨端房间的玩家身份。");
            string identity = eosIdentity;
            if (steamAccount != 0 && !resume.Seats.Exists(s => s.OperatorId == eosIdentity))
                identity = "steam:" + steamAccount;
            return resume.ForHost(s => s.OperatorId == identity);
        }

        internal static string ResumePeerIdentity(RoomState room, string steamIdentity, string eosIdentity)
        {
            if (room?.Resume != null && !room.SeatSlots.Exists(s => s.Occupant?.OperatorId == steamIdentity) &&
                room.SeatSlots.Exists(s => s.Occupant?.OperatorId == eosIdentity)) return eosIdentity;
            return steamIdentity;
        }

        internal EosSeatSignal Decide(EosSeatSignal availability)
        {
            if (!Pending || availability == EosSeatSignal.Wait) return EosSeatSignal.Wait;
            if (availability != EosSeatSignal.Granted) { stage = Stage.Rejected; return availability; }
            if (stage == Stage.Requested) { stage = Stage.Offered; return EosSeatSignal.Offer; }
            stage = Stage.Granted;
            return EosSeatSignal.Granted;
        }

        internal static EosSeatSignal Availability(RoomState room, string identity, Func<int, bool> confirmed)
        {
            var slots = room.SeatSlots;
            var own = slots.Find(s => s.Occupant?.OperatorId == identity)?.Occupant;
            if (own != null) return own.TransportConnected ? EosSeatSignal.Duplicate : EosSeatSignal.Granted;
            if (room.HasStarted) return EosSeatSignal.Started;
            if (room.Resume != null)
            {
                if (room.WaitingMembers.Exists(member => member.MemberId == identity)) return EosSeatSignal.Duplicate;
                return room.WaitingMembers.Count < 4 ? EosSeatSignal.Granted : EosSeatSignal.Reserved;
            }
            if (slots.Exists(s => s.Status == "open" && s.Occupant == null)) return EosSeatSignal.Granted;
            if (slots.Exists(s => s.Occupant == null)) return EosSeatSignal.NoOpenSeat;
            return slots.TrueForAll(s => s.Occupant.IsBot || s.Occupant.TransportConnected && s.Occupant.IdentityVerified &&
                confirmed((int)s.Occupant.NetworkClientId)) ? EosSeatSignal.Full : EosSeatSignal.Wait;
        }
    }
}
