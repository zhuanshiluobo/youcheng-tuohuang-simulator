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

        /// <summary>
        /// 仅基于实际生效的 ValueProfile 全部数值字段生成规范化指纹，供定价缓存、窗口身份与同版本参数隔离使用。
        /// 任意影响估值的价格、曲线、公式、战略或激活叠加参数变化均必改变指纹；等价配置严格产生相同指纹。
        /// 运行时单环境已合成配置不再重复遍历休眠的多模式母包字典，避免热路径反射分配膨胀。
        /// </summary>
        public static string ComputeProfileFingerprint(ValueProfile effectiveProfile)
        {
            var sb = new StringBuilder(2048);
            sb.Append("mv=").Append(ManifestVersion);
            AppendCanonicalProfile(sb, effectiveProfile, envKey: null, includeMultiEnvBundle: false);
            return HashShortSha256(sb.ToString());
        }

        public static string ComputeConfigFingerprint(
            ValueProfile effectiveProfile,
            TacticalScoringOptions options,
            string envKey,
            string policyVersion,
            string extraKey = "")
        {
            bool includeMultiEnvBundle = string.IsNullOrEmpty(envKey);
            var sb = new StringBuilder(includeMultiEnvBundle ? 4096 : 2560);
            sb.Append("mv=").Append(ManifestVersion)
              .Append("|pv=").Append(policyVersion ?? string.Empty)
              .Append("|env=").Append(envKey ?? string.Empty)
              .Append("|extra=").Append(extraKey ?? string.Empty);

            AppendCanonicalProfile(sb, effectiveProfile, envKey, includeMultiEnvBundle);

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
                if (options.RedZoneOverlay != null)
                {
                    sb.Append("|rzo=");
                    AppendCanonicalObject(sb, options.RedZoneOverlay);
                }
                if (options.CampOverlay != null)
                {
                    sb.Append("|cpo=");
                    AppendCanonicalObject(sb, options.CampOverlay);
                }
            }

            return HashShortSha256(sb.ToString());
        }

        private static void AppendCanonicalProfile(StringBuilder sb, ValueProfile effectiveProfile, string envKey = null, bool includeMultiEnvBundle = false)
        {
            if (effectiveProfile == null)
            {
                sb.Append("|prof=null");
                return;
            }

            sb.Append("|prof=").Append(effectiveProfile.ProfileVersion ?? string.Empty);

            // 1. 第一层参考价与效果参考值（有序全量纳入，确保修改任一参考价必变指纹）
            if (effectiveProfile.ReferencePrices != null)
            {
                sb.Append("|rp=");
                foreach (AssetValueKind kind in Enum.GetValues(typeof(AssetValueKind)))
                {
                    if (effectiveProfile.ReferencePrices.TryGetValue(kind, out double rp))
                        sb.Append((int)kind).Append(':').Append(rp.ToString("R", CultureInfo.InvariantCulture)).Append(';');
                }
            }
            if (effectiveProfile.EffectReferenceValues != null && effectiveProfile.EffectReferenceValues.Count > 0)
            {
                sb.Append("|erv=");
                AppendCanonicalObject(sb, effectiveProfile.EffectReferenceValues);
            }

            // 2. 全量回合曲线（资源 + 效果）与特殊标记价值
            if (effectiveProfile.RoundConversionCurves != null)
            {
                sb.Append("|rc=");
                foreach (AssetValueKind kind in Enum.GetValues(typeof(AssetValueKind)))
                {
                    if (effectiveProfile.RoundConversionCurves.TryGetValue(kind, out var arr) && arr != null)
                    {
                        sb.Append((int)kind).Append('=');
                        for (int i = 0; i < arr.Length; i++)
                        {
                            if (i > 0) sb.Append(',');
                            sb.Append(arr[i].ToString("R", CultureInfo.InvariantCulture));
                        }
                        sb.Append(';');
                    }
                }
            }
            if (effectiveProfile.EffectRoundCurves != null && effectiveProfile.EffectRoundCurves.Count > 0)
            {
                sb.Append("|erc=");
                foreach (var kv in effectiveProfile.EffectRoundCurves.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    if (kv.Value == null) continue;
                    sb.Append(kv.Key).Append('=');
                    for (int i = 0; i < kv.Value.Length; i++)
                    {
                        if (i > 0) sb.Append(',');
                        sb.Append(kv.Value[i].ToString("R", CultureInfo.InvariantCulture));
                    }
                    sb.Append(';');
                }
            }
            if (effectiveProfile.SpecialMarkerValues != null && effectiveProfile.SpecialMarkerValues.Count > 0)
            {
                sb.Append("|smv=");
                AppendCanonicalObject(sb, effectiveProfile.SpecialMarkerValues);
            }

            // 3. 顶层全部标量系数
            sb.Append("|sc=")
              .Append(effectiveProfile.ActionOpportunityCostScale.ToString("R", CultureInfo.InvariantCulture)).Append(',')
              .Append(effectiveProfile.OpponentHarmWeight.ToString("R", CultureInfo.InvariantCulture)).Append(',')
              .Append(effectiveProfile.RedZoneApproachPotential.ToString("R", CultureInfo.InvariantCulture)).Append(',')
              .Append(effectiveProfile.RedZoneEntryBonus.ToString("R", CultureInfo.InvariantCulture)).Append(',')
              .Append(effectiveProfile.CityMoveBaseBonus.ToString("R", CultureInfo.InvariantCulture)).Append(',')
              .Append(effectiveProfile.UnrevealedCityMoveEventScale.ToString("R", CultureInfo.InvariantCulture)).Append(',')
              .Append(effectiveProfile.HarvestSpatialScale.ToString("R", CultureInfo.InvariantCulture)).Append(',')
              .Append(effectiveProfile.RegionControlScale.ToString("R", CultureInfo.InvariantCulture)).Append(',')
              .Append(effectiveProfile.RegionEarlyWeight.ToString("R", CultureInfo.InvariantCulture)).Append(',')
              .Append(effectiveProfile.RegionAbandonDeficit.ToString("R", CultureInfo.InvariantCulture)).Append(',')
              .Append(effectiveProfile.RegionSafeLead.ToString("R", CultureInfo.InvariantCulture)).Append(',')
              .Append(effectiveProfile.CityStyleGapScale.ToString("R", CultureInfo.InvariantCulture)).Append(',')
              .Append(effectiveProfile.BuildFacilityBoardProgressBonus.ToString("R", CultureInfo.InvariantCulture)).Append(',')
              .Append(effectiveProfile.SpecialActionScale.ToString("R", CultureInfo.InvariantCulture)).Append(',')
              .Append(effectiveProfile.Ar1CharacterHoldThresholdScale.ToString("R", CultureInfo.InvariantCulture));

            // 4. 终局计分、全量 FormulaTuning、StrategicTuning 与已激活叠加层（按键排序规范序列化，零遗漏）
            sb.Append("|end=");
            AppendCanonicalObject(sb, effectiveProfile.ScoringConfig);
            sb.Append("|st=");
            AppendCanonicalObject(sb, effectiveProfile.StrategicTuning);
            sb.Append("|ft=");
            AppendCanonicalObject(sb, effectiveProfile.FormulaTuning);
            if (effectiveProfile.ActiveEntrepreneurTuning != null)
            {
                sb.Append("|ent=");
                AppendCanonicalObject(sb, effectiveProfile.ActiveEntrepreneurTuning);
            }
            if (effectiveProfile.ActiveSeatEnterpriseOverlay != null)
            {
                sb.Append("|sEnt=");
                AppendCanonicalObject(sb, effectiveProfile.ActiveSeatEnterpriseOverlay);
            }
            if (effectiveProfile.ActiveSeatCityStyleOverlay != null)
            {
                sb.Append("|sStyle=");
                AppendCanonicalObject(sb, effectiveProfile.ActiveSeatCityStyleOverlay);
            }
            if (effectiveProfile.ActiveEnterpriseProfiles != null && effectiveProfile.ActiveEnterpriseProfiles.Count > 0)
            {
                sb.Append("|aEnt=");
                AppendCanonicalObject(sb, effectiveProfile.ActiveEnterpriseProfiles);
            }
            if (effectiveProfile.ActiveEnterprisePairSynergies != null && effectiveProfile.ActiveEnterprisePairSynergies.Count > 0)
            {
                sb.Append("|aSyn=");
                AppendCanonicalObject(sb, effectiveProfile.ActiveEnterprisePairSynergies);
            }
            if (effectiveProfile.ActiveCityStyleProfiles != null && effectiveProfile.ActiveCityStyleProfiles.Count > 0)
            {
                sb.Append("|aStyle=");
                AppendCanonicalObject(sb, effectiveProfile.ActiveCityStyleProfiles);
            }
            // 5. 当计算完整母包持久化指纹（includeMultiEnvBundle=true，如 BotPersistenceState）或显式指定单环境键时，
            //    纳入对应模式与企业家覆盖层，确保改动任一 EnvironmentProfiles / EntrepreneurProfiles 必变存档指纹，
            //    同时避免已合成运行时配置在热路径中重复序列化全部 4 套休眠环境字典。
            if (includeMultiEnvBundle)
            {
                if (effectiveProfile.EnvironmentProfiles != null && effectiveProfile.EnvironmentProfiles.Count > 0)
                {
                    sb.Append("|envProfs=");
                    AppendCanonicalObject(sb, effectiveProfile.EnvironmentProfiles);
                }
                if (effectiveProfile.EntrepreneurProfiles != null && effectiveProfile.EntrepreneurProfiles.Count > 0)
                {
                    sb.Append("|entProfs=");
                    AppendCanonicalObject(sb, effectiveProfile.EntrepreneurProfiles);
                }
            }
            else if (!string.IsNullOrEmpty(envKey) &&
                     effectiveProfile.EnvironmentProfiles != null &&
                     effectiveProfile.EnvironmentProfiles.TryGetValue(envKey, out var envOverride))
            {
                sb.Append("|envOv[").Append(envKey).Append("]=");
                AppendCanonicalObject(sb, envOverride);
            }
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, System.Reflection.FieldInfo[]> SortedFieldsCache =
            new System.Collections.Concurrent.ConcurrentDictionary<Type, System.Reflection.FieldInfo[]>();

        private static void AppendCanonicalObject(StringBuilder sb, object value)
        {
            if (value == null)
            {
                sb.Append("null");
                return;
            }
            AppendCanonicalValue(sb, value, 0);
        }

        private static void AppendCanonicalValue(StringBuilder sb, object value, int depth)
        {
            if (value == null || depth > 8)
            {
                sb.Append("null");
                return;
            }

            switch (value)
            {
                case double d:
                    sb.Append(d.ToString("R", CultureInfo.InvariantCulture));
                    return;
                case float f:
                    sb.Append(f.ToString("R", CultureInfo.InvariantCulture));
                    return;
                case int i:
                    sb.Append(i.ToString(CultureInfo.InvariantCulture));
                    return;
                case long l:
                    sb.Append(l.ToString(CultureInfo.InvariantCulture));
                    return;
                case bool b:
                    sb.Append(b ? '1' : '0');
                    return;
                case string s:
                    sb.Append(s);
                    return;
                case Enum e:
                    sb.Append(Convert.ToInt64(e, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
                    return;
                case double[] dArr:
                    sb.Append('[');
                    for (int idx = 0; idx < dArr.Length; idx++)
                    {
                        if (idx > 0) sb.Append(',');
                        sb.Append(dArr[idx].ToString("R", CultureInfo.InvariantCulture));
                    }
                    sb.Append(']');
                    return;
            }

            if (value is System.Collections.IDictionary dict)
            {
                sb.Append('{');
                var entries = new List<(string Key, object Val)>(dict.Count);
                foreach (System.Collections.DictionaryEntry de in dict)
                {
                    string k = de.Key is Enum ek
                        ? Convert.ToInt64(ek, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)
                        : (de.Key?.ToString() ?? string.Empty);
                    entries.Add((k, de.Value));
                }
                entries.Sort((a, b) => StringComparer.Ordinal.Compare(a.Key, b.Key));
                for (int idx = 0; idx < entries.Count; idx++)
                {
                    if (idx > 0) sb.Append(',');
                    sb.Append(entries[idx].Key).Append(':');
                    AppendCanonicalValue(sb, entries[idx].Val, depth + 1);
                }
                sb.Append('}');
                return;
            }

            if (value is System.Collections.IEnumerable seq)
            {
                sb.Append('[');
                bool first = true;
                foreach (var item in seq)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    AppendCanonicalValue(sb, item, depth + 1);
                }
                sb.Append(']');
                return;
            }

            var type = value.GetType();
            var fields = SortedFieldsCache.GetOrAdd(type, t =>
                t.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public)
                 .OrderBy(fi => fi.Name, StringComparer.Ordinal)
                 .ToArray());
            sb.Append('{');
            for (int idx = 0; idx < fields.Length; idx++)
            {
                if (idx > 0) sb.Append(',');
                var fi = fields[idx];
                sb.Append(fi.Name).Append(':');
                AppendCanonicalValue(sb, fi.GetValue(value), depth + 1);
            }
            sb.Append('}');
        }

        private static string HashShortSha256(string payload)
        {
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(payload));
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
            var entModes = new List<string> { "enterprise", "infected", "entrepreneur" };
            var entOnlyModes = new List<string> { "enterprise" };
            var infModes = new List<string> { "infected", "entrepreneur" };
            var epModes = new List<string> { "entrepreneur" };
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

            void AddCurve8(string prefix, string meaning, string owner, double defVal, double lo, double hi, string readSite, List<string> modes = null)
            {
                for (int r = 1; r <= 8; r++)
                {
                    Add($"{prefix}_r{r}", $"{meaning}（第{r}回合）", "ratio", owner, defVal,
                        Math.Min(-1.5, lo), Math.Max(4.0, hi), lo, hi, "override", $"{readSite}[{r - 1}]", modes);
                }
            }

            // A. 5 条资源 8 回合转化曲线 (40 维)
            AddCurve8("gold", "金券转化曲线", "ValueProfileService", 0.0, -0.95, 2.60, "ValueProfile.RoundConversionCurves[GoldVoucher]");
            AddCurve8("ori", "源岩转化曲线", "ValueProfileService", 0.0, -0.95, 2.50, "ValueProfile.RoundConversionCurves[Originium]");
            AddCurve8("shard", "源石碎转化曲线", "ValueProfileService", 0.0, -0.95, 2.50, "ValueProfile.RoundConversionCurves[OriginiumShard]");
            AddCurve8("iron", "异铁转化曲线", "ValueProfileService", 0.0, -0.95, 2.50, "ValueProfile.RoundConversionCurves[Iron]");
            AddCurve8("pure", "至纯源石转化曲线", "ValueProfileService", 0.0, -0.95, 2.50, "ValueProfile.RoundConversionCurves[PureOriginium]");

            // B. 20 条原子效果 8 回合价值曲线 (160 维)
            var effCurves = new (string Prefix, string Key, double Hi, List<string> Modes)[]
            {
                ("eff_place", "influence.place", 2.50, allModes),
                ("eff_remove", "influence.remove", 2.50, allModes),
                ("eff_replace", "influence.replace", 2.50, allModes),
                ("eff_move_inf", "influence.move", 2.50, allModes),
                ("eff_rem_own", "influence.remove_own", 2.50, allModes),
                ("eff_rem_marker", "card.remove_marker", 2.50, allModes),
                ("eff_discard", "card.discard_hand", 2.50, allModes),
                ("eff_main_act", "action.main", 2.50, allModes),
                ("eff_cover", "character.cover", 2.50, allModes),
                ("eff_build", "facility.build", 2.50, allModes),
                ("eff_city_move", "city.move", 2.50, allModes),
                ("eff_harvest", "location.harvest", 2.50, allModes),
                ("eff_ev_green", "event.green", 2.50, allModes),
                ("eff_ev_yellow", "event.yellow", 2.50, allModes),
                ("eff_ev_red", "event.red", 2.50, allModes),
                ("eff_upg", "enterprise.upgrade", 2.60, entModes),
                ("eff_spec", "enterprise.special", 2.60, entModes),
                ("eff_contract", "reward.contract", 2.50, entModes),
                ("eff_disp", "operator.dispatch", 2.50, infModes),
                ("eff_honor", "reward.honor", 2.50, infModes),
            };
            foreach (var ec in effCurves)
            {
                AddCurve8(ec.Prefix, $"效果曲线 {ec.Key}", "ValueProfileService", 0.0, -1.00, ec.Hi, $"ValueProfile.EffectRoundCurves[{ec.Key}]", ec.Modes);
            }

            // C. 第三层战略规划与留牌参数 (14 维)
            var st = profile.StrategicTuning ?? new StrategicTuningParams();
            Add("ar1_hold_scale", "AR1 角色留牌阈值缩放系数", "ratio", "StrategicContextService", profile.Ar1CharacterHoldThresholdScale, 0.0, 5.0, 0.0, 3.0, "override", "ValueProfile.Ar1CharacterHoldThresholdScale");
            Add("route_rz_bias", "红区路线姿态偏置", "value_unit", "StrategicContextService", st.RouteStanceRedZoneBias, -30.0, 30.0, -18.0, 18.0, "override", "StrategicTuning.RouteStanceRedZoneBias");
            Add("style_cell_penalty", "样式占用格子惩罚", "value_unit", "StrategicContextService", st.StyleCellPenalty, 0.0, 30.0, 0.0, 18.0, "override", "StrategicTuning.StyleCellPenalty");
            Add("reservation_scale", "资源预留权重倍率", "ratio", "StrategicContextService", st.ReservationWeightScale, 0.0, 6.0, 0.0, 4.0, "override", "StrategicTuning.ReservationWeightScale");
            Add("liquidation_scale", "末期清算压力倍率", "ratio", "StrategicContextService", st.LiquidationPressureScale, 0.0, 6.0, 0.0, 4.0, "override", "StrategicTuning.LiquidationPressureScale");
            Add("score_conv_scale", "资源转分倾向倍率", "ratio", "StrategicContextService", st.ScoreConversionScale, 0.0, 6.0, 0.0, 4.0, "override", "StrategicTuning.ScoreConversionScale");
            Add("remove_own_syn_scale", "自拆影响力联动倍率", "ratio", "StrategicContextService", st.RemoveOwnSynergyScale, 0.0, 6.0, 0.0, 3.5, "override", "StrategicTuning.RemoveOwnSynergyScale");
            Add("ent_coop_scale", "企业合作加成倍率", "ratio", "StrategicContextService", st.EnterpriseCoopBonusScale, 0.0, 6.0, 0.0, 4.0, "override", "StrategicTuning.EnterpriseCoopBonusScale", entModes);
            Add("wild_style_penalty", "万能设施占格惩罚", "value_unit", "StrategicContextService", st.WildcardStyleCellPenalty, 0.0, 25.0, 0.0, 15.0, "override", "StrategicTuning.WildcardStyleCellPenalty", infModes);
            Add("wild_high_style_b", "万能设施高分样式加成", "value_unit", "StrategicContextService", st.WildcardHighStyleBonus, -10.0, 40.0, -5.0, 24.0, "override", "StrategicTuning.WildcardHighStyleBonus", infModes);
            Add("wild_build_early", "万能设施前期建设加成", "value_unit", "StrategicContextService", st.WildcardBuildBonusEarly, -10.0, 40.0, -5.0, 28.0, "override", "StrategicTuning.WildcardBuildBonusEarly", infModes);
            Add("wild_build_late", "万能设施后期建设加成", "value_unit", "StrategicContextService", st.WildcardBuildBonusLate, -10.0, 40.0, -5.0, 24.0, "override", "StrategicTuning.WildcardBuildBonusLate", infModes);
            Add("wild_retire_bonus", "万能设施回盒腾槽加成", "value_unit", "StrategicContextService", st.WildcardRetireSlotBonus, -10.0, 40.0, -5.0, 24.0, "override", "StrategicTuning.WildcardRetireSlotBonus", infModes);
            Add("dispatch_uses_scale", "干员特派期望使用次数倍率", "ratio", "StrategicContextService", st.DispatchExpectedUsesScale, 0.0, 6.0, 0.0, 3.5, "override", "StrategicTuning.DispatchExpectedUsesScale", infModes);

            // D. 红区 / 蹲坑双姿态方向盘 (20 维)
            var routeSpecs = new (string Key, string Desc, double Def, double Lo, double Hi, string Field)[]
            {
                ("rz_opp_cost", "红区主行动机会成本倍率", 1.45, 0.20, 3.00, "RedZoneOverlay.ActionOpportunityCostScale"),
                ("rz_approach", "红区接近势能", 9.20, 0.00, 32.00, "RedZoneOverlay.RedZoneApproachPotential"),
                ("rz_entry", "红区进入奖励", 12.13, 0.00, 36.00, "RedZoneOverlay.RedZoneEntryBonus"),
                ("rz_move_base", "红区移城基础奖励", 2.00, -6.00, 24.00, "RedZoneOverlay.CityMoveBaseBonus"),
                ("rz_unrev_scale", "红区未揭露事件倍率", 1.10, 0.00, 3.50, "RedZoneOverlay.UnrevealedCityMoveEventScale"),
                ("rz_harvest_scale", "红区采集空间倍率", 0.70, 0.05, 3.00, "RedZoneOverlay.HarvestSpatialScale"),
                ("rz_region_scale", "红区区控倍率", 0.68, 0.05, 3.50, "RedZoneOverlay.RegionControlScale"),
                ("rz_style_gap", "红区样式逼近倍率", 1.05, 0.05, 4.00, "RedZoneOverlay.CityStyleGapScale"),
                ("rz_build_prog", "红区建房进度奖励", 11.50, -2.00, 32.00, "RedZoneOverlay.BuildFacilityBoardProgressBonus"),
                ("rz_special_scale", "红区特动倍率", 1.08, 0.10, 3.20, "RedZoneOverlay.SpecialActionScale"),
                ("cp_opp_cost", "蹲坑主行动机会成本倍率", 0.84, 0.20, 3.00, "CampOverlay.ActionOpportunityCostScale"),
                ("cp_approach", "蹲坑路线红区接近势能", 2.50, -6.00, 24.00, "CampOverlay.RedZoneApproachPotential"),
                ("cp_entry", "蹲坑红区进入奖励", 4.00, 0.00, 28.00, "CampOverlay.RedZoneEntryBonus"),
                ("cp_move_base", "蹲坑移城基础奖励", 4.25, -6.00, 24.00, "CampOverlay.CityMoveBaseBonus"),
                ("cp_unrev_scale", "蹲坑未揭露事件倍率", 1.34, 0.00, 3.50, "CampOverlay.UnrevealedCityMoveEventScale"),
                ("cp_harvest_scale", "蹲坑采集空间倍率", 0.49, 0.05, 3.00, "CampOverlay.HarvestSpatialScale"),
                ("cp_region_scale", "蹲坑区控倍率", 1.13, 0.05, 3.50, "CampOverlay.RegionControlScale"),
                ("cp_style_gap", "蹲坑样式逼近倍率", 1.65, 0.05, 4.00, "CampOverlay.CityStyleGapScale"),
                ("cp_build_prog", "蹲坑建房进度奖励", 9.50, -2.00, 32.00, "CampOverlay.BuildFacilityBoardProgressBonus"),
                ("cp_special_scale", "蹲坑特动倍率", 1.15, 0.10, 3.20, "CampOverlay.SpecialActionScale"),
            };
            foreach (var rs in routeSpecs)
            {
                Add(rs.Key, rs.Desc, "value_unit", "SpatialValuationService", rs.Def,
                    Math.Min(-12.0, rs.Lo), Math.Max(48.0, rs.Hi), rs.Lo, rs.Hi, "override", rs.Field);
            }

            // E. 全量 TacticalFormulaParams (422 维)
            var ft = profile.FormulaTuning ?? new TacticalFormulaParams();
            var formulaSpecs = new (string Key, double Def, double Lo, double Hi, string Field, List<string> Modes)[]
            {
                ("ft_opp_harm", ft.OpponentHarmWeight, 0.00, 1.20, "FormulaTuning.OpponentHarmWeight", allModes),
                ("ft_reg_early_w", ft.RegionEarlyWeight, 0.02, 1.00, "FormulaTuning.RegionEarlyWeight", allModes),
                ("ft_reg_abandon", ft.RegionAbandonDeficit, 0.80, 8.00, "FormulaTuning.RegionAbandonDeficit", allModes),
                ("ft_reg_safe_lead", ft.RegionSafeLead, 0.80, 8.00, "FormulaTuning.RegionSafeLead", allModes),
                ("ft_reg_round_exp", ft.RegionRoundExponent, 0.30, 3.50, "FormulaTuning.RegionRoundExponent", allModes),
                ("ft_reg_lead_base", ft.RegionLeadScaleBase, 0.20, 1.50, "FormulaTuning.RegionLeadScaleBase", allModes),
                ("ft_reg_lead_decay", ft.RegionLeadScaleDecay, 0.00, 0.60, "FormulaTuning.RegionLeadScaleDecay", allModes),
                ("ft_reg_wintie_base", ft.RegionWinTieBaseProb, 0.05, 0.70, "FormulaTuning.RegionWinTieBaseProb", allModes),
                ("ft_reg_wintie_decay", ft.RegionWinTieDecay, 0.00, 0.40, "FormulaTuning.RegionWinTieDecay", allModes),
                ("ft_reg_tie_base", ft.RegionTieProbBase, 0.02, 0.60, "FormulaTuning.RegionTieProbBase", allModes),
                ("ft_reg_tie_decay", ft.RegionTieProbDecay, 0.00, 0.35, "FormulaTuning.RegionTieProbDecay", allModes),
                ("ft_reg_def_base", ft.RegionDeficitProbBase, 0.00, 0.55, "FormulaTuning.RegionDeficitProbBase", allModes),
                ("ft_reg_def_exp", ft.RegionDeficitExponent, 0.50, 3.50, "FormulaTuning.RegionDeficitExponent", allModes),
                ("ft_rz_loc_mult", ft.RedZoneLocationHarvestMult, 0.20, 3.50, "FormulaTuning.RedZoneLocationHarvestMult", allModes),
                ("ft_out_loc_mult", ft.OuterZoneLocationHarvestMult, 0.10, 2.50, "FormulaTuning.OuterZoneLocationHarvestMult", allModes),
                ("ft_harv_offset", ft.HarvestBaseOffset, 0.00, 2.00, "FormulaTuning.HarvestBaseOffset", allModes),
                ("ft_harv_slope", ft.HarvestPerRoundSlope, 0.05, 1.20, "FormulaTuning.HarvestPerRoundSlope", allModes),
                ("ft_harv_cap", ft.HarvestHorizonCap, 1.00, 7.50, "FormulaTuning.HarvestHorizonCap", allModes),
                ("ft_harv_slot_scale", ft.HarvestSlotScale, 0.05, 1.20, "FormulaTuning.HarvestSlotScale", allModes),
                ("ft_exp_yield_scale", ft.ExploreFutureYieldScale, 0.00, 1.50, "FormulaTuning.ExploreFutureYieldScale", allModes),
                ("ft_unrev_red_u", ft.UnrevealedRedExpectedUnits, 0.50, 5.00, "FormulaTuning.UnrevealedRedExpectedUnits", allModes),
                ("ft_unrev_yel_u", ft.UnrevealedYellowExpectedUnits, 0.30, 4.50, "FormulaTuning.UnrevealedYellowExpectedUnits", allModes),
                ("ft_unrev_grn_u", ft.UnrevealedGreenExpectedUnits, 0.20, 4.00, "FormulaTuning.UnrevealedGreenExpectedUnits", allModes),
                ("ft_cdest_self_w", ft.CityDestSelfWeight, 0.10, 1.50, "FormulaTuning.CityDestSelfWeight", allModes),
                ("ft_cdest_adj_w", ft.CityDestAdjWeight, 0.00, 0.80, "FormulaTuning.CityDestAdjWeight", allModes),
                ("ft_cdest_h_off", ft.CityDestHorizonOffset, 0.00, 2.20, "FormulaTuning.CityDestHorizonOffset", allModes),
                ("ft_cdest_h_slope", ft.CityDestHorizonSlope, 0.05, 1.20, "FormulaTuning.CityDestHorizonSlope", allModes),
                ("ft_cdest_h_cap", ft.CityDestHorizonCap, 1.00, 8.50, "FormulaTuning.CityDestHorizonCap", allModes),
                ("ft_cdep_retain", ft.CityDepartureRetentionRatio, 0.00, 1.00, "FormulaTuning.CityDepartureRetentionRatio", allModes),
                ("ft_rz_app_r1", ft.RedApproachRampR1, 0.00, 2.00, "FormulaTuning.RedApproachRampR1", allModes),
                ("ft_rz_app_r2", ft.RedApproachRampR2, 0.00, 2.50, "FormulaTuning.RedApproachRampR2", allModes),
                ("ft_rz_app_r3", ft.RedApproachRampR3, 0.00, 3.00, "FormulaTuning.RedApproachRampR3", allModes),
                ("ft_rz_ent_r4", ft.RedEntryRampR4, 0.00, 2.50, "FormulaTuning.RedEntryRampR4", allModes),
                ("ft_rz_ent_r5", ft.RedEntryRampR5, 0.00, 2.50, "FormulaTuning.RedEntryRampR5", allModes),
                ("ft_rz_ent_r6", ft.RedEntryRampR6, 0.00, 2.50, "FormulaTuning.RedEntryRampR6", allModes),
                ("ft_rz_ent_inner", ft.RedEntryInnerUnrevealedRatio, 0.00, 2.00, "FormulaTuning.RedEntryInnerUnrevealedRatio", allModes),
                ("ft_twohop_disc", ft.TwoHopSecondMoveDiscount, 0.20, 1.30, "FormulaTuning.TwoHopSecondMoveDiscount", allModes),
                ("ft_rt_own_w", ft.RouteOwnCityTrafficWeight, 0.00, 6.50, "FormulaTuning.RouteOwnCityTrafficWeight", allModes),
                ("ft_rt_opp_w", ft.RouteOppCityTrafficWeight, 0.00, 6.50, "FormulaTuning.RouteOppCityTrafficWeight", allModes),
                ("ft_rt_h_off", ft.RouteHorizonOffset, 0.00, 1.80, "FormulaTuning.RouteHorizonOffset", allModes),
                ("ft_rt_h_slope", ft.RouteHorizonSlope, 0.05, 1.00, "FormulaTuning.RouteHorizonSlope", allModes),
                ("ft_rt_h_cap", ft.RouteHorizonCap, 0.80, 6.50, "FormulaTuning.RouteHorizonCap", allModes),
                ("ft_slot_city_pen", ft.SlotOwnCityFootPenalty, 0.00, 12.00, "FormulaTuning.SlotOwnCityFootPenalty", allModes),
                ("ft_slot_dup_pen", ft.SlotDuplicateOwnPenalty, 0.00, 10.00, "FormulaTuning.SlotDuplicateOwnPenalty", allModes),
                ("ft_mv_own_loss", ft.MoveOwnFromHarvestLossRatio, 0.00, 1.30, "FormulaTuning.MoveOwnFromHarvestLossRatio", allModes),
                ("ft_mv_opp_swing", ft.MoveOppHarvestSwingScale, 0.00, 1.20, "FormulaTuning.MoveOppHarvestSwingScale", allModes),
                ("ft_rep_own_pen", ft.ReplaceOwnSlotPenalty, 2.00, 24.00, "FormulaTuning.ReplaceOwnSlotPenalty", allModes),
                ("ft_rep_opp_harv", ft.ReplaceOppHarvestBonusRatio, 0.00, 1.00, "FormulaTuning.ReplaceOppHarvestBonusRatio", allModes),
                ("ft_rep_flat_b", ft.ReplaceTempoFlatBonus, -4.00, 12.00, "FormulaTuning.ReplaceTempoFlatBonus", allModes),
                ("ft_rem_own_hloss", ft.RemoveOwnHarvestLossRatio, 0.00, 1.30, "FormulaTuning.RemoveOwnHarvestLossRatio", allModes),
                ("ft_rem_own_base_p", ft.RemoveOwnBasePenalty, 0.00, 20.00, "FormulaTuning.RemoveOwnBasePenalty", allModes),
                ("ft_rem_own_dup_p", ft.RemoveOwnDuplicatePenalty, 0.00, 14.00, "FormulaTuning.RemoveOwnDuplicatePenalty", allModes),
                ("ft_rem_opp_base_b", ft.RemoveOppBaseBonus, -2.00, 10.00, "FormulaTuning.RemoveOppBaseBonus", allModes),
                ("ft_rem_opp_loc_s", ft.RemoveOppLocResourceScale, 0.00, 0.60, "FormulaTuning.RemoveOppLocResourceScale", allModes),
                ("ft_rem_opp_rt_s", ft.RemoveOppRouteScale, 0.00, 2.00, "FormulaTuning.RemoveOppRouteScale", allModes),
                ("ft_sty_gap_unit", ft.StyleGapBaseUnit, 1.00, 18.00, "FormulaTuning.StyleGapBaseUnit", allModes),
                ("ft_sty_prim_mult", ft.StylePrimaryDirectionMult, 0.80, 2.80, "FormulaTuning.StylePrimaryDirectionMult", allModes),
                ("ft_sty_tilt_base", ft.StyleScoreTiltBase, 0.20, 1.60, "FormulaTuning.StyleScoreTiltBase", allModes),
                ("ft_sty_tilt_slope", ft.StyleScoreTiltSlope, 0.00, 0.50, "FormulaTuning.StyleScoreTiltSlope", allModes),
                ("ft_sty_imm_mult", ft.StyleImmediateScoreMult, 2.00, 18.00, "FormulaTuning.StyleImmediateScoreMult", allModes),
                ("ft_sty_imm_flat", ft.StyleImmediateFlatBonus, -4.00, 22.00, "FormulaTuning.StyleImmediateFlatBonus", allModes),
                ("ft_sty_multi_mult", ft.StyleMultiDeclareMult, 0.80, 2.40, "FormulaTuning.StyleMultiDeclareMult", allModes),
                ("ft_sty_resv_imp", ft.StyleReservedSlotImproveBonus, -2.00, 14.00, "FormulaTuning.StyleReservedSlotImproveBonus", allModes),
                ("ft_sty_resv_prot", ft.StyleReservedSlotProtectPenalty, 0.00, 14.00, "FormulaTuning.StyleReservedSlotProtectPenalty", allModes),
                ("ft_prim_sty_act_b", ft.PrimaryStyleActionBonus, 0.00, 18.00, "FormulaTuning.PrimaryStyleActionBonus", allModes),
                ("ft_main_opp_base", ft.MainActionOpportunityBaseCost, 0.00, 12.00, "FormulaTuning.MainActionOpportunityBaseCost", allModes),
                ("ft_lost_act_mult", ft.LostActionValueMultiplier, 0.85, 1.50, "FormulaTuning.LostActionValueMultiplier", allModes),
                ("ft_rent_early", ft.DelayedRemoveRentalBonusEarly, 0.00, 10.00, "FormulaTuning.DelayedRemoveRentalBonusEarly", allModes),
                ("ft_rent_late", ft.DelayedRemoveRentalBonusLate, 0.00, 8.00, "FormulaTuning.DelayedRemoveRentalBonusLate", allModes),
                ("ft_rel_lambda", ft.RelationLambda, 0.00, 15.00, "FormulaTuning.RelationLambda", allModes),
                ("ft_rel_half", ft.RelationHalfScale, 5.00, 80.00, "FormulaTuning.RelationHalfScale", allModes),
                ("ft_rel_clamp", ft.RelationClampLimit, 2.00, 28.00, "FormulaTuning.RelationClampLimit", allModes),
                ("ft_sale_out_rate", ft.SaleLiqWithOutletRate, 0.00, 0.90, "FormulaTuning.SaleLiqWithOutletRate", allModes),
                ("ft_sale_out_cap", ft.SaleLiqWithOutletCap, 1.00, 26.00, "FormulaTuning.SaleLiqWithOutletCap", allModes),
                ("ft_sale_no_rate", ft.SaleLiqNoOutletRate, 0.00, 0.65, "FormulaTuning.SaleLiqNoOutletRate", allModes),
                ("ft_sale_no_cap", ft.SaleLiqNoOutletCap, 1.00, 18.00, "FormulaTuning.SaleLiqNoOutletCap", allModes),
                ("ft_resv_breach_p", ft.ReservationBreachUnitPenalty, 0.00, 14.00, "FormulaTuning.ReservationBreachUnitPenalty", allModes),
                ("ft_sale_prev_sp", ft.SalePreviewSpreadScale, 0.00, 1.60, "FormulaTuning.SalePreviewSpreadScale", allModes),
                ("ft_sale_prev_rem", ft.SalePreviewRemainderUnitBonus, 0.00, 4.00, "FormulaTuning.SalePreviewRemainderUnitBonus", allModes),
                ("ft_res_disc_val", ft.ResourceDiscountUnitValue, 0.50, 8.00, "FormulaTuning.ResourceDiscountUnitValue", allModes),
                ("ft_shared_inf_r", ft.SharedCompanyInfluencePlaceRatio, 0.05, 1.20, "FormulaTuning.SharedCompanyInfluencePlaceRatio", allModes),
                ("ft_ent_fut_slope", ft.EnterpriseFutureTriggerSlope, 0.08, 0.90, "FormulaTuning.EnterpriseFutureTriggerSlope", entModes),
                ("ft_ent_step2_d", ft.EnterpriseStep2Discount, 0.10, 0.90, "FormulaTuning.EnterpriseStep2Discount", entModes),
                ("ft_ent_step3_d", ft.EnterpriseStep3Discount, 0.05, 0.75, "FormulaTuning.EnterpriseStep3Discount", entModes),
                ("ft_ent_neu_mult", ft.EnterpriseProgressionNeutralMult, 0.50, 2.20, "FormulaTuning.EnterpriseProgressionNeutralMult", entModes),
                ("ft_ent_prog_scale", ft.EnterpriseProgressionDeltaScale, 0.10, 1.60, "FormulaTuning.EnterpriseProgressionDeltaScale", entModes),
                ("ft_t1_track_scale", ft.T1EnterpriseTrackScoreScale, 0.10, 1.60, "FormulaTuning.T1EnterpriseTrackScoreScale", entModes),
                ("ft_t1_lv1_w", ft.T1InitialLevel1Weight, 0.10, 3.40, "FormulaTuning.T1InitialLevel1Weight", entModes),
                ("ft_t1_accel_b", ft.T1EarlyAcceleratorBonus, -8.00, 22.00, "FormulaTuning.T1EarlyAcceleratorBonus", entModes),
                ("ft_t1_act_spec_b", ft.T1BuildOrActionSpecialBonus, -8.00, 22.00, "FormulaTuning.T1BuildOrActionSpecialBonus", entModes),
                ("ft_t1_reseco_b", ft.T1ResourceEconomyBonus, -8.00, 20.00, "FormulaTuning.T1ResourceEconomyBonus", entModes),
                ("ft_t1_outlet_b", ft.T1ScoreOutletBonus, -8.00, 22.00, "FormulaTuning.T1ScoreOutletBonus", entModes),
                ("ft_t1_definf_b", ft.T1DefenseOrInfluenceBonus, -8.00, 20.00, "FormulaTuning.T1DefenseOrInfluenceBonus", entModes),
                ("ft_t1_shared_p", ft.T1SharedPoolPreference, -12.00, 18.00, "FormulaTuning.T1SharedPoolPreference", entModes),
                ("ft_t1_multikeep_b", ft.T1MultiKeepComplementaryBonus, -6.00, 20.00, "FormulaTuning.T1MultiKeepComplementaryBonus", entModes),
                ("ft_disp_ret_basic", ft.DispatchReturnBasicCardBonus, 0.00, 20.00, "FormulaTuning.DispatchReturnBasicCardBonus", infModes),
                ("ft_fac_vp_slot_b", ft.FacilityDirectVpSlotBonus, 0.00, 16.00, "FormulaTuning.FacilityDirectVpSlotBonus", allModes),
                ("ft_zero_vp_scar_p", ft.ZeroVpSlotScarcityPenalty, 0.00, 18.00, "FormulaTuning.ZeroVpSlotScarcityPenalty", allModes),
                ("ft_gold_liq_bld_s", ft.ExcessGoldBuildLiquidationScale, 0.10, 2.60, "FormulaTuning.ExcessGoldBuildLiquidationScale", allModes),
                ("ft_gold_outlet_cost_r", ft.GoldToScoreOutletCostRatio, 0.18, 1.15, "FormulaTuning.GoldToScoreOutletCostRatio", entModes),
                ("ft_ent_empty_lv1_b", ft.EnterpriseEmptyLv1LookaheadBoost, 0.00, 8.00, "FormulaTuning.EnterpriseEmptyLv1LookaheadBoost", entModes),
                ("ft_ent_budg_scale", ft.EnterpriseUpgradeBudgetScale, 0.45, 1.65, "FormulaTuning.EnterpriseUpgradeBudgetScale", entModes),
                ("ft_ent_opp_spill", ft.EnterpriseOppSpilloverRate, 0.00, 0.50, "FormulaTuning.EnterpriseOppSpilloverRate", entModes),
                ("ft_ent_early_ord", ft.EnterpriseEarlySpecialOrderWeight, 0.00, 0.40, "FormulaTuning.EnterpriseEarlySpecialOrderWeight", entModes),
                ("ft_ent_disp_scale", ft.EnterpriseExtraDispatchScale, 0.40, 1.80, "FormulaTuning.EnterpriseExtraDispatchScale", entModes),
                // H. 空间估值深化 (46 维)
                ("ft_loc_tgt_harv_s", ft.LocationTargetHarvestScale, 0.15, 1.20, "FormulaTuning.LocationTargetHarvestScale", allModes),
                ("ft_loc_tgt_reg_s", ft.LocationTargetRegionScale, 0.10, 1.20, "FormulaTuning.LocationTargetRegionScale", allModes),
                ("ft_loc_fb_harv_s", ft.LocationFallbackHarvestScale, 0.10, 1.20, "FormulaTuning.LocationFallbackHarvestScale", allModes),
                ("ft_dup_cube_ret", ft.DuplicateCubeHarvestRetention, 0.00, 0.50, "FormulaTuning.DuplicateCubeHarvestRetention", allModes),
                ("ft_rem_own_foot_r", ft.RemoveOwnCityFootSynergyRatio, 0.00, 1.00, "FormulaTuning.RemoveOwnCityFootSynergyRatio", allModes),
                ("ft_rem_opp_foot_s", ft.RemoveOppCityFootScale, 0.10, 1.00, "FormulaTuning.RemoveOppCityFootScale", allModes),
                ("ft_rem_opp_dup_s", ft.RemoveOppDuplicateAnchorScale, 0.00, 0.80, "FormulaTuning.RemoveOppDuplicateAnchorScale", allModes),
                ("ft_exppath_min_app", ft.ExploreRedPathMinApproach, 0.00, 6.00, "FormulaTuning.ExploreRedPathMinApproach", allModes),
                ("ft_exppath_early_c", ft.ExploreRedPathEarlyHarvestCredit, 0.10, 1.00, "FormulaTuning.ExploreRedPathEarlyHarvestCredit", allModes),
                ("ft_exppath_min_ls", ft.ExploreRedPathMinLostShare, 0.05, 0.70, "FormulaTuning.ExploreRedPathMinLostShare", allModes),
                ("ft_exppath_p1_thr", ft.ExploreRedPathBlockProb1Threat, 0.05, 1.00, "FormulaTuning.ExploreRedPathBlockProb1Threat", allModes),
                ("ft_exppath_p1_saf", ft.ExploreRedPathBlockProb1Safe, 0.00, 0.90, "FormulaTuning.ExploreRedPathBlockProb1Safe", allModes),
                ("ft_exppath_pm_thr", ft.ExploreRedPathBlockProbMultiThreat, 0.00, 0.70, "FormulaTuning.ExploreRedPathBlockProbMultiThreat", allModes),
                ("ft_exppath_pm_saf", ft.ExploreRedPathBlockProbMultiSafe, 0.00, 0.50, "FormulaTuning.ExploreRedPathBlockProbMultiSafe", allModes),
                ("ft_exppath_far_d", ft.ExploreRedPathFarHopDecay, 0.20, 1.20, "FormulaTuning.ExploreRedPathFarHopDecay", allModes),
                ("ft_reg_def_decay", ft.RegionDeficitProbDecay, 0.00, 0.30, "FormulaTuning.RegionDeficitProbDecay", allModes),
                ("ft_rt_base_w", ft.RouteBaseTrafficWeight, 0.00, 3.00, "FormulaTuning.RouteBaseTrafficWeight", allModes),
                ("ft_sh_h_cap", ft.StrongholdHorizonCap, 1.50, 7.50, "FormulaTuning.StrongholdHorizonCap", allModes),
                ("ft_sh_h_off", ft.StrongholdHorizonOffset, 0.00, 2.00, "FormulaTuning.StrongholdHorizonOffset", allModes),
                ("ft_sh_h_slope", ft.StrongholdHorizonSlope, 0.15, 1.40, "FormulaTuning.StrongholdHorizonSlope", allModes),
                ("ft_sh_mine_thr", ft.StrongholdHighMineThreshold, 0.15, 1.00, "FormulaTuning.StrongholdHighMineThreshold", allModes),
                ("ft_sh_empty_m", ft.StrongholdEmptyMult, 0.10, 1.50, "FormulaTuning.StrongholdEmptyMult", allModes),
                ("ft_sh_full_b", ft.StrongholdFullSlotBonus, 0.00, 0.80, "FormulaTuning.StrongholdFullSlotBonus", allModes),
                ("ft_sh_own_m", ft.StrongholdOwnCubeMult, 0.05, 1.20, "FormulaTuning.StrongholdOwnCubeMult", allModes),
                ("ft_sh_rich_off", ft.StrongholdRichnessOffset, 0.20, 1.20, "FormulaTuning.StrongholdRichnessOffset", allModes),
                ("ft_sh_rich_cap", ft.StrongholdRichnessCap, 0.80, 2.20, "FormulaTuning.StrongholdRichnessCap", allModes),
                ("ft_sh_deny_base", ft.StrongholdOppDenialBase, 0.00, 1.10, "FormulaTuning.StrongholdOppDenialBase", allModes),
                ("ft_sh_deny_harm", ft.StrongholdOppDenialHarmSlope, 0.00, 1.50, "FormulaTuning.StrongholdOppDenialHarmSlope", allModes),
                ("ft_sh_deny_ext", ft.StrongholdOppExtraSlope, 0.10, 1.50, "FormulaTuning.StrongholdOppExtraSlope", allModes),
                ("ft_sh_deny_low_s", ft.StrongholdOppDenialLowMineScale, 0.00, 1.20, "FormulaTuning.StrongholdOppDenialLowMineScale", allModes),
                ("ft_sh_deny_toll_w", ft.StrongholdOppDenialTollWeight, 0.00, 1.50, "FormulaTuning.StrongholdOppDenialTollWeight", allModes),
                ("ft_sh_deny_toll_f", ft.StrongholdOppDenialTollFloor, 0.00, 1.00, "FormulaTuning.StrongholdOppDenialTollFloor", allModes),
                ("ft_rz_retreat_r", ft.RedApproachRetreatPenaltyRatio, 0.00, 2.00, "FormulaTuning.RedApproachRetreatPenaltyRatio", allModes),
                ("ft_rz_gw_base", ft.RedGatewayLeaveBasePenalty, 0.00, 2.00, "FormulaTuning.RedGatewayLeaveBasePenalty", allModes),
                ("ft_rz_gw_first", ft.RedGatewayLeaveFirstOrderBonus, 0.00, 2.50, "FormulaTuning.RedGatewayLeaveFirstOrderBonus", allModes),
                ("ft_sh_hold_cap", ft.StrongholdHoldLossResCap, 1.00, 4.50, "FormulaTuning.StrongholdHoldLossResCap", allModes),
                ("ft_sh_hold_hoff", ft.StrongholdHoldHorizonOffset, 0.20, 2.50, "FormulaTuning.StrongholdHoldHorizonOffset", allModes),
                ("ft_sh_hold_hcap", ft.StrongholdHoldHorizonCap, 1.50, 7.50, "FormulaTuning.StrongholdHoldHorizonCap", allModes),
                ("ft_sh_thr_adj", ft.StrongholdHoldThreatAdjMult, 0.50, 2.50, "FormulaTuning.StrongholdHoldThreatAdjMult", allModes),
                ("ft_sh_thr_base", ft.StrongholdHoldThreatBaseMult, 0.30, 2.20, "FormulaTuning.StrongholdHoldThreatBaseMult", allModes),
                ("ft_mpull_thr", ft.MinePullMinThreshold, 0.30, 1.50, "FormulaTuning.MinePullMinThreshold", allModes),
                ("ft_mpull_h1_w", ft.MinePullHop1Weight, 0.00, 1.20, "FormulaTuning.MinePullHop1Weight", allModes),
                ("ft_mpull_h2_w", ft.MinePullHop2Weight, 0.00, 0.90, "FormulaTuning.MinePullHop2Weight", allModes),
                ("ft_unb_multi_d", ft.UnboundMultiInfluenceDiscount, 0.40, 1.00, "FormulaTuning.UnboundMultiInfluenceDiscount", allModes),
                ("ft_unb_pl2_d", ft.UnboundPlace2ndDiscount, 0.45, 1.00, "FormulaTuning.UnboundPlace2ndDiscount", allModes),
                ("ft_unb_pl3_d", ft.UnboundPlace3rdDiscount, 0.35, 1.00, "FormulaTuning.UnboundPlace3rdDiscount", allModes),
                // I. 城市样式棋盘规划与宣告 (16 维)
                ("ft_sty_tilt_cap", ft.StyleScoreTiltCap, 0.50, 2.50, "FormulaTuning.StyleScoreTiltCap", allModes),
                ("ft_sty_fitdrop_p", ft.StylePrimaryFitDropPenalty, 0.00, 20.00, "FormulaTuning.StylePrimaryFitDropPenalty", allModes),
                ("ft_sty_adj_syn_b", ft.StyleAdjReserveSynergyBonus, 0.00, 8.00, "FormulaTuning.StyleAdjReserveSynergyBonus", allModes),
                ("ft_sty_adj_syn_p", ft.StyleAdjReserveMismatchPenalty, 0.00, 6.00, "FormulaTuning.StyleAdjReserveMismatchPenalty", allModes),
                ("ft_sty_excl_cr", ft.StyleExclBuildCostRatio, 0.10, 0.80, "FormulaTuning.StyleExclBuildCostRatio", allModes),
                ("ft_sty_goal_ms", ft.ActiveStyleGoalMarginalScale, 0.00, 0.65, "FormulaTuning.ActiveStyleGoalMarginalScale", allModes),
                ("ft_sty_goal_cap", ft.ActiveStyleGoalCap, 4.00, 24.00, "FormulaTuning.ActiveStyleGoalCap", allModes),
                ("ft_sty_plan_eng_r", ft.StylePlanEngineUseRate, 0.20, 1.30, "FormulaTuning.StylePlanEngineUseRate", allModes),
                ("ft_sty_plan_eng_c", ft.StylePlanEngineUseCap, 1.00, 6.50, "FormulaTuning.StylePlanEngineUseCap", allModes),
                ("ft_sty_plan_rep_d", ft.StylePlanRepeatDiscount, 0.05, 0.80, "FormulaTuning.StylePlanRepeatDiscount", allModes),
                ("ft_sty_plan_red_d", ft.StylePlanRedeclareDiscount, 0.00, 0.50, "FormulaTuning.StylePlanRedeclareDiscount", allModes),
                ("ft_sty_plan_ml2_d", ft.StylePlanMissedL2Discount, 0.05, 0.70, "FormulaTuning.StylePlanMissedL2Discount", allModes),
                ("ft_sty_decl_eng_r", ft.StyleDeclareEngineRate, 0.10, 1.00, "FormulaTuning.StyleDeclareEngineRate", allModes),
                ("ft_sty_decl_eng_c", ft.StyleDeclareEngineCap, 6.00, 36.00, "FormulaTuning.StyleDeclareEngineCap", allModes),
                ("ft_sty_decl_ov_b", ft.StyleDeclareBeforeOverlayBonus, 0.00, 14.00, "FormulaTuning.StyleDeclareBeforeOverlayBonus", allModes),
                ("ft_wild_miss_r", ft.WildcardMissingCellRatio, 0.10, 0.90, "FormulaTuning.WildcardMissingCellRatio", infModes),
                // J. 路线姿态评分、留牌阈值与经济预留/清算 (35 维)
                ("ft_rs_unrev_w", ft.RouteStanceUnrevRedWeight, 0.00, 5.00, "FormulaTuning.RouteStanceUnrevRedWeight", allModes),
                ("ft_rs_rival_city", ft.RouteStanceRivalCityPenalty, 0.00, 8.00, "FormulaTuning.RouteStanceRivalCityPenalty", allModes),
                ("ft_rs_rival_inf", ft.RouteStanceRivalInfWeight, 0.00, 2.50, "FormulaTuning.RouteStanceRivalInfWeight", allModes),
                ("ft_rs_self_red", ft.RouteStanceSelfInRedBonus, 0.00, 14.00, "FormulaTuning.RouteStanceSelfInRedBonus", allModes),
                ("ft_rs_crowd_camp", ft.RouteStanceCrowdedRedCampBonus, 0.00, 12.00, "FormulaTuning.RouteStanceCrowdedRedCampBonus", allModes),
                ("ft_rs_shard_hi", ft.RouteStanceHighShardBonus, 0.00, 11.00, "FormulaTuning.RouteStanceHighShardBonus", allModes),
                ("ft_rs_shard_mid", ft.RouteStanceMidShardBonus, 0.00, 7.00, "FormulaTuning.RouteStanceMidShardBonus", allModes),
                ("ft_rs_rich_camp", ft.RouteStanceRichBoardCampBonus, 0.00, 9.00, "FormulaTuning.RouteStanceRichBoardCampBonus", allModes),
                ("ft_rs_full_red", ft.RouteStanceFullBoardRedBonus, 0.00, 8.00, "FormulaTuning.RouteStanceFullBoardRedBonus", allModes),
                ("ft_rs_sty_close", ft.RouteStanceStyleCloseCampBonus, 0.00, 13.00, "FormulaTuning.RouteStanceStyleCloseCampBonus", allModes),
                ("ft_rs_comp_red", ft.RouteStanceCompositeRedBonus, 0.00, 13.00, "FormulaTuning.RouteStanceCompositeRedBonus", allModes),
                ("ft_rs_smooth_cp", ft.RouteStanceSmoothCampBonus, 0.00, 10.00, "FormulaTuning.RouteStanceSmoothCampBonus", allModes),
                ("ft_rs_poor_cp", ft.RouteStancePoorCampPenalty, 0.00, 10.00, "FormulaTuning.RouteStancePoorCampPenalty", allModes),
                ("ft_rs_hyst", ft.RouteStanceSwitchHysteresis, 0.50, 8.00, "FormulaTuning.RouteStanceSwitchHysteresis", allModes),
                ("ft_tmp_comp_app", ft.TempoCompositeRedApproachBoost, 0.00, 12.00, "FormulaTuning.TempoCompositeRedApproachBoost", allModes),
                ("ft_tmp_outp_dsp", ft.TempoOutpostDispatchBonus, 0.00, 11.00, "FormulaTuning.TempoOutpostDispatchBonus", allModes),
                ("ft_role_early_eco", ft.RolePrefEarlyEcoBonus, 0.00, 12.00, "FormulaTuning.RolePrefEarlyEcoBonus", allModes),
                ("ft_role_late_gld", ft.RolePrefLateGoldFinisherBonus, 0.00, 15.00, "FormulaTuning.RolePrefLateGoldFinisherBonus", allModes),
                ("ft_ar1_base_ear", ft.Ar1HoldBaseEarly, 2.00, 16.00, "FormulaTuning.Ar1HoldBaseEarly", allModes),
                ("ft_ar1_base_lat", ft.Ar1HoldBaseLate, 1.00, 14.00, "FormulaTuning.Ar1HoldBaseLate", allModes),
                ("ft_ar1_nospec", ft.Ar1HoldNoEntSpecBonus, 0.00, 20.00, "FormulaTuning.Ar1HoldNoEntSpecBonus", entModes),
                ("ft_ar1_hispec", ft.Ar1HoldHighEntSpecBonus, 0.00, 14.00, "FormulaTuning.Ar1HoldHighEntSpecBonus", entModes),
                ("ft_ar1_anyspec", ft.Ar1HoldAnyEntSpecBonus, 0.00, 10.00, "FormulaTuning.Ar1HoldAnyEntSpecBonus", entModes),
                ("ft_ar1_cons_w", ft.Ar1HoldConsumptionWaitBonus, 0.00, 12.00, "FormulaTuning.Ar1HoldConsumptionWaitBonus", allModes),
                ("ft_gold_rsv_def", ft.DefaultGoldReserveTarget, 8.00, 32.00, "FormulaTuning.DefaultGoldReserveTarget", allModes),
                ("ft_gold_rsv_ent", ft.EnterpriseOutletGoldReserveBase, 16.00, 50.00, "FormulaTuning.EnterpriseOutletGoldReserveBase", entModes),
                ("ft_liq_out_bst", ft.LiquidationOutletPressureBoost, 0.00, 0.65, "FormulaTuning.LiquidationOutletPressureBoost", allModes),
                ("ft_liq_noout_m", ft.LiquidationNoOutletMult, 0.20, 1.30, "FormulaTuning.LiquidationNoOutletMult", allModes),
                ("ft_liq_cap", ft.LiquidationPressureCap, 0.80, 4.00, "FormulaTuning.LiquidationPressureCap", allModes),
                ("ft_sconv_base", ft.ScoreConversionBaseBoost, 0.00, 8.00, "FormulaTuning.ScoreConversionBaseBoost", allModes),
                ("ft_sconv_slope", ft.ScoreConversionPressureSlope, 1.00, 14.00, "FormulaTuning.ScoreConversionPressureSlope", allModes),
                ("ft_sconv_rich", ft.ScoreConversionRichOutletBonus, 0.00, 8.00, "FormulaTuning.ScoreConversionRichOutletBonus", allModes),
                ("ft_ovf_act_flr", ft.OverflowActionFloor, 1.00, 12.00, "FormulaTuning.OverflowActionFloor", allModes),
                ("ft_ovf_mval_cap", ft.OverflowMarginalValueCap, 12.00, 36.00, "FormulaTuning.OverflowMarginalValueCap", allModes),
                ("ft_opp_tie_reg_w", ft.OpponentTiedRegionWeight, 0.00, 0.75, "FormulaTuning.OpponentTiedRegionWeight", allModes),
                // K. 动态边际定价与出口预留 (25 维)
                ("ft_dmp_shard_prem", ft.EarlyShardScarcityUnitPremium, 0.00, 3.00, "FormulaTuning.EarlyShardScarcityUnitPremium", allModes),
                ("ft_dmp_ovf_decay", ft.InventoryOverflowDecayRate, 0.05, 0.80, "FormulaTuning.InventoryOverflowDecayRate", allModes),
                ("ft_dmp_r8_1in", ft.EndgameStepWeightR8OneActInOutlet, 0.00, 0.50, "FormulaTuning.EndgameStepWeightR8OneActInOutlet", allModes),
                ("ft_dmp_r8_1ex", ft.EndgameStepWeightR8OneActExcess, 0.30, 1.00, "FormulaTuning.EndgameStepWeightR8OneActExcess", allModes),
                ("ft_dmp_r8_2in", ft.EndgameStepWeightR8TwoActInOutlet, 0.00, 0.45, "FormulaTuning.EndgameStepWeightR8TwoActInOutlet", allModes),
                ("ft_dmp_r8_2ex", ft.EndgameStepWeightR8TwoActExcess, 0.15, 0.90, "FormulaTuning.EndgameStepWeightR8TwoActExcess", allModes),
                ("ft_dmp_r7_ex", ft.EndgameStepWeightR7Excess, 0.00, 0.65, "FormulaTuning.EndgameStepWeightR7Excess", allModes),
                ("ft_dmp_rem_base", ft.RemoveOwnObserverBaseRatio, 0.20, 0.90, "FormulaTuning.RemoveOwnObserverBaseRatio", allModes),
                ("ft_dmp_rem_odd", ft.RemoveOwnObserverOddPairRatio, 0.30, 1.05, "FormulaTuning.RemoveOwnObserverOddPairRatio", allModes),
                ("ft_dmp_rem_r8e", ft.RemoveOwnObserverR8EmptyRatio, 0.10, 0.75, "FormulaTuning.RemoveOwnObserverR8EmptyRatio", allModes),
                ("ft_dmp_rem_cln", ft.RemoveOwnObserverCleanupNetRatio, 0.20, 0.95, "FormulaTuning.RemoveOwnObserverCleanupNetRatio", allModes),
                ("ft_dmp_rem_abi", ft.RemoveOwnAbilityObserverRatio, 0.20, 0.85, "FormulaTuning.RemoveOwnAbilityObserverRatio", allModes),
                ("ft_dmp_ent_nxt", ft.NextLevelEnterpriseOutletDiscount, 0.15, 1.00, "FormulaTuning.NextLevelEnterpriseOutletDiscount", entModes),
                ("ft_dmp_ent_actc", ft.EnterpriseOutletActionCostRatio, 0.00, 0.75, "FormulaTuning.EnterpriseOutletActionCostRatio", entModes),
                ("ft_dmp_sty_actc", ft.CityStyleOutletActionCostRatio, 0.00, 0.75, "FormulaTuning.CityStyleOutletActionCostRatio", allModes),
                ("ft_dmp_gfin_flr", ft.GoldFinisherReserveFloorRatio, 0.45, 1.40, "FormulaTuning.GoldFinisherReserveFloorRatio", allModes),
                ("ft_dmp_bres_m", ft.StrategicBasicReserveFloorMult, 0.85, 1.55, "FormulaTuning.StrategicBasicReserveFloorMult", allModes),
                ("ft_dmp_fac_def", ft.NearFacilityDeficitBoost, 0.00, 2.60, "FormulaTuning.NearFacilityDeficitBoost", allModes),
                ("ft_dmp_fac_def_s", ft.NearFacilityDeficitBoostWithSub, 0.00, 1.60, "FormulaTuning.NearFacilityDeficitBoostWithSub", allModes),
                ("ft_dmp_gsat_s", ft.GoldSaturationCapScale, 0.55, 1.60, "FormulaTuning.GoldSaturationCapScale", allModes),
                ("ft_dmp_bsat_s", ft.BasicSaturationCapScale, 0.55, 1.60, "FormulaTuning.BasicSaturationCapScale", allModes),
                ("ft_dmp_out_pt", ft.FuelOutletFloorPassThroughRatio, 0.40, 1.05, "FormulaTuning.FuelOutletFloorPassThroughRatio", allModes),
                ("ft_dmp_out_fix", ft.FuelOutletFixedPartPremium, 0.95, 1.45, "FormulaTuning.FuelOutletFixedPartPremium", allModes),
                ("ft_dmp_out_gcap", ft.FuelOutletGoldFloorCapMult, 1.20, 3.60, "FormulaTuning.FuelOutletGoldFloorCapMult", allModes),
                ("ft_dmp_out_bcap", ft.FuelOutletBasicFloorCapMult, 1.40, 4.20, "FormulaTuning.FuelOutletBasicFloorCapMult", allModes),
                // L. 企业估值、4×5 轨距 DP 与企业战略规划深化 (35 维)
                ("ft_ent_anc_disc", ft.EnterpriseSpecialAnchorRoundDiscount, 0.00, 0.12, "FormulaTuning.EnterpriseSpecialAnchorRoundDiscount", entModes),
                ("ft_ent_dept_max", ft.EnterpriseDepartmentMaxBlendWeight, 0.00, 1.00, "FormulaTuning.EnterpriseDepartmentMaxBlendWeight", entModes),
                ("ft_ent_spec_lvb", ft.EnterpriseSpecialLevelBonus, 0.00, 2.50, "FormulaTuning.EnterpriseSpecialLevelBonus", entModes),
                ("ft_ent_off_ovf", ft.EnterpriseOfficeSpecialOverflowRatio, 0.00, 1.25, "FormulaTuning.EnterpriseOfficeSpecialOverflowRatio", entModes),
                ("ft_ent_fut_cap", ft.EnterpriseFutureTriggersCap, 1.00, 4.20, "FormulaTuning.EnterpriseFutureTriggersCap", entModes),
                ("ft_ent_hi_thr", ft.EnterpriseHighUpperPayoffThreshold, 6.00, 24.00, "FormulaTuning.EnterpriseHighUpperPayoffThreshold", entModes),
                ("ft_ent_ms_cap", ft.EnterpriseMilestoneValueCap, 32.00, 100.00, "FormulaTuning.EnterpriseMilestoneValueCap", entModes),
                ("ft_ent_del_dec", ft.EnterpriseDelayedTriggerStepDecay, 0.05, 0.50, "FormulaTuning.EnterpriseDelayedTriggerStepDecay", entModes),
                ("ft_ent_off_trg", ft.EnterpriseOfficeExtraTriggerBonus, 0.00, 1.20, "FormulaTuning.EnterpriseOfficeExtraTriggerBonus", entModes),
                ("ft_ent_spec_cmp", ft.EnterpriseSpecialComplementRatio, 0.00, 0.80, "FormulaTuning.EnterpriseSpecialComplementRatio", entModes),
                ("ft_ent_s4_rel", ft.EnterpriseStep4RelativeRatio, 0.25, 0.98, "FormulaTuning.EnterpriseStep4RelativeRatio", entModes),
                ("ft_ent_s5_rel", ft.EnterpriseStep5RelativeRatio, 0.10, 0.85, "FormulaTuning.EnterpriseStep5RelativeRatio", entModes),
                ("ft_ent_unreach", ft.EnterpriseUnreachableStepDiscount, 0.00, 0.65, "FormulaTuning.EnterpriseUnreachableStepDiscount", entModes),
                ("ft_ent_foc_late", ft.EnterpriseUpgradeFocusLateDecay, 0.20, 1.00, "FormulaTuning.EnterpriseUpgradeFocusLateDecay", entModes),
                ("ft_ent_sat_dec", ft.EnterpriseSameTrackSpecialSatDecay, 0.35, 1.00, "FormulaTuning.EnterpriseSameTrackSpecialSatDecay", entModes),
                ("ft_ent_dp_s2b", ft.EnterpriseDpStep2Base, 0.35, 0.96, "FormulaTuning.EnterpriseDpStep2Base", entModes),
                ("ft_ent_dp_s3b", ft.EnterpriseDpStep3Base, 0.30, 0.92, "FormulaTuning.EnterpriseDpStep3Base", entModes),
                ("ft_ent_dp_s4b", ft.EnterpriseDpStep4PlusBase, 0.25, 0.90, "FormulaTuning.EnterpriseDpStep4PlusBase", entModes),
                ("ft_ent_ord_cap1", ft.EnterpriseEarlyOrderStep1Cap, 2.00, 16.00, "FormulaTuning.EnterpriseEarlyOrderStep1Cap", entModes),
                ("ft_ent_lv1_ords", ft.EnterpriseEmptyLv1OrderScale, 0.00, 1.25, "FormulaTuning.EnterpriseEmptyLv1OrderScale", entModes),
                ("ft_ent_prog_cap", ft.EnterpriseProgressionDeltaStepCap, 25.00, 80.00, "FormulaTuning.EnterpriseProgressionDeltaStepCap", entModes),
                ("ft_ent_sh_pool_b", ft.EnterpriseSharedPoolBaseBonus, 0.00, 14.00, "FormulaTuning.EnterpriseSharedPoolBaseBonus", entModes),
                ("ft_ent_sh_pool_p", ft.EnterpriseSharedPoolSoloPenalty, 0.00, 12.00, "FormulaTuning.EnterpriseSharedPoolSoloPenalty", entModes),
                ("ft_ent_pair_foc", ft.EnterpriseFocusPairSynergyWeight, 0.00, 1.00, "FormulaTuning.EnterpriseFocusPairSynergyWeight", entModes),
                ("ft_ent_t1_unlk_c", ft.EnterpriseUnlockedLevelTrackCredit, 0.00, 14.00, "FormulaTuning.EnterpriseUnlockedLevelTrackCredit", entModes),
                ("ft_ent_t1_splvb", ft.T1EnterpriseSpecialLevelBonus, 0.00, 5.50, "FormulaTuning.T1EnterpriseSpecialLevelBonus", entModes),
                ("ft_ent_t1_exrole", ft.T1MultiKeepExtraRoleSlope, 0.00, 0.45, "FormulaTuning.T1MultiKeepExtraRoleSlope", entModes),
                ("ft_ent_upg_pri_b", ft.EnterpriseUpgradePrimaryFocusBonus, 0.00, 6.00, "FormulaTuning.EnterpriseUpgradePrimaryFocusBonus", entModes),
                ("ft_ent_upg_sec_b", ft.EnterpriseUpgradeSecondaryFocusBonus, 0.00, 4.00, "FormulaTuning.EnterpriseUpgradeSecondaryFocusBonus", entModes),
                ("ft_ent_acc_lv1_b", ft.EnterpriseAccelLv1UnlockBonus, 0.00, 18.00, "FormulaTuning.EnterpriseAccelLv1UnlockBonus", entModes),
                ("ft_ent_acc_lv2_b", ft.EnterpriseAccelLv2UnlockBonus, 0.00, 14.00, "FormulaTuning.EnterpriseAccelLv2UnlockBonus", entModes),
                ("ft_ent_dept_r2", ft.RhineDeptRank2Discount, 0.25, 0.98, "FormulaTuning.RhineDeptRank2Discount", entModes),
                ("ft_ent_dept_r3", ft.RhineDeptRank3Discount, 0.10, 0.85, "FormulaTuning.RhineDeptRank3Discount", entModes),
                ("ft_ent_all_pen", ft.EnterpriseUpgradeAllPlayersPenalty, 0.00, 6.00, "FormulaTuning.EnterpriseUpgradeAllPlayersPenalty", entModes),
                ("ft_ent_sw_dept", ft.SwitchDepartmentValue, 1.00, 14.00, "FormulaTuning.SwitchDepartmentValue", entModes),
                // M. 效果估值、建设/余金/售卖、角色与特动候选塑造 (41 维)
                ("ft_pin_strand_r", ft.PinnedPlacementStrandedRatio, 0.20, 1.00, "FormulaTuning.PinnedPlacementStrandedRatio", allModes),
                ("ft_lost_act_cap", ft.LostActionValueCap, 16.00, 45.00, "FormulaTuning.LostActionValueCap", allModes),
                ("ft_opp_ben_ratio", ft.OpponentBenefitPenaltyRatio, 0.15, 1.25, "FormulaTuning.OpponentBenefitPenaltyRatio", allModes),
                ("ft_cmv_red_exh", ft.CityMoveRedExhaustedFactor, 0.05, 0.65, "FormulaTuning.CityMoveRedExhaustedFactor", allModes),
                ("ft_cmv_notgt", ft.CityMoveNoTargetFactor, 0.05, 0.65, "FormulaTuning.CityMoveNoTargetFactor", allModes),
                ("ft_cmv_allrev", ft.CityMoveAllRevealedFactor, 0.10, 0.75, "FormulaTuning.CityMoveAllRevealedFactor", allModes),
                ("ft_cmv_waive_b", ft.CityMoveWaiveCostBonus, 0.00, 8.00, "FormulaTuning.CityMoveWaiveCostBonus", allModes),
                ("ft_exp_flat_val", ft.ExploreFlatMechanismValue, 2.00, 16.00, "FormulaTuning.ExploreFlatMechanismValue", allModes),
                ("ft_char_dbl_val", ft.CharacterDoubleUseGrantValue, 3.00, 20.00, "FormulaTuning.CharacterDoubleUseGrantValue", allModes),
                ("ft_sty_lost_chg", ft.CityStyleLostChargePenalty, 1.50, 14.00, "FormulaTuning.CityStyleLostChargePenalty", allModes),
                ("ft_char_tohand", ft.CharacterCardToHandValue, 1.50, 14.00, "FormulaTuning.CharacterCardToHandValue", allModes),
                ("ft_car_starve_p", ft.CarrierSupplyStarvationPenalty, 6.00, 32.00, "FormulaTuning.CarrierSupplyStarvationPenalty", allModes),
                ("ft_car_drain_p", ft.CubeCarrierDrainUnitPenalty, 0.00, 8.50, "FormulaTuning.CubeCarrierDrainUnitPenalty", allModes),
                ("ft_sale_iron_w", ft.SalePreviewIronRemWeight, 0.75, 1.85, "FormulaTuning.SalePreviewIronRemWeight", allModes),
                ("ft_sale_late_c", ft.SalePreviewLateCap, 8.00, 30.00, "FormulaTuning.SalePreviewLateCap", allModes),
                ("ft_sale_ear_r", ft.SalePreviewEarlyRemRatio, 0.00, 1.00, "FormulaTuning.SalePreviewEarlyRemRatio", allModes),
                ("ft_bld_vp_s", ft.BuildSpecDirectVpSlotScale, 0.00, 1.25, "FormulaTuning.BuildSpecDirectVpSlotScale", allModes),
                ("ft_bld_entry_e", ft.BuildSpecEntryEffectEstimate, 2.00, 16.00, "FormulaTuning.BuildSpecEntryEffectEstimate", allModes),
                ("ft_bld_dksrch_b", ft.BuildSpecDeckSearchBonus, 0.00, 12.00, "FormulaTuning.BuildSpecDeckSearchBonus", allModes),
                ("ft_pers_char_sl", ft.PersistentCharacterRoundSlope, 0.00, 0.28, "FormulaTuning.PersistentCharacterRoundSlope", allModes),
                ("ft_char_sec_w", ft.CharacterSecondaryModeWeight, 0.00, 0.65, "FormulaTuning.CharacterSecondaryModeWeight", allModes),
                ("ft_char_dbl_cst", ft.CharacterDoubleUseConsumeCost, 0.00, 10.00, "FormulaTuning.CharacterDoubleUseConsumeCost", allModes),
                ("ft_unlk_hurdle", ft.SameTurnUnlockHurdle, 8.00, 28.00, "FormulaTuning.SameTurnUnlockHurdle", allModes),
                ("ft_unlk_gain_d", ft.SameTurnUnlockGainDiscount, 0.30, 1.20, "FormulaTuning.SameTurnUnlockGainDiscount", allModes),
                ("ft_bld_negvp_p", ft.NegativeVpFacilityPenalty, 2.00, 22.00, "FormulaTuning.NegativeVpFacilityPenalty", allModes),
                ("ft_bld_sconv_p", ft.BuildScoreConvPrimaryMult, 0.15, 1.40, "FormulaTuning.BuildScoreConvPrimaryMult", allModes),
                ("ft_bld_sconv_s", ft.BuildScoreConvSecondaryMult, 0.10, 1.20, "FormulaTuning.BuildScoreConvSecondaryMult", allModes),
                ("ft_exg_r6_r", ft.ExcessGoldRatioR6, 0.15, 0.95, "FormulaTuning.ExcessGoldRatioR6", allModes),
                ("ft_exg_r7_r", ft.ExcessGoldRatioR7, 0.25, 1.00, "FormulaTuning.ExcessGoldRatioR7", allModes),
                ("ft_exg_r8_r", ft.ExcessGoldRatioR8, 0.40, 1.20, "FormulaTuning.ExcessGoldRatioR8", allModes),
                ("ft_exg_zvp_d", ft.ExcessGoldZeroVpDiscount, 0.05, 1.00, "FormulaTuning.ExcessGoldZeroVpDiscount", allModes),
                ("ft_ov_decl_p", ft.OverlayDeclarableSlotPenalty, 2.00, 24.00, "FormulaTuning.OverlayDeclarableSlotPenalty", allModes),
                ("ft_ov_resv_p", ft.OverlayReservedSlotPenalty, 0.00, 16.00, "FormulaTuning.OverlayReservedSlotPenalty", allModes),
                ("ft_fin_2u_pen", ft.Finite2UseSavePenalty, 0.00, 14.00, "FormulaTuning.Finite2UseSavePenalty", allModes),
                ("ft_fin_1u_pen", ft.Finite1UseSavePenalty, 0.00, 18.00, "FormulaTuning.Finite1UseSavePenalty", allModes),
                ("ft_msty_2x_b", ft.MultiStyleSpecial2xBonus, 0.00, 12.00, "FormulaTuning.MultiStyleSpecial2xBonus", allModes),
                ("ft_msty_3x_b", ft.MultiStyleSpecial3xBonus, 0.00, 18.00, "FormulaTuning.MultiStyleSpecial3xBonus", allModes),
                ("ft_sale_dead_m", ft.SaleDeadGoldMult, 0.40, 1.80, "FormulaTuning.SaleDeadGoldMult", allModes),
                ("ft_sup_ret_u_b", ft.SupplyRetireOwnedUniqueBase, 4.00, 28.00, "FormulaTuning.SupplyRetireOwnedUniqueBase", infModes),
                ("ft_sup_ret_w_b", ft.SupplyRetireWeakZeroVpBonus, 0.00, 18.00, "FormulaTuning.SupplyRetireWeakZeroVpBonus", infModes),
                ("ft_wild_pan_ret", ft.WildcardPanelRetireBonus, -2.00, 18.00, "FormulaTuning.WildcardPanelRetireBonus", infModes),
                // N. 企业家模式专属战术与选角公式 (12 维)
                ("ft_ep_maj_spr", ft.EntrepreneurMajoritySprintBonus, 0.00, 12.00, "FormulaTuning.EntrepreneurMajoritySprintBonus", epModes),
                ("ft_ep_r8_prot", ft.EntrepreneurR8ProtectInfPenalty, 0.00, 14.00, "FormulaTuning.EntrepreneurR8ProtectInfPenalty", epModes),
                ("ft_ep_prst_pr", ft.EntrepreneurPreservePrestigePenalty, 0.00, 12.00, "FormulaTuning.EntrepreneurPreservePrestigePenalty", epModes),
                ("ft_ep_prst_hld", ft.EntrepreneurHoldPrestigePenalty, 6.00, 38.00, "FormulaTuning.EntrepreneurHoldPrestigePenalty", epModes),
                ("ft_ep_gang_rec", ft.EntrepreneurGangRecycleBonus, 4.00, 28.00, "FormulaTuning.EntrepreneurGangRecycleBonus", epModes),
                ("ft_ep_gang_ref", ft.EntrepreneurGangReplaceRefundUnit, 3.00, 16.00, "FormulaTuning.EntrepreneurGangReplaceRefundUnit", epModes),
                ("ft_ep_f_rem", ft.EntrepreneurFaceRemoveObserverBonus, 3.00, 22.00, "FormulaTuning.EntrepreneurFaceRemoveObserverBonus", epModes),
                ("ft_ep_f_score", ft.EntrepreneurFaceScoringModBonus, 3.00, 20.00, "FormulaTuning.EntrepreneurFaceScoringModBonus", epModes),
                ("ft_ep_f_fcol", ft.EntrepreneurFaceFreeCollectBonus, 3.00, 20.00, "FormulaTuning.EntrepreneurFaceFreeCollectBonus", epModes),
                ("ft_ep_f_cdest", ft.EntrepreneurFaceCityDestBonus, 2.00, 16.00, "FormulaTuning.EntrepreneurFaceCityDestBonus", epModes),
                ("ft_ep_bp_stk_b", ft.EntrepreneurBlueprintStackBonus, 6.00, 34.00, "FormulaTuning.EntrepreneurBlueprintStackBonus", epModes),
                ("ft_ep_stor_rem", ft.EntrepreneurStorageRemoveOwnBonus, 0.00, 12.00, "FormulaTuning.EntrepreneurStorageRemoveOwnBonus", epModes),
                // O. 岩蹄安保公司影响力操作与升级矩阵公式 (34 维)
                ("ft_comp_plc_sh_m", ft.CompanyPlaceSharedContractMult, 0.15, 1.20, "FormulaTuning.CompanyPlaceSharedContractMult", infModes),
                ("ft_comp_plc_pr_b", ft.CompanyPlaceProspectBase, 0.00, 0.85, "FormulaTuning.CompanyPlaceProspectBase", infModes),
                ("ft_comp_plc_pr_s", ft.CompanyPlaceProspectSlope, 0.10, 1.40, "FormulaTuning.CompanyPlaceProspectSlope", infModes),
                ("ft_comp_plc_leak", ft.CompanyPlaceOppLeakScale, 0.00, 1.20, "FormulaTuning.CompanyPlaceOppLeakScale", infModes),
                ("ft_comp_plc_feed", ft.CompanyPlaceFeedOppPenalty, 0.00, 1.40, "FormulaTuning.CompanyPlaceFeedOppPenalty", infModes),
                ("ft_comp_mv_act_s", ft.CompanyMoveActiveScale, 0.10, 1.40, "FormulaTuning.CompanyMoveActiveScale", infModes),
                ("ft_comp_mv_pr_b", ft.CompanyMoveProspectBase, 0.00, 0.80, "FormulaTuning.CompanyMoveProspectBase", infModes),
                ("ft_comp_mv_pr_s", ft.CompanyMoveProspectSlope, 0.00, 1.20, "FormulaTuning.CompanyMoveProspectSlope", infModes),
                ("ft_comp_mv_noc_s", ft.CompanyMoveNoContractScale, 0.00, 0.50, "FormulaTuning.CompanyMoveNoContractScale", infModes),
                ("ft_comp_ct_self_lo", ft.CompanyContractExpectedSelfLowLvAdd, 0.00, 4.00, "FormulaTuning.CompanyContractExpectedSelfLowLvAdd", infModes),
                ("ft_comp_ct_self_hi", ft.CompanyContractExpectedSelfHighLvAdd, 0.00, 2.50, "FormulaTuning.CompanyContractExpectedSelfHighLvAdd", infModes),
                ("ft_comp_ct_opp_add", ft.CompanyContractExpectedOppCoPlayAdd, 0.00, 4.00, "FormulaTuning.CompanyContractExpectedOppCoPlayAdd", infModes),
                ("ft_comp_ct_mk_base", ft.CompanyContractMarkerScaleBase, 0.00, 0.90, "FormulaTuning.CompanyContractMarkerScaleBase", infModes),
                ("ft_comp_ct_mk_slope", ft.CompanyContractMarkerScaleSlope, 0.02, 0.45, "FormulaTuning.CompanyContractMarkerScaleSlope", infModes),
                ("ft_comp_ct_mk_cap", ft.CompanyContractMarkerScaleCap, 1.00, 3.00, "FormulaTuning.CompanyContractMarkerScaleCap", infModes),
                ("ft_comp_ct_race2", ft.CompanyContractRaceBehind2Factor, 0.10, 1.00, "FormulaTuning.CompanyContractRaceBehind2Factor", infModes),
                ("ft_comp_ct_race1", ft.CompanyContractRaceBehind1Factor, 0.30, 1.10, "FormulaTuning.CompanyContractRaceBehind1Factor", infModes),
                ("ft_comp_pr_lv4", ft.CompanyProspectWeightLv4, 0.20, 1.00, "FormulaTuning.CompanyProspectWeightLv4", infModes),
                ("ft_comp_pr_lv3", ft.CompanyProspectWeightLv3, 0.10, 0.95, "FormulaTuning.CompanyProspectWeightLv3", infModes),
                ("ft_comp_pr_lv2", ft.CompanyProspectWeightLv2, 0.05, 0.85, "FormulaTuning.CompanyProspectWeightLv2", infModes),
                ("ft_comp_pr_lv1", ft.CompanyProspectWeightLv1, 0.00, 0.70, "FormulaTuning.CompanyProspectWeightLv1", infModes),
                ("ft_comp_pr_lv0", ft.CompanyProspectWeightLv0, 0.00, 0.55, "FormulaTuning.CompanyProspectWeightLv0", infModes),
                ("ft_comp_pair_add", ft.CompanyPairSetupAddWeight, 0.00, 0.85, "FormulaTuning.CompanyPairSetupAddWeight", infModes),
                ("ft_comp_pair_rem", ft.CompanyPairSetupRemoveWeight, 0.00, 0.85, "FormulaTuning.CompanyPairSetupRemoveWeight", infModes),
                ("ft_comp_pr_reg_s", ft.CompanyProspectRegionScale, 0.00, 0.85, "FormulaTuning.CompanyProspectRegionScale", infModes),
                ("ft_comp_rt_ear_p", ft.CompanyEarlyRoutePenalty, 0.00, 3.00, "FormulaTuning.CompanyEarlyRoutePenalty", infModes),
                ("ft_comp_dup_loc_p", ft.CompanyDuplicateLocPenalty, 0.00, 4.00, "FormulaTuning.CompanyDuplicateLocPenalty", infModes),
                ("ft_comp_pr_harv_s", ft.CompanyProspectHarvestScale, 0.05, 1.20, "FormulaTuning.CompanyProspectHarvestScale", infModes),
                ("ft_comp_mv_pr_loss", ft.CompanyMoveProspectFromLossScale, 0.00, 1.20, "FormulaTuning.CompanyMoveProspectFromLossScale", infModes),
                ("ft_comp_rem_un_pr", ft.CompanyRemoveUnownedProspectPenalty, 0.00, 6.00, "FormulaTuning.CompanyRemoveUnownedProspectPenalty", infModes),
                ("ft_comp_rem_un_b", ft.CompanyRemoveUnownedBasePenalty, 0.00, 4.00, "FormulaTuning.CompanyRemoveUnownedBasePenalty", infModes),
                ("ft_comp_rem_opp_b", ft.CompanyRemoveOppBaseScale, 0.00, 1.40, "FormulaTuning.CompanyRemoveOppBaseScale", infModes),
                ("ft_comp_rep_ret_b", ft.CompanyReplaceSelfOwnedRetentionBonus, 0.00, 6.00, "FormulaTuning.CompanyReplaceSelfOwnedRetentionBonus", infModes),
                ("ft_comp_rep_tmp_s", ft.CompanyReplaceOppTempoScale, 0.00, 1.40, "FormulaTuning.CompanyReplaceOppTempoScale", infModes),
                // P. 入场落点优先级：拓扑、顺位、已入场城市(顺位/企业家/企业)、在场企业、自选企业、城市样式、初始设施供应区与企业家驱动 (29 维)
                ("ft_ent_loc_rz_d", ft.EntranceRedDistWeight, 0.00, 14.00, "FormulaTuning.EntranceRedDistWeight", allModes),
                ("ft_ent_loc_fwd_e", ft.EntranceForwardExitWeight, 0.00, 8.00, "FormulaTuning.EntranceForwardExitWeight", allModes),
                ("ft_ent_loc_yel_a", ft.EntranceYellowAdjWeight, -3.00, 7.00, "FormulaTuning.EntranceYellowAdjWeight", allModes),
                ("ft_ent_loc_hub_w", ft.EntranceHubDegreeWeight, -6.00, 8.00, "FormulaTuning.EntranceHubDegreeWeight", allModes),
                ("ft_ent_loc_sreg_p", ft.EntranceSameRegionRivalPenalty, -4.00, 16.00, "FormulaTuning.EntranceSameRegionRivalPenalty", allModes),
                ("ft_ent_loc_adjr_p", ft.EntranceAdjRivalPenalty, -4.00, 10.00, "FormulaTuning.EntranceAdjRivalPenalty", allModes),
                ("ft_ent_loc_shre_p", ft.EntranceSharedExitRivalPenalty, -3.00, 10.00, "FormulaTuning.EntranceSharedExitRivalPenalty", allModes),
                ("ft_ent_loc_2hop_p", ft.EntranceTwoHopRivalPenalty, -2.00, 5.00, "FormulaTuning.EntranceTwoHopRivalPenalty", allModes),
                ("ft_ent_loc_rv_ord", ft.EntranceRivalOrderThreatScale, -0.50, 2.00, "FormulaTuning.EntranceRivalOrderThreatScale", allModes),
                ("ft_ent_loc_ord_rz", ft.EntranceOrderRedBiasSlope, -8.00, 12.00, "FormulaTuning.EntranceOrderRedBiasSlope", allModes),
                ("ft_ent_loc_ord_hb", ft.EntranceOrderHubBiasSlope, -8.00, 10.00, "FormulaTuning.EntranceOrderHubBiasSlope", allModes),
                ("ft_ent_loc_ord_av", ft.EntranceOrderAvoidRivalSlope, -6.00, 10.00, "FormulaTuning.EntranceOrderAvoidRivalSlope", allModes),
                ("ft_ent_loc_erz_s", ft.EntranceEntRouteBiasScale, -0.50, 1.50, "FormulaTuning.EntranceEntRouteBiasScale", entModes),
                ("ft_ent_loc_tr_s", ft.EntranceTableEntRedScale, -1.00, 1.50, "FormulaTuning.EntranceTableEntRedScale", entModes),
                ("ft_ent_loc_tc_s", ft.EntranceTableEntCrowdScale, -1.00, 1.50, "FormulaTuning.EntranceTableEntCrowdScale", entModes),
                ("ft_ent_loc_rv_ent", ft.EntranceRivalEntThreatScale, -0.80, 1.00, "FormulaTuning.EntranceRivalEntThreatScale", entModes),
                ("ft_ent_loc_sty_rz", ft.EntranceTableStyleRedScale, -1.00, 1.50, "FormulaTuning.EntranceTableStyleRedScale", entModes),
                ("ft_ent_loc_sty_flk", ft.EntranceTableStyleFlankScale, -1.00, 1.50, "FormulaTuning.EntranceTableStyleFlankScale", entModes),
                ("ft_ent_sty_req_flk", ft.EntranceStyleReqFlankWeight, -6.00, 6.00, "FormulaTuning.EntranceStyleReqFlankWeight", allModes),
                ("ft_ent_fac_aff_rz", ft.EntranceFacAffordRedWeight, -8.00, 8.00, "FormulaTuning.EntranceFacAffordRedWeight", allModes),
                ("ft_ent_fac_aff_flk", ft.EntranceFacAffordFlankWeight, -8.00, 8.00, "FormulaTuning.EntranceFacAffordFlankWeight", allModes),
                ("ft_ent_fac_syn_rz", ft.EntranceFacStyleSynRedWeight, -8.00, 8.00, "FormulaTuning.EntranceFacStyleSynRedWeight", allModes),
                ("ft_ent_fac_syn_flk", ft.EntranceFacStyleSynFlankWeight, -8.00, 8.00, "FormulaTuning.EntranceFacStyleSynFlankWeight", allModes),
                ("ft_ent_fac_ent_rz", ft.EntranceFacEntryRedWeight, -8.00, 8.00, "FormulaTuning.EntranceFacEntryRedWeight", allModes),
                ("ft_ent_fac_bas_yl", ft.EntranceFacBasicDemandYellowWeight, -8.00, 8.00, "FormulaTuning.EntranceFacBasicDemandYellowWeight", allModes),
                ("ft_ep_ent_rz_s", ft.EntrepreneurEntranceRedRushScale, 0.00, 2.50, "FormulaTuning.EntrepreneurEntranceRedRushScale", epModes),
                ("ft_ep_ent_flk_s", ft.EntrepreneurEntranceFlankScale, 0.00, 2.50, "FormulaTuning.EntrepreneurEntranceFlankScale", epModes),
                ("ft_ep_rv_cor_s", ft.EntranceRivalEpCorridorScale, -0.80, 1.00, "FormulaTuning.EntranceRivalEpCorridorScale", epModes),
                ("ft_ep_rv_nbr_s", ft.EntranceRivalEpNeighborScale, -0.80, 1.20, "FormulaTuning.EntranceRivalEpNeighborScale", epModes),
                // Q. 特殊计分规则牵引、无出口金券饱和、主动企业升级加速与采集过路费离散预算表 (7 维)
                ("ft_cust_end_slope", ft.CustomEndgameBlendSlope, 0.00, 0.50, "FormulaTuning.CustomEndgameBlendSlope", allModes),
                ("ft_cust_end_cap", ft.CustomEndgameBlendCap, 0.10, 1.00, "FormulaTuning.CustomEndgameBlendCap", allModes),
                ("ft_no_out_gold_sat", ft.NoOutletGoldSaturationScale, 0.25, 1.25, "FormulaTuning.NoOutletGoldSaturationScale", allModes),
                ("ft_ent_imm_accel_w", ft.EnterpriseImmediateAccelTempoWeight, 0.00, 1.00, "FormulaTuning.EnterpriseImmediateAccelTempoWeight", entModes),
                ("ft_harv_toll_pot_w", ft.HarvestTollPotentialWeight, 0.00, 1.50, "FormulaTuning.HarvestTollPotentialWeight", allModes),
                ("ft_harv_toll_ramp", ft.HarvestTollCliffRampRatio, 0.00, 0.65, "FormulaTuning.HarvestTollCliffRampRatio", allModes),
                ("ft_harv_toll_next_d", ft.HarvestTollNextRoundDiscount, 0.00, 1.00, "FormulaTuning.HarvestTollNextRoundDiscount", allModes),
                // R. A 类高价值参数扩展：第 2/4/5/6 组 (37 维)
                ("ft_rt_own_sav_s", ft.RouteOwnActiveSavingScale, 0.30, 3.00, "FormulaTuning.RouteOwnActiveSavingScale", allModes),
                ("ft_rt_multi_mine_b", ft.RouteMultiMineSavingBoost, 1.00, 2.00, "FormulaTuning.RouteMultiMineSavingBoost", allModes),
                ("ft_rt_deny_opp_f", ft.RouteDenyOppTollFactor, 0.00, 1.80, "FormulaTuning.RouteDenyOppTollFactor", allModes),
                ("ft_rt_opp_toll_s", ft.RouteOppActiveTollScale, 0.20, 2.80, "FormulaTuning.RouteOppActiveTollScale", allModes),
                ("ft_rt_share_bias", ft.RouteSharedOwnerDenomBias, 1.00, 5.00, "FormulaTuning.RouteSharedOwnerDenomBias", allModes),
                ("ft_rt_mhop_cert", ft.RouteMultiHopTollCertainty, 0.15, 1.00, "FormulaTuning.RouteMultiHopTollCertainty", allModes),
                ("ft_rt_spec_self_s", ft.RouteSpecSelfTrafficScale, 0.00, 1.00, "FormulaTuning.RouteSpecSelfTrafficScale", allModes),
                ("ft_rt_spec_oppf_s", ft.RouteSpecOppForwardScale, 0.00, 1.20, "FormulaTuning.RouteSpecOppForwardScale", allModes),
                ("ft_rt_spec_opps_s", ft.RouteSpecOppSideScale, 0.00, 0.80, "FormulaTuning.RouteSpecOppSideScale", allModes),
                ("ft_loc_free_rt_b", ft.LocationFreeRouteHarvestBonus, 1.00, 1.60, "FormulaTuning.LocationFreeRouteHarvestBonus", allModes),
                ("ft_loc_toll_disc", ft.LocationEstTollCostDiscount, 0.10, 1.20, "FormulaTuning.LocationEstTollCostDiscount", allModes),
                ("ft_ent_ord_s2_cap", ft.EnterpriseEarlyOrderStep2Cap, 0.00, 12.00, "FormulaTuning.EnterpriseEarlyOrderStep2Cap", entModes),
                ("ft_ent_ord_s2_r", ft.EnterpriseEarlyOrderStep2Ratio, 0.00, 1.20, "FormulaTuning.EnterpriseEarlyOrderStep2Ratio", entModes),
                ("ft_ent_gen_upg_b", ft.EnterpriseEarlyGenericUpgradeBonus, 0.00, 12.00, "FormulaTuning.EnterpriseEarlyGenericUpgradeBonus", entModes),
                ("ft_ent_hnd_acc_b", ft.EnterpriseHandSpecialAccelBonus, 0.00, 16.00, "FormulaTuning.EnterpriseHandSpecialAccelBonus", entModes),
                ("ft_ent_bud_1face", ft.EnterpriseBudgetSingleFaceProb, 0.25, 1.00, "FormulaTuning.EnterpriseBudgetSingleFaceProb", entModes),
                ("ft_ent_bud_pers", ft.EnterpriseBudgetPersistUpgFactor, 0.10, 1.20, "FormulaTuning.EnterpriseBudgetPersistUpgFactor", entModes),
                ("ft_ent_bud_sty", ft.EnterpriseBudgetStyleUpgFactor, 0.20, 1.20, "FormulaTuning.EnterpriseBudgetStyleUpgFactor", entModes),
                ("ft_ent_bud_strig", ft.EnterpriseBudgetSpecialTrigFactor, 0.05, 1.20, "FormulaTuning.EnterpriseBudgetSpecialTrigFactor", entModes),
                ("ft_liq_early_slp", ft.LiquidationEarlyRoundSlope, 0.05, 0.80, "FormulaTuning.LiquidationEarlyRoundSlope", allModes),
                ("ft_liq_out_thr", ft.LiquidationOutletBasicThreshold, 4.00, 24.00, "FormulaTuning.LiquidationOutletBasicThreshold", allModes),
                ("ft_liq_no_thr", ft.LiquidationNoOutletBasicThreshold, 8.00, 36.00, "FormulaTuning.LiquidationNoOutletBasicThreshold", allModes),
                ("ft_liq_rem_pres", ft.LiquidationEndgameRemainderPressure, 0.05, 1.00, "FormulaTuning.LiquidationEndgameRemainderPressure", allModes),
                ("ft_bld_gres_out", ft.BuildGoldReserveWithOutlet, 10.00, 38.00, "FormulaTuning.BuildGoldReserveWithOutlet", allModes),
                ("ft_bld_gres_no", ft.BuildGoldReserveNoOutlet, 4.00, 26.00, "FormulaTuning.BuildGoldReserveNoOutlet", allModes),
                ("ft_bld_esurp_cap", ft.BuildEarlySurplusGoldRatioCap, 0.05, 1.00, "FormulaTuning.BuildEarlySurplusGoldRatioCap", allModes),
                ("ft_fin_2u_thr", ft.Finite2UseSaveNetThreshold, 6.00, 32.00, "FormulaTuning.Finite2UseSaveNetThreshold", entModes),
                ("ft_fin_1u_thr", ft.Finite1UseSaveNetThreshold, 8.00, 38.00, "FormulaTuning.Finite1UseSaveNetThreshold", entModes),
                ("ft_disp_t_early", ft.DispatchTimeCurveEarlyScale, 0.60, 2.50, "FormulaTuning.DispatchTimeCurveEarlyScale", infModes),
                ("ft_disp_t_r7", ft.DispatchTimeCurveR7Scale, 0.10, 1.20, "FormulaTuning.DispatchTimeCurveR7Scale", infModes),
                ("ft_ent_aff_den", ft.EntranceFacAffordNormDenom, 12.00, 40.00, "FormulaTuning.EntranceFacAffordNormDenom", allModes),
                ("ft_ent_fsyn_m", ft.EntranceFacStyleSynMult, 0.50, 4.00, "FormulaTuning.EntranceFacStyleSynMult", allModes),
                ("ft_ent_st_rz_w", ft.EntranceStyleRouteToRedWeight, 0.00, 1.00, "FormulaTuning.EntranceStyleRouteToRedWeight", entModes),
                ("ft_ent_st_flk_w", ft.EntranceStyleTempoToFlankWeight, 0.00, 1.00, "FormulaTuning.EntranceStyleTempoToFlankWeight", entModes),
                ("ft_ent_flk_thr", ft.EntranceFlankToNeighborThreat, 0.00, 1.00, "FormulaTuning.EntranceFlankToNeighborThreat", allModes),
                ("ft_ent_pri_w", ft.EnterprisePrimaryBlendWeight, 0.35, 0.90, "FormulaTuning.EnterprisePrimaryBlendWeight", entModes),
                ("ft_ent_lg_r4", ft.EnterpriseLateGoldR4LeadIn, 0.00, 1.00, "FormulaTuning.EnterpriseLateGoldR4LeadIn", entModes),
            };
            foreach (var f in formulaSpecs)
            {
                Add(f.Key, $"公式参数 {f.Field}", "numeric", "TacticalDecisionService", f.Def,
                    Math.Min(f.Lo - 2.0, f.Lo), Math.Max(f.Hi + 2.0, f.Hi), f.Lo, f.Hi, "override", f.Field, f.Modes);
            }

            // F. 房间关系风格倍率（非训练权重，由房间设置决定）
            Add("style_relation_scale", "房间关系风格倍率（Neutral=0, Balanced=1, Vindictive=2）", "multiplier", "BotDifficultyCatalog",
                1.0, 0.0, 4.0, 0.0, 2.0, "multiplier", "TacticalScoringOptions.RelationStyleScale");

            // G. 企业专属叠加层 + 双企协同矩阵 + 城市样式叠加层
            // - enterprise: 8 家企业(64) + C(8,2)=28 双企协同 + 12 城市样式(60) = 152 维（总 656 维）
            // - infected / entrepreneur: 10 家企业(80) + C(10,2)=45 双企协同 + 15 城市样式(75) = 200 维（infected 总 765 维 / entrepreneur 总 777 维）
            var entKeys = new (string Id, string Pfx, List<string> Modes)[]
            {
                ("enterprise.blacksteel",                   "eo_bs",  entModes),
                ("enterprise.fussen_bank",                  "eo_fb",  entModes),
                ("enterprise.hyde_brothers",                "eo_hb",  entModes),
                ("enterprise.mama_johns",                   "eo_mj",  entModes),
                ("enterprise.raythean",                     "eo_rt",  entModes),
                ("enterprise.rhine_lab",                    "eo_rl",  entModes),
                ("enterprise.rhodes_island",                "eo_ri",  entOnlyModes),
                ("enterprise.rim_billiton",                 "eo_rb",  entModes),
                ("infected.enterprise.maylander_foundation","eo_mf",  infModes),
                ("infected.enterprise.rhodes_island",       "eo_iri", infModes),
                ("infected.enterprise.stonehoove_security", "eo_sh",  infModes),
            };
            foreach (var ek in entKeys)
            {
                bool isMj = ek.Id == "enterprise.mama_johns";
                Add($"{ek.Pfx}_draft", $"企业叠加 {ek.Id} DraftPreferenceBias", "value_unit", "PhaseDecisionService", 0.0, -30.0, 40.0, -18.0, 26.0, "override", $"EnterpriseStrategyProfiles[{ek.Id}].DraftPreferenceBias", ek.Modes);
                Add($"{ek.Pfx}_upg", $"企业叠加 {ek.Id} UpgradeFocusBias", "value_unit", "EnterpriseAndFacilityValuationService", isMj ? 5.0 : 0.0, -10.0, 20.0, -5.0, 14.0, "override", $"EnterpriseStrategyProfiles[{ek.Id}].UpgradeFocusBias", ek.Modes);
                Add($"{ek.Pfx}_spec_m", $"企业叠加 {ek.Id} SpecialPriorityMult", "multiplier", "EnterpriseAndFacilityValuationService", isMj ? 1.25 : 1.0, 0.10, 4.0, 0.30, 2.80, "override", $"EnterpriseStrategyProfiles[{ek.Id}].SpecialPriorityMult", ek.Modes);
                Add($"{ek.Pfx}_lgold", $"企业叠加 {ek.Id} LateGoldCurveDelta", "ratio", "ValueProfileService", isMj ? 0.65 : 0.0, -1.5, 4.0, -0.85, 2.40, "override", $"EnterpriseStrategyProfiles[{ek.Id}].LateGoldCurveDelta", ek.Modes);
                Add($"{ek.Pfx}_bres", $"企业叠加 {ek.Id} BasicResourceCurveDelta", "ratio", "ValueProfileService", 0.0, -1.5, 3.0, -0.75, 1.80, "override", $"EnterpriseStrategyProfiles[{ek.Id}].BasicResourceCurveDelta", ek.Modes);
                Add($"{ek.Pfx}_fbld", $"企业叠加 {ek.Id} FacilityBuildDriveDelta", "value_unit", "TacticalDecisionService", 0.0, -25.0, 40.0, -12.0, 24.0, "override", $"EnterpriseStrategyProfiles[{ek.Id}].FacilityBuildDriveDelta", ek.Modes);
                Add($"{ek.Pfx}_rz", $"企业叠加 {ek.Id} RouteRedZoneBiasDelta", "value_unit", "StrategicContextService", 0.0, -30.0, 30.0, -18.0, 18.0, "override", $"EnterpriseStrategyProfiles[{ek.Id}].RouteRedZoneBiasDelta", ek.Modes);
                Add($"{ek.Pfx}_sale_m", $"企业叠加 {ek.Id} SaleAggressionMult", "multiplier", "StrategicContextService", isMj ? 1.65 : 1.0, 0.10, 4.0, 0.30, 2.80, "override", $"EnterpriseStrategyProfiles[{ek.Id}].SaleAggressionMult", ek.Modes);
                Add($"{ek.Pfx}_ent_rz", $"企业叠加 {ek.Id} EntranceRedRushBias", "value_unit", "SpatialValuationService", 0.0, -18.0, 20.0, -10.0, 12.0, "override", $"EnterpriseStrategyProfiles[{ek.Id}].EntranceRedRushBias", ek.Modes);
                Add($"{ek.Pfx}_ent_flk", $"企业叠加 {ek.Id} EntranceFlankAloneBias", "value_unit", "SpatialValuationService", 0.0, -18.0, 20.0, -10.0, 12.0, "override", $"EnterpriseStrategyProfiles[{ek.Id}].EntranceFlankAloneBias", ek.Modes);
            }
            for (int i = 0; i < entKeys.Length; i++)
            {
                for (int j = i + 1; j < entKeys.Length; j++)
                {
                    bool iEntOnly = ReferenceEquals(entKeys[i].Modes, entOnlyModes);
                    bool jEntOnly = ReferenceEquals(entKeys[j].Modes, entOnlyModes);
                    bool iInfOnly = ReferenceEquals(entKeys[i].Modes, infModes);
                    bool jInfOnly = ReferenceEquals(entKeys[j].Modes, infModes);
                    if ((iEntOnly && jInfOnly) || (iInfOnly && jEntOnly)) continue;
                    var pairModes = (iEntOnly || jEntOnly) ? entOnlyModes
                        : (iInfOnly || jInfOnly) ? infModes
                        : entModes;
                    string s1 = entKeys[i].Pfx.Substring(3);
                    string s2 = entKeys[j].Pfx.Substring(3);
                    Add($"epair_{s1}_{s2}", $"双企协同 {entKeys[i].Id}|{entKeys[j].Id}", "value_unit", "PhaseDecisionService",
                        0.0, -30.0, 40.0, -16.0, 24.0, "override", $"EnterprisePairSynergies[{entKeys[i].Id}|{entKeys[j].Id}]", pairModes);
                }
            }
            var styleKeys = new (string Id, string Pfx, List<string> Modes)[]
            {
                ("city_style_city_construction_frontier",          "so_ccf", entModes),
                ("city_style_composite_power_system",              "so_cps", entModes),
                ("city_style_core_commercial_area",                "so_cca", entModes),
                ("city_style_efficient_mobile_management_system",  "so_emm", entModes),
                ("city_style_large_enterprise_park",               "so_lep", entModes),
                ("city_style_material_relay_station",              "so_mrs", entModes),
                ("city_style_military_industrial_area",            "so_mia", entModes),
                ("city_style_mobilization_support_system",         "so_mss", entModes),
                ("city_style_pioneer_command_hub",                 "so_pch", entModes),
                ("city_style_pioneer_outpost",                     "so_po",  entModes),
                ("city_style_security_district",                   "so_sd",  entModes),
                ("city_style_source_stone_industrial_hub",         "so_ssi", entModes),
                ("infected.city_style.district_management",        "so_dm",  infModes),
                ("infected.city_style.emerging_buildings",         "so_eb",  infModes),
                ("infected.city_style.enterprise_offices",         "so_eo",  infModes),
            };
            foreach (var sk in styleKeys)
            {
                Add($"{sk.Pfx}_plan", $"样式叠加 {sk.Id} TargetPlanPriorityBias", "value_unit", "StrategicContextService", 0.0, -35.0, 45.0, -20.0, 30.0, "override", $"CityStyleStrategyProfiles[{sk.Id}].TargetPlanPriorityBias", sk.Modes);
                Add($"{sk.Pfx}_decl_m", $"样式叠加 {sk.Id} DeclarationUrgencyMult", "multiplier", "BotActionRoundCandidateBuilder", 1.0, 0.10, 4.0, 0.30, 2.80, "override", $"CityStyleStrategyProfiles[{sk.Id}].DeclarationUrgencyMult", sk.Modes);
                Add($"{sk.Pfx}_act_m", $"样式叠加 {sk.Id} SpecialActionPriorityMult", "multiplier", "TacticalDecisionService", 1.0, 0.10, 4.0, 0.25, 2.80, "override", $"CityStyleStrategyProfiles[{sk.Id}].SpecialActionPriorityMult", sk.Modes);
                Add($"{sk.Pfx}_tempo", $"样式叠加 {sk.Id} BoardBuildTempoDelta", "value_unit", "StrategicContextService", 0.0, -25.0, 40.0, -12.0, 24.0, "override", $"CityStyleStrategyProfiles[{sk.Id}].BoardBuildTempoDelta", sk.Modes);
                Add($"{sk.Pfx}_rz", $"样式叠加 {sk.Id} RouteRedZoneBiasDelta", "value_unit", "StrategicContextService", 0.0, -30.0, 30.0, -16.0, 16.0, "override", $"CityStyleStrategyProfiles[{sk.Id}].RouteRedZoneBiasDelta", sk.Modes);
                Add($"{sk.Pfx}_ent_rz", $"样式叠加 {sk.Id} EntranceRedRushBias", "value_unit", "SpatialValuationService", 0.0, -18.0, 20.0, -10.0, 12.0, "override", $"CityStyleStrategyProfiles[{sk.Id}].EntranceRedRushBias", sk.Modes);
                Add($"{sk.Pfx}_ent_flk", $"样式叠加 {sk.Id} EntranceFlankAloneBias", "value_unit", "SpatialValuationService", 0.0, -18.0, 20.0, -10.0, 12.0, "override", $"CityStyleStrategyProfiles[{sk.Id}].EntranceFlankAloneBias", sk.Modes);
            }

            return manifest;
        }
    }
}
