using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YC.AI.Contracts;
using YC.AI.Tactical;
using YC.AI.Valuation;

namespace YC.AI.Config
{
    [Serializable]
    public sealed class BotParameterManifestEntry
    {
        public string Key = string.Empty;
        public string Meaning = string.Empty;
        public string Unit = string.Empty;
        public string Owner = string.Empty;
        public double DefaultValue;
        public List<string> ApplicableModes = new List<string>();
        public double LegalMin;
        public double LegalMax;
        public double SearchMin;
        public double SearchMax;
        public string ComposeMode = "override"; // override | delta | multiplier
        public string CodeReadSite = string.Empty;
        public string Version = "yc.param_manifest.v1";
        public string VerificationCase = "T05";
    }

    [Serializable]
    public sealed class BotParameterManifest
    {
        public string ManifestVersion = "yc.param_manifest.v1";
        public string FactoryProfileVersion = string.Empty;
        public List<BotParameterManifestEntry> Parameters = new List<BotParameterManifestEntry>();
    }

    /// <summary>
    /// 唯一参数解析与指纹服务：
    /// 房间、无头对战与复核工具共用此解析器，确保参数定义、合成方式、关系风格倍率与生效指纹全局一致。
    /// </summary>
    public static class BotConfigResolver
    {
        public const string ManifestVersion = "yc.param_manifest.v1";

        /// <summary>
        /// 统一解析关系加项系数：关系公式只读一次模型系数 FormulaTuning.RelationLambda，再乘风格倍率（Neutral=0, Balanced=1, Vindictive=2）。
        /// 兼容历史仅配置 ScoringOptions.RelationLambda 的旧包（不与 FormulaTuning.RelationLambda 重复相乘）。
        /// </summary>
        public static double ResolveEffectiveRelationLambda(ValueProfile profile, TacticalScoringOptions options)
        {
            if (options == null || !options.EnableRelationBonus)
                return 0.0;

            double modelLambda = profile?.FormulaTuning?.RelationLambda ?? 5.0;
            if (modelLambda <= 0.0)
                return 0.0;

            if (options.RelationStyleScale.HasValue)
            {
                double scale = Math.Max(0.0, options.RelationStyleScale.Value);
                return modelLambda * scale;
            }

            if (options.RelationLambda <= 0.0)
                return 0.0;

            // 兼容旧代码通过 RelationLambda=0/5/10 表达风格倍率的路径：5.0 对应平衡倍率 1.0
            return modelLambda * (options.RelationLambda / 5.0);
        }

        public static double StyleScaleFor(BotRelationStyleId style)
        {
            switch (style)
            {
                case BotRelationStyleId.Neutral: return 0.0;
                case BotRelationStyleId.Vindictive: return 2.0;
                case BotRelationStyleId.Balanced:
                default:
                    return 1.0;
            }
        }

        public static string ComputeConfigFingerprint(
            ValueProfile effectiveProfile,
            TacticalScoringOptions options,
            string envKey,
            string policyVersion,
            string extraKey = "")
        {
            var sb = new StringBuilder(512);
            sb.Append("mv=").Append(ManifestVersion)
              .Append("|pv=").Append(policyVersion ?? string.Empty)
              .Append("|env=").Append(envKey ?? string.Empty)
              .Append("|prof=").Append(effectiveProfile?.ProfileVersion ?? string.Empty)
              .Append("|extra=").Append(extraKey ?? string.Empty);

            if (effectiveProfile != null)
            {
                sb.Append("|ar1=").Append(effectiveProfile.Ar1CharacterHoldThresholdScale.ToString("R", CultureInfo.InvariantCulture))
                  .Append("|opp=").Append(effectiveProfile.OpponentHarmWeight.ToString("R", CultureInfo.InvariantCulture))
                  .Append("|aoc=").Append(effectiveProfile.ActionOpportunityCostScale.ToString("R", CultureInfo.InvariantCulture))
                  .Append("|rza=").Append(effectiveProfile.RedZoneApproachPotential.ToString("R", CultureInfo.InvariantCulture))
                  .Append("|rze=").Append(effectiveProfile.RedZoneEntryBonus.ToString("R", CultureInfo.InvariantCulture))
                  .Append("|cmb=").Append(effectiveProfile.CityMoveBaseBonus.ToString("R", CultureInfo.InvariantCulture))
                  .Append("|csg=").Append(effectiveProfile.CityStyleGapScale.ToString("R", CultureInfo.InvariantCulture))
                  .Append("|bfp=").Append(effectiveProfile.BuildFacilityBoardProgressBonus.ToString("R", CultureInfo.InvariantCulture))
                  .Append("|spa=").Append(effectiveProfile.SpecialActionScale.ToString("R", CultureInfo.InvariantCulture));
                if (effectiveProfile.FormulaTuning != null)
                {
                    sb.Append("|ftRel=").Append(effectiveProfile.FormulaTuning.RelationLambda.ToString("R", CultureInfo.InvariantCulture))
                      .Append("|ftH=").Append(effectiveProfile.FormulaTuning.RelationHalfScale.ToString("R", CultureInfo.InvariantCulture))
                      .Append("|ftL=").Append(effectiveProfile.FormulaTuning.RelationClampLimit.ToString("R", CultureInfo.InvariantCulture));
                }
                if (effectiveProfile.RoundConversionCurves != null)
                {
                    foreach (AssetValueKind kind in Enum.GetValues(typeof(AssetValueKind)))
                    {
                        if (effectiveProfile.RoundConversionCurves.TryGetValue(kind, out var arr) && arr != null)
                        {
                            sb.Append('|').Append((int)kind).Append('=');
                            for (int i = 0; i < arr.Length; i++)
                            {
                                if (i > 0) sb.Append(',');
                                sb.Append(arr[i].ToString("G9", CultureInfo.InvariantCulture));
                            }
                        }
                    }
                }
            }

            if (options != null)
            {
                double effRel = ResolveEffectiveRelationLambda(effectiveProfile, options);
                sb.Append("|opt=")
                  .Append(options.EnableConversionCurve ? '1' : '0')
                  .Append(options.EnableLocalSpatialEval ? '1' : '0')
                  .Append(options.EnableOneStepStyleEval ? '1' : '0')
                  .Append(options.EnableConditionPairEval ? '1' : '0')
                  .Append(options.EnableEndgameRoundingEval ? '1' : '0')
                  .Append(options.EnableStrategicBonus ? '1' : '0')
                  .Append(options.EnableDynamicRouteStance ? '1' : '0')
                  .Append(options.EnableRelationBonus ? '1' : '0')
                  .Append("|t=").Append(options.Temperature.ToString("R", CultureInfo.InvariantCulture))
                  .Append("|erl=").Append(effRel.ToString("R", CultureInfo.InvariantCulture))
                  .Append("|frs=").Append((int)options.FixedRouteStance);
            }

            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
            var hex = new StringBuilder(16);
            for (int i = 0; i < 8; i++)
                hex.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
            return hex.ToString();
        }

        /// <summary>
        /// 从参数包 JSON 统一解析 BotParameterBundle（供房间配置与无头仿真工具共用）。
        /// </summary>
        public static BotParameterBundle LoadBundleFromJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                throw new ArgumentException("参数包 JSON 不能为空。", nameof(json));

            var root = JObject.Parse(json);
            bool inheritCalibratedBase = root["InheritCurrentBaseProfile"]?.Value<bool>() ?? true;
            var profile = inheritCalibratedBase
                ? ValueProfileFactory.CreateRedZoneRouteProfile("yc.value_profile.tuned_overlay")
                : ValueProfileFactory.CreateDefault();

            var vpToken = root["ValueProfile"];
            if (vpToken != null)
            {
                ApplyValueProfilePatch(profile, vpToken);
                ValueProfileFactory.ValidateProfile(profile);
            }

            BotRelationStyleId styleId = ParseStyle(root["StyleId"]?.Value<string>());
            BotRouteStrategyId routeId = ParseRoute(root["RouteStrategyId"]?.Value<string>());
            var opts = BotDifficultyCatalog.CreateBundle(BotDifficultyId.Hard, styleId, routeId).ScoringOptions;

            if (root["ScoringOptions"] is JObject optsObj)
            {
                bool hasExplicitStyleScale = optsObj["RelationStyleScale"] != null;
                bool hasExplicitRelLambda = optsObj["RelationLambda"] != null;
                JsonConvert.PopulateObject(optsObj.ToString(), opts);

                // 如果 JSON 未显式给出 RelationStyleScale，但给出了 RelationLambda 且刚好等于 FormulaTuning.RelationLambda（旧训练包重复写入特征），
                // 则保留 StyleId 对应的单一风格倍率，防止二次缩放！
                if (!hasExplicitStyleScale && hasExplicitRelLambda && profile.FormulaTuning != null)
                {
                    double optLambda = optsObj["RelationLambda"].Value<double>();
                    double ftLambda = profile.FormulaTuning.RelationLambda;
                    if (Math.Abs(optLambda - ftLambda) <= 1e-4 && Math.Abs(optLambda - 5.0) > 1e-4 && Math.Abs(optLambda - 10.0) > 1e-4 && optLambda > 1e-6)
                    {
                        opts.RelationStyleScale = StyleScaleFor(styleId);
                        opts.RelationLambda = 5.0 * opts.RelationStyleScale.Value;
                    }
                    else if (hasExplicitRelLambda)
                    {
                        opts.RelationStyleScale = optLambda / 5.0;
                    }
                }
            }

            return new BotParameterBundle
            {
                BundleVersion = root["BundleVersion"]?.Value<string>() ?? "yc.bot_bundle.v4",
                DifficultyId = root["DifficultyId"]?.Value<string>() ?? "tuned",
                StyleId = root["StyleId"]?.Value<string>() ?? styleId.ToString().ToLowerInvariant(),
                RouteStrategyId = root["RouteStrategyId"]?.Value<string>() ?? routeId.ToString().ToLowerInvariant(),
                ValueProfile = profile,
                ScoringOptions = opts
            };
        }

        private static BotRelationStyleId ParseStyle(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return BotRelationStyleId.Balanced;
            switch (raw.Trim().ToLowerInvariant())
            {
                case "neutral": return BotRelationStyleId.Neutral;
                case "vindictive": return BotRelationStyleId.Vindictive;
                default: return BotRelationStyleId.Balanced;
            }
        }

        private static BotRouteStrategyId ParseRoute(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return BotRouteStrategyId.Auto;
            switch (raw.Trim().ToLowerInvariant())
            {
                case "camp": return BotRouteStrategyId.Camp;
                case "redzone": return BotRouteStrategyId.RedZone;
                default: return BotRouteStrategyId.Auto;
            }
        }

        private static void ApplyValueProfilePatch(ValueProfile profile, JToken vpToken)
        {
            if (vpToken["ProfileVersion"] != null) profile.ProfileVersion = vpToken["ProfileVersion"].Value<string>();
            if (vpToken["OpponentHarmWeight"] != null) profile.OpponentHarmWeight = vpToken["OpponentHarmWeight"].Value<double>();
            if (vpToken["ActionOpportunityCostScale"] != null) profile.ActionOpportunityCostScale = vpToken["ActionOpportunityCostScale"].Value<double>();
            if (vpToken["RedZoneApproachPotential"] != null) profile.RedZoneApproachPotential = vpToken["RedZoneApproachPotential"].Value<double>();
            if (vpToken["RedZoneEntryBonus"] != null) profile.RedZoneEntryBonus = vpToken["RedZoneEntryBonus"].Value<double>();
            if (vpToken["CityMoveBaseBonus"] != null) profile.CityMoveBaseBonus = vpToken["CityMoveBaseBonus"].Value<double>();
            if (vpToken["UnrevealedCityMoveEventScale"] != null) profile.UnrevealedCityMoveEventScale = vpToken["UnrevealedCityMoveEventScale"].Value<double>();
            if (vpToken["HarvestSpatialScale"] != null) profile.HarvestSpatialScale = vpToken["HarvestSpatialScale"].Value<double>();
            if (vpToken["RegionControlScale"] != null) profile.RegionControlScale = vpToken["RegionControlScale"].Value<double>();
            if (vpToken["RegionEarlyWeight"] != null) profile.RegionEarlyWeight = vpToken["RegionEarlyWeight"].Value<double>();
            if (vpToken["RegionAbandonDeficit"] != null) profile.RegionAbandonDeficit = vpToken["RegionAbandonDeficit"].Value<double>();
            if (vpToken["RegionSafeLead"] != null) profile.RegionSafeLead = vpToken["RegionSafeLead"].Value<double>();
            if (vpToken["CityStyleGapScale"] != null) profile.CityStyleGapScale = vpToken["CityStyleGapScale"].Value<double>();
            if (vpToken["BuildFacilityBoardProgressBonus"] != null) profile.BuildFacilityBoardProgressBonus = vpToken["BuildFacilityBoardProgressBonus"].Value<double>();
            if (vpToken["SpecialActionScale"] != null) profile.SpecialActionScale = vpToken["SpecialActionScale"].Value<double>();
            if (vpToken["Ar1CharacterHoldThresholdScale"] != null) profile.Ar1CharacterHoldThresholdScale = vpToken["Ar1CharacterHoldThresholdScale"].Value<double>();

            if (vpToken["RoundConversionCurves"] is JObject curves)
            {
                foreach (var prop in curves.Properties())
                {
                    if (!Enum.TryParse<AssetValueKind>(prop.Name, true, out var kind))
                        throw new InvalidOperationException($"RoundConversionCurves 包含未知资产键 '{prop.Name}'。");
                    if (!(prop.Value is JArray arr) || arr.Count != 8)
                        throw new InvalidOperationException($"RoundConversionCurves['{prop.Name}'] 必须为长度 8 的数组。");
                    profile.RoundConversionCurves[kind] = arr.Select(x => x.Value<double>()).ToArray();
                }
            }
            if (vpToken["EffectRoundCurves"] is JObject effCurves)
            {
                foreach (var prop in effCurves.Properties())
                {
                    if (!(prop.Value is JArray arr) || arr.Count != 8)
                        throw new InvalidOperationException($"EffectRoundCurves['{prop.Name}'] 必须为长度 8 的数组。");
                    profile.EffectRoundCurves[prop.Name] = arr.Select(x => x.Value<double>()).ToArray();
                }
            }
            if (vpToken["StrategicTuning"] != null)
            {
                profile.StrategicTuning = vpToken["StrategicTuning"].ToObject<StrategicTuningParams>() ?? new StrategicTuningParams();
            }
            if (vpToken["FormulaTuning"] != null)
            {
                profile.FormulaTuning = vpToken["FormulaTuning"].ToObject<TacticalFormulaParams>() ?? new TacticalFormulaParams();
            }
            if (vpToken["SpecialMarkerCurves"] is JObject smCurves)
            {
                foreach (var prop in smCurves.Properties())
                {
                    if (!(prop.Value is JArray arr) || arr.Count != 8)
                        throw new InvalidOperationException($"SpecialMarkerCurves['{prop.Name}'] 必须为长度 8 的数组。");
                    profile.SpecialMarkerValues[prop.Name] = new SpecialMarkerValueDefinition
                    {
                        MarkerDefinitionId = prop.Name,
                        RoundValues = arr.Select(x => x.Value<double>()).ToArray(),
                        IsCalibrated = true
                    };
                }
            }
            if (vpToken["ClearEnvironmentProfiles"]?.Value<bool>() == true)
            {
                profile.EnvironmentProfiles.Clear();
            }
            if (vpToken["EnvironmentProfiles"] is JObject envProfiles)
            {
                foreach (var prop in envProfiles.Properties())
                {
                    if (prop.Value is JObject envPatch)
                    {
                        if (profile.EnvironmentProfiles.TryGetValue(prop.Name, out var existingEnv) && existingEnv != null)
                        {
                            JsonConvert.PopulateObject(envPatch.ToString(), existingEnv);
                            existingEnv.EnvironmentKey = prop.Name;
                        }
                        else
                        {
                            var envObj = envPatch.ToObject<RuleEnvironmentProfile>();
                            if (envObj != null)
                            {
                                envObj.EnvironmentKey = prop.Name;
                                profile.EnvironmentProfiles[prop.Name] = envObj;
                            }
                        }
                    }
                }
            }
            if (vpToken["EntrepreneurProfiles"] is JObject entProfiles)
            {
                foreach (var prop in entProfiles.Properties())
                {
                    if (prop.Value is JObject entPatch)
                    {
                        if (profile.EntrepreneurProfiles.TryGetValue(prop.Name, out var existingEnt) && existingEnt != null)
                        {
                            JsonConvert.PopulateObject(envPatchOrNull(entPatch).ToString(), existingEnt);
                            existingEnt.EntrepreneurId = prop.Name;
                        }
                        else
                        {
                            var ep = entPatch.ToObject<EntrepreneurLayer3Params>();
                            if (ep != null)
                            {
                                ep.EntrepreneurId = prop.Name;
                                profile.EntrepreneurProfiles[prop.Name] = ep;
                            }
                        }
                    }
                }
            }
            if (vpToken["ReferencePrices"] is JObject refPrices)
            {
                foreach (var prop in refPrices.Properties())
                {
                    if (Enum.TryParse<AssetValueKind>(prop.Name, true, out var kind) &&
                        (prop.Value.Type == JTokenType.Float || prop.Value.Type == JTokenType.Integer))
                    {
                        profile.ReferencePrices[kind] = prop.Value.Value<double>();
                    }
                }
            }
            if (vpToken["EffectReferenceValues"] is JObject effRefs)
            {
                foreach (var prop in effRefs.Properties())
                {
                    double? val = null;
                    if (prop.Value.Type == JTokenType.Float || prop.Value.Type == JTokenType.Integer)
                        val = prop.Value.Value<double>();
                    else if (prop.Value is JObject obj && obj["DefaultValue"] != null)
                        val = obj["DefaultValue"].Value<double>();
                    if (val.HasValue && !double.IsNaN(val.Value) && !double.IsInfinity(val.Value))
                    {
                        if (profile.EffectReferenceValues.TryGetValue(prop.Name, out var entry) && entry != null)
                        {
                            entry.DefaultValue = val.Value;
                            entry.MinValue = Math.Min(entry.MinValue, val.Value);
                            entry.MaxValue = Math.Max(entry.MaxValue, val.Value);
                        }
                        else
                        {
                            profile.EffectReferenceValues[prop.Name] = new EffectReferenceEntry
                            {
                                EffectKey = prop.Name,
                                DefaultValue = val.Value,
                                MinValue = val.Value,
                                MaxValue = val.Value
                            };
                        }
                    }
                }
            }
        }

        private static JObject envPatchOrNull(JObject obj) => obj ?? new JObject();

        public static BotParameterManifest ExportParameterManifest(ValueProfile factoryProfile = null)
        {
            var profile = factoryProfile ?? ValueProfileFactory.CreateDefault();
            var allModes = new List<string> { "core", "enterprise", "infected", "entrepreneur" };
            var manifest = new BotParameterManifest
            {
                ManifestVersion = ManifestVersion,
                FactoryProfileVersion = profile.ProfileVersion
            };

            void Add(string key, string meaning, string unit, string owner, double defVal,
                double legalMin, double legalMax, double searchMin, double searchMax,
                string composeMode, string readSite, List<string> modes = null)
            {
                manifest.Parameters.Add(new BotParameterManifestEntry
                {
                    Key = key,
                    Meaning = meaning,
                    Unit = unit,
                    Owner = owner,
                    DefaultValue = defVal,
                    ApplicableModes = modes ?? new List<string>(allModes),
                    LegalMin = legalMin,
                    LegalMax = legalMax,
                    SearchMin = searchMin,
                    SearchMax = searchMax,
                    ComposeMode = composeMode,
                    CodeReadSite = readSite,
                    Version = ManifestVersion,
                    VerificationCase = "T05"
                });
            }

            Add("ar1_hold_scale", "AR1 角色留牌阈值缩放系数", "ratio", "StrategicContextService",
                profile.Ar1CharacterHoldThresholdScale, 0.0, 5.0, 0.0, 3.0, "override",
                "ValueProfile.Ar1CharacterHoldThresholdScale");
            Add("cp_approach", "蹲坑路线红区接近势能", "value_unit", "SpatialValuationService",
                0.90, -12.0, 32.0, -6.0, 24.0, "override",
                "RouteOverlaySpec.RedZoneApproachPotential");
            Add("ft_rel_lambda", "关系账本基础响应系数", "value_unit", "InteractionLedgerService",
                profile.FormulaTuning?.RelationLambda ?? 5.0, 0.0, 30.0, 0.0, 15.0, "override",
                "BotConfigResolver.ResolveEffectiveRelationLambda");
            Add("style_relation_scale", "房间关系风格倍率（Neutral=0, Balanced=1, Vindictive=2）", "multiplier", "BotDifficultyCatalog",
                1.0, 0.0, 4.0, 0.0, 2.0, "multiplier",
                "TacticalScoringOptions.RelationStyleScale");
            Add("ft_opp_harm", "对手损益竞争权重", "ratio", "EffectSpecValuationAnalyzer",
                profile.FormulaTuning?.OpponentHarmWeight ?? 0.37, 0.0, 2.0, 0.0, 1.2, "override",
                "ValueProfile.OpponentHarmWeight");

            return manifest;
        }
    }
}
