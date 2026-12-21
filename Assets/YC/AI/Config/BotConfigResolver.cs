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
                ("eff_discard", "character.discard", 2.50, allModes),
                ("eff_main_act", "action.main", 2.50, allModes),
                ("eff_cover", "character.cover", 2.50, allModes),
                ("eff_build", "facility.build", 2.50, allModes),
                ("eff_city_move", "city.move", 2.50, allModes),
                ("eff_harvest", "resource.harvest", 2.50, allModes),
                ("eff_ev_green", "event.green", 2.50, allModes),
                ("eff_ev_yellow", "event.yellow", 2.50, allModes),
                ("eff_ev_red", "event.red", 2.50, allModes),
                ("eff_upg", "enterprise.upgrade", 2.60, entModes),
                ("eff_spec", "enterprise.special", 2.60, entModes),
                ("eff_contract", "enterprise.contract", 2.50, entModes),
                ("eff_disp", "operator.dispatch", 2.50, infModes),
                ("eff_honor", "honor.award", 2.50, infModes),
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

            // E. 全量 TacticalFormulaParams (100 维)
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
            };
            foreach (var f in formulaSpecs)
            {
                Add(f.Key, $"公式参数 {f.Field}", "numeric", "TacticalDecisionService", f.Def,
                    Math.Min(f.Lo - 2.0, f.Lo), Math.Max(f.Hi + 2.0, f.Hi), f.Lo, f.Hi, "override", f.Field, f.Modes);
            }

            // F. 房间关系风格倍率（非训练权重，由房间设置决定）
            Add("style_relation_scale", "房间关系风格倍率（Neutral=0, Balanced=1, Vindictive=2）", "multiplier", "BotDifficultyCatalog",
                1.0, 0.0, 4.0, 0.0, 2.0, "multiplier", "TacticalScoringOptions.RelationStyleScale");

            // G. 企业专属叠加层 (64 维) + 双企协同矩阵 (28 维) + 城市样式叠加层 (60 维) = 152 维
            var entKeys = new (string Id, string Pfx)[]
            {
                ("enterprise.blacksteel", "eo_bs"),
                ("enterprise.fussen_bank", "eo_fb"),
                ("enterprise.hyde_brothers", "eo_hb"),
                ("enterprise.mama_johns", "eo_mj"),
                ("enterprise.raythean", "eo_rt"),
                ("enterprise.rhine_lab", "eo_rl"),
                ("enterprise.rhodes_island", "eo_ri"),
                ("enterprise.rim_billiton", "eo_rb"),
            };
            foreach (var ek in entKeys)
            {
                bool isMj = ek.Id == "enterprise.mama_johns";
                Add($"{ek.Pfx}_draft", $"企业叠加 {ek.Id} DraftPreference", "value_unit", "PhaseDecisionService", 0.0, -30.0, 40.0, -18.0, 26.0, "override", $"EnterpriseProfiles[{ek.Id}].DraftPreference", entOnlyModes);
                Add($"{ek.Pfx}_upg", $"企业叠加 {ek.Id} UpgradePriority", "value_unit", "EnterpriseAndFacilityValuationService", isMj ? 5.0 : 0.0, -10.0, 20.0, -5.0, 14.0, "override", $"EnterpriseProfiles[{ek.Id}].UpgradePriority", entOnlyModes);
                Add($"{ek.Pfx}_spec_m", $"企业叠加 {ek.Id} SpecialActionScale", "multiplier", "EnterpriseAndFacilityValuationService", isMj ? 1.25 : 1.0, 0.10, 4.0, 0.30, 2.80, "override", $"EnterpriseProfiles[{ek.Id}].SpecialActionScale", entOnlyModes);
                Add($"{ek.Pfx}_lgold", $"企业叠加 {ek.Id} LateGoldBonus", "ratio", "ValueProfileService", isMj ? 0.65 : 0.0, -1.5, 4.0, -0.85, 2.40, "override", $"EnterpriseProfiles[{ek.Id}].LateGoldBonus", entOnlyModes);
                Add($"{ek.Pfx}_bres", $"企业叠加 {ek.Id} BasicResourceCurveOffset", "ratio", "ValueProfileService", 0.0, -1.5, 3.0, -0.75, 1.80, "override", $"EnterpriseProfiles[{ek.Id}].BasicResourceCurveOffset", entOnlyModes);
                Add($"{ek.Pfx}_fbld", $"企业叠加 {ek.Id} FacilityBuildBonus", "value_unit", "TacticalDecisionService", 0.0, -25.0, 40.0, -12.0, 24.0, "override", $"EnterpriseProfiles[{ek.Id}].FacilityBuildBonus", entOnlyModes);
                Add($"{ek.Pfx}_rz", $"企业叠加 {ek.Id} RedZoneStanceBias", "value_unit", "StrategicContextService", 0.0, -30.0, 30.0, -18.0, 18.0, "override", $"EnterpriseProfiles[{ek.Id}].RedZoneStanceBias", entOnlyModes);
                Add($"{ek.Pfx}_sale_m", $"企业叠加 {ek.Id} ResourceSaleUrgencyMult", "multiplier", "TacticalDecisionService", isMj ? 1.65 : 1.0, 0.10, 4.0, 0.30, 2.80, "override", $"EnterpriseProfiles[{ek.Id}].ResourceSaleUrgencyMult", entOnlyModes);
            }
            for (int i = 0; i < entKeys.Length; i++)
            {
                for (int j = i + 1; j < entKeys.Length; j++)
                {
                    string s1 = entKeys[i].Pfx.Substring(3);
                    string s2 = entKeys[j].Pfx.Substring(3);
                    Add($"epair_{s1}_{s2}", $"双企协同 {entKeys[i].Id}|{entKeys[j].Id}", "value_unit", "PhaseDecisionService",
                        0.0, -30.0, 40.0, -16.0, 24.0, "override", $"EnterprisePairSynergies[{entKeys[i].Id}|{entKeys[j].Id}]", entOnlyModes);
                }
            }
            var styleKeys = new (string Id, string Pfx)[]
            {
                ("city_style_city_construction_frontier", "so_ccf"),
                ("city_style_composite_power_system", "so_cps"),
                ("city_style_core_commercial_area", "so_cca"),
                ("city_style_efficient_mobile_management_system", "so_emm"),
                ("city_style_large_enterprise_park", "so_lep"),
                ("city_style_material_relay_station", "so_mrs"),
                ("city_style_military_industrial_area", "so_mia"),
                ("city_style_mobilization_support_system", "so_mss"),
                ("city_style_pioneer_command_hub", "so_pch"),
                ("city_style_pioneer_outpost", "so_po"),
                ("city_style_security_district", "so_sd"),
                ("city_style_source_stone_industrial_hub", "so_ssi"),
            };
            foreach (var sk in styleKeys)
            {
                Add($"{sk.Pfx}_plan", $"样式叠加 {sk.Id} PlanPriority", "value_unit", "StrategicContextService", 0.0, -35.0, 45.0, -20.0, 30.0, "override", $"CityStyleProfiles[{sk.Id}].PlanPriority", entOnlyModes);
                Add($"{sk.Pfx}_decl_m", $"样式叠加 {sk.Id} DeclarationUrgencyMult", "multiplier", "BotActionRoundCandidateBuilder", 1.0, 0.10, 4.0, 0.30, 2.80, "override", $"CityStyleProfiles[{sk.Id}].DeclarationUrgencyMult", entOnlyModes);
                Add($"{sk.Pfx}_act_m", $"样式叠加 {sk.Id} SpecialActionScale", "multiplier", "TacticalDecisionService", 1.0, 0.10, 4.0, 0.25, 2.80, "override", $"CityStyleProfiles[{sk.Id}].SpecialActionScale", entOnlyModes);
                Add($"{sk.Pfx}_tempo", $"样式叠加 {sk.Id} TempoBoost", "value_unit", "StrategicContextService", 0.0, -25.0, 40.0, -12.0, 24.0, "override", $"CityStyleProfiles[{sk.Id}].TempoBoost", entOnlyModes);
                Add($"{sk.Pfx}_rz", $"样式叠加 {sk.Id} RedZoneStanceBias", "value_unit", "StrategicContextService", 0.0, -30.0, 30.0, -16.0, 16.0, "override", $"CityStyleProfiles[{sk.Id}].RedZoneStanceBias", entOnlyModes);
            }

            return manifest;
        }
    }
}
