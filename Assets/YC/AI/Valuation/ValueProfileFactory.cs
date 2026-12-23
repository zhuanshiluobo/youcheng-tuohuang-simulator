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
            // enterprise 已回填 2026-12-23 656 维 3Svs1W 15h 优胜包 gen051（144 局大样本盲测 42.36% 胜率 / +2.56 VP / quiz 32/32）；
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

            // enterprise 已回填 2026-12-23 656 维 3Svs1W 15h 共演化优胜包 gen051（144 局大样本盲测 0 报错：1W=38.38 vs 3x chal090=35.82，净胜 +2.56 VP，夺冠份额 42.36% [36.1%, 48.6%]，quiz 32/32）
            var enterpriseEnv = MakeEnv("enterprise");
            enterpriseEnv.RoundConversionCurves[AssetValueKind.GoldVoucher] = new[] { 0.6476, 0.2764, 0.6010, -0.3345, 0.2014, 0.0270, -0.6243, -0.9275 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.Originium] = new[] { 0.1425, 0.6834, -0.2305, 0.0421, -0.7556, -0.3658, -0.4832, 0.0469 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.OriginiumShard] = new[] { 1.0812, 0.3218, 0.7078, 0.1203, -0.1640, -0.0660, -0.7157, -0.3491 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.Iron] = new[] { -0.2489, -0.5048, -0.5376, 0.2727, -0.6087, 0.0213, -0.4480, -0.2403 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.PureOriginium] = new[] { 1.3814, 0.8840, 0.1604, 0.8366, 1.0358, 0.5351, -0.1555, 0.7220 };
            enterpriseEnv.EffectRoundCurves["influence.place"] = new[] { 0.0515, 0.0442, 0.3812, -0.0259, 0.3727, -0.0022, 0.6998, 0.4462 };
            enterpriseEnv.EffectRoundCurves["influence.remove"] = new[] { 0.4177, 0.1839, 0.7420, 0.2868, -0.3146, 0.0322, 0.9564, 0.5132 };
            enterpriseEnv.EffectRoundCurves["influence.replace"] = new[] { 0.0787, -0.1341, 0.3441, 0.5761, 0.8626, 0.3341, 0.2264, 0.2280 };
            enterpriseEnv.EffectRoundCurves["influence.move"] = new[] { 0.0156, 0.2443, 0.1201, 0.1784, -0.4518, 0.0005, 0.1722, 0.7125 };
            enterpriseEnv.EffectRoundCurves["influence.remove_own"] = new[] { 0.5881, -0.9580, -0.0778, 0.3797, -0.7584, -0.1712, -0.0712, -0.2652 };
            enterpriseEnv.EffectRoundCurves["card.remove_marker"] = new[] { -0.2147, -0.3884, 0.0372, 0.1066, 0.4259, 0.6736, -0.0967, -0.4675 };
            enterpriseEnv.EffectRoundCurves["card.discard_hand"] = new[] { 0.1629, -0.4201, -0.5136, 0.3738, -0.2758, -0.0187, 0.2436, -0.2555 };
            enterpriseEnv.EffectRoundCurves["action.main"] = new[] { 0.1200, -0.8262, -0.0386, 0.6127, 0.1438, -0.6543, 0.1625, 0.1168 };
            enterpriseEnv.EffectRoundCurves["character.cover"] = new[] { 0.2714, 0.3803, 0.0591, -0.2470, 0.0311, 0.1287, 0.8779, -0.0872 };
            enterpriseEnv.EffectRoundCurves["facility.build"] = new[] { -0.2363, 0.0203, 0.1021, -0.6032, -0.0157, 0.2022, -0.2564, -0.5283 };
            enterpriseEnv.EffectRoundCurves["city.move"] = new[] { -0.0561, -0.1484, -0.4553, 0.0955, 0.1083, -0.3577, 0.1941, -0.0252 };
            enterpriseEnv.EffectRoundCurves["location.harvest"] = new[] { 0.1311, 0.1153, -0.1999, 0.2634, 0.4056, 0.3607, -0.0191, 0.2516 };
            enterpriseEnv.EffectRoundCurves["event.green"] = new[] { 0.3668, -0.0089, -0.3186, -0.7963, -0.1175, 0.3891, -0.1178, -0.4153 };
            enterpriseEnv.EffectRoundCurves["event.yellow"] = new[] { 0.5918, 0.0083, -0.2337, 0.4221, 0.2650, -0.1973, 0.1036, -0.5151 };
            enterpriseEnv.EffectRoundCurves["event.red"] = new[] { -0.3029, 0.0750, -0.5013, 0.2275, -0.1740, 1.0836, -0.3074, 0.0921 };
            enterpriseEnv.EffectRoundCurves["enterprise.upgrade"] = new[] { 0.5001, 0.1129, 0.5365, 0.4664, -0.4292, 0.0715, 0.7841, 0.9979 };
            enterpriseEnv.EffectRoundCurves["enterprise.special"] = new[] { 0.3702, -0.1685, -0.0932, -0.5227, -0.4295, -0.5867, -0.3875, -0.2783 };
            enterpriseEnv.EffectRoundCurves["reward.contract"] = new[] { -0.9207, -0.5573, 0.4200, 0.1456, 0.0316, 0.0781, 0.0226, 0.2234 };
            enterpriseEnv.Ar1CharacterHoldThresholdScale = 1.2004;
            enterpriseEnv.RedZoneOverlay.ActionOpportunityCostScale = 1.2591;
            enterpriseEnv.RedZoneOverlay.RedZoneApproachPotential = 14.6588;
            enterpriseEnv.RedZoneOverlay.RedZoneEntryBonus = 12.4050;
            enterpriseEnv.RedZoneOverlay.CityMoveBaseBonus = 6.8487;
            enterpriseEnv.RedZoneOverlay.UnrevealedCityMoveEventScale = 1.4829;
            enterpriseEnv.RedZoneOverlay.HarvestSpatialScale = 0.6212;
            enterpriseEnv.RedZoneOverlay.RegionControlScale = 0.9865;
            enterpriseEnv.RedZoneOverlay.CityStyleGapScale = 0.5119;
            enterpriseEnv.RedZoneOverlay.BuildFacilityBoardProgressBonus = 6.9693;
            enterpriseEnv.RedZoneOverlay.SpecialActionScale = 0.8380;
            enterpriseEnv.CampOverlay.ActionOpportunityCostScale = 1.2406;
            enterpriseEnv.CampOverlay.RedZoneApproachPotential = 1.8940;
            enterpriseEnv.CampOverlay.RedZoneEntryBonus = 10.0536;
            enterpriseEnv.CampOverlay.CityMoveBaseBonus = 4.9712;
            enterpriseEnv.CampOverlay.UnrevealedCityMoveEventScale = 2.4781;
            enterpriseEnv.CampOverlay.HarvestSpatialScale = 0.1225;
            enterpriseEnv.CampOverlay.RegionControlScale = 1.1155;
            enterpriseEnv.CampOverlay.CityStyleGapScale = 0.9895;
            enterpriseEnv.CampOverlay.BuildFacilityBoardProgressBonus = 11.0475;
            enterpriseEnv.CampOverlay.SpecialActionScale = 1.5912;
            enterpriseEnv.StrategicTuning.RouteStanceRedZoneBias = -1.7566;
            enterpriseEnv.StrategicTuning.StyleCellPenalty = 3.7112;
            enterpriseEnv.StrategicTuning.WildcardStyleCellPenalty = 4.2000;
            enterpriseEnv.StrategicTuning.WildcardHighStyleBonus = 4.0000;
            enterpriseEnv.StrategicTuning.WildcardBuildBonusEarly = 9.0000;
            enterpriseEnv.StrategicTuning.WildcardBuildBonusLate = 5.0000;
            enterpriseEnv.StrategicTuning.WildcardRetireSlotBonus = 4.0000;
            enterpriseEnv.StrategicTuning.DispatchExpectedUsesScale = 1.0000;
            enterpriseEnv.StrategicTuning.ReservationWeightScale = 1.5740;
            enterpriseEnv.StrategicTuning.LiquidationPressureScale = 1.8533;
            enterpriseEnv.StrategicTuning.ScoreConversionScale = 0.9319;
            enterpriseEnv.StrategicTuning.EnterpriseCoopBonusScale = 1.8236;
            enterpriseEnv.StrategicTuning.RemoveOwnSynergyScale = 1.1230;
            enterpriseEnv.FormulaTuning.OpponentHarmWeight = 0.5581;
            enterpriseEnv.FormulaTuning.RegionEarlyWeight = 0.4949;
            enterpriseEnv.FormulaTuning.RegionAbandonDeficit = 1.6461;
            enterpriseEnv.FormulaTuning.RegionSafeLead = 2.4057;
            enterpriseEnv.FormulaTuning.RegionRoundExponent = 1.6469;
            enterpriseEnv.FormulaTuning.RegionLeadScaleBase = 0.6977;
            enterpriseEnv.FormulaTuning.RegionLeadScaleDecay = 0.2665;
            enterpriseEnv.FormulaTuning.RegionWinTieBaseProb = 0.2144;
            enterpriseEnv.FormulaTuning.RegionWinTieDecay = 0.1051;
            enterpriseEnv.FormulaTuning.RegionTieProbBase = 0.2536;
            enterpriseEnv.FormulaTuning.RegionTieProbDecay = 0.1340;
            enterpriseEnv.FormulaTuning.RegionDeficitProbBase = 0.2004;
            enterpriseEnv.FormulaTuning.RegionDeficitExponent = 1.4702;
            enterpriseEnv.FormulaTuning.RedZoneLocationHarvestMult = 1.2871;
            enterpriseEnv.FormulaTuning.OuterZoneLocationHarvestMult = 0.2857;
            enterpriseEnv.FormulaTuning.HarvestBaseOffset = 0.9766;
            enterpriseEnv.FormulaTuning.HarvestPerRoundSlope = 0.4811;
            enterpriseEnv.FormulaTuning.HarvestHorizonCap = 3.2946;
            enterpriseEnv.FormulaTuning.HarvestSlotScale = 0.3536;
            enterpriseEnv.FormulaTuning.ExploreFutureYieldScale = 0.6304;
            enterpriseEnv.FormulaTuning.UnrevealedRedExpectedUnits = 2.3583;
            enterpriseEnv.FormulaTuning.UnrevealedYellowExpectedUnits = 1.9655;
            enterpriseEnv.FormulaTuning.UnrevealedGreenExpectedUnits = 1.8723;
            enterpriseEnv.FormulaTuning.CityDestSelfWeight = 0.5050;
            enterpriseEnv.FormulaTuning.CityDestAdjWeight = 0.1599;
            enterpriseEnv.FormulaTuning.CityDestHorizonOffset = 1.2344;
            enterpriseEnv.FormulaTuning.CityDestHorizonSlope = 0.0535;
            enterpriseEnv.FormulaTuning.CityDestHorizonCap = 4.5840;
            enterpriseEnv.FormulaTuning.CityDepartureRetentionRatio = 0.1543;
            enterpriseEnv.FormulaTuning.RedApproachRampR1 = 0.6241;
            enterpriseEnv.FormulaTuning.RedApproachRampR2 = 0.8079;
            enterpriseEnv.FormulaTuning.RedApproachRampR3 = 0.6405;
            enterpriseEnv.FormulaTuning.RedEntryRampR4 = 0.7716;
            enterpriseEnv.FormulaTuning.RedEntryRampR5 = 0.7936;
            enterpriseEnv.FormulaTuning.RedEntryRampR6 = 0.3681;
            enterpriseEnv.FormulaTuning.RedEntryInnerUnrevealedRatio = 0.8229;
            enterpriseEnv.FormulaTuning.TwoHopSecondMoveDiscount = 0.5258;
            enterpriseEnv.FormulaTuning.RouteOwnCityTrafficWeight = 3.6174;
            enterpriseEnv.FormulaTuning.RouteOppCityTrafficWeight = 0.9390;
            enterpriseEnv.FormulaTuning.RouteHorizonOffset = 0.2962;
            enterpriseEnv.FormulaTuning.RouteHorizonSlope = 0.3716;
            enterpriseEnv.FormulaTuning.RouteHorizonCap = 2.1110;
            enterpriseEnv.FormulaTuning.SlotOwnCityFootPenalty = 5.9545;
            enterpriseEnv.FormulaTuning.SlotDuplicateOwnPenalty = 4.4984;
            enterpriseEnv.FormulaTuning.MoveOwnFromHarvestLossRatio = 0.6182;
            enterpriseEnv.FormulaTuning.MoveOppHarvestSwingScale = 0.2230;
            enterpriseEnv.FormulaTuning.ReplaceOwnSlotPenalty = 8.9945;
            enterpriseEnv.FormulaTuning.ReplaceOppHarvestBonusRatio = 0.3541;
            enterpriseEnv.FormulaTuning.ReplaceTempoFlatBonus = 2.4041;
            enterpriseEnv.FormulaTuning.RemoveOwnHarvestLossRatio = 0.8442;
            enterpriseEnv.FormulaTuning.RemoveOwnBasePenalty = 8.8210;
            enterpriseEnv.FormulaTuning.RemoveOwnDuplicatePenalty = 5.0050;
            enterpriseEnv.FormulaTuning.RemoveOppBaseBonus = 0.9179;
            enterpriseEnv.FormulaTuning.RemoveOppLocResourceScale = 0.2100;
            enterpriseEnv.FormulaTuning.RemoveOppRouteScale = 0.7193;
            enterpriseEnv.FormulaTuning.StyleGapBaseUnit = 5.4617;
            enterpriseEnv.FormulaTuning.StylePrimaryDirectionMult = 0.9975;
            enterpriseEnv.FormulaTuning.StyleScoreTiltBase = 0.4904;
            enterpriseEnv.FormulaTuning.StyleScoreTiltSlope = 0.0000;
            enterpriseEnv.FormulaTuning.StyleImmediateScoreMult = 6.9058;
            enterpriseEnv.FormulaTuning.StyleImmediateFlatBonus = 8.9263;
            enterpriseEnv.FormulaTuning.StyleMultiDeclareMult = 1.2737;
            enterpriseEnv.FormulaTuning.StyleReservedSlotImproveBonus = 3.4883;
            enterpriseEnv.FormulaTuning.StyleReservedSlotProtectPenalty = 5.5102;
            enterpriseEnv.FormulaTuning.PrimaryStyleActionBonus = 11.7689;
            enterpriseEnv.FormulaTuning.MainActionOpportunityBaseCost = 4.8194;
            enterpriseEnv.FormulaTuning.LostActionValueMultiplier = 0.9597;
            enterpriseEnv.FormulaTuning.DelayedRemoveRentalBonusEarly = 2.9519;
            enterpriseEnv.FormulaTuning.DelayedRemoveRentalBonusLate = 4.1198;
            enterpriseEnv.FormulaTuning.RelationLambda = 4.5078;
            enterpriseEnv.FormulaTuning.RelationHalfScale = 25.5308;
            enterpriseEnv.FormulaTuning.RelationClampLimit = 13.3715;
            enterpriseEnv.FormulaTuning.SaleLiqWithOutletRate = 0.5051;
            enterpriseEnv.FormulaTuning.SaleLiqWithOutletCap = 10.0351;
            enterpriseEnv.FormulaTuning.SaleLiqNoOutletRate = 0.1864;
            enterpriseEnv.FormulaTuning.SaleLiqNoOutletCap = 4.0666;
            enterpriseEnv.FormulaTuning.ReservationBreachUnitPenalty = 5.0370;
            enterpriseEnv.FormulaTuning.SalePreviewSpreadScale = 0.4906;
            enterpriseEnv.FormulaTuning.SalePreviewRemainderUnitBonus = 1.5476;
            enterpriseEnv.FormulaTuning.ResourceDiscountUnitValue = 3.2458;
            enterpriseEnv.FormulaTuning.SharedCompanyInfluencePlaceRatio = 0.4832;
            enterpriseEnv.FormulaTuning.EnterpriseFutureTriggerSlope = 0.2584;
            enterpriseEnv.FormulaTuning.EnterpriseStep2Discount = 0.5109;
            enterpriseEnv.FormulaTuning.EnterpriseStep3Discount = 0.1387;
            enterpriseEnv.FormulaTuning.EnterpriseProgressionNeutralMult = 1.0565;
            enterpriseEnv.FormulaTuning.EnterpriseProgressionDeltaScale = 0.4126;
            enterpriseEnv.FormulaTuning.T1EnterpriseTrackScoreScale = 0.3225;
            enterpriseEnv.FormulaTuning.T1InitialLevel1Weight = 0.9884;
            enterpriseEnv.FormulaTuning.T1EarlyAcceleratorBonus = 5.3136;
            enterpriseEnv.FormulaTuning.T1BuildOrActionSpecialBonus = 6.3557;
            enterpriseEnv.FormulaTuning.T1ResourceEconomyBonus = 4.4583;
            enterpriseEnv.FormulaTuning.T1ScoreOutletBonus = 4.3469;
            enterpriseEnv.FormulaTuning.T1DefenseOrInfluenceBonus = 2.6391;
            enterpriseEnv.FormulaTuning.T1SharedPoolPreference = 3.8546;
            enterpriseEnv.FormulaTuning.T1MultiKeepComplementaryBonus = 6.3134;
            enterpriseEnv.FormulaTuning.DispatchReturnBasicCardBonus = 8.0000;
            enterpriseEnv.FormulaTuning.FacilityDirectVpSlotBonus = 7.8998;
            enterpriseEnv.FormulaTuning.ZeroVpSlotScarcityPenalty = 8.1830;
            enterpriseEnv.FormulaTuning.ExcessGoldBuildLiquidationScale = 0.4731;
            enterpriseEnv.FormulaTuning.GoldToScoreOutletCostRatio = 0.6082;
            enterpriseEnv.FormulaTuning.EnterpriseEmptyLv1LookaheadBoost = 5.4839;
            enterpriseEnv.FormulaTuning.EnterpriseUpgradeBudgetScale = 0.8973;
            enterpriseEnv.FormulaTuning.EnterpriseOppSpilloverRate = 0.1738;
            enterpriseEnv.FormulaTuning.EnterpriseEarlySpecialOrderWeight = 0.1957;
            enterpriseEnv.FormulaTuning.EnterpriseExtraDispatchScale = 1.2196;
            enterpriseEnv.FormulaTuning.LocationTargetHarvestScale = 0.5099;
            enterpriseEnv.FormulaTuning.LocationTargetRegionScale = 0.5930;
            enterpriseEnv.FormulaTuning.LocationFallbackHarvestScale = 0.7204;
            enterpriseEnv.FormulaTuning.DuplicateCubeHarvestRetention = 0.1842;
            enterpriseEnv.FormulaTuning.RemoveOwnCityFootSynergyRatio = 0.2597;
            enterpriseEnv.FormulaTuning.RemoveOppCityFootScale = 0.5719;
            enterpriseEnv.FormulaTuning.RemoveOppDuplicateAnchorScale = 0.1896;
            enterpriseEnv.FormulaTuning.ExploreRedPathMinApproach = 0.6214;
            enterpriseEnv.FormulaTuning.ExploreRedPathEarlyHarvestCredit = 0.4646;
            enterpriseEnv.FormulaTuning.ExploreRedPathMinLostShare = 0.4215;
            enterpriseEnv.FormulaTuning.ExploreRedPathBlockProb1Threat = 0.4524;
            enterpriseEnv.FormulaTuning.ExploreRedPathBlockProb1Safe = 0.3643;
            enterpriseEnv.FormulaTuning.ExploreRedPathBlockProbMultiThreat = 0.1280;
            enterpriseEnv.FormulaTuning.ExploreRedPathBlockProbMultiSafe = 0.0658;
            enterpriseEnv.FormulaTuning.ExploreRedPathFarHopDecay = 0.8609;
            enterpriseEnv.FormulaTuning.RegionDeficitProbDecay = 0.1245;
            enterpriseEnv.FormulaTuning.RouteBaseTrafficWeight = 1.4607;
            enterpriseEnv.FormulaTuning.StrongholdHorizonCap = 3.4160;
            enterpriseEnv.FormulaTuning.StrongholdHorizonOffset = 0.5847;
            enterpriseEnv.FormulaTuning.StrongholdHorizonSlope = 0.8634;
            enterpriseEnv.FormulaTuning.StrongholdHighMineThreshold = 0.6867;
            enterpriseEnv.FormulaTuning.StrongholdEmptyMult = 0.7174;
            enterpriseEnv.FormulaTuning.StrongholdFullSlotBonus = 0.3207;
            enterpriseEnv.FormulaTuning.StrongholdOwnCubeMult = 0.2438;
            enterpriseEnv.FormulaTuning.StrongholdRichnessOffset = 0.5563;
            enterpriseEnv.FormulaTuning.StrongholdRichnessCap = 1.4605;
            enterpriseEnv.FormulaTuning.StrongholdOppDenialBase = 0.4621;
            enterpriseEnv.FormulaTuning.StrongholdOppDenialHarmSlope = 0.5691;
            enterpriseEnv.FormulaTuning.StrongholdOppExtraSlope = 0.9264;
            enterpriseEnv.FormulaTuning.StrongholdHoldLossResCap = 2.3074;
            enterpriseEnv.FormulaTuning.StrongholdHoldHorizonOffset = 0.6552;
            enterpriseEnv.FormulaTuning.StrongholdHoldHorizonCap = 4.0304;
            enterpriseEnv.FormulaTuning.StrongholdHoldThreatAdjMult = 1.2239;
            enterpriseEnv.FormulaTuning.StrongholdHoldThreatBaseMult = 1.2376;
            enterpriseEnv.FormulaTuning.MinePullMinThreshold = 0.6718;
            enterpriseEnv.FormulaTuning.MinePullHop1Weight = 0.5316;
            enterpriseEnv.FormulaTuning.MinePullHop2Weight = 0.1159;
            enterpriseEnv.FormulaTuning.UnboundMultiInfluenceDiscount = 0.8643;
            enterpriseEnv.FormulaTuning.UnboundPlace2ndDiscount = 0.8914;
            enterpriseEnv.FormulaTuning.UnboundPlace3rdDiscount = 0.8291;
            enterpriseEnv.FormulaTuning.StyleScoreTiltCap = 1.4532;
            enterpriseEnv.FormulaTuning.StylePrimaryFitDropPenalty = 3.9495;
            enterpriseEnv.FormulaTuning.StyleAdjReserveSynergyBonus = 1.0799;
            enterpriseEnv.FormulaTuning.StyleAdjReserveMismatchPenalty = 2.0656;
            enterpriseEnv.FormulaTuning.StyleExclBuildCostRatio = 0.5145;
            enterpriseEnv.FormulaTuning.ActiveStyleGoalMarginalScale = 0.1649;
            enterpriseEnv.FormulaTuning.ActiveStyleGoalCap = 9.7796;
            enterpriseEnv.FormulaTuning.StylePlanEngineUseRate = 0.5947;
            enterpriseEnv.FormulaTuning.StylePlanEngineUseCap = 2.8470;
            enterpriseEnv.FormulaTuning.StylePlanRepeatDiscount = 0.4843;
            enterpriseEnv.FormulaTuning.StylePlanRedeclareDiscount = 0.1279;
            enterpriseEnv.FormulaTuning.StylePlanMissedL2Discount = 0.3110;
            enterpriseEnv.FormulaTuning.StyleDeclareEngineRate = 0.3958;
            enterpriseEnv.FormulaTuning.StyleDeclareEngineCap = 9.7693;
            enterpriseEnv.FormulaTuning.StyleDeclareBeforeOverlayBonus = 5.7584;
            enterpriseEnv.FormulaTuning.WildcardMissingCellRatio = 0.4500;
            enterpriseEnv.FormulaTuning.RouteStanceUnrevRedWeight = 1.6461;
            enterpriseEnv.FormulaTuning.RouteStanceRivalCityPenalty = 3.0583;
            enterpriseEnv.FormulaTuning.RouteStanceRivalInfWeight = 1.1419;
            enterpriseEnv.FormulaTuning.RouteStanceSelfInRedBonus = 6.1234;
            enterpriseEnv.FormulaTuning.RouteStanceCrowdedRedCampBonus = 5.5948;
            enterpriseEnv.FormulaTuning.RouteStanceHighShardBonus = 7.0978;
            enterpriseEnv.FormulaTuning.RouteStanceMidShardBonus = 2.7414;
            enterpriseEnv.FormulaTuning.RouteStanceRichBoardCampBonus = 3.5509;
            enterpriseEnv.FormulaTuning.RouteStanceFullBoardRedBonus = 4.2809;
            enterpriseEnv.FormulaTuning.RouteStanceStyleCloseCampBonus = 3.8868;
            enterpriseEnv.FormulaTuning.RouteStanceCompositeRedBonus = 6.0277;
            enterpriseEnv.FormulaTuning.RouteStanceSmoothCampBonus = 6.0526;
            enterpriseEnv.FormulaTuning.RouteStancePoorCampPenalty = 3.5302;
            enterpriseEnv.FormulaTuning.RouteStanceSwitchHysteresis = 1.7332;
            enterpriseEnv.FormulaTuning.TempoCompositeRedApproachBoost = 4.8290;
            enterpriseEnv.FormulaTuning.TempoOutpostDispatchBonus = 3.0892;
            enterpriseEnv.FormulaTuning.RolePrefEarlyEcoBonus = 2.1257;
            enterpriseEnv.FormulaTuning.RolePrefLateGoldFinisherBonus = 2.6199;
            enterpriseEnv.FormulaTuning.Ar1HoldBaseEarly = 6.6688;
            enterpriseEnv.FormulaTuning.Ar1HoldBaseLate = 5.3826;
            enterpriseEnv.FormulaTuning.Ar1HoldNoEntSpecBonus = 9.4180;
            enterpriseEnv.FormulaTuning.Ar1HoldHighEntSpecBonus = 5.7613;
            enterpriseEnv.FormulaTuning.Ar1HoldAnyEntSpecBonus = 4.7657;
            enterpriseEnv.FormulaTuning.Ar1HoldConsumptionWaitBonus = 5.6492;
            enterpriseEnv.FormulaTuning.DefaultGoldReserveTarget = 22.5597;
            enterpriseEnv.FormulaTuning.EnterpriseOutletGoldReserveBase = 28.6731;
            enterpriseEnv.FormulaTuning.LiquidationOutletPressureBoost = 0.2820;
            enterpriseEnv.FormulaTuning.LiquidationNoOutletMult = 0.8929;
            enterpriseEnv.FormulaTuning.LiquidationPressureCap = 1.7642;
            enterpriseEnv.FormulaTuning.ScoreConversionBaseBoost = 2.9090;
            enterpriseEnv.FormulaTuning.ScoreConversionPressureSlope = 5.5546;
            enterpriseEnv.FormulaTuning.ScoreConversionRichOutletBonus = 3.5199;
            enterpriseEnv.FormulaTuning.OverflowActionFloor = 5.6092;
            enterpriseEnv.FormulaTuning.OverflowMarginalValueCap = 23.9766;
            enterpriseEnv.FormulaTuning.OpponentTiedRegionWeight = 0.2199;
            enterpriseEnv.FormulaTuning.EarlyShardScarcityUnitPremium = 1.1952;
            enterpriseEnv.FormulaTuning.InventoryOverflowDecayRate = 0.3585;
            enterpriseEnv.FormulaTuning.EndgameStepWeightR8OneActInOutlet = 0.2399;
            enterpriseEnv.FormulaTuning.EndgameStepWeightR8OneActExcess = 0.8289;
            enterpriseEnv.FormulaTuning.EndgameStepWeightR8TwoActInOutlet = 0.0762;
            enterpriseEnv.FormulaTuning.EndgameStepWeightR8TwoActExcess = 0.5043;
            enterpriseEnv.FormulaTuning.EndgameStepWeightR7Excess = 0.3515;
            enterpriseEnv.FormulaTuning.RemoveOwnObserverBaseRatio = 0.6656;
            enterpriseEnv.FormulaTuning.RemoveOwnObserverOddPairRatio = 0.6784;
            enterpriseEnv.FormulaTuning.RemoveOwnObserverR8EmptyRatio = 0.2634;
            enterpriseEnv.FormulaTuning.RemoveOwnObserverCleanupNetRatio = 0.6437;
            enterpriseEnv.FormulaTuning.RemoveOwnAbilityObserverRatio = 0.4551;
            enterpriseEnv.FormulaTuning.NextLevelEnterpriseOutletDiscount = 0.6888;
            enterpriseEnv.FormulaTuning.EnterpriseOutletActionCostRatio = 0.1200;
            enterpriseEnv.FormulaTuning.CityStyleOutletActionCostRatio = 0.3027;
            enterpriseEnv.FormulaTuning.GoldFinisherReserveFloorRatio = 0.8521;
            enterpriseEnv.FormulaTuning.StrategicBasicReserveFloorMult = 1.1237;
            enterpriseEnv.FormulaTuning.NearFacilityDeficitBoost = 1.1331;
            enterpriseEnv.FormulaTuning.NearFacilityDeficitBoostWithSub = 0.5251;
            enterpriseEnv.FormulaTuning.GoldSaturationCapScale = 0.7580;
            enterpriseEnv.FormulaTuning.BasicSaturationCapScale = 0.9351;
            enterpriseEnv.FormulaTuning.FuelOutletFloorPassThroughRatio = 0.8122;
            enterpriseEnv.FormulaTuning.FuelOutletFixedPartPremium = 1.2239;
            enterpriseEnv.FormulaTuning.FuelOutletGoldFloorCapMult = 2.4586;
            enterpriseEnv.FormulaTuning.FuelOutletBasicFloorCapMult = 2.1702;
            enterpriseEnv.FormulaTuning.EnterpriseSpecialAnchorRoundDiscount = 0.0399;
            enterpriseEnv.FormulaTuning.EnterpriseDepartmentMaxBlendWeight = 0.4215;
            enterpriseEnv.FormulaTuning.EnterpriseSpecialLevelBonus = 0.4784;
            enterpriseEnv.FormulaTuning.EnterpriseOfficeSpecialOverflowRatio = 0.4328;
            enterpriseEnv.FormulaTuning.EnterpriseFutureTriggersCap = 1.6091;
            enterpriseEnv.FormulaTuning.EnterpriseHighUpperPayoffThreshold = 16.0668;
            enterpriseEnv.FormulaTuning.EnterpriseMilestoneValueCap = 43.7882;
            enterpriseEnv.FormulaTuning.EnterpriseDelayedTriggerStepDecay = 0.2512;
            enterpriseEnv.FormulaTuning.EnterpriseOfficeExtraTriggerBonus = 0.2346;
            enterpriseEnv.FormulaTuning.EnterpriseSpecialComplementRatio = 0.3750;
            enterpriseEnv.FormulaTuning.EnterpriseStep4RelativeRatio = 0.6423;
            enterpriseEnv.FormulaTuning.EnterpriseStep5RelativeRatio = 0.5558;
            enterpriseEnv.FormulaTuning.EnterpriseUnreachableStepDiscount = 0.1480;
            enterpriseEnv.FormulaTuning.EnterpriseUpgradeFocusLateDecay = 0.5948;
            enterpriseEnv.FormulaTuning.EnterpriseSameTrackSpecialSatDecay = 0.6656;
            enterpriseEnv.FormulaTuning.EnterpriseDpStep2Base = 0.7974;
            enterpriseEnv.FormulaTuning.EnterpriseDpStep3Base = 0.6383;
            enterpriseEnv.FormulaTuning.EnterpriseDpStep4PlusBase = 0.7487;
            enterpriseEnv.FormulaTuning.EnterpriseEarlyOrderStep1Cap = 10.7716;
            enterpriseEnv.FormulaTuning.EnterpriseEmptyLv1OrderScale = 0.1663;
            enterpriseEnv.FormulaTuning.EnterpriseProgressionDeltaStepCap = 38.6331;
            enterpriseEnv.FormulaTuning.EnterpriseSharedPoolBaseBonus = 5.9596;
            enterpriseEnv.FormulaTuning.EnterpriseSharedPoolSoloPenalty = 4.0788;
            enterpriseEnv.FormulaTuning.EnterpriseFocusPairSynergyWeight = 0.3613;
            enterpriseEnv.FormulaTuning.EnterpriseUnlockedLevelTrackCredit = 7.8774;
            enterpriseEnv.FormulaTuning.T1EnterpriseSpecialLevelBonus = 2.1297;
            enterpriseEnv.FormulaTuning.T1MultiKeepExtraRoleSlope = 0.1977;
            enterpriseEnv.FormulaTuning.EnterpriseUpgradePrimaryFocusBonus = 1.9716;
            enterpriseEnv.FormulaTuning.EnterpriseUpgradeSecondaryFocusBonus = 0.6630;
            enterpriseEnv.FormulaTuning.EnterpriseAccelLv1UnlockBonus = 7.6340;
            enterpriseEnv.FormulaTuning.EnterpriseAccelLv2UnlockBonus = 4.9350;
            enterpriseEnv.FormulaTuning.RhineDeptRank2Discount = 0.8030;
            enterpriseEnv.FormulaTuning.RhineDeptRank3Discount = 0.3559;
            enterpriseEnv.FormulaTuning.EnterpriseUpgradeAllPlayersPenalty = 1.4717;
            enterpriseEnv.FormulaTuning.SwitchDepartmentValue = 3.6966;
            enterpriseEnv.FormulaTuning.PinnedPlacementStrandedRatio = 0.4055;
            enterpriseEnv.FormulaTuning.LostActionValueCap = 29.8367;
            enterpriseEnv.FormulaTuning.OpponentBenefitPenaltyRatio = 0.4679;
            enterpriseEnv.FormulaTuning.CityMoveRedExhaustedFactor = 0.0815;
            enterpriseEnv.FormulaTuning.CityMoveNoTargetFactor = 0.0609;
            enterpriseEnv.FormulaTuning.CityMoveAllRevealedFactor = 0.3295;
            enterpriseEnv.FormulaTuning.CityMoveWaiveCostBonus = 2.3964;
            enterpriseEnv.FormulaTuning.ExploreFlatMechanismValue = 8.3569;
            enterpriseEnv.FormulaTuning.CharacterDoubleUseGrantValue = 13.4124;
            enterpriseEnv.FormulaTuning.CityStyleLostChargePenalty = 6.9016;
            enterpriseEnv.FormulaTuning.CharacterCardToHandValue = 7.5049;
            enterpriseEnv.FormulaTuning.CarrierSupplyStarvationPenalty = 14.1374;
            enterpriseEnv.FormulaTuning.CubeCarrierDrainUnitPenalty = 3.7049;
            enterpriseEnv.FormulaTuning.SalePreviewIronRemWeight = 0.9830;
            enterpriseEnv.FormulaTuning.SalePreviewLateCap = 18.2447;
            enterpriseEnv.FormulaTuning.SalePreviewEarlyRemRatio = 0.6030;
            enterpriseEnv.FormulaTuning.BuildSpecDirectVpSlotScale = 0.1477;
            enterpriseEnv.FormulaTuning.BuildSpecEntryEffectEstimate = 8.8726;
            enterpriseEnv.FormulaTuning.BuildSpecDeckSearchBonus = 5.6486;
            enterpriseEnv.FormulaTuning.PersistentCharacterRoundSlope = 0.0790;
            enterpriseEnv.FormulaTuning.CharacterSecondaryModeWeight = 0.2087;
            enterpriseEnv.FormulaTuning.CharacterDoubleUseConsumeCost = 4.2515;
            enterpriseEnv.FormulaTuning.SameTurnUnlockHurdle = 15.0034;
            enterpriseEnv.FormulaTuning.SameTurnUnlockGainDiscount = 0.6785;
            enterpriseEnv.FormulaTuning.NegativeVpFacilityPenalty = 9.6780;
            enterpriseEnv.FormulaTuning.BuildScoreConvPrimaryMult = 0.4970;
            enterpriseEnv.FormulaTuning.BuildScoreConvSecondaryMult = 0.5036;
            enterpriseEnv.FormulaTuning.ExcessGoldRatioR6 = 0.4457;
            enterpriseEnv.FormulaTuning.ExcessGoldRatioR7 = 0.6531;
            enterpriseEnv.FormulaTuning.ExcessGoldRatioR8 = 0.9770;
            enterpriseEnv.FormulaTuning.ExcessGoldZeroVpDiscount = 0.1812;
            enterpriseEnv.FormulaTuning.OverlayDeclarableSlotPenalty = 14.1238;
            enterpriseEnv.FormulaTuning.OverlayReservedSlotPenalty = 2.9835;
            enterpriseEnv.FormulaTuning.Finite2UseSavePenalty = 2.6940;
            enterpriseEnv.FormulaTuning.Finite1UseSavePenalty = 7.9949;
            enterpriseEnv.FormulaTuning.MultiStyleSpecial2xBonus = 3.8651;
            enterpriseEnv.FormulaTuning.MultiStyleSpecial3xBonus = 3.8252;
            enterpriseEnv.FormulaTuning.SaleDeadGoldMult = 1.2998;
            enterpriseEnv.FormulaTuning.SupplyRetireOwnedUniqueBase = 14.0000;
            enterpriseEnv.FormulaTuning.SupplyRetireWeakZeroVpBonus = 8.0000;
            enterpriseEnv.FormulaTuning.WildcardPanelRetireBonus = 6.0000;
            enterpriseEnv.FormulaTuning.EntrepreneurMajoritySprintBonus = 4.5000;
            enterpriseEnv.FormulaTuning.EntrepreneurR8ProtectInfPenalty = 5.0000;
            enterpriseEnv.FormulaTuning.EntrepreneurPreservePrestigePenalty = 4.5000;
            enterpriseEnv.FormulaTuning.EntrepreneurHoldPrestigePenalty = 22.0000;
            enterpriseEnv.FormulaTuning.EntrepreneurGangRecycleBonus = 14.0000;
            enterpriseEnv.FormulaTuning.EntrepreneurGangReplaceRefundUnit = 9.5000;
            enterpriseEnv.FormulaTuning.EntrepreneurFaceRemoveObserverBonus = 11.0000;
            enterpriseEnv.FormulaTuning.EntrepreneurFaceScoringModBonus = 10.0000;
            enterpriseEnv.FormulaTuning.EntrepreneurFaceFreeCollectBonus = 10.0000;
            enterpriseEnv.FormulaTuning.EntrepreneurFaceCityDestBonus = 8.0000;
            enterpriseEnv.FormulaTuning.EntrepreneurBlueprintStackBonus = 19.5000;
            enterpriseEnv.FormulaTuning.EntrepreneurStorageRemoveOwnBonus = 4.5000;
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
            env.EnterpriseStrategyProfiles["enterprise.blacksteel"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.blacksteel", DraftPreferenceBias = -3.3409, UpgradeFocusBias = 2.2343, SpecialPriorityMult = 1.0566, LateGoldCurveDelta = 0.1956, BasicResourceCurveDelta = 0.3752, FacilityBuildDriveDelta = -6.1298, RouteRedZoneBiasDelta = -0.4673, SaleAggressionMult = 0.6879 };
            env.EnterpriseStrategyProfiles["enterprise.fussen_bank"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.fussen_bank", DraftPreferenceBias = 4.8831, UpgradeFocusBias = 4.3065, SpecialPriorityMult = 1.0875, LateGoldCurveDelta = 0.2990, BasicResourceCurveDelta = 0.2512, FacilityBuildDriveDelta = -0.7134, RouteRedZoneBiasDelta = -1.0798, SaleAggressionMult = 1.8696 };
            env.EnterpriseStrategyProfiles["enterprise.hyde_brothers"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.hyde_brothers", DraftPreferenceBias = -10.7795, UpgradeFocusBias = -2.3310, SpecialPriorityMult = 1.4860, LateGoldCurveDelta = -0.6172, BasicResourceCurveDelta = 0.2039, FacilityBuildDriveDelta = -3.6753, RouteRedZoneBiasDelta = -2.9421, SaleAggressionMult = 1.4305 };
            env.EnterpriseStrategyProfiles["enterprise.mama_johns"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.mama_johns", DraftPreferenceBias = 4.2785, UpgradeFocusBias = 2.5132, SpecialPriorityMult = 1.1107, LateGoldCurveDelta = 1.0572, BasicResourceCurveDelta = 0.0397, FacilityBuildDriveDelta = -4.9309, RouteRedZoneBiasDelta = -3.3917, SaleAggressionMult = 2.0596 };
            env.EnterpriseStrategyProfiles["enterprise.raythean"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.raythean", DraftPreferenceBias = -0.5642, UpgradeFocusBias = -1.5811, SpecialPriorityMult = 1.4154, LateGoldCurveDelta = 0.3358, BasicResourceCurveDelta = -0.0480, FacilityBuildDriveDelta = -4.5050, RouteRedZoneBiasDelta = -0.7069, SaleAggressionMult = 1.2113 };
            env.EnterpriseStrategyProfiles["enterprise.rhine_lab"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.rhine_lab", DraftPreferenceBias = 2.1990, UpgradeFocusBias = -3.6296, SpecialPriorityMult = 1.0156, LateGoldCurveDelta = 0.5857, BasicResourceCurveDelta = 0.2394, FacilityBuildDriveDelta = 0.1930, RouteRedZoneBiasDelta = 1.9482, SaleAggressionMult = 0.7743 };
            env.EnterpriseStrategyProfiles["enterprise.rhodes_island"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.rhodes_island", DraftPreferenceBias = 1.7369, UpgradeFocusBias = -2.3384, SpecialPriorityMult = 0.3187, LateGoldCurveDelta = -0.2468, BasicResourceCurveDelta = -0.5905, FacilityBuildDriveDelta = 0.3044, RouteRedZoneBiasDelta = 2.2731, SaleAggressionMult = 1.1299 };
            env.EnterpriseStrategyProfiles["enterprise.rim_billiton"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.rim_billiton", DraftPreferenceBias = -5.2173, UpgradeFocusBias = -0.3521, SpecialPriorityMult = 0.3290, LateGoldCurveDelta = -0.3310, BasicResourceCurveDelta = -0.3597, FacilityBuildDriveDelta = -5.9065, RouteRedZoneBiasDelta = -5.6864, SaleAggressionMult = 1.0399 };
            env.EnterprisePairSynergies["enterprise.blacksteel|enterprise.fussen_bank"] = 1.5242;
            env.EnterprisePairSynergies["enterprise.blacksteel|enterprise.hyde_brothers"] = 4.2025;
            env.EnterprisePairSynergies["enterprise.blacksteel|enterprise.mama_johns"] = 0.0745;
            env.EnterprisePairSynergies["enterprise.blacksteel|enterprise.raythean"] = -5.0423;
            env.EnterprisePairSynergies["enterprise.blacksteel|enterprise.rhine_lab"] = 7.1196;
            env.EnterprisePairSynergies["enterprise.blacksteel|enterprise.rhodes_island"] = -4.7152;
            env.EnterprisePairSynergies["enterprise.blacksteel|enterprise.rim_billiton"] = 2.8565;
            env.EnterprisePairSynergies["enterprise.fussen_bank|enterprise.hyde_brothers"] = -2.5104;
            env.EnterprisePairSynergies["enterprise.fussen_bank|enterprise.mama_johns"] = -2.9652;
            env.EnterprisePairSynergies["enterprise.fussen_bank|enterprise.raythean"] = 3.4495;
            env.EnterprisePairSynergies["enterprise.fussen_bank|enterprise.rhine_lab"] = -1.8237;
            env.EnterprisePairSynergies["enterprise.fussen_bank|enterprise.rhodes_island"] = 1.9734;
            env.EnterprisePairSynergies["enterprise.fussen_bank|enterprise.rim_billiton"] = -1.7908;
            env.EnterprisePairSynergies["enterprise.hyde_brothers|enterprise.mama_johns"] = -5.1743;
            env.EnterprisePairSynergies["enterprise.hyde_brothers|enterprise.raythean"] = 5.3517;
            env.EnterprisePairSynergies["enterprise.hyde_brothers|enterprise.rhine_lab"] = 6.8924;
            env.EnterprisePairSynergies["enterprise.hyde_brothers|enterprise.rhodes_island"] = -1.8010;
            env.EnterprisePairSynergies["enterprise.hyde_brothers|enterprise.rim_billiton"] = 3.1138;
            env.EnterprisePairSynergies["enterprise.mama_johns|enterprise.raythean"] = -2.0634;
            env.EnterprisePairSynergies["enterprise.mama_johns|enterprise.rhine_lab"] = 6.6880;
            env.EnterprisePairSynergies["enterprise.mama_johns|enterprise.rhodes_island"] = -2.0415;
            env.EnterprisePairSynergies["enterprise.mama_johns|enterprise.rim_billiton"] = 3.7415;
            env.EnterprisePairSynergies["enterprise.raythean|enterprise.rhine_lab"] = -4.5487;
            env.EnterprisePairSynergies["enterprise.raythean|enterprise.rhodes_island"] = 0.2503;
            env.EnterprisePairSynergies["enterprise.raythean|enterprise.rim_billiton"] = -1.6865;
            env.EnterprisePairSynergies["enterprise.rhine_lab|enterprise.rhodes_island"] = -5.2025;
            env.EnterprisePairSynergies["enterprise.rhine_lab|enterprise.rim_billiton"] = -3.1953;
            env.EnterprisePairSynergies["enterprise.rhodes_island|enterprise.rim_billiton"] = 0.0007;

            env.CityStyleStrategyProfiles["default"] = new CityStyleStrategyOverlay { CityStyleId = "default" };
            env.CityStyleStrategyProfiles["city_style_city_construction_frontier"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_city_construction_frontier", TargetPlanPriorityBias = 0.9412, DeclarationUrgencyMult = 0.6105, SpecialActionPriorityMult = 0.4899, BoardBuildTempoDelta = 11.0396, RouteRedZoneBiasDelta = -2.5645 };
            env.CityStyleStrategyProfiles["city_style_composite_power_system"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_composite_power_system", TargetPlanPriorityBias = -6.7573, DeclarationUrgencyMult = 1.4443, SpecialActionPriorityMult = 0.8653, BoardBuildTempoDelta = -0.8420, RouteRedZoneBiasDelta = 11.8224 };
            env.CityStyleStrategyProfiles["city_style_core_commercial_area"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_core_commercial_area", TargetPlanPriorityBias = -6.6631, DeclarationUrgencyMult = 2.0071, SpecialActionPriorityMult = 1.0295, BoardBuildTempoDelta = -5.4002, RouteRedZoneBiasDelta = -5.1392 };
            env.CityStyleStrategyProfiles["city_style_efficient_mobile_management_system"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_efficient_mobile_management_system", TargetPlanPriorityBias = 5.0014, DeclarationUrgencyMult = 1.2247, SpecialActionPriorityMult = 0.5733, BoardBuildTempoDelta = -4.0637, RouteRedZoneBiasDelta = 1.3949 };
            env.CityStyleStrategyProfiles["city_style_large_enterprise_park"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_large_enterprise_park", TargetPlanPriorityBias = 4.5309, DeclarationUrgencyMult = 0.7089, SpecialActionPriorityMult = 0.9991, BoardBuildTempoDelta = -1.2272, RouteRedZoneBiasDelta = 5.5983 };
            env.CityStyleStrategyProfiles["city_style_material_relay_station"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_material_relay_station", TargetPlanPriorityBias = -5.9366, DeclarationUrgencyMult = 0.7941, SpecialActionPriorityMult = 1.8542, BoardBuildTempoDelta = 11.8339, RouteRedZoneBiasDelta = -1.3613 };
            env.CityStyleStrategyProfiles["city_style_military_industrial_area"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_military_industrial_area", TargetPlanPriorityBias = -1.6750, DeclarationUrgencyMult = 1.3262, SpecialActionPriorityMult = 1.2718, BoardBuildTempoDelta = 0.8473, RouteRedZoneBiasDelta = -4.3524 };
            env.CityStyleStrategyProfiles["city_style_mobilization_support_system"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_mobilization_support_system", TargetPlanPriorityBias = -6.4697, DeclarationUrgencyMult = 0.9758, SpecialActionPriorityMult = 0.8004, BoardBuildTempoDelta = -5.9946, RouteRedZoneBiasDelta = -2.9253 };
            env.CityStyleStrategyProfiles["city_style_pioneer_command_hub"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_pioneer_command_hub", TargetPlanPriorityBias = 4.2826, DeclarationUrgencyMult = 0.7809, SpecialActionPriorityMult = 0.7512, BoardBuildTempoDelta = -5.9819, RouteRedZoneBiasDelta = -4.4688 };
            env.CityStyleStrategyProfiles["city_style_pioneer_outpost"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_pioneer_outpost", TargetPlanPriorityBias = 4.8024, DeclarationUrgencyMult = 0.5650, SpecialActionPriorityMult = 0.8233, BoardBuildTempoDelta = 0.3993, RouteRedZoneBiasDelta = -1.9585 };
            env.CityStyleStrategyProfiles["city_style_security_district"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_security_district", TargetPlanPriorityBias = -6.2410, DeclarationUrgencyMult = 1.1365, SpecialActionPriorityMult = 1.0259, BoardBuildTempoDelta = -1.9156, RouteRedZoneBiasDelta = -7.4871 };
            env.CityStyleStrategyProfiles["city_style_source_stone_industrial_hub"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_source_stone_industrial_hub", TargetPlanPriorityBias = -1.5382, DeclarationUrgencyMult = 0.4618, SpecialActionPriorityMult = 1.4676, BoardBuildTempoDelta = 0.6895, RouteRedZoneBiasDelta = 1.4477 };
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
