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
            double overflowActionValue = 10.0,
            int switchDepartmentLevelOverride = -1)
        {
            summary = null;
            if (effectRegistry == null || previewState == null || string.IsNullOrEmpty(abilityId))
                return false;

            bool previewedSpecs = (abilityId.StartsWith("enterprise.department.", StringComparison.Ordinal) ||
                                   abilityId == "enterprise.rhine_lab.level_1.special")
                ? EffectSpecValuationAnalyzer.TryPreviewCachedDepartmentOrSwitchSpecs(effectRegistry, previewState, playerId, enterpriseItemId ?? string.Empty, abilityId, out var specs)
                : effectRegistry.TryPreviewEnterpriseAbilitySpecs(previewState, playerId, enterpriseItemId ?? string.Empty, abilityId, out specs);
            bool onlyIncompletePlaceholder = previewedSpecs && specs != null && specs.Count > 0 &&
                                             specs.All(sp => sp != null && string.Equals(sp.EffectTypeId, "effect.enterprise.incomplete", StringComparison.Ordinal));
            if (previewedSpecs && specs != null && specs.Count > 0 && !onlyIncompletePlaceholder)
            {
                string specCacheKey = $"ent_ability:{enterpriseItemId ?? string.Empty}:{abilityId}:r{round}:{(ignoreCurrentAffordability ? "ign" : "live")}:{(preserveDirectConditionNetValue ? "pcond" : "std")}";
                summary = specAnalyzer.AnalyzeSpecs(
                    specs,
                    view,
                    playerId,
                    round,
                    vp,
                    isCleanupContext: false,
                    defaultAsCost: false,
                    cacheKey: specCacheKey,
                    sourceCategory: "enterprise.ability",
                    sourceDefinitionId: abilityId,
                    effectRegistry: effectRegistry,
                    previewState: previewState,
                    ignoreCurrentAffordability: ignoreCurrentAffordability,
                    preserveDirectConditionNetValue: preserveDirectConditionNetValue,
                    overflowActionValue: overflowActionValue,
                    switchDepartmentLevelOverride: switchDepartmentLevelOverride);
                return summary != null;
            }

            if (effectRegistry.TryPreviewStructuredValuation(previewState, playerId, abilityId, out var pvNode, sourceItemId: enterpriseItemId ?? string.Empty) &&
                pvNode != null)
            {
                if (!ignoreCurrentAffordability && (onlyIncompletePlaceholder || (previewedSpecs && specs != null && specs.Count == 0)))
                {
                    // 脚本实际可执行但因当前牌面前置不满足（如弃牌区为空）显式返回空规格时，实战不回退静态前瞻估值
                    return false;
                }
                string pvCacheKey = $"ent_ability_pv:{enterpriseItemId ?? string.Empty}:{abilityId}:r{round}:{(ignoreCurrentAffordability ? "ign" : "live")}:{(preserveDirectConditionNetValue ? "pcond" : "std")}";
                summary = specAnalyzer.AnalyzePreviewNode(
                    pvNode,
                    view,
                    playerId,
                    round,
                    vp,
                    isCleanupContext: false,
                    cacheKey: pvCacheKey,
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
                out isSpecial, out isReward, out _, out _, out _, overflowActionValue);
        }

        internal double EvaluateEnterpriseLevelForCapability(
            GameState previewState,
            GameStateView view,
            int playerId,
            string entItemId,
            string entDefId,
            int level,
            ValueProfileService vp,
            int currentLevelOverride,
            out bool isSpecial,
            out bool isReward,
            out CandidateEffectSummary bestSummary,
            out IList<EffectSpec> rawSpecs,
            double overflowActionValue = 10.0)
        {
            return EvaluateEnterpriseLevelDetails(
                previewState, view, playerId, entItemId, entDefId, level, vp,
                out isSpecial, out isReward, out _, out bestSummary, out rawSpecs,
                overflowActionValue: overflowActionValue,
                currentLevelOverride: currentLevelOverride,
                forceIgnoreAffordability: true,
                includeSpecialLevelBonus: false);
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
            return EvaluateEnterpriseLevelDetails(
                previewState, view, playerId, entItemId, entDefId, level, vp,
                out isSpecial, out isReward, out isExtraActionSpecial, out _, out _,
                overflowActionValue: overflowActionValue);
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
            out CandidateEffectSummary resolvedSummary,
            out IList<EffectSpec> resolvedRawSpecs,
            double overflowActionValue = 10.0,
            int? currentLevelOverride = null,
            bool forceIgnoreAffordability = false,
            bool includeSpecialLevelBonus = true)
        {
            isSpecial = false;
            isReward = false;
            isExtraActionSpecial = false;
            resolvedSummary = null;
            resolvedRawSpecs = null;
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
            int curEntLevel = currentLevelOverride ?? GetPlayerEnterpriseLevel(view, playerId, entItemId);
            bool isLocked = curEntLevel < 0 || level > curEntLevel;
            bool ignoreAff = forceIgnoreAffordability || isLocked;
            int stepsAway = curEntLevel < 0 ? Math.Max(1, level) : Math.Max(0, level - curEntLevel);
            // 立即下一步升级（stepsAway == 1）本回合即可解锁；更远里程碑按 stepsAway - 1 推演解锁回合
            int unlockRound = isLocked ? Math.Min(8, round + Math.Max(0, stepsAway - 1)) : round;
            double EvaluateHorizonNet(string targetAbId, bool specialFlag, out CandidateEffectSummary bestSum, out IList<EffectSpec> rawSpecsOut)
            {
                bestSum = null;
                rawSpecsOut = null;
                if (string.IsNullOrEmpty(targetAbId)) return 0.0;
                if (effectRegistry != null && previewState != null)
                {
                    effectRegistry.TryPreviewEnterpriseAbilitySpecs(previewState, playerId, entItemId ?? string.Empty, targetAbId, out rawSpecsOut);
                }

                if (!ignoreAff)
                {
                    if (!TryPreviewEnterpriseAbilitySummary(previewState, view, playerId, round, entItemId, targetAbId, vp, out var liveSum,
                            ignoreCurrentAffordability: false, preserveDirectConditionNetValue: false, overflowActionValue: overflowActionValue) ||
                        liveSum == null || liveSum.CoverageLevel == ValuationCoverageLevel.Uncovered)
                        return 0.0;
                    bestSum = liveSum;
                    return Math.Max(0.0, EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(liveSum, vp, view, playerId, round, overflowActionValue));
                }

                if (!specialFlag || !isLocked)
                {
                    // 非循环一次性奖励或已解锁能力的纯能力特征提取：按目标轮次重算（保留直接条件净值，避免在 R1 高金价被提前裁空）
                    if (!TryPreviewEnterpriseAbilitySummary(previewState, view, playerId, unlockRound, entItemId, targetAbId, vp, out var futSum,
                            ignoreCurrentAffordability: true, preserveDirectConditionNetValue: true, overflowActionValue: overflowActionValue) ||
                        futSum == null || futSum.CoverageLevel == ValuationCoverageLevel.Uncovered)
                        return 0.0;
                    bestSum = futSum;
                    return Math.Max(0.0, EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(futSum, vp, view, playerId, unlockRound, overflowActionValue));
                }

                // 可重复触发的锁定企业特效：在解锁窗口 [unlockRound..8] 内按锚点轮次重算条件分支与回合机制分（不复用当轮裁空或固化的摘要）
                double best = 0.0;
                var anchorRounds = new List<int>(3) { unlockRound };
                int midR = Math.Min(8, Math.Max(unlockRound + 2, 6));
                if (midR > unlockRound) anchorRounds.Add(midR);
                if (8 > anchorRounds[anchorRounds.Count - 1]) anchorRounds.Add(8);

                for (int ai = 0; ai < anchorRounds.Count; ai++)
                {
                    int r = anchorRounds[ai];
                    if (!TryPreviewEnterpriseAbilitySummary(previewState, view, playerId, r, entItemId, targetAbId, vp, out var rSum,
                            ignoreCurrentAffordability: true, preserveDirectConditionNetValue: true, overflowActionValue: overflowActionValue) ||
                        rSum == null || rSum.CoverageLevel == ValuationCoverageLevel.Uncovered)
                        continue;
                    double val = Math.Max(0.0, EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(rSum, vp, view, playerId, r, overflowActionValue));
                    double ancDisc = vp?.Profile?.FormulaTuning?.EnterpriseSpecialAnchorRoundDiscount ?? 0.03;
                    double discounted = val * (1.0 - ancDisc * (r - unlockRound));
                    if (discounted > best || bestSum == null)
                    {
                        if (discounted > best) best = discounted;
                        if (bestSum == null || discounted >= best) bestSum = rSum;
                    }
                }
                return best;
            }

            string abId = ResolveEnterpriseLevelAbilityId(view, entItemId, entDef, level);
            bool isDeptRewardLevel = lvDef != null &&
                                     string.Equals(lvDef.Kind, "department_reward", StringComparison.OrdinalIgnoreCase) &&
                                     entDef != null &&
                                     effectRegistry?.EnterpriseDefinitions != null;

            double EvaluateMultiDepartmentBlend(out CandidateEffectSummary bestDeptSum, out IList<EffectSpec> bestDeptSpecs)
            {
                bestDeptSum = null;
                bestDeptSpecs = null;
                var depts = effectRegistry?.EnterpriseDefinitions?.GetDepartmentsForEnterprise(entDef.RuntimeId);
                if (depts == null || depts.Count == 0) return 0.0;

                double sumDept = 0.0;
                double maxDept = -1.0;
                int validDept = 0;

                for (int i = 0; i < depts.Count; i++)
                {
                    var rew = depts[i]?.Rewards?.FirstOrDefault(r => r != null && r.Level == level);
                    if (rew == null || string.IsNullOrEmpty(rew.AbilityId)) continue;
                    double dv = EvaluateHorizonNet(rew.AbilityId, false, out var deptSum, out var deptRawSpecs);
                    if (deptSum != null && deptSum.CoverageLevel != ValuationCoverageLevel.Uncovered)
                    {
                        sumDept += dv;
                        if (dv > maxDept)
                        {
                            maxDept = dv;
                            bestDeptSum = deptSum;
                            bestDeptSpecs = deptRawSpecs;
                        }
                        validDept++;
                    }
                }
                if (validDept <= 0) return 0.0;
                double maxW = Math.Max(0.0, Math.Min(1.0, vp?.Profile?.FormulaTuning?.EnterpriseDepartmentMaxBlendWeight ?? 0.35));
                return (sumDept / validDept) * (1.0 - maxW) + Math.Max(0.0, maxDept) * maxW;
            }

            if (!string.IsNullOrEmpty(abId))
            {
                double raw = EvaluateHorizonNet(abId, isSpecial, out var abilitySum, out var abRawSpecs);
                if (raw > 0.0) specVal = raw;
                resolvedSummary = abilitySum;
                resolvedRawSpecs = abRawSpecs;
                isExtraActionSpecial = isSpecial && abilitySum != null &&
                                       (abilitySum.ExtraActionCount > 0 ||
                                        abilitySum.SelfDelta.BuildFacilityCount > 0 ||
                                        abilitySum.UnboundCityMoveCount > 0 ||
                                        abilitySum.UnboundExploreCount > 0);
            }
            else if (isDeptRewardLevel)
            {
                // 选企阶段或尚未绑定当前科室板时，按全部可选科室板在该级的期望收益估值（仅暴露单最优科室规格，避免 T1 同时叠加三科室全部定位加分导致过度抢选）
                specVal = EvaluateMultiDepartmentBlend(out resolvedSummary, out resolvedRawSpecs);
            }

            if (includeSpecialLevelBonus && isSpecial && specVal > 0.0)
            {
                return specVal + level * (vp?.Profile?.FormulaTuning?.EnterpriseSpecialLevelBonus ?? 0.40);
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
                            overflowActionValue: overflowVal,
                            switchDepartmentLevelOverride: maxReachableLv);

                        var self = view.Players?.FirstOrDefault(p => p != null && p.PlayerId == playerId);
                        affordable = sum.MechanismScoreBonus > -30.0 &&
                                     EffectSpecValuationAnalyzer.CanAffordDelta(self?.Resources, sum.SelfDelta) &&
                                     (sum.SelfDelta.Score >= 0 || (self?.Score ?? 0) >= -sum.SelfDelta.Score);
                        if (!affordable) continue;

                        if (sum.CoverageLevel != ValuationCoverageLevel.Uncovered)
                        {
                            specVal = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(sum, vp, view, playerId, round, overflowVal);
                            if (sum.SelfDelta.EnterpriseUpgradeCount > 0 && !string.IsNullOrEmpty(sum.TargetEnterpriseUpgradeId))
                            {
                                var fullStates = GetPlayerEnterpriseStates(view, playerId);
                                bool hasOfficeSyn = (tracker?.SupplyEnterpriseSpecialFacilityCount ?? 0) > 0;
                                double estBudget = strategicContext?.EnterpriseFocus?.EstimatedRemainingUpgrades ?? -1.0;
                                specVal += EvaluateTargetedEnterpriseUpgradeProgressionDelta(
                                    previewState, view, playerId, fullStates, vp,
                                    sum.TargetEnterpriseUpgradeId, sum.SelfDelta.EnterpriseUpgradeCount,
                                    overflowVal, hasOfficeSyn, estimatedRemainingUpgrades: estBudget);
                            }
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
                                specVal += Math.Max(0.0, overflowVal * (vp?.Profile?.FormulaTuning?.EnterpriseOfficeSpecialOverflowRatio ?? 0.65));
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
            double futCap = ft?.EnterpriseFutureTriggersCap ?? 2.00;
            double hiPayThr = ft?.EnterpriseHighUpperPayoffThreshold ?? 12.00;
            double msCapRaw = (ft?.EnterpriseMilestoneValueCap ?? 56.00) * (52.0 / 56.0);
            double delStepDec = ft?.EnterpriseDelayedTriggerStepDecay ?? 0.25;
            double offExtraTrig = ft?.EnterpriseOfficeExtraTriggerBonus ?? 0.45;
            double specCompRatio = ft?.EnterpriseSpecialComplementRatio ?? 0.36;
            double s4Rel = ft?.EnterpriseStep4RelativeRatio ?? 0.68;
            double s5Rel = ft?.EnterpriseStep5RelativeRatio ?? 0.45;
            double unreachDisc = ft?.EnterpriseUnreachableStepDiscount ?? 0.25;
            double focLateDec = ft?.EnterpriseUpgradeFocusLateDecay ?? 0.65;
            int maxReachableSteps = round <= 4 ? 5 : (round == 5 ? 4 : (round == 6 ? 3 : (round == 7 ? 2 : 1)));
            double baseFutureTriggers = Math.Max(0.45, Math.Min(futCap, (9 - round) * futSlope));

            double raw = 0.0;
            bool nextLvEmpty = false;
            bool hasHighUpperPayoff = false;
            for (int lv = curLevel + 1; lv <= 5; lv++)
            {
                int dist = lv - curLevel;
                double v = EvaluateEnterpriseLevelDetails(
                    previewState, view, playerId, entItemId, entDefId, lv, vp,
                    out bool isSpec, out bool isRew, out bool isExtraActionSpecial, overflowActionValue);
                if (!isSpec && !isRew)
                {
                    if (dist == 1) nextLvEmpty = true;
                    continue;
                }
                if (lv >= 3 && v >= hiPayThr) hasHighUpperPayoff = true;

                double milestoneVal = 0.0;
                if (isRew)
                {
                    milestoneVal = Math.Min(msCapRaw, v);
                }
                else if (isSpec)
                {
                    var entOvLv = vp?.Profile?.ResolveEnterpriseOverlay(entDefId);
                    double effV = (entOvLv != null && Math.Abs(entOvLv.SpecialPriorityMult - 1.0) > 1e-6)
                        ? v * Math.Max(0.25, entOvLv.SpecialPriorityMult)
                        : v;
                    double delayedTriggers = Math.Max(0.35, baseFutureTriggers - (dist - 1) * delStepDec);
                    if (hasOfficeSpecialSynergy && isExtraActionSpecial)
                    {
                        delayedTriggers += offExtraTrig;
                    }
                    double specialGain = Math.Max(0.0, effV - curBestSpecial);
                    // 不同企业的特效具备不同局面出口与互补价值，即使低于当前最高单项特效，仍保留互补系数避免二三线企业升级熄火
                    milestoneVal = Math.Min(msCapRaw, specialGain * delayedTriggers + effV * specCompRatio);
                }

                double stepWeight = dist == 1 ? 1.00
                    : dist == 2 ? d2
                    : dist == 3 ? d3
                    : dist == 4 ? d3 * s4Rel
                    : d3 * s5Rel;
                if (dist > maxReachableSteps)
                {
                    stepWeight *= unreachDisc;
                }
                raw += milestoneVal * stepWeight;
            }

            if (nextLvEmpty && hasHighUpperPayoff && round <= 5)
            {
                raw += ft?.EnterpriseEmptyLv1LookaheadBoost ?? 4.50;
            }
            var entOvUpg = vp?.Profile?.ResolveEnterpriseOverlay(entDefId);
            if (entOvUpg != null && round <= 7)
            {
                raw = Math.Max(0.0, raw + entOvUpg.UpgradeFocusBias * (round <= 4 ? 1.0 : focLateDec));
            }
            return raw;
        }

        public sealed class EnterpriseTrackPlan
        {
            public readonly int Round;
            public readonly int TotalRemainingCapacity;
            public readonly List<EnterpriseTrackEntry> Entries = new List<EnterpriseTrackEntry>();
            public readonly double[] MaxTotalByBudget;

            public EnterpriseTrackPlan(int round, int totalCap, double[] dp)
            {
                Round = round;
                TotalRemainingCapacity = totalCap;
                MaxTotalByBudget = dp;
            }

            public double SolveMaxTotal(double budget)
            {
                if (TotalRemainingCapacity <= 0 || MaxTotalByBudget == null || MaxTotalByBudget.Length == 0)
                    return 0.0;
                double clamped = Math.Max(0.0, Math.Min(TotalRemainingCapacity, budget));
                int lo = (int)Math.Floor(clamped);
                int hi = Math.Min(TotalRemainingCapacity, (int)Math.Ceiling(clamped));
                if (lo == hi) return MaxTotalByBudget[lo];
                double frac = clamped - lo;
                return MaxTotalByBudget[lo] + frac * (MaxTotalByBudget[hi] - MaxTotalByBudget[lo]);
            }
        }

        public sealed class EnterpriseTrackEntry
        {
            public string ItemId = string.Empty;
            public string DefId = string.Empty;
            public int CurrentLevel;
            public int RemainingCapacity;
            /// <summary>索引 1..RemainingCapacity 表示从 CurrentLevel 连续升 k 步的累计净价值，PrefixGain[0] = 0。</summary>
            public double[] PrefixGain = Array.Empty<double>();
            public double[] StepValue = Array.Empty<double>();
            public bool[] StepIsSpecial = Array.Empty<bool>();
            public bool[] StepIsReward = Array.Empty<bool>();
            public bool[] StepIsEmpty = Array.Empty<bool>();
            public bool HasHighUpperPayoff;
        }

        public static double EstimateFallbackUpgradeBudgetByRound(int round)
        {
            int r = Math.Max(1, Math.Min(8, round));
            if (r <= 2) return 9.0;
            if (r == 3) return 7.5;
            if (r == 4) return 6.0;
            if (r == 5) return 4.5;
            if (r == 6) return 3.0;
            if (r == 7) return 1.8;
            return 1.0;
        }

        public EnterpriseTrackPlan BuildUpgradeTrackPlan(
            GameState previewState,
            GameStateView view,
            int playerId,
            IReadOnlyList<EnterpriseSeatState> allStates,
            ValueProfileService vp,
            double overflowActionValue = 10.0,
            bool hasOfficeSpecialSynergy = false)
        {
            int round = Math.Max(1, view?.Round ?? 1);
            if (allStates == null || allStates.Count == 0)
                return new EnterpriseTrackPlan(round, 0, new[] { 0.0 });

            var ft = vp?.Profile?.FormulaTuning;
            double futSlope = ft?.EnterpriseFutureTriggerSlope ?? 0.34;
            double d2 = ft?.EnterpriseStep2Discount ?? 0.42;
            double d3 = ft?.EnterpriseStep3Discount ?? 0.26;
            double progScale = ft?.EnterpriseProgressionDeltaScale ?? 0.70;
            double specialMod = Math.Max(0.15, Math.Min(2.30, progScale / 0.70));
            double futCap = ft?.EnterpriseFutureTriggersCap ?? 2.00;
            double hiPayThr = ft?.EnterpriseHighUpperPayoffThreshold ?? 12.00;
            double msCap = ft?.EnterpriseMilestoneValueCap ?? 56.00;
            double delStepDec = ft?.EnterpriseDelayedTriggerStepDecay ?? 0.25;
            double offExtraTrig = ft?.EnterpriseOfficeExtraTriggerBonus ?? 0.45;
            double specCompRatio = ft?.EnterpriseSpecialComplementRatio ?? 0.36;
            double focLateDec = ft?.EnterpriseUpgradeFocusLateDecay ?? 0.65;
            double satDecay = ft?.EnterpriseSameTrackSpecialSatDecay ?? 0.78;
            double dpS2Base = ft?.EnterpriseDpStep2Base ?? 0.78;
            double dpS3Base = ft?.EnterpriseDpStep3Base ?? 0.72;
            double dpS4Base = ft?.EnterpriseDpStep4PlusBase ?? 0.68;
            double baseFutureTriggers = Math.Max(0.40, Math.Min(futCap, (9 - round) * futSlope));
            double curBestSpecial = ComputeBestUnlockedEnterpriseSpecialValue(previewState, view, playerId, allStates, vp, overflowActionValue);

            var entries = new List<EnterpriseTrackEntry>(allStates.Count);
            int totalCap = 0;

            for (int i = 0; i < allStates.Count; i++)
            {
                var st = allStates[i];
                int cap = st.Level >= 0 && st.Level < 5 ? (5 - st.Level) : 0;
                var entry = new EnterpriseTrackEntry
                {
                    ItemId = st.ItemId ?? string.Empty,
                    DefId = st.DefId ?? string.Empty,
                    CurrentLevel = st.Level,
                    RemainingCapacity = cap,
                    PrefixGain = new double[cap + 1],
                    StepValue = new double[cap + 1],
                    StepIsSpecial = new bool[cap + 1],
                    StepIsReward = new bool[cap + 1],
                    StepIsEmpty = new bool[cap + 1]
                };

                if (cap > 0)
                {
                    var entOv = vp?.Profile?.ResolveEnterpriseOverlay(st.DefId);
                    double biasTotal = (entOv != null && round <= 7)
                        ? entOv.UpgradeFocusBias * (round <= 4 ? 1.0 : focLateDec)
                        : 0.0;
                    double running = 0.0;
                    double trackBestSpecial = curBestSpecial;
                    int specialsUnlockedOnTrack = 0;
                    for (int s = 1; s <= cap; s++)
                    {
                        int lv = st.Level + s;
                        double v = EvaluateEnterpriseLevelDetails(
                            previewState, view, playerId, st.ItemId, st.DefId, lv, vp,
                            out bool isSpec, out bool isRew, out bool isExtraActionSpecial, overflowActionValue);
                        entry.StepIsSpecial[s] = isSpec;
                        entry.StepIsReward[s] = isRew;
                        entry.StepIsEmpty[s] = !isSpec && !isRew;
                        if (lv >= 3 && v >= hiPayThr) entry.HasHighUpperPayoff = true;

                        double stepVal = 0.0;
                        if (isRew)
                        {
                            // 一次性奖励（含立即加分）：全额计入矩阵，不额外打折
                            stepVal = Math.Min(msCap, Math.Max(0.0, v));
                        }
                        else if (isSpec)
                        {
                            double effV = (entOv != null && Math.Abs(entOv.SpecialPriorityMult - 1.0) > 1e-6)
                                ? v * Math.Max(0.25, entOv.SpecialPriorityMult)
                                : v;
                            double delayedTriggers = Math.Max(0.30, baseFutureTriggers - (s - 1) * delStepDec);
                            if (hasOfficeSpecialSynergy && isExtraActionSpecial)
                            {
                                delayedTriggers += offExtraTrig;
                            }
                            // 同轨多级新特效共享有限企业特效触发机会，第 2 个及以上按饱和衰减并更新同轨基准特效，避免重复计价
                            double sharedTriggerSat = specialsUnlockedOnTrack == 0 ? 1.0 : Math.Pow(satDecay, specialsUnlockedOnTrack);
                            double specialGain = Math.Max(0.0, effV - trackBestSpecial);
                            stepVal = Math.Min(msCap, (specialGain * delayedTriggers * sharedTriggerSat + effV * specCompRatio * sharedTriggerSat) * specialMod);
                            if (effV > trackBestSpecial) trackBestSpecial = effV;
                            specialsUnlockedOnTrack++;
                        }

                        // 将单企业偏好温和分配到各非空里程碑，避免压垮高直分格
                        if (Math.Abs(biasTotal) > 1e-6 && !entry.StepIsEmpty[s])
                        {
                            stepVal = Math.Max(0.0, stepVal + (biasTotal / cap));
                        }

                        // s == 1（当前一步，含所有差 1 步立即直分）严格保持 1.0 不打折；
                        // s >= 2 的多步远期里程碑由 Step2/Step3/Step4/Step5 可训参数做时间/可达性折现
                        double r4 = ft?.EnterpriseStep4RelativeRatio ?? 0.68;
                        double r5 = ft?.EnterpriseStep5RelativeRatio ?? 0.52;
                        double stepDiscount = s == 1 ? 1.0
                            : s == 2 ? (dpS2Base + (1.0 - dpS2Base) * d2)
                            : s == 3 ? (dpS3Base + (1.0 - dpS3Base) * d3)
                            : s == 4 ? (dpS4Base + (1.0 - dpS4Base) * d3 * r4)
                            : (dpS4Base + (1.0 - dpS4Base) * d3 * r5);
                        stepVal *= Math.Max(0.45, Math.Min(1.05, stepDiscount));

                        entry.StepValue[s] = stepVal;
                        running += stepVal;
                        entry.PrefixGain[s] = running;
                    }
                    totalCap += cap;
                }

                entries.Add(entry);
            }

            // 4×5 多重选择背包 DP：dp[b] = 将至多 b 次升级分配给全部企业可获得的最大累计价值
            var dp = new double[totalCap + 1];
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (entry.RemainingCapacity <= 0) continue;
                var nextDp = (double[])dp.Clone();
                for (int b = 0; b <= totalCap; b++)
                {
                    double baseVal = dp[b];
                    int maxK = Math.Min(entry.RemainingCapacity, totalCap - b);
                    for (int k = 1; k <= maxK; k++)
                    {
                        double cand = baseVal + entry.PrefixGain[k];
                        if (cand > nextDp[b + k]) nextDp[b + k] = cand;
                    }
                }
                dp = nextDp;
            }
            for (int b = 1; b <= totalCap; b++)
            {
                if (dp[b] < dp[b - 1]) dp[b] = dp[b - 1];
            }

            var plan = new EnterpriseTrackPlan(round, totalCap, dp);
            plan.Entries.AddRange(entries);
            return plan;
        }

        public double EvaluateUpgradeTargetScoreWithPlan(
            EnterpriseTrackPlan plan,
            string enterpriseItemId,
            double remainingBudgetIncludingThisStep,
            ValueProfileService vp,
            int forcedStepsThisChoice = 1)
        {
            if (plan == null || plan.Entries.Count == 0 || string.IsNullOrEmpty(enterpriseItemId))
                return -5.0;

            int targetIdx = -1;
            for (int i = 0; i < plan.Entries.Count; i++)
            {
                if (string.Equals(plan.Entries[i].ItemId, enterpriseItemId, StringComparison.Ordinal))
                {
                    targetIdx = i;
                    break;
                }
            }
            if (targetIdx < 0) return -5.0;
            var target = plan.Entries[targetIdx];
            if (target.RemainingCapacity <= 0) return -5.0;

            int requestedSteps = Math.Max(1, forcedStepsThisChoice);
            int actualMinSteps = Math.Min(target.RemainingCapacity, requestedSteps);
            int wastedSteps = requestedSteps - actualMinSteps;
            double effBudget = Math.Max(requestedSteps, Math.Min(plan.TotalRemainingCapacity + wastedSteps, remainingBudgetIncludingThisStep));
            int hiB = Math.Min(plan.TotalRemainingCapacity + wastedSteps, (int)Math.Ceiling(effBudget));
            int loB = Math.Max(requestedSteps, (int)Math.Floor(effBudget));

            // 计算排除 target 后的其他企业背包 DP
            var otherDp = new double[hiB + 1];
            for (int i = 0; i < plan.Entries.Count; i++)
            {
                if (i == targetIdx) continue;
                var e = plan.Entries[i];
                if (e.RemainingCapacity <= 0) continue;
                var nextDp = (double[])otherDp.Clone();
                for (int b = 0; b <= hiB; b++)
                {
                    double baseVal = otherDp[b];
                    int maxK = Math.Min(e.RemainingCapacity, hiB - b);
                    for (int k = 1; k <= maxK; k++)
                    {
                        double cand = baseVal + e.PrefixGain[k];
                        if (cand > nextDp[b + k]) nextDp[b + k] = cand;
                    }
                }
                otherDp = nextDp;
            }
            for (int b = 1; b <= hiB; b++)
            {
                if (otherDp[b] < otherDp[b - 1]) otherDp[b] = otherDp[b - 1];
            }

            double BestTotalForcingTarget(int budgetInt)
            {
                double best = double.NegativeInfinity;
                int usableBudget = Math.Max(actualMinSteps, budgetInt - wastedSteps);
                int maxK = Math.Min(target.RemainingCapacity, usableBudget);
                for (int k = actualMinSteps; k <= maxK; k++)
                {
                    int remForOthers = Math.Max(0, usableBudget - k);
                    double v = target.PrefixGain[k] + otherDp[Math.Min(hiB, remForOthers)];
                    if (v > best) best = v;
                }
                return double.IsNegativeInfinity(best) ? 0.0 : best;
            }

            double totalLo = BestTotalForcingTarget(loB);
            double totalHi = loB == hiB ? totalLo : BestTotalForcingTarget(hiB);
            double totalIfPick = totalLo + (effBudget - loB) * (totalHi - totalLo);

            // 以“不选这一步的剩余预算最佳总值”为基准，得到本步投给 target 的相对规划价值
            double baselineBefore = plan.SolveMaxTotal(Math.Max(0.0, effBudget - requestedSteps));
            double score = totalIfPick - baselineBefore;

            // 执行顺序偏置（仅在两家企业都能放进预算、totalIfPick 接近时发挥作用）：
            // 前期优先解锁可重复触发的高级特效（以及通向高阶特效的空级过桥），不急于提前兑现纯立即分；
            // 尾盘（R7-R8）或预算吃紧（effBudget <= 2）时衰减至 0，严格由 DP 总收益保证优先吃满立即直分！
            int round = plan.Round;
            if (round <= 6 && effBudget > 2.0)
            {
                double earlyFactor = Math.Max(0.0, (7.0 - round) / 6.0);
                double slackFactor = Math.Min(1.0, (effBudget - 2.0) / 2.5);
                var ftOrd = vp?.Profile?.FormulaTuning;
                double earlyOrdWeight = Math.Max(0.0, ftOrd?.EnterpriseEarlySpecialOrderWeight ?? 0.14);
                double ordCap1 = ftOrd?.EnterpriseEarlyOrderStep1Cap ?? 8.00;
                double lv1OrdScale = ftOrd?.EnterpriseEmptyLv1OrderScale ?? 0.55;
                if (target.StepIsSpecial[1] && target.StepValue[1] > 0.0)
                {
                    score += Math.Min(ordCap1, target.StepValue[1] * earlyOrdWeight) * earlyFactor * slackFactor;
                }
                else if (target.StepIsEmpty[1] && target.HasHighUpperPayoff && effBudget >= 2.0)
                {
                    double lookBoost = ftOrd?.EnterpriseEmptyLv1LookaheadBoost ?? 4.50;
                    score += lookBoost * lv1OrdScale * earlyFactor * slackFactor;
                }
                else if (target.RemainingCapacity >= 2 && target.StepIsSpecial[2] && !target.StepIsReward[1] && effBudget >= 2.0)
                {
                    double ordCap2 = ftOrd?.EnterpriseEarlyOrderStep2Cap ?? 5.00;
                    double ordR2 = ftOrd?.EnterpriseEarlyOrderStep2Ratio ?? 0.57;
                    score += Math.Min(ordCap2, target.StepValue[2] * (earlyOrdWeight * ordR2)) * earlyFactor * slackFactor;
                }
            }

            return score;
        }

        public double EvaluateBestEnterpriseUpgradeProgressionDelta(
            GameState previewState,
            GameStateView view,
            int playerId,
            IReadOnlyList<EnterpriseSeatState> allStates,
            ValueProfileService vp,
            int upgradeCount,
            double overflowActionValue = 10.0,
            bool hasOfficeSpecialSynergy = false,
            double estimatedRemainingUpgrades = -1.0,
            bool isExtraAcquisition = false,
            EnterpriseTrackPlan precomputedPlan = null,
            bool isImmediateExecution = true)
        {
            if (upgradeCount <= 0 || allStates == null || allStates.Count == 0) return 0.0;
            int round = Math.Max(1, view?.Round ?? 1);
            double baseRef = vp.EvaluateDelta(new AssetDelta { EnterpriseUpgradeCount = 1 }, round, isExchange: false).TotalValue;

            if (!allStates.Any(s => s.Level >= 0 && s.Level < 5))
                return -baseRef * upgradeCount;

            var plan = precomputedPlan ?? BuildUpgradeTrackPlan(
                previewState, view, playerId, allStates, vp, overflowActionValue, hasOfficeSpecialSynergy);
            if (plan.TotalRemainingCapacity <= 0)
                return -baseRef * upgradeCount;

            int effectiveSteps = Math.Min(upgradeCount, plan.TotalRemainingCapacity);
            int overflowSteps = Math.Max(0, upgradeCount - effectiveSteps);

            double effBudget = estimatedRemainingUpgrades >= 0.0
                ? estimatedRemainingUpgrades
                : EstimateFallbackUpgradeBudgetByRound(round);

            var ft = vp?.Profile?.FormulaTuning;
            double dpGain;
            if (isExtraAcquisition)
            {
                // 干员特派/城市样式特殊行动等获取额外升级能力：预算从 B 推高到 B + k 的真实边际增益（受可训倍率调节）；
                // 若为当轮立即执行的主动额外升级（如大型企业园连升 2 级），额外计入提前解锁高阶特效/里程碑的前置节奏加速值（上限不超过当前最优 k 步直值）。
                double dispScale = Math.Max(0.20, ft?.EnterpriseExtraDispatchScale ?? 1.00);
                double extraBudgetGain = (plan.SolveMaxTotal(effBudget + effectiveSteps) - plan.SolveMaxTotal(effBudget)) * dispScale;
                if (isImmediateExecution)
                {
                    double frontStepsVal = plan.SolveMaxTotal(effectiveSteps);
                    double accelWeight = Math.Max(0.0, ft?.EnterpriseImmediateAccelTempoWeight ?? 0.38);
                    double earlyTempoFactor = Math.Max(0.0, Math.Min(1.0, (9.0 - round) / 8.0));
                    double immediateAccelGain = frontStepsVal * accelWeight * earlyTempoFactor;
                    dpGain = Math.Max(extraBudgetGain, Math.Min(frontStepsVal, extraBudgetGain + immediateAccelGain));
                }
                else
                {
                    dpGain = extraBudgetGain;
                }
            }
            else
            {
                // 当前确定执行的升级操作至少能兑现 effectiveSteps；未来已有来源的退回/保留价值仅按当前实际预算 B 结算机会成本
                double bHigh = isImmediateExecution
                    ? Math.Min(plan.TotalRemainingCapacity, Math.Max(effectiveSteps, effBudget))
                    : Math.Min(plan.TotalRemainingCapacity, Math.Max(0.0, effBudget));
                double bLow = Math.Max(0.0, bHigh - effectiveSteps);
                dpGain = plan.SolveMaxTotal(bHigh) - plan.SolveMaxTotal(bLow);
            }

            double neutralMult = ft?.EnterpriseProgressionNeutralMult ?? 0.95;
            double neutralRef = baseRef * neutralMult;
            double progCapStep = ft?.EnterpriseProgressionDeltaStepCap ?? 46.00;
            // 先对有效升级部分做幅值限幅，再独立冲销超出剩余容量的溢出升级底价，杜绝高倍/高收益限幅吞掉溢出冲销
            double effectiveDelta = Math.Max(
                -baseRef * effectiveSteps,
                Math.Min(progCapStep * effectiveSteps, dpGain - neutralRef * effectiveSteps));
            return effectiveDelta - baseRef * overflowSteps;
        }

        public double EvaluateTargetedEnterpriseUpgradeProgressionDelta(
            GameState previewState,
            GameStateView view,
            int playerId,
            IReadOnlyList<EnterpriseSeatState> allStates,
            ValueProfileService vp,
            string targetEnterpriseId,
            int upgradeCount,
            double overflowActionValue = 10.0,
            bool hasOfficeSpecialSynergy = false,
            double estimatedRemainingUpgrades = -1.0,
            EnterpriseTrackPlan precomputedPlan = null)
        {
            if (upgradeCount <= 0 || allStates == null || allStates.Count == 0 || string.IsNullOrEmpty(targetEnterpriseId))
                return 0.0;
            int round = Math.Max(1, view?.Round ?? 1);
            double baseRef = vp.EvaluateDelta(new AssetDelta { EnterpriseUpgradeCount = 1 }, round, isExchange: false).TotalValue;

            int matchedIdx = -1;
            for (int i = 0; i < allStates.Count; i++)
            {
                if (string.Equals(allStates[i].ItemId, targetEnterpriseId, StringComparison.Ordinal) ||
                    string.Equals(allStates[i].DefId, targetEnterpriseId, StringComparison.Ordinal))
                {
                    matchedIdx = i;
                    break;
                }
            }
            if (matchedIdx < 0 || allStates[matchedIdx].Level >= 5 || allStates[matchedIdx].Level < 0)
                return -baseRef * upgradeCount;

            var matched = allStates[matchedIdx];
            int remCap = Math.Max(0, 5 - matched.Level);
            int effectiveSteps = Math.Min(upgradeCount, remCap);
            int overflowSteps = Math.Max(0, upgradeCount - effectiveSteps);
            if (effectiveSteps <= 0)
                return -baseRef * upgradeCount;

            var plan = precomputedPlan ?? BuildUpgradeTrackPlan(
                previewState, view, playerId, allStates, vp, overflowActionValue, hasOfficeSpecialSynergy);
            double effBudget = estimatedRemainingUpgrades >= 0.0
                ? estimatedRemainingUpgrades
                : EstimateFallbackUpgradeBudgetByRound(round);
            double budgetIncludingThis = Math.Max(effectiveSteps, effBudget);
            double targetGain = EvaluateUpgradeTargetScoreWithPlan(plan, matched.ItemId, budgetIncludingThis, vp, effectiveSteps);

            var ft = vp?.Profile?.FormulaTuning;
            double neutralMult = ft?.EnterpriseProgressionNeutralMult ?? 0.95;
            double neutralRef = baseRef * neutralMult;
            double progCapStep = ft?.EnterpriseProgressionDeltaStepCap ?? 46.00;
            double effectiveDelta = Math.Max(
                -baseRef * effectiveSteps,
                Math.Min(progCapStep * effectiveSteps, targetGain - neutralRef * effectiveSteps));
            return effectiveDelta - baseRef * overflowSteps;
        }

        /// <summary>
        /// 统一企业升级进度增量入口：完整支持多目标定向升级（如先升企业A 1级、再升企业B 1级）+ 自由升级混合、
        /// 额外升级获取与即时加速统一口径，杜绝不同候选构建入口之间估值分裂或多目标被压成单轨连升。
        /// </summary>
        public double EvaluateEnterpriseUpgradeSummaryDelta(
            GameState previewState,
            GameStateView view,
            int playerId,
            IReadOnlyList<EnterpriseSeatState> allStates,
            ValueProfileService vp,
            int totalUpgradeCount,
            IReadOnlyDictionary<string, int> targetedSteps,
            string fallbackTargetId,
            double overflowActionValue = 10.0,
            bool hasOfficeSpecialSynergy = false,
            double estimatedRemainingUpgrades = -1.0,
            bool isExtraAcquisition = false,
            bool isImmediateExecution = true,
            EnterpriseTrackPlan precomputedPlan = null)
        {
            if (totalUpgradeCount <= 0 || allStates == null || allStates.Count == 0 || vp == null)
                return 0.0;

            bool hasDictTargets = targetedSteps != null && targetedSteps.Count > 0;
            if (!hasDictTargets)
            {
                if (!string.IsNullOrEmpty(fallbackTargetId))
                {
                    return EvaluateTargetedEnterpriseUpgradeProgressionDelta(
                        previewState, view, playerId, allStates, vp, fallbackTargetId, totalUpgradeCount,
                        overflowActionValue, hasOfficeSpecialSynergy, estimatedRemainingUpgrades, precomputedPlan);
                }
                return EvaluateBestEnterpriseUpgradeProgressionDelta(
                    previewState, view, playerId, allStates, vp, totalUpgradeCount,
                    overflowActionValue, hasOfficeSpecialSynergy, estimatedRemainingUpgrades,
                    isExtraAcquisition, precomputedPlan, isImmediateExecution);
            }

            // 单一固定目标且覆盖全部升级步数时直接走现有单目标路径
            if (targetedSteps.Count == 1)
            {
                foreach (var kv in targetedSteps)
                {
                    if (kv.Value >= totalUpgradeCount)
                    {
                        return EvaluateTargetedEnterpriseUpgradeProgressionDelta(
                            previewState, view, playerId, allStates, vp, kv.Key, totalUpgradeCount,
                            overflowActionValue, hasOfficeSpecialSynergy, estimatedRemainingUpgrades, precomputedPlan);
                    }
                }
            }

            // 多目标（或固定目标 + 自由步混合）统一背包求解
            int round = Math.Max(1, view?.Round ?? 1);
            double baseRef = vp.EvaluateDelta(new AssetDelta { EnterpriseUpgradeCount = 1 }, round, isExchange: false).TotalValue;
            var plan = precomputedPlan ?? BuildUpgradeTrackPlan(
                previewState, view, playerId, allStates, vp, overflowActionValue, hasOfficeSpecialSynergy);

            var forcedByIdx = new int[plan.Entries.Count];
            int totalTargetedRequested = 0;
            int totalTargetedEffective = 0;
            int totalTargetedOverflow = 0;
            foreach (var kv in targetedSteps)
            {
                if (string.IsNullOrEmpty(kv.Key) || kv.Value <= 0) continue;
                totalTargetedRequested += kv.Value;
                int matchedIdx = -1;
                for (int i = 0; i < plan.Entries.Count; i++)
                {
                    if (string.Equals(plan.Entries[i].ItemId, kv.Key, StringComparison.Ordinal) ||
                        string.Equals(plan.Entries[i].DefId, kv.Key, StringComparison.Ordinal))
                    {
                        matchedIdx = i;
                        break;
                    }
                }
                if (matchedIdx < 0 || plan.Entries[matchedIdx].RemainingCapacity <= 0)
                {
                    totalTargetedOverflow += kv.Value;
                    continue;
                }
                int alreadyForced = forcedByIdx[matchedIdx];
                int avail = Math.Max(0, plan.Entries[matchedIdx].RemainingCapacity - alreadyForced);
                int eff = Math.Min(kv.Value, avail);
                forcedByIdx[matchedIdx] = alreadyForced + eff;
                totalTargetedEffective += eff;
                totalTargetedOverflow += (kv.Value - eff);
            }

            int freeStepsReq = Math.Max(0, totalUpgradeCount - totalTargetedRequested);
            int remainingCapAfterForced = Math.Max(0, plan.TotalRemainingCapacity - totalTargetedEffective);
            int freeStepsEff = Math.Min(freeStepsReq, remainingCapAfterForced);
            int freeStepsOverflow = Math.Max(0, freeStepsReq - freeStepsEff);
            int totalEffective = totalTargetedEffective + freeStepsEff;
            int totalOverflow = totalTargetedOverflow + freeStepsOverflow;
            if (totalEffective <= 0)
                return -baseRef * totalUpgradeCount;

            double forcedDirectGain = 0.0;
            for (int i = 0; i < plan.Entries.Count; i++)
            {
                int fk = forcedByIdx[i];
                if (fk > 0) forcedDirectGain += plan.Entries[i].PrefixGain[fk];
            }

            // 在扣除各轨已强制占用的前缀步后，构造剩余增量背包求解额外自由步与后续预算
            int remCapTotal = 0;
            var remDp = new double[remainingCapAfterForced + 1];
            for (int i = 0; i < plan.Entries.Count; i++)
            {
                var entry = plan.Entries[i];
                int fk = forcedByIdx[i];
                int remK = entry.RemainingCapacity - fk;
                if (remK <= 0) continue;
                double basePref = fk > 0 ? entry.PrefixGain[fk] : 0.0;
                var nextDp = (double[])remDp.Clone();
                for (int b = 0; b <= remCapTotal; b++)
                {
                    double bv = remDp[b];
                    int maxTake = Math.Min(remK, remainingCapAfterForced - b);
                    for (int k = 1; k <= maxTake; k++)
                    {
                        double cand = bv + (entry.PrefixGain[fk + k] - basePref);
                        if (cand > nextDp[b + k]) nextDp[b + k] = cand;
                    }
                }
                remCapTotal = Math.Min(remainingCapAfterForced, remCapTotal + remK);
                remDp = nextDp;
            }
            for (int b = 1; b < remDp.Length; b++)
            {
                if (remDp[b] < remDp[b - 1]) remDp[b] = remDp[b - 1];
            }

            double EvalRemDp(double b)
            {
                if (b <= 0.0 || remainingCapAfterForced <= 0) return 0.0;
                if (b >= remainingCapAfterForced) return remDp[remainingCapAfterForced];
                int lo = (int)Math.Floor(b);
                int hi = (int)Math.Ceiling(b);
                if (lo == hi) return remDp[lo];
                double frac = b - lo;
                return remDp[lo] + (remDp[hi] - remDp[lo]) * frac;
            }

            double effBudget = estimatedRemainingUpgrades >= 0.0
                ? estimatedRemainingUpgrades
                : EstimateFallbackUpgradeBudgetByRound(round);
            double budgetWithThis = Math.Max(totalEffective, effBudget);
            double futureAfterThis = Math.Max(0.0, budgetWithThis - totalEffective);
            double combinedTotalWithThis = forcedDirectGain + EvalRemDp(freeStepsEff + futureAfterThis);
            double bestFutureWithoutThis = plan.SolveMaxTotal(futureAfterThis);
            double totalGain = Math.Max(0.0, combinedTotalWithThis - bestFutureWithoutThis);

            var ft = vp?.Profile?.FormulaTuning;
            double neutralMult = ft?.EnterpriseProgressionNeutralMult ?? 0.95;
            double neutralRef = baseRef * neutralMult;
            double progCapStep = ft?.EnterpriseProgressionDeltaStepCap ?? 46.00;
            double effectiveDelta = Math.Max(
                -baseRef * totalEffective,
                Math.Min(progCapStep * totalEffective, totalGain - neutralRef * totalEffective));
            return effectiveDelta - baseRef * totalOverflow;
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
