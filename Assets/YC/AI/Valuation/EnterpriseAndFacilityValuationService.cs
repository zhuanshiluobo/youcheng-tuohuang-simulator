using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using YC.AI.Contracts;
using YC.Domain.Effects;
using YC.Domain.Enterprises;
using YC.Domain.Facilities;
using YC.Domain.Items;
using YC.Domain.State;

namespace YC.AI.Valuation
{
    public readonly struct EnterpriseSeatState
    {
        public readonly string ItemId;
        public readonly string DefId;
        public readonly int Level;

        public EnterpriseSeatState(string itemId, string defId, int level)
        {
            ItemId = itemId;
            DefId = defId;
            Level = level;
        }
    }

    /// <summary>
    /// 基于 EffectRegistry + EffectSpecValuationAnalyzer 的企业整轨/特效/升级与设施入场估值服务（0 正则、0 中文散文解析）。
    /// </summary>
    public sealed class EnterpriseAndFacilityValuationService
    {
        private readonly EffectRegistry effectRegistry;
        private readonly EffectSpecValuationAnalyzer specAnalyzer;

        public EnterpriseAndFacilityValuationService(
            EffectRegistry effectRegistry = null,
            EffectSpecValuationAnalyzer specAnalyzer = null)
        {
            this.effectRegistry = effectRegistry;
            this.specAnalyzer = specAnalyzer ?? new EffectSpecValuationAnalyzer();
        }

        public static List<EnterpriseSeatState> GetPlayerEnterpriseStates(GameStateView view, int playerId)
        {
            var list = new List<EnterpriseSeatState>();
            if (view?.ItemZones?.Zones == null || view.ItemZones.Items == null || playerId <= 0) return list;

            string localId = "cooperation_" + playerId.ToString(CultureInfo.InvariantCulture);
            foreach (var z in view.ItemZones.Zones)
            {
                if (z?.Zone == null ||
                    z.Zone.ParentKind != ZoneParentKind.Item ||
                    z.Zone.TemplateId != "core.zone.board_marker_track" ||
                    z.Zone.LocalZoneId != localId ||
                    z.Zone.OwnerPlayerId != playerId)
                {
                    continue;
                }
                var marker = view.ItemZones.Items.FirstOrDefault(i => i != null && i.ZoneId == z.Zone.ZoneId);
                if (marker == null || string.IsNullOrEmpty(marker.SlotId) || !marker.SlotId.StartsWith("level_", StringComparison.Ordinal))
                    continue;
                if (!int.TryParse(marker.SlotId.Substring(6), NumberStyles.None, CultureInfo.InvariantCulture, out int lvl))
                    continue;

                string entItemId = z.Zone.ParentId;
                var entItem = view.ItemZones.Items.FirstOrDefault(i => i != null && string.Equals(i.ItemId, entItemId, StringComparison.Ordinal));
                string entDefId = entItem?.DefinitionId ?? entItemId;
                list.Add(new EnterpriseSeatState(entItemId, entDefId, lvl));
            }
            return list;
        }

        public static int GetMaxPlayerEnterpriseLevel(GameStateView view, int playerId)
        {
            var states = GetPlayerEnterpriseStates(view, playerId);
            int maxLvl = 0;
            foreach (var st in states)
            {
                if (st.Level > maxLvl) maxLvl = st.Level;
            }
            return maxLvl;
        }

        public static int GetPlayerEnterpriseLevel(GameStateView view, int playerId, string enterpriseItemId)
        {
            if (string.IsNullOrEmpty(enterpriseItemId)) return -1;
            var states = GetPlayerEnterpriseStates(view, playerId);
            foreach (var st in states)
            {
                if (string.Equals(st.ItemId, enterpriseItemId, StringComparison.Ordinal))
                    return st.Level;
            }
            return -1;
        }

        /// <summary>
        /// 无正则解析企业特效等级（查找 "level_" 前缀数字）。
        /// </summary>
        public static int ExtractEnterpriseSpecialLevel(string specId, string fallbackCid)
        {
            int ParseFrom(string s)
            {
                if (string.IsNullOrEmpty(s)) return -1;
                int idx = s.IndexOf("level_", StringComparison.OrdinalIgnoreCase);
                if (idx < 0) return -1;
                int start = idx + 6;
                int end = start;
                while (end < s.Length && char.IsDigit(s[end])) end++;
                if (end > start && int.TryParse(s.Substring(start, end - start), NumberStyles.None, CultureInfo.InvariantCulture, out int lvl) && lvl > 0)
                    return lvl;
                return -1;
            }

            int l1 = ParseFrom(specId);
            if (l1 > 0) return l1;
            int l2 = ParseFrom(fallbackCid);
            if (l2 > 0) return l2;
            return 1;
        }

        public string ResolveEnterpriseLevelAbilityId(
            GameStateView view,
            string enterpriseItemId,
            EnterpriseDefinition entDef,
            int level)
        {
            if (entDef == null) return string.Empty;
            var lvDef = entDef.Levels?.FirstOrDefault(x => x != null && x.Level == level);
            if (lvDef == null) return string.Empty;
            if (!string.IsNullOrEmpty(lvDef.AbilityId)) return lvDef.AbilityId;

            if (string.Equals(lvDef.Kind, "department_reward", StringComparison.OrdinalIgnoreCase))
            {
                string deptDefId = ResolveActiveDepartmentDefId(view, enterpriseItemId, entDef.DefinitionId);
                if (!string.IsNullOrEmpty(deptDefId))
                {
                    var dept = effectRegistry?.EnterpriseDefinitions?.FindDepartment(deptDefId);
                    var rew = dept?.Rewards?.FirstOrDefault(r => r != null && r.Level == level);
                    if (rew != null && !string.IsNullOrEmpty(rew.AbilityId))
                        return rew.AbilityId;
                }
            }
            return string.Empty;
        }

        private string ResolveActiveDepartmentDefId(GameStateView view, string enterpriseItemId, string enterpriseDefId)
        {
            if (view?.ItemZones?.Zones != null && view.ItemZones.Items != null)
            {
                string effectiveItemId = enterpriseItemId;
                if (string.IsNullOrEmpty(effectiveItemId) && !string.IsNullOrEmpty(enterpriseDefId))
                {
                    effectiveItemId = view.ItemZones.Items
                        .FirstOrDefault(i => i != null && string.Equals(i.DefinitionId, enterpriseDefId, StringComparison.Ordinal))
                        ?.ItemId ?? string.Empty;
                }
                if (!string.IsNullOrEmpty(effectiveItemId))
                {
                    var deptZone = view.ItemZones.Zones.FirstOrDefault(z =>
                        z?.Zone != null &&
                        z.Zone.ParentKind == ZoneParentKind.Item &&
                        string.Equals(z.Zone.ParentId, effectiveItemId, StringComparison.Ordinal) &&
                        z.Zone.TemplateId == EnterpriseStateQuery.DepartmentSlotTemplate);
                    if (deptZone != null)
                    {
                        var deptItem = view.ItemZones.Items.FirstOrDefault(i => i != null && string.Equals(i.ZoneId, deptZone.Zone.ZoneId, StringComparison.Ordinal));
                        if (deptItem != null && !string.IsNullOrEmpty(deptItem.DefinitionId))
                            return deptItem.DefinitionId;
                    }
                }
            }

            return string.Empty;
        }

        public bool TryPreviewEnterpriseAbilitySummary(
            GameState previewState,
            GameStateView view,
            int playerId,
            int round,
            string enterpriseItemId,
            string abilityId,
            ValueProfileService vp,
            out CandidateEffectSummary summary,
            bool ignoreCurrentAffordability = false,
            bool preserveDirectConditionNetValue = false,
            double overflowActionValue = 10.0)
        {
            summary = null;
            if (effectRegistry == null || previewState == null || string.IsNullOrEmpty(abilityId))
                return false;

            if (effectRegistry.TryPreviewEnterpriseAbilitySpecs(previewState, playerId, enterpriseItemId ?? string.Empty, abilityId, out var specs) &&
                specs != null && specs.Count > 0)
            {
                summary = specAnalyzer.AnalyzeSpecs(
                    specs,
                    view,
                    playerId,
                    round,
                    vp,
                    isCleanupContext: false,
                    defaultAsCost: false,
                    cacheKey: "ent_ability:" + (enterpriseItemId ?? string.Empty) + ":" + abilityId,
                    sourceCategory: "enterprise.ability",
                    sourceDefinitionId: abilityId,
                    effectRegistry: effectRegistry,
                    previewState: previewState,
                    ignoreCurrentAffordability: ignoreCurrentAffordability,
                    preserveDirectConditionNetValue: preserveDirectConditionNetValue,
                    overflowActionValue: overflowActionValue);
                return summary != null;
            }

            if (effectRegistry.TryPreviewStructuredValuation(previewState, playerId, abilityId, out var pvNode, sourceItemId: enterpriseItemId ?? string.Empty) &&
                pvNode != null)
            {
                if (!ignoreCurrentAffordability && specs != null && specs.Count == 0 &&
                    effectRegistry.TryPreviewEnterpriseAbilitySpecs(previewState, playerId, enterpriseItemId ?? string.Empty, abilityId, out _))
                {
                    // 脚本实际可执行但因当前牌面前置不满足（如弃牌区为空）显式返回空规格时，实战不回退静态前瞻估值
                    return false;
                }
                summary = specAnalyzer.AnalyzePreviewNode(
                    pvNode,
                    view,
                    playerId,
                    round,
                    vp,
                    isCleanupContext: false,
                    cacheKey: "ent_ability_pv:" + (enterpriseItemId ?? string.Empty) + ":" + abilityId,
                    sourceCategory: "enterprise.ability",
                    sourceDefinitionId: abilityId,
                    effectRegistry: effectRegistry,
                    previewState: previewState,
                    ignoreCurrentAffordability: ignoreCurrentAffordability,
                    preserveDirectConditionNetValue: preserveDirectConditionNetValue,
                    overflowActionValue: overflowActionValue);
                return summary != null;
            }

            return false;
        }

        public double EstimateEnterpriseLevelValue(
            GameState previewState,
            GameStateView view,
            int playerId,
            string entItemId,
            string entDefId,
            int level,
            ValueProfileService vp,
            out bool isSpecial,
            out bool isReward,
            double overflowActionValue = 10.0)
        {
            return EvaluateEnterpriseLevelDetails(
                previewState, view, playerId, entItemId, entDefId, level, vp,
                out isSpecial, out isReward, out _, overflowActionValue);
        }

        private double EvaluateEnterpriseLevelDetails(
            GameState previewState,
            GameStateView view,
            int playerId,
            string entItemId,
            string entDefId,
            int level,
            ValueProfileService vp,
            out bool isSpecial,
            out bool isReward,
            out bool isExtraActionSpecial,
            double overflowActionValue = 10.0)
        {
            isSpecial = false;
            isReward = false;
            isExtraActionSpecial = false;
            if (string.IsNullOrEmpty(entDefId) || level < 1 || level > 5) return 0.0;

            int round = Math.Max(1, view?.Round ?? 1);
            var entDef = effectRegistry?.EnterpriseDefinitions?.FindEnterprise(entDefId);
            var lvDef = entDef?.Levels?.FirstOrDefault(x => x != null && x.Level == level);
            if (lvDef != null)
            {
                isSpecial = string.Equals(lvDef.Kind, "special", StringComparison.OrdinalIgnoreCase);
                isReward = string.Equals(lvDef.Kind, "reward", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(lvDef.Kind, "department_reward", StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                isReward = true;
            }

            double specVal = 0.0;
            int curEntLevel = GetPlayerEnterpriseLevel(view, playerId, entItemId);
            bool ignoreAff = curEntLevel < 0 || level > curEntLevel;
            string abId = ResolveEnterpriseLevelAbilityId(view, entItemId, entDef, level);
            if (!string.IsNullOrEmpty(abId) &&
                TryPreviewEnterpriseAbilitySummary(previewState, view, playerId, round, entItemId, abId, vp, out var abilitySum,
                    ignoreCurrentAffordability: ignoreAff, overflowActionValue: overflowActionValue) &&
                abilitySum.CoverageLevel != ValuationCoverageLevel.Uncovered)
            {
                double raw = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(abilitySum, vp, view, playerId, round, overflowActionValue);
                if (raw > 0.0) specVal = raw;
                isExtraActionSpecial = isSpecial && (abilitySum.ExtraActionCount > 0 ||
                                                     abilitySum.SelfDelta.BuildFacilityCount > 0 ||
                                                     abilitySum.UnboundCityMoveCount > 0 ||
                                                     abilitySum.UnboundExploreCount > 0);
            }

            if (isSpecial && specVal > 0.0)
            {
                return specVal + level * 0.4;
            }

            return specVal;
        }

        public double ComputeBestUnlockedEnterpriseSpecialValue(
            GameState previewState,
            GameStateView view,
            int playerId,
            IReadOnlyList<EnterpriseSeatState> allStates,
            ValueProfileService vp,
            double overflowActionValue = 10.0)
        {
            double best = 0.0;
            if (allStates == null) return 0.0;
            foreach (var st in allStates)
            {
                for (int lv = 1; lv <= st.Level && lv <= 5; lv++)
                {
                    double v = EstimateEnterpriseLevelValue(previewState, view, playerId, st.ItemId, st.DefId, lv, vp, out bool isSpec, out _, overflowActionValue);
                    if (isSpec && v > best) best = v;
                }
            }
            return best;
        }

        public double EvaluateBestAffordableEnterpriseSpecialValue(
            GameState previewState,
            GameStateView view,
            int playerId,
            IReadOnlyList<EnterpriseSeatState> allStates,
            ValueProfileService vp,
            StrategicContext strategicContext,
            out bool hasAffordableSpecial,
            int topCount = 1,
            int bonusLevelsBeforeSpecial = 0,
            double? overflowActionValueOverride = null)
        {
            hasAffordableSpecial = false;
            if (view == null || playerId <= 0 || topCount <= 0) return 0.0;
            if (allStates == null || allStates.Count == 0) return 0.0;

            int round = Math.Max(1, view.Round);
            var cons = strategicContext?.Consumption;
            var tracker = strategicContext?.CardTracker;
            double overflowVal = overflowActionValueOverride ?? strategicContext?.OverflowAction?.MarginalActionValue ?? 10.0;
            var affordableValues = new List<double>();

            foreach (var st in allStates)
            {
                if (st.Level <= 0 && bonusLevelsBeforeSpecial <= 0) continue;
                int maxReachableLv = Math.Min(5, Math.Max(0, st.Level) + Math.Max(0, bonusLevelsBeforeSpecial));
                if (maxReachableLv <= 0) continue;
                var entDef = effectRegistry?.EnterpriseDefinitions?.FindEnterprise(st.DefId);
                for (int lv = 1; lv <= maxReachableLv; lv++)
                {
                    var lvDef = entDef?.Levels?.FirstOrDefault(x => x != null && x.Level == lv);
                    if (lvDef == null || !string.Equals(lvDef.Kind, "special", StringComparison.OrdinalIgnoreCase))
                        continue;

                    double specVal = 0.0;
                    bool affordable = true;
                    bool analyzed = false;

                    if (effectRegistry != null && previewState != null && !string.IsNullOrEmpty(lvDef.AbilityId) &&
                        effectRegistry.TryPreviewEnterpriseAbilitySpecs(previewState, playerId, st.ItemId ?? string.Empty, lvDef.AbilityId, out var rawSpecs) &&
                        rawSpecs != null && rawSpecs.Count > 0)
                    {
                        var sum = specAnalyzer.AnalyzeSpecs(
                            rawSpecs,
                            view,
                            playerId,
                            round,
                            vp,
                            isCleanupContext: false,
                            defaultAsCost: false,
                            cacheKey: "ent_spec_eval:" + st.ItemId + ":" + lvDef.AbilityId,
                            sourceCategory: "enterprise.special",
                            sourceDefinitionId: lvDef.AbilityId,
                            effectRegistry: effectRegistry,
                            previewState: previewState,
                            ignoreCurrentAffordability: false,
                            preserveDirectConditionNetValue: true,
                            overflowActionValue: overflowVal);

                        var self = view.Players?.FirstOrDefault(p => p != null && p.PlayerId == playerId);
                        affordable = sum.MechanismScoreBonus > -30.0 &&
                                     EffectSpecValuationAnalyzer.CanAffordDelta(self?.Resources, sum.SelfDelta) &&
                                     (sum.SelfDelta.Score >= 0 || (self?.Score ?? 0) >= -sum.SelfDelta.Score);
                        if (!affordable) continue;

                        if (sum.CoverageLevel != ValuationCoverageLevel.Uncovered)
                        {
                            specVal = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(sum, vp, view, playerId, round, overflowVal);
                            if (cons != null && cons.ScoreConversionBoost > 0.0 &&
                                (sum.SelfDelta.Score > 0 || sum.SelfDelta.PureOriginium > 0) &&
                                (sum.SelfDelta.GoldVoucher < 0 || sum.SelfDelta.Originium < 0 || sum.SelfDelta.Iron < 0 || sum.SelfDelta.OriginiumShard < 0))
                            {
                                specVal += cons.ScoreConversionBoost;
                            }
                            bool isExtraActionSpecial = sum.ExtraActionCount > 0 ||
                                                        sum.SelfDelta.BuildFacilityCount > 0 ||
                                                        sum.UnboundCityMoveCount > 0 ||
                                                        sum.UnboundExploreCount > 0;
                            if (tracker != null && tracker.SupplyEnterpriseSpecialFacilityCount > 0 && isExtraActionSpecial)
                            {
                                specVal += Math.Max(0.0, overflowVal * 0.65);
                            }
                            var entOvSpec = vp?.Profile?.ResolveEnterpriseOverlay(st.DefId);
                            if (entOvSpec != null && Math.Abs(entOvSpec.SpecialPriorityMult - 1.0) > 1e-6)
                            {
                                specVal *= Math.Max(0.20, entOvSpec.SpecialPriorityMult);
                            }
                            if (specVal <= 0.0) continue;
                            analyzed = true;
                        }
                    }

                    if (!analyzed)
                    {
                        continue;
                    }
                    affordableValues.Add(specVal);
                }
            }

            if (affordableValues.Count == 0) return 0.0;
            affordableValues.Sort((a, b) => b.CompareTo(a));
            hasAffordableSpecial = true;

            double sumTop = 0.0;
            int take = Math.Min(topCount, affordableValues.Count);
            for (int i = 0; i < take; i++)
            {
                if (affordableValues[i] > 0.0 || i == 0)
                    sumTop += affordableValues[i];
            }
            return sumTop;
        }

        public double EvaluateEnterpriseUpgradeRawProgressionValue(
            GameState previewState,
            GameStateView view,
            int playerId,
            string entItemId,
            string entDefId,
            int curLevel,
            double curBestSpecial,
            ValueProfileService vp,
            double overflowActionValue = 10.0,
            bool hasOfficeSpecialSynergy = false)
        {
            if (curLevel < 0 || curLevel >= 5) return -5.0;
            int round = Math.Max(1, view?.Round ?? 1);
            var ft = vp?.Profile?.FormulaTuning;
            double futSlope = ft?.EnterpriseFutureTriggerSlope ?? 0.34;
            double d2 = ft?.EnterpriseStep2Discount ?? 0.42;
            double d3 = ft?.EnterpriseStep3Discount ?? 0.26;
            int maxReachableSteps = round <= 4 ? 5 : (round == 5 ? 4 : (round == 6 ? 3 : (round == 7 ? 2 : 1)));
            double baseFutureTriggers = Math.Max(0.45, Math.Min(2.0, (9 - round) * futSlope));

            double raw = 0.0;
            bool lv1Empty = false;
            bool hasHighUpperPayoff = false;
            for (int lv = curLevel + 1; lv <= 5; lv++)
            {
                int dist = lv - curLevel;
                double v = EvaluateEnterpriseLevelDetails(
                    previewState, view, playerId, entItemId, entDefId, lv, vp,
                    out bool isSpec, out bool isRew, out bool isExtraActionSpecial, overflowActionValue);
                if (!isSpec && !isRew)
                {
                    if (lv == 1) lv1Empty = true;
                    continue;
                }
                if (lv >= 3 && v >= 12.0) hasHighUpperPayoff = true;

                double milestoneVal = 0.0;
                if (isRew)
                {
                    milestoneVal = Math.Min(52.0, v);
                }
                else if (isSpec)
                {
                    var entOvLv = vp?.Profile?.ResolveEnterpriseOverlay(entDefId);
                    double effV = (entOvLv != null && Math.Abs(entOvLv.SpecialPriorityMult - 1.0) > 1e-6)
                        ? v * Math.Max(0.25, entOvLv.SpecialPriorityMult)
                        : v;
                    double delayedTriggers = Math.Max(0.35, baseFutureTriggers - (dist - 1) * 0.25);
                    if (hasOfficeSpecialSynergy && isExtraActionSpecial)
                    {
                        delayedTriggers += 0.45;
                    }
                    double specialGain = Math.Max(0.0, effV - curBestSpecial);
                    milestoneVal = Math.Min(52.0, specialGain * delayedTriggers + effV * 0.18);
                }

                double stepWeight = dist == 1 ? 1.00
                    : dist == 2 ? d2
                    : dist == 3 ? d3
                    : dist == 4 ? d3 * 0.68
                    : d3 * 0.45;
                if (dist > maxReachableSteps)
                {
                    stepWeight *= 0.25;
                }
                raw += milestoneVal * stepWeight;
            }

            if (curLevel == 0 && lv1Empty && hasHighUpperPayoff && round <= 5)
            {
                raw += ft?.EnterpriseEmptyLv1LookaheadBoost ?? 4.50;
            }
            var entOvUpg = vp?.Profile?.ResolveEnterpriseOverlay(entDefId);
            if (entOvUpg != null && round <= 7)
            {
                raw = Math.Max(0.0, raw + entOvUpg.UpgradeFocusBias * (round <= 4 ? 1.0 : 0.65));
            }
            return raw;
        }

        public double EvaluateBestEnterpriseUpgradeProgressionDelta(
            GameState previewState,
            GameStateView view,
            int playerId,
            IReadOnlyList<EnterpriseSeatState> allStates,
            ValueProfileService vp,
            int upgradeCount,
            double overflowActionValue = 10.0,
            bool hasOfficeSpecialSynergy = false)
        {
            if (upgradeCount <= 0 || allStates == null || allStates.Count == 0) return 0.0;
            int clampedCount = Math.Min(2, upgradeCount);
            int round = Math.Max(1, view?.Round ?? 1);
            double baseRef = vp.EvaluateDelta(new AssetDelta { EnterpriseUpgradeCount = 1 }, round, isExchange: false).TotalValue;

            if (!allStates.Any(s => s.Level >= 0 && s.Level < 5))
                return -baseRef * clampedCount;

            double curBestSpecial = ComputeBestUnlockedEnterpriseSpecialValue(previewState, view, playerId, allStates, vp, overflowActionValue);
            double bestRawProg = 0.0;
            foreach (var st in allStates)
            {
                if (st.Level < 0 || st.Level >= 5) continue;
                double raw = EvaluateEnterpriseUpgradeRawProgressionValue(
                    previewState, view, playerId, st.ItemId, st.DefId, st.Level, curBestSpecial, vp,
                    overflowActionValue, hasOfficeSpecialSynergy);
                if (raw > bestRawProg) bestRawProg = raw;
            }

            var ft = vp?.Profile?.FormulaTuning;
            double neutralMult = ft?.EnterpriseProgressionNeutralMult ?? 1.15;
            double progScale = ft?.EnterpriseProgressionDeltaScale ?? 0.55;
            double neutralRef = baseRef * neutralMult;
            double perUpgradeDelta = Math.Min(18.0, (bestRawProg - neutralRef) * progScale);
            return perUpgradeDelta * clampedCount;
        }

        public bool TryEvaluateFacilityEntry(
            GameState previewState,
            GameStateView view,
            int playerId,
            int round,
            string facilityCardId,
            ValueProfileService vp,
            out CandidateEffectSummary entrySummary,
            out double entryValue,
            double overflowActionValue = 10.0,
            int? sourceSlotIndex = null,
            AssetDelta pendingCostDelta = null,
            int extraOccupiedBoardSlots = 0,
            string excludeFacilityItemId = "")
        {
            entrySummary = null;
            entryValue = 0.0;
            if (string.IsNullOrEmpty(facilityCardId) || effectRegistry == null || previewState == null)
                return false;

            FacilityCardDatabase.TryGet(previewState, facilityCardId, out var fDef);
            if (!sourceSlotIndex.HasValue &&
                fDef != null &&
                (string.Equals(fDef.EffectId, FacilityCardEffectIds.CopyAdjacentEntryEffect, StringComparison.Ordinal) ||
                 string.Equals(fDef.EffectId, FacilityCardEffectIds.GainGoldPerCoreAdjacentFacility, StringComparison.Ordinal)))
            {
                var occupiedSlots = new HashSet<int>();
                if (view?.Map?.Facilities != null)
                {
                    foreach (var f in view.Map.Facilities)
                    {
                        if (f != null && f.PlayerId == playerId && f.CityBoardSlotIndex >= 0)
                            occupiedSlots.Add(f.CityBoardSlotIndex);
                    }
                }

                CandidateEffectSummary bestSum = null;
                double bestVal = double.NegativeInfinity;
                bool anyValid = false;
                for (int slot = 0; slot < BuildFacilityService.CityBoardSlotCount; slot++)
                {
                    if (occupiedSlots.Contains(slot)) continue;
                    if (!EvaluateFacilityEntryAtSlot(
                            previewState, view, playerId, round, facilityCardId, fDef, vp,
                            overflowActionValue, slot, pendingCostDelta, extraOccupiedBoardSlots, excludeFacilityItemId,
                            out var slotSum, out double slotVal))
                    {
                        continue;
                    }
                    anyValid = true;
                    if (bestSum == null || slotVal > bestVal)
                    {
                        bestSum = slotSum;
                        bestVal = slotVal;
                    }
                }
                if (anyValid && bestSum != null)
                {
                    entrySummary = bestSum;
                    entryValue = bestVal;
                    return true;
                }
            }

            return EvaluateFacilityEntryAtSlot(
                previewState, view, playerId, round, facilityCardId, fDef, vp,
                overflowActionValue, sourceSlotIndex, pendingCostDelta, extraOccupiedBoardSlots, excludeFacilityItemId,
                out entrySummary, out entryValue);
        }

        private bool EvaluateFacilityEntryAtSlot(
            GameState previewState,
            GameStateView view,
            int playerId,
            int round,
            string facilityCardId,
            FacilityCardDefinition fDef,
            ValueProfileService vp,
            double overflowActionValue,
            int? sourceSlotIndex,
            AssetDelta pendingCostDelta,
            int extraOccupiedBoardSlots,
            string excludeFacilityItemId,
            out CandidateEffectSummary entrySummary,
            out double entryValue)
        {
            entrySummary = null;
            entryValue = 0.0;

            if (!effectRegistry.TryPreviewFacilityEntrySpecs(previewState, playerId, facilityCardId, out var specs, sourceSlotIndex))
                return false;

            if (specs == null || specs.Count == 0)
            {
                entrySummary = new CandidateEffectSummary
                {
                    SourceCategory = "facility.entry_effect",
                    SourceDefinitionId = facilityCardId,
                    CoverageLevel = ValuationCoverageLevel.Full
                };
            }
            else
            {
                string slotTag = sourceSlotIndex.HasValue
                    ? ":slot" + sourceSlotIndex.Value.ToString(CultureInfo.InvariantCulture)
                    : string.Empty;
                entrySummary = specAnalyzer.AnalyzeSpecs(
                    specs,
                    view,
                    playerId,
                    round,
                    vp,
                    isCleanupContext: false,
                    defaultAsCost: false,
                    cacheKey: "fac_entry:" + facilityCardId + slotTag,
                    sourceCategory: "facility.entry_effect",
                    sourceDefinitionId: facilityCardId,
                    effectRegistry: effectRegistry,
                    previewState: previewState,
                    overflowActionValue: overflowActionValue,
                    initialPendingCost: pendingCostDelta,
                    extraOccupiedBoardSlots: extraOccupiedBoardSlots,
                    excludeFacilityItemId: excludeFacilityItemId);
            }

            if (entrySummary != null && entrySummary.CoverageLevel != ValuationCoverageLevel.Uncovered)
            {
                // 城市化区域：预览时尚未落位，补充计入落在核心指挥塔十字相邻空槽时自身新增的 +4 金券
                if (fDef != null &&
                    string.Equals(fDef.EffectId, FacilityCardEffectIds.GainGoldPerCoreAdjacentFacility, StringComparison.Ordinal) &&
                    sourceSlotIndex.HasValue)
                {
                    int targetSlot = sourceSlotIndex.Value;
                    bool slotAlreadyOccupied = view?.Map?.Facilities?.Any(f =>
                        f != null && f.PlayerId == playerId && f.CityBoardSlotIndex == targetSlot) == true;
                    if (!slotAlreadyOccupied)
                    {
                        int width = BuildFacilityService.CityBoardSlotCountPerRow;
                        int targetRow = targetSlot / width;
                        int targetCol = targetSlot % width;
                        var towers = FacilityLayerQuery.ResolveTowerAdjacency(previewState, playerId);
                        int newlyAdjacentTowers = 0;
                        foreach (var tower in towers)
                        {
                            int tRow = tower.SlotIndex / width;
                            int tCol = tower.SlotIndex % width;
                            if (Math.Abs(tRow - targetRow) + Math.Abs(tCol - targetCol) == 1)
                            {
                                newlyAdjacentTowers++;
                            }
                        }
                        if (newlyAdjacentTowers > 0)
                        {
                            entrySummary.SelfDelta.GoldVoucher += 4 * newlyAdjacentTowers;
                        }
                    }
                }

                // 企业办事处 / 罗德岛办事处：按当前已解锁最优企业特效（含海德/雷神补动）动态替换静态兜底价
                if (entrySummary.SelfDelta.EnterpriseSpecialCount > 0 && view != null)
                {
                    var allStates = GetPlayerEnterpriseStates(view, playerId);
                    if (allStates != null && allStates.Count > 0)
                    {
                        double staticSpec = entrySummary.SelfDelta.EnterpriseSpecialCount * vp.GetEffectValue("enterprise.special", round);
                        double dynSpec = EvaluateBestAffordableEnterpriseSpecialValue(
                            previewState, view, playerId, allStates, vp, null, out bool hasAff,
                            topCount: entrySummary.SelfDelta.EnterpriseSpecialCount,
                            bonusLevelsBeforeSpecial: entrySummary.SelfDelta.EnterpriseUpgradeCount,
                            overflowActionValueOverride: overflowActionValue);
                        entrySummary.MechanismScoreBonus += (hasAff ? dynSpec : 0.0) - staticSpec;
                    }
                }

                // 护航调度中心（或复制护航）用 1 次建设打包完成 >= 2 次影响力放置/替换：计入 1 次节奏压缩补动
                if (entrySummary.ExtraActionCount == 0 &&
                    !entrySummary.ConsumesMainAction &&
                    (entrySummary.SelfDelta.PlaceInfluenceCount + entrySummary.SelfDelta.ReplaceInfluenceCount) >= 2)
                {
                    entrySummary.ExtraActionCount = 1;
                }
            }

            entryValue = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(entrySummary, vp, view, playerId, round, overflowActionValue);
            return entrySummary != null && entrySummary.CoverageLevel != ValuationCoverageLevel.Uncovered;
        }
    }
}
