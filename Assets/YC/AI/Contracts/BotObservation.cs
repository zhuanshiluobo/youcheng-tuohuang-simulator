using System;
using System.Collections.Generic;
using System.Linq;
using YC.Domain.Cards;
using YC.Domain.Effects;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.AI.Contracts
{
    [Serializable]
    public sealed class RegionControlObservation
    {
        public string RegionId = string.Empty;
        public int ScoreValue;
        public Dictionary<int, int> EffectiveCounts = new Dictionary<int, int>();
        public Dictionary<int, int> CityCounts = new Dictionary<int, int>();
        public List<int> TieClaimPlayerIds = new List<int>();
        public Dictionary<int, int> TieWinValueDeltaByPlayer = new Dictionary<int, int>();
    }

    /// <summary>
    /// 人机决策观察快照：严格由正式玩家投影 GameStateView 构造，隔离其他席位隐藏信息。
    /// </summary>
    [Serializable]
    public sealed class BotObservation
    {
        public string GameId = string.Empty;
        public int SeatPlayerId = -1;
        public string ContentPackHash = string.Empty;
        public GameRuleConfiguration RuleConfiguration;
        public int Round;
        public int MaxRounds;
        public GamePhase Phase = GamePhase.Setup;
        public int ActionRound;
        public int StateRevision;
        public int CurrentPlayerId = -1;
        public GameStateView View;
        public PlayerStateView Self;
        public List<InteractionView> OpenRequests = new List<InteractionView>();
        public List<CharacterSettlementOption> SettlementOptions = new List<CharacterSettlementOption>();
        public List<AbilityActionOption> AbilityActions = new List<AbilityActionOption>();
        public List<string> MissingDiagnostics = new List<string>();
        [NonSerialized]
        public Dictionary<string, RegionControlObservation> RegionControlById;
        [NonSerialized]
        public GameContentDefinitions PublicDefinitions;

        public List<InteractionView> GetOrderedOpenRequests()
        {
            if (OpenRequests == null || OpenRequests.Count == 0)
                return new List<InteractionView>();

            string endInterId = View?.SettlementEndAction?.InteractionId ?? string.Empty;
            string endNodeId = View?.SettlementEndAction?.CurrentNodeEffectId ?? string.Empty;
            return OpenRequests
                .Where(r => r != null)
                .OrderByDescending(r =>
                    (!string.IsNullOrEmpty(endInterId) && r.InteractionId == endInterId) ||
                    (!string.IsNullOrEmpty(endNodeId) && r.OwnerEffectId == endNodeId)
                        ? 1
                        : 0)
                .ThenByDescending(r => !r.AllowDecline && r.MinSelections > 0 ? 1 : 0)
                .ThenBy(r => r.InteractionId, StringComparer.Ordinal)
                .ToList();
        }

        public InteractionView SelectPrimaryOpenRequest()
        {
            if (OpenRequests == null || OpenRequests.Count == 0)
                return null;
            if (OpenRequests.Count == 1)
                return OpenRequests[0];
            return GetOrderedOpenRequests().FirstOrDefault();
        }
    }
}
