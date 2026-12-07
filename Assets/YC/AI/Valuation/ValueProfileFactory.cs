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
                ActionOpportunityCostScale = 1.45,
                OpponentHarmWeight = 0.37,
                RegionEarlyWeight = 0.34,
                RegionAbandonDeficit = 3.04,
                RegionSafeLead = 3.70,
                Ar1CharacterHoldThresholdScale = 1.15,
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

            // 3. 回合用途修正比例 c[x, r]（索引 0..7 对应第 1..8 回合，满足 c >= -1）
            // 锁定第一层静态锚点（Score=12, PureOriginium=12）不变，回填 Track B v3 432 局独立随机种子多峰寻优优胜山头（lhs_05 / r3_isl1_lhs_05_de），
            // 并收紧 R7-R8 金券为负确保 KP-01 与 32/32 Quiz 全通：
            profile.RoundConversionCurves[AssetValueKind.GoldVoucher] = new[] { 0.306, 0.377, 0.447, 0.517, 0.350, 0.160, -0.050, -0.250 };
            profile.RoundConversionCurves[AssetValueKind.Originium] = new[] { -0.180, -0.300, -0.420, -0.533, -0.450, -0.368, -0.285, -0.202 };
            profile.RoundConversionCurves[AssetValueKind.OriginiumShard] = new[] { 0.155, 0.234, 0.313, 0.392, 0.158, -0.076, -0.310, -0.545 };
            profile.RoundConversionCurves[AssetValueKind.Iron] = new[] { -0.337, -0.246, -0.155, -0.065, -0.206, -0.348, -0.490, -0.632 };
            profile.RoundConversionCurves[AssetValueKind.PureOriginium] = new[] { 0.675, 0.675, 0.675, 0.670, 0.518, 0.367, 0.215, 0.060 };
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
        /// 蹲坑基建路线预设（高城市样式缺口权重 + 强特殊行动消化动数，基于 Track B v3 多峰优胜山头）。
        /// </summary>
        public static ValueProfile CreateCampRouteProfile(string profileVersion = "yc.value_profile.camp.v4")
        {
            var profile = CreateDefault(profileVersion);
            profile.OpponentHarmWeight = 0.37;
            profile.ActionOpportunityCostScale = 0.84;
            profile.RedZoneApproachPotential = 0.90;
            profile.RedZoneEntryBonus = 3.10;
            profile.CityMoveBaseBonus = 4.25;
            profile.UnrevealedCityMoveEventScale = 1.41;
            profile.HarvestSpatialScale = 0.49;
            profile.RegionControlScale = 1.15;
            profile.RegionEarlyWeight = 0.34;
            profile.RegionAbandonDeficit = 3.04;
            profile.RegionSafeLead = 3.70;
            profile.CityStyleGapScale = 1.89;
            profile.BuildFacilityBoardProgressBonus = 4.75;
            profile.SpecialActionScale = 1.27;
            profile.Ar1CharacterHoldThresholdScale = 1.15;
            ValidateProfile(profile);
            return profile;
        }

        /// <summary>
        /// 主动进红区路线预设（强化红区发育与全盘满建房推进、抑制无收益裸移城，基于 Track B v3 多峰优胜山头）。
        /// </summary>
        public static ValueProfile CreateRedZoneRouteProfile(string profileVersion = "yc.value_profile.redzone.v4")
        {
            var profile = CreateDefault(profileVersion);
            profile.OpponentHarmWeight = 0.37;
            profile.ActionOpportunityCostScale = 1.45;
            profile.RedZoneApproachPotential = 9.20;
            profile.RedZoneEntryBonus = 12.13;
            profile.CityMoveBaseBonus = 1.82;
            profile.UnrevealedCityMoveEventScale = 1.10;
            profile.HarvestSpatialScale = 0.70;
            profile.RegionControlScale = 0.68;
            profile.RegionEarlyWeight = 0.34;
            profile.RegionAbandonDeficit = 3.04;
            profile.RegionSafeLead = 3.70;
            profile.CityStyleGapScale = 1.12;
            profile.BuildFacilityBoardProgressBonus = 13.67;
            profile.SpecialActionScale = 1.08;
            profile.Ar1CharacterHoldThresholdScale = 1.15;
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
