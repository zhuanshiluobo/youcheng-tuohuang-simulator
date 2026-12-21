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
            return ActiveEnterprisePairSynergies.TryGetValue(key, out double syn) ? syn : 0.0;
        }

        public CityStyleStrategyOverlay ResolveCityStyleOverlay(string cityStyleId)
        {
            var dict = ActiveCityStyleProfiles;
            if (dict == null || dict.Count == 0) return null;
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
