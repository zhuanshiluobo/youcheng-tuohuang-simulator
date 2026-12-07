using System;
using System.Collections.Generic;
using YC.AI.Contracts;

namespace YC.AI.Valuation
{
    /// <summary>
    /// 维护版本化的 P1 公共数值表与回合用途曲线，严格保留文档第 3/4 节的参考口径。
    /// </summary>
    public static class ValueProfileFactory
    {
        public static ValueProfile CreateDefault(string profileVersion = "yc.value_profile.v1")
        {
            var profile = new ValueProfile
            {
                ProfileVersion = profileVersion,
                ActionOpportunityCostScale = 0.9125,
                OpponentHarmWeight = 0.35,
                ScoringConfig = new EndgameScoringConfig
                {
                    PureOriginiumScorePerUnit = 1,
                    IronUnitsPerScore = 6,
                    OriginiumShardUnitsPerScore = 8,
                    OriginiumUnitsPerScore = 9,
                    TailFractionDiscount = 0.35,
                    GoldVoucherTiebreakWeight = 0.05
                }
            };

            // 1. 账面参考价格 b（未含转化修正；Score 与 PureOriginium 统一锚定 12.0）
            profile.ReferencePrices[AssetValueKind.Originium] = 3.0;
            profile.ReferencePrices[AssetValueKind.OriginiumShard] = 3.0;
            profile.ReferencePrices[AssetValueKind.Iron] = 4.0;
            profile.ReferencePrices[AssetValueKind.GoldVoucher] = 1.0;
            profile.ReferencePrices[AssetValueKind.Score] = 12.0;
            profile.ReferencePrices[AssetValueKind.PureOriginium] = 12.0;

            // 2. 基础效果与整体行动参考值（区间与约数保留原口径）
            void AddRef(string key, double min, double max, double def, bool approx, bool calibrated, string note)
            {
                profile.EffectReferenceValues[key] = new EffectReferenceEntry
                {
                    EffectKey = key,
                    MinValue = min,
                    MaxValue = max,
                    DefaultValue = def,
                    IsApproximate = approx,
                    IsCalibrated = calibrated,
                    Note = note
                };
            }

            AddRef("influence.place", 10.0, 10.0, 10.0, false, true, "放置 1 枚影响力");
            AddRef("influence.remove", 9.0, 9.0, 9.0, false, true, "移除 1 枚影响力");
            AddRef("influence.replace", 17.0, 17.0, 17.0, false, true, "整体替换（不叠加移除+放置）");
            AddRef("influence.move", 5.0, 5.0, 5.0, false, true, "移动 1 枚影响力（不叠加起终点）");
            AddRef("action.main", 20.0, 20.0, 20.0, false, true, "1 次主要行动通用参考");
            AddRef("enterprise.upgrade", 10.0, 10.0, 10.0, false, true, "1 次企业升级");
            AddRef("enterprise.special", 10.0, 20.0, 14.0, true, true, "1 次企业特效静态参考（实战由第二层动态前瞻当前可用最优特效）");
            AddRef("character.cover", 25.0, 25.0, 25.0, false, true, "盖放 1 张角色牌（按强卡+先手节奏估算）");
            AddRef("event.green", 9.0, 10.0, 9.5, true, true, "绿色事件牌颜色级整体收益参考");
            AddRef("event.yellow", 15.0, 15.0, 15.0, true, true, "黄色事件牌约 15");
            AddRef("event.red", 18.0, 21.0, 19.5, true, true, "红色事件牌颜色级整体收益参考");
            AddRef("facility.build", 30.0, 30.0, 30.0, true, true, "1 次建设约 30（已含平均宣告分预算）");
            AddRef("influence.remove_own", -12.0, -8.0, -10.0, true, true, "移除 1 枚自己影响力的通用负面代价");
            AddRef("card.remove_marker", -8.0, -4.0, -6.0, true, true, "移除 1 枚卡牌标记/指示物的通用负面代价");
            AddRef("card.discard_hand", -2.0, 0.0, 0.0, true, true, "将 1 张手牌放入弃牌区（第一层暂按中性 0 记，不计质变）");
            AddRef("city.move", 8.0, 15.0, 10.0, true, true, "1 次城市移动静态基础参考（快速多一车/出矿率由二三层评估）");
            AddRef("location.harvest", 12.0, 20.0, 16.0, true, true, "1 次采集静态参考（偏高取值贴合 R4+ 出矿后使用；有具体地点由第二层精算）");
            AddRef("operator.dispatch", 12.0, 22.0, 15.0, true, true, "1 次干员特派静态参考（下界 12 为放弃特派保底 +1 分，随剩余回合与牌库由第三层动态调整）");

            // 3. 回合用途修正比例 c[x, r]（索引 0..7 对应第 1..8 回合，满足 c >= -1 且严格单调非增）
            // 基于 Track A 第二轮跨模式反事实标定（K = 12.0）平滑回填：
            // - Score 全程恒定为 0（严格等于 12.0 基准标尺，避免与资源曲线双重计价）
            // - PureOriginium 账面 12.0，前中期保留轻度流通弹性，R6-R8 精确落于终局 1:1 边界（0.00）
            // - 金券/源岩/碎片/异铁单调衰减至终局计分与取整尾数折损边界（修正旧版 R6-R8 反物理翘起）
            profile.RoundConversionCurves[AssetValueKind.GoldVoucher] = new[] { 0.12, 0.08, 0.04, -0.02, -0.12, -0.22, -0.35, -0.78 };
            profile.RoundConversionCurves[AssetValueKind.Originium] = new[] { 0.05, -0.15, -0.25, -0.35, -0.42, -0.48, -0.58, -0.64 };
            profile.RoundConversionCurves[AssetValueKind.OriginiumShard] = new[] { 0.55, 0.50, 0.45, 0.35, 0.18, 0.05, -0.15, -0.48 };
            profile.RoundConversionCurves[AssetValueKind.Iron] = new[] { -0.05, -0.08, -0.10, -0.15, -0.22, -0.38, -0.50, -0.58 };
            profile.RoundConversionCurves[AssetValueKind.PureOriginium] = new[] { 0.12, 0.08, 0.06, 0.04, 0.02, 0.00, 0.00, 0.00 };
            profile.RoundConversionCurves[AssetValueKind.Score] = new[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00 };

            // 4. 固定参考价基准档（c = 0）所需辅助也可按此复制后归零
            // 5. 特殊标记与类别先验兜底值（用于未覆盖 DIY/复杂机制排序）
            profile.SpecialMarkerValues["entrepreneur.gang_marker"] = new SpecialMarkerValueDefinition
            {
                MarkerDefinitionId = "entrepreneur.gang_marker",
                RoundValues = new[] { 8.0, 8.0, 7.5, 7.0, 6.0, 5.0, 3.5, 2.0 },
                IsCalibrated = false,
                Note = "帮派标记基础估算"
            };
            profile.SpecialMarkerValues["core.die"] = new SpecialMarkerValueDefinition
            {
                MarkerDefinitionId = "core.die",
                RoundValues = new[] { 6.0, 6.0, 5.5, 5.0, 4.5, 4.0, 3.0, 2.0 },
                IsCalibrated = false,
                Note = "骰子通用估算"
            };

            // 未覆盖 DIY/复杂机制的低先验安全兜底（不为快速行动/特殊行动外壳设固定高参考价）
            profile.CategoryFallbackPriors["enterprise.special"] = 10.0;
            profile.CategoryFallbackPriors["use_character"] = 12.0;
            profile.CategoryFallbackPriors["ability_action"] = 4.0;
            profile.CategoryFallbackPriors["facility.entry_effect"] = 8.0;
            profile.CategoryFallbackPriors["settlement_option"] = 6.0;
            profile.CategoryFallbackPriors["settlement_insertion"] = 4.0;
            profile.CategoryFallbackPriors["event"] = 9.0;
            profile.CategoryFallbackPriors["unknown"] = 2.0;

            ValidateProfile(profile);
            return profile;
        }

        /// <summary>
        /// 蹲坑基建路线预设（共享统一第一层基础数值底座 + 浅区控与动数溢出移城区控能力）。
        /// </summary>
        public static ValueProfile CreateCampRouteProfile(string profileVersion = "yc.value_profile.camp.v3")
        {
            var profile = CreateDefault(profileVersion);
            profile.OpponentHarmWeight = 0.27;
            profile.ActionOpportunityCostScale = 1.40;
            profile.RedZoneApproachPotential = 3.5;
            profile.RedZoneEntryBonus = 2.0;
            profile.CityMoveBaseBonus = 0.0;
            profile.UnrevealedCityMoveEventScale = 0.90;
            profile.HarvestSpatialScale = 0.65;
            profile.RegionControlScale = 0.85;
            profile.RegionEarlyWeight = 0.30;
            profile.RegionAbandonDeficit = 3.0;
            profile.RegionSafeLead = 2.5;
            profile.CityStyleGapScale = 1.42;
            profile.BuildFacilityBoardProgressBonus = 8.5;
            profile.SpecialActionScale = 1.00;
            ValidateProfile(profile);
            return profile;
        }

        /// <summary>
        /// 主动进红区路线预设（共享统一第一层基础数值底座 + 强化移城开图、R3 红区边缘定位与 R4+ 进红区开矿/翻红事件，同时保留浅区控与基建转换）。
        /// </summary>
        public static ValueProfile CreateRedZoneRouteProfile(string profileVersion = "yc.value_profile.redzone.v3")
        {
            var profile = CreateDefault(profileVersion);
            profile.OpponentHarmWeight = 0.27;
            profile.ActionOpportunityCostScale = 1.20;
            profile.RedZoneApproachPotential = 11.0;
            profile.RedZoneEntryBonus = 14.0;
            profile.CityMoveBaseBonus = 9.0;
            profile.UnrevealedCityMoveEventScale = 1.35;
            profile.HarvestSpatialScale = 0.80;
            profile.RegionControlScale = 0.95;
            profile.RegionEarlyWeight = 0.30;
            profile.RegionAbandonDeficit = 3.0;
            profile.RegionSafeLead = 2.5;
            profile.CityStyleGapScale = 1.25;
            profile.BuildFacilityBoardProgressBonus = 5.5;
            profile.SpecialActionScale = 1.05;
            ValidateProfile(profile);
            return profile;
        }

        public static ValueProfile CreateFixedReferenceBaseline()
        {
            var profile = CreateDefault("yc.value_profile.fixed_ref.v1");
            foreach (var key in new List<AssetValueKind>(profile.RoundConversionCurves.Keys))
            {
                profile.RoundConversionCurves[key] = new double[8];
            }
            return profile;
        }

        public static ValueProfile CreateEndgameBoundaryProfile()
        {
            var profile = CreateDefault("yc.value_profile.endgame_boundary.v1");
            double scorePrice = profile.ReferencePrices[AssetValueKind.Score];
            double purePrice = profile.ReferencePrices[AssetValueKind.PureOriginium];
            for (int r = 0; r < 8; r++)
            {
                profile.RoundConversionCurves[AssetValueKind.GoldVoucher][r] = -1.0;
                profile.RoundConversionCurves[AssetValueKind.Score][r] = 0.0;
                // 1 矿账面 purePrice，计分 scorePrice => scorePrice/purePrice - 1（均为 12 时为 0.00）
                profile.RoundConversionCurves[AssetValueKind.PureOriginium][r] = purePrice > 0.0 ? (scorePrice / purePrice - 1.0) : 0.0;
                // 6 铁参考 24，计分 scorePrice => scorePrice/24 - 1（K=12 时为 -0.50）
                profile.RoundConversionCurves[AssetValueKind.Iron][r] = scorePrice / 24.0 - 1.0;
                // 8 碎参考 24，计分 scorePrice => scorePrice/24 - 1（K=12 时为 -0.50）
                profile.RoundConversionCurves[AssetValueKind.OriginiumShard][r] = scorePrice / 24.0 - 1.0;
                // 9 土参考 27，计分 scorePrice => scorePrice/27 - 1（K=12 时为 -5/9）
                profile.RoundConversionCurves[AssetValueKind.Originium][r] = scorePrice / 27.0 - 1.0;
            }
            return profile;
        }

        public static void ValidateProfile(ValueProfile profile)
        {
            if (profile == null) throw new ArgumentNullException(nameof(profile));
            foreach (AssetValueKind kind in Enum.GetValues(typeof(AssetValueKind)))
            {
                if (!profile.ReferencePrices.TryGetValue(kind, out double b) || b < 0)
                {
                    throw new InvalidOperationException($"参考价格非负约束失败: {kind}={b}");
                }
                if (profile.RoundConversionCurves.TryGetValue(kind, out var curve))
                {
                    if (curve == null || curve.Length != 8)
                    {
                        throw new InvalidOperationException($"回合曲线长度必须为 8: {kind}");
                    }
                    for (int i = 0; i < 8; i++)
                    {
                        if (b > 0 && curve[i] < -1.0 - 1e-9)
                        {
                            throw new InvalidOperationException($"正参考价资产约束 c >= -1 失败: {kind}[R{i + 1}]={curve[i]}");
                        }
                        if (b * (1.0 + curve[i]) < -1e-9)
                        {
                            throw new InvalidOperationException($"最终有效单价非负约束失败: {kind}[R{i + 1}]");
                        }
                    }
                }
            }
        }
    }
}
