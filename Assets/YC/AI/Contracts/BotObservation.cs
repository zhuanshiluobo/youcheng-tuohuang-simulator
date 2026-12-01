using System;
using System.Collections.Generic;
using YC.Domain.Cards;
using YC.Domain.Effects;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.AI.Contracts
{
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
    }
}
