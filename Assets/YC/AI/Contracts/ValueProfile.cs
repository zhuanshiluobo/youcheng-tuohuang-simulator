using System;
using System.Collections.Generic;
using YC.Domain.Rules;

namespace YC.AI.Contracts
{
    public enum AssetValueKind
    {
        Originium,
        OriginiumShard,
        Iron,
        PureOriginium,
        GoldVoucher,
        Score
    }

    [Serializable]
    public sealed class EffectReferenceEntry
    {
        public string EffectKey = string.Empty;
        public double MinValue;
        public double MaxValue;
        public double DefaultValue;
        public bool IsApproximate;
        public bool IsCalibrated = true;
        public string Note = string.Empty;
    }

    [Serializable]
    public sealed class SpecialMarkerValueDefinition
    {
        public string MarkerDefinitionId = string.Empty;
        public double[] RoundValues = new double[8];
        public bool IsCalibrated;
        public string Note = string.Empty;
    }

    [Serializable]
    public sealed class LuaScriptSummaryBinding
    {
        public string ContentId = string.Empty;
        public string ScriptRelativePath = string.Empty;
        public string ExpectedSha256 = string.Empty;
        public string Version = "1.0.0";
        public CandidateEffectSummary StaticSummary = new CandidateEffectSummary();
    }

    [Serializable]
    public sealed class EndgameScoringConfig
    {
        public int PureOriginiumScorePerUnit = 1;
        public int IronUnitsPerScore = 6;
        public int OriginiumShardUnitsPerScore = 8;
        public int OriginiumUnitsPerScore = 9;
        public double TailFractionDiscount = 0.35;
        public double GoldVoucherTiebreakWeight = 0.05;
    }

    /// <summary>
    /// P1 公共数值模型配置包（版本化，单局固定）。
    /// </summary>
    [Serializable]
    public sealed class ValueProfile
    {
        /// <summary>离线训练诊断：记录当前席位决策期间实际读取过的企业/双企/城市样式条件叠加层键（未开启时为 null，零开销）。</summary>
        [ThreadStatic] private static HashSet<string> overlayAccessSink;

        public static HashSet<string> OverlayAccessSink
        {
            get => overlayAccessSink;
            set => overlayAccessSink = value;
        }

        public static void RecordOverlayAccess(string prefix, string key)
        {
            var sink = overlayAccessSink;
            if (sink == null || string.IsNullOrEmpty(key)) return;
            sink.Add(prefix + key);
        }

        public string ProfileVersion = "yc.value_profile.v1";
        public Dictionary<AssetValueKind, double> ReferencePrices = new Dictionary<AssetValueKind, double>();
        public Dictionary<string, EffectReferenceEntry> EffectReferenceValues = new Dictionary<string, EffectReferenceEntry>(StringComparer.Ordinal);
        /// <summary>每类资产 1..8 回合的用途修正比例 c[x, r]，索引 0..7 对应第 1..8 回合。</summary>
        public Dictionary<AssetValueKind, double[]> RoundConversionCurves = new Dictionary<AssetValueKind, double[]>();
        /// <summary>第三层效果价值曲线 c_eff[effectKey, r]（索引 0..7 对应第 1..8 回合，有效值 = 基础效果值 * (1 + c_eff)）。</summary>
        public Dictionary<string, double[]> EffectRoundCurves = new Dictionary<string, double[]>(StringComparer.Ordinal);
        public Dictionary<string, SpecialMarkerValueDefinition> SpecialMarkerValues = new Dictionary<string, SpecialMarkerValueDefinition>(StringComparer.Ordinal);
        public List<LuaScriptSummaryBinding> LuaSummaryBindings = new List<LuaScriptSummaryBinding>();
        public EndgameScoringConfig ScoringConfig = new EndgameScoringConfig();
        public double ActionOpportunityCostScale = 1.0;
        public double OpponentHarmWeight = 0.35;
        /// <summary>可训练公共空间/策略势能系数（均按通用地图拓扑与规则机制定义，由离线自对弈训练校准）。</summary>
        public double RedZoneApproachPotential = 0.0;
        public double RedZoneEntryBonus = 0.0;
        public double CityMoveBaseBonus = 0.0;
        public double UnrevealedCityMoveEventScale = 1.0;
        public double HarvestSpatialScale = 1.0;
        public double RegionControlScale = 1.0;
        public double RegionEarlyWeight = 0.35;
        public double RegionAbandonDeficit = 3.0;
        public double RegionSafeLead = 2.5;
        public double CityStyleGapScale = 1.0;
        public double BuildFacilityBoardProgressBonus = 0.0;
        public double SpecialActionScale = 1.0;
        /// <summary>第三层第一行动轮（AR1）角色牌留到第二行动轮（AR2）的阈值缩放系数（0=关闭留牌，1=标准动态阈值）。</summary>
        public double Ar1CharacterHoldThresholdScale = 1.0;
        /// <summary>第三层战略调节参数包（按模式环境与企业家独立可训，严禁触碰第一层静态参考价）。</summary>
        public StrategicTuningParams StrategicTuning = new StrategicTuningParams();
        /// <summary>第二/三层全量空间、区控、样式、经济与企业前瞻公式可训练参数包（全面消除硬编码魔数，默认严格等价既有基准常数）。</summary>
        public TacticalFormulaParams FormulaTuning = new TacticalFormulaParams();
        /// <summary>当前生效的企业家第三层专属调节参数（仅企业家模式运行时解析赋值；DIY 企业家自动回退 default）。</summary>
        public EntrepreneurLayer3Params ActiveEntrepreneurTuning;
        /// <summary>当前规则环境激活的按企业策略调节字典与企业双留协同矩阵（DIY 企业自动回退 default / 0）。</summary>
        public Dictionary<string, EnterpriseStrategyOverlay> ActiveEnterpriseProfiles;
        public Dictionary<string, double> ActiveEnterprisePairSynergies;
        /// <summary>当前规则环境激活的按城市样式策略调节字典（DIY 城市样式自动回退 default）。</summary>
        public Dictionary<string, CityStyleStrategyOverlay> ActiveCityStyleProfiles;
        /// <summary>当前席位已合成的企业策略加权叠加摘要（无企业时为 null）。</summary>
        public EnterpriseStrategyOverlay ActiveSeatEnterpriseOverlay;
        /// <summary>当前席位已合成的主攻城市样式策略叠加摘要（无主攻样式时为 null）。</summary>
        public CityStyleStrategyOverlay ActiveSeatCityStyleOverlay;

        public EnterpriseStrategyOverlay ResolveEnterpriseOverlay(string enterpriseDefId)
        {
            var dict = ActiveEnterpriseProfiles;
            if (dict == null || dict.Count == 0) return null;
            RecordOverlayAccess("ent:", enterpriseDefId);
            if (!string.IsNullOrEmpty(enterpriseDefId) && dict.TryGetValue(enterpriseDefId, out var ov))
                return ov;
            dict.TryGetValue("default", out var defOv);
            return defOv;
        }

        public double ResolveEnterprisePairSynergy(string defA, string defB)
        {
            if (ActiveEnterprisePairSynergies == null || string.IsNullOrEmpty(defA) || string.IsNullOrEmpty(defB) ||
                string.Equals(defA, defB, StringComparison.Ordinal))
                return 0.0;
            string key = string.CompareOrdinal(defA, defB) < 0 ? (defA + "|" + defB) : (defB + "|" + defA);
            RecordOverlayAccess("pair:", key);
            return ActiveEnterprisePairSynergies.TryGetValue(key, out double syn) ? syn : 0.0;
        }

        public CityStyleStrategyOverlay ResolveCityStyleOverlay(string cityStyleId)
        {
            var dict = ActiveCityStyleProfiles;
            if (dict == null || dict.Count == 0) return null;
            RecordOverlayAccess("style:", cityStyleId);
            if (!string.IsNullOrEmpty(cityStyleId) && dict.TryGetValue(cityStyleId, out var ov))
                return ov;
            dict.TryGetValue("default", out var defOv);
            return defOv;
        }
        /// <summary>
        /// 按规则环境分流的参数叠加层（键：core / enterprise / infected / entrepreneur）。
        /// 仅覆盖二/三层动态曲线、姿态与策略参数，100% 共享第一层静态 ReferencePrices 与 EffectReferenceValues。
        /// </summary>
        public Dictionary<string, RuleEnvironmentProfile> EnvironmentProfiles = new Dictionary<string, RuleEnvironmentProfile>(StringComparer.OrdinalIgnoreCase);
        /// <summary>
        /// 按企业家 definitionId 分流的第三层专属参数叠加层（官方 5 位企业家 A01/D09/M13/P09/T09，DIY 自动回退 default）。
        /// </summary>
        public Dictionary<string, EntrepreneurLayer3Params> EntrepreneurProfiles = new Dictionary<string, EntrepreneurLayer3Params>(StringComparer.OrdinalIgnoreCase);

        public static AssetValueKind ToAssetKind(ResourceType resourceType)
        {
            switch (resourceType)
            {
                case ResourceType.Originium: return AssetValueKind.Originium;
                case ResourceType.OriginiumShard: return AssetValueKind.OriginiumShard;
                case ResourceType.Iron: return AssetValueKind.Iron;
                case ResourceType.PureOriginium: return AssetValueKind.PureOriginium;
                case ResourceType.GoldVoucher: return AssetValueKind.GoldVoucher;
                default:
                    throw new ArgumentOutOfRangeException(nameof(resourceType), resourceType, $"Unsupported ResourceType '{resourceType}' for AssetValueKind.");
            }
        }
    }

    /// <summary>
    /// 第三层通用战略调节参数（仅覆盖长期规划：路线倾向、样式规划、万能设施重塑、干员特派、记牌器消费预期、企业连携等；
    /// 二层即时战术评估全局统一，不在此拆分）。
    /// </summary>
    [Serializable]
    public sealed class StrategicTuningParams
    {
        public double RouteStanceRedZoneBias = 0.0;
        public double StyleCellPenalty = 6.0;
        public double WildcardStyleCellPenalty = 4.2;
        public double WildcardHighStyleBonus = 4.0;
        public double WildcardBuildBonusEarly = 9.0;
        public double WildcardBuildBonusLate = 5.0;
        public double WildcardRetireSlotBonus = 4.0;
        public double DispatchExpectedUsesScale = 1.0;
        public double ReservationWeightScale = 1.0;
        public double LiquidationPressureScale = 1.0;
        public double ScoreConversionScale = 1.0;
        public double EnterpriseCoopBonusScale = 1.0;
        public double RemoveOwnSynergyScale = 1.0;

        public StrategicTuningParams Clone() => (StrategicTuningParams)MemberwiseClone();
    }

    /// <summary>
    /// 第三层路线方向盘参数块（RedZone 或 Camp 姿态如何驱动第二层即时价值判断）。
    /// </summary>
    [Serializable]
    public sealed class RouteOverlaySpec
    {
        public double ActionOpportunityCostScale = 1.45;
        public double RedZoneApproachPotential = 9.20;
        public double RedZoneEntryBonus = 12.13;
        public double CityMoveBaseBonus = 1.9996;
        public double UnrevealedCityMoveEventScale = 1.10;
        public double HarvestSpatialScale = 0.70;
        public double RegionControlScale = 0.68;
        public double CityStyleGapScale = 0.9724;
        public double BuildFacilityBoardProgressBonus = 13.67;
        public double SpecialActionScale = 1.08;

        public RouteOverlaySpec Clone() => (RouteOverlaySpec)MemberwiseClone();
    }

    /// <summary>
    /// 全量空间、区控、城市样式、经济变现、企业前瞻与关系账本公式参数包：
    /// 将原先散落在 SpatialValuationService / OneStepCityStyleEvaluator / TacticalDecisionService /
    /// EffectSpecValuationAnalyzer / EnterpriseAndFacilityValuationService / BotInteractionCandidateBuilder
    /// 中的硬编码魔数统一抽取为可序列化、可按规则环境独立寻参的显式配置，默认值与原实现保持一致。
    /// </summary>
    [Serializable]
    public sealed class TacticalFormulaParams
    {
        // --- A. 区控概率曲线与对抗核心（12 维） ---
        public double OpponentHarmWeight = 0.37;
        public double RegionEarlyWeight = 0.25;
        public double RegionAbandonDeficit = 2.4113;
        public double RegionSafeLead = 3.70;
        public double RegionRoundExponent = 1.35;
        public double RegionLeadScaleBase = 0.65;
        public double RegionLeadScaleDecay = 0.30;
        public double RegionWinTieBaseProb = 0.28;
        public double RegionWinTieDecay = 0.18;
        public double RegionTieProbBase = 0.24;
        public double RegionTieProbDecay = 0.16;
        public double RegionDeficitProbBase = 0.20;
        public double RegionDeficitExponent = 1.50;

        // --- B. 红区/外圈空间采集解耦、探索与未揭露期望（10 维） ---
        public double RedZoneLocationHarvestMult = 1.00;
        public double OuterZoneLocationHarvestMult = 1.00;
        public double HarvestBaseOffset = 0.55;
        public double HarvestPerRoundSlope = 0.38;
        public double HarvestHorizonCap = 3.80;
        public double HarvestSlotScale = 0.36;
        public double ExploreFutureYieldScale = 0.35;
        public double UnrevealedRedExpectedUnits = 2.20;
        public double UnrevealedYellowExpectedUnits = 1.80;
        public double UnrevealedGreenExpectedUnits = 1.50;

        // --- C. 城市目的地、邻接辐射、离开留子与红区推进斜率（12 维） ---
        public double CityDestSelfWeight = 0.55;
        public double CityDestAdjWeight = 0.22;
        public double CityDestHorizonOffset = 0.70;
        public double CityDestHorizonSlope = 0.45;
        public double CityDestHorizonCap = 4.50;
        public double CityDepartureRetentionRatio = 0.45;
        public double RedApproachRampR1 = 0.55;
        public double RedApproachRampR2 = 0.85;
        public double RedApproachRampR3 = 1.25;
        public double RedEntryRampR4 = 1.15;
        public double RedEntryRampR5 = 0.90;
        public double RedEntryRampR6 = 0.65;
        public double RedEntryInnerUnrevealedRatio = 0.70;
        public double TwoHopSecondMoveDiscount = 0.90;

        // --- D. 航道过路费与落子/移子/替换/拔子空间奖惩（13 维） ---
        public double RouteOwnCityTrafficWeight = 2.50;
        public double RouteOppCityTrafficWeight = 2.00;
        public double RouteHorizonOffset = 0.40;
        public double RouteHorizonSlope = 0.30;
        public double RouteHorizonCap = 3.00;
        public double SlotOwnCityFootPenalty = 4.00;
        public double SlotDuplicateOwnPenalty = 2.50;
        public double MoveOwnFromHarvestLossRatio = 0.65;
        public double MoveOppHarvestSwingScale = 0.35;
        public double ReplaceOwnSlotPenalty = 12.00;
        public double ReplaceOppHarvestBonusRatio = 0.25;
        public double ReplaceTempoFlatBonus = 3.00;
        public double RemoveOwnHarvestLossRatio = 0.65;
        public double RemoveOwnBasePenalty = 9.00;
        public double RemoveOwnDuplicatePenalty = 4.00;
        public double RemoveOppBaseBonus = 2.50;
        public double RemoveOppLocResourceScale = 0.12;
        public double RemoveOppRouteScale = 0.75;

        // --- E. 城市样式一步匹配与棋盘预留（8 维） ---
        public double StyleGapBaseUnit = 6.00;
        public double StylePrimaryDirectionMult = 1.40;
        public double StyleScoreTiltBase = 0.75;
        public double StyleScoreTiltSlope = 0.15;
        public double StyleImmediateScoreMult = 7.50;
        public double StyleImmediateFlatBonus = 8.00;
        public double StyleMultiDeclareMult = 1.35;
        public double StyleReservedSlotImproveBonus = 3.50;
        public double StyleReservedSlotProtectPenalty = 4.00;
        public double PrimaryStyleActionBonus = 6.00;

        // --- F. 主行动机会成本、边际亏动倍率、租期配对与交互关系账本（7 维） ---
        public double MainActionOpportunityBaseCost = 4.00;
        /// <summary>边际亏动相对边际补动（OverflowAction.MarginalActionValue）的痛感倍率（因边际收益递减，通常 >= 1.0）。</summary>
        public double LostActionValueMultiplier = 1.08;
        public double DelayedRemoveRentalBonusEarly = 3.00;
        public double DelayedRemoveRentalBonusLate = 2.00;
        public double RelationLambda = 5.00;
        public double RelationHalfScale = 30.00;
        public double RelationClampLimit = 12.00;

        // --- G. 经济出售变现、资源减免与企业升级/开局选企前瞻（25 维） ---
        public double SaleLiqWithOutletRate = 0.28;
        public double SaleLiqWithOutletCap = 10.00;
        public double SaleLiqNoOutletRate = 0.16;
        public double SaleLiqNoOutletCap = 6.00;
        public double ReservationBreachUnitPenalty = 4.50;
        public double SalePreviewSpreadScale = 0.65;
        public double SalePreviewRemainderUnitBonus = 1.20;
        public double ResourceDiscountUnitValue = 3.00;
        public double SharedCompanyInfluencePlaceRatio = 0.45;
        public double EnterpriseFutureTriggerSlope = 0.34;
        public double EnterpriseStep2Discount = 0.42;
        public double EnterpriseStep3Discount = 0.26;
        public double EnterpriseProgressionNeutralMult = 0.95;
        public double EnterpriseProgressionDeltaScale = 0.70;
        public double T1EnterpriseTrackScoreScale = 0.55;
        public double T1InitialLevel1Weight = 1.25;
        public double T1EarlyAcceleratorBonus = 4.00;
        public double T1BuildOrActionSpecialBonus = 4.50;
        public double T1ResourceEconomyBonus = 3.00;
        public double T1ScoreOutletBonus = 3.50;
        public double T1DefenseOrInfluenceBonus = 2.50;
        public double T1SharedPoolPreference = 1.50;
        public double T1MultiKeepComplementaryBonus = 4.00;
        public double DispatchReturnBasicCardBonus = 8.00;
        public double FacilityDirectVpSlotBonus = 4.50;
        public double ZeroVpSlotScarcityPenalty = 5.50;
        public double ExcessGoldBuildLiquidationScale = 1.00;
        public double GoldToScoreOutletCostRatio = 0.62;
        public double EnterpriseEmptyLv1LookaheadBoost = 4.50;
        public double EnterpriseUpgradeBudgetScale = 1.00;
        public double EnterpriseOppSpilloverRate = 0.18;
        public double EnterpriseEarlySpecialOrderWeight = 0.14;
        public double EnterpriseExtraDispatchScale = 1.00;

        // --- H. 空间估值深化：探红区边路亏动、强矿占领/清子封锁/失守/吸矿、对称红区门户保护与多子折扣（46 维） ---
        public double LocationTargetHarvestScale = 0.55;
        public double LocationTargetRegionScale = 0.50;
        public double LocationFallbackHarvestScale = 0.50;
        public double DuplicateCubeHarvestRetention = 0.12;
        public double RemoveOwnCityFootSynergyRatio = 0.45;
        public double RemoveOppCityFootScale = 0.55;
        public double RemoveOppDuplicateAnchorScale = 0.25;
        public double ExploreRedPathMinApproach = 1.50;
        public double ExploreRedPathEarlyHarvestCredit = 0.65;
        public double ExploreRedPathMinLostShare = 0.25;
        public double ExploreRedPathBlockProb1Threat = 0.40;
        public double ExploreRedPathBlockProb1Safe = 0.20;
        public double ExploreRedPathBlockProbMultiThreat = 0.12;
        public double ExploreRedPathBlockProbMultiSafe = 0.05;
        public double ExploreRedPathFarHopDecay = 0.70;
        public double RegionDeficitProbDecay = 0.10;
        public double RouteBaseTrafficWeight = 1.00;
        public double StrongholdHorizonCap = 4.40;
        public double StrongholdHorizonOffset = 0.75;
        public double StrongholdHorizonSlope = 0.75;
        public double StrongholdHighMineThreshold = 0.45;
        public double StrongholdEmptyMult = 0.65;
        public double StrongholdFullSlotBonus = 0.25;
        public double StrongholdOwnCubeMult = 0.48;
        public double StrongholdRichnessOffset = 0.65;
        public double StrongholdRichnessCap = 1.35;
        public double StrongholdOppDenialBase = 0.40;
        public double StrongholdOppDenialHarmSlope = 0.50;
        public double StrongholdOppExtraSlope = 0.75;
        public double StrongholdOppDenialLowMineScale = 0.35;
        public double StrongholdOppDenialTollWeight = 0.65;
        public double StrongholdOppDenialTollFloor = 0.20;
        public double RedApproachRetreatPenaltyRatio = 1.00;
        public double RedGatewayLeaveBasePenalty = 0.55;
        public double RedGatewayLeaveFirstOrderBonus = 0.75;
        public double StrongholdHoldLossResCap = 2.50;
        public double StrongholdHoldHorizonOffset = 1.15;
        public double StrongholdHoldHorizonCap = 4.60;
        public double StrongholdHoldThreatAdjMult = 1.35;
        public double StrongholdHoldThreatBaseMult = 1.10;
        public double MinePullMinThreshold = 0.70;
        public double MinePullHop1Weight = 0.45;
        public double MinePullHop2Weight = 0.28;
        public double UnboundMultiInfluenceDiscount = 0.85;
        public double UnboundPlace2ndDiscount = 0.90;
        public double UnboundPlace3rdDiscount = 0.80;

        // --- I. 城市样式棋盘规划、互斥成本、宣告引擎与主攻目标（16 维） ---
        public double StyleScoreTiltCap = 1.25;
        public double StylePrimaryFitDropPenalty = 8.00;
        public double StyleAdjReserveSynergyBonus = 2.50;
        public double StyleAdjReserveMismatchPenalty = 1.50;
        public double StyleExclBuildCostRatio = 0.35;
        public double ActiveStyleGoalMarginalScale = 0.25;
        public double ActiveStyleGoalCap = 12.00;
        public double StylePlanEngineUseRate = 0.70;
        public double StylePlanEngineUseCap = 3.50;
        public double StylePlanRepeatDiscount = 0.35;
        public double StylePlanRedeclareDiscount = 0.15;
        public double StylePlanMissedL2Discount = 0.25;
        public double StyleDeclareEngineRate = 0.45;
        public double StyleDeclareEngineCap = 18.00;
        public double StyleDeclareBeforeOverlayBonus = 5.00;
        public double WildcardMissingCellRatio = 0.45;

        // --- J. 路线姿态评分、节奏变体、留牌阈值、经济预留与清算（35 维） ---
        public double RouteStanceUnrevRedWeight = 2.00;
        public double RouteStanceRivalCityPenalty = 3.00;
        public double RouteStanceRivalInfWeight = 0.75;
        public double RouteStanceSelfInRedBonus = 6.00;
        public double RouteStanceCrowdedRedCampBonus = 4.50;
        public double RouteStanceHighShardBonus = 4.50;
        public double RouteStanceMidShardBonus = 2.50;
        public double RouteStanceRichBoardCampBonus = 3.00;
        public double RouteStanceFullBoardRedBonus = 2.50;
        public double RouteStanceStyleCloseCampBonus = 5.00;
        public double RouteStanceCompositeRedBonus = 5.50;
        public double RouteStanceSmoothCampBonus = 3.50;
        public double RouteStancePoorCampPenalty = 3.50;
        public double RouteStanceSwitchHysteresis = 2.50;
        public double TempoCompositeRedApproachBoost = 5.00;
        public double TempoOutpostDispatchBonus = 4.50;
        public double RolePrefEarlyEcoBonus = 4.50;
        public double RolePrefLateGoldFinisherBonus = 6.50;
        public double Ar1HoldBaseEarly = 8.00;
        public double Ar1HoldBaseLate = 6.00;
        public double Ar1HoldNoEntSpecBonus = 10.00;
        public double Ar1HoldHighEntSpecBonus = 5.00;
        public double Ar1HoldAnyEntSpecBonus = 3.00;
        public double Ar1HoldConsumptionWaitBonus = 4.00;
        public double DefaultGoldReserveTarget = 18.00;
        public double EnterpriseOutletGoldReserveBase = 30.00;
        public double LiquidationOutletPressureBoost = 0.25;
        public double LiquidationNoOutletMult = 0.75;
        public double LiquidationPressureCap = 2.20;
        public double ScoreConversionBaseBoost = 2.50;
        public double ScoreConversionPressureSlope = 5.50;
        public double ScoreConversionRichOutletBonus = 2.50;
        public double OverflowActionFloor = 5.00;
        public double OverflowMarginalValueCap = 22.00;
        public double OpponentTiedRegionWeight = 0.25;

        // --- K. 动态边际定价与出口预留（25 维） ---
        public double EarlyShardScarcityUnitPremium = 1.15;
        public double InventoryOverflowDecayRate = 0.30;
        public double EndgameStepWeightR8OneActInOutlet = 0.15;
        public double EndgameStepWeightR8OneActExcess = 0.78;
        public double EndgameStepWeightR8TwoActInOutlet = 0.10;
        public double EndgameStepWeightR8TwoActExcess = 0.50;
        public double EndgameStepWeightR7Excess = 0.28;
        public double RemoveOwnObserverBaseRatio = 0.52;
        public double RemoveOwnObserverOddPairRatio = 0.65;
        public double RemoveOwnObserverR8EmptyRatio = 0.40;
        public double RemoveOwnObserverCleanupNetRatio = 0.55;
        public double RemoveOwnAbilityObserverRatio = 0.48;
        public double NextLevelEnterpriseOutletDiscount = 0.60;
        public double EnterpriseOutletActionCostRatio = 0.30;
        public double CityStyleOutletActionCostRatio = 0.25;
        public double GoldFinisherReserveFloorRatio = 0.90;
        public double StrategicBasicReserveFloorMult = 1.12;
        public double NearFacilityDeficitBoost = 1.15;
        public double NearFacilityDeficitBoostWithSub = 0.50;
        public double GoldSaturationCapScale = 1.00;
        public double BasicSaturationCapScale = 1.00;
        public double FuelOutletFloorPassThroughRatio = 0.76;
        public double FuelOutletFixedPartPremium = 1.15;
        public double FuelOutletGoldFloorCapMult = 2.20;
        public double FuelOutletBasicFloorCapMult = 2.60;

        // --- L. 企业估值、4×5 轨距 DP 与企业战略规划深化（35 维） ---
        public double EnterpriseSpecialAnchorRoundDiscount = 0.03;
        public double EnterpriseDepartmentMaxBlendWeight = 0.35;
        public double EnterpriseSpecialLevelBonus = 0.40;
        public double EnterpriseOfficeSpecialOverflowRatio = 0.65;
        public double EnterpriseFutureTriggersCap = 2.00;
        public double EnterpriseHighUpperPayoffThreshold = 12.00;
        public double EnterpriseMilestoneValueCap = 56.00;
        public double EnterpriseDelayedTriggerStepDecay = 0.25;
        public double EnterpriseOfficeExtraTriggerBonus = 0.45;
        public double EnterpriseSpecialComplementRatio = 0.36;
        public double EnterpriseStep4RelativeRatio = 0.68;
        public double EnterpriseStep5RelativeRatio = 0.45;
        public double EnterpriseUnreachableStepDiscount = 0.25;
        public double EnterpriseUpgradeFocusLateDecay = 0.65;
        public double EnterpriseSameTrackSpecialSatDecay = 0.78;
        public double EnterpriseDpStep2Base = 0.78;
        public double EnterpriseDpStep3Base = 0.72;
        public double EnterpriseDpStep4PlusBase = 0.68;
        public double EnterpriseEarlyOrderStep1Cap = 8.00;
        public double EnterpriseEmptyLv1OrderScale = 0.55;
        public double EnterpriseProgressionDeltaStepCap = 46.00;
        public double EnterpriseSharedPoolBaseBonus = 6.00;
        public double EnterpriseSharedPoolSoloPenalty = 4.00;
        public double EnterpriseFocusPairSynergyWeight = 0.35;
        public double EnterpriseUnlockedLevelTrackCredit = 6.50;
        public double T1EnterpriseSpecialLevelBonus = 2.00;
        public double T1MultiKeepExtraRoleSlope = 0.15;
        public double EnterpriseUpgradePrimaryFocusBonus = 1.80;
        public double EnterpriseUpgradeSecondaryFocusBonus = 0.60;
        public double EnterpriseAccelLv1UnlockBonus = 8.50;
        public double EnterpriseAccelLv2UnlockBonus = 5.00;
        public double RhineDeptRank2Discount = 0.68;
        public double RhineDeptRank3Discount = 0.45;
        public double EnterpriseUpgradeAllPlayersPenalty = 1.50;
        public double SwitchDepartmentValue = 6.00;

        // --- M. 效果估值、建设/余金/售卖、角色与特动候选塑造（41 维） ---
        public double PinnedPlacementStrandedRatio = 0.60;
        public double LostActionValueCap = 28.00;
        public double OpponentBenefitPenaltyRatio = 0.60;
        public double CityMoveRedExhaustedFactor = 0.20;
        public double CityMoveNoTargetFactor = 0.25;
        public double CityMoveAllRevealedFactor = 0.35;
        public double CityMoveWaiveCostBonus = 3.00;
        public double ExploreFlatMechanismValue = 8.00;
        public double CharacterDoubleUseGrantValue = 10.00;
        public double CityStyleLostChargePenalty = 6.00;
        public double CharacterCardToHandValue = 6.00;
        public double CarrierSupplyStarvationPenalty = 18.00;
        public double CubeCarrierDrainUnitPenalty = 3.50;
        public double SalePreviewIronRemWeight = 1.25;
        public double SalePreviewLateCap = 16.00;
        public double SalePreviewEarlyRemRatio = 0.45;
        public double BuildSpecDirectVpSlotScale = 0.50;
        public double BuildSpecEntryEffectEstimate = 8.00;
        public double BuildSpecDeckSearchBonus = 5.50;
        public double PersistentCharacterRoundSlope = 0.12;
        public double CharacterSecondaryModeWeight = 0.25;
        public double CharacterDoubleUseConsumeCost = 4.00;
        public double SameTurnUnlockHurdle = 16.00;
        public double SameTurnUnlockGainDiscount = 0.85;
        public double NegativeVpFacilityPenalty = 10.00;
        public double BuildScoreConvPrimaryMult = 0.70;
        public double BuildScoreConvSecondaryMult = 0.55;
        public double ExcessGoldRatioR6 = 0.52;
        public double ExcessGoldRatioR7 = 0.68;
        public double ExcessGoldRatioR8 = 0.88;
        public double ExcessGoldZeroVpDiscount = 0.45;
        public double OverlayDeclarableSlotPenalty = 12.00;
        public double OverlayReservedSlotPenalty = 6.00;
        public double Finite2UseSavePenalty = 5.00;
        public double Finite1UseSavePenalty = 8.00;
        public double MultiStyleSpecial2xBonus = 4.00;
        public double MultiStyleSpecial3xBonus = 7.00;
        public double SaleDeadGoldMult = 1.05;
        public double SupplyRetireOwnedUniqueBase = 14.00;
        public double SupplyRetireWeakZeroVpBonus = 8.00;
        public double WildcardPanelRetireBonus = 6.00;

        // --- N. 企业家模式专属战术与选角公式（12 维） ---
        public double EntrepreneurMajoritySprintBonus = 4.50;
        public double EntrepreneurR8ProtectInfPenalty = 5.00;
        public double EntrepreneurPreservePrestigePenalty = 4.50;
        public double EntrepreneurHoldPrestigePenalty = 22.00;
        public double EntrepreneurGangRecycleBonus = 14.00;
        public double EntrepreneurGangReplaceRefundUnit = 9.50;
        public double EntrepreneurFaceRemoveObserverBonus = 11.00;
        public double EntrepreneurFaceScoringModBonus = 10.00;
        public double EntrepreneurFaceFreeCollectBonus = 10.00;
        public double EntrepreneurFaceCityDestBonus = 8.00;
        public double EntrepreneurBlueprintStackBonus = 19.50;
        public double EntrepreneurStorageRemoveOwnBonus = 4.50;

        // --- O. 岩蹄安保公司影响力操作与升级矩阵公式（34 维） ---
        public double CompanyPlaceSharedContractMult = 0.72;
        public double CompanyPlaceProspectBase = 0.30;
        public double CompanyPlaceProspectSlope = 0.70;
        public double CompanyPlaceOppLeakScale = 0.35;
        public double CompanyPlaceFeedOppPenalty = 0.45;
        public double CompanyMoveActiveScale = 0.65;
        public double CompanyMoveProspectBase = 0.20;
        public double CompanyMoveProspectSlope = 0.45;
        public double CompanyMoveNoContractScale = 0.05;
        public double CompanyContractExpectedSelfLowLvAdd = 1.50;
        public double CompanyContractExpectedSelfHighLvAdd = 0.50;
        public double CompanyContractExpectedOppCoPlayAdd = 1.80;
        public double CompanyContractMarkerScaleBase = 0.25;
        public double CompanyContractMarkerScaleSlope = 0.1875;
        public double CompanyContractMarkerScaleCap = 1.75;
        public double CompanyContractRaceBehind2Factor = 0.60;
        public double CompanyContractRaceBehind1Factor = 0.85;
        public double CompanyProspectWeightLv4 = 0.70;
        public double CompanyProspectWeightLv3 = 0.50;
        public double CompanyProspectWeightLv2 = 0.35;
        public double CompanyProspectWeightLv1 = 0.25;
        public double CompanyProspectWeightLv0 = 0.15;
        public double CompanyPairSetupAddWeight = 0.35;
        public double CompanyPairSetupRemoveWeight = 0.30;
        public double CompanyProspectRegionScale = 0.25;
        public double CompanyEarlyRoutePenalty = 0.15;
        public double CompanyDuplicateLocPenalty = 0.35;
        public double CompanyProspectHarvestScale = 0.55;
        public double CompanyMoveProspectFromLossScale = 0.45;
        public double CompanyRemoveUnownedProspectPenalty = 1.00;
        public double CompanyRemoveUnownedBasePenalty = 0.25;
        public double CompanyRemoveOppBaseScale = 0.50;
        public double CompanyReplaceSelfOwnedRetentionBonus = 1.00;
        public double CompanyReplaceOppTempoScale = 0.60;

        // --- P. 入场落点优先级：拓扑、顺位、已入场城市(顺位/企业家/企业)、在场企业、自选企业、城市样式、初始设施供应区与企业家驱动（29 维） ---
        public double EntranceRedDistWeight = 4.50;
        public double EntranceForwardExitWeight = 2.20;
        public double EntranceYellowAdjWeight = 1.40;
        public double EntranceHubDegreeWeight = 0.80;
        public double EntranceSameRegionRivalPenalty = 5.50;
        public double EntranceAdjRivalPenalty = 2.20;
        public double EntranceSharedExitRivalPenalty = 2.00;
        public double EntranceTwoHopRivalPenalty = 0.75;
        public double EntranceRivalOrderThreatScale = 0.45;
        public double EntranceOrderRedBiasSlope = 2.50;
        public double EntranceOrderHubBiasSlope = 1.20;
        public double EntranceOrderAvoidRivalSlope = 1.50;
        public double EntranceEntRouteBiasScale = 0.25;
        public double EntranceTableEntRedScale = 0.35;
        public double EntranceTableEntCrowdScale = 0.30;
        public double EntranceRivalEntThreatScale = 0.15;
        public double EntranceTableStyleRedScale = 0.25;
        public double EntranceTableStyleFlankScale = 0.25;
        public double EntranceStyleReqFlankWeight = 0.80;
        public double EntranceFacAffordRedWeight = 0.00;
        public double EntranceFacAffordFlankWeight = 1.20;
        public double EntranceFacStyleSynRedWeight = -0.60;
        public double EntranceFacStyleSynFlankWeight = 1.50;
        public double EntranceFacEntryRedWeight = 0.80;
        public double EntranceFacBasicDemandYellowWeight = 1.20;
        public double EntrepreneurEntranceRedRushScale = 1.00;
        public double EntrepreneurEntranceFlankScale = 1.00;
        public double EntranceRivalEpCorridorScale = 0.15;
        public double EntranceRivalEpNeighborScale = 0.20;

        // --- Q. 特殊计分规则牵引、无出口金券饱和、主动企业升级加速与采集过路费离散预算表（7 维） ---
        public double CustomEndgameBlendSlope = 0.22;
        public double CustomEndgameBlendCap = 0.80;
        public double NoOutletGoldSaturationScale = 0.62;
        public double EnterpriseImmediateAccelTempoWeight = 0.38;
        public double HarvestTollPotentialWeight = 0.60;
        public double HarvestTollCliffRampRatio = 0.15;
        public double HarvestTollNextRoundDiscount = 0.45;

        // --- R. A 类高价值参数扩展：第 2 组路线交通/节费收费(11) + 第 4 组企业时间价值与预算预测(8) + 第 5 组清算/建房预留/特派曲线(11) + 第 6 组入场折算与混合(7) = 37 维 ---
        // R2. 路线节费、收费与潜在交通 (11 维)
        public double RouteOwnActiveSavingScale = 1.35;
        public double RouteMultiMineSavingBoost = 1.15;
        public double RouteDenyOppTollFactor = 0.50;
        public double RouteOppActiveTollScale = 1.05;
        public double RouteSharedOwnerDenomBias = 2.00;
        public double RouteMultiHopTollCertainty = 0.65;
        public double RouteSpecSelfTrafficScale = 0.28;
        public double RouteSpecOppForwardScale = 0.38;
        public double RouteSpecOppSideScale = 0.18;
        public double LocationFreeRouteHarvestBonus = 1.15;
        public double LocationEstTollCostDiscount = 0.55;
        // R4. 企业时间价值与剩余升级预算预测 (8 维)
        public double EnterpriseEarlyOrderStep2Cap = 5.00;
        public double EnterpriseEarlyOrderStep2Ratio = 0.57;
        public double EnterpriseEarlyGenericUpgradeBonus = 4.00;
        public double EnterpriseHandSpecialAccelBonus = 7.00;
        public double EnterpriseBudgetSingleFaceProb = 0.72;
        public double EnterpriseBudgetPersistUpgFactor = 0.60;
        public double EnterpriseBudgetStyleUpgFactor = 0.85;
        public double EnterpriseBudgetSpecialTrigFactor = 0.45;
        // R5. 末期清算、建房金券预留、有限特动门槛与特派时间曲线 (11 维)
        public double LiquidationEarlyRoundSlope = 0.35;
        public double LiquidationOutletBasicThreshold = 12.00;
        public double LiquidationNoOutletBasicThreshold = 20.00;
        public double LiquidationEndgameRemainderPressure = 0.55;
        public double BuildGoldReserveWithOutlet = 24.00;
        public double BuildGoldReserveNoOutlet = 14.00;
        public double BuildEarlySurplusGoldRatioCap = 0.50;
        public double Finite2UseSaveNetThreshold = 18.00;
        public double Finite1UseSaveNetThreshold = 22.00;
        public double DispatchTimeCurveEarlyScale = 1.50;
        public double DispatchTimeCurveR7Scale = 0.45;
        // R6. 入场特征折算与企业/样式参数混合 (7 维)
        public double EntranceFacAffordNormDenom = 24.00;
        public double EntranceFacStyleSynMult = 2.00;
        public double EntranceStyleRouteToRedWeight = 0.25;
        public double EntranceStyleTempoToFlankWeight = 0.15;
        public double EntranceFlankToNeighborThreat = 0.25;
        public double EnterprisePrimaryBlendWeight = 0.65;
        public double EnterpriseLateGoldR4LeadIn = 0.50;

        public TacticalFormulaParams Clone() => (TacticalFormulaParams)MemberwiseClone();
    }

    /// <summary>
    /// 规则环境第三层独立规划包（core / enterprise / infected / entrepreneur）。
    /// 一层静态参考价全模式共享；本层包含路线姿态（RedZone/Camp）、5 条资源回合预期曲线、全量原子效果价值曲线、
    /// 第三层战略参数与全量公式权重（FormulaTuning）。
    /// </summary>
    [Serializable]
    public sealed class RuleEnvironmentProfile
    {
        public string EnvironmentKey = string.Empty;
        public Dictionary<AssetValueKind, double[]> RoundConversionCurves = new Dictionary<AssetValueKind, double[]>();
        /// <summary>第三层效果回合价值曲线（覆盖全部注册原子效果，每条长度必须为 8）。</summary>
        public Dictionary<string, double[]> EffectRoundCurves = new Dictionary<string, double[]>(StringComparer.Ordinal);
        /// <summary>环境专属特殊标记 8 回合曲线覆写（键如 entrepreneur.gang_marker / core.die）。</summary>
        public Dictionary<string, double[]> SpecialMarkerCurves = new Dictionary<string, double[]>(StringComparer.Ordinal);
        public double Ar1CharacterHoldThresholdScale = 0.60;
        public RouteOverlaySpec RedZoneOverlay;
        public RouteOverlaySpec CampOverlay;
        public StrategicTuningParams StrategicTuning;
        public TacticalFormulaParams FormulaTuning;
        /// <summary>按企业 definitionId 调整选企、升级重心、特效倍率、后期金券/矿产曲线、建设驱动、路线与变现激进度的条件策略层（DIY 回退 default）。</summary>
        public Dictionary<string, EnterpriseStrategyOverlay> EnterpriseStrategyProfiles = new Dictionary<string, EnterpriseStrategyOverlay>(StringComparer.Ordinal);
        /// <summary>企业双留开局与双轨协同加值矩阵（键按字典序 "defA|defB" 存储，未命中默认 0）。</summary>
        public Dictionary<string, double> EnterprisePairSynergies = new Dictionary<string, double>(StringComparer.Ordinal);
        /// <summary>按城市样式 cityStyleId 调整主攻锁定优先级、宣告紧迫度、样式特殊行动权重、摆图节奏与路线倾向的条件策略层（DIY 回退 default）。</summary>
        public Dictionary<string, CityStyleStrategyOverlay> CityStyleStrategyProfiles = new Dictionary<string, CityStyleStrategyOverlay>(StringComparer.Ordinal);
    }

    [Serializable]
    public sealed class EnterpriseStrategyOverlay
    {
        public string EnterpriseId = string.Empty;
        public double DraftPreferenceBias = 0.0;
        public double UpgradeFocusBias = 0.0;
        public double SpecialPriorityMult = 1.0;
        public double LateGoldCurveDelta = 0.0;
        public double BasicResourceCurveDelta = 0.0;
        public double FacilityBuildDriveDelta = 0.0;
        public double RouteRedZoneBiasDelta = 0.0;
        public double SaleAggressionMult = 1.0;
        public double EntranceRedRushBias = 0.0;
        public double EntranceFlankAloneBias = 0.0;

        public EnterpriseStrategyOverlay Clone() => (EnterpriseStrategyOverlay)MemberwiseClone();
    }

    [Serializable]
    public sealed class CityStyleStrategyOverlay
    {
        public string CityStyleId = string.Empty;
        public double TargetPlanPriorityBias = 0.0;
        public double DeclarationUrgencyMult = 1.0;
        public double SpecialActionPriorityMult = 1.0;
        public double BoardBuildTempoDelta = 0.0;
        public double RouteRedZoneBiasDelta = 0.0;
        public double EntranceRedRushBias = 0.0;
        public double EntranceFlankAloneBias = 0.0;

        public CityStyleStrategyOverlay Clone() => (CityStyleStrategyOverlay)MemberwiseClone();
    }

    /// <summary>
    /// 单个企业家的第三层独立规划包（覆盖 5 位官方企业家 A01/D09/M13/P09/T09；DIY 企业家自动回退 default）。
    /// 严格仅调节第三层长期规划、路线驱动偏移、资源预期曲线与效果价值曲线，绝不改动一层静态价与二层算法引擎。
    /// </summary>
    [Serializable]
    public sealed class EntrepreneurLayer3Params
    {
        public string EntrepreneurId = string.Empty;
        public double AbilityActionFocusBonus = 0.0;
        public double RoundFaceSynergyScale = 1.0;
        public double FuelTokenGainScale = 1.0;
        public double FuelTokenSpendScale = 1.0;
        public double RouteStanceRedZoneBiasDelta = 0.0;
        public double RedZoneEntryDelta = 0.0;
        public double BuildProgressDelta = 0.0;
        public double CityStyleGapScaleMult = 1.0;
        public double SpecialActionScaleMult = 1.0;
        public double Ar1HoldScaleMult = 1.0;
        public double StyleCellPenaltyDelta = 0.0;
        public double WildcardBuildBonusDelta = 0.0;
        public double DispatchUsesScaleMult = 1.0;
        public double ReservationScaleMult = 1.0;
        public double LiquidationScaleMult = 1.0;
        public double ScoreConversionScaleMult = 1.0;
        public double EnterpriseCoopScaleMult = 1.0;
        public double EntranceRedRushBias = 0.0;
        public double EntranceFlankAloneBias = 0.0;
        public double EntranceRivalRepelBias = 0.0;
        /// <summary>该企业家专属的第三层资源回合曲线增量（叠加在 entrepreneur 环境层的 RoundConversionCurves 之上，每条长度必须为 8）。</summary>
        public Dictionary<AssetValueKind, double[]> RoundConversionCurveDeltas = new Dictionary<AssetValueKind, double[]>();
        /// <summary>该企业家专属的第三层效果价值曲线增量（叠加在 entrepreneur 环境层的 EffectRoundCurves 之上，每条长度必须为 8）。</summary>
        public Dictionary<string, double[]> EffectRoundCurveDeltas = new Dictionary<string, double[]>(StringComparer.Ordinal);

        public EntrepreneurLayer3Params Clone()
        {
            var copy = (EntrepreneurLayer3Params)MemberwiseClone();
            copy.RoundConversionCurveDeltas = new Dictionary<AssetValueKind, double[]>();
            if (RoundConversionCurveDeltas != null)
            {
                foreach (var kv in RoundConversionCurveDeltas)
                {
                    if (kv.Value != null) copy.RoundConversionCurveDeltas[kv.Key] = (double[])kv.Value.Clone();
                }
            }
            copy.EffectRoundCurveDeltas = new Dictionary<string, double[]>(StringComparer.Ordinal);
            if (EffectRoundCurveDeltas != null)
            {
                foreach (var kv in EffectRoundCurveDeltas)
                {
                    if (kv.Value != null) copy.EffectRoundCurveDeltas[kv.Key] = (double[])kv.Value.Clone();
                }
            }
            return copy;
        }
    }
}
