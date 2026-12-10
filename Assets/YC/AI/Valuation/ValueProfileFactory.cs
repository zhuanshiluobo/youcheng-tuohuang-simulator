using System;
using System.Collections.Generic;
using System.Linq;
using YC.AI.Contracts;
using YC.Domain.State;

namespace YC.AI.Valuation
{
    /// <summary>
    /// 维护版本化的 P1 公共数值表与回合用途曲线，严格保留文档第 3/4 节的参考口径。
    /// </summary>
    public static class ValueProfileFactory
    {
        public static ValueProfile CreateDefault(string profileVersion = "yc.value_profile.l3_20261209")
        {
            var profile = new ValueProfile
            {
                ProfileVersion = profileVersion,
                ActionOpportunityCostScale = 1.45,
                OpponentHarmWeight = 0.37,
                RegionEarlyWeight = 0.25,
                RegionAbandonDeficit = 2.4113,
                RegionSafeLead = 3.70,
                Ar1CharacterHoldThresholdScale = 0.60,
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
            // 锁定第一层静态锚点（Score=12, PureOriginium=12）不变，回填 Track B v4 400 局独立随机种子多峰寻优优胜山头（r1_isl2_proto_prov_mut，32 局盲测 33.92，32/32 Quiz 全通）：
            profile.RoundConversionCurves[AssetValueKind.GoldVoucher] = new[] { 0.250, 0.367, 0.483, 0.600, 0.388, 0.175, -0.037, -0.250 };
            profile.RoundConversionCurves[AssetValueKind.Originium] = new[] { 0.046, -0.070, -0.185, -0.300, -0.360, -0.420, -0.480, -0.540 };
            profile.RoundConversionCurves[AssetValueKind.OriginiumShard] = new[] { 0.150, 0.237, 0.324, 0.410, 0.283, 0.155, 0.028, -0.100 };
            profile.RoundConversionCurves[AssetValueKind.Iron] = new[] { -0.200, -0.167, -0.133, -0.100, -0.062, -0.025, 0.013, 0.050 };
            profile.RoundConversionCurves[AssetValueKind.PureOriginium] = new[] { 0.920, 0.780, 0.640, 0.500, 0.438, 0.375, 0.312, 0.250 };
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

            PopulateDefaultEnvironmentAndEntrepreneurProfiles(profile);

            ValidateProfile(profile);
            return profile;
        }

        private static void PopulateDefaultEnvironmentAndEntrepreneurProfiles(ValueProfile profile)
        {
            if (profile == null) return;
            profile.StrategicTuning = new StrategicTuningParams();

            RuleEnvironmentProfile MakeEnv(string key)
            {
                var curves = new Dictionary<AssetValueKind, double[]>();
                foreach (var kv in profile.RoundConversionCurves)
                {
                    curves[kv.Key] = kv.Value != null ? (double[])kv.Value.Clone() : new double[8];
                }
                return new RuleEnvironmentProfile
                {
                    EnvironmentKey = key,
                    RoundConversionCurves = curves,
                    Ar1CharacterHoldThresholdScale = profile.Ar1CharacterHoldThresholdScale,
                    RedZoneOverlay = new RouteOverlaySpec(),
                    CampOverlay = new RouteOverlaySpec
                    {
                        ActionOpportunityCostScale = 0.84,
                        RedZoneApproachPotential = 0.90,
                        RedZoneEntryBonus = 3.10,
                        CityMoveBaseBonus = 4.25,
                        UnrevealedCityMoveEventScale = 1.3380,
                        HarvestSpatialScale = 0.49,
                        RegionControlScale = 1.1340,
                        CityStyleGapScale = 1.89,
                        BuildFacilityBoardProgressBonus = 4.75,
                        SpecialActionScale = 1.2065
                    },
                    StrategicTuning = new StrategicTuningParams()
                };
            }

            // 4 档官方合法规则环境第三层规划包（core / enterprise / infected / entrepreneur；一层静态价与二层即时战术全模式统一共享）
            // core 保留 2026-12-08 阶段 1 优胜参数；
            // enterprise 与 infected 已回填 2026-12-10 328 纯随机种子第三层训练优胜包（enterprise 24/24 盲测 34.59，infected 24/24 盲测 31.43，均 32/32 Quiz PASS）；
            // entrepreneur 保留 2026-12-09 日间纯随机盲测胜出包 proto_liquid_endgame，待夜间基座+5企业家共演化更新。
            var coreEnv = MakeEnv("core");
            coreEnv.RoundConversionCurves[AssetValueKind.GoldVoucher] = new[] { 0.2500, 0.2987, 0.3474, 0.3961, 0.2074, 0.0186, -0.1702, -0.3589 };
            coreEnv.RoundConversionCurves[AssetValueKind.Originium] = new[] { 0.0460, -0.0693, -0.1847, -0.3000, -0.3664, -0.4328, -0.4992, -0.5656 };
            coreEnv.RoundConversionCurves[AssetValueKind.OriginiumShard] = new[] { 0.1500, 0.2367, 0.3233, 0.4100, 0.2825, 0.1550, 0.0275, -0.1000 };
            coreEnv.RoundConversionCurves[AssetValueKind.Iron] = new[] { -0.2000, -0.2114, -0.2229, -0.2343, -0.1632, -0.0922, -0.0211, 0.0500 };
            coreEnv.RoundConversionCurves[AssetValueKind.PureOriginium] = new[] { 0.9200, 0.7800, 0.6400, 0.5000, 0.4375, 0.3750, 0.3125, 0.2500 };
            coreEnv.EffectRoundCurves["influence.place"] = new[] { 0.1000, 0.0667, 0.0333, 0.0000, -0.0500, -0.1000, -0.1500, -0.2000 };
            coreEnv.EffectRoundCurves["influence.remove"] = new[] { 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000 };
            coreEnv.EffectRoundCurves["facility.build"] = new[] { 0.2500, 0.2333, 0.2167, 0.2000, 0.1750, 0.1500, 0.1250, 0.1000 };
            coreEnv.EffectRoundCurves["city.move"] = new[] { 0.0175, 0.0617, 0.1058, 0.1500, 0.0500, -0.0500, -0.1500, -0.2500 };
            coreEnv.RedZoneOverlay.CityMoveBaseBonus = 2.0000;
            coreEnv.RedZoneOverlay.CityStyleGapScale = 0.9700;
            coreEnv.CampOverlay.UnrevealedCityMoveEventScale = 1.3400;
            coreEnv.CampOverlay.RegionControlScale = 1.1300;
            coreEnv.CampOverlay.CityStyleGapScale = 1.7370;
            coreEnv.CampOverlay.BuildFacilityBoardProgressBonus = 3.0526;
            coreEnv.CampOverlay.SpecialActionScale = 1.2100;
            coreEnv.StrategicTuning.StyleCellPenalty = 4.8000;
            coreEnv.StrategicTuning.LiquidationPressureScale = 1.3500;
            coreEnv.StrategicTuning.ScoreConversionScale = 1.3500;
            profile.EnvironmentProfiles["core"] = coreEnv;

            var enterpriseEnv = MakeEnv("enterprise");
            enterpriseEnv.RoundConversionCurves[AssetValueKind.GoldVoucher] = new[] { 0.2500, 0.3667, 0.4833, 0.6000, 0.3881, 0.1763, -0.0355, -0.2474 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.Originium] = new[] { 0.0460, -0.0693, -0.1847, -0.3000, -0.3600, -0.4200, -0.4800, -0.5400 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.OriginiumShard] = new[] { 0.1500, 0.2367, 0.3233, 0.4100, 0.2825, 0.1550, 0.0275, -0.1000 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.Iron] = new[] { -0.2000, -0.1667, -0.1333, -0.1000, -0.0625, -0.0250, 0.0125, 0.0500 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.PureOriginium] = new[] { 0.9200, 0.7800, 0.6400, 0.5000, 0.4375, 0.3750, 0.3125, 0.2500 };
            enterpriseEnv.EffectRoundCurves["influence.place"] = new[] { 0.0000, 0.0000, 0.0000, 0.0000, -0.0498, -0.0995, -0.1492, -0.1990 };
            enterpriseEnv.EffectRoundCurves["city.move"] = new[] { 0.0000, -0.0292, -0.0584, -0.0876, -0.0657, -0.0438, -0.0219, 0.0000 };
            enterpriseEnv.EffectRoundCurves["enterprise.upgrade"] = new[] { -0.1334, -0.0889, -0.0445, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000 };
            enterpriseEnv.EffectRoundCurves["enterprise.special"] = new[] { 0.0000, 0.0000, 0.0000, 0.0000, -0.0118, -0.0237, -0.0355, -0.0474 };
            enterpriseEnv.Ar1CharacterHoldThresholdScale = 0.4806;
            enterpriseEnv.RedZoneOverlay.RedZoneEntryBonus = 12.8104;
            enterpriseEnv.RedZoneOverlay.CityMoveBaseBonus = 1.0367;
            enterpriseEnv.RedZoneOverlay.UnrevealedCityMoveEventScale = 1.1653;
            enterpriseEnv.CampOverlay.UnrevealedCityMoveEventScale = 1.2268;
            enterpriseEnv.CampOverlay.RegionControlScale = 1.1300;
            enterpriseEnv.CampOverlay.SpecialActionScale = 1.2100;
            enterpriseEnv.StrategicTuning.RouteStanceRedZoneBias = 0.1028;
            enterpriseEnv.StrategicTuning.StyleCellPenalty = 7.0613;
            enterpriseEnv.StrategicTuning.EnterpriseCoopBonusScale = 0.6988;
            profile.EnvironmentProfiles["enterprise"] = enterpriseEnv;

            var infectedEnv = MakeEnv("infected");
            infectedEnv.RoundConversionCurves[AssetValueKind.GoldVoucher] = new[] { 0.2500, 0.3667, 0.4833, 0.6000, 0.3625, 0.1250, -0.1125, -0.3500 };
            infectedEnv.RoundConversionCurves[AssetValueKind.Originium] = new[] { 0.0460, -0.0693, -0.1847, -0.3000, -0.3600, -0.4200, -0.4800, -0.5400 };
            infectedEnv.RoundConversionCurves[AssetValueKind.OriginiumShard] = new[] { 0.1500, 0.2367, 0.3233, 0.4100, 0.2825, 0.1550, 0.0275, -0.1000 };
            infectedEnv.RoundConversionCurves[AssetValueKind.Iron] = new[] { -0.2000, -0.1667, -0.1333, -0.1000, -0.0625, -0.0250, 0.0125, 0.0500 };
            infectedEnv.RoundConversionCurves[AssetValueKind.PureOriginium] = new[] { 0.8000, 0.7400, 0.6800, 0.6200, 0.5275, 0.4350, 0.3425, 0.2500 };
            infectedEnv.EffectRoundCurves["enterprise.upgrade"] = new[] { 0.3500, 0.3000, 0.2500, 0.2000, 0.0625, -0.0750, -0.2125, -0.3500 };
            infectedEnv.EffectRoundCurves["enterprise.special"] = new[] { 0.0000, 0.0833, 0.1667, 0.2500, 0.2375, 0.2250, 0.2125, 0.2000 };
            infectedEnv.EffectRoundCurves["operator.dispatch"] = new[] { 0.3000, 0.2500, 0.2000, 0.1500, 0.0125, -0.1250, -0.2625, -0.4000 };
            infectedEnv.Ar1CharacterHoldThresholdScale = 0.9500;
            infectedEnv.RedZoneOverlay.CityMoveBaseBonus = 2.0000;
            infectedEnv.RedZoneOverlay.CityStyleGapScale = 0.9700;
            infectedEnv.CampOverlay.UnrevealedCityMoveEventScale = 1.3400;
            infectedEnv.CampOverlay.RegionControlScale = 1.1300;
            infectedEnv.CampOverlay.SpecialActionScale = 1.2100;
            infectedEnv.StrategicTuning.EnterpriseCoopBonusScale = 1.4500;
            profile.EnvironmentProfiles["infected"] = infectedEnv;

            var entrepreneurEnv = MakeEnv("entrepreneur");
            entrepreneurEnv.RoundConversionCurves[AssetValueKind.GoldVoucher] = new[] { 0.3200, 0.3733, 0.4267, 0.4800, 0.2100, -0.0600, -0.3300, -0.6000 };
            entrepreneurEnv.RoundConversionCurves[AssetValueKind.Originium] = new[] { -0.1000, -0.1833, -0.2667, -0.3500, -0.4075, -0.4650, -0.5225, -0.5800 };
            entrepreneurEnv.RoundConversionCurves[AssetValueKind.OriginiumShard] = new[] { 0.1800, 0.2033, 0.2267, 0.2500, 0.0675, -0.1150, -0.2975, -0.4800 };
            entrepreneurEnv.RoundConversionCurves[AssetValueKind.Iron] = new[] { -0.1500, -0.1500, -0.1500, -0.1500, -0.2175, -0.2850, -0.3525, -0.4200 };
            entrepreneurEnv.RoundConversionCurves[AssetValueKind.PureOriginium] = new[] { 0.9200, 0.7800, 0.6400, 0.5000, 0.4375, 0.3750, 0.3125, 0.2500 };
            entrepreneurEnv.StrategicTuning.ReservationWeightScale = 1.2500;
            entrepreneurEnv.StrategicTuning.LiquidationPressureScale = 1.6500;
            entrepreneurEnv.StrategicTuning.ScoreConversionScale = 1.5500;
            profile.EnvironmentProfiles["entrepreneur"] = entrepreneurEnv;

            // 5 位官方企业家第三层独立参数层 + DIY 默认兜底（初始为中性 0/1 偏移，待独立共演化训练回填）
            string[] entIds =
            {
                "default",
                "entrepreneur.ability.A01",
                "entrepreneur.ability.D09",
                "entrepreneur.ability.M13",
                "entrepreneur.ability.P09",
                "entrepreneur.ability.T09"
            };
            foreach (string eid in entIds)
            {
                profile.EntrepreneurProfiles[eid] = new EntrepreneurLayer3Params { EntrepreneurId = eid };
            }
        }

        /// <summary>
        /// 按本局公开规则配置自动判定规则环境键（core / enterprise / infected / entrepreneur），不写死房间名，兼容 DIY。
        /// </summary>
        public static string ResolveRuleEnvironmentKey(GameStateView view)
        {
            if (view == null) return string.Empty;
            var rc = view.RuleConfiguration;
            bool isEntrepreneur =
                (rc?.ActiveRuleModeIds != null && rc.ActiveRuleModeIds.Any(m => string.Equals(m, "entrepreneur", StringComparison.OrdinalIgnoreCase))) ||
                (view.Entrepreneurs?.Players != null && view.Entrepreneurs.Players.Count > 0);
            if (isEntrepreneur) return "entrepreneur";

            var exps = rc?.EnabledExpansionIds;
            if (exps != null)
            {
                if (exps.Any(e => string.Equals(e, "infected", StringComparison.OrdinalIgnoreCase))) return "infected";
                if (exps.Any(e => string.Equals(e, "enterprise", StringComparison.OrdinalIgnoreCase))) return "enterprise";
            }
            return "core";
        }

        /// <summary>
        /// 解析指定席位当前激活的企业家 definitionId（仅读公开或本人可见视图）。
        /// </summary>
        public static string ResolveEntrepreneurId(GameStateView view, int playerId, StrategicContext ctx = null)
        {
            if (view?.Entrepreneurs?.Players != null && playerId > 0)
            {
                var ep = view.Entrepreneurs.Players.FirstOrDefault(p => p != null && p.PlayerId == playerId);
                if (ep != null && !string.IsNullOrEmpty(ep.DefinitionId)) return ep.DefinitionId;
            }
            if (!string.IsNullOrEmpty(ctx?.EntrepreneurPlan?.EntrepreneurDefId)) return ctx.EntrepreneurPlan.EntrepreneurDefId;
            if (!string.IsNullOrEmpty(ctx?.SelectedEntrepreneurId)) return ctx.SelectedEntrepreneurId;
            return string.Empty;
        }

        /// <summary>
        /// 组合最终生效的 ValueProfile：
        /// - 第一层静态 ReferencePrices / EffectReferenceValues 永久锁定共享；
        /// - 第二层即时评估算法全局统一；
        /// - 第三层按「规则环境第三层（含 RedZone/Camp 路线姿态、资源曲线、效果曲线与 StrategicTuning）-> 企业家第三层」叠加上去驱动二层判断。
        /// </summary>
        public static ValueProfile ComposeEffectiveProfile(
            ValueProfile routeBaseProfile,
            string envKey,
            string entrepreneurId,
            bool useRouteOverlay = false,
            bool useCampOverlay = false)
        {
            if (routeBaseProfile == null) throw new ArgumentNullException(nameof(routeBaseProfile));

            RuleEnvironmentProfile envProfile = null;
            if (!string.IsNullOrEmpty(envKey) && routeBaseProfile.EnvironmentProfiles != null)
            {
                routeBaseProfile.EnvironmentProfiles.TryGetValue(envKey, out envProfile);
            }

            // 1. 复制 5 条资源回合预期曲线与第三层效果价值曲线（优先取环境第三层）
            var curves = new Dictionary<AssetValueKind, double[]>();
            var srcCurves = (envProfile?.RoundConversionCurves != null && envProfile.RoundConversionCurves.Count > 0)
                ? envProfile.RoundConversionCurves
                : routeBaseProfile.RoundConversionCurves;
            foreach (var kv in routeBaseProfile.RoundConversionCurves)
            {
                if (srcCurves != null && srcCurves.TryGetValue(kv.Key, out var ec) && ec != null && ec.Length == 8)
                    curves[kv.Key] = (double[])ec.Clone();
                else
                    curves[kv.Key] = kv.Value != null ? (double[])kv.Value.Clone() : new double[8];
            }

            var effCurves = new Dictionary<string, double[]>(StringComparer.Ordinal);
            if (routeBaseProfile.EffectRoundCurves != null)
            {
                foreach (var kv in routeBaseProfile.EffectRoundCurves)
                {
                    if (kv.Value != null && kv.Value.Length == 8)
                        effCurves[kv.Key] = (double[])kv.Value.Clone();
                }
            }
            if (envProfile?.EffectRoundCurves != null)
            {
                foreach (var kv in envProfile.EffectRoundCurves)
                {
                    if (kv.Value != null && kv.Value.Length == 8)
                        effCurves[kv.Key] = (double[])kv.Value.Clone();
                }
            }

            var tuning = (envProfile?.StrategicTuning ?? routeBaseProfile.StrategicTuning ?? new StrategicTuningParams()).Clone();
            RouteOverlaySpec envRoute = (useRouteOverlay && envProfile != null)
                ? (useCampOverlay ? envProfile.CampOverlay : envProfile.RedZoneOverlay)
                : null;

            // 2. 应用第三层环境路线姿态驱动第二层即时价值判断
            var composed = new ValueProfile
            {
                ProfileVersion = routeBaseProfile.ProfileVersion + (string.IsNullOrEmpty(envKey) ? "" : ":" + envKey),
                ReferencePrices = routeBaseProfile.ReferencePrices,
                RoundConversionCurves = curves,
                EffectRoundCurves = effCurves,
                EffectReferenceValues = routeBaseProfile.EffectReferenceValues,
                SpecialMarkerValues = routeBaseProfile.SpecialMarkerValues,
                CategoryFallbackPriors = routeBaseProfile.CategoryFallbackPriors,
                LuaSummaryBindings = routeBaseProfile.LuaSummaryBindings,
                ScoringConfig = routeBaseProfile.ScoringConfig,
                OpponentHarmWeight = routeBaseProfile.OpponentHarmWeight,
                RegionEarlyWeight = routeBaseProfile.RegionEarlyWeight,
                RegionAbandonDeficit = routeBaseProfile.RegionAbandonDeficit,
                RegionSafeLead = routeBaseProfile.RegionSafeLead,
                ActionOpportunityCostScale = envRoute != null ? envRoute.ActionOpportunityCostScale : routeBaseProfile.ActionOpportunityCostScale,
                RedZoneApproachPotential = envRoute != null ? envRoute.RedZoneApproachPotential : routeBaseProfile.RedZoneApproachPotential,
                RedZoneEntryBonus = envRoute != null ? envRoute.RedZoneEntryBonus : routeBaseProfile.RedZoneEntryBonus,
                CityMoveBaseBonus = envRoute != null ? envRoute.CityMoveBaseBonus : routeBaseProfile.CityMoveBaseBonus,
                UnrevealedCityMoveEventScale = envRoute != null ? envRoute.UnrevealedCityMoveEventScale : routeBaseProfile.UnrevealedCityMoveEventScale,
                HarvestSpatialScale = envRoute != null ? envRoute.HarvestSpatialScale : routeBaseProfile.HarvestSpatialScale,
                RegionControlScale = envRoute != null ? envRoute.RegionControlScale : routeBaseProfile.RegionControlScale,
                CityStyleGapScale = envRoute != null ? envRoute.CityStyleGapScale : routeBaseProfile.CityStyleGapScale,
                BuildFacilityBoardProgressBonus = envRoute != null ? envRoute.BuildFacilityBoardProgressBonus : routeBaseProfile.BuildFacilityBoardProgressBonus,
                SpecialActionScale = envRoute != null ? envRoute.SpecialActionScale : routeBaseProfile.SpecialActionScale,
                Ar1CharacterHoldThresholdScale = envProfile != null ? envProfile.Ar1CharacterHoldThresholdScale : routeBaseProfile.Ar1CharacterHoldThresholdScale,
                StrategicTuning = tuning,
                EnvironmentProfiles = routeBaseProfile.EnvironmentProfiles,
                EntrepreneurProfiles = routeBaseProfile.EntrepreneurProfiles
            };

            // 3. 叠加单个企业家的第三层专属参数（仅调节第三层战略与资源预期曲线，不触碰二层即时权重）
            if (string.Equals(envKey, "entrepreneur", StringComparison.OrdinalIgnoreCase) &&
                routeBaseProfile.EntrepreneurProfiles != null && routeBaseProfile.EntrepreneurProfiles.Count > 0)
            {
                EntrepreneurLayer3Params ep = null;
                if (!string.IsNullOrEmpty(entrepreneurId))
                    routeBaseProfile.EntrepreneurProfiles.TryGetValue(entrepreneurId, out ep);
                if (ep == null)
                    routeBaseProfile.EntrepreneurProfiles.TryGetValue("default", out ep);

                if (ep != null)
                {
                    composed.ActiveEntrepreneurTuning = ep.Clone();
                    tuning.RouteStanceRedZoneBias += ep.RouteStanceRedZoneBiasDelta;
                    tuning.StyleCellPenalty = Math.Max(1.0, tuning.StyleCellPenalty + ep.StyleCellPenaltyDelta);
                    tuning.WildcardStyleCellPenalty = Math.Max(1.0, tuning.WildcardStyleCellPenalty + ep.StyleCellPenaltyDelta * 0.7);
                    tuning.WildcardBuildBonusEarly = Math.Max(0.0, tuning.WildcardBuildBonusEarly + ep.WildcardBuildBonusDelta);
                    tuning.WildcardBuildBonusLate = Math.Max(0.0, tuning.WildcardBuildBonusLate + ep.WildcardBuildBonusDelta * 0.6);
                    tuning.DispatchExpectedUsesScale = Math.Max(0.3, tuning.DispatchExpectedUsesScale * ep.DispatchUsesScaleMult);
                    tuning.ReservationWeightScale = Math.Max(0.0, tuning.ReservationWeightScale * ep.ReservationScaleMult);
                    tuning.LiquidationPressureScale = Math.Max(0.2, tuning.LiquidationPressureScale * ep.LiquidationScaleMult);
                    tuning.ScoreConversionScale = Math.Max(0.2, tuning.ScoreConversionScale * ep.ScoreConversionScaleMult);
                    tuning.EnterpriseCoopBonusScale = Math.Max(0.2, tuning.EnterpriseCoopBonusScale * ep.EnterpriseCoopScaleMult);
                    composed.RedZoneEntryBonus = Math.Max(0.0, composed.RedZoneEntryBonus + ep.RedZoneEntryDelta);
                    composed.BuildFacilityBoardProgressBonus = Math.Max(0.0, composed.BuildFacilityBoardProgressBonus + ep.BuildProgressDelta);
                    composed.CityStyleGapScale = Math.Max(0.4, composed.CityStyleGapScale * ep.CityStyleGapScaleMult);
                    composed.SpecialActionScale = Math.Max(0.6, Math.Min(1.5, composed.SpecialActionScale * ep.SpecialActionScaleMult));
                    composed.Ar1CharacterHoldThresholdScale = Math.Max(0.0, Math.Min(1.8, composed.Ar1CharacterHoldThresholdScale * ep.Ar1HoldScaleMult));

                    void ShiftCurve(AssetValueKind kind, double r1d, double r4d, double r8d, double lo, double hi, double r8Max)
                    {
                        if (Math.Abs(r1d) <= 1e-6 && Math.Abs(r4d) <= 1e-6 && Math.Abs(r8d) <= 1e-6) return;
                        if (!curves.TryGetValue(kind, out var c) || c == null || c.Length != 8) return;
                        for (int i = 0; i < 8; i++)
                        {
                            double d = i <= 3
                                ? r1d + (r4d - r1d) * (i / 3.0)
                                : r4d + (r8d - r4d) * ((i - 3) / 4.0);
                            c[i] = Math.Max(lo, Math.Min(hi, c[i] + d));
                        }
                        c[7] = Math.Min(r8Max, c[7]);
                    }

                    ShiftCurve(AssetValueKind.GoldVoucher, 0.0, ep.GoldCurveR4Delta, ep.GoldCurveR8Delta, -0.98, 0.85, -0.20);
                    ShiftCurve(AssetValueKind.PureOriginium, ep.PureCurveR1Delta, ep.PureCurveR4Delta, 0.0, -0.15, 1.25, 0.35);
                    ShiftCurve(AssetValueKind.OriginiumShard, 0.0, ep.ShardCurveR4Delta, 0.0, -0.80, 0.85, -0.10);
                    ShiftCurve(AssetValueKind.Iron, 0.0, ep.IronCurveR4Delta, 0.0, -0.80, 0.55, 0.05);

                    // 叠加企业家专属的第三层效果价值曲线增量（夹紧在 [-0.65, +0.85] 安全带内）
                    if (ep.EffectRoundCurveDeltas != null)
                    {
                        foreach (var kv in ep.EffectRoundCurveDeltas)
                        {
                            if (string.IsNullOrEmpty(kv.Key) || kv.Value == null || kv.Value.Length != 8) continue;
                            if (!effCurves.TryGetValue(kv.Key, out var baseEff) || baseEff == null || baseEff.Length != 8)
                            {
                                baseEff = new double[8];
                                effCurves[kv.Key] = baseEff;
                            }
                            for (int i = 0; i < 8; i++)
                            {
                                baseEff[i] = Math.Max(-0.65, Math.Min(0.85, baseEff[i] + kv.Value[i]));
                            }
                        }
                    }
                }
            }

            return composed;
        }

        /// <summary>
        /// 蹲坑基建路线预设（高城市样式缺口权重 + 强特殊行动消化动数，基于 Track B v4 多峰优胜山头）。
        /// </summary>
        public static ValueProfile CreateCampRouteProfile(string profileVersion = "yc.value_profile.camp.v6")
        {
            var profile = CreateDefault(profileVersion);
            profile.OpponentHarmWeight = 0.37;
            profile.ActionOpportunityCostScale = 0.84;
            profile.RedZoneApproachPotential = 0.90;
            profile.RedZoneEntryBonus = 3.10;
            profile.CityMoveBaseBonus = 4.25;
            profile.UnrevealedCityMoveEventScale = 1.3380;
            profile.HarvestSpatialScale = 0.49;
            profile.RegionControlScale = 1.1340;
            profile.RegionEarlyWeight = 0.25;
            profile.RegionAbandonDeficit = 2.4113;
            profile.RegionSafeLead = 3.70;
            profile.CityStyleGapScale = 1.89;
            profile.BuildFacilityBoardProgressBonus = 4.75;
            profile.SpecialActionScale = 1.2065;
            profile.Ar1CharacterHoldThresholdScale = 0.60;
            ValidateProfile(profile);
            return profile;
        }

        /// <summary>
        /// 主动进红区路线预设（强化红区发育与全盘满建房推进、抑制无收益裸移城，基于 Track B v4 多峰优胜山头）。
        /// </summary>
        public static ValueProfile CreateRedZoneRouteProfile(string profileVersion = "yc.value_profile.redzone.v6")
        {
            var profile = CreateDefault(profileVersion);
            profile.OpponentHarmWeight = 0.37;
            profile.ActionOpportunityCostScale = 1.45;
            profile.RedZoneApproachPotential = 9.20;
            profile.RedZoneEntryBonus = 12.13;
            profile.CityMoveBaseBonus = 1.9996;
            profile.UnrevealedCityMoveEventScale = 1.10;
            profile.HarvestSpatialScale = 0.70;
            profile.RegionControlScale = 0.68;
            profile.RegionEarlyWeight = 0.25;
            profile.RegionAbandonDeficit = 2.4113;
            profile.RegionSafeLead = 3.70;
            profile.CityStyleGapScale = 0.9724;
            profile.BuildFacilityBoardProgressBonus = 13.67;
            profile.SpecialActionScale = 1.08;
            profile.Ar1CharacterHoldThresholdScale = 0.60;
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
            profile.EffectRoundCurves.Clear();
            profile.EnvironmentProfiles.Clear();
            profile.EntrepreneurProfiles.Clear();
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
