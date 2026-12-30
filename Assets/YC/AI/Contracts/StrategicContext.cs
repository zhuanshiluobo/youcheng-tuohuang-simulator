using System;
using System.Collections.Generic;

namespace YC.AI.Contracts
{
    public enum StrategicTriggerNode
    {
        None,
        T0_BeforeEntrepreneur,
        T1_EnterpriseSelectionAndReveal,
        T2_BeforeEntrance,
        T2b_AfterEntrance,
        T3_RoundPrepare,
        T3b_BeforeCover,
        T4_OperatorDispatchReveal,
        T4b_CharacterSetChanged,
        T5_ConditionInvalidated,
        T6_EndgameTransition
    }

    [Serializable]
    public sealed class StrategicValueAdjustment
    {
        public string SourceId = string.Empty;
        public string TargetKey = string.Empty;
        public double Delta;
        public int ValidUntilRound = 8;
        public string InvalidationCondition = string.Empty;
    }

    [Serializable]
    public sealed class StyleDirectionPlan
    {
        public string CityStyleId = string.Empty;
        public int RotationDegrees;
        public List<int> TargetSlots = new List<int>();
        public int MissingFacilityCount;
        /// <summary>本局存在万能色可回盒过渡设施（如感染者扩临时聚居点）时启用面板重塑弹性，敢于追更高分/多格城市样式。</summary>
        public bool EnableWildcardPanelReshaping;
        public string SwitchCondition = string.Empty;
    }

    [Serializable]
    public sealed class EnterpriseComboEvaluation
    {
        public string EntrepreneurDefinitionId = string.Empty;
        public string EnterpriseDefinitionId = string.Empty;
        public double ExpectedScore;
        public double ScenarioP10;
        public double ScenarioP90;
        public double ScenarioCoverage;
        public List<string> ValuationGaps = new List<string>();
    }

    public enum StrategicRouteStance
    {
        Undecided,
        RedZone,
        Camp
    }

    [Serializable]
    public sealed class EnterpriseFocusPlan
    {
        public string PrimaryEnterpriseDefId = string.Empty;
        public string SecondaryEnterpriseDefId = string.Empty;
        public string OpeningAcceleratorDefId = string.Empty;
        public int AcceleratorTargetLevel;
        public Dictionary<string, double> EnterpriseTrackScores = new Dictionary<string, double>(StringComparer.Ordinal);
        public string SwitchCondition = string.Empty;
        /// <summary>基于当前可见牌面、角色循环、样式剩余次数与规则里程碑估算的本局剩余企业升级预算（<0 表示未估算）。</summary>
        public double EstimatedRemainingUpgrades = -1.0;
        public double UpgradeBudgetFromCharacters;
        public double UpgradeBudgetFromStylesAndSpecials;
        public double UpgradeBudgetFromRuleAndSpillover;
    }

    [Serializable]
    public sealed class ConsumptionExpectation
    {
        public bool HasGoldToScoreOutlet;
        public bool HasBasicToScoreOutlet;
        public int GoldReserveTarget;
        public int ReachableCardFinisherGoldTarget;
        /// <summary>结合记牌器得出的前瞻建设/特效资源预留线（保护 R3-R4 攒土/碎等抢建或连锁特效不被贱卖）。</summary>
        public int ReservedOriginium;
        public int ReservedShard;
        public int ReservedIron;
        public int ReservedGold;
        public double ExcessBasicLiquidationPressure;
        public double ScoreConversionBoost;
        public string Summary = string.Empty;
    }

    [Serializable]
    public sealed class EntrepreneurStrategicPlan
    {
        public string EntrepreneurDefId = string.Empty;
        // 艾格尼丝（A01）指令与双模式战术引擎 + 终局影响力最多冲刺
        public bool HasTacticalCommandEngine;
        public int CurrentCommandCount;
        public bool HasCleanupTacticReplay;
        public bool HasInfluenceMajorityFinalCheck;
        public int OwnBoardInfluenceCount;
        public int MaxOpponentBoardInfluenceCount;
        public bool NeedInfluenceMajoritySprint;
        // 骰子哥（D09）声望跨回合节奏：R1-R4 留声望等 5A 减费，拿到减费或终局集中兑现
        public bool HasPrestigeEngine;
        public bool HasPrestigeDiscount;
        public bool HoldPrestigeForDiscount;
        public int CurrentPrestigeCount;
        public int CleanupInvestmentGoldReserve;
        public int CleanupInvestmentBasicReserve;
        public int PrestigeGainPerInvestment = 1;
        public bool HasQuickInvestmentAction;
        // 第五号企业家（T09）移除回收保管载体（与 D09 声望彻底隔离）
        public bool HasRemovalStorageEngine;
        public int StoredRemovalTokenCount;
        public bool PreferPureOriginiumFromStorage;
        public bool PreferDeployFromStorage;
        // 保罗（P09）帮派循环闭环：移/换帮派触发脚下生子 -> 喂 1AB 调走或 5AB 刷资源 + 区块分散
        public bool HasGangRecycleLoop;
        public int DeployedGangCount;
        public int NonGangAtCityCount;
        public int GangDistinctRegionCount;
        public bool HasGangHarvestAction;
        public bool HasGangResourceEndgameOverride;
        public bool HasGangRegionScoringBonus;
        // 马丁（M13）图纸与核心指挥塔节奏：1AB 塞红蓝城市化，等 R3 双核塔再建，多建资源建筑做叠放底 + 塔高/宽铺分化
        public bool HasBlueprintStackPlan;
        public int CoreTowerCount;
        public bool WaitForCoreTowersBeforeBlueprintBuild;
        public bool PreferUrbanizationRedBlueInBlueprint;
        public bool PreferResourceFacilitiesForStackBase;
        public bool PreferTallSingleStack;
        public bool PreferWideMultipleStacks;
        // 通用标志：当前席位已激活的企业家专属快速/特殊行动数
        public int ActiveEntrepreneurActionCount;
    }

    [Serializable]
    public sealed class CharacterTimingPlan
    {
        /// <summary>第一行动轮（AR1）通用留牌基准阈值：角色当前即时净值低于此值时倾向留到第二行动轮（AR2）；AR2 自动归 0 必打。</summary>
        public double BaseAr1HoldThreshold = 8.0;
        /// <summary>当角色含企业特效且本局有“他人带升企业 / 差 1 级解锁更高特效”预期时的额外留牌门槛。</summary>
        public double EnterpriseSpecialWaitBonus;
        /// <summary>当角色偏重高倍率付费/换分但当前资金未齐时的额外留牌门槛。</summary>
        public double ConsumptionWaitBonus;
        /// <summary>本回合行动顺位中位于自己之后的玩家数量（越靠前，AR1 留牌等别人带升或先看对手落子的价值越高）。</summary>
        public int PlayersAfterSelfInRound;
        public bool HasAnyUnlockedEnterpriseSpecial;
        public bool OneStepFromNextEnterpriseSpecial;
        public string Reason = string.Empty;
    }

    [Serializable]
    public sealed class ComboSynergyPlan
    {
        /// <summary>己方已进场持续/被动触发器（如“你的影响力被移除/替换时叠标记换放子”或帮派循环）对每次移除己方影响力的补偿值。</summary>
        public double RemoveOwnTriggerBonusPerUse;
        /// <summary>是否已在持续区/奖励区激活“被移除触发补偿”发动机。</summary>
        public bool HasActiveRemoveOwnEngine;
        /// <summary>手牌/弃牌/待立区中是否存在尚未激活的“被移除触发补偿”持续卡（供盖牌阶段优先立发动机）。</summary>
        public bool HasInactiveRemoveOwnEngineInDeck;
        /// <summary>牌组中含主动移除己方影响力的卡牌数量。</summary>
        public int SelfRemoveSourceCount;
        /// <summary>第三层动态评估“1 次干员特派”的期望价值（严格不低于放弃特派直接拿 1 分的保底地板）。</summary>
        public double OperatorDispatchExpectedValue = 15.0;
        /// <summary>干员特派内层选干员的剩余回合有效使用次数折现因子（用于与放弃直接拿 1 分比较）。</summary>
        public double OperatorDispatchUsesFactor = 1.0;
        public string Summary = string.Empty;
    }

    [Serializable]
    public sealed class PublicCardTracker
    {
        // 1. 公开设施供应区与全图已建记牌
        public int SupplyEnterpriseSpecialFacilityCount;
        public int SupplyFreeMoveFacilityCount;
        public int SupplyExtraBuildFacilityCount;
        /// <summary>本局是否启用含万能色可回盒过渡设施（如感染者扩临时聚居点或同类 DIY 设施）。</summary>
        public bool HasWildcardRetirableFacilityInGame;
        public int SupplyWildcardRetirableCount;
        public int OwnBuiltWildcardRetirableCount;
        public int OwnOccupiedBoardSlots;
        public int BuiltEnterpriseSpecialFacilityCount;
        public int BuiltFreeMoveFacilityCount;
        public int SupplyHighlightOriginiumCost;
        public int SupplyHighlightShardCost;
        public int SupplyHighlightIronCost;
        // 2. 公开事件记牌
        public int UnrevealedRedLocations;
        public int UnrevealedYellowLocations;
        public int UnrevealedGreenLocations;
        public int RevealedEventCount;
        // 3. 本人角色牌库循环记牌（含流形等衍生卡）
        public int OwnHandCount;
        public int OwnDiscardCount;
        public int OwnCoveredCount;
        public int OwnPersistentCount;
        public int OwnTotalCharacterCount;
        // 4. 公开企业多人推进与共享标记记牌
        public Dictionary<string, int> OpponentEnterpriseActiveCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        public int TotalSharedSecurityMarkersOnBoard;
    }

    [Serializable]
    public sealed class OverflowActionPlan
    {
        /// <summary>边际补 1 动（+1 动，执行溢出队列第 N+1 位动作）的净价值。</summary>
        public double MarginalActionValue = 10.0;
        /// <summary>边际亏 1 动（-1 动，挤掉计划队列第 N 位动作）的损失价值；&lt; 0 表示未显式设置（派生自 MarginalActionValue），>= 0（含显式 0.0）直接使用。</summary>
        public double LostActionValue = -1.0;
        public string BestOverflowPurpose = string.Empty;

        /// <summary>统一动数增减计价：正数走补动（+MarginalActionValue），负数走亏动（-LostActionValue）。</summary>
        public double EvaluateActionDelta(double deltaActions)
        {
            if (deltaActions > 0.0) return deltaActions * Math.Max(0.0, MarginalActionValue);
            if (deltaActions < 0.0)
            {
                double lostUnit = LostActionValue >= 0.0 ? LostActionValue : Math.Max(0.0, MarginalActionValue);
                return deltaActions * lostUnit;
            }
            return 0.0;
        }
    }

    public enum TempoVariationKind
    {
        Standard,
        CompositePowerRush,
        ShardStarvedOutpost,
        TripleMilitaryEngine,
        ResourceSmoothCamp,
        Level2TimedEngine
    }

    [Serializable]
    public sealed class TempoVariationPlan
    {
        public TempoVariationKind Kind = TempoVariationKind.Standard;
        public string TargetStyleId = string.Empty;
        public int TargetDeclareRound;
        public int TargetDeclareActionRound;
        public int PlannedUsesRemaining;
        public int ReservedOriginium;
        public int ReservedShard;
        public int ReservedIron;
        public double RedZoneApproachBoost;
        public double StrandedCityTokenDispatchBonus;
        public bool StopLossTriggered;
        public string Reason = string.Empty;
    }

    [Serializable]
    public sealed class CityStyleBoardPlan
    {
        public int ExpectedWildcardCount;
        public List<string> PriorityEngineStyleIds = new List<string>();
        public List<string> DeclareOnlyStyleIds = new List<string>();
        public Dictionary<string, int> TargetDeclareCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        public string PrimaryPlannedStyleId = string.Empty;
        public List<int> ReservedPrimarySlots = new List<int>();
        public bool ProtectBoardFromSmallConsume;
        public List<int> AdjacencyReserveSlots = new List<int>();
        public string TargetLevel2StyleId = string.Empty;
        public int TargetLevel2LatestRound = 5;
        public bool Level2WindowMissed;
        public bool PreferDeclareBeforeOverlay;
        public int BlueprintRemainingCount;
        public bool HoldLowScoreUrbanizationForDualTowers;
        public string Summary = string.Empty;
    }

    [Serializable]
    public sealed class DynamicResourceOutletSpec
    {
        public string SourceId = string.Empty;
        public AssetValueKind ResourceKind;
        public int CapacityUnits;
        public double DeliverableGrossValue;
        public double ReservationUnitFloor;
        public bool IsCleanupOrQuickOutlet;
    }

    [Serializable]
    public sealed class CustomResourceScoringEntry
    {
        public AssetValueKind ResourceKind;
        public int UnitsPerBatch;
        public int PointsPerBatch;
    }

    [Serializable]
    public sealed class StrategicGoalHypothesis
    {
        public string GoalKey = string.Empty;
        public string Category = string.Empty; // city_style | enterprise | role_engine | resource_outlet
        public string DefinitionId = string.Empty;
        public int FinalTargetCount = 1;
        public int CompletedCount;
        public string NextStep = string.Empty;
        public int MissingCells;
        public int LatestUsefulRound = 8;
        public bool IsFeasible = true;
        public double ExpectedMarginalValue;
        public List<int> RequiredBoardSlots = new List<int>();
        public List<string> ExclusiveInstanceIds = new List<string>();
        public List<string> InvalidationConditions = new List<string>();
    }

    [Serializable]
    public sealed class StructuredOutletSpec
    {
        public string SourceId = string.Empty;
        public AssetDelta FixedCost = new AssetDelta();
        public int FlexibleTotalAmount;
        public List<AssetValueKind> FlexibleAllowedKinds = new List<AssetValueKind>();
        public int MaxUses = 1;
        public AssetDelta OutputDelta = new AssetDelta();
        public double DeliverableGrossValue;
        public bool IsCleanupOrQuick;
    }

    [Serializable]
    public sealed class DynamicBoardEnginePlan
    {
        public string BoardSignature = string.Empty;
        public bool HasActivePersistentDoubleUse;
        public double ActiveRemoveOwnTriggerBonusPerUse;
        public int SubstituteBasicTokenCount;
        public List<string> PaymentSubstitutionCardDefIds = new List<string>();
        public List<DynamicResourceOutletSpec> ResourceOutlets = new List<DynamicResourceOutletSpec>();
        public List<StructuredOutletSpec> StructuredOutlets = new List<StructuredOutletSpec>();
        public bool HasCustomResourceScoringProfile;
        public List<CustomResourceScoringEntry> CustomResourceScoringEntries = new List<CustomResourceScoringEntry>();
        public int NearBuildOriginiumTarget;
        public int NearBuildShardTarget;
        public int NearBuildIronTarget;
        public bool HasRedZoneShardDemand;
    }

    [Serializable]
    public sealed class StrategicContext
    {
        public string StrategyVersion = "yc.strategy.v6";
        public int SeatPlayerId = -1;
        public StrategicTriggerNode LastTriggerNode = StrategicTriggerNode.None;
        public int LastUpdatedRound;
        public int LastUpdatedRevision = -1;
        public int LastOwnFacilityInstanceCount = -1;
        public int LastOwnDeclaredStyleCount = -1;
        public string LastOwnBoardEngineSignature = string.Empty;
        public bool Dirty;
        public bool EndgameModeActive;
        public StrategicRouteStance RouteStance = StrategicRouteStance.Undecided;
        public double RouteConfidence;
        public string RouteReason = string.Empty;
        public string SelectedEntrepreneurId = string.Empty;
        public List<string> PreferredEnterpriseIds = new List<string>();
        public Dictionary<string, double> EnterpriseOpeningScores = new Dictionary<string, double>(StringComparer.Ordinal);
        public EnterpriseFocusPlan EnterpriseFocus;
        public ConsumptionExpectation Consumption;
        public EntrepreneurStrategicPlan EntrepreneurPlan;
        public CharacterTimingPlan CharacterTiming;
        public ComboSynergyPlan ComboSynergy;
        public OverflowActionPlan OverflowAction;
        public TempoVariationPlan TempoVariation;
        public CityStyleBoardPlan StyleBoardPlan;
        public PublicCardTracker CardTracker;
        public DynamicBoardEnginePlan DynamicBoardEngines;
        public List<EnterpriseComboEvaluation> EnterpriseComboScores = new List<EnterpriseComboEvaluation>();
        public StyleDirectionPlan PrimaryStyleDirection;
        public StyleDirectionPlan BackupStyleDirection;
        public List<StrategicGoalHypothesis> ActiveGoals = new List<StrategicGoalHypothesis>();
        public Dictionary<string, double> BaseRolePreferences = new Dictionary<string, double>(StringComparer.Ordinal);
        public Dictionary<string, double> SynergyRolePreferences = new Dictionary<string, double>(StringComparer.Ordinal);
        public Dictionary<string, double> RolePreferences = new Dictionary<string, double>(StringComparer.Ordinal);
        public List<string> SynergyTags = new List<string>();
        public List<StrategicValueAdjustment> ValueAdjustments = new List<StrategicValueAdjustment>();
        public List<string> InvalidationConditions = new List<string>();
    }
}
