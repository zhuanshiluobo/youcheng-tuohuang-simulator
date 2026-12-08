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
        /// <summary>未知效果按来源类别的可调先验兜底值。</summary>
        public Dictionary<string, double> CategoryFallbackPriors = new Dictionary<string, double>(StringComparer.Ordinal);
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
        /// <summary>当前生效的企业家第三层专属调节参数（仅企业家模式运行时解析赋值；DIY 企业家自动回退 default）。</summary>
        public EntrepreneurLayer3Params ActiveEntrepreneurTuning;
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
                default: return AssetValueKind.GoldVoucher;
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
    /// 规则环境第三层独立规划包（core / enterprise / infected / entrepreneur）。
    /// 一层静态参考价与二层即时评估算法全模式统一；本层包含第三层路线姿态（RedZone/Camp）、
    /// 5 条资源回合预期曲线、核心效果价值曲线与第三层战略参数。
    /// </summary>
    [Serializable]
    public sealed class RuleEnvironmentProfile
    {
        public string EnvironmentKey = string.Empty;
        public Dictionary<AssetValueKind, double[]> RoundConversionCurves = new Dictionary<AssetValueKind, double[]>();
        /// <summary>第三层效果回合价值曲线（键如 influence.place / influence.remove / enterprise.upgrade / facility.build / city.move / operator.dispatch）。</summary>
        public Dictionary<string, double[]> EffectRoundCurves = new Dictionary<string, double[]>(StringComparer.Ordinal);
        public double Ar1CharacterHoldThresholdScale = 0.60;
        public RouteOverlaySpec RedZoneOverlay;
        public RouteOverlaySpec CampOverlay;
        public StrategicTuningParams StrategicTuning;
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
        public double GoldCurveR4Delta = 0.0;
        public double GoldCurveR8Delta = 0.0;
        public double PureCurveR1Delta = 0.0;
        public double PureCurveR4Delta = 0.0;
        public double ShardCurveR4Delta = 0.0;
        public double IronCurveR4Delta = 0.0;
        /// <summary>该企业家专属的第三层效果价值曲线增量（叠加在 entrepreneur 环境层的 EffectRoundCurves 之上，长度 8）。</summary>
        public Dictionary<string, double[]> EffectRoundCurveDeltas = new Dictionary<string, double[]>(StringComparer.Ordinal);

        public EntrepreneurLayer3Params Clone()
        {
            var copy = (EntrepreneurLayer3Params)MemberwiseClone();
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
