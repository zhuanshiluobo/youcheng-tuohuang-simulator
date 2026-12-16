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
    public sealed class ActionBudgetBatchFact
    {
        public int Remaining;
        public List<string> AllowedActionTypes = new List<string>();
        public bool IsUnrestricted => AllowedActionTypes == null || AllowedActionTypes.Count == 0;

        public bool Allows(string actionType)
        {
            if (Remaining <= 0) return false;
            if (string.IsNullOrEmpty(actionType)) return true;
            if (AllowedActionTypes == null || AllowedActionTypes.Count == 0) return true;
            return AllowedActionTypes.Contains(actionType, StringComparer.Ordinal);
        }

        public ActionBudgetBatchFact Clone() => new ActionBudgetBatchFact
        {
            Remaining = Remaining,
            AllowedActionTypes = AllowedActionTypes == null ? new List<string>() : new List<string>(AllowedActionTypes)
        };
    }

    [Serializable]
    public sealed class NonRegularOpportunityFact
    {
        public string SourceId = string.Empty;
        public string Kind = string.Empty; // quick | cleanup | special | collection_pending | persistent_trigger
        public int RemainingUses;
        public int LatestRound = 8;
        public bool IsAvailableNow;
        public string Note = string.Empty;
    }

    /// <summary>
    /// 行动额度三元事实：把原单一“剩余行动数”严格拆分为当前可用额度批次、后续常规机会与非常规机会。
    /// 遵循 MainActionBudgetService 最窄匹配批次优先与授予顺序语义。
    /// </summary>
    [Serializable]
    public sealed class SeatActionBudgetFacts
    {
        private static readonly string[] LegacyRestrictedTypes =
        {
            MainActionBudgetService.Deploy,
            MainActionBudgetService.Dispatch,
            MainActionBudgetService.Explore,
            MainActionBudgetService.MoveCity,
            MainActionBudgetService.Build
        };

        public int PlayerId;
        public int Round;
        public int MaxRounds = 8;
        public GamePhase Phase;
        public int ActionRound;
        public bool ActedMainActionThisTurn;
        public List<ActionBudgetBatchFact> CurrentBatches = new List<ActionBudgetBatchFact>();
        public int FutureRegularOpportunitiesThisRound;
        public int RemainingFutureRounds;
        public List<NonRegularOpportunityFact> NonRegularOpportunities = new List<NonRegularOpportunityFact>();

        public int CurrentTotalAvailable
        {
            get
            {
                if (ActedMainActionThisTurn || CurrentBatches == null) return 0;
                int sum = 0;
                for (int i = 0; i < CurrentBatches.Count; i++)
                {
                    if (CurrentBatches[i] != null && CurrentBatches[i].Remaining > 0)
                        sum += CurrentBatches[i].Remaining;
                }
                return sum;
            }
        }

        /// <summary>本回合当前批次与后续常规轮次之和（RoundStart/CharacterCover=2, AR1=current+1, AR2=current, ResourceCollection/Cleanup=0）。</summary>
        public int TotalRemainingMainActionsThisRound => CurrentTotalAvailable + FutureRegularOpportunitiesThisRound;

        public bool HasAnyCleanupOrQuickOpportunity =>
            NonRegularOpportunities != null && NonRegularOpportunities.Any(o =>
                o != null && o.RemainingUses > 0 &&
                (string.Equals(o.Kind, "cleanup", StringComparison.Ordinal) ||
                 string.Equals(o.Kind, "quick", StringComparison.Ordinal)));

        public bool CanSpendMainAction(string actionType = null)
        {
            if (ActedMainActionThisTurn || CurrentBatches == null || CurrentBatches.Count == 0)
                return false;
            for (int i = 0; i < CurrentBatches.Count; i++)
            {
                if (CurrentBatches[i] != null && CurrentBatches[i].Allows(actionType))
                    return true;
            }
            return false;
        }

        public int CountAvailableForActionType(string actionType)
        {
            if (ActedMainActionThisTurn || CurrentBatches == null) return 0;
            int sum = 0;
            for (int i = 0; i < CurrentBatches.Count; i++)
            {
                var b = CurrentBatches[i];
                if (b != null && b.Allows(actionType))
                    sum += b.Remaining;
            }
            return sum;
        }

        /// <summary>
        /// 按内核规则（最窄允许集合优先，宽度相同时按授予顺序）预览消费 1 次主行动后的剩余额度快照。
        /// 不修改当前只读事实对象。
        /// </summary>
        public bool TryPreviewConsumeNarrowestBatch(string actionType, out SeatActionBudgetFacts afterConsume, out int consumedBatchIndex)
        {
            afterConsume = null;
            consumedBatchIndex = -1;
            if (!CanSpendMainAction(actionType)) return false;

            int bestIdx = -1;
            int bestWidth = int.MaxValue;
            for (int i = 0; i < CurrentBatches.Count; i++)
            {
                var b = CurrentBatches[i];
                if (b == null || !b.Allows(actionType)) continue;
                int width = b.IsUnrestricted ? int.MaxValue : b.AllowedActionTypes.Count;
                if (bestIdx < 0 || width < bestWidth)
                {
                    bestIdx = i;
                    bestWidth = width;
                }
            }
            if (bestIdx < 0) return false;

            var nextBatches = new List<ActionBudgetBatchFact>(CurrentBatches.Count);
            for (int i = 0; i < CurrentBatches.Count; i++)
            {
                var copy = CurrentBatches[i].Clone();
                if (i == bestIdx)
                {
                    copy.Remaining--;
                }
                if (copy.Remaining > 0)
                {
                    nextBatches.Add(copy);
                }
            }

            consumedBatchIndex = bestIdx;
            afterConsume = new SeatActionBudgetFacts
            {
                PlayerId = PlayerId,
                Round = Round,
                MaxRounds = MaxRounds,
                Phase = Phase,
                ActionRound = ActionRound,
                ActedMainActionThisTurn = nextBatches.Count == 0,
                CurrentBatches = nextBatches,
                FutureRegularOpportunitiesThisRound = FutureRegularOpportunitiesThisRound,
                RemainingFutureRounds = RemainingFutureRounds,
                NonRegularOpportunities = new List<NonRegularOpportunityFact>(NonRegularOpportunities)
            };
            return true;
        }

        public static SeatActionBudgetFacts FromPlayerView(
            PlayerStateView player,
            GamePhase phase,
            int round,
            int maxRounds,
            int actionRound,
            GameStateView view = null)
        {
            int effectiveMaxRounds = maxRounds > 0 ? maxRounds : 8;
            int effectiveRound = Math.Max(1, round);
            var facts = new SeatActionBudgetFacts
            {
                PlayerId = player?.PlayerId ?? -1,
                Round = effectiveRound,
                MaxRounds = effectiveMaxRounds,
                Phase = phase,
                ActionRound = actionRound,
                RemainingFutureRounds = Math.Max(0, effectiveMaxRounds - effectiveRound)
            };

            bool isActionPhase = phase == GamePhase.ActionRound1 || phase == GamePhase.ActionRound2;
            bool acted = player == null || player.ActedMainActionThisTurn;
            facts.ActedMainActionThisTurn = !isActionPhase || acted;

            if (isActionPhase && player != null && !player.ActedMainActionThisTurn)
            {
                if (player.MainActionBudgetBatches != null)
                {
                    for (int i = 0; i < player.MainActionBudgetBatches.Count; i++)
                    {
                        var b = player.MainActionBudgetBatches[i];
                        if (b == null || b.Remaining <= 0) continue;
                        facts.CurrentBatches.Add(new ActionBudgetBatchFact
                        {
                            Remaining = b.Remaining,
                            AllowedActionTypes = b.AllowedActionTypes == null
                                ? new List<string>()
                                : new List<string>(b.AllowedActionTypes)
                        });
                    }
                }
                else if (player.RemainingMainActionsThisTurn > 0)
                {
                    // 旧存档兼容路径：无显式批次时与 MainActionBudgetService.LegacyBatches 保持一致
                    int restricted = Math.Max(0, Math.Min(player.RestrictedMainActionsThisTurn, player.RemainingMainActionsThisTurn));
                    if (restricted > 0)
                    {
                        facts.CurrentBatches.Add(new ActionBudgetBatchFact
                        {
                            Remaining = restricted,
                            AllowedActionTypes = new List<string>(LegacyRestrictedTypes)
                        });
                    }
                    int unrestricted = player.RemainingMainActionsThisTurn - restricted;
                    if (unrestricted > 0)
                    {
                        facts.CurrentBatches.Add(new ActionBudgetBatchFact
                        {
                            Remaining = unrestricted,
                            AllowedActionTypes = new List<string>()
                        });
                    }
                }
            }

            switch (phase)
            {
                case GamePhase.Setup:
                case GamePhase.Entrance:
                case GamePhase.RoundStart:
                case GamePhase.CharacterCover:
                    facts.FutureRegularOpportunitiesThisRound = 2;
                    break;
                case GamePhase.ActionRound1:
                    facts.FutureRegularOpportunitiesThisRound = 1;
                    break;
                case GamePhase.ActionRound2:
                case GamePhase.ResourceCollection:
                case GamePhase.Cleanup:
                default:
                    facts.FutureRegularOpportunitiesThisRound = 0;
                    break;
            }

            // 非常规机会：仅读取当前公开/本人可见声明
            if (phase != GamePhase.ResourceCollection &&
                phase != GamePhase.Cleanup &&
                phase != GamePhase.FinalScoring &&
                phase != GamePhase.GameOver)
            {
                facts.NonRegularOpportunities.Add(new NonRegularOpportunityFact
                {
                    SourceId = "phase.resource_collection",
                    Kind = "collection_pending",
                    RemainingUses = 1,
                    LatestRound = effectiveRound,
                    IsAvailableNow = false
                });
            }

            if (player?.DeclaredCityStyles != null)
            {
                for (int i = 0; i < player.DeclaredCityStyles.Count; i++)
                {
                    var st = player.DeclaredCityStyles[i];
                    if (st == null || string.IsNullOrEmpty(st.CityStyleId)) continue;
                    bool hasUses = string.IsNullOrEmpty(st.MarkerArea) || st.RemainingSpecialActionUses > 0;
                    if (!hasUses) continue;
                    facts.NonRegularOpportunities.Add(new NonRegularOpportunityFact
                    {
                        SourceId = "city_style:" + st.CityStyleId,
                        Kind = "special",
                        RemainingUses = string.IsNullOrEmpty(st.MarkerArea) ? 1 : st.RemainingSpecialActionUses,
                        LatestRound = effectiveMaxRounds,
                        IsAvailableNow = isActionPhase && facts.CanSpendMainAction(MainActionBudgetService.Special)
                    });
                }
            }

            if (view?.AbilityActions != null && player != null && view.ViewerPlayerId == player.PlayerId)
            {
                for (int i = 0; i < view.AbilityActions.Count; i++)
                {
                    var act = view.AbilityActions[i];
                    if (act == null || !act.Enabled) continue;
                    string kind = string.Equals(act.EntryKind, "quick", StringComparison.OrdinalIgnoreCase)
                        ? "quick"
                        : string.Equals(act.EntryKind, "cleanup", StringComparison.OrdinalIgnoreCase)
                            ? "cleanup"
                            : "special";
                    facts.NonRegularOpportunities.Add(new NonRegularOpportunityFact
                    {
                        SourceId = !string.IsNullOrEmpty(act.ActionId)
                            ? act.ActionId
                            : (act.SourceRef?.SourceKey ?? act.OptionId ?? string.Empty),
                        Kind = kind,
                        RemainingUses = 1,
                        LatestRound = effectiveRound,
                        IsAvailableNow = true
                    });
                }
            }

            if (view?.CharacterSettlementOptions != null && player != null)
            {
                for (int i = 0; i < view.CharacterSettlementOptions.Count; i++)
                {
                    var opt = view.CharacterSettlementOptions[i];
                    if (opt == null || !opt.VisibleToViewer || !opt.IsEnabled || opt.AnsweringPlayerId != player.PlayerId)
                        continue;
                    facts.NonRegularOpportunities.Add(new NonRegularOpportunityFact
                    {
                        SourceId = !string.IsNullOrEmpty(opt.OwnerEffectId)
                            ? opt.OwnerEffectId
                            : (opt.OptionId ?? string.Empty),
                        Kind = "cleanup",
                        RemainingUses = 1,
                        LatestRound = effectiveRound,
                        IsAvailableNow = phase == GamePhase.Cleanup
                    });
                }
            }

            return facts;
        }
    }

    [Serializable]
    public sealed class SeatFacts
    {
        public int PlayerId;
        public bool IsSelf;
        public bool IsPublicOnly;
        public ResourceSet Resources = new ResourceSet();
        public int LockedGoldVoucher;
        public int InfluenceSupply;
        public int Score;
        public string CityLocationId = string.Empty;
        public bool HasMovedCityThisRound;
        public SeatActionBudgetFacts ActionBudget;
        public List<string> UnknownFields = new List<string>();
    }

    /// <summary>
    /// 只读窗口事实帧：单次决策开始时由协调器/观察构造器创建一次，窗口或修订变化即失效。
    /// </summary>
    [Serializable]
    public sealed class DecisionFrame
    {
        public string GameId = string.Empty;
        public int ObserverPlayerId = -1;
        public string ContentPackHash = string.Empty;
        public GameRuleConfiguration RuleConfiguration;
        public int StateRevision;
        public int Round;
        public int MaxRounds = 8;
        public GamePhase Phase = GamePhase.Setup;
        public int ActionRound;
        public string WindowId = string.Empty;
        public string ConfigFingerprint = string.Empty;
        public Dictionary<int, SeatFacts> SeatsByPlayerId = new Dictionary<int, SeatFacts>();

        public SeatFacts SelfFacts =>
            SeatsByPlayerId != null && SeatsByPlayerId.TryGetValue(ObserverPlayerId, out var s) ? s : null;

        public SeatFacts GetSeatFacts(int playerId) =>
            SeatsByPlayerId != null && SeatsByPlayerId.TryGetValue(playerId, out var s) ? s : null;
    }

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
        public DecisionFrame Frame;
        public SeatActionBudgetFacts ActionBudget => Frame?.SelfFacts?.ActionBudget;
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
