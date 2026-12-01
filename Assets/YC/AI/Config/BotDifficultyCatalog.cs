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

    [Serializable]
    public sealed class BotParameterBundle
    {
        public string BundleVersion = "yc.bot_bundle.v1";
        public string DifficultyId = "hard";
        public string StyleId = "balanced";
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
            var profile = ValueProfileFactory.CreateDefault();
            var opts = new TacticalScoringOptions();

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
                    opts.EnableConversionCurve = true;
                    opts.EnableLocalSpatialEval = true;
                    opts.EnableOneStepStyleEval = true;
                    opts.EnableConditionPairEval = true;
                    opts.EnableEndgameRoundingEval = true;
                    opts.EnableStrategicBonus = true;
                    opts.Temperature = 0.0;
                    break;
            }

            ApplyStyle(opts, style);

            return new BotParameterBundle
            {
                DifficultyId = difficulty.ToString().ToLowerInvariant(),
                StyleId = StyleName(style),
                ValueProfile = profile,
                ScoringOptions = opts
            };
        }

        public static void ApplyStyle(TacticalScoringOptions opts, BotRelationStyleId style)
        {
            if (opts == null) return;
            switch (style)
            {
                case BotRelationStyleId.Neutral:
                    opts.EnableRelationBonus = false;
                    opts.RelationLambda = 0.0;
                    opts.RelationHalfScale = 30.0;
                    opts.RelationClampLimit = 12.0;
                    break;
                case BotRelationStyleId.Balanced:
                    opts.EnableRelationBonus = true;
                    opts.RelationLambda = 5.0;
                    opts.RelationHalfScale = 30.0;
                    opts.RelationClampLimit = 12.0;
                    break;
                case BotRelationStyleId.Vindictive:
                    opts.EnableRelationBonus = true;
                    opts.RelationLambda = 10.0;
                    opts.RelationHalfScale = 20.0;
                    opts.RelationClampLimit = 20.0;
                    break;
            }
        }

        public static IBotPolicy CreatePolicy(BotDifficultyId difficulty, BotRelationStyleId style, IMapQueryService mapQuery)
        {
            if (difficulty == BotDifficultyId.RandomBaseline)
                return new RandomBaselinePolicy();
            var bundle = CreateBundle(difficulty, style);
            return new TacticalDecisionService(mapQuery, bundle.ValueProfile, bundle.ScoringOptions, bundle.DifficultyId);
        }

        private static string StyleName(BotRelationStyleId style) => style.ToString().ToLowerInvariant();
    }
}
