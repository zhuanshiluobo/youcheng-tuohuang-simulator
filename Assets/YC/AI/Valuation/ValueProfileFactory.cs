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
        public static ValueProfile CreateDefault(string profileVersion = "yc.value_profile.l3_20261214")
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
            // core 已回填 2026-12-11 全 8 回合独立无插值优胜包（24/24 盲测 29.92）；
            // enterprise 采用 2026-12-14 清洁经济曲线底座 + 463 维按企业与城市样式条件策略叠加层（含约翰老妈后期金券转分先验）；
            // infected 已回填 2026-12-11 329 维（含 T1 开局选企 9 维）全零无偏起点 36 代正交蛇形对偶 ES 优胜包；
            // entrepreneur 保留 2026-12-09 proto_liquid_endgame 优胜基座，待后续 8 回合重训更新。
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

            // enterprise 环境基线：采用与终局计分锚点（Score=12, PureOriginium=12, Iron->2, Shard->1.5, Ori->1.33, Gold R8->0.23）一致的清洁经济曲线与无偏效果平线底座，供双种群共演化训练
            var enterpriseEnv = MakeEnv("enterprise");
            enterpriseEnv.RoundConversionCurves[AssetValueKind.Iron] = new[] { 0.1500, 0.1000, 0.0200, -0.0800, -0.1800, -0.2800, -0.3800, -0.4600 };
            enterpriseEnv.RedZoneOverlay.BuildFacilityBoardProgressBonus = 11.5000;
            enterpriseEnv.RedZoneOverlay.CityStyleGapScale = 1.0500;
            enterpriseEnv.RedZoneOverlay.SpecialActionScale = 1.0800;
            enterpriseEnv.CampOverlay.BuildFacilityBoardProgressBonus = 9.5000;
            enterpriseEnv.CampOverlay.CityStyleGapScale = 1.6500;
            enterpriseEnv.CampOverlay.SpecialActionScale = 1.1500;
            PopulateDefaultEnterpriseAndStyleOverlays(enterpriseEnv);
            profile.EnvironmentProfiles["enterprise"] = enterpriseEnv;

            // infected 已回填 2026-12-11 329 维（含 T1 开局选企 9 维参数）全零无偏起点 36 代正交蛇形对偶 ES 优胜包（1,032 局 0 硬报错，24 局独立同局对抗上一轮 321 维基线 32.96 vs 30.85 净胜 +2.10 VP / 夺冠份额 62.5%，24 局自对弈盲测 32.15、余金降至 8.96）
            var infectedEnv = MakeEnv("infected");
            infectedEnv.RoundConversionCurves[AssetValueKind.GoldVoucher] = new[] { 0.1139, -0.2162, 0.5122, 0.2255, -0.2640, -0.1660, -0.2796, -0.1379 };
            infectedEnv.RoundConversionCurves[AssetValueKind.Originium] = new[] { -0.1982, 0.2035, -0.0654, -0.0819, -0.5520, -0.0293, 0.1313, -0.3124 };
            infectedEnv.RoundConversionCurves[AssetValueKind.OriginiumShard] = new[] { 0.6099, -0.0572, 0.0946, -0.3532, 0.1822, -0.1137, 0.1488, 0.3941 };
            infectedEnv.RoundConversionCurves[AssetValueKind.Iron] = new[] { 0.0030, 0.4759, -0.1774, 0.1130, 0.2337, -0.3677, -0.4731, -0.1518 };
            infectedEnv.RoundConversionCurves[AssetValueKind.PureOriginium] = new[] { 0.4389, -0.3170, 0.5297, 0.3006, -0.2730, 0.1509, 0.2102, 0.6223 };
            infectedEnv.EffectRoundCurves["influence.place"] = new[] { 0.0441, 0.1123, 0.0787, -0.1999, -0.3311, -0.3207, 0.3880, -0.0261 };
            infectedEnv.EffectRoundCurves["influence.remove"] = new[] { -0.2760, -0.1778, 0.2551, -0.0152, -0.3206, 0.5072, 0.1129, 0.0192 };
            infectedEnv.EffectRoundCurves["influence.replace"] = new[] { -0.2945, -0.0163, 0.2177, -0.3815, -0.2010, -0.4207, 0.0109, 0.1234 };
            infectedEnv.EffectRoundCurves["influence.move"] = new[] { 0.4386, 0.1379, 0.4755, 0.1082, 0.0581, -0.0788, 0.0181, -0.1533 };
            infectedEnv.EffectRoundCurves["influence.remove_own"] = new[] { 0.0500, -0.4947, -0.6624, 0.5325, 0.3180, 0.1459, -0.3128, 0.2551 };
            infectedEnv.EffectRoundCurves["card.remove_marker"] = new[] { 0.2387, -0.3668, -0.6588, 0.3661, 0.2760, 0.0778, 0.6326, 0.1837 };
            infectedEnv.EffectRoundCurves["card.discard_hand"] = new[] { -0.2719, 0.2360, 0.0509, 0.1066, -0.0657, -0.2476, -0.2563, -0.0840 };
            infectedEnv.EffectRoundCurves["action.main"] = new[] { 0.1758, -0.1602, -0.0520, -0.2909, -0.3019, -0.0488, -0.0944, 0.1418 };
            infectedEnv.EffectRoundCurves["character.cover"] = new[] { -0.1070, -0.0557, 0.0101, -0.1276, 0.1656, 0.3365, -0.3469, 0.3609 };
            infectedEnv.EffectRoundCurves["facility.build"] = new[] { -0.4184, -0.4355, -0.3202, -0.1405, 0.2592, 0.1885, 0.1931, -0.0417 };
            infectedEnv.EffectRoundCurves["city.move"] = new[] { 0.0879, -0.2736, -0.1240, -0.7071, 0.0527, -0.5047, -0.0796, -0.2767 };
            infectedEnv.EffectRoundCurves["location.harvest"] = new[] { 0.0001, -0.1597, -0.0457, 0.5713, 0.0426, -0.1623, -0.6196, -0.2218 };
            infectedEnv.EffectRoundCurves["event.green"] = new[] { -0.3164, 0.2915, -0.5989, 0.0742, -0.1612, 0.0093, 0.5066, 0.6480 };
            infectedEnv.EffectRoundCurves["event.yellow"] = new[] { -0.0260, 0.0037, -0.3768, -0.1959, 0.2787, -0.1685, 0.0736, 0.5888 };
            infectedEnv.EffectRoundCurves["event.red"] = new[] { 0.2798, 0.0757, 0.3618, 0.1221, 0.1521, 0.4423, 0.0660, -0.2976 };
            infectedEnv.EffectRoundCurves["enterprise.upgrade"] = new[] { 0.4746, -0.4387, -0.1692, 0.2475, 0.1732, -0.4194, -0.0396, 0.6896 };
            infectedEnv.EffectRoundCurves["enterprise.special"] = new[] { 0.1830, -0.1342, 0.0059, -0.1130, -0.2077, 0.2561, 0.0192, -0.2225 };
            infectedEnv.EffectRoundCurves["reward.contract"] = new[] { -0.3161, -0.0930, 0.0519, 0.0707, 0.1767, 0.1882, -0.4268, 0.3063 };
            infectedEnv.EffectRoundCurves["operator.dispatch"] = new[] { -0.1025, 0.1954, 0.3098, 0.1018, -0.4334, -0.1894, 0.1710, 0.3582 };
            infectedEnv.EffectRoundCurves["reward.honor"] = new[] { -0.0444, -0.5340, 0.2061, 0.0618, 0.3815, 0.5288, -0.1382, 0.1447 };
            infectedEnv.Ar1CharacterHoldThresholdScale = 0.0268;
            infectedEnv.RedZoneOverlay.ActionOpportunityCostScale = 1.5377;
            infectedEnv.RedZoneOverlay.RedZoneApproachPotential = 6.3019;
            infectedEnv.RedZoneOverlay.RedZoneEntryBonus = 8.8514;
            infectedEnv.RedZoneOverlay.CityMoveBaseBonus = 0.8179;
            infectedEnv.RedZoneOverlay.UnrevealedCityMoveEventScale = 1.1973;
            infectedEnv.RedZoneOverlay.HarvestSpatialScale = 0.5139;
            infectedEnv.RedZoneOverlay.RegionControlScale = 0.9309;
            infectedEnv.RedZoneOverlay.CityStyleGapScale = 0.2375;
            infectedEnv.RedZoneOverlay.BuildFacilityBoardProgressBonus = 11.7360;
            infectedEnv.RedZoneOverlay.SpecialActionScale = 0.9142;
            infectedEnv.CampOverlay.ActionOpportunityCostScale = 1.1359;
            infectedEnv.CampOverlay.RedZoneApproachPotential = -4.9659;
            infectedEnv.CampOverlay.RedZoneEntryBonus = 4.7611;
            infectedEnv.CampOverlay.CityMoveBaseBonus = 3.9531;
            infectedEnv.CampOverlay.UnrevealedCityMoveEventScale = 1.4072;
            infectedEnv.CampOverlay.HarvestSpatialScale = 0.5513;
            infectedEnv.CampOverlay.RegionControlScale = 0.9382;
            infectedEnv.CampOverlay.CityStyleGapScale = 1.6112;
            infectedEnv.CampOverlay.BuildFacilityBoardProgressBonus = 4.4555;
            infectedEnv.CampOverlay.SpecialActionScale = 1.0737;
            infectedEnv.StrategicTuning.RouteStanceRedZoneBias = -1.1856;
            infectedEnv.StrategicTuning.StyleCellPenalty = 5.1786;
            infectedEnv.StrategicTuning.WildcardStyleCellPenalty = 8.3362;
            infectedEnv.StrategicTuning.WildcardHighStyleBonus = 8.7846;
            infectedEnv.StrategicTuning.WildcardBuildBonusEarly = 8.7381;
            infectedEnv.StrategicTuning.WildcardBuildBonusLate = 4.4666;
            infectedEnv.StrategicTuning.WildcardRetireSlotBonus = -0.1480;
            infectedEnv.StrategicTuning.DispatchExpectedUsesScale = 0.4159;
            infectedEnv.StrategicTuning.ReservationWeightScale = 0.8252;
            infectedEnv.StrategicTuning.LiquidationPressureScale = 1.6039;
            infectedEnv.StrategicTuning.ScoreConversionScale = 1.3618;
            infectedEnv.StrategicTuning.EnterpriseCoopBonusScale = 1.5858;
            infectedEnv.StrategicTuning.RemoveOwnSynergyScale = 0.5916;
            infectedEnv.FormulaTuning.OpponentHarmWeight = 0.2210;
            infectedEnv.FormulaTuning.RegionEarlyWeight = 0.5042;
            infectedEnv.FormulaTuning.RegionAbandonDeficit = 1.5753;
            infectedEnv.FormulaTuning.RegionSafeLead = 4.8717;
            infectedEnv.FormulaTuning.RegionRoundExponent = 1.9108;
            infectedEnv.FormulaTuning.RegionLeadScaleBase = 0.4964;
            infectedEnv.FormulaTuning.RegionLeadScaleDecay = 0.3156;
            infectedEnv.FormulaTuning.RegionWinTieBaseProb = 0.2805;
            infectedEnv.FormulaTuning.RegionWinTieDecay = 0.2257;
            infectedEnv.FormulaTuning.RegionTieProbBase = 0.1099;
            infectedEnv.FormulaTuning.RegionTieProbDecay = 0.1065;
            infectedEnv.FormulaTuning.RegionDeficitProbBase = 0.2176;
            infectedEnv.FormulaTuning.RegionDeficitExponent = 1.5101;
            infectedEnv.FormulaTuning.RedZoneLocationHarvestMult = 1.3241;
            infectedEnv.FormulaTuning.OuterZoneLocationHarvestMult = 0.6596;
            infectedEnv.FormulaTuning.HarvestBaseOffset = 0.8532;
            infectedEnv.FormulaTuning.HarvestPerRoundSlope = 0.4305;
            infectedEnv.FormulaTuning.HarvestHorizonCap = 2.2875;
            infectedEnv.FormulaTuning.HarvestSlotScale = 0.4692;
            infectedEnv.FormulaTuning.ExploreFutureYieldScale = 0.6556;
            infectedEnv.FormulaTuning.UnrevealedRedExpectedUnits = 3.2279;
            infectedEnv.FormulaTuning.UnrevealedYellowExpectedUnits = 2.3790;
            infectedEnv.FormulaTuning.UnrevealedGreenExpectedUnits = 1.6063;
            infectedEnv.FormulaTuning.CityDestSelfWeight = 0.5668;
            infectedEnv.FormulaTuning.CityDestAdjWeight = 0.2084;
            infectedEnv.FormulaTuning.CityDestHorizonOffset = 0.6048;
            infectedEnv.FormulaTuning.CityDestHorizonSlope = 0.5221;
            infectedEnv.FormulaTuning.CityDestHorizonCap = 5.7945;
            infectedEnv.FormulaTuning.CityDepartureRetentionRatio = 0.1816;
            infectedEnv.FormulaTuning.RedApproachRampR1 = 0.8227;
            infectedEnv.FormulaTuning.RedApproachRampR2 = 0.1776;
            infectedEnv.FormulaTuning.RedApproachRampR3 = 1.4053;
            infectedEnv.FormulaTuning.RedEntryRampR4 = 0.9060;
            infectedEnv.FormulaTuning.RedEntryRampR5 = 1.2796;
            infectedEnv.FormulaTuning.RedEntryRampR6 = 0.6374;
            infectedEnv.FormulaTuning.RedEntryInnerUnrevealedRatio = 1.2851;
            infectedEnv.FormulaTuning.TwoHopSecondMoveDiscount = 1.0735;
            infectedEnv.FormulaTuning.RouteOwnCityTrafficWeight = 2.1728;
            infectedEnv.FormulaTuning.RouteOppCityTrafficWeight = 0.5565;
            infectedEnv.FormulaTuning.RouteHorizonOffset = 0.6317;
            infectedEnv.FormulaTuning.RouteHorizonSlope = 0.0513;
            infectedEnv.FormulaTuning.RouteHorizonCap = 3.6976;
            infectedEnv.FormulaTuning.SlotOwnCityFootPenalty = 3.9951;
            infectedEnv.FormulaTuning.SlotDuplicateOwnPenalty = 3.9714;
            infectedEnv.FormulaTuning.MoveOwnFromHarvestLossRatio = 0.6764;
            infectedEnv.FormulaTuning.MoveOppHarvestSwingScale = 0.2533;
            infectedEnv.FormulaTuning.ReplaceOwnSlotPenalty = 13.9694;
            infectedEnv.FormulaTuning.ReplaceOppHarvestBonusRatio = 0.2805;
            infectedEnv.FormulaTuning.ReplaceTempoFlatBonus = 4.0630;
            infectedEnv.FormulaTuning.RemoveOwnHarvestLossRatio = 0.7198;
            infectedEnv.FormulaTuning.RemoveOwnBasePenalty = 10.2450;
            infectedEnv.FormulaTuning.RemoveOwnDuplicatePenalty = 3.4428;
            infectedEnv.FormulaTuning.RemoveOppBaseBonus = 4.2071;
            infectedEnv.FormulaTuning.RemoveOppLocResourceScale = 0.1446;
            infectedEnv.FormulaTuning.RemoveOppRouteScale = 0.4881;
            infectedEnv.FormulaTuning.StyleGapBaseUnit = 7.2098;
            infectedEnv.FormulaTuning.StylePrimaryDirectionMult = 0.8731;
            infectedEnv.FormulaTuning.StyleScoreTiltBase = 0.4982;
            infectedEnv.FormulaTuning.StyleScoreTiltSlope = 0.1747;
            infectedEnv.FormulaTuning.StyleImmediateScoreMult = 5.8873;
            infectedEnv.FormulaTuning.StyleImmediateFlatBonus = 7.9361;
            infectedEnv.FormulaTuning.StyleMultiDeclareMult = 1.5519;
            infectedEnv.FormulaTuning.StyleReservedSlotImproveBonus = 2.4920;
            infectedEnv.FormulaTuning.StyleReservedSlotProtectPenalty = 1.4073;
            infectedEnv.FormulaTuning.PrimaryStyleActionBonus = 4.7929;
            infectedEnv.FormulaTuning.MainActionOpportunityBaseCost = 6.4261;
            infectedEnv.FormulaTuning.DelayedRemoveRentalBonusEarly = 2.7715;
            infectedEnv.FormulaTuning.DelayedRemoveRentalBonusLate = 2.4781;
            infectedEnv.FormulaTuning.RelationLambda = 3.3568;
            infectedEnv.FormulaTuning.RelationHalfScale = 25.9802;
            infectedEnv.FormulaTuning.RelationClampLimit = 11.8647;
            infectedEnv.FormulaTuning.SaleLiqWithOutletRate = 0.1833;
            infectedEnv.FormulaTuning.SaleLiqWithOutletCap = 13.1956;
            infectedEnv.FormulaTuning.SaleLiqNoOutletRate = 0.1077;
            infectedEnv.FormulaTuning.SaleLiqNoOutletCap = 6.2197;
            infectedEnv.FormulaTuning.ReservationBreachUnitPenalty = 6.6780;
            infectedEnv.FormulaTuning.SalePreviewSpreadScale = 0.3930;
            infectedEnv.FormulaTuning.SalePreviewRemainderUnitBonus = 1.5020;
            infectedEnv.FormulaTuning.ResourceDiscountUnitValue = 2.5757;
            infectedEnv.FormulaTuning.SharedCompanyInfluencePlaceRatio = 0.4326;
            infectedEnv.FormulaTuning.EnterpriseFutureTriggerSlope = 0.1686;
            infectedEnv.FormulaTuning.EnterpriseStep2Discount = 0.3937;
            infectedEnv.FormulaTuning.EnterpriseStep3Discount = 0.2536;
            infectedEnv.FormulaTuning.EnterpriseProgressionNeutralMult = 0.8450;
            infectedEnv.FormulaTuning.EnterpriseProgressionDeltaScale = 0.6221;
            infectedEnv.FormulaTuning.T1EnterpriseTrackScoreScale = 0.4860;
            infectedEnv.FormulaTuning.T1InitialLevel1Weight = 1.9001;
            infectedEnv.FormulaTuning.T1EarlyAcceleratorBonus = 7.3006;
            infectedEnv.FormulaTuning.T1BuildOrActionSpecialBonus = 3.0183;
            infectedEnv.FormulaTuning.T1ResourceEconomyBonus = 0.4105;
            infectedEnv.FormulaTuning.T1ScoreOutletBonus = 3.5606;
            infectedEnv.FormulaTuning.T1DefenseOrInfluenceBonus = 4.6422;
            infectedEnv.FormulaTuning.T1SharedPoolPreference = -3.7484;
            infectedEnv.FormulaTuning.T1MultiKeepComplementaryBonus = 4.6987;
            infectedEnv.FormulaTuning.DispatchReturnBasicCardBonus = 7.5974;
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

        public static readonly string[] OfficialEnterpriseIds =
        {
            "enterprise.blacksteel",
            "enterprise.fussen_bank",
            "enterprise.hyde_brothers",
            "enterprise.mama_johns",
            "enterprise.raythean",
            "enterprise.rhine_lab",
            "enterprise.rhodes_island",
            "enterprise.rim_billiton"
        };

        public static readonly string[] OfficialEnterpriseModeCityStyleIds =
        {
            "city_style_city_construction_frontier",
            "city_style_composite_power_system",
            "city_style_core_commercial_area",
            "city_style_efficient_mobile_management_system",
            "city_style_large_enterprise_park",
            "city_style_material_relay_station",
            "city_style_military_industrial_area",
            "city_style_mobilization_support_system",
            "city_style_pioneer_command_hub",
            "city_style_pioneer_outpost",
            "city_style_security_district",
            "city_style_source_stone_industrial_hub"
        };

        private static void PopulateDefaultEnterpriseAndStyleOverlays(RuleEnvironmentProfile env)
        {
            if (env == null) return;
            env.EnterpriseStrategyProfiles["default"] = new EnterpriseStrategyOverlay { EnterpriseId = "default" };
            foreach (string id in OfficialEnterpriseIds)
            {
                env.EnterpriseStrategyProfiles[id] = new EnterpriseStrategyOverlay { EnterpriseId = id };
            }
            // 为约翰老妈提供合理的经济出口初始先验（训练器可在宽边界内自由重塑或推翻）
            if (env.EnterpriseStrategyProfiles.TryGetValue("enterprise.mama_johns", out var mj))
            {
                mj.UpgradeFocusBias = 5.0;
                mj.SpecialPriorityMult = 1.25;
                mj.LateGoldCurveDelta = 0.65;
                mj.SaleAggressionMult = 1.65;
            }
            for (int i = 0; i < OfficialEnterpriseIds.Length; i++)
            {
                for (int j = i + 1; j < OfficialEnterpriseIds.Length; j++)
                {
                    string key = OfficialEnterpriseIds[i] + "|" + OfficialEnterpriseIds[j];
                    env.EnterprisePairSynergies[key] = 0.0;
                }
            }

            env.CityStyleStrategyProfiles["default"] = new CityStyleStrategyOverlay { CityStyleId = "default" };
            foreach (string sid in OfficialEnterpriseModeCityStyleIds)
            {
                env.CityStyleStrategyProfiles[sid] = new CityStyleStrategyOverlay { CityStyleId = sid };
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
            bool useCampOverlay = false,
            string primaryEnterpriseId = "",
            string secondaryEnterpriseId = "",
            string primaryCityStyleId = "")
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
                EntrepreneurProfiles = routeBaseProfile.EntrepreneurProfiles,
                ActiveEnterpriseProfiles = envProfile?.EnterpriseStrategyProfiles,
                ActiveEnterprisePairSynergies = envProfile?.EnterprisePairSynergies,
                ActiveCityStyleProfiles = envProfile?.CityStyleStrategyProfiles
            };

            // 2b. 叠加当前席位激活的企业与主攻城市样式动态策略偏移（DIY 自动回退 default 中性值）
            if (envProfile != null && envProfile.EnterpriseStrategyProfiles != null && envProfile.EnterpriseStrategyProfiles.Count > 0 &&
                (!string.IsNullOrEmpty(primaryEnterpriseId) || !string.IsNullOrEmpty(secondaryEnterpriseId)))
            {
                var ov1 = composed.ResolveEnterpriseOverlay(primaryEnterpriseId);
                var ov2 = !string.IsNullOrEmpty(secondaryEnterpriseId) && !string.Equals(secondaryEnterpriseId, primaryEnterpriseId, StringComparison.Ordinal)
                    ? composed.ResolveEnterpriseOverlay(secondaryEnterpriseId)
                    : null;
                if (ov1 != null || ov2 != null)
                {
                    double w1 = (ov1 != null && ov2 != null) ? 0.65 : (ov1 != null ? 1.0 : 0.0);
                    double w2 = (ov1 != null && ov2 != null) ? 0.35 : (ov2 != null ? 1.0 : 0.0);
                    var blended = new EnterpriseStrategyOverlay
                    {
                        EnterpriseId = !string.IsNullOrEmpty(primaryEnterpriseId) ? primaryEnterpriseId : secondaryEnterpriseId,
                        DraftPreferenceBias = (ov1?.DraftPreferenceBias ?? 0.0) * w1 + (ov2?.DraftPreferenceBias ?? 0.0) * w2,
                        UpgradeFocusBias = (ov1?.UpgradeFocusBias ?? 0.0) * w1 + (ov2?.UpgradeFocusBias ?? 0.0) * w2,
                        SpecialPriorityMult = (ov1?.SpecialPriorityMult ?? 1.0) * w1 + (ov2?.SpecialPriorityMult ?? 1.0) * w2,
                        LateGoldCurveDelta = (ov1?.LateGoldCurveDelta ?? 0.0) * w1 + (ov2?.LateGoldCurveDelta ?? 0.0) * w2,
                        BasicResourceCurveDelta = (ov1?.BasicResourceCurveDelta ?? 0.0) * w1 + (ov2?.BasicResourceCurveDelta ?? 0.0) * w2,
                        FacilityBuildDriveDelta = (ov1?.FacilityBuildDriveDelta ?? 0.0) * w1 + (ov2?.FacilityBuildDriveDelta ?? 0.0) * w2,
                        RouteRedZoneBiasDelta = (ov1?.RouteRedZoneBiasDelta ?? 0.0) * w1 + (ov2?.RouteRedZoneBiasDelta ?? 0.0) * w2,
                        SaleAggressionMult = (ov1?.SaleAggressionMult ?? 1.0) * w1 + (ov2?.SaleAggressionMult ?? 1.0) * w2
                    };
                    composed.ActiveSeatEnterpriseOverlay = blended;
                    composed.BuildFacilityBoardProgressBonus += blended.FacilityBuildDriveDelta;
                    tuning.RouteStanceRedZoneBias += blended.RouteRedZoneBiasDelta;

                    if (Math.Abs(blended.LateGoldCurveDelta) > 1e-6 && curves.TryGetValue(AssetValueKind.GoldVoucher, out var goldCurve))
                    {
                        // R4-R8 逐步注入后期金券用途修正（R4 取 50%，R5-R8 全额，下界钳制 >= -0.98 保证非负价格）
                        goldCurve[3] = Math.Max(-0.98, goldCurve[3] + blended.LateGoldCurveDelta * 0.50);
                        for (int rIdx = 4; rIdx < 8; rIdx++)
                        {
                            goldCurve[rIdx] = Math.Max(-0.98, goldCurve[rIdx] + blended.LateGoldCurveDelta);
                        }
                    }
                    if (Math.Abs(blended.BasicResourceCurveDelta) > 1e-6)
                    {
                        AssetValueKind[] basicKinds = { AssetValueKind.Originium, AssetValueKind.OriginiumShard, AssetValueKind.Iron };
                        foreach (var bk in basicKinds)
                        {
                            if (!curves.TryGetValue(bk, out var bCurve)) continue;
                            for (int rIdx = 0; rIdx < 6; rIdx++)
                            {
                                double fade = rIdx <= 3 ? 1.0 : (rIdx == 4 ? 0.70 : 0.40);
                                bCurve[rIdx] = Math.Max(-0.95, bCurve[rIdx] + blended.BasicResourceCurveDelta * fade);
                            }
                        }
                    }
                }
            }

            if (envProfile != null && envProfile.CityStyleStrategyProfiles != null && envProfile.CityStyleStrategyProfiles.Count > 0 &&
                !string.IsNullOrEmpty(primaryCityStyleId))
            {
                var stOv = composed.ResolveCityStyleOverlay(primaryCityStyleId);
                if (stOv != null)
                {
                    composed.ActiveSeatCityStyleOverlay = stOv.Clone();
                    composed.BuildFacilityBoardProgressBonus += stOv.BoardBuildTempoDelta;
                    composed.CityStyleGapScale = Math.Max(0.15, composed.CityStyleGapScale * Math.Max(0.25, 1.0 + stOv.BoardBuildTempoDelta * 0.03));
                    tuning.RouteStanceRedZoneBias += stOv.RouteRedZoneBiasDelta;
                }
            }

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
        public static ValueProfile CreateCampRouteProfile(string profileVersion = "yc.value_profile.camp.v7")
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
        public static ValueProfile CreateRedZoneRouteProfile(string profileVersion = "yc.value_profile.redzone.v7")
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
