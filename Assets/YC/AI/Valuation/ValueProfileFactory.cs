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
            AddRef("card.discard_hand", -12.0, 0.0, -6.0, true, true, "将 1 张手牌放入弃牌区（基础锚点 -6.0，由 8 回合曲线调节）");
            AddRef("city.move", 8.0, 15.0, 10.0, true, true, "1 次城市移动静态基础参考（快速多一车/出矿率由二三层评估）");
            AddRef("location.harvest", 12.0, 20.0, 16.0, true, true, "1 次采集静态参考（偏高取值贴合 R4+ 出矿后使用；有具体地点由第二层精算）");
            AddRef("operator.dispatch", 12.0, 22.0, 15.0, true, true, "1 次干员特派静态参考（随剩余回合与牌库由第三层动态调整）");
            AddRef("reward.contract", 10.0, 18.0, 14.0, true, true, "获取终身合作标记基础参考（由 8 回合曲线调节）");
            AddRef("reward.honor", 12.0, 20.0, 16.0, true, true, "获取授勋卡基础参考（由 8 回合曲线调节）");

            foreach (string effKey in profile.EffectReferenceValues.Keys)
            {
                profile.EffectRoundCurves[effKey] = new double[8];
            }

            // 3. 回合用途修正比例 c[x, r]（索引 0..7 对应第 1..8 回合，独立 8 回合无插值参数，满足 c >= -1）
            // 锁定第一层静态锚点（Score=12, PureOriginium=12）不变，回填 2026-12-11 全 8 回合宽范围无保底训练底座：
            profile.RoundConversionCurves[AssetValueKind.GoldVoucher] = new[] { 0.2500, 0.3670, 0.4830, 0.4200, 0.3880, 0.1971, -0.3618, -0.7693 };
            profile.RoundConversionCurves[AssetValueKind.Originium] = new[] { 0.0251, -0.0700, -0.1850, -0.3000, -0.3600, -0.3548, -0.5594, -0.5400 };
            profile.RoundConversionCurves[AssetValueKind.OriginiumShard] = new[] { 0.2800, 0.2950, 0.4000, 0.4210, 0.2625, 0.1000, -0.1160, -0.4643 };
            profile.RoundConversionCurves[AssetValueKind.Iron] = new[] { -0.2000, -0.1670, -0.1330, -0.1000, 0.0050, -0.0175, 0.0130, 0.0886 };
            profile.RoundConversionCurves[AssetValueKind.PureOriginium] = new[] { 1.0197, 0.9400, 0.8305, 0.6786, 0.6117, 0.3347, 0.1800, 0.0000 };
            profile.RoundConversionCurves[AssetValueKind.Score] = new[] { 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00 };

            // 4. 固定参考价基准档（c = 0）所需辅助也可按此复制后归零
            // 5. 特殊标记 8 回合曲线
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

            PopulateDefaultEnvironmentAndEntrepreneurProfiles(profile);

            ValidateProfile(profile);
            return profile;
        }

        private static void PopulateDefaultEnvironmentAndEntrepreneurProfiles(ValueProfile profile)
        {
            if (profile == null) return;
            profile.StrategicTuning = new StrategicTuningParams();
            profile.FormulaTuning = new TacticalFormulaParams();

            RuleEnvironmentProfile MakeEnv(string key)
            {
                var curves = new Dictionary<AssetValueKind, double[]>();
                foreach (var kv in profile.RoundConversionCurves)
                {
                    if (kv.Value == null || kv.Value.Length != 8)
                        throw new InvalidOperationException($"基础回合曲线必须为 8 回合数组: {kv.Key}");
                    curves[kv.Key] = (double[])kv.Value.Clone();
                }
                var effCurves = new Dictionary<string, double[]>(StringComparer.Ordinal);
                foreach (var kv in profile.EffectRoundCurves)
                {
                    if (kv.Value == null || kv.Value.Length != 8)
                        throw new InvalidOperationException($"基础效果回合曲线必须为 8 回合数组: {kv.Key}");
                    effCurves[kv.Key] = (double[])kv.Value.Clone();
                }
                return new RuleEnvironmentProfile
                {
                    EnvironmentKey = key,
                    RoundConversionCurves = curves,
                    EffectRoundCurves = effCurves,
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
                    StrategicTuning = new StrategicTuningParams(),
                    FormulaTuning = new TacticalFormulaParams()
                };
            }

            // 4 档官方合法规则环境第三层规划包（core / enterprise / infected / entrepreneur；一层静态价与二层即时战术全模式统一共享）
            // core 与 enterprise 已回填 2026-12-11 全 8 回合独立无插值 + 宽寻参范围 + 无保底/无终局取整训练优胜包（core 24/24 盲测 29.92，enterprise 24/24 盲测 35.44）；
            // infected 保留 2026-12-10 第三层优胜包；entrepreneur 保留 2026-12-09 proto_liquid_endgame，待后续 8 回合重训更新。
            var coreEnv = MakeEnv("core");
            coreEnv.RoundConversionCurves[AssetValueKind.GoldVoucher] = new[] { 0.2500, 0.3670, 0.4830, 0.4200, 0.3880, 0.1971, -0.3618, -0.7693 };
            coreEnv.RoundConversionCurves[AssetValueKind.Originium] = new[] { 0.0251, -0.0700, -0.1850, -0.3000, -0.3600, -0.3548, -0.5594, -0.5400 };
            coreEnv.RoundConversionCurves[AssetValueKind.OriginiumShard] = new[] { 0.2800, 0.2950, 0.4000, 0.4210, 0.2625, 0.1000, -0.1160, -0.4643 };
            coreEnv.RoundConversionCurves[AssetValueKind.Iron] = new[] { -0.2000, -0.1670, -0.1330, -0.1000, 0.0050, -0.0175, 0.0130, 0.0886 };
            coreEnv.RoundConversionCurves[AssetValueKind.PureOriginium] = new[] { 1.0197, 0.9400, 0.8305, 0.6786, 0.6117, 0.3347, 0.1800, 0.0000 };
            coreEnv.EffectRoundCurves["influence.place"] = new[] { -0.0419, -0.0042, -0.0477, 0.0000, 0.0000, 0.0000, -0.0139, -0.0555 };
            coreEnv.EffectRoundCurves["influence.remove"] = new[] { 0.0009, -0.0563, -0.0400, 0.0401, 0.0000, -0.0831, 0.0000, 0.0000 };
            coreEnv.EffectRoundCurves["facility.build"] = new[] { 0.0000, -0.0490, 0.0449, -0.0237, -0.0455, -0.0025, 0.0000, 0.0000 };
            coreEnv.EffectRoundCurves["city.move"] = new[] { 0.0744, 0.1800, 0.2600, 0.3500, 0.1411, 0.0500, -0.1000, -0.2500 };
            coreEnv.Ar1CharacterHoldThresholdScale = 0.6000;
            coreEnv.RedZoneOverlay.ActionOpportunityCostScale = 1.4533;
            coreEnv.RedZoneOverlay.RedZoneApproachPotential = 9.2000;
            coreEnv.RedZoneOverlay.RedZoneEntryBonus = 11.6833;
            coreEnv.RedZoneOverlay.CityMoveBaseBonus = 2.0000;
            coreEnv.RedZoneOverlay.UnrevealedCityMoveEventScale = 0.9835;
            coreEnv.RedZoneOverlay.HarvestSpatialScale = 0.7178;
            coreEnv.RedZoneOverlay.RegionControlScale = 0.6800;
            coreEnv.RedZoneOverlay.CityStyleGapScale = 1.1149;
            coreEnv.RedZoneOverlay.BuildFacilityBoardProgressBonus = 13.6700;
            coreEnv.RedZoneOverlay.SpecialActionScale = 1.0738;
            coreEnv.CampOverlay.ActionOpportunityCostScale = 0.7502;
            coreEnv.CampOverlay.RedZoneApproachPotential = 0.9000;
            coreEnv.CampOverlay.RedZoneEntryBonus = 3.1000;
            coreEnv.CampOverlay.CityMoveBaseBonus = 4.2500;
            coreEnv.CampOverlay.UnrevealedCityMoveEventScale = 1.4036;
            coreEnv.CampOverlay.HarvestSpatialScale = 0.4900;
            coreEnv.CampOverlay.RegionControlScale = 1.0576;
            coreEnv.CampOverlay.CityStyleGapScale = 1.7744;
            coreEnv.CampOverlay.BuildFacilityBoardProgressBonus = 5.2252;
            coreEnv.CampOverlay.SpecialActionScale = 1.2100;
            coreEnv.StrategicTuning.RouteStanceRedZoneBias = 3.3702;
            coreEnv.StrategicTuning.StyleCellPenalty = 6.5020;
            coreEnv.StrategicTuning.ReservationWeightScale = 0.8053;
            coreEnv.StrategicTuning.LiquidationPressureScale = 1.0000;
            coreEnv.StrategicTuning.ScoreConversionScale = 1.0000;
            coreEnv.StrategicTuning.RemoveOwnSynergyScale = 1.1333;
            profile.EnvironmentProfiles["core"] = coreEnv;

            // enterprise 已回填 2026-12-11 298 维全零无偏起点正交蛇形对偶 ES 优胜包（352 局 0 硬报错，同局对战旧基线 37.75 vs 33.06 净胜 +4.69 VP、胜率 75.0%，24 局盲测 34.02）
            var enterpriseEnv = MakeEnv("enterprise");
            enterpriseEnv.RoundConversionCurves[AssetValueKind.GoldVoucher] = new[] { -0.1263, -0.1490, 0.1607, -0.0834, -0.2474, 0.0478, 0.2818, -0.2089 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.Originium] = new[] { -0.0419, -0.0105, 0.2133, -0.1597, -0.1755, -0.2064, 0.1030, 0.1723 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.OriginiumShard] = new[] { -0.0954, 0.1165, 0.1607, 0.0904, 0.0825, 0.2377, -0.2496, -0.3041 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.Iron] = new[] { -0.3601, -0.2056, -0.0693, -0.3151, 0.1358, -0.2497, 0.1607, -0.1690 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.PureOriginium] = new[] { 0.3676, 0.1512, 0.0836, -0.0868, 0.2675, 0.1312, 0.0573, -0.2638 };
            enterpriseEnv.EffectRoundCurves["influence.place"] = new[] { -0.0163, 0.0979, 0.2138, 0.0736, -0.1210, 0.2770, -0.0961, 0.0098 };
            enterpriseEnv.EffectRoundCurves["influence.remove"] = new[] { -0.1670, 0.0773, -0.0162, -0.3009, -0.0127, -0.2497, 0.0828, 0.1830 };
            enterpriseEnv.EffectRoundCurves["influence.replace"] = new[] { -0.2673, -0.1903, 0.0068, -0.0304, 0.2079, 0.1343, -0.1677, 0.0606 };
            enterpriseEnv.EffectRoundCurves["influence.move"] = new[] { -0.0667, -0.0155, -0.1926, -0.1985, 0.0358, 0.0110, -0.0560, 0.1875 };
            enterpriseEnv.EffectRoundCurves["influence.remove_own"] = new[] { -0.2632, -0.1420, 0.1991, 0.0464, -0.1328, -0.2641, 0.1627, 0.0688 };
            enterpriseEnv.EffectRoundCurves["card.remove_marker"] = new[] { -0.1088, -0.1634, 0.1106, -0.0313, -0.0504, 0.0739, 0.0545, 0.1438 };
            enterpriseEnv.EffectRoundCurves["card.discard_hand"] = new[] { -0.2296, 0.0231, -0.2565, -0.0557, 0.1490, -0.1471, 0.1407, 0.2640 };
            enterpriseEnv.EffectRoundCurves["action.main"] = new[] { 0.1807, -0.2310, 0.1405, 0.1532, -0.2312, 0.1588, -0.0302, 0.0187 };
            enterpriseEnv.EffectRoundCurves["character.cover"] = new[] { -0.2899, -0.0536, -0.1640, -0.2772, -0.2341, 0.2272, -0.0234, -0.1877 };
            enterpriseEnv.EffectRoundCurves["facility.build"] = new[] { -0.2910, 0.2128, -0.0769, 0.1161, -0.3078, -0.0919, 0.2581, 0.2007 };
            enterpriseEnv.EffectRoundCurves["city.move"] = new[] { 0.1776, -0.0637, -0.1058, -0.0460, -0.0839, -0.1116, 0.0351, 0.0862 };
            enterpriseEnv.EffectRoundCurves["location.harvest"] = new[] { -0.2393, -0.0009, 0.0706, -0.1996, -0.2079, -0.0297, -0.1963, 0.0320 };
            enterpriseEnv.EffectRoundCurves["event.green"] = new[] { 0.1174, -0.1057, -0.0886, 0.2851, -0.1972, 0.0253, -0.2739, 0.1155 };
            enterpriseEnv.EffectRoundCurves["event.yellow"] = new[] { 0.0275, -0.0120, -0.0045, -0.0081, -0.0105, 0.0743, -0.1464, -0.0965 };
            enterpriseEnv.EffectRoundCurves["event.red"] = new[] { 0.1374, -0.0389, -0.2796, -0.0466, -0.2228, 0.2186, -0.0438, 0.0028 };
            enterpriseEnv.EffectRoundCurves["enterprise.upgrade"] = new[] { -0.1189, -0.2154, -0.2314, -0.1587, 0.1926, -0.0236, -0.0438, -0.2260 };
            enterpriseEnv.EffectRoundCurves["enterprise.special"] = new[] { -0.3089, 0.0315, -0.0769, -0.0783, 0.0264, 0.1484, 0.0139, -0.1757 };
            enterpriseEnv.EffectRoundCurves["reward.contract"] = new[] { -0.1386, -0.2352, -0.2465, 0.1620, 0.1881, -0.2377, 0.1187, 0.0244 };
            enterpriseEnv.Ar1CharacterHoldThresholdScale = 0.5867;
            enterpriseEnv.RedZoneOverlay.ActionOpportunityCostScale = 1.1340;
            enterpriseEnv.RedZoneOverlay.RedZoneApproachPotential = 9.1988;
            enterpriseEnv.RedZoneOverlay.RedZoneEntryBonus = 14.5278;
            enterpriseEnv.RedZoneOverlay.CityMoveBaseBonus = 1.7711;
            enterpriseEnv.RedZoneOverlay.UnrevealedCityMoveEventScale = 0.9578;
            enterpriseEnv.RedZoneOverlay.HarvestSpatialScale = 0.8205;
            enterpriseEnv.RedZoneOverlay.RegionControlScale = 0.8774;
            enterpriseEnv.RedZoneOverlay.CityStyleGapScale = 0.9314;
            enterpriseEnv.RedZoneOverlay.BuildFacilityBoardProgressBonus = 15.5252;
            enterpriseEnv.RedZoneOverlay.SpecialActionScale = 1.2372;
            enterpriseEnv.CampOverlay.ActionOpportunityCostScale = 1.0073;
            enterpriseEnv.CampOverlay.RedZoneApproachPotential = 1.1390;
            enterpriseEnv.CampOverlay.RedZoneEntryBonus = 5.7262;
            enterpriseEnv.CampOverlay.CityMoveBaseBonus = 1.5355;
            enterpriseEnv.CampOverlay.UnrevealedCityMoveEventScale = 1.2803;
            enterpriseEnv.CampOverlay.HarvestSpatialScale = 0.2278;
            enterpriseEnv.CampOverlay.RegionControlScale = 1.3306;
            enterpriseEnv.CampOverlay.CityStyleGapScale = 1.8578;
            enterpriseEnv.CampOverlay.BuildFacilityBoardProgressBonus = 7.5556;
            enterpriseEnv.CampOverlay.SpecialActionScale = 1.0570;
            enterpriseEnv.StrategicTuning.RouteStanceRedZoneBias = 0.8069;
            enterpriseEnv.StrategicTuning.StyleCellPenalty = 7.2588;
            enterpriseEnv.StrategicTuning.WildcardStyleCellPenalty = 4.2000;
            enterpriseEnv.StrategicTuning.WildcardHighStyleBonus = 4.0000;
            enterpriseEnv.StrategicTuning.WildcardBuildBonusEarly = 9.0000;
            enterpriseEnv.StrategicTuning.WildcardBuildBonusLate = 5.0000;
            enterpriseEnv.StrategicTuning.WildcardRetireSlotBonus = 4.0000;
            enterpriseEnv.StrategicTuning.DispatchExpectedUsesScale = 1.0000;
            enterpriseEnv.StrategicTuning.ReservationWeightScale = 1.4711;
            enterpriseEnv.StrategicTuning.LiquidationPressureScale = 1.1915;
            enterpriseEnv.StrategicTuning.ScoreConversionScale = 1.4545;
            enterpriseEnv.StrategicTuning.EnterpriseCoopBonusScale = 1.1729;
            enterpriseEnv.StrategicTuning.RemoveOwnSynergyScale = 1.4361;
            enterpriseEnv.FormulaTuning.OpponentHarmWeight = 0.2808;
            enterpriseEnv.FormulaTuning.RegionEarlyWeight = 0.1576;
            enterpriseEnv.FormulaTuning.RegionAbandonDeficit = 1.6539;
            enterpriseEnv.FormulaTuning.RegionSafeLead = 4.1238;
            enterpriseEnv.FormulaTuning.RegionRoundExponent = 0.9371;
            enterpriseEnv.FormulaTuning.RegionLeadScaleBase = 0.6198;
            enterpriseEnv.FormulaTuning.RegionLeadScaleDecay = 0.3130;
            enterpriseEnv.FormulaTuning.RegionWinTieBaseProb = 0.3150;
            enterpriseEnv.FormulaTuning.RegionWinTieDecay = 0.1302;
            enterpriseEnv.FormulaTuning.RegionTieProbBase = 0.3225;
            enterpriseEnv.FormulaTuning.RegionTieProbDecay = 0.1614;
            enterpriseEnv.FormulaTuning.RegionDeficitProbBase = 0.1909;
            enterpriseEnv.FormulaTuning.RegionDeficitExponent = 1.5450;
            enterpriseEnv.FormulaTuning.RedZoneLocationHarvestMult = 1.4369;
            enterpriseEnv.FormulaTuning.OuterZoneLocationHarvestMult = 0.7713;
            enterpriseEnv.FormulaTuning.HarvestBaseOffset = 0.3067;
            enterpriseEnv.FormulaTuning.HarvestPerRoundSlope = 0.3726;
            enterpriseEnv.FormulaTuning.HarvestHorizonCap = 4.3439;
            enterpriseEnv.FormulaTuning.HarvestSlotScale = 0.3041;
            enterpriseEnv.FormulaTuning.ExploreFutureYieldScale = 0.5149;
            enterpriseEnv.FormulaTuning.UnrevealedRedExpectedUnits = 1.6033;
            enterpriseEnv.FormulaTuning.UnrevealedYellowExpectedUnits = 1.8022;
            enterpriseEnv.FormulaTuning.UnrevealedGreenExpectedUnits = 1.8506;
            enterpriseEnv.FormulaTuning.CityDestSelfWeight = 0.6777;
            enterpriseEnv.FormulaTuning.CityDestAdjWeight = 0.3476;
            enterpriseEnv.FormulaTuning.CityDestHorizonOffset = 0.8493;
            enterpriseEnv.FormulaTuning.CityDestHorizonSlope = 0.3509;
            enterpriseEnv.FormulaTuning.CityDestHorizonCap = 4.9150;
            enterpriseEnv.FormulaTuning.CityDepartureRetentionRatio = 0.4938;
            enterpriseEnv.FormulaTuning.RedApproachRampR1 = 0.6162;
            enterpriseEnv.FormulaTuning.RedApproachRampR2 = 0.9762;
            enterpriseEnv.FormulaTuning.RedApproachRampR3 = 1.6225;
            enterpriseEnv.FormulaTuning.RedEntryRampR4 = 1.3067;
            enterpriseEnv.FormulaTuning.RedEntryRampR5 = 0.6236;
            enterpriseEnv.FormulaTuning.RedEntryRampR6 = 0.5668;
            enterpriseEnv.FormulaTuning.RedEntryInnerUnrevealedRatio = 0.6015;
            enterpriseEnv.FormulaTuning.TwoHopSecondMoveDiscount = 0.8299;
            enterpriseEnv.FormulaTuning.RouteOwnCityTrafficWeight = 2.7407;
            enterpriseEnv.FormulaTuning.RouteOppCityTrafficWeight = 1.3843;
            enterpriseEnv.FormulaTuning.RouteHorizonOffset = 0.1480;
            enterpriseEnv.FormulaTuning.RouteHorizonSlope = 0.3680;
            enterpriseEnv.FormulaTuning.RouteHorizonCap = 3.3926;
            enterpriseEnv.FormulaTuning.SlotOwnCityFootPenalty = 4.7357;
            enterpriseEnv.FormulaTuning.SlotDuplicateOwnPenalty = 3.9244;
            enterpriseEnv.FormulaTuning.MoveOwnFromHarvestLossRatio = 0.6609;
            enterpriseEnv.FormulaTuning.MoveOppHarvestSwingScale = 0.4525;
            enterpriseEnv.FormulaTuning.ReplaceOwnSlotPenalty = 14.9839;
            enterpriseEnv.FormulaTuning.ReplaceOppHarvestBonusRatio = 0.2562;
            enterpriseEnv.FormulaTuning.ReplaceTempoFlatBonus = 5.5309;
            enterpriseEnv.FormulaTuning.RemoveOwnHarvestLossRatio = 0.6922;
            enterpriseEnv.FormulaTuning.RemoveOwnBasePenalty = 11.0283;
            enterpriseEnv.FormulaTuning.RemoveOwnDuplicatePenalty = 4.0047;
            enterpriseEnv.FormulaTuning.RemoveOppBaseBonus = 2.7026;
            enterpriseEnv.FormulaTuning.RemoveOppLocResourceScale = 0.1109;
            enterpriseEnv.FormulaTuning.RemoveOppRouteScale = 0.9271;
            enterpriseEnv.FormulaTuning.StyleGapBaseUnit = 6.2906;
            enterpriseEnv.FormulaTuning.StylePrimaryDirectionMult = 1.2250;
            enterpriseEnv.FormulaTuning.StyleScoreTiltBase = 0.7497;
            enterpriseEnv.FormulaTuning.StyleScoreTiltSlope = 0.1031;
            enterpriseEnv.FormulaTuning.StyleImmediateScoreMult = 6.3129;
            enterpriseEnv.FormulaTuning.StyleImmediateFlatBonus = 6.9665;
            enterpriseEnv.FormulaTuning.StyleMultiDeclareMult = 1.4079;
            enterpriseEnv.FormulaTuning.StyleReservedSlotImproveBonus = 3.5359;
            enterpriseEnv.FormulaTuning.StyleReservedSlotProtectPenalty = 3.3138;
            enterpriseEnv.FormulaTuning.PrimaryStyleActionBonus = 6.6433;
            enterpriseEnv.FormulaTuning.MainActionOpportunityBaseCost = 4.4017;
            enterpriseEnv.FormulaTuning.DelayedRemoveRentalBonusEarly = 3.4043;
            enterpriseEnv.FormulaTuning.DelayedRemoveRentalBonusLate = 2.6124;
            enterpriseEnv.FormulaTuning.RelationLambda = 4.4731;
            enterpriseEnv.FormulaTuning.RelationHalfScale = 25.0559;
            enterpriseEnv.FormulaTuning.RelationClampLimit = 15.7378;
            enterpriseEnv.FormulaTuning.SaleLiqWithOutletRate = 0.2767;
            enterpriseEnv.FormulaTuning.SaleLiqWithOutletCap = 9.0410;
            enterpriseEnv.FormulaTuning.SaleLiqNoOutletRate = 0.1045;
            enterpriseEnv.FormulaTuning.SaleLiqNoOutletCap = 6.4168;
            enterpriseEnv.FormulaTuning.ReservationBreachUnitPenalty = 3.9379;
            enterpriseEnv.FormulaTuning.SalePreviewSpreadScale = 0.7338;
            enterpriseEnv.FormulaTuning.SalePreviewRemainderUnitBonus = 0.6069;
            enterpriseEnv.FormulaTuning.ResourceDiscountUnitValue = 3.2840;
            enterpriseEnv.FormulaTuning.SharedCompanyInfluencePlaceRatio = 0.4956;
            enterpriseEnv.FormulaTuning.EnterpriseFutureTriggerSlope = 0.2478;
            enterpriseEnv.FormulaTuning.EnterpriseStep2Discount = 0.3187;
            enterpriseEnv.FormulaTuning.EnterpriseStep3Discount = 0.1930;
            enterpriseEnv.FormulaTuning.EnterpriseProgressionNeutralMult = 1.2326;
            enterpriseEnv.FormulaTuning.EnterpriseProgressionDeltaScale = 0.4092;
            enterpriseEnv.FormulaTuning.T1EnterpriseTrackScoreScale = 0.6588;
            enterpriseEnv.FormulaTuning.DispatchReturnBasicCardBonus = 8.0000;
            profile.EnvironmentProfiles["enterprise"] = enterpriseEnv;

            // infected 已回填 2026-12-11 321 维全零无偏起点正交蛇形对偶 ES 优胜包（352 局 0 硬报错，24 局盲测 31.75 超越旧版 31.43，同局对抗旧基线胜率 56.2%~66.7%）
            var infectedEnv = MakeEnv("infected");
            infectedEnv.RoundConversionCurves[AssetValueKind.GoldVoucher] = new[] { 0.1059, 0.0788, -0.3356, -0.1595, 0.1404, 0.2043, 0.0155, -0.0552 };
            infectedEnv.RoundConversionCurves[AssetValueKind.Originium] = new[] { -0.1619, -0.1824, -0.0193, 0.1293, -0.2449, -0.0665, 0.0929, 0.1180 };
            infectedEnv.RoundConversionCurves[AssetValueKind.OriginiumShard] = new[] { 0.3185, 0.0633, -0.0002, -0.0872, -0.1926, -0.2547, -0.0971, 0.1061 };
            infectedEnv.RoundConversionCurves[AssetValueKind.Iron] = new[] { -0.0510, 0.1417, 0.1295, 0.1540, -0.0365, 0.1805, 0.1834, 0.1658 };
            infectedEnv.RoundConversionCurves[AssetValueKind.PureOriginium] = new[] { 0.1957, -0.1040, -0.0689, -0.2419, 0.2455, -0.1219, 0.1190, 0.2206 };
            infectedEnv.EffectRoundCurves["influence.place"] = new[] { 0.0997, 0.1068, -0.0644, 0.1019, -0.0856, 0.2679, 0.0094, -0.0945 };
            infectedEnv.EffectRoundCurves["influence.remove"] = new[] { -0.2275, 0.0055, -0.1627, 0.0522, 0.0518, -0.1381, 0.0361, -0.2112 };
            infectedEnv.EffectRoundCurves["influence.replace"] = new[] { -0.1885, -0.0038, -0.0055, 0.1583, -0.2140, -0.0548, 0.1444, 0.2226 };
            infectedEnv.EffectRoundCurves["influence.move"] = new[] { 0.1448, -0.0108, -0.0366, -0.0896, 0.1610, 0.1523, 0.0035, 0.1478 };
            infectedEnv.EffectRoundCurves["influence.remove_own"] = new[] { -0.2282, 0.1856, 0.0345, 0.2138, -0.1363, -0.2729, 0.3001, 0.2432 };
            infectedEnv.EffectRoundCurves["card.remove_marker"] = new[] { -0.2169, 0.0848, -0.1755, -0.1165, -0.0537, -0.1186, 0.2276, 0.2465 };
            infectedEnv.EffectRoundCurves["card.discard_hand"] = new[] { -0.1980, 0.2216, 0.1305, -0.1643, -0.0647, 0.2232, 0.1289, 0.1974 };
            infectedEnv.EffectRoundCurves["action.main"] = new[] { -0.2795, 0.1344, -0.0447, 0.2008, 0.0665, 0.2333, -0.1445, -0.1017 };
            infectedEnv.EffectRoundCurves["character.cover"] = new[] { -0.0817, 0.1916, 0.1189, 0.0682, 0.1264, 0.0011, 0.2623, 0.0049 };
            infectedEnv.EffectRoundCurves["facility.build"] = new[] { -0.2050, -0.0951, 0.0496, -0.2198, -0.2425, 0.1729, -0.3031, -0.0206 };
            infectedEnv.EffectRoundCurves["city.move"] = new[] { 0.1954, -0.1036, -0.1606, -0.0068, -0.1669, -0.2191, -0.0752, -0.1691 };
            infectedEnv.EffectRoundCurves["location.harvest"] = new[] { 0.2162, -0.0820, -0.2147, -0.2167, -0.1878, 0.0209, -0.1622, -0.0571 };
            infectedEnv.EffectRoundCurves["event.green"] = new[] { 0.1230, 0.1438, -0.1247, 0.0575, 0.1521, 0.1190, 0.0790, -0.2017 };
            infectedEnv.EffectRoundCurves["event.yellow"] = new[] { -0.2441, -0.0275, -0.2074, 0.1101, -0.2657, -0.1587, -0.0894, 0.0955 };
            infectedEnv.EffectRoundCurves["event.red"] = new[] { 0.0139, -0.1914, -0.1479, -0.1906, 0.2075, -0.1048, -0.1733, -0.0976 };
            infectedEnv.EffectRoundCurves["enterprise.upgrade"] = new[] { 0.2834, 0.0700, 0.2136, 0.2052, -0.0883, -0.0103, -0.0485, 0.1739 };
            infectedEnv.EffectRoundCurves["enterprise.special"] = new[] { 0.1860, 0.1145, -0.1088, -0.0474, 0.1120, 0.1323, 0.2559, -0.2429 };
            infectedEnv.EffectRoundCurves["reward.contract"] = new[] { 0.1177, 0.2112, 0.1538, 0.2535, 0.1045, 0.1353, 0.0244, -0.2446 };
            infectedEnv.EffectRoundCurves["operator.dispatch"] = new[] { 0.1040, -0.0540, 0.1637, 0.0489, -0.2144, 0.1804, -0.1507, -0.3260 };
            infectedEnv.EffectRoundCurves["reward.honor"] = new[] { 0.0418, -0.1199, -0.2184, 0.1585, -0.2132, -0.1312, -0.3192, 0.0840 };
            infectedEnv.Ar1CharacterHoldThresholdScale = 1.0977;
            infectedEnv.RedZoneOverlay.ActionOpportunityCostScale = 1.2159;
            infectedEnv.RedZoneOverlay.RedZoneApproachPotential = 8.7999;
            infectedEnv.RedZoneOverlay.RedZoneEntryBonus = 14.1102;
            infectedEnv.RedZoneOverlay.CityMoveBaseBonus = 0.9761;
            infectedEnv.RedZoneOverlay.UnrevealedCityMoveEventScale = 1.2590;
            infectedEnv.RedZoneOverlay.HarvestSpatialScale = 0.9950;
            infectedEnv.RedZoneOverlay.RegionControlScale = 1.0481;
            infectedEnv.RedZoneOverlay.CityStyleGapScale = 0.6789;
            infectedEnv.RedZoneOverlay.BuildFacilityBoardProgressBonus = 11.8407;
            infectedEnv.RedZoneOverlay.SpecialActionScale = 1.1277;
            infectedEnv.CampOverlay.ActionOpportunityCostScale = 0.9007;
            infectedEnv.CampOverlay.RedZoneApproachPotential = 2.2505;
            infectedEnv.CampOverlay.RedZoneEntryBonus = 0.6628;
            infectedEnv.CampOverlay.CityMoveBaseBonus = 2.6514;
            infectedEnv.CampOverlay.UnrevealedCityMoveEventScale = 1.3681;
            infectedEnv.CampOverlay.HarvestSpatialScale = 0.5961;
            infectedEnv.CampOverlay.RegionControlScale = 1.5143;
            infectedEnv.CampOverlay.CityStyleGapScale = 2.2627;
            infectedEnv.CampOverlay.BuildFacilityBoardProgressBonus = 4.9007;
            infectedEnv.CampOverlay.SpecialActionScale = 1.2358;
            infectedEnv.StrategicTuning.RouteStanceRedZoneBias = -3.4782;
            infectedEnv.StrategicTuning.StyleCellPenalty = 5.3669;
            infectedEnv.StrategicTuning.WildcardStyleCellPenalty = 6.0729;
            infectedEnv.StrategicTuning.WildcardHighStyleBonus = 3.3372;
            infectedEnv.StrategicTuning.WildcardBuildBonusEarly = 8.1050;
            infectedEnv.StrategicTuning.WildcardBuildBonusLate = 8.1248;
            infectedEnv.StrategicTuning.WildcardRetireSlotBonus = 3.7493;
            infectedEnv.StrategicTuning.DispatchExpectedUsesScale = 0.7851;
            infectedEnv.StrategicTuning.ReservationWeightScale = 0.9664;
            infectedEnv.StrategicTuning.LiquidationPressureScale = 1.0175;
            infectedEnv.StrategicTuning.ScoreConversionScale = 1.1937;
            infectedEnv.StrategicTuning.EnterpriseCoopBonusScale = 1.1200;
            infectedEnv.StrategicTuning.RemoveOwnSynergyScale = 1.0684;
            infectedEnv.FormulaTuning.OpponentHarmWeight = 0.2352;
            infectedEnv.FormulaTuning.RegionEarlyWeight = 0.2520;
            infectedEnv.FormulaTuning.RegionAbandonDeficit = 2.8851;
            infectedEnv.FormulaTuning.RegionSafeLead = 4.1659;
            infectedEnv.FormulaTuning.RegionRoundExponent = 0.9478;
            infectedEnv.FormulaTuning.RegionLeadScaleBase = 0.7177;
            infectedEnv.FormulaTuning.RegionLeadScaleDecay = 0.2990;
            infectedEnv.FormulaTuning.RegionWinTieBaseProb = 0.2187;
            infectedEnv.FormulaTuning.RegionWinTieDecay = 0.2390;
            infectedEnv.FormulaTuning.RegionTieProbBase = 0.1854;
            infectedEnv.FormulaTuning.RegionTieProbDecay = 0.1446;
            infectedEnv.FormulaTuning.RegionDeficitProbBase = 0.2356;
            infectedEnv.FormulaTuning.RegionDeficitExponent = 1.7148;
            infectedEnv.FormulaTuning.RedZoneLocationHarvestMult = 1.3662;
            infectedEnv.FormulaTuning.OuterZoneLocationHarvestMult = 0.9245;
            infectedEnv.FormulaTuning.HarvestBaseOffset = 0.3264;
            infectedEnv.FormulaTuning.HarvestPerRoundSlope = 0.2999;
            infectedEnv.FormulaTuning.HarvestHorizonCap = 4.4319;
            infectedEnv.FormulaTuning.HarvestSlotScale = 0.4538;
            infectedEnv.FormulaTuning.ExploreFutureYieldScale = 0.2711;
            infectedEnv.FormulaTuning.UnrevealedRedExpectedUnits = 1.8771;
            infectedEnv.FormulaTuning.UnrevealedYellowExpectedUnits = 1.6141;
            infectedEnv.FormulaTuning.UnrevealedGreenExpectedUnits = 1.8636;
            infectedEnv.FormulaTuning.CityDestSelfWeight = 0.5777;
            infectedEnv.FormulaTuning.CityDestAdjWeight = 0.2489;
            infectedEnv.FormulaTuning.CityDestHorizonOffset = 0.9108;
            infectedEnv.FormulaTuning.CityDestHorizonSlope = 0.4397;
            infectedEnv.FormulaTuning.CityDestHorizonCap = 4.5053;
            infectedEnv.FormulaTuning.CityDepartureRetentionRatio = 0.4141;
            infectedEnv.FormulaTuning.RedApproachRampR1 = 0.8122;
            infectedEnv.FormulaTuning.RedApproachRampR2 = 0.6601;
            infectedEnv.FormulaTuning.RedApproachRampR3 = 1.0649;
            infectedEnv.FormulaTuning.RedEntryRampR4 = 1.1931;
            infectedEnv.FormulaTuning.RedEntryRampR5 = 0.9187;
            infectedEnv.FormulaTuning.RedEntryRampR6 = 0.6107;
            infectedEnv.FormulaTuning.RedEntryInnerUnrevealedRatio = 0.3935;
            infectedEnv.FormulaTuning.TwoHopSecondMoveDiscount = 1.0083;
            infectedEnv.FormulaTuning.RouteOwnCityTrafficWeight = 2.1328;
            infectedEnv.FormulaTuning.RouteOppCityTrafficWeight = 1.7656;
            infectedEnv.FormulaTuning.RouteHorizonOffset = 0.2630;
            infectedEnv.FormulaTuning.RouteHorizonSlope = 0.4281;
            infectedEnv.FormulaTuning.RouteHorizonCap = 3.0749;
            infectedEnv.FormulaTuning.SlotOwnCityFootPenalty = 2.9502;
            infectedEnv.FormulaTuning.SlotDuplicateOwnPenalty = 2.8796;
            infectedEnv.FormulaTuning.MoveOwnFromHarvestLossRatio = 0.7528;
            infectedEnv.FormulaTuning.MoveOppHarvestSwingScale = 0.2959;
            infectedEnv.FormulaTuning.ReplaceOwnSlotPenalty = 15.2186;
            infectedEnv.FormulaTuning.ReplaceOppHarvestBonusRatio = 0.4042;
            infectedEnv.FormulaTuning.ReplaceTempoFlatBonus = 3.6923;
            infectedEnv.FormulaTuning.RemoveOwnHarvestLossRatio = 0.5716;
            infectedEnv.FormulaTuning.RemoveOwnBasePenalty = 10.4771;
            infectedEnv.FormulaTuning.RemoveOwnDuplicatePenalty = 4.3014;
            infectedEnv.FormulaTuning.RemoveOppBaseBonus = 1.0919;
            infectedEnv.FormulaTuning.RemoveOppLocResourceScale = 0.1497;
            infectedEnv.FormulaTuning.RemoveOppRouteScale = 0.8715;
            infectedEnv.FormulaTuning.StyleGapBaseUnit = 4.2280;
            infectedEnv.FormulaTuning.StylePrimaryDirectionMult = 1.4358;
            infectedEnv.FormulaTuning.StyleScoreTiltBase = 0.4890;
            infectedEnv.FormulaTuning.StyleScoreTiltSlope = 0.1770;
            infectedEnv.FormulaTuning.StyleImmediateScoreMult = 6.5118;
            infectedEnv.FormulaTuning.StyleImmediateFlatBonus = 5.3775;
            infectedEnv.FormulaTuning.StyleMultiDeclareMult = 1.2964;
            infectedEnv.FormulaTuning.StyleReservedSlotImproveBonus = 1.5808;
            infectedEnv.FormulaTuning.StyleReservedSlotProtectPenalty = 5.4444;
            infectedEnv.FormulaTuning.PrimaryStyleActionBonus = 5.7186;
            infectedEnv.FormulaTuning.MainActionOpportunityBaseCost = 3.4112;
            infectedEnv.FormulaTuning.DelayedRemoveRentalBonusEarly = 3.8080;
            infectedEnv.FormulaTuning.DelayedRemoveRentalBonusLate = 3.2412;
            infectedEnv.FormulaTuning.RelationLambda = 6.4820;
            infectedEnv.FormulaTuning.RelationHalfScale = 29.0671;
            infectedEnv.FormulaTuning.RelationClampLimit = 11.9119;
            infectedEnv.FormulaTuning.SaleLiqWithOutletRate = 0.1652;
            infectedEnv.FormulaTuning.SaleLiqWithOutletCap = 8.8142;
            infectedEnv.FormulaTuning.SaleLiqNoOutletRate = 0.2474;
            infectedEnv.FormulaTuning.SaleLiqNoOutletCap = 8.1184;
            infectedEnv.FormulaTuning.ReservationBreachUnitPenalty = 2.6817;
            infectedEnv.FormulaTuning.SalePreviewSpreadScale = 0.6589;
            infectedEnv.FormulaTuning.SalePreviewRemainderUnitBonus = 0.9210;
            infectedEnv.FormulaTuning.ResourceDiscountUnitValue = 3.6841;
            infectedEnv.FormulaTuning.SharedCompanyInfluencePlaceRatio = 0.4104;
            infectedEnv.FormulaTuning.EnterpriseFutureTriggerSlope = 0.3727;
            infectedEnv.FormulaTuning.EnterpriseStep2Discount = 0.5315;
            infectedEnv.FormulaTuning.EnterpriseStep3Discount = 0.2769;
            infectedEnv.FormulaTuning.EnterpriseProgressionNeutralMult = 1.3412;
            infectedEnv.FormulaTuning.EnterpriseProgressionDeltaScale = 0.7570;
            infectedEnv.FormulaTuning.T1EnterpriseTrackScoreScale = 0.6492;
            infectedEnv.FormulaTuning.DispatchReturnBasicCardBonus = 8.0335;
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

            // 1. 复制资源 8 回合预期曲线与第三层效果 8 回合价值曲线（优先取环境第三层，禁止缺失或非 8 长度数组静默补零）
            var curves = new Dictionary<AssetValueKind, double[]>();
            var srcCurves = (envProfile?.RoundConversionCurves != null && envProfile.RoundConversionCurves.Count > 0)
                ? envProfile.RoundConversionCurves
                : routeBaseProfile.RoundConversionCurves;
            foreach (AssetValueKind kind in Enum.GetValues(typeof(AssetValueKind)))
            {
                double[] chosenCurve = null;
                if (srcCurves != null && srcCurves.TryGetValue(kind, out var ec))
                    chosenCurve = ec;
                else if (routeBaseProfile.RoundConversionCurves != null && routeBaseProfile.RoundConversionCurves.TryGetValue(kind, out var bc))
                    chosenCurve = bc;

                if (chosenCurve == null || chosenCurve.Length != 8)
                    throw new InvalidOperationException($"环境 '{envKey}' 的资源回合曲线缺失或长度不为 8: {kind}");
                curves[kind] = (double[])chosenCurve.Clone();
            }

            var effCurves = new Dictionary<string, double[]>(StringComparer.Ordinal);
            if (routeBaseProfile.EffectRoundCurves != null)
            {
                foreach (var kv in routeBaseProfile.EffectRoundCurves)
                {
                    if (kv.Value == null || kv.Value.Length != 8)
                        throw new InvalidOperationException($"基础效果回合曲线为 null 或长度不为 8: {kv.Key}");
                    effCurves[kv.Key] = (double[])kv.Value.Clone();
                }
            }
            if (envProfile?.EffectRoundCurves != null)
            {
                foreach (var kv in envProfile.EffectRoundCurves)
                {
                    if (kv.Value == null || kv.Value.Length != 8)
                        throw new InvalidOperationException($"环境 '{envKey}' 的效果回合曲线为 null 或长度不为 8: {kv.Key}");
                    effCurves[kv.Key] = (double[])kv.Value.Clone();
                }
            }

            var tuning = (envProfile?.StrategicTuning ?? routeBaseProfile.StrategicTuning ?? new StrategicTuningParams()).Clone();
            var formula = (envProfile?.FormulaTuning ?? routeBaseProfile.FormulaTuning ?? new TacticalFormulaParams()).Clone();
            bool hasEnvFormula = envProfile?.FormulaTuning != null;
            RouteOverlaySpec envRoute = (useRouteOverlay && envProfile != null)
                ? (useCampOverlay ? envProfile.CampOverlay : envProfile.RedZoneOverlay)
                : null;

            var specialMarkers = routeBaseProfile.SpecialMarkerValues;
            if (envProfile?.SpecialMarkerCurves != null && envProfile.SpecialMarkerCurves.Count > 0)
            {
                specialMarkers = new Dictionary<string, SpecialMarkerValueDefinition>(StringComparer.Ordinal);
                if (routeBaseProfile.SpecialMarkerValues != null)
                {
                    foreach (var kv in routeBaseProfile.SpecialMarkerValues)
                    {
                        specialMarkers[kv.Key] = new SpecialMarkerValueDefinition
                        {
                            MarkerDefinitionId = kv.Value.MarkerDefinitionId,
                            RoundValues = (double[])kv.Value.RoundValues.Clone(),
                            IsCalibrated = kv.Value.IsCalibrated,
                            Note = kv.Value.Note
                        };
                    }
                }
                foreach (var kv in envProfile.SpecialMarkerCurves)
                {
                    if (kv.Value == null || kv.Value.Length != 8)
                        throw new InvalidOperationException($"环境 '{envKey}' 的特殊标记曲线长度必须为 8: {kv.Key}");
                    specialMarkers[kv.Key] = new SpecialMarkerValueDefinition
                    {
                        MarkerDefinitionId = kv.Key,
                        RoundValues = (double[])kv.Value.Clone(),
                        IsCalibrated = true
                    };
                }
            }

            // 2. 应用第三层环境路线姿态与全量公式参数驱动即时价值判断
            var composed = new ValueProfile
            {
                ProfileVersion = routeBaseProfile.ProfileVersion + (string.IsNullOrEmpty(envKey) ? "" : ":" + envKey),
                ReferencePrices = routeBaseProfile.ReferencePrices,
                RoundConversionCurves = curves,
                EffectRoundCurves = effCurves,
                EffectReferenceValues = routeBaseProfile.EffectReferenceValues,
                SpecialMarkerValues = specialMarkers,
                LuaSummaryBindings = routeBaseProfile.LuaSummaryBindings,
                ScoringConfig = routeBaseProfile.ScoringConfig,
                OpponentHarmWeight = hasEnvFormula ? formula.OpponentHarmWeight : routeBaseProfile.OpponentHarmWeight,
                RegionEarlyWeight = hasEnvFormula ? formula.RegionEarlyWeight : routeBaseProfile.RegionEarlyWeight,
                RegionAbandonDeficit = hasEnvFormula ? formula.RegionAbandonDeficit : routeBaseProfile.RegionAbandonDeficit,
                RegionSafeLead = hasEnvFormula ? formula.RegionSafeLead : routeBaseProfile.RegionSafeLead,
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
                FormulaTuning = formula,
                EnvironmentProfiles = routeBaseProfile.EnvironmentProfiles,
                EntrepreneurProfiles = routeBaseProfile.EntrepreneurProfiles
            };

            // 3. 叠加单个企业家的第三层专属参数（全 8 回合直接叠加，无任何插值或安全带夹紧）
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
                    tuning.StyleCellPenalty += ep.StyleCellPenaltyDelta;
                    tuning.WildcardStyleCellPenalty += ep.StyleCellPenaltyDelta * 0.7;
                    tuning.WildcardBuildBonusEarly += ep.WildcardBuildBonusDelta;
                    tuning.WildcardBuildBonusLate += ep.WildcardBuildBonusDelta * 0.6;
                    tuning.DispatchExpectedUsesScale *= ep.DispatchUsesScaleMult;
                    tuning.ReservationWeightScale *= ep.ReservationScaleMult;
                    tuning.LiquidationPressureScale *= ep.LiquidationScaleMult;
                    tuning.ScoreConversionScale *= ep.ScoreConversionScaleMult;
                    tuning.EnterpriseCoopBonusScale *= ep.EnterpriseCoopScaleMult;
                    composed.RedZoneEntryBonus += ep.RedZoneEntryDelta;
                    composed.BuildFacilityBoardProgressBonus += ep.BuildProgressDelta;
                    composed.CityStyleGapScale *= ep.CityStyleGapScaleMult;
                    composed.SpecialActionScale *= ep.SpecialActionScaleMult;
                    composed.Ar1CharacterHoldThresholdScale *= ep.Ar1HoldScaleMult;

                    if (ep.RoundConversionCurveDeltas != null)
                    {
                        foreach (var kv in ep.RoundConversionCurveDeltas)
                        {
                            if (kv.Value == null || kv.Value.Length != 8)
                                throw new InvalidOperationException($"企业家 '{ep.EntrepreneurId}' 的资源曲线增量长度必须为 8: {kv.Key}");
                            if (!curves.TryGetValue(kv.Key, out var baseCurve) || baseCurve == null || baseCurve.Length != 8)
                                throw new InvalidOperationException($"企业家 '{ep.EntrepreneurId}' 引用的基础资源曲线缺失: {kv.Key}");
                            for (int i = 0; i < 8; i++)
                            {
                                baseCurve[i] += kv.Value[i];
                            }
                        }
                    }

                    if (ep.EffectRoundCurveDeltas != null)
                    {
                        foreach (var kv in ep.EffectRoundCurveDeltas)
                        {
                            if (string.IsNullOrEmpty(kv.Key) || kv.Value == null || kv.Value.Length != 8)
                                throw new InvalidOperationException($"企业家 '{ep.EntrepreneurId}' 的效果曲线增量键无效或长度不为 8: {kv.Key}");
                            if (routeBaseProfile.EffectReferenceValues == null || !routeBaseProfile.EffectReferenceValues.ContainsKey(kv.Key))
                                throw new InvalidOperationException($"企业家 '{ep.EntrepreneurId}' 的效果曲线增量引用了未注册的 EffectKey: {kv.Key}");
                            if (!effCurves.TryGetValue(kv.Key, out var baseEff) || baseEff == null || baseEff.Length != 8)
                            {
                                baseEff = new double[8];
                                effCurves[kv.Key] = baseEff;
                            }
                            for (int i = 0; i < 8; i++)
                            {
                                baseEff[i] += kv.Value[i];
                            }
                        }
                    }
                }
            }

            ValidateProfile(composed);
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
            foreach (var key in new List<string>(profile.EffectRoundCurves.Keys))
            {
                profile.EffectRoundCurves[key] = new double[8];
            }
            profile.EnvironmentProfiles.Clear();
            profile.EntrepreneurProfiles.Clear();
            ValidateProfile(profile);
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

            static void ValidateCurve8(double[] curve, string label)
            {
                if (curve == null || curve.Length != 8)
                    throw new InvalidOperationException($"8 回合曲线缺失或长度不为 8: {label}");
                for (int i = 0; i < 8; i++)
                {
                    if (double.IsNaN(curve[i]) || double.IsInfinity(curve[i]))
                        throw new InvalidOperationException($"8 回合曲线含非法数值 NaN/Infinity: {label}[R{i + 1}]={curve[i]}");
                }
            }

            if (profile.ReferencePrices == null)
                throw new InvalidOperationException("ReferencePrices 不能为 null。");
            if (profile.RoundConversionCurves == null)
                throw new InvalidOperationException("RoundConversionCurves 不能为 null。");
            if (profile.EffectReferenceValues == null || profile.EffectReferenceValues.Count == 0)
                throw new InvalidOperationException("EffectReferenceValues 不能为空。");

            foreach (AssetValueKind kind in Enum.GetValues(typeof(AssetValueKind)))
            {
                if (!profile.ReferencePrices.TryGetValue(kind, out double b) || double.IsNaN(b) || double.IsInfinity(b) || b < 0)
                {
                    throw new InvalidOperationException($"参考价格缺失或非负约束失败: {kind}={b}");
                }
                if (!profile.RoundConversionCurves.TryGetValue(kind, out var curve))
                {
                    throw new InvalidOperationException($"资源 8 回合转化曲线缺失: {kind}");
                }
                ValidateCurve8(curve, $"RoundConversionCurves[{kind}]");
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

            foreach (var kv in profile.EffectReferenceValues)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value == null ||
                    double.IsNaN(kv.Value.DefaultValue) || double.IsInfinity(kv.Value.DefaultValue))
                {
                    throw new InvalidOperationException($"基础效果参考值条目无效: {kv.Key}");
                }
            }

            if (profile.EffectRoundCurves != null)
            {
                foreach (var kv in profile.EffectRoundCurves)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || !profile.EffectReferenceValues.ContainsKey(kv.Key))
                        throw new InvalidOperationException($"EffectRoundCurves 引用了未注册的 EffectKey: '{kv.Key}'");
                    ValidateCurve8(kv.Value, $"EffectRoundCurves[{kv.Key}]");
                }
            }

            if (profile.SpecialMarkerValues != null)
            {
                foreach (var kv in profile.SpecialMarkerValues)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value == null)
                        throw new InvalidOperationException($"SpecialMarkerValues 条目无效: '{kv.Key}'");
                    ValidateCurve8(kv.Value.RoundValues, $"SpecialMarkerValues[{kv.Key}]");
                }
            }

            if (profile.EnvironmentProfiles != null)
            {
                foreach (var envKv in profile.EnvironmentProfiles)
                {
                    var env = envKv.Value ?? throw new InvalidOperationException($"EnvironmentProfiles['{envKv.Key}'] 为 null");
                    if (env.RoundConversionCurves == null)
                        throw new InvalidOperationException($"EnvironmentProfiles['{envKv.Key}'].RoundConversionCurves 为 null");
                    foreach (AssetValueKind kind in Enum.GetValues(typeof(AssetValueKind)))
                    {
                        if (!env.RoundConversionCurves.TryGetValue(kind, out var ec))
                            throw new InvalidOperationException($"EnvironmentProfiles['{envKv.Key}'] 缺少资源 8 回合曲线: {kind}");
                        ValidateCurve8(ec, $"EnvironmentProfiles[{envKv.Key}].RoundConversionCurves[{kind}]");
                        double b = profile.ReferencePrices[kind];
                        for (int i = 0; i < 8; i++)
                        {
                            if (b > 0 && ec[i] < -1.0 - 1e-9)
                                throw new InvalidOperationException($"环境 '{envKv.Key}' 正参考价资产约束 c >= -1 失败: {kind}[R{i + 1}]={ec[i]}");
                        }
                    }
                    if (env.EffectRoundCurves != null)
                    {
                        foreach (var effKv in env.EffectRoundCurves)
                        {
                            if (string.IsNullOrWhiteSpace(effKv.Key) || !profile.EffectReferenceValues.ContainsKey(effKv.Key))
                                throw new InvalidOperationException($"EnvironmentProfiles['{envKv.Key}'].EffectRoundCurves 引用了未注册的 EffectKey: '{effKv.Key}'");
                            ValidateCurve8(effKv.Value, $"EnvironmentProfiles[{envKv.Key}].EffectRoundCurves[{effKv.Key}]");
                        }
                    }
                    if (env.SpecialMarkerCurves != null)
                    {
                        foreach (var smKv in env.SpecialMarkerCurves)
                        {
                            if (string.IsNullOrWhiteSpace(smKv.Key))
                                throw new InvalidOperationException($"EnvironmentProfiles['{envKv.Key}'].SpecialMarkerCurves 包含空键。");
                            ValidateCurve8(smKv.Value, $"EnvironmentProfiles[{envKv.Key}].SpecialMarkerCurves[{smKv.Key}]");
                        }
                    }
                }
            }

            if (profile.EntrepreneurProfiles != null)
            {
                foreach (var entKv in profile.EntrepreneurProfiles)
                {
                    var ep = entKv.Value ?? throw new InvalidOperationException($"EntrepreneurProfiles['{entKv.Key}'] 为 null");
                    if (ep.RoundConversionCurveDeltas != null)
                    {
                        foreach (var dKv in ep.RoundConversionCurveDeltas)
                        {
                            ValidateCurve8(dKv.Value, $"EntrepreneurProfiles[{entKv.Key}].RoundConversionCurveDeltas[{dKv.Key}]");
                        }
                    }
                    if (ep.EffectRoundCurveDeltas != null)
                    {
                        foreach (var dKv in ep.EffectRoundCurveDeltas)
                        {
                            if (string.IsNullOrWhiteSpace(dKv.Key) || !profile.EffectReferenceValues.ContainsKey(dKv.Key))
                                throw new InvalidOperationException($"EntrepreneurProfiles['{entKv.Key}'].EffectRoundCurveDeltas 引用了未注册的 EffectKey: '{dKv.Key}'");
                            ValidateCurve8(dKv.Value, $"EntrepreneurProfiles[{entKv.Key}].EffectRoundCurveDeltas[{dKv.Key}]");
                        }
                    }
                }
            }
        }
    }
}
