using System;
using System.Collections.Generic;
using YC.AI.Contracts;
using YC.AI.Policies;
using YC.AI.Tactical;
using YC.AI.Valuation;
using YC.Domain.Maps;

namespace YC.AI.Config
{
    public enum BotDifficultyId
    {
        RandomBaseline,
        Easy,
        Normal,
        Hard
    }

    public enum BotRelationStyleId
    {
        Neutral,    // λ = 0，用于关闭关系倾向的对照
        Balanced,   // λ = 5, H = 30, L = 12
        Vindictive  // λ = 10, H = 20, L = 20
    }

    public enum BotRouteStrategyId
    {
        RedZone,    // 显式指定进红区路线（用于对照测试或玩家手动指定）
        Camp,       // 显式指定蹲坑基建路线（用于对照测试或玩家手动指定）
        Auto        // 交由第三层 StrategicContext 根据地图、红区拥挤度、碎片与样式进度动态自主决策
    }

    public enum BotHardModelPresetId
    {
        Balanced,   // 12-29 14h S1 #1 A_ema（均衡稳健，困难默认）
        Aggressive, // 12-29 14h S2 优胜 hof_Aema_g036（强压对抗）
        Farming     // 12-26 20h 冠军 A_ema（高分经营）
    }

    [Serializable]
    public sealed class BotParameterBundle
    {
        public string BundleVersion = "yc.bot_bundle.v4";
        public string DifficultyId = "hard";
        public string StyleId = "balanced";
        public string RouteStrategyId = "auto";
        public string FallbackBundleId = "random_baseline";
        public ValueProfile ValueProfile;
        public TacticalScoringOptions ScoringOptions = new TacticalScoringOptions();
        public List<string> SupportedExpansions = new List<string> { "core", "enterprise", "infected" };
        public List<string> SupportedModes = new List<string> { "standard", "entrepreneur" };
        public bool IsVerifiedForHighDifficulty = true;
    }

    /// <summary>
    /// P8 版本化难度与行为风格目录：
    /// - 强度档位与关系风格（Neutral / Balanced / Vindictive）严格正交分离。
    /// - 所有难度共用正式规则合法性与本人投影，绝不越权或注入资源。
    /// - 支持回退至合法随机基线。
    /// </summary>
    public static class BotDifficultyCatalog
    {
        public static BotParameterBundle CreateBundle(BotDifficultyId difficulty, BotRelationStyleId style)
        {
            return CreateBundle(difficulty, style, BotRouteStrategyId.Auto);
        }

        public static BotParameterBundle CreateBundle(BotDifficultyId difficulty, BotRelationStyleId style, BotRouteStrategyId route)
        {
            bool isTrainedTier = difficulty == BotDifficultyId.Hard || difficulty == BotDifficultyId.Normal;
            var profile = isTrainedTier
                ? (route == BotRouteStrategyId.Camp ? ValueProfileFactory.CreateCampRouteProfile() : ValueProfileFactory.CreateRedZoneRouteProfile())
                : ValueProfileFactory.CreateDefault();
            var opts = new TacticalScoringOptions
            {
                EnableDynamicRouteStance = isTrainedTier && route == BotRouteStrategyId.Auto,
                FixedRouteStance = isTrainedTier
                    ? (route == BotRouteStrategyId.Camp ? StrategicRouteStance.Camp
                        : route == BotRouteStrategyId.RedZone ? StrategicRouteStance.RedZone
                        : StrategicRouteStance.Undecided)
                    : StrategicRouteStance.Undecided
            };

            switch (difficulty)
            {
                case BotDifficultyId.RandomBaseline:
                    return new BotParameterBundle
                    {
                        DifficultyId = "random_baseline",
                        StyleId = StyleName(style),
                        ValueProfile = ValueProfileFactory.CreateFixedReferenceBaseline(),
                        ScoringOptions = new TacticalScoringOptions
                        {
                            EnableConversionCurve = false,
                            EnableLocalSpatialEval = false,
                            EnableOneStepStyleEval = false,
                            EnableConditionPairEval = false,
                            EnableEndgameRoundingEval = false,
                            EnableStrategicBonus = false,
                            EnableRelationBonus = false
                        }
                    };

                case BotDifficultyId.Easy:
                    opts.EnableConversionCurve = false;
                    opts.EnableLocalSpatialEval = true;
                    opts.EnableOneStepStyleEval = false;
                    opts.EnableConditionPairEval = false;
                    opts.EnableEndgameRoundingEval = false;
                    opts.EnableStrategicBonus = false;
                    opts.Temperature = 12.0;
                    break;

                case BotDifficultyId.Normal:
                    opts.EnableConversionCurve = true;
                    opts.EnableLocalSpatialEval = true;
                    opts.EnableOneStepStyleEval = true;
                    opts.EnableConditionPairEval = true;
                    opts.EnableEndgameRoundingEval = false;
                    opts.EnableStrategicBonus = true;
                    opts.Temperature = 4.5;
                    break;

                case BotDifficultyId.Hard:
                default:
                    if (route == BotRouteStrategyId.Auto)
                    {
                        ValueProfileFactory.ApplyEnterpriseBalancedPreset(profile);
                    }
                    opts.EnableConversionCurve = true;
                    opts.EnableLocalSpatialEval = true;
                    opts.EnableOneStepStyleEval = true;
                    opts.EnableConditionPairEval = true;
                    opts.EnableEndgameRoundingEval = false;
                    opts.EnableStrategicBonus = true;
                    opts.Temperature = 0.0;
                    break;
            }

            ApplyStyle(opts, style);

            return new BotParameterBundle
            {
                DifficultyId = difficulty.ToString().ToLowerInvariant(),
                StyleId = StyleName(style),
                RouteStrategyId = RouteName(route),
                ValueProfile = profile,
                ScoringOptions = opts
            };
        }

        /// <summary>
        /// 按对局推荐比例分配人机路线：4 人机局按 3:1（75% 概率）或 4:0（25% 概率）分配主动进红区与蹲坑路线；
        /// 少于 4 名人机时优先进红区、至多 1 名蹲坑。
        /// </summary>
        public static BotRouteStrategyId[] AssignRoutesForBots(int botCount, int seed)
        {
            if (botCount <= 0) return Array.Empty<BotRouteStrategyId>();
            var routes = new BotRouteStrategyId[botCount];
            for (int i = 0; i < botCount; i++) routes[i] = BotRouteStrategyId.RedZone;
            var rng = new Random(seed);
            if (botCount >= 4)
            {
                // 3:1 或 4:0
                if (rng.Next(4) < 3)
                {
                    routes[rng.Next(botCount)] = BotRouteStrategyId.Camp;
                }
            }
            else if (botCount >= 2 && rng.Next(4) == 0)
            {
                routes[rng.Next(botCount)] = BotRouteStrategyId.Camp;
            }
            return routes;
        }

        public static void ApplyStyle(TacticalScoringOptions opts, BotRelationStyleId style)
        {
            if (opts == null) return;
            switch (style)
            {
                case BotRelationStyleId.Neutral:
                    opts.EnableRelationBonus = false;
                    opts.RelationStyleScale = 0.0;
                    opts.RelationLambda = 0.0;
                    opts.RelationHalfScale = 30.0;
                    opts.RelationClampLimit = 12.0;
                    break;
                case BotRelationStyleId.Balanced:
                    opts.EnableRelationBonus = true;
                    opts.RelationStyleScale = 1.0;
                    opts.RelationLambda = 5.0;
                    opts.RelationHalfScale = 30.0;
                    opts.RelationClampLimit = 12.0;
                    break;
                case BotRelationStyleId.Vindictive:
                    opts.EnableRelationBonus = true;
                    opts.RelationStyleScale = 2.0;
                    opts.RelationLambda = 10.0;
                    opts.RelationHalfScale = 20.0;
                    opts.RelationClampLimit = 20.0;
                    break;
            }
        }

        public static IBotPolicy CreatePolicy(BotDifficultyId difficulty, BotRelationStyleId style, IMapQueryService mapQuery)
        {
            return CreatePolicy(difficulty, style, BotRouteStrategyId.Auto, mapQuery);
        }

        public static IBotPolicy CreatePolicy(BotDifficultyId difficulty, BotRelationStyleId style, BotRouteStrategyId route, IMapQueryService mapQuery)
        {
            return CreatePolicy(difficulty, style, route, mapQuery, effectValueOverrides: null, customPolicyId: null);
        }

        public static IBotPolicy CreatePolicy(
            BotDifficultyId difficulty,
            BotRelationStyleId style,
            BotRouteStrategyId route,
            IMapQueryService mapQuery,
            IDictionary<string, double> effectValueOverrides,
            string customPolicyId = null)
        {
            if (difficulty == BotDifficultyId.RandomBaseline)
                return new RandomBaselinePolicy();
            var bundle = CreateBundle(difficulty, style, route);
            ApplyEffectOverrides(bundle.ValueProfile, effectValueOverrides);
            string policyId = string.IsNullOrWhiteSpace(customPolicyId)
                ? $"{bundle.DifficultyId}_{bundle.RouteStrategyId}"
                : customPolicyId;
            return new TacticalDecisionService(mapQuery, bundle.ValueProfile, bundle.ScoringOptions, policyId);
        }

        public static BotHardModelPresetId MapHardPresetFromRoomStyle(string relationStyleId)
        {
            if (string.Equals(relationStyleId, "vindictive", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(relationStyleId, "aggressive", StringComparison.OrdinalIgnoreCase))
            {
                return BotHardModelPresetId.Aggressive;
            }
            if (string.Equals(relationStyleId, "neutral", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(relationStyleId, "farming", StringComparison.OrdinalIgnoreCase))
            {
                return BotHardModelPresetId.Farming;
            }
            return BotHardModelPresetId.Balanced;
        }

        public static string RoomStyleFromHardPreset(BotHardModelPresetId preset)
        {
            switch (preset)
            {
                case BotHardModelPresetId.Aggressive:
                    return "vindictive";
                case BotHardModelPresetId.Farming:
                    return "neutral";
                default:
                    return "balanced";
            }
        }

        public static bool TryResolveHardPresetByProfileVersion(string profileVersion, out BotHardModelPresetId preset)
        {
            if (string.Equals(profileVersion, ValueProfileFactory.EnterpriseAggressiveVersion, StringComparison.Ordinal))
            {
                preset = BotHardModelPresetId.Aggressive;
                return true;
            }
            if (string.Equals(profileVersion, ValueProfileFactory.EnterpriseFarmingVersion, StringComparison.Ordinal))
            {
                preset = BotHardModelPresetId.Farming;
                return true;
            }
            if (string.Equals(profileVersion, ValueProfileFactory.EnterpriseBalancedVersion, StringComparison.Ordinal))
            {
                preset = BotHardModelPresetId.Balanced;
                return true;
            }
            preset = BotHardModelPresetId.Balanced;
            return false;
        }

        public static BotParameterBundle CreateHardPresetBundle(
            BotHardModelPresetId preset,
            BotRouteStrategyId route = BotRouteStrategyId.Auto)
        {
            var bundle = CreateBundle(BotDifficultyId.Hard, BotRelationStyleId.Balanced, route);
            switch (preset)
            {
                case BotHardModelPresetId.Aggressive:
                    ValueProfileFactory.ApplyEnterpriseAggressivePreset(bundle.ValueProfile);
                    break;
                case BotHardModelPresetId.Farming:
                    ValueProfileFactory.ApplyEnterpriseFarmingPreset(bundle.ValueProfile);
                    break;
                case BotHardModelPresetId.Balanced:
                default:
                    ValueProfileFactory.ApplyEnterpriseBalancedPreset(bundle.ValueProfile);
                    break;
            }
            bundle.StyleId = RoomStyleFromHardPreset(preset);
            return bundle;
        }

        public static IBotPolicy CreateHardPresetPolicy(
            BotHardModelPresetId preset,
            BotRouteStrategyId route,
            IMapQueryService mapQuery,
            IDictionary<string, double> effectValueOverrides = null,
            string customPolicyId = null)
        {
            var bundle = CreateHardPresetBundle(preset, route);
            ApplyEffectOverrides(bundle.ValueProfile, effectValueOverrides);
            string presetTag = preset == BotHardModelPresetId.Aggressive ? "aggressive"
                : preset == BotHardModelPresetId.Farming ? "farming"
                : "balanced";
            string policyId = string.IsNullOrWhiteSpace(customPolicyId)
                ? $"hard_{presetTag}_{bundle.RouteStrategyId}"
                : customPolicyId;
            return new TacticalDecisionService(mapQuery, bundle.ValueProfile, bundle.ScoringOptions, policyId);
        }

        public static void ApplyEffectOverrides(ValueProfile profile, IDictionary<string, double> overrides)
        {
            if (profile == null || overrides == null || overrides.Count == 0) return;
            foreach (var pair in overrides)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || double.IsNaN(pair.Value) || double.IsInfinity(pair.Value)) continue;
                if (profile.EffectReferenceValues.TryGetValue(pair.Key, out var entry) && entry != null)
                {
                    entry.DefaultValue = pair.Value;
                    entry.MinValue = Math.Min(entry.MinValue, pair.Value);
                    entry.MaxValue = Math.Max(entry.MaxValue, pair.Value);
                }
                else
                {
                    profile.EffectReferenceValues[pair.Key] = new EffectReferenceEntry
                    {
                        EffectKey = pair.Key,
                        DefaultValue = pair.Value,
                        MinValue = pair.Value,
                        MaxValue = pair.Value
                    };
                }
            }
            ValueProfileFactory.ValidateProfile(profile);
        }

        private static string StyleName(BotRelationStyleId style) => style.ToString().ToLowerInvariant();
        private static string RouteName(BotRouteStrategyId route) =>
            route == BotRouteStrategyId.Camp ? "camp"
            : route == BotRouteStrategyId.Auto ? "auto"
            : "redzone";
    }
}
