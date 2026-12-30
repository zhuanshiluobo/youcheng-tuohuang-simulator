using System;
using System.Collections.Generic;
using YC.Domain.Commands;
using YC.Domain.Rules;

namespace YC.AI.Contracts
{
    public enum ValuationCoverageLevel
    {
        Full,
        Partial,
        Uncovered
    }

    [Serializable]
    public sealed class AssetDelta
    {
        public int Originium;
        public int OriginiumShard;
        public int Iron;
        public int PureOriginium;
        public int GoldVoucher;
        public int Score;
        public int PlaceInfluenceCount;
        public int RemoveInfluenceCount;
        public int RemoveOwnInfluenceCount;
        public int DelayedRemoveOwnInfluenceCount;
        public int ReplaceInfluenceCount;
        public int MoveInfluenceCount;
        public int MainActionCount;
        public int EnterpriseUpgradeCount;
        public int EnterpriseSpecialCount;
        public int CoverCharacterCount;
        public int BuildFacilityCount;

        public int GetResource(ResourceType type)
        {
            switch (type)
            {
                case ResourceType.Originium: return Originium;
                case ResourceType.OriginiumShard: return OriginiumShard;
                case ResourceType.Iron: return Iron;
                case ResourceType.PureOriginium: return PureOriginium;
                case ResourceType.GoldVoucher: return GoldVoucher;
                default: return 0;
            }
        }

        public void AddResource(ResourceType type, int amount)
        {
            switch (type)
            {
                case ResourceType.Originium: Originium += amount; break;
                case ResourceType.OriginiumShard: OriginiumShard += amount; break;
                case ResourceType.Iron: Iron += amount; break;
                case ResourceType.PureOriginium: PureOriginium += amount; break;
                case ResourceType.GoldVoucher: GoldVoucher += amount; break;
            }
        }

        public bool IsZero()
        {
            return Originium == 0 && OriginiumShard == 0 && Iron == 0 &&
                   PureOriginium == 0 && GoldVoucher == 0 && Score == 0 &&
                   PlaceInfluenceCount == 0 && RemoveInfluenceCount == 0 &&
                   RemoveOwnInfluenceCount == 0 && DelayedRemoveOwnInfluenceCount == 0 &&
                   ReplaceInfluenceCount == 0 && MoveInfluenceCount == 0 &&
                   MainActionCount == 0 && EnterpriseUpgradeCount == 0 &&
                   EnterpriseSpecialCount == 0 && CoverCharacterCount == 0 &&
                   BuildFacilityCount == 0;
        }
    }

    [Serializable]
    public sealed class CandidateEffectSummary
    {
        public AssetDelta SelfDelta = new AssetDelta();
        public bool IsExchange;
        public bool IncludesWholeActionBudget;
        public bool ConsumesMainAction;
        public bool IsDeclineOrEnd;
        public bool IsOptional;
        public bool GrantsActionRoundCharacterDoubleUse;
        public bool ActionRoundDoubleUseFallbackAdded;
        public string SourceCategory = string.Empty;
        public string SourceDefinitionId = string.Empty;
        public string TargetLocationId = string.Empty;
        public string TargetRouteId = string.Empty;
        public string TargetSlotId = string.Empty;
        public string FacilityDefinitionId = string.Empty;
        public int CityBoardSlotIndex = -1;
        public bool IsOverlayBuild;
        public int ExtraActionCount;
        public int UnboundCityMoveCount;
        public int UnboundExploreCount;
        public int CompanyPlaceInfluenceCount;
        public int CompanyMoveInfluenceCount;
        public string TargetEnterpriseUpgradeId = string.Empty;
        public Dictionary<string, int> TargetedEnterpriseUpgradeSteps = new Dictionary<string, int>(StringComparer.Ordinal);
        public double ExplorePlaceholderAdded;
        public double CityMovePlaceholderAdded;
        public int BonusCityMoveCount;
        public bool HasTraversedRoutePlacement;
        public string CityStyleId = string.Empty;
        public double MechanismScoreBonus;
        /// <summary>标记本候选是否已由统一设施互斥求解器核算过机会成本，防止适配器与评分器重复扣减。</summary>
        public bool StyleExclusivityEvaluated;
        public string StyleExclusivityForegoneId = string.Empty;
        public double StyleExclusivityOpportunityPenalty;
        public List<string> StyleExclusivityRemainingStyles = new List<string>();
        public List<string> AllowedWrappedMainActions = new List<string>();
        public List<DirectPlayerImpact> DirectPlayerImpacts = new List<DirectPlayerImpact>();
        /// <summary>已知随机/概率分支结果：求值时先逐分支计算非线性收益，再按概率加权，避免先平均资源再跨档失真。</summary>
        public List<ProbabilisticBranchOutcome> ProbabilisticBranches = new List<ProbabilisticBranchOutcome>();
        public ValuationCoverageLevel CoverageLevel = ValuationCoverageLevel.Full;
        public List<string> CoverageGaps = new List<string>();
    }

    [Serializable]
    public sealed class ProbabilisticBranchOutcome
    {
        public double Probability;
        public bool IsUnknownProbability;
        public CandidateEffectSummary Outcome = new CandidateEffectSummary();
    }

    [Serializable]
    public sealed class DirectPlayerImpact
    {
        public int TargetPlayerId;
        public AssetDelta TargetDelta = new AssetDelta();
        public bool IsUnknownAmount;
    }

    [Serializable]
    public sealed class BotCandidate
    {
        public string CandidateId = string.Empty;
        public string Category = string.Empty;
        public GameCommandKind CommandKind;
        public GameCommand Command;
        public string RequestId = string.Empty;
        public string RequestKind = string.Empty;
        public string SourceId = string.Empty;
        public string TargetId = string.Empty;
        public List<string> OptionIds = new List<string>();
        public int MinSelections;
        public int MaxSelections;
        public AssetDelta KnownCost = new AssetDelta();
        public CandidateEffectSummary EffectSummary = new CandidateEffectSummary();
        public ValuationCoverageLevel CoverageLevel => EffectSummary.CoverageLevel;
        public List<string> CoverageGaps => EffectSummary.CoverageGaps;
        public List<DirectPlayerImpact> DirectPlayerImpacts => EffectSummary.DirectPlayerImpacts;
        public string Diagnostic = string.Empty;
    }
}
