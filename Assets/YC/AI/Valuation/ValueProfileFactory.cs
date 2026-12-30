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

        public const string EnterpriseBalancedVersion = "yc.value_profile.ent_1229_a_ema";
        public const string EnterpriseAggressiveVersion = "yc.value_profile.ent_1229_hof_g036";
        public const string EnterpriseFarmingVersion = "yc.value_profile.ent_1226_a_ema";

        private static RuleEnvironmentProfile CreateBlankEnterpriseEnvironment(ValueProfile profile)
        {
            var curves = new Dictionary<AssetValueKind, double[]>();
            foreach (var kv in profile.RoundConversionCurves)
                curves[kv.Key] = (double[])kv.Value.Clone();
            var effCurves = new Dictionary<string, double[]>(StringComparer.Ordinal);
            foreach (var kv in profile.EffectRoundCurves)
                effCurves[kv.Key] = (double[])kv.Value.Clone();
            return new RuleEnvironmentProfile
            {
                EnvironmentKey = "enterprise",
                RoundConversionCurves = curves,
                EffectRoundCurves = effCurves,
                Ar1CharacterHoldThresholdScale = profile.Ar1CharacterHoldThresholdScale,
                RedZoneOverlay = new RouteOverlaySpec(),
                CampOverlay = new RouteOverlaySpec(),
                StrategicTuning = new StrategicTuningParams(),
                FormulaTuning = new TacticalFormulaParams()
            };
        }

        public static void ApplyEnterpriseBalancedPreset(ValueProfile profile)
        {
            if (profile == null) throw new ArgumentNullException(nameof(profile));
            var env = CreateBlankEnterpriseEnvironment(profile);
            PopulateEnterpriseBalanced1229Aema(env);
            profile.EnvironmentProfiles["enterprise"] = env;
            profile.ProfileVersion = EnterpriseBalancedVersion;
            ValidateProfile(profile);
        }

        public static void ApplyEnterpriseAggressivePreset(ValueProfile profile)
        {
            if (profile == null) throw new ArgumentNullException(nameof(profile));
            var env = CreateBlankEnterpriseEnvironment(profile);
            PopulateEnterpriseAggressive1229HofG036(env);
            profile.EnvironmentProfiles["enterprise"] = env;
            profile.ProfileVersion = EnterpriseAggressiveVersion;
            ValidateProfile(profile);
        }

        public static void ApplyEnterpriseFarmingPreset(ValueProfile profile)
        {
            if (profile == null) throw new ArgumentNullException(nameof(profile));
            var env = CreateBlankEnterpriseEnvironment(profile);
            PopulateEnterpriseFarming1226Aema(env);
            profile.EnvironmentProfiles["enterprise"] = env;
            profile.ProfileVersion = EnterpriseFarmingVersion;
            ValidateProfile(profile);
        }

        /// <summary>12-29 14h MCL-ES S1 #1 A_ema (均衡稳健：APR +3.66, 0%崩盘, 直面上代2v2 75%胜率)</summary>
        private static void PopulateEnterpriseBalanced1229Aema(RuleEnvironmentProfile enterpriseEnv)
        {
            if (enterpriseEnv == null) return;
            enterpriseEnv.RoundConversionCurves[AssetValueKind.GoldVoucher] = new[] { 0.3346, 0.7460, 0.2450, -0.5803, 0.0592, 0.0297, -0.9499, -0.9500 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.Originium] = new[] { 0.1175, 0.3985, -0.7046, -0.3427, -0.9486, -0.5123, -0.4283, -0.2616 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.OriginiumShard] = new[] { 1.0750, 0.3357, 0.5099, 0.3647, -0.2907, 0.2546, -0.9439, -0.9498 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.Iron] = new[] { -0.2595, -0.3513, -0.1487, 0.4131, -0.9500, 0.0570, -0.3188, -0.3201 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.PureOriginium] = new[] { 1.5317, 0.8738, -0.0706, 1.0107, 1.3559, 0.8770, 0.6599, 0.8762 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.Score] = new[] { 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000 };
            enterpriseEnv.EffectRoundCurves["action.main"] = new[] { 0.1055, -0.8835, -0.0136, 0.4672, -0.0999, -0.9992, -0.0890, 0.3834 };
            enterpriseEnv.EffectRoundCurves["card.discard_hand"] = new[] { 0.3681, -0.4574, -0.7552, -0.1848, -0.0746, 0.0182, -0.0919, 0.4287 };
            enterpriseEnv.EffectRoundCurves["card.remove_marker"] = new[] { -0.1404, 0.1649, 0.5093, -0.0107, 0.1972, 1.0869, -0.3127, -0.9988 };
            enterpriseEnv.EffectRoundCurves["character.cover"] = new[] { 0.3086, 1.0005, 0.1181, -0.4124, -0.1121, -0.1651, 1.2198, -0.2188 };
            enterpriseEnv.EffectRoundCurves["city.move"] = new[] { 0.4467, -0.0697, -0.5805, -0.5025, -0.0706, -0.4046, 0.4205, -0.4223 };
            enterpriseEnv.EffectRoundCurves["enterprise.special"] = new[] { 0.0539, -0.6251, -0.2174, -0.5501, -0.0876, -0.7351, -0.0260, -0.1718 };
            enterpriseEnv.EffectRoundCurves["enterprise.upgrade"] = new[] { 0.3861, 0.4121, 0.5308, 0.6841, 0.1575, 0.3272, 0.3072, 0.9855 };
            enterpriseEnv.EffectRoundCurves["event.green"] = new[] { 0.5378, -0.5430, 0.2112, -1.0000, -0.1544, 0.4830, -0.0032, -0.4227 };
            enterpriseEnv.EffectRoundCurves["event.red"] = new[] { -0.5443, 0.1059, -0.4636, 0.5065, -0.1941, 1.0962, -0.4579, 0.3161 };
            enterpriseEnv.EffectRoundCurves["event.yellow"] = new[] { 0.5796, -0.0031, -0.3268, 1.0226, 0.4058, -0.5125, -0.0827, -0.6314 };
            enterpriseEnv.EffectRoundCurves["facility.build"] = new[] { -0.5331, -0.1854, -0.1824, -0.9993, 0.2538, 0.3175, -0.3478, -0.6145 };
            enterpriseEnv.EffectRoundCurves["influence.move"] = new[] { 0.1215, -0.1844, -0.2517, 0.2961, -0.5851, -0.2760, 0.4032, 0.5540 };
            enterpriseEnv.EffectRoundCurves["influence.place"] = new[] { -0.1229, 0.5944, -0.0988, -0.0703, -0.0071, 0.0893, 0.6238, 0.2022 };
            enterpriseEnv.EffectRoundCurves["influence.remove"] = new[] { 0.0161, 0.0796, 0.5422, 0.1840, -0.7021, -0.5241, 0.9592, 0.0598 };
            enterpriseEnv.EffectRoundCurves["influence.remove_own"] = new[] { 0.6735, -1.0000, 0.0181, 0.1849, -0.5288, -0.3300, -0.5609, -0.2612 };
            enterpriseEnv.EffectRoundCurves["influence.replace"] = new[] { 0.0345, 0.0412, 0.1745, 0.7258, 0.9372, 0.0986, -0.1240, 0.6431 };
            enterpriseEnv.EffectRoundCurves["location.harvest"] = new[] { -0.3993, 0.0077, 0.0995, 0.3021, 0.2058, 0.2068, -0.0908, 0.3826 };
            enterpriseEnv.EffectRoundCurves["reward.contract"] = new[] { -1.0000, -0.7681, 0.6462, -0.4122, 0.2880, 0.2407, 0.2935, 0.5438 };
            enterpriseEnv.Ar1CharacterHoldThresholdScale = 1.3105;
            enterpriseEnv.RedZoneOverlay.ActionOpportunityCostScale = 1.1781;
            enterpriseEnv.RedZoneOverlay.RedZoneApproachPotential = 11.3349;
            enterpriseEnv.RedZoneOverlay.RedZoneEntryBonus = 17.4914;
            enterpriseEnv.RedZoneOverlay.CityMoveBaseBonus = 8.2330;
            enterpriseEnv.RedZoneOverlay.UnrevealedCityMoveEventScale = 1.6451;
            enterpriseEnv.RedZoneOverlay.HarvestSpatialScale = 0.2482;
            enterpriseEnv.RedZoneOverlay.RegionControlScale = 1.3501;
            enterpriseEnv.RedZoneOverlay.CityStyleGapScale = 0.5422;
            enterpriseEnv.RedZoneOverlay.BuildFacilityBoardProgressBonus = 6.4062;
            enterpriseEnv.RedZoneOverlay.SpecialActionScale = 0.8621;
            enterpriseEnv.CampOverlay.ActionOpportunityCostScale = 1.8777;
            enterpriseEnv.CampOverlay.RedZoneApproachPotential = 3.9734;
            enterpriseEnv.CampOverlay.RedZoneEntryBonus = 5.3896;
            enterpriseEnv.CampOverlay.CityMoveBaseBonus = 0.8958;
            enterpriseEnv.CampOverlay.UnrevealedCityMoveEventScale = 2.4655;
            enterpriseEnv.CampOverlay.HarvestSpatialScale = 0.8289;
            enterpriseEnv.CampOverlay.RegionControlScale = 1.4255;
            enterpriseEnv.CampOverlay.CityStyleGapScale = 1.4956;
            enterpriseEnv.CampOverlay.BuildFacilityBoardProgressBonus = 6.3932;
            enterpriseEnv.CampOverlay.SpecialActionScale = 1.5227;
            enterpriseEnv.StrategicTuning.RouteStanceRedZoneBias = -0.7166;
            enterpriseEnv.StrategicTuning.StyleCellPenalty = 5.9493;
            enterpriseEnv.StrategicTuning.WildcardStyleCellPenalty = 4.2000;
            enterpriseEnv.StrategicTuning.WildcardHighStyleBonus = 4.0000;
            enterpriseEnv.StrategicTuning.WildcardBuildBonusEarly = 9.0000;
            enterpriseEnv.StrategicTuning.WildcardBuildBonusLate = 5.0000;
            enterpriseEnv.StrategicTuning.WildcardRetireSlotBonus = 4.0000;
            enterpriseEnv.StrategicTuning.DispatchExpectedUsesScale = 1.0000;
            enterpriseEnv.StrategicTuning.ReservationWeightScale = 2.1484;
            enterpriseEnv.StrategicTuning.LiquidationPressureScale = 1.1874;
            enterpriseEnv.StrategicTuning.ScoreConversionScale = 0.7266;
            enterpriseEnv.StrategicTuning.EnterpriseCoopBonusScale = 1.9890;
            enterpriseEnv.StrategicTuning.RemoveOwnSynergyScale = 1.2189;
            enterpriseEnv.FormulaTuning.OpponentHarmWeight = 0.6296;
            enterpriseEnv.FormulaTuning.RegionEarlyWeight = 0.6029;
            enterpriseEnv.FormulaTuning.RegionAbandonDeficit = 2.3026;
            enterpriseEnv.FormulaTuning.RegionSafeLead = 2.7125;
            enterpriseEnv.FormulaTuning.RegionRoundExponent = 1.2504;
            enterpriseEnv.FormulaTuning.RegionLeadScaleBase = 0.7158;
            enterpriseEnv.FormulaTuning.RegionLeadScaleDecay = 0.2416;
            enterpriseEnv.FormulaTuning.RegionWinTieBaseProb = 0.1755;
            enterpriseEnv.FormulaTuning.RegionWinTieDecay = 0.0796;
            enterpriseEnv.FormulaTuning.RegionTieProbBase = 0.2342;
            enterpriseEnv.FormulaTuning.RegionTieProbDecay = 0.1314;
            enterpriseEnv.FormulaTuning.RegionDeficitProbBase = 0.1417;
            enterpriseEnv.FormulaTuning.RegionDeficitExponent = 1.6633;
            enterpriseEnv.FormulaTuning.RedZoneLocationHarvestMult = 1.1399;
            enterpriseEnv.FormulaTuning.OuterZoneLocationHarvestMult = 0.1259;
            enterpriseEnv.FormulaTuning.HarvestBaseOffset = 0.9683;
            enterpriseEnv.FormulaTuning.HarvestPerRoundSlope = 0.4812;
            enterpriseEnv.FormulaTuning.HarvestHorizonCap = 3.8670;
            enterpriseEnv.FormulaTuning.HarvestSlotScale = 0.2765;
            enterpriseEnv.FormulaTuning.ExploreFutureYieldScale = 0.5224;
            enterpriseEnv.FormulaTuning.UnrevealedRedExpectedUnits = 2.0731;
            enterpriseEnv.FormulaTuning.UnrevealedYellowExpectedUnits = 1.4605;
            enterpriseEnv.FormulaTuning.UnrevealedGreenExpectedUnits = 1.8840;
            enterpriseEnv.FormulaTuning.CityDestSelfWeight = 0.7943;
            enterpriseEnv.FormulaTuning.CityDestAdjWeight = 0.2150;
            enterpriseEnv.FormulaTuning.CityDestHorizonOffset = 1.2620;
            enterpriseEnv.FormulaTuning.CityDestHorizonSlope = 0.0506;
            enterpriseEnv.FormulaTuning.CityDestHorizonCap = 4.5662;
            enterpriseEnv.FormulaTuning.CityDepartureRetentionRatio = 0.2141;
            enterpriseEnv.FormulaTuning.RedApproachRampR1 = 0.4450;
            enterpriseEnv.FormulaTuning.RedApproachRampR2 = 0.7368;
            enterpriseEnv.FormulaTuning.RedApproachRampR3 = 0.7223;
            enterpriseEnv.FormulaTuning.RedEntryRampR4 = 0.0901;
            enterpriseEnv.FormulaTuning.RedEntryRampR5 = 1.0176;
            enterpriseEnv.FormulaTuning.RedEntryRampR6 = 0.7609;
            enterpriseEnv.FormulaTuning.RedEntryInnerUnrevealedRatio = 0.7349;
            enterpriseEnv.FormulaTuning.TwoHopSecondMoveDiscount = 0.5903;
            enterpriseEnv.FormulaTuning.RouteOwnCityTrafficWeight = 2.4783;
            enterpriseEnv.FormulaTuning.RouteOppCityTrafficWeight = 0.8410;
            enterpriseEnv.FormulaTuning.RouteHorizonOffset = 0.2665;
            enterpriseEnv.FormulaTuning.RouteHorizonSlope = 0.4336;
            enterpriseEnv.FormulaTuning.RouteHorizonCap = 1.4474;
            enterpriseEnv.FormulaTuning.SlotOwnCityFootPenalty = 4.8409;
            enterpriseEnv.FormulaTuning.SlotDuplicateOwnPenalty = 4.2269;
            enterpriseEnv.FormulaTuning.MoveOwnFromHarvestLossRatio = 0.4302;
            enterpriseEnv.FormulaTuning.MoveOppHarvestSwingScale = 0.2310;
            enterpriseEnv.FormulaTuning.ReplaceOwnSlotPenalty = 5.0789;
            enterpriseEnv.FormulaTuning.ReplaceOppHarvestBonusRatio = 0.2265;
            enterpriseEnv.FormulaTuning.ReplaceTempoFlatBonus = 2.2933;
            enterpriseEnv.FormulaTuning.RemoveOwnHarvestLossRatio = 0.9849;
            enterpriseEnv.FormulaTuning.RemoveOwnBasePenalty = 12.3564;
            enterpriseEnv.FormulaTuning.RemoveOwnDuplicatePenalty = 4.0554;
            enterpriseEnv.FormulaTuning.RemoveOppBaseBonus = 0.4481;
            enterpriseEnv.FormulaTuning.RemoveOppLocResourceScale = 0.1582;
            enterpriseEnv.FormulaTuning.RemoveOppRouteScale = 0.6151;
            enterpriseEnv.FormulaTuning.StyleGapBaseUnit = 7.9790;
            enterpriseEnv.FormulaTuning.StylePrimaryDirectionMult = 1.0612;
            enterpriseEnv.FormulaTuning.StyleScoreTiltBase = 0.6225;
            enterpriseEnv.FormulaTuning.StyleScoreTiltSlope = 0.0000;
            enterpriseEnv.FormulaTuning.StyleImmediateScoreMult = 6.3396;
            enterpriseEnv.FormulaTuning.StyleImmediateFlatBonus = 8.3326;
            enterpriseEnv.FormulaTuning.StyleMultiDeclareMult = 1.0629;
            enterpriseEnv.FormulaTuning.StyleReservedSlotImproveBonus = 2.6620;
            enterpriseEnv.FormulaTuning.StyleReservedSlotProtectPenalty = 6.4019;
            enterpriseEnv.FormulaTuning.PrimaryStyleActionBonus = 14.0101;
            enterpriseEnv.FormulaTuning.MainActionOpportunityBaseCost = 4.9611;
            enterpriseEnv.FormulaTuning.LostActionValueMultiplier = 1.0083;
            enterpriseEnv.FormulaTuning.DelayedRemoveRentalBonusEarly = 1.7237;
            enterpriseEnv.FormulaTuning.DelayedRemoveRentalBonusLate = 4.9388;
            enterpriseEnv.FormulaTuning.RelationLambda = 4.0668;
            enterpriseEnv.FormulaTuning.RelationHalfScale = 30.5531;
            enterpriseEnv.FormulaTuning.RelationClampLimit = 15.9117;
            enterpriseEnv.FormulaTuning.SaleLiqWithOutletRate = 0.4899;
            enterpriseEnv.FormulaTuning.SaleLiqWithOutletCap = 13.5934;
            enterpriseEnv.FormulaTuning.SaleLiqNoOutletRate = 0.2589;
            enterpriseEnv.FormulaTuning.SaleLiqNoOutletCap = 7.4954;
            enterpriseEnv.FormulaTuning.ReservationBreachUnitPenalty = 4.3793;
            enterpriseEnv.FormulaTuning.SalePreviewSpreadScale = 0.3548;
            enterpriseEnv.FormulaTuning.SalePreviewRemainderUnitBonus = 0.6188;
            enterpriseEnv.FormulaTuning.ResourceDiscountUnitValue = 2.8440;
            enterpriseEnv.FormulaTuning.SharedCompanyInfluencePlaceRatio = 0.7356;
            enterpriseEnv.FormulaTuning.EnterpriseFutureTriggerSlope = 0.1262;
            enterpriseEnv.FormulaTuning.EnterpriseStep2Discount = 0.6203;
            enterpriseEnv.FormulaTuning.EnterpriseStep3Discount = 0.2430;
            enterpriseEnv.FormulaTuning.EnterpriseProgressionNeutralMult = 0.9500;
            enterpriseEnv.FormulaTuning.EnterpriseProgressionDeltaScale = 0.2693;
            enterpriseEnv.FormulaTuning.T1EnterpriseTrackScoreScale = 0.5126;
            enterpriseEnv.FormulaTuning.T1InitialLevel1Weight = 1.2625;
            enterpriseEnv.FormulaTuning.T1EarlyAcceleratorBonus = 4.9535;
            enterpriseEnv.FormulaTuning.T1BuildOrActionSpecialBonus = 6.2496;
            enterpriseEnv.FormulaTuning.T1ResourceEconomyBonus = 6.7576;
            enterpriseEnv.FormulaTuning.T1ScoreOutletBonus = 1.1483;
            enterpriseEnv.FormulaTuning.T1DefenseOrInfluenceBonus = 2.0625;
            enterpriseEnv.FormulaTuning.T1SharedPoolPreference = 1.8776;
            enterpriseEnv.FormulaTuning.T1MultiKeepComplementaryBonus = 5.7282;
            enterpriseEnv.FormulaTuning.DispatchReturnBasicCardBonus = 8.0000;
            enterpriseEnv.FormulaTuning.FacilityDirectVpSlotBonus = 7.8429;
            enterpriseEnv.FormulaTuning.ZeroVpSlotScarcityPenalty = 8.5355;
            enterpriseEnv.FormulaTuning.ExcessGoldBuildLiquidationScale = 0.8669;
            enterpriseEnv.FormulaTuning.GoldToScoreOutletCostRatio = 0.5729;
            enterpriseEnv.FormulaTuning.EnterpriseEmptyLv1LookaheadBoost = 5.3702;
            enterpriseEnv.FormulaTuning.EnterpriseUpgradeBudgetScale = 1.0656;
            enterpriseEnv.FormulaTuning.EnterpriseOppSpilloverRate = 0.1633;
            enterpriseEnv.FormulaTuning.EnterpriseEarlySpecialOrderWeight = 0.2081;
            enterpriseEnv.FormulaTuning.EnterpriseExtraDispatchScale = 1.0460;
            enterpriseEnv.FormulaTuning.LocationTargetHarvestScale = 0.4444;
            enterpriseEnv.FormulaTuning.LocationTargetRegionScale = 0.5806;
            enterpriseEnv.FormulaTuning.LocationFallbackHarvestScale = 0.8336;
            enterpriseEnv.FormulaTuning.DuplicateCubeHarvestRetention = 0.1420;
            enterpriseEnv.FormulaTuning.RemoveOwnCityFootSynergyRatio = 0.0796;
            enterpriseEnv.FormulaTuning.RemoveOppCityFootScale = 0.4905;
            enterpriseEnv.FormulaTuning.RemoveOppDuplicateAnchorScale = 0.3037;
            enterpriseEnv.FormulaTuning.ExploreRedPathMinApproach = 0.5815;
            enterpriseEnv.FormulaTuning.ExploreRedPathEarlyHarvestCredit = 0.5580;
            enterpriseEnv.FormulaTuning.ExploreRedPathMinLostShare = 0.3985;
            enterpriseEnv.FormulaTuning.ExploreRedPathBlockProb1Threat = 0.0658;
            enterpriseEnv.FormulaTuning.ExploreRedPathBlockProb1Safe = 0.4929;
            enterpriseEnv.FormulaTuning.ExploreRedPathBlockProbMultiThreat = 0.2016;
            enterpriseEnv.FormulaTuning.ExploreRedPathBlockProbMultiSafe = 0.0000;
            enterpriseEnv.FormulaTuning.ExploreRedPathFarHopDecay = 0.9702;
            enterpriseEnv.FormulaTuning.RegionDeficitProbDecay = 0.1220;
            enterpriseEnv.FormulaTuning.RouteBaseTrafficWeight = 1.4238;
            enterpriseEnv.FormulaTuning.StrongholdHorizonCap = 3.7003;
            enterpriseEnv.FormulaTuning.StrongholdHorizonOffset = 1.0709;
            enterpriseEnv.FormulaTuning.StrongholdHorizonSlope = 0.8875;
            enterpriseEnv.FormulaTuning.StrongholdHighMineThreshold = 0.7974;
            enterpriseEnv.FormulaTuning.StrongholdEmptyMult = 0.8489;
            enterpriseEnv.FormulaTuning.StrongholdFullSlotBonus = 0.2860;
            enterpriseEnv.FormulaTuning.StrongholdOwnCubeMult = 0.1096;
            enterpriseEnv.FormulaTuning.StrongholdRichnessOffset = 0.5559;
            enterpriseEnv.FormulaTuning.StrongholdRichnessCap = 1.4977;
            enterpriseEnv.FormulaTuning.StrongholdOppDenialBase = 0.6250;
            enterpriseEnv.FormulaTuning.StrongholdOppDenialHarmSlope = 0.6455;
            enterpriseEnv.FormulaTuning.StrongholdOppExtraSlope = 0.5611;
            enterpriseEnv.FormulaTuning.StrongholdOppDenialLowMineScale = 0.4032;
            enterpriseEnv.FormulaTuning.StrongholdOppDenialTollWeight = 0.9059;
            enterpriseEnv.FormulaTuning.StrongholdOppDenialTollFloor = 0.1913;
            enterpriseEnv.FormulaTuning.RedApproachRetreatPenaltyRatio = 1.2208;
            enterpriseEnv.FormulaTuning.RedGatewayLeaveBasePenalty = 0.7173;
            enterpriseEnv.FormulaTuning.RedGatewayLeaveFirstOrderBonus = 0.7935;
            enterpriseEnv.FormulaTuning.StrongholdHoldLossResCap = 2.3792;
            enterpriseEnv.FormulaTuning.StrongholdHoldHorizonOffset = 0.6000;
            enterpriseEnv.FormulaTuning.StrongholdHoldHorizonCap = 5.2904;
            enterpriseEnv.FormulaTuning.StrongholdHoldThreatAdjMult = 1.2237;
            enterpriseEnv.FormulaTuning.StrongholdHoldThreatBaseMult = 0.8508;
            enterpriseEnv.FormulaTuning.MinePullMinThreshold = 0.9626;
            enterpriseEnv.FormulaTuning.MinePullHop1Weight = 0.5012;
            enterpriseEnv.FormulaTuning.MinePullHop2Weight = 0.0001;
            enterpriseEnv.FormulaTuning.UnboundMultiInfluenceDiscount = 0.9033;
            enterpriseEnv.FormulaTuning.UnboundPlace2ndDiscount = 0.9025;
            enterpriseEnv.FormulaTuning.UnboundPlace3rdDiscount = 0.7266;
            enterpriseEnv.FormulaTuning.StyleScoreTiltCap = 1.3689;
            enterpriseEnv.FormulaTuning.StylePrimaryFitDropPenalty = 7.0893;
            enterpriseEnv.FormulaTuning.StyleAdjReserveSynergyBonus = 0.0217;
            enterpriseEnv.FormulaTuning.StyleAdjReserveMismatchPenalty = 2.1059;
            enterpriseEnv.FormulaTuning.StyleExclBuildCostRatio = 0.6006;
            enterpriseEnv.FormulaTuning.ActiveStyleGoalMarginalScale = 0.2548;
            enterpriseEnv.FormulaTuning.ActiveStyleGoalCap = 10.6762;
            enterpriseEnv.FormulaTuning.StylePlanEngineUseRate = 0.6769;
            enterpriseEnv.FormulaTuning.StylePlanEngineUseCap = 2.6687;
            enterpriseEnv.FormulaTuning.StylePlanRepeatDiscount = 0.3892;
            enterpriseEnv.FormulaTuning.StylePlanRedeclareDiscount = 0.1686;
            enterpriseEnv.FormulaTuning.StylePlanMissedL2Discount = 0.3147;
            enterpriseEnv.FormulaTuning.StyleDeclareEngineRate = 0.4903;
            enterpriseEnv.FormulaTuning.StyleDeclareEngineCap = 12.7419;
            enterpriseEnv.FormulaTuning.StyleDeclareBeforeOverlayBonus = 7.6827;
            enterpriseEnv.FormulaTuning.WildcardMissingCellRatio = 0.4500;
            enterpriseEnv.FormulaTuning.RouteStanceUnrevRedWeight = 2.0312;
            enterpriseEnv.FormulaTuning.RouteStanceRivalCityPenalty = 2.9386;
            enterpriseEnv.FormulaTuning.RouteStanceRivalInfWeight = 1.2566;
            enterpriseEnv.FormulaTuning.RouteStanceSelfInRedBonus = 4.2211;
            enterpriseEnv.FormulaTuning.RouteStanceCrowdedRedCampBonus = 6.2978;
            enterpriseEnv.FormulaTuning.RouteStanceHighShardBonus = 7.2735;
            enterpriseEnv.FormulaTuning.RouteStanceMidShardBonus = 4.0829;
            enterpriseEnv.FormulaTuning.RouteStanceRichBoardCampBonus = 3.2655;
            enterpriseEnv.FormulaTuning.RouteStanceFullBoardRedBonus = 4.2337;
            enterpriseEnv.FormulaTuning.RouteStanceStyleCloseCampBonus = 1.8212;
            enterpriseEnv.FormulaTuning.RouteStanceCompositeRedBonus = 5.3952;
            enterpriseEnv.FormulaTuning.RouteStanceSmoothCampBonus = 7.3844;
            enterpriseEnv.FormulaTuning.RouteStancePoorCampPenalty = 3.9465;
            enterpriseEnv.FormulaTuning.RouteStanceSwitchHysteresis = 1.9293;
            enterpriseEnv.FormulaTuning.TempoCompositeRedApproachBoost = 5.3770;
            enterpriseEnv.FormulaTuning.TempoOutpostDispatchBonus = 3.5150;
            enterpriseEnv.FormulaTuning.RolePrefEarlyEcoBonus = 2.2835;
            enterpriseEnv.FormulaTuning.RolePrefLateGoldFinisherBonus = 5.6471;
            enterpriseEnv.FormulaTuning.Ar1HoldBaseEarly = 9.2145;
            enterpriseEnv.FormulaTuning.Ar1HoldBaseLate = 5.8246;
            enterpriseEnv.FormulaTuning.Ar1HoldNoEntSpecBonus = 7.8409;
            enterpriseEnv.FormulaTuning.Ar1HoldHighEntSpecBonus = 6.9728;
            enterpriseEnv.FormulaTuning.Ar1HoldAnyEntSpecBonus = 5.9087;
            enterpriseEnv.FormulaTuning.Ar1HoldConsumptionWaitBonus = 8.2730;
            enterpriseEnv.FormulaTuning.DefaultGoldReserveTarget = 20.7353;
            enterpriseEnv.FormulaTuning.EnterpriseOutletGoldReserveBase = 30.1533;
            enterpriseEnv.FormulaTuning.LiquidationOutletPressureBoost = 0.4223;
            enterpriseEnv.FormulaTuning.LiquidationNoOutletMult = 1.0383;
            enterpriseEnv.FormulaTuning.LiquidationPressureCap = 2.2117;
            enterpriseEnv.FormulaTuning.ScoreConversionBaseBoost = 2.6935;
            enterpriseEnv.FormulaTuning.ScoreConversionPressureSlope = 7.2634;
            enterpriseEnv.FormulaTuning.ScoreConversionRichOutletBonus = 1.9761;
            enterpriseEnv.FormulaTuning.OverflowActionFloor = 4.6922;
            enterpriseEnv.FormulaTuning.OverflowMarginalValueCap = 23.6363;
            enterpriseEnv.FormulaTuning.OpponentTiedRegionWeight = 0.1988;
            enterpriseEnv.FormulaTuning.EarlyShardScarcityUnitPremium = 1.6324;
            enterpriseEnv.FormulaTuning.InventoryOverflowDecayRate = 0.1882;
            enterpriseEnv.FormulaTuning.EndgameStepWeightR8OneActInOutlet = 0.2198;
            enterpriseEnv.FormulaTuning.EndgameStepWeightR8OneActExcess = 0.7719;
            enterpriseEnv.FormulaTuning.EndgameStepWeightR8TwoActInOutlet = 0.1325;
            enterpriseEnv.FormulaTuning.EndgameStepWeightR8TwoActExcess = 0.4861;
            enterpriseEnv.FormulaTuning.EndgameStepWeightR7Excess = 0.3528;
            enterpriseEnv.FormulaTuning.RemoveOwnObserverBaseRatio = 0.6792;
            enterpriseEnv.FormulaTuning.RemoveOwnObserverOddPairRatio = 0.8399;
            enterpriseEnv.FormulaTuning.RemoveOwnObserverR8EmptyRatio = 0.2841;
            enterpriseEnv.FormulaTuning.RemoveOwnObserverCleanupNetRatio = 0.4455;
            enterpriseEnv.FormulaTuning.RemoveOwnAbilityObserverRatio = 0.3423;
            enterpriseEnv.FormulaTuning.NextLevelEnterpriseOutletDiscount = 0.9968;
            enterpriseEnv.FormulaTuning.EnterpriseOutletActionCostRatio = 0.0000;
            enterpriseEnv.FormulaTuning.CityStyleOutletActionCostRatio = 0.3411;
            enterpriseEnv.FormulaTuning.GoldFinisherReserveFloorRatio = 0.8840;
            enterpriseEnv.FormulaTuning.StrategicBasicReserveFloorMult = 1.1917;
            enterpriseEnv.FormulaTuning.NearFacilityDeficitBoost = 1.4106;
            enterpriseEnv.FormulaTuning.NearFacilityDeficitBoostWithSub = 0.3760;
            enterpriseEnv.FormulaTuning.GoldSaturationCapScale = 0.9855;
            enterpriseEnv.FormulaTuning.BasicSaturationCapScale = 0.9363;
            enterpriseEnv.FormulaTuning.FuelOutletFloorPassThroughRatio = 1.0062;
            enterpriseEnv.FormulaTuning.FuelOutletFixedPartPremium = 1.1907;
            enterpriseEnv.FormulaTuning.FuelOutletGoldFloorCapMult = 2.5837;
            enterpriseEnv.FormulaTuning.FuelOutletBasicFloorCapMult = 1.4004;
            enterpriseEnv.FormulaTuning.EnterpriseSpecialAnchorRoundDiscount = 0.0593;
            enterpriseEnv.FormulaTuning.EnterpriseDepartmentMaxBlendWeight = 0.4510;
            enterpriseEnv.FormulaTuning.EnterpriseSpecialLevelBonus = 0.2278;
            enterpriseEnv.FormulaTuning.EnterpriseOfficeSpecialOverflowRatio = 0.2956;
            enterpriseEnv.FormulaTuning.EnterpriseFutureTriggersCap = 1.0007;
            enterpriseEnv.FormulaTuning.EnterpriseHighUpperPayoffThreshold = 12.3036;
            enterpriseEnv.FormulaTuning.EnterpriseMilestoneValueCap = 48.9189;
            enterpriseEnv.FormulaTuning.EnterpriseDelayedTriggerStepDecay = 0.1957;
            enterpriseEnv.FormulaTuning.EnterpriseOfficeExtraTriggerBonus = 0.2655;
            enterpriseEnv.FormulaTuning.EnterpriseSpecialComplementRatio = 0.2836;
            enterpriseEnv.FormulaTuning.EnterpriseStep4RelativeRatio = 0.6778;
            enterpriseEnv.FormulaTuning.EnterpriseStep5RelativeRatio = 0.6028;
            enterpriseEnv.FormulaTuning.EnterpriseUnreachableStepDiscount = 0.0001;
            enterpriseEnv.FormulaTuning.EnterpriseUpgradeFocusLateDecay = 0.5095;
            enterpriseEnv.FormulaTuning.EnterpriseSameTrackSpecialSatDecay = 0.6566;
            enterpriseEnv.FormulaTuning.EnterpriseDpStep2Base = 0.7141;
            enterpriseEnv.FormulaTuning.EnterpriseDpStep3Base = 0.5751;
            enterpriseEnv.FormulaTuning.EnterpriseDpStep4PlusBase = 0.8091;
            enterpriseEnv.FormulaTuning.EnterpriseEarlyOrderStep1Cap = 12.0175;
            enterpriseEnv.FormulaTuning.EnterpriseEmptyLv1OrderScale = 0.4835;
            enterpriseEnv.FormulaTuning.EnterpriseProgressionDeltaStepCap = 39.2475;
            enterpriseEnv.FormulaTuning.EnterpriseSharedPoolBaseBonus = 5.8445;
            enterpriseEnv.FormulaTuning.EnterpriseSharedPoolSoloPenalty = 5.1179;
            enterpriseEnv.FormulaTuning.EnterpriseFocusPairSynergyWeight = 0.1436;
            enterpriseEnv.FormulaTuning.EnterpriseUnlockedLevelTrackCredit = 8.7334;
            enterpriseEnv.FormulaTuning.T1EnterpriseSpecialLevelBonus = 2.5995;
            enterpriseEnv.FormulaTuning.T1MultiKeepExtraRoleSlope = 0.1262;
            enterpriseEnv.FormulaTuning.EnterpriseUpgradePrimaryFocusBonus = 0.8030;
            enterpriseEnv.FormulaTuning.EnterpriseUpgradeSecondaryFocusBonus = 0.0051;
            enterpriseEnv.FormulaTuning.EnterpriseAccelLv1UnlockBonus = 9.2398;
            enterpriseEnv.FormulaTuning.EnterpriseAccelLv2UnlockBonus = 3.9994;
            enterpriseEnv.FormulaTuning.RhineDeptRank2Discount = 0.8749;
            enterpriseEnv.FormulaTuning.RhineDeptRank3Discount = 0.2873;
            enterpriseEnv.FormulaTuning.EnterpriseUpgradeAllPlayersPenalty = 1.0501;
            enterpriseEnv.FormulaTuning.SwitchDepartmentValue = 4.9383;
            enterpriseEnv.FormulaTuning.PinnedPlacementStrandedRatio = 0.3815;
            enterpriseEnv.FormulaTuning.LostActionValueCap = 33.0265;
            enterpriseEnv.FormulaTuning.OpponentBenefitPenaltyRatio = 0.4921;
            enterpriseEnv.FormulaTuning.CityMoveRedExhaustedFactor = 0.0500;
            enterpriseEnv.FormulaTuning.CityMoveNoTargetFactor = 0.0500;
            enterpriseEnv.FormulaTuning.CityMoveAllRevealedFactor = 0.3673;
            enterpriseEnv.FormulaTuning.CityMoveWaiveCostBonus = 0.8590;
            enterpriseEnv.FormulaTuning.ExploreFlatMechanismValue = 7.0353;
            enterpriseEnv.FormulaTuning.CharacterDoubleUseGrantValue = 15.0147;
            enterpriseEnv.FormulaTuning.CityStyleLostChargePenalty = 7.6781;
            enterpriseEnv.FormulaTuning.CharacterCardToHandValue = 8.5541;
            enterpriseEnv.FormulaTuning.CarrierSupplyStarvationPenalty = 14.8212;
            enterpriseEnv.FormulaTuning.CubeCarrierDrainUnitPenalty = 4.8956;
            enterpriseEnv.FormulaTuning.SalePreviewIronRemWeight = 0.9444;
            enterpriseEnv.FormulaTuning.SalePreviewLateCap = 19.0867;
            enterpriseEnv.FormulaTuning.SalePreviewEarlyRemRatio = 0.4763;
            enterpriseEnv.FormulaTuning.BuildSpecDirectVpSlotScale = 0.0107;
            enterpriseEnv.FormulaTuning.BuildSpecEntryEffectEstimate = 8.9982;
            enterpriseEnv.FormulaTuning.BuildSpecDeckSearchBonus = 3.3834;
            enterpriseEnv.FormulaTuning.PersistentCharacterRoundSlope = 0.0367;
            enterpriseEnv.FormulaTuning.CharacterSecondaryModeWeight = 0.1441;
            enterpriseEnv.FormulaTuning.CharacterDoubleUseConsumeCost = 3.2145;
            enterpriseEnv.FormulaTuning.SameTurnUnlockHurdle = 15.3341;
            enterpriseEnv.FormulaTuning.SameTurnUnlockGainDiscount = 0.4496;
            enterpriseEnv.FormulaTuning.NegativeVpFacilityPenalty = 6.4958;
            enterpriseEnv.FormulaTuning.BuildScoreConvPrimaryMult = 0.5946;
            enterpriseEnv.FormulaTuning.BuildScoreConvSecondaryMult = 0.6549;
            enterpriseEnv.FormulaTuning.ExcessGoldRatioR6 = 0.4698;
            enterpriseEnv.FormulaTuning.ExcessGoldRatioR7 = 0.6803;
            enterpriseEnv.FormulaTuning.ExcessGoldRatioR8 = 1.1073;
            enterpriseEnv.FormulaTuning.ExcessGoldZeroVpDiscount = 0.0503;
            enterpriseEnv.FormulaTuning.OverlayDeclarableSlotPenalty = 13.2260;
            enterpriseEnv.FormulaTuning.OverlayReservedSlotPenalty = 0.0094;
            enterpriseEnv.FormulaTuning.Finite2UseSavePenalty = 1.9286;
            enterpriseEnv.FormulaTuning.Finite1UseSavePenalty = 6.4539;
            enterpriseEnv.FormulaTuning.MultiStyleSpecial2xBonus = 4.3553;
            enterpriseEnv.FormulaTuning.MultiStyleSpecial3xBonus = 4.5075;
            enterpriseEnv.FormulaTuning.SaleDeadGoldMult = 1.1827;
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
            enterpriseEnv.FormulaTuning.CompanyPlaceSharedContractMult = 0.7200;
            enterpriseEnv.FormulaTuning.CompanyPlaceProspectBase = 0.3000;
            enterpriseEnv.FormulaTuning.CompanyPlaceProspectSlope = 0.7000;
            enterpriseEnv.FormulaTuning.CompanyPlaceOppLeakScale = 0.3500;
            enterpriseEnv.FormulaTuning.CompanyPlaceFeedOppPenalty = 0.4500;
            enterpriseEnv.FormulaTuning.CompanyMoveActiveScale = 0.6500;
            enterpriseEnv.FormulaTuning.CompanyMoveProspectBase = 0.2000;
            enterpriseEnv.FormulaTuning.CompanyMoveProspectSlope = 0.4500;
            enterpriseEnv.FormulaTuning.CompanyMoveNoContractScale = 0.0500;
            enterpriseEnv.FormulaTuning.CompanyContractExpectedSelfLowLvAdd = 1.5000;
            enterpriseEnv.FormulaTuning.CompanyContractExpectedSelfHighLvAdd = 0.5000;
            enterpriseEnv.FormulaTuning.CompanyContractExpectedOppCoPlayAdd = 1.8000;
            enterpriseEnv.FormulaTuning.CompanyContractMarkerScaleBase = 0.2500;
            enterpriseEnv.FormulaTuning.CompanyContractMarkerScaleSlope = 0.1875;
            enterpriseEnv.FormulaTuning.CompanyContractMarkerScaleCap = 1.7500;
            enterpriseEnv.FormulaTuning.CompanyContractRaceBehind2Factor = 0.6000;
            enterpriseEnv.FormulaTuning.CompanyContractRaceBehind1Factor = 0.8500;
            enterpriseEnv.FormulaTuning.CompanyProspectWeightLv4 = 0.7000;
            enterpriseEnv.FormulaTuning.CompanyProspectWeightLv3 = 0.5000;
            enterpriseEnv.FormulaTuning.CompanyProspectWeightLv2 = 0.3500;
            enterpriseEnv.FormulaTuning.CompanyProspectWeightLv1 = 0.2500;
            enterpriseEnv.FormulaTuning.CompanyProspectWeightLv0 = 0.1500;
            enterpriseEnv.FormulaTuning.CompanyPairSetupAddWeight = 0.3500;
            enterpriseEnv.FormulaTuning.CompanyPairSetupRemoveWeight = 0.3000;
            enterpriseEnv.FormulaTuning.CompanyProspectRegionScale = 0.2500;
            enterpriseEnv.FormulaTuning.CompanyEarlyRoutePenalty = 0.1500;
            enterpriseEnv.FormulaTuning.CompanyDuplicateLocPenalty = 0.3500;
            enterpriseEnv.FormulaTuning.CompanyProspectHarvestScale = 0.5500;
            enterpriseEnv.FormulaTuning.CompanyMoveProspectFromLossScale = 0.4500;
            enterpriseEnv.FormulaTuning.CompanyRemoveUnownedProspectPenalty = 1.0000;
            enterpriseEnv.FormulaTuning.CompanyRemoveUnownedBasePenalty = 0.2500;
            enterpriseEnv.FormulaTuning.CompanyRemoveOppBaseScale = 0.5000;
            enterpriseEnv.FormulaTuning.CompanyReplaceSelfOwnedRetentionBonus = 1.0000;
            enterpriseEnv.FormulaTuning.CompanyReplaceOppTempoScale = 0.6000;
            enterpriseEnv.FormulaTuning.EntranceRedDistWeight = 7.1373;
            enterpriseEnv.FormulaTuning.EntranceForwardExitWeight = 2.8895;
            enterpriseEnv.FormulaTuning.EntranceYellowAdjWeight = 0.9798;
            enterpriseEnv.FormulaTuning.EntranceHubDegreeWeight = 0.3604;
            enterpriseEnv.FormulaTuning.EntranceSameRegionRivalPenalty = 3.1415;
            enterpriseEnv.FormulaTuning.EntranceAdjRivalPenalty = 1.2504;
            enterpriseEnv.FormulaTuning.EntranceSharedExitRivalPenalty = 3.0490;
            enterpriseEnv.FormulaTuning.EntranceTwoHopRivalPenalty = 1.0251;
            enterpriseEnv.FormulaTuning.EntranceRivalOrderThreatScale = 0.2449;
            enterpriseEnv.FormulaTuning.EntranceOrderRedBiasSlope = 0.7333;
            enterpriseEnv.FormulaTuning.EntranceOrderHubBiasSlope = 0.7487;
            enterpriseEnv.FormulaTuning.EntranceOrderAvoidRivalSlope = 2.2642;
            enterpriseEnv.FormulaTuning.EntranceEntRouteBiasScale = 0.4231;
            enterpriseEnv.FormulaTuning.EntranceTableEntRedScale = 0.4342;
            enterpriseEnv.FormulaTuning.EntranceTableEntCrowdScale = 0.5565;
            enterpriseEnv.FormulaTuning.EntranceRivalEntThreatScale = 0.0152;
            enterpriseEnv.FormulaTuning.EntranceTableStyleRedScale = 0.0816;
            enterpriseEnv.FormulaTuning.EntranceTableStyleFlankScale = 0.1946;
            enterpriseEnv.FormulaTuning.EntranceStyleReqFlankWeight = 1.5574;
            enterpriseEnv.FormulaTuning.EntranceFacAffordRedWeight = -0.9224;
            enterpriseEnv.FormulaTuning.EntranceFacAffordFlankWeight = 0.7547;
            enterpriseEnv.FormulaTuning.EntranceFacStyleSynRedWeight = -1.3098;
            enterpriseEnv.FormulaTuning.EntranceFacStyleSynFlankWeight = 1.3515;
            enterpriseEnv.FormulaTuning.EntranceFacEntryRedWeight = -0.0896;
            enterpriseEnv.FormulaTuning.EntranceFacBasicDemandYellowWeight = 2.7578;
            enterpriseEnv.FormulaTuning.EntrepreneurEntranceRedRushScale = 1.0000;
            enterpriseEnv.FormulaTuning.EntrepreneurEntranceFlankScale = 1.0000;
            enterpriseEnv.FormulaTuning.EntranceRivalEpCorridorScale = 0.1500;
            enterpriseEnv.FormulaTuning.EntranceRivalEpNeighborScale = 0.2000;
            enterpriseEnv.FormulaTuning.CustomEndgameBlendSlope = 0.2744;
            enterpriseEnv.FormulaTuning.CustomEndgameBlendCap = 0.6471;
            enterpriseEnv.FormulaTuning.NoOutletGoldSaturationScale = 0.6355;
            enterpriseEnv.FormulaTuning.EnterpriseImmediateAccelTempoWeight = 0.3369;
            enterpriseEnv.FormulaTuning.HarvestTollPotentialWeight = 0.6764;
            enterpriseEnv.FormulaTuning.HarvestTollCliffRampRatio = 0.1190;
            enterpriseEnv.FormulaTuning.HarvestTollNextRoundDiscount = 0.4629;
            enterpriseEnv.FormulaTuning.RouteOwnActiveSavingScale = 1.7062;
            enterpriseEnv.FormulaTuning.RouteMultiMineSavingBoost = 1.2718;
            enterpriseEnv.FormulaTuning.RouteDenyOppTollFactor = 0.5693;
            enterpriseEnv.FormulaTuning.RouteOppActiveTollScale = 1.2677;
            enterpriseEnv.FormulaTuning.RouteSharedOwnerDenomBias = 2.3666;
            enterpriseEnv.FormulaTuning.RouteMultiHopTollCertainty = 0.6533;
            enterpriseEnv.FormulaTuning.RouteSpecSelfTrafficScale = 0.2049;
            enterpriseEnv.FormulaTuning.RouteSpecOppForwardScale = 0.4525;
            enterpriseEnv.FormulaTuning.RouteSpecOppSideScale = 0.1275;
            enterpriseEnv.FormulaTuning.LocationFreeRouteHarvestBonus = 1.1353;
            enterpriseEnv.FormulaTuning.LocationEstTollCostDiscount = 0.5039;
            enterpriseEnv.FormulaTuning.EnterpriseEarlyOrderStep2Cap = 4.5584;
            enterpriseEnv.FormulaTuning.EnterpriseEarlyOrderStep2Ratio = 0.5179;
            enterpriseEnv.FormulaTuning.EnterpriseEarlyGenericUpgradeBonus = 4.3675;
            enterpriseEnv.FormulaTuning.EnterpriseHandSpecialAccelBonus = 8.1402;
            enterpriseEnv.FormulaTuning.EnterpriseBudgetSingleFaceProb = 0.8467;
            enterpriseEnv.FormulaTuning.EnterpriseBudgetPersistUpgFactor = 0.6823;
            enterpriseEnv.FormulaTuning.EnterpriseBudgetStyleUpgFactor = 0.9529;
            enterpriseEnv.FormulaTuning.EnterpriseBudgetSpecialTrigFactor = 0.4289;
            enterpriseEnv.FormulaTuning.LiquidationEarlyRoundSlope = 0.3167;
            enterpriseEnv.FormulaTuning.LiquidationOutletBasicThreshold = 13.3511;
            enterpriseEnv.FormulaTuning.LiquidationNoOutletBasicThreshold = 21.3179;
            enterpriseEnv.FormulaTuning.LiquidationEndgameRemainderPressure = 0.5608;
            enterpriseEnv.FormulaTuning.BuildGoldReserveWithOutlet = 24.6812;
            enterpriseEnv.FormulaTuning.BuildGoldReserveNoOutlet = 14.6461;
            enterpriseEnv.FormulaTuning.BuildEarlySurplusGoldRatioCap = 0.4146;
            enterpriseEnv.FormulaTuning.Finite2UseSaveNetThreshold = 17.0159;
            enterpriseEnv.FormulaTuning.Finite1UseSaveNetThreshold = 18.3117;
            enterpriseEnv.FormulaTuning.DispatchTimeCurveEarlyScale = 1.5000;
            enterpriseEnv.FormulaTuning.DispatchTimeCurveR7Scale = 0.4500;
            enterpriseEnv.FormulaTuning.EntranceFacAffordNormDenom = 25.1542;
            enterpriseEnv.FormulaTuning.EntranceFacStyleSynMult = 1.4957;
            enterpriseEnv.FormulaTuning.EntranceStyleRouteToRedWeight = 0.1931;
            enterpriseEnv.FormulaTuning.EntranceStyleTempoToFlankWeight = 0.1793;
            enterpriseEnv.FormulaTuning.EntranceFlankToNeighborThreat = 0.1624;
            enterpriseEnv.FormulaTuning.EnterprisePrimaryBlendWeight = 0.5671;
            enterpriseEnv.FormulaTuning.EnterpriseLateGoldR4LeadIn = 0.5242;
            enterpriseEnv.EnterpriseStrategyProfiles["default"] = new EnterpriseStrategyOverlay { EnterpriseId = "default" };
            enterpriseEnv.EnterpriseStrategyProfiles["enterprise.blacksteel"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.blacksteel", DraftPreferenceBias = 1.5953, UpgradeFocusBias = 3.6759, SpecialPriorityMult = 1.4246, LateGoldCurveDelta = -0.0031, BasicResourceCurveDelta = 0.4829, FacilityBuildDriveDelta = -9.0895, RouteRedZoneBiasDelta = -2.7035, SaleAggressionMult = 1.0822, EntranceRedRushBias = -2.2445, EntranceFlankAloneBias = -0.4283 };
            enterpriseEnv.EnterpriseStrategyProfiles["enterprise.fussen_bank"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.fussen_bank", DraftPreferenceBias = 8.5153, UpgradeFocusBias = 2.7667, SpecialPriorityMult = 0.6565, LateGoldCurveDelta = 0.4800, BasicResourceCurveDelta = 0.4710, FacilityBuildDriveDelta = -0.3088, RouteRedZoneBiasDelta = -2.3441, SaleAggressionMult = 2.2948, EntranceRedRushBias = 2.3463, EntranceFlankAloneBias = -0.3095 };
            enterpriseEnv.EnterpriseStrategyProfiles["enterprise.hyde_brothers"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.hyde_brothers", DraftPreferenceBias = -11.9550, UpgradeFocusBias = -3.3755, SpecialPriorityMult = 1.4115, LateGoldCurveDelta = -0.4517, BasicResourceCurveDelta = 0.0987, FacilityBuildDriveDelta = -1.0478, RouteRedZoneBiasDelta = -7.1872, SaleAggressionMult = 1.4051, EntranceRedRushBias = 1.2332, EntranceFlankAloneBias = -1.8940 };
            enterpriseEnv.EnterpriseStrategyProfiles["enterprise.mama_johns"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.mama_johns", DraftPreferenceBias = 3.0218, UpgradeFocusBias = -0.0041, SpecialPriorityMult = 1.1123, LateGoldCurveDelta = 1.3989, BasicResourceCurveDelta = 0.0165, FacilityBuildDriveDelta = -6.3106, RouteRedZoneBiasDelta = -0.5492, SaleAggressionMult = 1.7492, EntranceRedRushBias = -1.1496, EntranceFlankAloneBias = -0.3588 };
            enterpriseEnv.EnterpriseStrategyProfiles["enterprise.raythean"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.raythean", DraftPreferenceBias = 5.9312, UpgradeFocusBias = 0.6435, SpecialPriorityMult = 0.8386, LateGoldCurveDelta = 0.1350, BasicResourceCurveDelta = -0.0079, FacilityBuildDriveDelta = -2.1597, RouteRedZoneBiasDelta = 1.0746, SaleAggressionMult = 0.6304, EntranceRedRushBias = -1.4718, EntranceFlankAloneBias = -0.8808 };
            enterpriseEnv.EnterpriseStrategyProfiles["enterprise.rhine_lab"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.rhine_lab", DraftPreferenceBias = 2.1788, UpgradeFocusBias = -2.4550, SpecialPriorityMult = 1.2152, LateGoldCurveDelta = 0.7810, BasicResourceCurveDelta = 0.3345, FacilityBuildDriveDelta = 1.6104, RouteRedZoneBiasDelta = 1.0105, SaleAggressionMult = 0.9186, EntranceRedRushBias = -0.3448, EntranceFlankAloneBias = -0.1627 };
            enterpriseEnv.EnterpriseStrategyProfiles["enterprise.rhodes_island"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.rhodes_island", DraftPreferenceBias = 8.1027, UpgradeFocusBias = -3.6354, SpecialPriorityMult = 0.3002, LateGoldCurveDelta = 0.1863, BasicResourceCurveDelta = -0.3955, FacilityBuildDriveDelta = 1.5699, RouteRedZoneBiasDelta = 3.6129, SaleAggressionMult = 0.9946, EntranceRedRushBias = 5.8521, EntranceFlankAloneBias = 3.7100 };
            enterpriseEnv.EnterpriseStrategyProfiles["enterprise.rim_billiton"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.rim_billiton", DraftPreferenceBias = -11.8353, UpgradeFocusBias = -2.9747, SpecialPriorityMult = 0.3000, LateGoldCurveDelta = -0.5083, BasicResourceCurveDelta = -0.2673, FacilityBuildDriveDelta = -5.6428, RouteRedZoneBiasDelta = -1.7585, SaleAggressionMult = 0.7908, EntranceRedRushBias = 0.8832, EntranceFlankAloneBias = 1.4649 };
            enterpriseEnv.EnterprisePairSynergies["enterprise.blacksteel|enterprise.fussen_bank"] = -0.5353;
            enterpriseEnv.EnterprisePairSynergies["enterprise.blacksteel|enterprise.hyde_brothers"] = 0.9517;
            enterpriseEnv.EnterprisePairSynergies["enterprise.blacksteel|enterprise.mama_johns"] = 1.2676;
            enterpriseEnv.EnterprisePairSynergies["enterprise.blacksteel|enterprise.raythean"] = -9.2385;
            enterpriseEnv.EnterprisePairSynergies["enterprise.blacksteel|enterprise.rhine_lab"] = 7.5519;
            enterpriseEnv.EnterprisePairSynergies["enterprise.blacksteel|enterprise.rhodes_island"] = -5.0600;
            enterpriseEnv.EnterprisePairSynergies["enterprise.blacksteel|enterprise.rim_billiton"] = 1.3732;
            enterpriseEnv.EnterprisePairSynergies["enterprise.fussen_bank|enterprise.hyde_brothers"] = -2.7284;
            enterpriseEnv.EnterprisePairSynergies["enterprise.fussen_bank|enterprise.mama_johns"] = -4.0855;
            enterpriseEnv.EnterprisePairSynergies["enterprise.fussen_bank|enterprise.raythean"] = 8.1825;
            enterpriseEnv.EnterprisePairSynergies["enterprise.fussen_bank|enterprise.rhine_lab"] = -1.7906;
            enterpriseEnv.EnterprisePairSynergies["enterprise.fussen_bank|enterprise.rhodes_island"] = -1.2830;
            enterpriseEnv.EnterprisePairSynergies["enterprise.fussen_bank|enterprise.rim_billiton"] = -6.8907;
            enterpriseEnv.EnterprisePairSynergies["enterprise.hyde_brothers|enterprise.mama_johns"] = -6.4705;
            enterpriseEnv.EnterprisePairSynergies["enterprise.hyde_brothers|enterprise.raythean"] = 4.0931;
            enterpriseEnv.EnterprisePairSynergies["enterprise.hyde_brothers|enterprise.rhine_lab"] = 6.6558;
            enterpriseEnv.EnterprisePairSynergies["enterprise.hyde_brothers|enterprise.rhodes_island"] = 1.4184;
            enterpriseEnv.EnterprisePairSynergies["enterprise.hyde_brothers|enterprise.rim_billiton"] = 4.1672;
            enterpriseEnv.EnterprisePairSynergies["enterprise.mama_johns|enterprise.raythean"] = -2.2413;
            enterpriseEnv.EnterprisePairSynergies["enterprise.mama_johns|enterprise.rhine_lab"] = 9.1892;
            enterpriseEnv.EnterprisePairSynergies["enterprise.mama_johns|enterprise.rhodes_island"] = -0.2277;
            enterpriseEnv.EnterprisePairSynergies["enterprise.mama_johns|enterprise.rim_billiton"] = 3.7995;
            enterpriseEnv.EnterprisePairSynergies["enterprise.raythean|enterprise.rhine_lab"] = -3.1976;
            enterpriseEnv.EnterprisePairSynergies["enterprise.raythean|enterprise.rhodes_island"] = -1.9657;
            enterpriseEnv.EnterprisePairSynergies["enterprise.raythean|enterprise.rim_billiton"] = -5.1828;
            enterpriseEnv.EnterprisePairSynergies["enterprise.rhine_lab|enterprise.rhodes_island"] = -4.8563;
            enterpriseEnv.EnterprisePairSynergies["enterprise.rhine_lab|enterprise.rim_billiton"] = -2.4630;
            enterpriseEnv.EnterprisePairSynergies["enterprise.rhodes_island|enterprise.rim_billiton"] = -3.4725;
            enterpriseEnv.CityStyleStrategyProfiles["default"] = new CityStyleStrategyOverlay { CityStyleId = "default" };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_city_construction_frontier"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_city_construction_frontier", TargetPlanPriorityBias = 2.4629, DeclarationUrgencyMult = 0.6565, SpecialActionPriorityMult = 0.3060, BoardBuildTempoDelta = 12.6606, RouteRedZoneBiasDelta = -3.3352, EntranceRedRushBias = -0.1585, EntranceFlankAloneBias = 0.5527 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_composite_power_system"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_composite_power_system", TargetPlanPriorityBias = -9.1146, DeclarationUrgencyMult = 0.9015, SpecialActionPriorityMult = 0.6595, BoardBuildTempoDelta = -1.6624, RouteRedZoneBiasDelta = 13.8799, EntranceRedRushBias = 0.6495, EntranceFlankAloneBias = 2.5212 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_core_commercial_area"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_core_commercial_area", TargetPlanPriorityBias = -7.1839, DeclarationUrgencyMult = 2.1233, SpecialActionPriorityMult = 0.4186, BoardBuildTempoDelta = -7.9198, RouteRedZoneBiasDelta = -4.5398, EntranceRedRushBias = 0.6464, EntranceFlankAloneBias = -0.0712 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_efficient_mobile_management_system"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_efficient_mobile_management_system", TargetPlanPriorityBias = 1.7800, DeclarationUrgencyMult = 1.3604, SpecialActionPriorityMult = 0.4030, BoardBuildTempoDelta = -4.2686, RouteRedZoneBiasDelta = 2.1182, EntranceRedRushBias = -0.1752, EntranceFlankAloneBias = -0.7746 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_large_enterprise_park"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_large_enterprise_park", TargetPlanPriorityBias = 3.7495, DeclarationUrgencyMult = 0.3003, SpecialActionPriorityMult = 0.6759, BoardBuildTempoDelta = -2.0096, RouteRedZoneBiasDelta = 8.0874, EntranceRedRushBias = 0.6301, EntranceFlankAloneBias = 0.4020 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_material_relay_station"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_material_relay_station", TargetPlanPriorityBias = -12.6934, DeclarationUrgencyMult = 0.5681, SpecialActionPriorityMult = 1.9522, BoardBuildTempoDelta = 6.0410, RouteRedZoneBiasDelta = -0.9869, EntranceRedRushBias = 3.0984, EntranceFlankAloneBias = -2.8960 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_military_industrial_area"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_military_industrial_area", TargetPlanPriorityBias = -2.5943, DeclarationUrgencyMult = 1.9203, SpecialActionPriorityMult = 1.1411, BoardBuildTempoDelta = -1.3306, RouteRedZoneBiasDelta = -2.6804, EntranceRedRushBias = 1.6581, EntranceFlankAloneBias = 3.3289 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_mobilization_support_system"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_mobilization_support_system", TargetPlanPriorityBias = -3.1692, DeclarationUrgencyMult = 0.4371, SpecialActionPriorityMult = 0.6269, BoardBuildTempoDelta = -5.3899, RouteRedZoneBiasDelta = -1.6504, EntranceRedRushBias = 0.5911, EntranceFlankAloneBias = -2.5993 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_pioneer_command_hub"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_pioneer_command_hub", TargetPlanPriorityBias = 4.8838, DeclarationUrgencyMult = 1.0891, SpecialActionPriorityMult = 0.4546, BoardBuildTempoDelta = -9.7955, RouteRedZoneBiasDelta = -5.1868, EntranceRedRushBias = -0.7570, EntranceFlankAloneBias = 0.5578 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_pioneer_outpost"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_pioneer_outpost", TargetPlanPriorityBias = 9.4501, DeclarationUrgencyMult = 0.4987, SpecialActionPriorityMult = 0.8267, BoardBuildTempoDelta = -2.1162, RouteRedZoneBiasDelta = 2.4033, EntranceRedRushBias = 1.4539, EntranceFlankAloneBias = -0.4258 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_security_district"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_security_district", TargetPlanPriorityBias = -7.5384, DeclarationUrgencyMult = 1.2998, SpecialActionPriorityMult = 1.2120, BoardBuildTempoDelta = -2.5306, RouteRedZoneBiasDelta = -7.9280, EntranceRedRushBias = 1.3856, EntranceFlankAloneBias = 0.8475 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_source_stone_industrial_hub"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_source_stone_industrial_hub", TargetPlanPriorityBias = -0.5406, DeclarationUrgencyMult = 0.3051, SpecialActionPriorityMult = 1.4127, BoardBuildTempoDelta = 3.2683, RouteRedZoneBiasDelta = 2.6327, EntranceRedRushBias = -0.6510, EntranceFlankAloneBias = 0.4504 };
        }

        /// <summary>12-29 14h MCL-ES S2 优胜 hof_Aema_g036 (强压对抗：1v3池胜率44.4%, 2v2对强干扰与出厂均87.5%胜率)</summary>
        private static void PopulateEnterpriseAggressive1229HofG036(RuleEnvironmentProfile enterpriseEnv)
        {
            if (enterpriseEnv == null) return;
            enterpriseEnv.RoundConversionCurves[AssetValueKind.GoldVoucher] = new[] { 0.3548, 0.7186, 0.2343, -0.6319, 0.0272, 0.0300, -0.9496, -0.9500 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.Originium] = new[] { 0.0668, 0.4062, -0.6034, -0.3375, -0.9465, -0.5094, -0.4279, -0.2279 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.OriginiumShard] = new[] { 1.0255, 0.3225, 0.4315, 0.3136, -0.3368, 0.1860, -0.9342, -0.9496 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.Iron] = new[] { -0.2887, -0.2974, -0.1618, 0.4430, -0.9499, 0.0268, -0.3152, -0.3014 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.PureOriginium] = new[] { 1.5543, 0.9179, -0.0089, 1.0310, 1.3064, 0.8900, 0.6844, 0.8610 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.Score] = new[] { 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000 };
            enterpriseEnv.EffectRoundCurves["action.main"] = new[] { 0.0993, -0.8802, 0.0080, 0.4783, -0.1039, -0.9978, -0.0382, 0.3849 };
            enterpriseEnv.EffectRoundCurves["card.discard_hand"] = new[] { 0.3812, -0.4357, -0.7548, -0.1477, -0.0462, 0.0635, -0.0924, 0.3755 };
            enterpriseEnv.EffectRoundCurves["card.remove_marker"] = new[] { -0.1393, 0.1615, 0.5143, -0.0121, 0.2016, 1.0717, -0.3435, -0.9969 };
            enterpriseEnv.EffectRoundCurves["character.cover"] = new[] { 0.2839, 0.9794, 0.0548, -0.3746, -0.0720, -0.1588, 1.1674, -0.2202 };
            enterpriseEnv.EffectRoundCurves["city.move"] = new[] { 0.4117, -0.0753, -0.5236, -0.4795, -0.0273, -0.3825, 0.4785, -0.4200 };
            enterpriseEnv.EffectRoundCurves["enterprise.special"] = new[] { 0.0972, -0.5721, -0.1978, -0.5699, -0.1318, -0.7424, -0.0535, -0.1293 };
            enterpriseEnv.EffectRoundCurves["enterprise.upgrade"] = new[] { 0.3871, 0.4286, 0.5013, 0.6922, 0.1333, 0.3067, 0.3385, 0.9582 };
            enterpriseEnv.EffectRoundCurves["event.green"] = new[] { 0.5297, -0.5106, 0.1639, -1.0000, -0.1539, 0.4890, -0.0307, -0.4576 };
            enterpriseEnv.EffectRoundCurves["event.red"] = new[] { -0.4865, 0.0806, -0.5072, 0.5112, -0.1397, 1.1006, -0.5247, 0.3225 };
            enterpriseEnv.EffectRoundCurves["event.yellow"] = new[] { 0.5598, -0.0248, -0.3192, 0.9591, 0.3810, -0.5348, -0.0443, -0.6172 };
            enterpriseEnv.EffectRoundCurves["facility.build"] = new[] { -0.5280, -0.2334, -0.1838, -0.9981, 0.2686, 0.2624, -0.3654, -0.6104 };
            enterpriseEnv.EffectRoundCurves["influence.move"] = new[] { 0.1063, -0.1426, -0.1953, 0.2812, -0.5524, -0.2514, 0.4382, 0.5204 };
            enterpriseEnv.EffectRoundCurves["influence.place"] = new[] { -0.1249, 0.5481, -0.0474, -0.0875, 0.0128, 0.0986, 0.6661, 0.2552 };
            enterpriseEnv.EffectRoundCurves["influence.remove"] = new[] { 0.0654, 0.0723, 0.5667, 0.2001, -0.6795, -0.4567, 0.9754, 0.0790 };
            enterpriseEnv.EffectRoundCurves["influence.remove_own"] = new[] { 0.6591, -1.0000, -0.0119, 0.2267, -0.5441, -0.3664, -0.5492, -0.2793 };
            enterpriseEnv.EffectRoundCurves["influence.replace"] = new[] { 0.0431, 0.0739, 0.1922, 0.6619, 0.9535, 0.0915, -0.1207, 0.5822 };
            enterpriseEnv.EffectRoundCurves["location.harvest"] = new[] { -0.4185, 0.0663, 0.1160, 0.3596, 0.2542, 0.2309, -0.0042, 0.4187 };
            enterpriseEnv.EffectRoundCurves["reward.contract"] = new[] { -1.0000, -0.7330, 0.6095, -0.3488, 0.2972, 0.2523, 0.3032, 0.5319 };
            enterpriseEnv.Ar1CharacterHoldThresholdScale = 1.3217;
            enterpriseEnv.RedZoneOverlay.ActionOpportunityCostScale = 1.2097;
            enterpriseEnv.RedZoneOverlay.RedZoneApproachPotential = 11.2957;
            enterpriseEnv.RedZoneOverlay.RedZoneEntryBonus = 17.3701;
            enterpriseEnv.RedZoneOverlay.CityMoveBaseBonus = 8.0648;
            enterpriseEnv.RedZoneOverlay.UnrevealedCityMoveEventScale = 1.6721;
            enterpriseEnv.RedZoneOverlay.HarvestSpatialScale = 0.2502;
            enterpriseEnv.RedZoneOverlay.RegionControlScale = 1.3422;
            enterpriseEnv.RedZoneOverlay.CityStyleGapScale = 0.5003;
            enterpriseEnv.RedZoneOverlay.BuildFacilityBoardProgressBonus = 6.3489;
            enterpriseEnv.RedZoneOverlay.SpecialActionScale = 0.8819;
            enterpriseEnv.CampOverlay.ActionOpportunityCostScale = 1.8058;
            enterpriseEnv.CampOverlay.RedZoneApproachPotential = 3.5678;
            enterpriseEnv.CampOverlay.RedZoneEntryBonus = 5.6865;
            enterpriseEnv.CampOverlay.CityMoveBaseBonus = 0.9235;
            enterpriseEnv.CampOverlay.UnrevealedCityMoveEventScale = 2.5202;
            enterpriseEnv.CampOverlay.HarvestSpatialScale = 0.8287;
            enterpriseEnv.CampOverlay.RegionControlScale = 1.4316;
            enterpriseEnv.CampOverlay.CityStyleGapScale = 1.4510;
            enterpriseEnv.CampOverlay.BuildFacilityBoardProgressBonus = 5.9783;
            enterpriseEnv.CampOverlay.SpecialActionScale = 1.5562;
            enterpriseEnv.StrategicTuning.RouteStanceRedZoneBias = -0.6704;
            enterpriseEnv.StrategicTuning.StyleCellPenalty = 5.8182;
            enterpriseEnv.StrategicTuning.WildcardStyleCellPenalty = 4.2000;
            enterpriseEnv.StrategicTuning.WildcardHighStyleBonus = 4.0000;
            enterpriseEnv.StrategicTuning.WildcardBuildBonusEarly = 9.0000;
            enterpriseEnv.StrategicTuning.WildcardBuildBonusLate = 5.0000;
            enterpriseEnv.StrategicTuning.WildcardRetireSlotBonus = 4.0000;
            enterpriseEnv.StrategicTuning.DispatchExpectedUsesScale = 1.0000;
            enterpriseEnv.StrategicTuning.ReservationWeightScale = 2.0985;
            enterpriseEnv.StrategicTuning.LiquidationPressureScale = 1.1331;
            enterpriseEnv.StrategicTuning.ScoreConversionScale = 0.7163;
            enterpriseEnv.StrategicTuning.EnterpriseCoopBonusScale = 1.8936;
            enterpriseEnv.StrategicTuning.RemoveOwnSynergyScale = 1.1922;
            enterpriseEnv.FormulaTuning.OpponentHarmWeight = 0.6250;
            enterpriseEnv.FormulaTuning.RegionEarlyWeight = 0.5977;
            enterpriseEnv.FormulaTuning.RegionAbandonDeficit = 2.3372;
            enterpriseEnv.FormulaTuning.RegionSafeLead = 2.6937;
            enterpriseEnv.FormulaTuning.RegionRoundExponent = 1.2656;
            enterpriseEnv.FormulaTuning.RegionLeadScaleBase = 0.7325;
            enterpriseEnv.FormulaTuning.RegionLeadScaleDecay = 0.2392;
            enterpriseEnv.FormulaTuning.RegionWinTieBaseProb = 0.1817;
            enterpriseEnv.FormulaTuning.RegionWinTieDecay = 0.0915;
            enterpriseEnv.FormulaTuning.RegionTieProbBase = 0.2349;
            enterpriseEnv.FormulaTuning.RegionTieProbDecay = 0.1343;
            enterpriseEnv.FormulaTuning.RegionDeficitProbBase = 0.1424;
            enterpriseEnv.FormulaTuning.RegionDeficitExponent = 1.6643;
            enterpriseEnv.FormulaTuning.RedZoneLocationHarvestMult = 1.1139;
            enterpriseEnv.FormulaTuning.OuterZoneLocationHarvestMult = 0.1293;
            enterpriseEnv.FormulaTuning.HarvestBaseOffset = 0.9654;
            enterpriseEnv.FormulaTuning.HarvestPerRoundSlope = 0.4969;
            enterpriseEnv.FormulaTuning.HarvestHorizonCap = 3.7678;
            enterpriseEnv.FormulaTuning.HarvestSlotScale = 0.2956;
            enterpriseEnv.FormulaTuning.ExploreFutureYieldScale = 0.5278;
            enterpriseEnv.FormulaTuning.UnrevealedRedExpectedUnits = 2.1398;
            enterpriseEnv.FormulaTuning.UnrevealedYellowExpectedUnits = 1.4232;
            enterpriseEnv.FormulaTuning.UnrevealedGreenExpectedUnits = 1.8378;
            enterpriseEnv.FormulaTuning.CityDestSelfWeight = 0.7874;
            enterpriseEnv.FormulaTuning.CityDestAdjWeight = 0.2163;
            enterpriseEnv.FormulaTuning.CityDestHorizonOffset = 1.2640;
            enterpriseEnv.FormulaTuning.CityDestHorizonSlope = 0.0517;
            enterpriseEnv.FormulaTuning.CityDestHorizonCap = 4.5738;
            enterpriseEnv.FormulaTuning.CityDepartureRetentionRatio = 0.1937;
            enterpriseEnv.FormulaTuning.RedApproachRampR1 = 0.4453;
            enterpriseEnv.FormulaTuning.RedApproachRampR2 = 0.7340;
            enterpriseEnv.FormulaTuning.RedApproachRampR3 = 0.7175;
            enterpriseEnv.FormulaTuning.RedEntryRampR4 = 0.1545;
            enterpriseEnv.FormulaTuning.RedEntryRampR5 = 1.0160;
            enterpriseEnv.FormulaTuning.RedEntryRampR6 = 0.7637;
            enterpriseEnv.FormulaTuning.RedEntryInnerUnrevealedRatio = 0.7073;
            enterpriseEnv.FormulaTuning.TwoHopSecondMoveDiscount = 0.5797;
            enterpriseEnv.FormulaTuning.RouteOwnCityTrafficWeight = 2.4232;
            enterpriseEnv.FormulaTuning.RouteOppCityTrafficWeight = 0.9103;
            enterpriseEnv.FormulaTuning.RouteHorizonOffset = 0.3044;
            enterpriseEnv.FormulaTuning.RouteHorizonSlope = 0.4388;
            enterpriseEnv.FormulaTuning.RouteHorizonCap = 1.5256;
            enterpriseEnv.FormulaTuning.SlotOwnCityFootPenalty = 4.9489;
            enterpriseEnv.FormulaTuning.SlotDuplicateOwnPenalty = 4.3850;
            enterpriseEnv.FormulaTuning.MoveOwnFromHarvestLossRatio = 0.4276;
            enterpriseEnv.FormulaTuning.MoveOppHarvestSwingScale = 0.2410;
            enterpriseEnv.FormulaTuning.ReplaceOwnSlotPenalty = 5.2798;
            enterpriseEnv.FormulaTuning.ReplaceOppHarvestBonusRatio = 0.2167;
            enterpriseEnv.FormulaTuning.ReplaceTempoFlatBonus = 2.2043;
            enterpriseEnv.FormulaTuning.RemoveOwnHarvestLossRatio = 0.9675;
            enterpriseEnv.FormulaTuning.RemoveOwnBasePenalty = 12.1951;
            enterpriseEnv.FormulaTuning.RemoveOwnDuplicatePenalty = 3.9961;
            enterpriseEnv.FormulaTuning.RemoveOppBaseBonus = 0.1957;
            enterpriseEnv.FormulaTuning.RemoveOppLocResourceScale = 0.1613;
            enterpriseEnv.FormulaTuning.RemoveOppRouteScale = 0.6568;
            enterpriseEnv.FormulaTuning.StyleGapBaseUnit = 7.8729;
            enterpriseEnv.FormulaTuning.StylePrimaryDirectionMult = 1.0828;
            enterpriseEnv.FormulaTuning.StyleScoreTiltBase = 0.5953;
            enterpriseEnv.FormulaTuning.StyleScoreTiltSlope = 0.0000;
            enterpriseEnv.FormulaTuning.StyleImmediateScoreMult = 6.2625;
            enterpriseEnv.FormulaTuning.StyleImmediateFlatBonus = 8.4567;
            enterpriseEnv.FormulaTuning.StyleMultiDeclareMult = 1.0788;
            enterpriseEnv.FormulaTuning.StyleReservedSlotImproveBonus = 2.8052;
            enterpriseEnv.FormulaTuning.StyleReservedSlotProtectPenalty = 6.5451;
            enterpriseEnv.FormulaTuning.PrimaryStyleActionBonus = 13.7568;
            enterpriseEnv.FormulaTuning.MainActionOpportunityBaseCost = 4.8336;
            enterpriseEnv.FormulaTuning.LostActionValueMultiplier = 1.0054;
            enterpriseEnv.FormulaTuning.DelayedRemoveRentalBonusEarly = 1.7994;
            enterpriseEnv.FormulaTuning.DelayedRemoveRentalBonusLate = 4.8848;
            enterpriseEnv.FormulaTuning.RelationLambda = 4.1193;
            enterpriseEnv.FormulaTuning.RelationHalfScale = 29.8416;
            enterpriseEnv.FormulaTuning.RelationClampLimit = 15.8359;
            enterpriseEnv.FormulaTuning.SaleLiqWithOutletRate = 0.4951;
            enterpriseEnv.FormulaTuning.SaleLiqWithOutletCap = 13.2063;
            enterpriseEnv.FormulaTuning.SaleLiqNoOutletRate = 0.2619;
            enterpriseEnv.FormulaTuning.SaleLiqNoOutletCap = 7.7243;
            enterpriseEnv.FormulaTuning.ReservationBreachUnitPenalty = 4.4773;
            enterpriseEnv.FormulaTuning.SalePreviewSpreadScale = 0.3656;
            enterpriseEnv.FormulaTuning.SalePreviewRemainderUnitBonus = 0.6803;
            enterpriseEnv.FormulaTuning.ResourceDiscountUnitValue = 2.8230;
            enterpriseEnv.FormulaTuning.SharedCompanyInfluencePlaceRatio = 0.7282;
            enterpriseEnv.FormulaTuning.EnterpriseFutureTriggerSlope = 0.1284;
            enterpriseEnv.FormulaTuning.EnterpriseStep2Discount = 0.6193;
            enterpriseEnv.FormulaTuning.EnterpriseStep3Discount = 0.2345;
            enterpriseEnv.FormulaTuning.EnterpriseProgressionNeutralMult = 0.9658;
            enterpriseEnv.FormulaTuning.EnterpriseProgressionDeltaScale = 0.2722;
            enterpriseEnv.FormulaTuning.T1EnterpriseTrackScoreScale = 0.4890;
            enterpriseEnv.FormulaTuning.T1InitialLevel1Weight = 1.2615;
            enterpriseEnv.FormulaTuning.T1EarlyAcceleratorBonus = 5.0263;
            enterpriseEnv.FormulaTuning.T1BuildOrActionSpecialBonus = 6.4849;
            enterpriseEnv.FormulaTuning.T1ResourceEconomyBonus = 6.9243;
            enterpriseEnv.FormulaTuning.T1ScoreOutletBonus = 1.2751;
            enterpriseEnv.FormulaTuning.T1DefenseOrInfluenceBonus = 1.9792;
            enterpriseEnv.FormulaTuning.T1SharedPoolPreference = 1.6893;
            enterpriseEnv.FormulaTuning.T1MultiKeepComplementaryBonus = 5.7178;
            enterpriseEnv.FormulaTuning.DispatchReturnBasicCardBonus = 8.0000;
            enterpriseEnv.FormulaTuning.FacilityDirectVpSlotBonus = 7.7724;
            enterpriseEnv.FormulaTuning.ZeroVpSlotScarcityPenalty = 8.5765;
            enterpriseEnv.FormulaTuning.ExcessGoldBuildLiquidationScale = 0.8814;
            enterpriseEnv.FormulaTuning.GoldToScoreOutletCostRatio = 0.5784;
            enterpriseEnv.FormulaTuning.EnterpriseEmptyLv1LookaheadBoost = 5.3545;
            enterpriseEnv.FormulaTuning.EnterpriseUpgradeBudgetScale = 1.0404;
            enterpriseEnv.FormulaTuning.EnterpriseOppSpilloverRate = 0.1664;
            enterpriseEnv.FormulaTuning.EnterpriseEarlySpecialOrderWeight = 0.2019;
            enterpriseEnv.FormulaTuning.EnterpriseExtraDispatchScale = 1.0357;
            enterpriseEnv.FormulaTuning.LocationTargetHarvestScale = 0.4177;
            enterpriseEnv.FormulaTuning.LocationTargetRegionScale = 0.5977;
            enterpriseEnv.FormulaTuning.LocationFallbackHarvestScale = 0.8252;
            enterpriseEnv.FormulaTuning.DuplicateCubeHarvestRetention = 0.1384;
            enterpriseEnv.FormulaTuning.RemoveOwnCityFootSynergyRatio = 0.0710;
            enterpriseEnv.FormulaTuning.RemoveOppCityFootScale = 0.5061;
            enterpriseEnv.FormulaTuning.RemoveOppDuplicateAnchorScale = 0.2914;
            enterpriseEnv.FormulaTuning.ExploreRedPathMinApproach = 0.5407;
            enterpriseEnv.FormulaTuning.ExploreRedPathEarlyHarvestCredit = 0.5538;
            enterpriseEnv.FormulaTuning.ExploreRedPathMinLostShare = 0.3962;
            enterpriseEnv.FormulaTuning.ExploreRedPathBlockProb1Threat = 0.0790;
            enterpriseEnv.FormulaTuning.ExploreRedPathBlockProb1Safe = 0.4633;
            enterpriseEnv.FormulaTuning.ExploreRedPathBlockProbMultiThreat = 0.1976;
            enterpriseEnv.FormulaTuning.ExploreRedPathBlockProbMultiSafe = 0.0000;
            enterpriseEnv.FormulaTuning.ExploreRedPathFarHopDecay = 0.9551;
            enterpriseEnv.FormulaTuning.RegionDeficitProbDecay = 0.1222;
            enterpriseEnv.FormulaTuning.RouteBaseTrafficWeight = 1.3625;
            enterpriseEnv.FormulaTuning.StrongholdHorizonCap = 3.7947;
            enterpriseEnv.FormulaTuning.StrongholdHorizonOffset = 1.0614;
            enterpriseEnv.FormulaTuning.StrongholdHorizonSlope = 0.8595;
            enterpriseEnv.FormulaTuning.StrongholdHighMineThreshold = 0.7873;
            enterpriseEnv.FormulaTuning.StrongholdEmptyMult = 0.8267;
            enterpriseEnv.FormulaTuning.StrongholdFullSlotBonus = 0.2960;
            enterpriseEnv.FormulaTuning.StrongholdOwnCubeMult = 0.1145;
            enterpriseEnv.FormulaTuning.StrongholdRichnessOffset = 0.5286;
            enterpriseEnv.FormulaTuning.StrongholdRichnessCap = 1.4903;
            enterpriseEnv.FormulaTuning.StrongholdOppDenialBase = 0.6103;
            enterpriseEnv.FormulaTuning.StrongholdOppDenialHarmSlope = 0.6283;
            enterpriseEnv.FormulaTuning.StrongholdOppExtraSlope = 0.5802;
            enterpriseEnv.FormulaTuning.StrongholdOppDenialLowMineScale = 0.4239;
            enterpriseEnv.FormulaTuning.StrongholdOppDenialTollWeight = 0.8967;
            enterpriseEnv.FormulaTuning.StrongholdOppDenialTollFloor = 0.1876;
            enterpriseEnv.FormulaTuning.RedApproachRetreatPenaltyRatio = 1.1894;
            enterpriseEnv.FormulaTuning.RedGatewayLeaveBasePenalty = 0.7079;
            enterpriseEnv.FormulaTuning.RedGatewayLeaveFirstOrderBonus = 0.7519;
            enterpriseEnv.FormulaTuning.StrongholdHoldLossResCap = 2.4868;
            enterpriseEnv.FormulaTuning.StrongholdHoldHorizonOffset = 0.6226;
            enterpriseEnv.FormulaTuning.StrongholdHoldHorizonCap = 5.2476;
            enterpriseEnv.FormulaTuning.StrongholdHoldThreatAdjMult = 1.2210;
            enterpriseEnv.FormulaTuning.StrongholdHoldThreatBaseMult = 0.8589;
            enterpriseEnv.FormulaTuning.MinePullMinThreshold = 0.9697;
            enterpriseEnv.FormulaTuning.MinePullHop1Weight = 0.5008;
            enterpriseEnv.FormulaTuning.MinePullHop2Weight = 0.0002;
            enterpriseEnv.FormulaTuning.UnboundMultiInfluenceDiscount = 0.8844;
            enterpriseEnv.FormulaTuning.UnboundPlace2ndDiscount = 0.8968;
            enterpriseEnv.FormulaTuning.UnboundPlace3rdDiscount = 0.7343;
            enterpriseEnv.FormulaTuning.StyleScoreTiltCap = 1.3823;
            enterpriseEnv.FormulaTuning.StylePrimaryFitDropPenalty = 6.5604;
            enterpriseEnv.FormulaTuning.StyleAdjReserveSynergyBonus = 0.0559;
            enterpriseEnv.FormulaTuning.StyleAdjReserveMismatchPenalty = 2.2443;
            enterpriseEnv.FormulaTuning.StyleExclBuildCostRatio = 0.5909;
            enterpriseEnv.FormulaTuning.ActiveStyleGoalMarginalScale = 0.2270;
            enterpriseEnv.FormulaTuning.ActiveStyleGoalCap = 10.4945;
            enterpriseEnv.FormulaTuning.StylePlanEngineUseRate = 0.6855;
            enterpriseEnv.FormulaTuning.StylePlanEngineUseCap = 2.7136;
            enterpriseEnv.FormulaTuning.StylePlanRepeatDiscount = 0.3900;
            enterpriseEnv.FormulaTuning.StylePlanRedeclareDiscount = 0.1669;
            enterpriseEnv.FormulaTuning.StylePlanMissedL2Discount = 0.3099;
            enterpriseEnv.FormulaTuning.StyleDeclareEngineRate = 0.5005;
            enterpriseEnv.FormulaTuning.StyleDeclareEngineCap = 12.5404;
            enterpriseEnv.FormulaTuning.StyleDeclareBeforeOverlayBonus = 7.2992;
            enterpriseEnv.FormulaTuning.WildcardMissingCellRatio = 0.4500;
            enterpriseEnv.FormulaTuning.RouteStanceUnrevRedWeight = 1.9619;
            enterpriseEnv.FormulaTuning.RouteStanceRivalCityPenalty = 3.0740;
            enterpriseEnv.FormulaTuning.RouteStanceRivalInfWeight = 1.2679;
            enterpriseEnv.FormulaTuning.RouteStanceSelfInRedBonus = 4.2454;
            enterpriseEnv.FormulaTuning.RouteStanceCrowdedRedCampBonus = 6.4003;
            enterpriseEnv.FormulaTuning.RouteStanceHighShardBonus = 7.2782;
            enterpriseEnv.FormulaTuning.RouteStanceMidShardBonus = 4.2012;
            enterpriseEnv.FormulaTuning.RouteStanceRichBoardCampBonus = 3.3334;
            enterpriseEnv.FormulaTuning.RouteStanceFullBoardRedBonus = 4.0000;
            enterpriseEnv.FormulaTuning.RouteStanceStyleCloseCampBonus = 1.8518;
            enterpriseEnv.FormulaTuning.RouteStanceCompositeRedBonus = 5.0714;
            enterpriseEnv.FormulaTuning.RouteStanceSmoothCampBonus = 7.4345;
            enterpriseEnv.FormulaTuning.RouteStancePoorCampPenalty = 4.1319;
            enterpriseEnv.FormulaTuning.RouteStanceSwitchHysteresis = 1.8134;
            enterpriseEnv.FormulaTuning.TempoCompositeRedApproachBoost = 5.4435;
            enterpriseEnv.FormulaTuning.TempoOutpostDispatchBonus = 3.6187;
            enterpriseEnv.FormulaTuning.RolePrefEarlyEcoBonus = 2.1304;
            enterpriseEnv.FormulaTuning.RolePrefLateGoldFinisherBonus = 5.8978;
            enterpriseEnv.FormulaTuning.Ar1HoldBaseEarly = 9.1399;
            enterpriseEnv.FormulaTuning.Ar1HoldBaseLate = 6.1669;
            enterpriseEnv.FormulaTuning.Ar1HoldNoEntSpecBonus = 8.0988;
            enterpriseEnv.FormulaTuning.Ar1HoldHighEntSpecBonus = 7.2374;
            enterpriseEnv.FormulaTuning.Ar1HoldAnyEntSpecBonus = 5.7780;
            enterpriseEnv.FormulaTuning.Ar1HoldConsumptionWaitBonus = 7.8947;
            enterpriseEnv.FormulaTuning.DefaultGoldReserveTarget = 20.5002;
            enterpriseEnv.FormulaTuning.EnterpriseOutletGoldReserveBase = 29.3175;
            enterpriseEnv.FormulaTuning.LiquidationOutletPressureBoost = 0.4097;
            enterpriseEnv.FormulaTuning.LiquidationNoOutletMult = 1.0290;
            enterpriseEnv.FormulaTuning.LiquidationPressureCap = 2.2020;
            enterpriseEnv.FormulaTuning.ScoreConversionBaseBoost = 2.6817;
            enterpriseEnv.FormulaTuning.ScoreConversionPressureSlope = 7.2048;
            enterpriseEnv.FormulaTuning.ScoreConversionRichOutletBonus = 1.9803;
            enterpriseEnv.FormulaTuning.OverflowActionFloor = 4.8452;
            enterpriseEnv.FormulaTuning.OverflowMarginalValueCap = 23.8042;
            enterpriseEnv.FormulaTuning.OpponentTiedRegionWeight = 0.1838;
            enterpriseEnv.FormulaTuning.EarlyShardScarcityUnitPremium = 1.6798;
            enterpriseEnv.FormulaTuning.InventoryOverflowDecayRate = 0.1888;
            enterpriseEnv.FormulaTuning.EndgameStepWeightR8OneActInOutlet = 0.2214;
            enterpriseEnv.FormulaTuning.EndgameStepWeightR8OneActExcess = 0.7665;
            enterpriseEnv.FormulaTuning.EndgameStepWeightR8TwoActInOutlet = 0.1358;
            enterpriseEnv.FormulaTuning.EndgameStepWeightR8TwoActExcess = 0.4910;
            enterpriseEnv.FormulaTuning.EndgameStepWeightR7Excess = 0.3424;
            enterpriseEnv.FormulaTuning.RemoveOwnObserverBaseRatio = 0.6793;
            enterpriseEnv.FormulaTuning.RemoveOwnObserverOddPairRatio = 0.8344;
            enterpriseEnv.FormulaTuning.RemoveOwnObserverR8EmptyRatio = 0.2780;
            enterpriseEnv.FormulaTuning.RemoveOwnObserverCleanupNetRatio = 0.4421;
            enterpriseEnv.FormulaTuning.RemoveOwnAbilityObserverRatio = 0.3345;
            enterpriseEnv.FormulaTuning.NextLevelEnterpriseOutletDiscount = 0.9917;
            enterpriseEnv.FormulaTuning.EnterpriseOutletActionCostRatio = 0.0001;
            enterpriseEnv.FormulaTuning.CityStyleOutletActionCostRatio = 0.3580;
            enterpriseEnv.FormulaTuning.GoldFinisherReserveFloorRatio = 0.8731;
            enterpriseEnv.FormulaTuning.StrategicBasicReserveFloorMult = 1.1917;
            enterpriseEnv.FormulaTuning.NearFacilityDeficitBoost = 1.4011;
            enterpriseEnv.FormulaTuning.NearFacilityDeficitBoostWithSub = 0.3373;
            enterpriseEnv.FormulaTuning.GoldSaturationCapScale = 0.9726;
            enterpriseEnv.FormulaTuning.BasicSaturationCapScale = 0.9078;
            enterpriseEnv.FormulaTuning.FuelOutletFloorPassThroughRatio = 1.0025;
            enterpriseEnv.FormulaTuning.FuelOutletFixedPartPremium = 1.1870;
            enterpriseEnv.FormulaTuning.FuelOutletGoldFloorCapMult = 2.6284;
            enterpriseEnv.FormulaTuning.FuelOutletBasicFloorCapMult = 1.4009;
            enterpriseEnv.FormulaTuning.EnterpriseSpecialAnchorRoundDiscount = 0.0594;
            enterpriseEnv.FormulaTuning.EnterpriseDepartmentMaxBlendWeight = 0.4459;
            enterpriseEnv.FormulaTuning.EnterpriseSpecialLevelBonus = 0.2531;
            enterpriseEnv.FormulaTuning.EnterpriseOfficeSpecialOverflowRatio = 0.3172;
            enterpriseEnv.FormulaTuning.EnterpriseFutureTriggersCap = 1.0019;
            enterpriseEnv.FormulaTuning.EnterpriseHighUpperPayoffThreshold = 12.3072;
            enterpriseEnv.FormulaTuning.EnterpriseMilestoneValueCap = 49.5226;
            enterpriseEnv.FormulaTuning.EnterpriseDelayedTriggerStepDecay = 0.1954;
            enterpriseEnv.FormulaTuning.EnterpriseOfficeExtraTriggerBonus = 0.2716;
            enterpriseEnv.FormulaTuning.EnterpriseSpecialComplementRatio = 0.2831;
            enterpriseEnv.FormulaTuning.EnterpriseStep4RelativeRatio = 0.6740;
            enterpriseEnv.FormulaTuning.EnterpriseStep5RelativeRatio = 0.6034;
            enterpriseEnv.FormulaTuning.EnterpriseUnreachableStepDiscount = 0.0002;
            enterpriseEnv.FormulaTuning.EnterpriseUpgradeFocusLateDecay = 0.5213;
            enterpriseEnv.FormulaTuning.EnterpriseSameTrackSpecialSatDecay = 0.6669;
            enterpriseEnv.FormulaTuning.EnterpriseDpStep2Base = 0.7129;
            enterpriseEnv.FormulaTuning.EnterpriseDpStep3Base = 0.5750;
            enterpriseEnv.FormulaTuning.EnterpriseDpStep4PlusBase = 0.7990;
            enterpriseEnv.FormulaTuning.EnterpriseEarlyOrderStep1Cap = 11.9439;
            enterpriseEnv.FormulaTuning.EnterpriseEmptyLv1OrderScale = 0.4976;
            enterpriseEnv.FormulaTuning.EnterpriseProgressionDeltaStepCap = 38.3827;
            enterpriseEnv.FormulaTuning.EnterpriseSharedPoolBaseBonus = 5.6559;
            enterpriseEnv.FormulaTuning.EnterpriseSharedPoolSoloPenalty = 5.0401;
            enterpriseEnv.FormulaTuning.EnterpriseFocusPairSynergyWeight = 0.1446;
            enterpriseEnv.FormulaTuning.EnterpriseUnlockedLevelTrackCredit = 8.6072;
            enterpriseEnv.FormulaTuning.T1EnterpriseSpecialLevelBonus = 2.6256;
            enterpriseEnv.FormulaTuning.T1MultiKeepExtraRoleSlope = 0.1272;
            enterpriseEnv.FormulaTuning.EnterpriseUpgradePrimaryFocusBonus = 0.9952;
            enterpriseEnv.FormulaTuning.EnterpriseUpgradeSecondaryFocusBonus = 0.0132;
            enterpriseEnv.FormulaTuning.EnterpriseAccelLv1UnlockBonus = 9.0375;
            enterpriseEnv.FormulaTuning.EnterpriseAccelLv2UnlockBonus = 4.0813;
            enterpriseEnv.FormulaTuning.RhineDeptRank2Discount = 0.8626;
            enterpriseEnv.FormulaTuning.RhineDeptRank3Discount = 0.2904;
            enterpriseEnv.FormulaTuning.EnterpriseUpgradeAllPlayersPenalty = 1.0695;
            enterpriseEnv.FormulaTuning.SwitchDepartmentValue = 4.5823;
            enterpriseEnv.FormulaTuning.PinnedPlacementStrandedRatio = 0.3974;
            enterpriseEnv.FormulaTuning.LostActionValueCap = 32.8195;
            enterpriseEnv.FormulaTuning.OpponentBenefitPenaltyRatio = 0.4800;
            enterpriseEnv.FormulaTuning.CityMoveRedExhaustedFactor = 0.0501;
            enterpriseEnv.FormulaTuning.CityMoveNoTargetFactor = 0.0500;
            enterpriseEnv.FormulaTuning.CityMoveAllRevealedFactor = 0.3715;
            enterpriseEnv.FormulaTuning.CityMoveWaiveCostBonus = 1.0157;
            enterpriseEnv.FormulaTuning.ExploreFlatMechanismValue = 7.0413;
            enterpriseEnv.FormulaTuning.CharacterDoubleUseGrantValue = 15.2048;
            enterpriseEnv.FormulaTuning.CityStyleLostChargePenalty = 7.1665;
            enterpriseEnv.FormulaTuning.CharacterCardToHandValue = 8.5295;
            enterpriseEnv.FormulaTuning.CarrierSupplyStarvationPenalty = 15.0906;
            enterpriseEnv.FormulaTuning.CubeCarrierDrainUnitPenalty = 5.0465;
            enterpriseEnv.FormulaTuning.SalePreviewIronRemWeight = 0.9609;
            enterpriseEnv.FormulaTuning.SalePreviewLateCap = 18.6034;
            enterpriseEnv.FormulaTuning.SalePreviewEarlyRemRatio = 0.4864;
            enterpriseEnv.FormulaTuning.BuildSpecDirectVpSlotScale = 0.0274;
            enterpriseEnv.FormulaTuning.BuildSpecEntryEffectEstimate = 8.7106;
            enterpriseEnv.FormulaTuning.BuildSpecDeckSearchBonus = 3.4120;
            enterpriseEnv.FormulaTuning.PersistentCharacterRoundSlope = 0.0334;
            enterpriseEnv.FormulaTuning.CharacterSecondaryModeWeight = 0.1565;
            enterpriseEnv.FormulaTuning.CharacterDoubleUseConsumeCost = 3.3467;
            enterpriseEnv.FormulaTuning.SameTurnUnlockHurdle = 15.1433;
            enterpriseEnv.FormulaTuning.SameTurnUnlockGainDiscount = 0.4552;
            enterpriseEnv.FormulaTuning.NegativeVpFacilityPenalty = 6.6723;
            enterpriseEnv.FormulaTuning.BuildScoreConvPrimaryMult = 0.6038;
            enterpriseEnv.FormulaTuning.BuildScoreConvSecondaryMult = 0.6381;
            enterpriseEnv.FormulaTuning.ExcessGoldRatioR6 = 0.4845;
            enterpriseEnv.FormulaTuning.ExcessGoldRatioR7 = 0.6639;
            enterpriseEnv.FormulaTuning.ExcessGoldRatioR8 = 1.0933;
            enterpriseEnv.FormulaTuning.ExcessGoldZeroVpDiscount = 0.0508;
            enterpriseEnv.FormulaTuning.OverlayDeclarableSlotPenalty = 13.2260;
            enterpriseEnv.FormulaTuning.OverlayReservedSlotPenalty = 0.0243;
            enterpriseEnv.FormulaTuning.Finite2UseSavePenalty = 2.0595;
            enterpriseEnv.FormulaTuning.Finite1UseSavePenalty = 6.8305;
            enterpriseEnv.FormulaTuning.MultiStyleSpecial2xBonus = 4.2514;
            enterpriseEnv.FormulaTuning.MultiStyleSpecial3xBonus = 4.4102;
            enterpriseEnv.FormulaTuning.SaleDeadGoldMult = 1.1671;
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
            enterpriseEnv.FormulaTuning.CompanyPlaceSharedContractMult = 0.7200;
            enterpriseEnv.FormulaTuning.CompanyPlaceProspectBase = 0.3000;
            enterpriseEnv.FormulaTuning.CompanyPlaceProspectSlope = 0.7000;
            enterpriseEnv.FormulaTuning.CompanyPlaceOppLeakScale = 0.3500;
            enterpriseEnv.FormulaTuning.CompanyPlaceFeedOppPenalty = 0.4500;
            enterpriseEnv.FormulaTuning.CompanyMoveActiveScale = 0.6500;
            enterpriseEnv.FormulaTuning.CompanyMoveProspectBase = 0.2000;
            enterpriseEnv.FormulaTuning.CompanyMoveProspectSlope = 0.4500;
            enterpriseEnv.FormulaTuning.CompanyMoveNoContractScale = 0.0500;
            enterpriseEnv.FormulaTuning.CompanyContractExpectedSelfLowLvAdd = 1.5000;
            enterpriseEnv.FormulaTuning.CompanyContractExpectedSelfHighLvAdd = 0.5000;
            enterpriseEnv.FormulaTuning.CompanyContractExpectedOppCoPlayAdd = 1.8000;
            enterpriseEnv.FormulaTuning.CompanyContractMarkerScaleBase = 0.2500;
            enterpriseEnv.FormulaTuning.CompanyContractMarkerScaleSlope = 0.1875;
            enterpriseEnv.FormulaTuning.CompanyContractMarkerScaleCap = 1.7500;
            enterpriseEnv.FormulaTuning.CompanyContractRaceBehind2Factor = 0.6000;
            enterpriseEnv.FormulaTuning.CompanyContractRaceBehind1Factor = 0.8500;
            enterpriseEnv.FormulaTuning.CompanyProspectWeightLv4 = 0.7000;
            enterpriseEnv.FormulaTuning.CompanyProspectWeightLv3 = 0.5000;
            enterpriseEnv.FormulaTuning.CompanyProspectWeightLv2 = 0.3500;
            enterpriseEnv.FormulaTuning.CompanyProspectWeightLv1 = 0.2500;
            enterpriseEnv.FormulaTuning.CompanyProspectWeightLv0 = 0.1500;
            enterpriseEnv.FormulaTuning.CompanyPairSetupAddWeight = 0.3500;
            enterpriseEnv.FormulaTuning.CompanyPairSetupRemoveWeight = 0.3000;
            enterpriseEnv.FormulaTuning.CompanyProspectRegionScale = 0.2500;
            enterpriseEnv.FormulaTuning.CompanyEarlyRoutePenalty = 0.1500;
            enterpriseEnv.FormulaTuning.CompanyDuplicateLocPenalty = 0.3500;
            enterpriseEnv.FormulaTuning.CompanyProspectHarvestScale = 0.5500;
            enterpriseEnv.FormulaTuning.CompanyMoveProspectFromLossScale = 0.4500;
            enterpriseEnv.FormulaTuning.CompanyRemoveUnownedProspectPenalty = 1.0000;
            enterpriseEnv.FormulaTuning.CompanyRemoveUnownedBasePenalty = 0.2500;
            enterpriseEnv.FormulaTuning.CompanyRemoveOppBaseScale = 0.5000;
            enterpriseEnv.FormulaTuning.CompanyReplaceSelfOwnedRetentionBonus = 1.0000;
            enterpriseEnv.FormulaTuning.CompanyReplaceOppTempoScale = 0.6000;
            enterpriseEnv.FormulaTuning.EntranceRedDistWeight = 6.8399;
            enterpriseEnv.FormulaTuning.EntranceForwardExitWeight = 2.7758;
            enterpriseEnv.FormulaTuning.EntranceYellowAdjWeight = 1.0798;
            enterpriseEnv.FormulaTuning.EntranceHubDegreeWeight = 0.3793;
            enterpriseEnv.FormulaTuning.EntranceSameRegionRivalPenalty = 3.4730;
            enterpriseEnv.FormulaTuning.EntranceAdjRivalPenalty = 1.2348;
            enterpriseEnv.FormulaTuning.EntranceSharedExitRivalPenalty = 3.1242;
            enterpriseEnv.FormulaTuning.EntranceTwoHopRivalPenalty = 1.0667;
            enterpriseEnv.FormulaTuning.EntranceRivalOrderThreatScale = 0.2198;
            enterpriseEnv.FormulaTuning.EntranceOrderRedBiasSlope = 0.8574;
            enterpriseEnv.FormulaTuning.EntranceOrderHubBiasSlope = 0.8880;
            enterpriseEnv.FormulaTuning.EntranceOrderAvoidRivalSlope = 2.4703;
            enterpriseEnv.FormulaTuning.EntranceEntRouteBiasScale = 0.4152;
            enterpriseEnv.FormulaTuning.EntranceTableEntRedScale = 0.4343;
            enterpriseEnv.FormulaTuning.EntranceTableEntCrowdScale = 0.5515;
            enterpriseEnv.FormulaTuning.EntranceRivalEntThreatScale = 0.0227;
            enterpriseEnv.FormulaTuning.EntranceTableStyleRedScale = 0.0520;
            enterpriseEnv.FormulaTuning.EntranceTableStyleFlankScale = 0.2227;
            enterpriseEnv.FormulaTuning.EntranceStyleReqFlankWeight = 1.5601;
            enterpriseEnv.FormulaTuning.EntranceFacAffordRedWeight = -0.8308;
            enterpriseEnv.FormulaTuning.EntranceFacAffordFlankWeight = 0.8086;
            enterpriseEnv.FormulaTuning.EntranceFacStyleSynRedWeight = -1.3373;
            enterpriseEnv.FormulaTuning.EntranceFacStyleSynFlankWeight = 1.4585;
            enterpriseEnv.FormulaTuning.EntranceFacEntryRedWeight = -0.1355;
            enterpriseEnv.FormulaTuning.EntranceFacBasicDemandYellowWeight = 2.7746;
            enterpriseEnv.FormulaTuning.EntrepreneurEntranceRedRushScale = 1.0000;
            enterpriseEnv.FormulaTuning.EntrepreneurEntranceFlankScale = 1.0000;
            enterpriseEnv.FormulaTuning.EntranceRivalEpCorridorScale = 0.1500;
            enterpriseEnv.FormulaTuning.EntranceRivalEpNeighborScale = 0.2000;
            enterpriseEnv.FormulaTuning.CustomEndgameBlendSlope = 0.2578;
            enterpriseEnv.FormulaTuning.CustomEndgameBlendCap = 0.6512;
            enterpriseEnv.FormulaTuning.NoOutletGoldSaturationScale = 0.6426;
            enterpriseEnv.FormulaTuning.EnterpriseImmediateAccelTempoWeight = 0.3484;
            enterpriseEnv.FormulaTuning.HarvestTollPotentialWeight = 0.6598;
            enterpriseEnv.FormulaTuning.HarvestTollCliffRampRatio = 0.1393;
            enterpriseEnv.FormulaTuning.HarvestTollNextRoundDiscount = 0.4601;
            enterpriseEnv.FormulaTuning.RouteOwnActiveSavingScale = 1.7039;
            enterpriseEnv.FormulaTuning.RouteMultiMineSavingBoost = 1.2585;
            enterpriseEnv.FormulaTuning.RouteDenyOppTollFactor = 0.5630;
            enterpriseEnv.FormulaTuning.RouteOppActiveTollScale = 1.2548;
            enterpriseEnv.FormulaTuning.RouteSharedOwnerDenomBias = 2.3690;
            enterpriseEnv.FormulaTuning.RouteMultiHopTollCertainty = 0.6441;
            enterpriseEnv.FormulaTuning.RouteSpecSelfTrafficScale = 0.2066;
            enterpriseEnv.FormulaTuning.RouteSpecOppForwardScale = 0.4369;
            enterpriseEnv.FormulaTuning.RouteSpecOppSideScale = 0.1232;
            enterpriseEnv.FormulaTuning.LocationFreeRouteHarvestBonus = 1.1416;
            enterpriseEnv.FormulaTuning.LocationEstTollCostDiscount = 0.5025;
            enterpriseEnv.FormulaTuning.EnterpriseEarlyOrderStep2Cap = 4.4668;
            enterpriseEnv.FormulaTuning.EnterpriseEarlyOrderStep2Ratio = 0.5581;
            enterpriseEnv.FormulaTuning.EnterpriseEarlyGenericUpgradeBonus = 4.3418;
            enterpriseEnv.FormulaTuning.EnterpriseHandSpecialAccelBonus = 8.1362;
            enterpriseEnv.FormulaTuning.EnterpriseBudgetSingleFaceProb = 0.8349;
            enterpriseEnv.FormulaTuning.EnterpriseBudgetPersistUpgFactor = 0.6747;
            enterpriseEnv.FormulaTuning.EnterpriseBudgetStyleUpgFactor = 0.9451;
            enterpriseEnv.FormulaTuning.EnterpriseBudgetSpecialTrigFactor = 0.4296;
            enterpriseEnv.FormulaTuning.LiquidationEarlyRoundSlope = 0.3149;
            enterpriseEnv.FormulaTuning.LiquidationOutletBasicThreshold = 13.3429;
            enterpriseEnv.FormulaTuning.LiquidationNoOutletBasicThreshold = 21.4250;
            enterpriseEnv.FormulaTuning.LiquidationEndgameRemainderPressure = 0.5651;
            enterpriseEnv.FormulaTuning.BuildGoldReserveWithOutlet = 25.2204;
            enterpriseEnv.FormulaTuning.BuildGoldReserveNoOutlet = 14.2178;
            enterpriseEnv.FormulaTuning.BuildEarlySurplusGoldRatioCap = 0.4247;
            enterpriseEnv.FormulaTuning.Finite2UseSaveNetThreshold = 16.8684;
            enterpriseEnv.FormulaTuning.Finite1UseSaveNetThreshold = 18.6600;
            enterpriseEnv.FormulaTuning.DispatchTimeCurveEarlyScale = 1.5000;
            enterpriseEnv.FormulaTuning.DispatchTimeCurveR7Scale = 0.4500;
            enterpriseEnv.FormulaTuning.EntranceFacAffordNormDenom = 25.3048;
            enterpriseEnv.FormulaTuning.EntranceFacStyleSynMult = 1.6012;
            enterpriseEnv.FormulaTuning.EntranceStyleRouteToRedWeight = 0.2016;
            enterpriseEnv.FormulaTuning.EntranceStyleTempoToFlankWeight = 0.1947;
            enterpriseEnv.FormulaTuning.EntranceFlankToNeighborThreat = 0.1541;
            enterpriseEnv.FormulaTuning.EnterprisePrimaryBlendWeight = 0.5706;
            enterpriseEnv.FormulaTuning.EnterpriseLateGoldR4LeadIn = 0.5289;
            enterpriseEnv.EnterpriseStrategyProfiles["default"] = new EnterpriseStrategyOverlay { EnterpriseId = "default" };
            enterpriseEnv.EnterpriseStrategyProfiles["enterprise.blacksteel"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.blacksteel", DraftPreferenceBias = 0.9777, UpgradeFocusBias = 4.0527, SpecialPriorityMult = 1.4300, LateGoldCurveDelta = -0.0034, BasicResourceCurveDelta = 0.4228, FacilityBuildDriveDelta = -9.4004, RouteRedZoneBiasDelta = -2.9632, SaleAggressionMult = 1.1368, EntranceRedRushBias = -2.0078, EntranceFlankAloneBias = -0.4777 };
            enterpriseEnv.EnterpriseStrategyProfiles["enterprise.fussen_bank"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.fussen_bank", DraftPreferenceBias = 7.8753, UpgradeFocusBias = 2.6190, SpecialPriorityMult = 0.6240, LateGoldCurveDelta = 0.4769, BasicResourceCurveDelta = 0.4884, FacilityBuildDriveDelta = 0.0234, RouteRedZoneBiasDelta = -2.1305, SaleAggressionMult = 2.2297, EntranceRedRushBias = 2.5610, EntranceFlankAloneBias = -0.1639 };
            enterpriseEnv.EnterpriseStrategyProfiles["enterprise.hyde_brothers"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.hyde_brothers", DraftPreferenceBias = -11.9186, UpgradeFocusBias = -3.6035, SpecialPriorityMult = 1.4531, LateGoldCurveDelta = -0.5332, BasicResourceCurveDelta = 0.1652, FacilityBuildDriveDelta = -1.5458, RouteRedZoneBiasDelta = -7.3955, SaleAggressionMult = 1.4646, EntranceRedRushBias = 1.1968, EntranceFlankAloneBias = -1.7586 };
            enterpriseEnv.EnterpriseStrategyProfiles["enterprise.mama_johns"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.mama_johns", DraftPreferenceBias = 2.8557, UpgradeFocusBias = -0.0088, SpecialPriorityMult = 1.1263, LateGoldCurveDelta = 1.4285, BasicResourceCurveDelta = -0.0424, FacilityBuildDriveDelta = -5.9403, RouteRedZoneBiasDelta = -0.5213, SaleAggressionMult = 1.7840, EntranceRedRushBias = -1.1141, EntranceFlankAloneBias = -0.3583 };
            enterpriseEnv.EnterpriseStrategyProfiles["enterprise.raythean"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.raythean", DraftPreferenceBias = 5.9173, UpgradeFocusBias = 0.2996, SpecialPriorityMult = 0.8765, LateGoldCurveDelta = 0.1451, BasicResourceCurveDelta = -0.0014, FacilityBuildDriveDelta = -2.4171, RouteRedZoneBiasDelta = 0.5876, SaleAggressionMult = 0.6136, EntranceRedRushBias = -1.4237, EntranceFlankAloneBias = -1.4246 };
            enterpriseEnv.EnterpriseStrategyProfiles["enterprise.rhine_lab"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.rhine_lab", DraftPreferenceBias = 1.9478, UpgradeFocusBias = -2.7029, SpecialPriorityMult = 1.1490, LateGoldCurveDelta = 0.7283, BasicResourceCurveDelta = 0.3139, FacilityBuildDriveDelta = 1.5667, RouteRedZoneBiasDelta = 0.8270, SaleAggressionMult = 0.8801, EntranceRedRushBias = -0.2766, EntranceFlankAloneBias = -0.0928 };
            enterpriseEnv.EnterpriseStrategyProfiles["enterprise.rhodes_island"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.rhodes_island", DraftPreferenceBias = 7.2341, UpgradeFocusBias = -3.7722, SpecialPriorityMult = 0.3005, LateGoldCurveDelta = 0.1390, BasicResourceCurveDelta = -0.3981, FacilityBuildDriveDelta = 1.6488, RouteRedZoneBiasDelta = 3.3981, SaleAggressionMult = 0.9755, EntranceRedRushBias = 5.5981, EntranceFlankAloneBias = 3.4728 };
            enterpriseEnv.EnterpriseStrategyProfiles["enterprise.rim_billiton"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.rim_billiton", DraftPreferenceBias = -11.3749, UpgradeFocusBias = -2.6942, SpecialPriorityMult = 0.3000, LateGoldCurveDelta = -0.4268, BasicResourceCurveDelta = -0.3439, FacilityBuildDriveDelta = -6.0999, RouteRedZoneBiasDelta = -2.1862, SaleAggressionMult = 0.8020, EntranceRedRushBias = 1.1812, EntranceFlankAloneBias = 1.2225 };
            enterpriseEnv.EnterprisePairSynergies["enterprise.blacksteel|enterprise.fussen_bank"] = -0.5827;
            enterpriseEnv.EnterprisePairSynergies["enterprise.blacksteel|enterprise.hyde_brothers"] = 0.5329;
            enterpriseEnv.EnterprisePairSynergies["enterprise.blacksteel|enterprise.mama_johns"] = 1.4129;
            enterpriseEnv.EnterprisePairSynergies["enterprise.blacksteel|enterprise.raythean"] = -8.4515;
            enterpriseEnv.EnterprisePairSynergies["enterprise.blacksteel|enterprise.rhine_lab"] = 7.4464;
            enterpriseEnv.EnterprisePairSynergies["enterprise.blacksteel|enterprise.rhodes_island"] = -4.3079;
            enterpriseEnv.EnterprisePairSynergies["enterprise.blacksteel|enterprise.rim_billiton"] = 1.0080;
            enterpriseEnv.EnterprisePairSynergies["enterprise.fussen_bank|enterprise.hyde_brothers"] = -3.1312;
            enterpriseEnv.EnterprisePairSynergies["enterprise.fussen_bank|enterprise.mama_johns"] = -4.5660;
            enterpriseEnv.EnterprisePairSynergies["enterprise.fussen_bank|enterprise.raythean"] = 8.0472;
            enterpriseEnv.EnterprisePairSynergies["enterprise.fussen_bank|enterprise.rhine_lab"] = -1.9166;
            enterpriseEnv.EnterprisePairSynergies["enterprise.fussen_bank|enterprise.rhodes_island"] = -0.7629;
            enterpriseEnv.EnterprisePairSynergies["enterprise.fussen_bank|enterprise.rim_billiton"] = -7.2677;
            enterpriseEnv.EnterprisePairSynergies["enterprise.hyde_brothers|enterprise.mama_johns"] = -6.3350;
            enterpriseEnv.EnterprisePairSynergies["enterprise.hyde_brothers|enterprise.raythean"] = 3.9242;
            enterpriseEnv.EnterprisePairSynergies["enterprise.hyde_brothers|enterprise.rhine_lab"] = 6.6427;
            enterpriseEnv.EnterprisePairSynergies["enterprise.hyde_brothers|enterprise.rhodes_island"] = 1.1762;
            enterpriseEnv.EnterprisePairSynergies["enterprise.hyde_brothers|enterprise.rim_billiton"] = 4.3497;
            enterpriseEnv.EnterprisePairSynergies["enterprise.mama_johns|enterprise.raythean"] = -2.4216;
            enterpriseEnv.EnterprisePairSynergies["enterprise.mama_johns|enterprise.rhine_lab"] = 8.9583;
            enterpriseEnv.EnterprisePairSynergies["enterprise.mama_johns|enterprise.rhodes_island"] = 0.1013;
            enterpriseEnv.EnterprisePairSynergies["enterprise.mama_johns|enterprise.rim_billiton"] = 3.7317;
            enterpriseEnv.EnterprisePairSynergies["enterprise.raythean|enterprise.rhine_lab"] = -3.5239;
            enterpriseEnv.EnterprisePairSynergies["enterprise.raythean|enterprise.rhodes_island"] = -1.4728;
            enterpriseEnv.EnterprisePairSynergies["enterprise.raythean|enterprise.rim_billiton"] = -5.4273;
            enterpriseEnv.EnterprisePairSynergies["enterprise.rhine_lab|enterprise.rhodes_island"] = -4.8459;
            enterpriseEnv.EnterprisePairSynergies["enterprise.rhine_lab|enterprise.rim_billiton"] = -2.4450;
            enterpriseEnv.EnterprisePairSynergies["enterprise.rhodes_island|enterprise.rim_billiton"] = -3.3928;
            enterpriseEnv.CityStyleStrategyProfiles["default"] = new CityStyleStrategyOverlay { CityStyleId = "default" };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_city_construction_frontier"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_city_construction_frontier", TargetPlanPriorityBias = 2.4087, DeclarationUrgencyMult = 0.6451, SpecialActionPriorityMult = 0.3242, BoardBuildTempoDelta = 12.6485, RouteRedZoneBiasDelta = -2.8858, EntranceRedRushBias = -0.0913, EntranceFlankAloneBias = 0.6457 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_composite_power_system"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_composite_power_system", TargetPlanPriorityBias = -9.7018, DeclarationUrgencyMult = 0.9020, SpecialActionPriorityMult = 0.6229, BoardBuildTempoDelta = -1.3985, RouteRedZoneBiasDelta = 13.8742, EntranceRedRushBias = 0.4385, EntranceFlankAloneBias = 2.2146 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_core_commercial_area"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_core_commercial_area", TargetPlanPriorityBias = -7.2334, DeclarationUrgencyMult = 2.1204, SpecialActionPriorityMult = 0.4560, BoardBuildTempoDelta = -8.2785, RouteRedZoneBiasDelta = -4.5824, EntranceRedRushBias = 0.5634, EntranceFlankAloneBias = 0.2290 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_efficient_mobile_management_system"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_efficient_mobile_management_system", TargetPlanPriorityBias = 2.2014, DeclarationUrgencyMult = 1.3618, SpecialActionPriorityMult = 0.4293, BoardBuildTempoDelta = -4.1500, RouteRedZoneBiasDelta = 2.5378, EntranceRedRushBias = -0.0454, EntranceFlankAloneBias = -0.7441 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_large_enterprise_park"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_large_enterprise_park", TargetPlanPriorityBias = 3.9316, DeclarationUrgencyMult = 0.3008, SpecialActionPriorityMult = 0.6702, BoardBuildTempoDelta = -1.7075, RouteRedZoneBiasDelta = 7.9294, EntranceRedRushBias = 0.7740, EntranceFlankAloneBias = 0.4972 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_material_relay_station"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_material_relay_station", TargetPlanPriorityBias = -12.6269, DeclarationUrgencyMult = 0.6308, SpecialActionPriorityMult = 2.0078, BoardBuildTempoDelta = 6.2759, RouteRedZoneBiasDelta = -0.6662, EntranceRedRushBias = 3.3795, EntranceFlankAloneBias = -2.7056 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_military_industrial_area"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_military_industrial_area", TargetPlanPriorityBias = -3.3894, DeclarationUrgencyMult = 1.9676, SpecialActionPriorityMult = 1.1143, BoardBuildTempoDelta = -1.5154, RouteRedZoneBiasDelta = -2.4155, EntranceRedRushBias = 1.7294, EntranceFlankAloneBias = 3.1173 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_mobilization_support_system"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_mobilization_support_system", TargetPlanPriorityBias = -3.4092, DeclarationUrgencyMult = 0.4549, SpecialActionPriorityMult = 0.6234, BoardBuildTempoDelta = -5.5126, RouteRedZoneBiasDelta = -1.5685, EntranceRedRushBias = 0.3368, EntranceFlankAloneBias = -2.4550 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_pioneer_command_hub"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_pioneer_command_hub", TargetPlanPriorityBias = 4.9179, DeclarationUrgencyMult = 1.0741, SpecialActionPriorityMult = 0.5611, BoardBuildTempoDelta = -9.4791, RouteRedZoneBiasDelta = -5.3749, EntranceRedRushBias = -0.6132, EntranceFlankAloneBias = 0.5615 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_pioneer_outpost"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_pioneer_outpost", TargetPlanPriorityBias = 9.8995, DeclarationUrgencyMult = 0.5365, SpecialActionPriorityMult = 0.8779, BoardBuildTempoDelta = -2.2099, RouteRedZoneBiasDelta = 2.1223, EntranceRedRushBias = 1.7010, EntranceFlankAloneBias = -0.3460 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_security_district"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_security_district", TargetPlanPriorityBias = -7.4529, DeclarationUrgencyMult = 1.2601, SpecialActionPriorityMult = 1.2359, BoardBuildTempoDelta = -2.5402, RouteRedZoneBiasDelta = -7.9123, EntranceRedRushBias = 1.1651, EntranceFlankAloneBias = 0.5391 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_source_stone_industrial_hub"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_source_stone_industrial_hub", TargetPlanPriorityBias = -1.0218, DeclarationUrgencyMult = 0.3131, SpecialActionPriorityMult = 1.4112, BoardBuildTempoDelta = 3.1408, RouteRedZoneBiasDelta = 2.6531, EntranceRedRushBias = -0.6653, EntranceFlankAloneBias = 0.0735 };
        }

        /// <summary>12-26 20h MCL-ES 优胜 A_ema (高分经营：4S全桌均分36.21, 1v3池胜率40.3%)</summary>
        private static void PopulateEnterpriseFarming1226Aema(RuleEnvironmentProfile enterpriseEnv)
        {
            if (enterpriseEnv == null) return;
            enterpriseEnv.RoundConversionCurves[AssetValueKind.GoldVoucher] = new[] { 0.2675, 0.5061, 0.5058, -0.7437, 0.2818, 0.0871, -0.9417, -0.9500 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.Originium] = new[] { 0.0876, 0.5264, -0.3333, -0.2923, -0.8281, -0.3910, -0.4578, 0.0226 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.OriginiumShard] = new[] { 0.7904, 0.5244, 0.4178, 0.1983, -0.5580, 0.0897, -0.6415, -0.9303 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.Iron] = new[] { -0.3422, -0.4707, -0.3549, 0.4260, -0.9492, -0.0705, -0.5228, -0.2950 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.PureOriginium] = new[] { 1.4154, 0.9113, -0.2811, 0.8507, 1.1925, 0.7634, 0.5238, 0.9469 };
            enterpriseEnv.RoundConversionCurves[AssetValueKind.Score] = new[] { 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000, 0.0000 };
            enterpriseEnv.EffectRoundCurves["action.main"] = new[] { 0.1455, -0.8291, -0.1384, 0.4741, -0.0872, -0.9153, 0.2788, 0.2325 };
            enterpriseEnv.EffectRoundCurves["card.discard_hand"] = new[] { 0.3334, -0.3778, -0.6447, -0.0380, -0.1857, 0.0527, -0.1047, 0.1230 };
            enterpriseEnv.EffectRoundCurves["card.remove_marker"] = new[] { -0.1607, 0.2021, 0.4790, -0.1693, 0.1141, 0.9148, -0.3323, -0.9101 };
            enterpriseEnv.EffectRoundCurves["character.cover"] = new[] { 0.0538, 0.8977, -0.2139, -0.0636, -0.0137, -0.0467, 0.9825, -0.2815 };
            enterpriseEnv.EffectRoundCurves["city.move"] = new[] { 0.4940, -0.0557, -0.4776, -0.1991, 0.0830, -0.3582, 0.2689, -0.3603 };
            enterpriseEnv.EffectRoundCurves["enterprise.special"] = new[] { 0.3890, -0.3971, -0.2581, -0.6078, -0.4632, -0.8029, -0.2764, 0.2069 };
            enterpriseEnv.EffectRoundCurves["enterprise.upgrade"] = new[] { 0.3200, 0.5819, 0.3342, 0.6562, -0.0769, 0.1714, 0.5842, 1.0502 };
            enterpriseEnv.EffectRoundCurves["event.green"] = new[] { 0.3382, -0.3302, -0.1692, -0.9992, -0.1038, 0.3513, -0.0169, -0.6268 };
            enterpriseEnv.EffectRoundCurves["event.red"] = new[] { -0.3887, 0.2453, -0.4443, 0.4951, 0.0808, 1.0044, -0.4592, 0.2258 };
            enterpriseEnv.EffectRoundCurves["event.yellow"] = new[] { 0.6290, -0.0169, -0.3354, 0.6576, 0.5394, -0.5912, 0.1085, -0.4904 };
            enterpriseEnv.EffectRoundCurves["facility.build"] = new[] { -0.3928, -0.3924, -0.0564, -0.9252, 0.3939, 0.0186, -0.2629, -0.4303 };
            enterpriseEnv.EffectRoundCurves["influence.move"] = new[] { 0.1640, -0.0808, -0.1628, 0.1587, -0.5376, -0.3687, 0.3553, 0.4474 };
            enterpriseEnv.EffectRoundCurves["influence.place"] = new[] { -0.0051, 0.2066, 0.1381, -0.1747, 0.1020, 0.0720, 0.6206, 0.4150 };
            enterpriseEnv.EffectRoundCurves["influence.remove"] = new[] { 0.1135, 0.0753, 0.5838, 0.2148, -0.4695, -0.2305, 1.0866, 0.0234 };
            enterpriseEnv.EffectRoundCurves["influence.remove_own"] = new[] { 0.5616, -1.0000, -0.0159, 0.4606, -0.7113, -0.3723, -0.5102, -0.2947 };
            enterpriseEnv.EffectRoundCurves["influence.replace"] = new[] { 0.2300, -0.0199, 0.2772, 0.5387, 0.8535, 0.2421, 0.0042, 0.2365 };
            enterpriseEnv.EffectRoundCurves["location.harvest"] = new[] { -0.3832, 0.3081, -0.1014, 0.5472, 0.4243, 0.4058, 0.2085, 0.4110 };
            enterpriseEnv.EffectRoundCurves["reward.contract"] = new[] { -1.0000, -0.6019, 0.4583, 0.0461, 0.3071, 0.2822, 0.1119, 0.2848 };
            enterpriseEnv.Ar1CharacterHoldThresholdScale = 1.4536;
            enterpriseEnv.RedZoneOverlay.ActionOpportunityCostScale = 1.0659;
            enterpriseEnv.RedZoneOverlay.RedZoneApproachPotential = 13.9064;
            enterpriseEnv.RedZoneOverlay.RedZoneEntryBonus = 17.4350;
            enterpriseEnv.RedZoneOverlay.CityMoveBaseBonus = 7.8833;
            enterpriseEnv.RedZoneOverlay.UnrevealedCityMoveEventScale = 1.5685;
            enterpriseEnv.RedZoneOverlay.HarvestSpatialScale = 0.5796;
            enterpriseEnv.RedZoneOverlay.RegionControlScale = 1.1067;
            enterpriseEnv.RedZoneOverlay.CityStyleGapScale = 0.3557;
            enterpriseEnv.RedZoneOverlay.BuildFacilityBoardProgressBonus = 5.2407;
            enterpriseEnv.RedZoneOverlay.SpecialActionScale = 0.9355;
            enterpriseEnv.CampOverlay.ActionOpportunityCostScale = 1.5315;
            enterpriseEnv.CampOverlay.RedZoneApproachPotential = 3.0892;
            enterpriseEnv.CampOverlay.RedZoneEntryBonus = 7.7947;
            enterpriseEnv.CampOverlay.CityMoveBaseBonus = 3.9526;
            enterpriseEnv.CampOverlay.UnrevealedCityMoveEventScale = 2.5200;
            enterpriseEnv.CampOverlay.HarvestSpatialScale = 0.5460;
            enterpriseEnv.CampOverlay.RegionControlScale = 1.4433;
            enterpriseEnv.CampOverlay.CityStyleGapScale = 1.2613;
            enterpriseEnv.CampOverlay.BuildFacilityBoardProgressBonus = 6.6697;
            enterpriseEnv.CampOverlay.SpecialActionScale = 1.6533;
            enterpriseEnv.StrategicTuning.RouteStanceRedZoneBias = -3.3458;
            enterpriseEnv.StrategicTuning.StyleCellPenalty = 4.4114;
            enterpriseEnv.StrategicTuning.WildcardStyleCellPenalty = 4.2000;
            enterpriseEnv.StrategicTuning.WildcardHighStyleBonus = 4.0000;
            enterpriseEnv.StrategicTuning.WildcardBuildBonusEarly = 9.0000;
            enterpriseEnv.StrategicTuning.WildcardBuildBonusLate = 5.0000;
            enterpriseEnv.StrategicTuning.WildcardRetireSlotBonus = 4.0000;
            enterpriseEnv.StrategicTuning.DispatchExpectedUsesScale = 1.0000;
            enterpriseEnv.StrategicTuning.ReservationWeightScale = 1.9979;
            enterpriseEnv.StrategicTuning.LiquidationPressureScale = 1.0041;
            enterpriseEnv.StrategicTuning.ScoreConversionScale = 0.8539;
            enterpriseEnv.StrategicTuning.EnterpriseCoopBonusScale = 1.5937;
            enterpriseEnv.StrategicTuning.RemoveOwnSynergyScale = 1.2333;
            enterpriseEnv.FormulaTuning.OpponentHarmWeight = 0.4979;
            enterpriseEnv.FormulaTuning.RegionEarlyWeight = 0.5621;
            enterpriseEnv.FormulaTuning.RegionAbandonDeficit = 2.0342;
            enterpriseEnv.FormulaTuning.RegionSafeLead = 2.4966;
            enterpriseEnv.FormulaTuning.RegionRoundExponent = 1.1826;
            enterpriseEnv.FormulaTuning.RegionLeadScaleBase = 0.7102;
            enterpriseEnv.FormulaTuning.RegionLeadScaleDecay = 0.2816;
            enterpriseEnv.FormulaTuning.RegionWinTieBaseProb = 0.2185;
            enterpriseEnv.FormulaTuning.RegionWinTieDecay = 0.0955;
            enterpriseEnv.FormulaTuning.RegionTieProbBase = 0.1730;
            enterpriseEnv.FormulaTuning.RegionTieProbDecay = 0.1153;
            enterpriseEnv.FormulaTuning.RegionDeficitProbBase = 0.1537;
            enterpriseEnv.FormulaTuning.RegionDeficitExponent = 1.7280;
            enterpriseEnv.FormulaTuning.RedZoneLocationHarvestMult = 1.1854;
            enterpriseEnv.FormulaTuning.OuterZoneLocationHarvestMult = 0.1011;
            enterpriseEnv.FormulaTuning.HarvestBaseOffset = 0.9389;
            enterpriseEnv.FormulaTuning.HarvestPerRoundSlope = 0.5288;
            enterpriseEnv.FormulaTuning.HarvestHorizonCap = 3.8100;
            enterpriseEnv.FormulaTuning.HarvestSlotScale = 0.3470;
            enterpriseEnv.FormulaTuning.ExploreFutureYieldScale = 0.5840;
            enterpriseEnv.FormulaTuning.UnrevealedRedExpectedUnits = 2.2971;
            enterpriseEnv.FormulaTuning.UnrevealedYellowExpectedUnits = 1.6339;
            enterpriseEnv.FormulaTuning.UnrevealedGreenExpectedUnits = 1.8812;
            enterpriseEnv.FormulaTuning.CityDestSelfWeight = 0.7381;
            enterpriseEnv.FormulaTuning.CityDestAdjWeight = 0.2428;
            enterpriseEnv.FormulaTuning.CityDestHorizonOffset = 1.3161;
            enterpriseEnv.FormulaTuning.CityDestHorizonSlope = 0.0500;
            enterpriseEnv.FormulaTuning.CityDestHorizonCap = 4.4090;
            enterpriseEnv.FormulaTuning.CityDepartureRetentionRatio = 0.1362;
            enterpriseEnv.FormulaTuning.RedApproachRampR1 = 0.4080;
            enterpriseEnv.FormulaTuning.RedApproachRampR2 = 0.5970;
            enterpriseEnv.FormulaTuning.RedApproachRampR3 = 0.8290;
            enterpriseEnv.FormulaTuning.RedEntryRampR4 = 0.4380;
            enterpriseEnv.FormulaTuning.RedEntryRampR5 = 0.8679;
            enterpriseEnv.FormulaTuning.RedEntryRampR6 = 0.6922;
            enterpriseEnv.FormulaTuning.RedEntryInnerUnrevealedRatio = 0.5975;
            enterpriseEnv.FormulaTuning.TwoHopSecondMoveDiscount = 0.5982;
            enterpriseEnv.FormulaTuning.RouteOwnCityTrafficWeight = 2.6030;
            enterpriseEnv.FormulaTuning.RouteOppCityTrafficWeight = 1.2829;
            enterpriseEnv.FormulaTuning.RouteHorizonOffset = 0.3817;
            enterpriseEnv.FormulaTuning.RouteHorizonSlope = 0.4620;
            enterpriseEnv.FormulaTuning.RouteHorizonCap = 1.6480;
            enterpriseEnv.FormulaTuning.SlotOwnCityFootPenalty = 5.0982;
            enterpriseEnv.FormulaTuning.SlotDuplicateOwnPenalty = 4.7149;
            enterpriseEnv.FormulaTuning.MoveOwnFromHarvestLossRatio = 0.4880;
            enterpriseEnv.FormulaTuning.MoveOppHarvestSwingScale = 0.2855;
            enterpriseEnv.FormulaTuning.ReplaceOwnSlotPenalty = 5.8005;
            enterpriseEnv.FormulaTuning.ReplaceOppHarvestBonusRatio = 0.2694;
            enterpriseEnv.FormulaTuning.ReplaceTempoFlatBonus = 1.7663;
            enterpriseEnv.FormulaTuning.RemoveOwnHarvestLossRatio = 0.9055;
            enterpriseEnv.FormulaTuning.RemoveOwnBasePenalty = 10.9676;
            enterpriseEnv.FormulaTuning.RemoveOwnDuplicatePenalty = 4.3451;
            enterpriseEnv.FormulaTuning.RemoveOppBaseBonus = 0.4427;
            enterpriseEnv.FormulaTuning.RemoveOppLocResourceScale = 0.1851;
            enterpriseEnv.FormulaTuning.RemoveOppRouteScale = 0.6436;
            enterpriseEnv.FormulaTuning.StyleGapBaseUnit = 8.5590;
            enterpriseEnv.FormulaTuning.StylePrimaryDirectionMult = 0.9766;
            enterpriseEnv.FormulaTuning.StyleScoreTiltBase = 0.4496;
            enterpriseEnv.FormulaTuning.StyleScoreTiltSlope = 0.0000;
            enterpriseEnv.FormulaTuning.StyleImmediateScoreMult = 7.0863;
            enterpriseEnv.FormulaTuning.StyleImmediateFlatBonus = 7.6073;
            enterpriseEnv.FormulaTuning.StyleMultiDeclareMult = 1.2064;
            enterpriseEnv.FormulaTuning.StyleReservedSlotImproveBonus = 2.8907;
            enterpriseEnv.FormulaTuning.StyleReservedSlotProtectPenalty = 6.1575;
            enterpriseEnv.FormulaTuning.PrimaryStyleActionBonus = 13.2368;
            enterpriseEnv.FormulaTuning.MainActionOpportunityBaseCost = 3.7724;
            enterpriseEnv.FormulaTuning.LostActionValueMultiplier = 1.0132;
            enterpriseEnv.FormulaTuning.DelayedRemoveRentalBonusEarly = 1.9811;
            enterpriseEnv.FormulaTuning.DelayedRemoveRentalBonusLate = 4.6907;
            enterpriseEnv.FormulaTuning.RelationLambda = 3.6372;
            enterpriseEnv.FormulaTuning.RelationHalfScale = 28.3715;
            enterpriseEnv.FormulaTuning.RelationClampLimit = 13.7253;
            enterpriseEnv.FormulaTuning.SaleLiqWithOutletRate = 0.5594;
            enterpriseEnv.FormulaTuning.SaleLiqWithOutletCap = 11.3917;
            enterpriseEnv.FormulaTuning.SaleLiqNoOutletRate = 0.2315;
            enterpriseEnv.FormulaTuning.SaleLiqNoOutletCap = 6.6975;
            enterpriseEnv.FormulaTuning.ReservationBreachUnitPenalty = 4.7601;
            enterpriseEnv.FormulaTuning.SalePreviewSpreadScale = 0.4103;
            enterpriseEnv.FormulaTuning.SalePreviewRemainderUnitBonus = 1.0923;
            enterpriseEnv.FormulaTuning.ResourceDiscountUnitValue = 3.2637;
            enterpriseEnv.FormulaTuning.SharedCompanyInfluencePlaceRatio = 0.6552;
            enterpriseEnv.FormulaTuning.EnterpriseFutureTriggerSlope = 0.1479;
            enterpriseEnv.FormulaTuning.EnterpriseStep2Discount = 0.5379;
            enterpriseEnv.FormulaTuning.EnterpriseStep3Discount = 0.2502;
            enterpriseEnv.FormulaTuning.EnterpriseProgressionNeutralMult = 0.9688;
            enterpriseEnv.FormulaTuning.EnterpriseProgressionDeltaScale = 0.3690;
            enterpriseEnv.FormulaTuning.T1EnterpriseTrackScoreScale = 0.3945;
            enterpriseEnv.FormulaTuning.T1InitialLevel1Weight = 1.2823;
            enterpriseEnv.FormulaTuning.T1EarlyAcceleratorBonus = 6.7383;
            enterpriseEnv.FormulaTuning.T1BuildOrActionSpecialBonus = 7.0971;
            enterpriseEnv.FormulaTuning.T1ResourceEconomyBonus = 6.3068;
            enterpriseEnv.FormulaTuning.T1ScoreOutletBonus = 3.3566;
            enterpriseEnv.FormulaTuning.T1DefenseOrInfluenceBonus = 0.6050;
            enterpriseEnv.FormulaTuning.T1SharedPoolPreference = 1.2918;
            enterpriseEnv.FormulaTuning.T1MultiKeepComplementaryBonus = 8.1766;
            enterpriseEnv.FormulaTuning.DispatchReturnBasicCardBonus = 8.0000;
            enterpriseEnv.FormulaTuning.FacilityDirectVpSlotBonus = 6.8481;
            enterpriseEnv.FormulaTuning.ZeroVpSlotScarcityPenalty = 8.3154;
            enterpriseEnv.FormulaTuning.ExcessGoldBuildLiquidationScale = 0.7948;
            enterpriseEnv.FormulaTuning.GoldToScoreOutletCostRatio = 0.5756;
            enterpriseEnv.FormulaTuning.EnterpriseEmptyLv1LookaheadBoost = 5.4992;
            enterpriseEnv.FormulaTuning.EnterpriseUpgradeBudgetScale = 0.9041;
            enterpriseEnv.FormulaTuning.EnterpriseOppSpilloverRate = 0.1593;
            enterpriseEnv.FormulaTuning.EnterpriseEarlySpecialOrderWeight = 0.1922;
            enterpriseEnv.FormulaTuning.EnterpriseExtraDispatchScale = 1.0622;
            enterpriseEnv.FormulaTuning.LocationTargetHarvestScale = 0.4078;
            enterpriseEnv.FormulaTuning.LocationTargetRegionScale = 0.6301;
            enterpriseEnv.FormulaTuning.LocationFallbackHarvestScale = 0.8257;
            enterpriseEnv.FormulaTuning.DuplicateCubeHarvestRetention = 0.1296;
            enterpriseEnv.FormulaTuning.RemoveOwnCityFootSynergyRatio = 0.1156;
            enterpriseEnv.FormulaTuning.RemoveOppCityFootScale = 0.5383;
            enterpriseEnv.FormulaTuning.RemoveOppDuplicateAnchorScale = 0.2332;
            enterpriseEnv.FormulaTuning.ExploreRedPathMinApproach = 0.2054;
            enterpriseEnv.FormulaTuning.ExploreRedPathEarlyHarvestCredit = 0.4468;
            enterpriseEnv.FormulaTuning.ExploreRedPathMinLostShare = 0.3909;
            enterpriseEnv.FormulaTuning.ExploreRedPathBlockProb1Threat = 0.2200;
            enterpriseEnv.FormulaTuning.ExploreRedPathBlockProb1Safe = 0.4407;
            enterpriseEnv.FormulaTuning.ExploreRedPathBlockProbMultiThreat = 0.1484;
            enterpriseEnv.FormulaTuning.ExploreRedPathBlockProbMultiSafe = 0.0002;
            enterpriseEnv.FormulaTuning.ExploreRedPathFarHopDecay = 0.8697;
            enterpriseEnv.FormulaTuning.RegionDeficitProbDecay = 0.1275;
            enterpriseEnv.FormulaTuning.RouteBaseTrafficWeight = 1.2114;
            enterpriseEnv.FormulaTuning.StrongholdHorizonCap = 3.4858;
            enterpriseEnv.FormulaTuning.StrongholdHorizonOffset = 0.9248;
            enterpriseEnv.FormulaTuning.StrongholdHorizonSlope = 0.8111;
            enterpriseEnv.FormulaTuning.StrongholdHighMineThreshold = 0.7850;
            enterpriseEnv.FormulaTuning.StrongholdEmptyMult = 0.7204;
            enterpriseEnv.FormulaTuning.StrongholdFullSlotBonus = 0.2952;
            enterpriseEnv.FormulaTuning.StrongholdOwnCubeMult = 0.2144;
            enterpriseEnv.FormulaTuning.StrongholdRichnessOffset = 0.4038;
            enterpriseEnv.FormulaTuning.StrongholdRichnessCap = 1.4389;
            enterpriseEnv.FormulaTuning.StrongholdOppDenialBase = 0.6024;
            enterpriseEnv.FormulaTuning.StrongholdOppDenialHarmSlope = 0.6312;
            enterpriseEnv.FormulaTuning.StrongholdOppExtraSlope = 0.6469;
            enterpriseEnv.FormulaTuning.StrongholdOppDenialLowMineScale = 0.4474;
            enterpriseEnv.FormulaTuning.StrongholdOppDenialTollWeight = 0.8933;
            enterpriseEnv.FormulaTuning.StrongholdOppDenialTollFloor = 0.1690;
            enterpriseEnv.FormulaTuning.RedApproachRetreatPenaltyRatio = 1.1497;
            enterpriseEnv.FormulaTuning.RedGatewayLeaveBasePenalty = 0.5856;
            enterpriseEnv.FormulaTuning.RedGatewayLeaveFirstOrderBonus = 0.5907;
            enterpriseEnv.FormulaTuning.StrongholdHoldLossResCap = 2.9911;
            enterpriseEnv.FormulaTuning.StrongholdHoldHorizonOffset = 0.7141;
            enterpriseEnv.FormulaTuning.StrongholdHoldHorizonCap = 5.1615;
            enterpriseEnv.FormulaTuning.StrongholdHoldThreatAdjMult = 1.0789;
            enterpriseEnv.FormulaTuning.StrongholdHoldThreatBaseMult = 1.0045;
            enterpriseEnv.FormulaTuning.MinePullMinThreshold = 0.9331;
            enterpriseEnv.FormulaTuning.MinePullHop1Weight = 0.4349;
            enterpriseEnv.FormulaTuning.MinePullHop2Weight = 0.0082;
            enterpriseEnv.FormulaTuning.UnboundMultiInfluenceDiscount = 0.8356;
            enterpriseEnv.FormulaTuning.UnboundPlace2ndDiscount = 0.9044;
            enterpriseEnv.FormulaTuning.UnboundPlace3rdDiscount = 0.7566;
            enterpriseEnv.FormulaTuning.StyleScoreTiltCap = 1.6826;
            enterpriseEnv.FormulaTuning.StylePrimaryFitDropPenalty = 6.0895;
            enterpriseEnv.FormulaTuning.StyleAdjReserveSynergyBonus = 0.3386;
            enterpriseEnv.FormulaTuning.StyleAdjReserveMismatchPenalty = 2.1641;
            enterpriseEnv.FormulaTuning.StyleExclBuildCostRatio = 0.6370;
            enterpriseEnv.FormulaTuning.ActiveStyleGoalMarginalScale = 0.1318;
            enterpriseEnv.FormulaTuning.ActiveStyleGoalCap = 9.6641;
            enterpriseEnv.FormulaTuning.StylePlanEngineUseRate = 0.6610;
            enterpriseEnv.FormulaTuning.StylePlanEngineUseCap = 2.8016;
            enterpriseEnv.FormulaTuning.StylePlanRepeatDiscount = 0.3832;
            enterpriseEnv.FormulaTuning.StylePlanRedeclareDiscount = 0.1748;
            enterpriseEnv.FormulaTuning.StylePlanMissedL2Discount = 0.2848;
            enterpriseEnv.FormulaTuning.StyleDeclareEngineRate = 0.4817;
            enterpriseEnv.FormulaTuning.StyleDeclareEngineCap = 11.2842;
            enterpriseEnv.FormulaTuning.StyleDeclareBeforeOverlayBonus = 6.5279;
            enterpriseEnv.FormulaTuning.WildcardMissingCellRatio = 0.4500;
            enterpriseEnv.FormulaTuning.RouteStanceUnrevRedWeight = 1.8497;
            enterpriseEnv.FormulaTuning.RouteStanceRivalCityPenalty = 3.2132;
            enterpriseEnv.FormulaTuning.RouteStanceRivalInfWeight = 1.3404;
            enterpriseEnv.FormulaTuning.RouteStanceSelfInRedBonus = 5.1513;
            enterpriseEnv.FormulaTuning.RouteStanceCrowdedRedCampBonus = 6.0326;
            enterpriseEnv.FormulaTuning.RouteStanceHighShardBonus = 7.3553;
            enterpriseEnv.FormulaTuning.RouteStanceMidShardBonus = 4.1416;
            enterpriseEnv.FormulaTuning.RouteStanceRichBoardCampBonus = 2.8365;
            enterpriseEnv.FormulaTuning.RouteStanceFullBoardRedBonus = 3.3507;
            enterpriseEnv.FormulaTuning.RouteStanceStyleCloseCampBonus = 3.3867;
            enterpriseEnv.FormulaTuning.RouteStanceCompositeRedBonus = 5.3318;
            enterpriseEnv.FormulaTuning.RouteStanceSmoothCampBonus = 7.0433;
            enterpriseEnv.FormulaTuning.RouteStancePoorCampPenalty = 3.6563;
            enterpriseEnv.FormulaTuning.RouteStanceSwitchHysteresis = 1.8235;
            enterpriseEnv.FormulaTuning.TempoCompositeRedApproachBoost = 4.8416;
            enterpriseEnv.FormulaTuning.TempoOutpostDispatchBonus = 3.8798;
            enterpriseEnv.FormulaTuning.RolePrefEarlyEcoBonus = 2.8055;
            enterpriseEnv.FormulaTuning.RolePrefLateGoldFinisherBonus = 6.0435;
            enterpriseEnv.FormulaTuning.Ar1HoldBaseEarly = 9.2016;
            enterpriseEnv.FormulaTuning.Ar1HoldBaseLate = 6.5788;
            enterpriseEnv.FormulaTuning.Ar1HoldNoEntSpecBonus = 8.7765;
            enterpriseEnv.FormulaTuning.Ar1HoldHighEntSpecBonus = 7.4524;
            enterpriseEnv.FormulaTuning.Ar1HoldAnyEntSpecBonus = 4.7873;
            enterpriseEnv.FormulaTuning.Ar1HoldConsumptionWaitBonus = 6.5441;
            enterpriseEnv.FormulaTuning.DefaultGoldReserveTarget = 21.5487;
            enterpriseEnv.FormulaTuning.EnterpriseOutletGoldReserveBase = 24.1452;
            enterpriseEnv.FormulaTuning.LiquidationOutletPressureBoost = 0.3811;
            enterpriseEnv.FormulaTuning.LiquidationNoOutletMult = 0.8920;
            enterpriseEnv.FormulaTuning.LiquidationPressureCap = 2.0471;
            enterpriseEnv.FormulaTuning.ScoreConversionBaseBoost = 2.2198;
            enterpriseEnv.FormulaTuning.ScoreConversionPressureSlope = 7.2214;
            enterpriseEnv.FormulaTuning.ScoreConversionRichOutletBonus = 1.8117;
            enterpriseEnv.FormulaTuning.OverflowActionFloor = 5.2600;
            enterpriseEnv.FormulaTuning.OverflowMarginalValueCap = 24.8980;
            enterpriseEnv.FormulaTuning.OpponentTiedRegionWeight = 0.1468;
            enterpriseEnv.FormulaTuning.EarlyShardScarcityUnitPremium = 1.4904;
            enterpriseEnv.FormulaTuning.InventoryOverflowDecayRate = 0.2370;
            enterpriseEnv.FormulaTuning.EndgameStepWeightR8OneActInOutlet = 0.2329;
            enterpriseEnv.FormulaTuning.EndgameStepWeightR8OneActExcess = 0.7058;
            enterpriseEnv.FormulaTuning.EndgameStepWeightR8TwoActInOutlet = 0.1700;
            enterpriseEnv.FormulaTuning.EndgameStepWeightR8TwoActExcess = 0.4252;
            enterpriseEnv.FormulaTuning.EndgameStepWeightR7Excess = 0.3661;
            enterpriseEnv.FormulaTuning.RemoveOwnObserverBaseRatio = 0.7144;
            enterpriseEnv.FormulaTuning.RemoveOwnObserverOddPairRatio = 0.7606;
            enterpriseEnv.FormulaTuning.RemoveOwnObserverR8EmptyRatio = 0.3142;
            enterpriseEnv.FormulaTuning.RemoveOwnObserverCleanupNetRatio = 0.5296;
            enterpriseEnv.FormulaTuning.RemoveOwnAbilityObserverRatio = 0.4090;
            enterpriseEnv.FormulaTuning.NextLevelEnterpriseOutletDiscount = 0.8836;
            enterpriseEnv.FormulaTuning.EnterpriseOutletActionCostRatio = 0.0014;
            enterpriseEnv.FormulaTuning.CityStyleOutletActionCostRatio = 0.4678;
            enterpriseEnv.FormulaTuning.GoldFinisherReserveFloorRatio = 0.7949;
            enterpriseEnv.FormulaTuning.StrategicBasicReserveFloorMult = 1.1747;
            enterpriseEnv.FormulaTuning.NearFacilityDeficitBoost = 1.1521;
            enterpriseEnv.FormulaTuning.NearFacilityDeficitBoostWithSub = 0.3128;
            enterpriseEnv.FormulaTuning.GoldSaturationCapScale = 0.9751;
            enterpriseEnv.FormulaTuning.BasicSaturationCapScale = 0.8365;
            enterpriseEnv.FormulaTuning.FuelOutletFloorPassThroughRatio = 0.9886;
            enterpriseEnv.FormulaTuning.FuelOutletFixedPartPremium = 1.2331;
            enterpriseEnv.FormulaTuning.FuelOutletGoldFloorCapMult = 2.5989;
            enterpriseEnv.FormulaTuning.FuelOutletBasicFloorCapMult = 1.4288;
            enterpriseEnv.FormulaTuning.EnterpriseSpecialAnchorRoundDiscount = 0.0599;
            enterpriseEnv.FormulaTuning.EnterpriseDepartmentMaxBlendWeight = 0.3921;
            enterpriseEnv.FormulaTuning.EnterpriseSpecialLevelBonus = 0.3741;
            enterpriseEnv.FormulaTuning.EnterpriseOfficeSpecialOverflowRatio = 0.3230;
            enterpriseEnv.FormulaTuning.EnterpriseFutureTriggersCap = 1.0765;
            enterpriseEnv.FormulaTuning.EnterpriseHighUpperPayoffThreshold = 12.5118;
            enterpriseEnv.FormulaTuning.EnterpriseMilestoneValueCap = 52.0412;
            enterpriseEnv.FormulaTuning.EnterpriseDelayedTriggerStepDecay = 0.2592;
            enterpriseEnv.FormulaTuning.EnterpriseOfficeExtraTriggerBonus = 0.3291;
            enterpriseEnv.FormulaTuning.EnterpriseSpecialComplementRatio = 0.2420;
            enterpriseEnv.FormulaTuning.EnterpriseStep4RelativeRatio = 0.6941;
            enterpriseEnv.FormulaTuning.EnterpriseStep5RelativeRatio = 0.6116;
            enterpriseEnv.FormulaTuning.EnterpriseUnreachableStepDiscount = 0.0017;
            enterpriseEnv.FormulaTuning.EnterpriseUpgradeFocusLateDecay = 0.5444;
            enterpriseEnv.FormulaTuning.EnterpriseSameTrackSpecialSatDecay = 0.6727;
            enterpriseEnv.FormulaTuning.EnterpriseDpStep2Base = 0.7542;
            enterpriseEnv.FormulaTuning.EnterpriseDpStep3Base = 0.5469;
            enterpriseEnv.FormulaTuning.EnterpriseDpStep4PlusBase = 0.7532;
            enterpriseEnv.FormulaTuning.EnterpriseEarlyOrderStep1Cap = 11.4198;
            enterpriseEnv.FormulaTuning.EnterpriseEmptyLv1OrderScale = 0.4845;
            enterpriseEnv.FormulaTuning.EnterpriseProgressionDeltaStepCap = 36.9563;
            enterpriseEnv.FormulaTuning.EnterpriseSharedPoolBaseBonus = 5.6662;
            enterpriseEnv.FormulaTuning.EnterpriseSharedPoolSoloPenalty = 4.8832;
            enterpriseEnv.FormulaTuning.EnterpriseFocusPairSynergyWeight = 0.2344;
            enterpriseEnv.FormulaTuning.EnterpriseUnlockedLevelTrackCredit = 8.4553;
            enterpriseEnv.FormulaTuning.T1EnterpriseSpecialLevelBonus = 2.3985;
            enterpriseEnv.FormulaTuning.T1MultiKeepExtraRoleSlope = 0.1701;
            enterpriseEnv.FormulaTuning.EnterpriseUpgradePrimaryFocusBonus = 1.2854;
            enterpriseEnv.FormulaTuning.EnterpriseUpgradeSecondaryFocusBonus = 0.1263;
            enterpriseEnv.FormulaTuning.EnterpriseAccelLv1UnlockBonus = 8.4371;
            enterpriseEnv.FormulaTuning.EnterpriseAccelLv2UnlockBonus = 2.9844;
            enterpriseEnv.FormulaTuning.RhineDeptRank2Discount = 0.7700;
            enterpriseEnv.FormulaTuning.RhineDeptRank3Discount = 0.2928;
            enterpriseEnv.FormulaTuning.EnterpriseUpgradeAllPlayersPenalty = 1.1230;
            enterpriseEnv.FormulaTuning.SwitchDepartmentValue = 2.8684;
            enterpriseEnv.FormulaTuning.PinnedPlacementStrandedRatio = 0.3937;
            enterpriseEnv.FormulaTuning.LostActionValueCap = 32.2334;
            enterpriseEnv.FormulaTuning.OpponentBenefitPenaltyRatio = 0.4378;
            enterpriseEnv.FormulaTuning.CityMoveRedExhaustedFactor = 0.0519;
            enterpriseEnv.FormulaTuning.CityMoveNoTargetFactor = 0.0500;
            enterpriseEnv.FormulaTuning.CityMoveAllRevealedFactor = 0.3716;
            enterpriseEnv.FormulaTuning.CityMoveWaiveCostBonus = 1.6481;
            enterpriseEnv.FormulaTuning.ExploreFlatMechanismValue = 7.2419;
            enterpriseEnv.FormulaTuning.CharacterDoubleUseGrantValue = 14.2741;
            enterpriseEnv.FormulaTuning.CityStyleLostChargePenalty = 6.1190;
            enterpriseEnv.FormulaTuning.CharacterCardToHandValue = 9.0197;
            enterpriseEnv.FormulaTuning.CarrierSupplyStarvationPenalty = 14.4817;
            enterpriseEnv.FormulaTuning.CubeCarrierDrainUnitPenalty = 5.2378;
            enterpriseEnv.FormulaTuning.SalePreviewIronRemWeight = 0.9649;
            enterpriseEnv.FormulaTuning.SalePreviewLateCap = 17.8159;
            enterpriseEnv.FormulaTuning.SalePreviewEarlyRemRatio = 0.5795;
            enterpriseEnv.FormulaTuning.BuildSpecDirectVpSlotScale = 0.1876;
            enterpriseEnv.FormulaTuning.BuildSpecEntryEffectEstimate = 7.6523;
            enterpriseEnv.FormulaTuning.BuildSpecDeckSearchBonus = 4.3142;
            enterpriseEnv.FormulaTuning.PersistentCharacterRoundSlope = 0.0503;
            enterpriseEnv.FormulaTuning.CharacterSecondaryModeWeight = 0.2158;
            enterpriseEnv.FormulaTuning.CharacterDoubleUseConsumeCost = 3.4982;
            enterpriseEnv.FormulaTuning.SameTurnUnlockHurdle = 13.9420;
            enterpriseEnv.FormulaTuning.SameTurnUnlockGainDiscount = 0.4796;
            enterpriseEnv.FormulaTuning.NegativeVpFacilityPenalty = 6.8402;
            enterpriseEnv.FormulaTuning.BuildScoreConvPrimaryMult = 0.5221;
            enterpriseEnv.FormulaTuning.BuildScoreConvSecondaryMult = 0.5522;
            enterpriseEnv.FormulaTuning.ExcessGoldRatioR6 = 0.5452;
            enterpriseEnv.FormulaTuning.ExcessGoldRatioR7 = 0.6838;
            enterpriseEnv.FormulaTuning.ExcessGoldRatioR8 = 1.0727;
            enterpriseEnv.FormulaTuning.ExcessGoldZeroVpDiscount = 0.0823;
            enterpriseEnv.FormulaTuning.OverlayDeclarableSlotPenalty = 12.3731;
            enterpriseEnv.FormulaTuning.OverlayReservedSlotPenalty = 0.8013;
            enterpriseEnv.FormulaTuning.Finite2UseSavePenalty = 3.3014;
            enterpriseEnv.FormulaTuning.Finite1UseSavePenalty = 8.4636;
            enterpriseEnv.FormulaTuning.MultiStyleSpecial2xBonus = 4.4718;
            enterpriseEnv.FormulaTuning.MultiStyleSpecial3xBonus = 3.2390;
            enterpriseEnv.FormulaTuning.SaleDeadGoldMult = 1.1912;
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
            enterpriseEnv.FormulaTuning.CompanyPlaceSharedContractMult = 0.7200;
            enterpriseEnv.FormulaTuning.CompanyPlaceProspectBase = 0.3000;
            enterpriseEnv.FormulaTuning.CompanyPlaceProspectSlope = 0.7000;
            enterpriseEnv.FormulaTuning.CompanyPlaceOppLeakScale = 0.3500;
            enterpriseEnv.FormulaTuning.CompanyPlaceFeedOppPenalty = 0.4500;
            enterpriseEnv.FormulaTuning.CompanyMoveActiveScale = 0.6500;
            enterpriseEnv.FormulaTuning.CompanyMoveProspectBase = 0.2000;
            enterpriseEnv.FormulaTuning.CompanyMoveProspectSlope = 0.4500;
            enterpriseEnv.FormulaTuning.CompanyMoveNoContractScale = 0.0500;
            enterpriseEnv.FormulaTuning.CompanyContractExpectedSelfLowLvAdd = 1.5000;
            enterpriseEnv.FormulaTuning.CompanyContractExpectedSelfHighLvAdd = 0.5000;
            enterpriseEnv.FormulaTuning.CompanyContractExpectedOppCoPlayAdd = 1.8000;
            enterpriseEnv.FormulaTuning.CompanyContractMarkerScaleBase = 0.2500;
            enterpriseEnv.FormulaTuning.CompanyContractMarkerScaleSlope = 0.1875;
            enterpriseEnv.FormulaTuning.CompanyContractMarkerScaleCap = 1.7500;
            enterpriseEnv.FormulaTuning.CompanyContractRaceBehind2Factor = 0.6000;
            enterpriseEnv.FormulaTuning.CompanyContractRaceBehind1Factor = 0.8500;
            enterpriseEnv.FormulaTuning.CompanyProspectWeightLv4 = 0.7000;
            enterpriseEnv.FormulaTuning.CompanyProspectWeightLv3 = 0.5000;
            enterpriseEnv.FormulaTuning.CompanyProspectWeightLv2 = 0.3500;
            enterpriseEnv.FormulaTuning.CompanyProspectWeightLv1 = 0.2500;
            enterpriseEnv.FormulaTuning.CompanyProspectWeightLv0 = 0.1500;
            enterpriseEnv.FormulaTuning.CompanyPairSetupAddWeight = 0.3500;
            enterpriseEnv.FormulaTuning.CompanyPairSetupRemoveWeight = 0.3000;
            enterpriseEnv.FormulaTuning.CompanyProspectRegionScale = 0.2500;
            enterpriseEnv.FormulaTuning.CompanyEarlyRoutePenalty = 0.1500;
            enterpriseEnv.FormulaTuning.CompanyDuplicateLocPenalty = 0.3500;
            enterpriseEnv.FormulaTuning.CompanyProspectHarvestScale = 0.5500;
            enterpriseEnv.FormulaTuning.CompanyMoveProspectFromLossScale = 0.4500;
            enterpriseEnv.FormulaTuning.CompanyRemoveUnownedProspectPenalty = 1.0000;
            enterpriseEnv.FormulaTuning.CompanyRemoveUnownedBasePenalty = 0.2500;
            enterpriseEnv.FormulaTuning.CompanyRemoveOppBaseScale = 0.5000;
            enterpriseEnv.FormulaTuning.CompanyReplaceSelfOwnedRetentionBonus = 1.0000;
            enterpriseEnv.FormulaTuning.CompanyReplaceOppTempoScale = 0.6000;
            enterpriseEnv.FormulaTuning.EntranceRedDistWeight = 5.7994;
            enterpriseEnv.FormulaTuning.EntranceForwardExitWeight = 2.0782;
            enterpriseEnv.FormulaTuning.EntranceYellowAdjWeight = 1.0895;
            enterpriseEnv.FormulaTuning.EntranceHubDegreeWeight = 0.5789;
            enterpriseEnv.FormulaTuning.EntranceSameRegionRivalPenalty = 4.7311;
            enterpriseEnv.FormulaTuning.EntranceAdjRivalPenalty = 1.1628;
            enterpriseEnv.FormulaTuning.EntranceSharedExitRivalPenalty = 3.3805;
            enterpriseEnv.FormulaTuning.EntranceTwoHopRivalPenalty = 1.3725;
            enterpriseEnv.FormulaTuning.EntranceRivalOrderThreatScale = 0.0858;
            enterpriseEnv.FormulaTuning.EntranceOrderRedBiasSlope = 1.4818;
            enterpriseEnv.FormulaTuning.EntranceOrderHubBiasSlope = 0.7802;
            enterpriseEnv.FormulaTuning.EntranceOrderAvoidRivalSlope = 2.8076;
            enterpriseEnv.FormulaTuning.EntranceEntRouteBiasScale = 0.4570;
            enterpriseEnv.FormulaTuning.EntranceTableEntRedScale = 0.3351;
            enterpriseEnv.FormulaTuning.EntranceTableEntCrowdScale = 0.5635;
            enterpriseEnv.FormulaTuning.EntranceRivalEntThreatScale = 0.0441;
            enterpriseEnv.FormulaTuning.EntranceTableStyleRedScale = -0.0012;
            enterpriseEnv.FormulaTuning.EntranceTableStyleFlankScale = 0.4033;
            enterpriseEnv.FormulaTuning.EntranceStyleReqFlankWeight = 1.6427;
            enterpriseEnv.FormulaTuning.EntranceFacAffordRedWeight = -1.0696;
            enterpriseEnv.FormulaTuning.EntranceFacAffordFlankWeight = 1.0039;
            enterpriseEnv.FormulaTuning.EntranceFacStyleSynRedWeight = -1.6877;
            enterpriseEnv.FormulaTuning.EntranceFacStyleSynFlankWeight = 1.4282;
            enterpriseEnv.FormulaTuning.EntranceFacEntryRedWeight = -0.9430;
            enterpriseEnv.FormulaTuning.EntranceFacBasicDemandYellowWeight = 2.1429;
            enterpriseEnv.FormulaTuning.EntrepreneurEntranceRedRushScale = 1.0000;
            enterpriseEnv.FormulaTuning.EntrepreneurEntranceFlankScale = 1.0000;
            enterpriseEnv.FormulaTuning.EntranceRivalEpCorridorScale = 0.1500;
            enterpriseEnv.FormulaTuning.EntranceRivalEpNeighborScale = 0.2000;
            enterpriseEnv.FormulaTuning.CustomEndgameBlendSlope = 0.2410;
            enterpriseEnv.FormulaTuning.CustomEndgameBlendCap = 0.7681;
            enterpriseEnv.FormulaTuning.NoOutletGoldSaturationScale = 0.5794;
            enterpriseEnv.FormulaTuning.EnterpriseImmediateAccelTempoWeight = 0.3663;
            enterpriseEnv.FormulaTuning.HarvestTollPotentialWeight = 0.6646;
            enterpriseEnv.FormulaTuning.HarvestTollCliffRampRatio = 0.1580;
            enterpriseEnv.FormulaTuning.HarvestTollNextRoundDiscount = 0.4388;
            enterpriseEnv.FormulaTuning.RouteOwnActiveSavingScale = 1.6580;
            enterpriseEnv.FormulaTuning.RouteMultiMineSavingBoost = 1.2228;
            enterpriseEnv.FormulaTuning.RouteDenyOppTollFactor = 0.5069;
            enterpriseEnv.FormulaTuning.RouteOppActiveTollScale = 1.2357;
            enterpriseEnv.FormulaTuning.RouteSharedOwnerDenomBias = 2.4417;
            enterpriseEnv.FormulaTuning.RouteMultiHopTollCertainty = 0.6240;
            enterpriseEnv.FormulaTuning.RouteSpecSelfTrafficScale = 0.2853;
            enterpriseEnv.FormulaTuning.RouteSpecOppForwardScale = 0.3729;
            enterpriseEnv.FormulaTuning.RouteSpecOppSideScale = 0.1018;
            enterpriseEnv.FormulaTuning.LocationFreeRouteHarvestBonus = 1.1064;
            enterpriseEnv.FormulaTuning.LocationEstTollCostDiscount = 0.4850;
            enterpriseEnv.FormulaTuning.EnterpriseEarlyOrderStep2Cap = 4.1529;
            enterpriseEnv.FormulaTuning.EnterpriseEarlyOrderStep2Ratio = 0.6274;
            enterpriseEnv.FormulaTuning.EnterpriseEarlyGenericUpgradeBonus = 3.9355;
            enterpriseEnv.FormulaTuning.EnterpriseHandSpecialAccelBonus = 8.3868;
            enterpriseEnv.FormulaTuning.EnterpriseBudgetSingleFaceProb = 0.7872;
            enterpriseEnv.FormulaTuning.EnterpriseBudgetPersistUpgFactor = 0.6688;
            enterpriseEnv.FormulaTuning.EnterpriseBudgetStyleUpgFactor = 0.8525;
            enterpriseEnv.FormulaTuning.EnterpriseBudgetSpecialTrigFactor = 0.4429;
            enterpriseEnv.FormulaTuning.LiquidationEarlyRoundSlope = 0.2115;
            enterpriseEnv.FormulaTuning.LiquidationOutletBasicThreshold = 13.7326;
            enterpriseEnv.FormulaTuning.LiquidationNoOutletBasicThreshold = 20.3209;
            enterpriseEnv.FormulaTuning.LiquidationEndgameRemainderPressure = 0.6163;
            enterpriseEnv.FormulaTuning.BuildGoldReserveWithOutlet = 23.2147;
            enterpriseEnv.FormulaTuning.BuildGoldReserveNoOutlet = 13.9710;
            enterpriseEnv.FormulaTuning.BuildEarlySurplusGoldRatioCap = 0.4283;
            enterpriseEnv.FormulaTuning.Finite2UseSaveNetThreshold = 15.6192;
            enterpriseEnv.FormulaTuning.Finite1UseSaveNetThreshold = 19.8603;
            enterpriseEnv.FormulaTuning.DispatchTimeCurveEarlyScale = 1.5000;
            enterpriseEnv.FormulaTuning.DispatchTimeCurveR7Scale = 0.4500;
            enterpriseEnv.FormulaTuning.EntranceFacAffordNormDenom = 25.3091;
            enterpriseEnv.FormulaTuning.EntranceFacStyleSynMult = 1.7981;
            enterpriseEnv.FormulaTuning.EntranceStyleRouteToRedWeight = 0.2289;
            enterpriseEnv.FormulaTuning.EntranceStyleTempoToFlankWeight = 0.1359;
            enterpriseEnv.FormulaTuning.EntranceFlankToNeighborThreat = 0.1423;
            enterpriseEnv.FormulaTuning.EnterprisePrimaryBlendWeight = 0.5664;
            enterpriseEnv.FormulaTuning.EnterpriseLateGoldR4LeadIn = 0.5225;
            enterpriseEnv.EnterpriseStrategyProfiles["default"] = new EnterpriseStrategyOverlay { EnterpriseId = "default" };
            enterpriseEnv.EnterpriseStrategyProfiles["enterprise.blacksteel"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.blacksteel", DraftPreferenceBias = -0.4752, UpgradeFocusBias = 4.0633, SpecialPriorityMult = 1.3250, LateGoldCurveDelta = -0.0186, BasicResourceCurveDelta = 0.2776, FacilityBuildDriveDelta = -8.6566, RouteRedZoneBiasDelta = -4.4260, SaleAggressionMult = 1.1966, EntranceRedRushBias = -1.3046, EntranceFlankAloneBias = -0.0492 };
            enterpriseEnv.EnterpriseStrategyProfiles["enterprise.fussen_bank"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.fussen_bank", DraftPreferenceBias = 5.3319, UpgradeFocusBias = 3.1621, SpecialPriorityMult = 0.8910, LateGoldCurveDelta = 0.1612, BasicResourceCurveDelta = 0.2959, FacilityBuildDriveDelta = 1.3924, RouteRedZoneBiasDelta = -0.3771, SaleAggressionMult = 2.2735, EntranceRedRushBias = 3.5750, EntranceFlankAloneBias = 0.2253 };
            enterpriseEnv.EnterpriseStrategyProfiles["enterprise.hyde_brothers"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.hyde_brothers", DraftPreferenceBias = -11.1757, UpgradeFocusBias = -2.6996, SpecialPriorityMult = 1.4464, LateGoldCurveDelta = -0.6242, BasicResourceCurveDelta = 0.3893, FacilityBuildDriveDelta = -4.0799, RouteRedZoneBiasDelta = -7.9971, SaleAggressionMult = 1.6365, EntranceRedRushBias = 1.2473, EntranceFlankAloneBias = -0.5593 };
            enterpriseEnv.EnterpriseStrategyProfiles["enterprise.mama_johns"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.mama_johns", DraftPreferenceBias = 2.9112, UpgradeFocusBias = -1.0029, SpecialPriorityMult = 1.0334, LateGoldCurveDelta = 1.6431, BasicResourceCurveDelta = -0.0399, FacilityBuildDriveDelta = -6.5036, RouteRedZoneBiasDelta = -2.1532, SaleAggressionMult = 1.9152, EntranceRedRushBias = -1.6376, EntranceFlankAloneBias = -0.6783 };
            enterpriseEnv.EnterpriseStrategyProfiles["enterprise.raythean"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.raythean", DraftPreferenceBias = 5.5250, UpgradeFocusBias = -1.6277, SpecialPriorityMult = 0.9714, LateGoldCurveDelta = 0.3482, BasicResourceCurveDelta = 0.1747, FacilityBuildDriveDelta = -3.7952, RouteRedZoneBiasDelta = 1.2205, SaleAggressionMult = 0.7424, EntranceRedRushBias = -1.6176, EntranceFlankAloneBias = -2.8673 };
            enterpriseEnv.EnterpriseStrategyProfiles["enterprise.rhine_lab"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.rhine_lab", DraftPreferenceBias = 2.6844, UpgradeFocusBias = -3.5694, SpecialPriorityMult = 0.7154, LateGoldCurveDelta = 0.3779, BasicResourceCurveDelta = 0.2617, FacilityBuildDriveDelta = -3.8470, RouteRedZoneBiasDelta = 1.9883, SaleAggressionMult = 1.2550, EntranceRedRushBias = -1.1782, EntranceFlankAloneBias = -1.8978 };
            enterpriseEnv.EnterpriseStrategyProfiles["enterprise.rhodes_island"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.rhodes_island", DraftPreferenceBias = 6.4043, UpgradeFocusBias = -3.1516, SpecialPriorityMult = 0.3000, LateGoldCurveDelta = -0.1161, BasicResourceCurveDelta = -0.5260, FacilityBuildDriveDelta = 1.6950, RouteRedZoneBiasDelta = 2.2740, SaleAggressionMult = 0.9825, EntranceRedRushBias = 4.2817, EntranceFlankAloneBias = 2.0535 };
            enterpriseEnv.EnterpriseStrategyProfiles["enterprise.rim_billiton"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.rim_billiton", DraftPreferenceBias = -7.1603, UpgradeFocusBias = -2.9719, SpecialPriorityMult = 0.3000, LateGoldCurveDelta = -0.3561, BasicResourceCurveDelta = -0.4908, FacilityBuildDriveDelta = -5.4350, RouteRedZoneBiasDelta = -2.9581, SaleAggressionMult = 1.0240, EntranceRedRushBias = 2.7422, EntranceFlankAloneBias = 0.5052 };
            enterpriseEnv.EnterprisePairSynergies["enterprise.blacksteel|enterprise.fussen_bank"] = -0.4494;
            enterpriseEnv.EnterprisePairSynergies["enterprise.blacksteel|enterprise.hyde_brothers"] = 0.6650;
            enterpriseEnv.EnterprisePairSynergies["enterprise.blacksteel|enterprise.mama_johns"] = 1.4075;
            enterpriseEnv.EnterprisePairSynergies["enterprise.blacksteel|enterprise.raythean"] = -6.5469;
            enterpriseEnv.EnterprisePairSynergies["enterprise.blacksteel|enterprise.rhine_lab"] = 7.4311;
            enterpriseEnv.EnterprisePairSynergies["enterprise.blacksteel|enterprise.rhodes_island"] = -1.9884;
            enterpriseEnv.EnterprisePairSynergies["enterprise.blacksteel|enterprise.rim_billiton"] = 1.1564;
            enterpriseEnv.EnterprisePairSynergies["enterprise.fussen_bank|enterprise.hyde_brothers"] = -5.4891;
            enterpriseEnv.EnterprisePairSynergies["enterprise.fussen_bank|enterprise.mama_johns"] = -3.6474;
            enterpriseEnv.EnterprisePairSynergies["enterprise.fussen_bank|enterprise.raythean"] = 5.1866;
            enterpriseEnv.EnterprisePairSynergies["enterprise.fussen_bank|enterprise.rhine_lab"] = 1.4681;
            enterpriseEnv.EnterprisePairSynergies["enterprise.fussen_bank|enterprise.rhodes_island"] = 0.5361;
            enterpriseEnv.EnterprisePairSynergies["enterprise.fussen_bank|enterprise.rim_billiton"] = -8.5379;
            enterpriseEnv.EnterprisePairSynergies["enterprise.hyde_brothers|enterprise.mama_johns"] = -4.4225;
            enterpriseEnv.EnterprisePairSynergies["enterprise.hyde_brothers|enterprise.raythean"] = 4.3879;
            enterpriseEnv.EnterprisePairSynergies["enterprise.hyde_brothers|enterprise.rhine_lab"] = 4.0106;
            enterpriseEnv.EnterprisePairSynergies["enterprise.hyde_brothers|enterprise.rhodes_island"] = 1.2380;
            enterpriseEnv.EnterprisePairSynergies["enterprise.hyde_brothers|enterprise.rim_billiton"] = 2.4453;
            enterpriseEnv.EnterprisePairSynergies["enterprise.mama_johns|enterprise.raythean"] = -2.1363;
            enterpriseEnv.EnterprisePairSynergies["enterprise.mama_johns|enterprise.rhine_lab"] = 4.4631;
            enterpriseEnv.EnterprisePairSynergies["enterprise.mama_johns|enterprise.rhodes_island"] = -0.9287;
            enterpriseEnv.EnterprisePairSynergies["enterprise.mama_johns|enterprise.rim_billiton"] = 1.9232;
            enterpriseEnv.EnterprisePairSynergies["enterprise.raythean|enterprise.rhine_lab"] = -2.0157;
            enterpriseEnv.EnterprisePairSynergies["enterprise.raythean|enterprise.rhodes_island"] = 0.1312;
            enterpriseEnv.EnterprisePairSynergies["enterprise.raythean|enterprise.rim_billiton"] = -5.4295;
            enterpriseEnv.EnterprisePairSynergies["enterprise.rhine_lab|enterprise.rhodes_island"] = -3.7051;
            enterpriseEnv.EnterprisePairSynergies["enterprise.rhine_lab|enterprise.rim_billiton"] = -2.8725;
            enterpriseEnv.EnterprisePairSynergies["enterprise.rhodes_island|enterprise.rim_billiton"] = -1.1737;
            enterpriseEnv.CityStyleStrategyProfiles["default"] = new CityStyleStrategyOverlay { CityStyleId = "default" };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_city_construction_frontier"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_city_construction_frontier", TargetPlanPriorityBias = -2.8683, DeclarationUrgencyMult = 0.5395, SpecialActionPriorityMult = 0.4243, BoardBuildTempoDelta = 16.1630, RouteRedZoneBiasDelta = -4.8847, EntranceRedRushBias = 3.6053, EntranceFlankAloneBias = -0.9767 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_composite_power_system"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_composite_power_system", TargetPlanPriorityBias = -8.8228, DeclarationUrgencyMult = 1.1624, SpecialActionPriorityMult = 0.5649, BoardBuildTempoDelta = -0.9736, RouteRedZoneBiasDelta = 14.3192, EntranceRedRushBias = -0.8884, EntranceFlankAloneBias = 1.3096 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_core_commercial_area"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_core_commercial_area", TargetPlanPriorityBias = -7.2899, DeclarationUrgencyMult = 2.0294, SpecialActionPriorityMult = 0.6636, BoardBuildTempoDelta = -7.8797, RouteRedZoneBiasDelta = -4.8228, EntranceRedRushBias = -0.6002, EntranceFlankAloneBias = 0.9220 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_efficient_mobile_management_system"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_efficient_mobile_management_system", TargetPlanPriorityBias = 10.4456, DeclarationUrgencyMult = 1.7756, SpecialActionPriorityMult = 0.5807, BoardBuildTempoDelta = -6.3011, RouteRedZoneBiasDelta = 0.0837, EntranceRedRushBias = 0.1785, EntranceFlankAloneBias = -0.9996 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_large_enterprise_park"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_large_enterprise_park", TargetPlanPriorityBias = 6.2432, DeclarationUrgencyMult = 0.3340, SpecialActionPriorityMult = 0.6587, BoardBuildTempoDelta = -0.5326, RouteRedZoneBiasDelta = 5.2716, EntranceRedRushBias = 1.5899, EntranceFlankAloneBias = 1.1216 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_material_relay_station"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_material_relay_station", TargetPlanPriorityBias = -13.5449, DeclarationUrgencyMult = 0.6497, SpecialActionPriorityMult = 1.9757, BoardBuildTempoDelta = 6.2361, RouteRedZoneBiasDelta = -0.1548, EntranceRedRushBias = 4.2227, EntranceFlankAloneBias = -2.1051 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_military_industrial_area"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_military_industrial_area", TargetPlanPriorityBias = -7.3813, DeclarationUrgencyMult = 1.8777, SpecialActionPriorityMult = 1.0936, BoardBuildTempoDelta = -0.1834, RouteRedZoneBiasDelta = -1.5355, EntranceRedRushBias = 0.9992, EntranceFlankAloneBias = 2.9181 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_mobilization_support_system"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_mobilization_support_system", TargetPlanPriorityBias = -2.8383, DeclarationUrgencyMult = 0.5832, SpecialActionPriorityMult = 0.4393, BoardBuildTempoDelta = -7.3188, RouteRedZoneBiasDelta = -0.2360, EntranceRedRushBias = -0.4526, EntranceFlankAloneBias = -1.4250 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_pioneer_command_hub"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_pioneer_command_hub", TargetPlanPriorityBias = 2.3983, DeclarationUrgencyMult = 0.6770, SpecialActionPriorityMult = 0.7847, BoardBuildTempoDelta = -6.1549, RouteRedZoneBiasDelta = -4.1091, EntranceRedRushBias = 1.2056, EntranceFlankAloneBias = -0.2544 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_pioneer_outpost"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_pioneer_outpost", TargetPlanPriorityBias = 8.3818, DeclarationUrgencyMult = 0.7922, SpecialActionPriorityMult = 0.8768, BoardBuildTempoDelta = -3.5273, RouteRedZoneBiasDelta = 0.1440, EntranceRedRushBias = 0.7522, EntranceFlankAloneBias = -0.6374 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_security_district"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_security_district", TargetPlanPriorityBias = -6.2542, DeclarationUrgencyMult = 0.3789, SpecialActionPriorityMult = 1.1376, BoardBuildTempoDelta = -1.8858, RouteRedZoneBiasDelta = -10.3428, EntranceRedRushBias = 1.6631, EntranceFlankAloneBias = 0.0636 };
            enterpriseEnv.CityStyleStrategyProfiles["city_style_source_stone_industrial_hub"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_source_stone_industrial_hub", TargetPlanPriorityBias = -1.2480, DeclarationUrgencyMult = 0.4233, SpecialActionPriorityMult = 1.4493, BoardBuildTempoDelta = 2.2923, RouteRedZoneBiasDelta = -4.9381, EntranceRedRushBias = -0.5462, EntranceFlankAloneBias = 0.0136 };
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
                    var ftBlend = composed.FormulaTuning ?? new TacticalFormulaParams();
                    double priW = Math.Max(0.35, Math.Min(0.90, ftBlend.EnterprisePrimaryBlendWeight));
                    double w1 = (ov1 != null && ov2 != null) ? priW : (ov1 != null ? 1.0 : 0.0);
                    double w2 = (ov1 != null && ov2 != null) ? (1.0 - priW) : (ov2 != null ? 1.0 : 0.0);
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
                        SaleAggressionMult = (ov1?.SaleAggressionMult ?? 1.0) * w1 + (ov2?.SaleAggressionMult ?? 1.0) * w2,
                        EntranceRedRushBias = (ov1?.EntranceRedRushBias ?? 0.0) * w1 + (ov2?.EntranceRedRushBias ?? 0.0) * w2,
                        EntranceFlankAloneBias = (ov1?.EntranceFlankAloneBias ?? 0.0) * w1 + (ov2?.EntranceFlankAloneBias ?? 0.0) * w2
                    };
                    composed.ActiveSeatEnterpriseOverlay = blended;
                    composed.BuildFacilityBoardProgressBonus += blended.FacilityBuildDriveDelta;
                    tuning.RouteStanceRedZoneBias += blended.RouteRedZoneBiasDelta;

                    if (Math.Abs(blended.LateGoldCurveDelta) > 1e-6 && curves.TryGetValue(AssetValueKind.GoldVoucher, out var goldCurve))
                    {
                        // R4-R8 逐步注入后期金券用途修正（R4 由可训比例介入，R5-R8 全额，下界钳制 >= -0.98 保证非负价格）
                        double r4Lead = Math.Max(0.0, Math.Min(1.0, ftBlend.EnterpriseLateGoldR4LeadIn));
                        goldCurve[3] = Math.Max(-0.98, goldCurve[3] + blended.LateGoldCurveDelta * r4Lead);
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
