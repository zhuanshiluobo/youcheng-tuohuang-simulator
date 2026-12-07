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
}
