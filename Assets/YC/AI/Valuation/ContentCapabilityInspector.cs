using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using YC.AI.Contracts;
using YC.Domain.Cards;
using YC.Domain.CityStyles;
using YC.Domain.Effects;
using YC.Domain.Enterprises;
using YC.Domain.Facilities;
using YC.Domain.Influence;
using YC.Domain.Items;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.AI.Valuation
{
    public sealed class EnterpriseCapabilityFeatures
    {
        public bool IsEarlyUpgradeAccelerator;
        public int AcceleratorLevel;
        public bool HasBuildSpecial;
        public bool HasExtraActionSpecial;
        public bool IsSharedMarkerPool;
        public bool HasGoldToScoreOutlet;
        public int MinGoldOutletLevel;
        public int MaxSingleGoldOutletCost;
        public bool HasBasicToScoreOutlet;
        public int ReservedOriginium;
        public int ReservedShard;
        public int ReservedIron;
        public double InitialLevel1Value;
        public double UpperTrackScore;
        public double RemainingTrackScore;
        public bool HasDefenseOrInfluenceSynergy;
        public bool HasResourceEconomySynergy;
    }

    public sealed class EntrepreneurCapabilityFeatures
    {
        public string DefinitionId = string.Empty;
        public bool HasCarrierTokenEngine;
        public bool HasPrestigeInvestmentEngine;
        public bool HasTacticalCommandEngine;
        public bool HasCleanupTacticReplay;
        public bool HasInfluenceMajorityFinalCheck;
        public int CleanupInvestmentGoldReserve;
        public int CleanupInvestmentBasicReserve;
        public int PrestigeGainPerInvestment = 1;
        public bool HasQuickInvestmentAction;
        public bool HasRemovalStorageEngine;
        public bool HasPureOriginiumFinalBonus;
        public bool HasRegionControlFinalBonus;
        public bool HasActiveTokenDiscount;
        public int CurrentCarrierTokenCount;
        public bool HasCustomInfluenceRecycleLoop;
        public string CustomInfluenceTokenTypeId = string.Empty;
        public bool HasGangHarvestAction;
        public bool HasGangResourceEndgameOverride;
        public bool HasGangRegionScoringBonus;
        public bool HasFacilityStackCarrier;
        public bool PreferTallSingleStack;
        public bool PreferWideMultipleStacks;
        public int ActiveEntrepreneurActionCount;
        public int BaseScore;
    }

    public sealed class FacilityStructuralFeatures
    {
        public bool HasEnterpriseSpecialTrigger;
        public bool HasFreeCityMove;
        public bool HasExtraBuild;
        public bool IsWildcardRetirable;
        public bool IsBlueprintPreferredColor;
        public bool HasAdjacencySynergy;
        public bool IsResourceProducer;
    }

    public sealed class CityStyleStructuralFeatures
    {
        public string StyleId = string.Empty;
        public int Level = 1;
        public int Score;
        public int RequiredCellCount = 3;
        public int MaxDeclarationsPerPlayer = 1;
        public bool ProvidesMaterialReward;
        public double DeclarationRewardValue;
        public bool HasSpecialAction;
        public bool HasDeclaredTrigger;
        public bool HasFiniteUsageTrack;
        public int InitialUsageCharges;
        public bool LocksCharacterCard;
        public bool IsRepeatableMarkerScalingStyle;
        public bool IsMobilityWithRoutePlacementStyle;
        public bool IsMultiMoveStyle;
        public bool IsCitySelfOutpostStyle;
        public bool IsDeclareOnlyStyle;
        public bool IsEngineStyle;
        public bool GrantsActionRoundCharacterDoubleUse;
        public int SpecialOriginiumCost;
        public int SpecialShardCost;
        public int SpecialIronCost;
        public int SpecialFlexibleBasicCost;
        public double EstimatedSpecialNetValue;
        public CandidateEffectSummary SpecialActionSummary;
    }

    /// <summary>
    /// 零正则、零中文散文、零卡名硬编码的内容能力结构检查器：
    /// 基于冻结 EffectRegistry / GameContentDefinitions / AbilitySourceDeclaration 与递归 EffectSpec 预览提取能力特征，
    /// 统一驱动第三层战略规划与第二层即时估值，对官方内容与 DIY 内容包完全平权。
    /// </summary>
    public sealed class ContentCapabilityInspector
    {
        private static readonly ItemTypeRegistry BuiltInItemTypes = ItemTypeRegistry.CreateBuiltIn();

        private readonly GameContentDefinitions definitions;
        private readonly EffectRegistry effectRegistry;
        private readonly EffectSpecValuationAnalyzer specAnalyzer;
        private readonly EnterpriseAndFacilityValuationService entFacValuation;
        private readonly object staticCacheLock = new object();
        private readonly Dictionary<string, (FacilityStructuralFeatures Feat, FacilityCardDefinition Def)> facilityFeatureCache =
            new Dictionary<string, (FacilityStructuralFeatures, FacilityCardDefinition)>(StringComparer.Ordinal);
        private readonly Dictionary<string, bool> charEntSpecialCache =
            new Dictionary<string, bool>(StringComparer.Ordinal);
        private readonly Dictionary<string, (bool EarlyEco, bool HighGold, int GoldTarget, bool SelfRemove, double RemoveBonus)> charDeckCapCache =
            new Dictionary<string, (bool, bool, int, bool, double)>(StringComparer.Ordinal);
        private readonly Dictionary<string, (int StrategyUpg, int TacticUpg, int PersistentUpg, bool HasAllPlayers, bool HasSpecialTrigger)> charUpgradeCapCache =
            new Dictionary<string, (int, int, int, bool, bool)>(StringComparer.Ordinal);
        private readonly Dictionary<string, int> styleUpgradeCapCache =
            new Dictionary<string, int>(StringComparer.Ordinal);

        public ContentCapabilityInspector(
            GameContentDefinitions definitions = null,
            EffectRegistry effectRegistry = null,
            EffectSpecValuationAnalyzer specAnalyzer = null,
            EnterpriseAndFacilityValuationService entFacValuation = null)
        {
            this.definitions = definitions ?? new GameContentDefinitions();
            this.effectRegistry = effectRegistry;
            this.specAnalyzer = specAnalyzer ?? new EffectSpecValuationAnalyzer();
            this.entFacValuation = entFacValuation ?? new EnterpriseAndFacilityValuationService(effectRegistry, this.specAnalyzer);
        }

        public EnterpriseCapabilityFeatures InspectEnterprise(
            GameState previewState,
            GameStateView view,
            int playerId,
            int round,
            string entItemId,
            string entDefId,
            int currentLevel,
            ValueProfileService vp,
            double dispatchUnitValue,
            double overflowActionValue = 10.0)
        {
            var feat = new EnterpriseCapabilityFeatures();
            if (string.IsNullOrEmpty(entDefId)) return feat;

            var entDef = effectRegistry?.EnterpriseDefinitions?.FindEnterprise(entDefId);
            var effVp = (vp ?? new ValueProfileService()).WithoutDynamicPricing();
            var ftEnt = effVp.Profile?.FormulaTuning ?? new TacticalFormulaParams();
            double scoreUnit = effVp.GetBaseUnitPrice(AssetValueKind.Score);
            int maxReachable = round <= 4 ? 5 : (round == 5 ? 4 : (round == 6 ? 3 : (round == 7 ? 2 : 1)));

            double trackTotal = Math.Max(0, currentLevel) * ftEnt.EnterpriseUnlockedLevelTrackCredit;
            double upperTrack = 0.0;

            for (int lv = 1; lv <= 5; lv++)
            {
                // 与企业轨道估值共用统一未来轮次分析入口（统一 unlockRound 与 preserveDirectConditionNetValue=true，避免在 R1 高金价被提前裁空）
                double rawVal = entFacValuation.EvaluateEnterpriseLevelForCapability(
                    previewState,
                    view,
                    playerId,
                    entItemId,
                    entDefId,
                    lv,
                    effVp,
                    currentLevelOverride: currentLevel,
                    out bool isSpecial,
                    out _,
                    out CandidateEffectSummary sum,
                    out IList<EffectSpec> rawSpecs,
                    overflowActionValue: overflowActionValue);

                if (sum != null)
                {
                    InspectEnterpriseLevelSpecs(rawSpecs, sum, lv, isSpecial, feat);
                }

                double lvVal = isSpecial ? (rawVal > 0.0 ? rawVal + lv * ftEnt.T1EnterpriseSpecialLevelBonus : rawVal) : rawVal;
                if (lv == 1)
                {
                    feat.InitialLevel1Value = lvVal;
                }

                // 剩余整轨里程碑折现分
                if (lv > currentLevel)
                {
                    int dist = lv - currentLevel;
                    double w = dist == 1 ? 1.00 : dist == 2 ? 0.78 : dist == 3 ? 0.68 : dist == 4 ? 0.62 : 0.56;
                    if (dist > maxReachable) w *= ftEnt.EnterpriseUnreachableStepDiscount;
                    trackTotal += lvVal * w;
                    if (lv >= 2)
                    {
                        upperTrack += lvVal * w;
                    }
                }
            }

            feat.UpperTrackScore = upperTrack;
            feat.RemainingTrackScore = trackTotal;
            return feat;
        }

        public double ScoreEnterpriseT1OpeningValue(
            GameState previewState,
            GameStateView view,
            int playerId,
            string entItemId,
            string entDefId,
            ValueProfileService vp,
            double dispatchUnitValue,
            EntrepreneurCapabilityFeatures entFeat,
            out EnterpriseCapabilityFeatures inspectedFeat,
            double overflowActionValue = 10.0)
        {
            var effVp = (vp ?? new ValueProfileService()).WithoutDynamicPricing();
            var ft = effVp.Profile?.FormulaTuning ?? new TacticalFormulaParams();
            inspectedFeat = InspectEnterprise(
                previewState, view, playerId, 1, entItemId, entDefId, 0, effVp, dispatchUnitValue, overflowActionValue);
            if (string.IsNullOrEmpty(entDefId))
                return 0.0;

            double score =
                inspectedFeat.InitialLevel1Value * ft.T1InitialLevel1Weight +
                inspectedFeat.UpperTrackScore * ft.T1EnterpriseTrackScoreScale +
                (inspectedFeat.IsEarlyUpgradeAccelerator ? ft.T1EarlyAcceleratorBonus : 0.0) +
                ((inspectedFeat.HasBuildSpecial || inspectedFeat.HasExtraActionSpecial) ? ft.T1BuildOrActionSpecialBonus : 0.0) +
                (inspectedFeat.HasResourceEconomySynergy ? ft.T1ResourceEconomyBonus : 0.0) +
                ((inspectedFeat.HasGoldToScoreOutlet || inspectedFeat.HasBasicToScoreOutlet) ? ft.T1ScoreOutletBonus : 0.0) +
                (inspectedFeat.HasDefenseOrInfluenceSynergy ? ft.T1DefenseOrInfluenceBonus : 0.0) +
                (inspectedFeat.IsSharedMarkerPool ? ft.T1SharedPoolPreference : 0.0);

            if (entFeat != null && !string.IsNullOrEmpty(entFeat.DefinitionId))
            {
                score += ScoreEntrepreneurEnterpriseComboSynergy(entFeat, inspectedFeat);
            }
            var entOv = effVp.Profile?.ResolveEnterpriseOverlay(entDefId);
            if (entOv != null)
            {
                score += entOv.DraftPreferenceBias;
            }
            return score;
        }

        public static double ScoreEnterpriseMultiKeepSynergy(
            IReadOnlyList<EnterpriseCapabilityFeatures> selectedFeats,
            TacticalFormulaParams formulaTuning)
        {
            if (selectedFeats == null || selectedFeats.Count < 2)
                return 0.0;
            var ft = formulaTuning ?? new TacticalFormulaParams();
            bool anyEngine = false;
            bool anyPayoff = false;
            bool anyAccel = false;
            bool anyAction = false;
            bool anyResEco = false;
            bool anyOutlet = false;
            bool anyDefInf = false;
            for (int i = 0; i < selectedFeats.Count; i++)
            {
                var f = selectedFeats[i];
                if (f == null) continue;
                if (f.IsEarlyUpgradeAccelerator || f.HasResourceEconomySynergy) anyEngine = true;
                if (f.HasBuildSpecial || f.HasExtraActionSpecial || f.HasGoldToScoreOutlet || f.HasBasicToScoreOutlet) anyPayoff = true;
                if (f.IsEarlyUpgradeAccelerator) anyAccel = true;
                if (f.HasBuildSpecial || f.HasExtraActionSpecial) anyAction = true;
                if (f.HasResourceEconomySynergy) anyResEco = true;
                if (f.HasGoldToScoreOutlet || f.HasBasicToScoreOutlet) anyOutlet = true;
                if (f.HasDefenseOrInfluenceSynergy) anyDefInf = true;
            }
            int distinctRoles = (anyAccel ? 1 : 0) + (anyAction ? 1 : 0) + (anyResEco ? 1 : 0) + (anyOutlet ? 1 : 0) + (anyDefInf ? 1 : 0);
            if (anyEngine && anyPayoff)
            {
                return ft.T1MultiKeepComplementaryBonus * (1.0 + ft.T1MultiKeepExtraRoleSlope * Math.Max(0, distinctRoles - 2));
            }
            return distinctRoles >= 2 ? ft.T1MultiKeepComplementaryBonus * 0.40 : 0.0;
        }

        private static void InspectEnterpriseLevelSpecs(
            IList<EffectSpec> specs,
            CandidateEffectSummary sum,
            int level,
            bool isSpecial,
            EnterpriseCapabilityFeatures feat)
        {
            if (specs == null) return;

            bool hasUpgrade = sum != null && sum.SelfDelta.EnterpriseUpgradeCount > 0;
            bool hasBuild = sum != null && sum.SelfDelta.BuildFacilityCount > 0;
            bool hasExtraAction = sum != null && (sum.ExtraActionCount > 0 ||
                                                  hasBuild ||
                                                  sum.UnboundCityMoveCount > 0 ||
                                                  sum.UnboundExploreCount > 0);
            bool hasScoreGain = sum != null && (sum.SelfDelta.Score > 0 || sum.SelfDelta.PureOriginium > 0 || hasBuild);

            if (isSpecial && level <= 2 && hasUpgrade && !feat.IsEarlyUpgradeAccelerator)
            {
                feat.IsEarlyUpgradeAccelerator = true;
                feat.AcceleratorLevel = level;
            }
            if (hasBuild)
            {
                feat.HasBuildSpecial = true;
            }
            if (hasExtraAction)
            {
                feat.HasExtraActionSpecial = true;
            }
            if (sum != null && (sum.SelfDelta.PlaceInfluenceCount > 0 || sum.SelfDelta.ReplaceInfluenceCount > 0 || sum.SelfDelta.RemoveInfluenceCount > 0))
            {
                feat.HasDefenseOrInfluenceSynergy = true;
            }
            if (sum != null && (sum.SelfDelta.Originium > 0 || sum.SelfDelta.OriginiumShard > 0 || sum.SelfDelta.Iron > 0 || sum.SelfDelta.GoldVoucher > 0))
            {
                feat.HasResourceEconomySynergy = true;
            }

            void Visit(IList<EffectSpec> list)
            {
                if (list == null) return;
                foreach (var sp in list)
                {
                    if (sp == null) continue;
                    string tid = sp.EffectTypeId ?? string.Empty;
                    var args = sp.NormalizedArguments;

                    if (tid == InfluenceEffectTypeIds.PlaceInfluence)
                    {
                        var ownerObj = GetProp(args, "ownerSubject");
                        string subjType = ownerObj?.Kind == NormalizedValueKind.Object ? ReadString(ownerObj, "subjectType") : "player";
                        if (!string.IsNullOrEmpty(subjType) && !string.Equals(subjType, "player", StringComparison.OrdinalIgnoreCase))
                        {
                            feat.IsSharedMarkerPool = true;
                            feat.HasDefenseOrInfluenceSynergy = true;
                        }
                    }
                    else if (tid == FacilityEntryEffectTypeIds.Build)
                    {
                        feat.HasBuildSpecial = true;
                    }
                    else if (tid == EffectTypeIds.Condition && sp.NestedEffectGroups != null && sp.NestedEffectGroups.Count >= 2)
                    {
                        var leftSpecs = sp.NestedEffectGroups[0];
                        var rightSpecs = sp.NestedEffectGroups[1];
                        bool rightScores = ContainsAnyScoreOrBuild(rightSpecs);
                        if (ContainsResourceCost(leftSpecs, out int ori, out int shard, out int iron, out int gold, out bool usesGold))
                        {
                            if (rightScores || hasScoreGain)
                            {
                                if (usesGold)
                                {
                                    feat.HasGoldToScoreOutlet = true;
                                    if (level > 0 && (feat.MinGoldOutletLevel <= 0 || level < feat.MinGoldOutletLevel))
                                        feat.MinGoldOutletLevel = level;
                                    if (gold > feat.MaxSingleGoldOutletCost)
                                        feat.MaxSingleGoldOutletCost = gold;
                                }
                                if (ori > 0 || shard > 0 || iron > 0) feat.HasBasicToScoreOutlet = true;
                            }
                            if (ContainsBuildSpec(rightSpecs))
                            {
                                feat.HasBuildSpecial = true;
                                if (ori > 0) feat.ReservedOriginium = Math.Max(feat.ReservedOriginium, ori);
                                if (shard > 0) feat.ReservedShard = Math.Max(feat.ReservedShard, shard);
                                if (iron > 0) feat.ReservedIron = Math.Max(feat.ReservedIron, iron);
                            }
                        }
                    }

                    Visit(sp.Children);
                    if (sp.NestedEffectGroups != null)
                    {
                        foreach (var grp in sp.NestedEffectGroups) Visit(grp);
                    }
                }
            }

            Visit(specs);
        }

        public double EstimateCharacterModeValue(
            GameState previewState,
            GameStateView view,
            int playerId,
            string cardDefId,
            string mode,
            ValueProfileService vp,
            StrategicContext strategicContext = null,
            string cardInstanceId = "",
            bool checkCurrentAffordability = true,
            bool isExtraUpgradeAcquisition = false)
        {
            if (string.IsNullOrEmpty(cardDefId)) return 0.0;

            var effVp = checkCurrentAffordability
                ? (vp ?? new ValueProfileService())
                : (vp ?? new ValueProfileService()).WithoutDynamicPricing();
            var self = view?.Players?.FirstOrDefault(p => p != null && p.PlayerId == playerId);
            int round = Math.Max(1, view?.Round ?? 1);
            var def = definitions?.Characters?.FirstOrDefault(c => c != null && string.Equals(c.CardId, cardDefId, StringComparison.Ordinal))
                   ?? CharacterCardDatabase.Get(cardDefId);

            string abilityId = mode == CharacterEffectModes.Strategy
                ? (def?.StrategyAbilityId ?? ("character." + cardDefId + ".strategy"))
                : (def?.TacticAbilityId ?? ("character." + cardDefId + ".tactic"));

            double overflowVal = EffectSpecValuationAnalyzer.ResolveMarginalActionValue(strategicContext, effVp);
            double lostVal = EffectSpecValuationAnalyzer.ResolveLostActionValue(strategicContext, effVp);
            CandidateEffectSummary resolvedSum = null;

            // 1. 优先从冻结 EffectRegistry 实时预览该角色面编排的 EffectSpec（immediate + cleanup），官方与 DIY 通用
            if (effectRegistry != null && previewState != null && !string.IsNullOrEmpty(abilityId) &&
                effectRegistry.TryPreviewCharacterModeSpecs(previewState, playerId, cardInstanceId ?? string.Empty, abilityId,
                    out var contract, out var immSpecs, out var clnSpecs))
            {
                var combined = new CandidateEffectSummary { CoverageLevel = ValuationCoverageLevel.Full };
                bool anyFull = false;

                if (immSpecs != null && immSpecs.Count > 0)
                {
                    var immSum = specAnalyzer.AnalyzeSpecs(
                        immSpecs,
                        view,
                        playerId,
                        round,
                        effVp,
                        isCleanupContext: false,
                        cacheKey: "char_imm:" + abilityId + ":" + (cardInstanceId ?? string.Empty) + (checkCurrentAffordability ? ":live" : ":intr"),
                        sourceCategory: "character." + mode,
                        sourceDefinitionId: abilityId,
                        effectRegistry: effectRegistry,
                        previewState: previewState,
                        ignoreCurrentAffordability: !checkCurrentAffordability,
                        overflowActionValue: overflowVal);
                    EffectSpecValuationAnalyzer.MergeSummary(combined, immSum);
                    if (immSum.CoverageLevel != ValuationCoverageLevel.Uncovered) anyFull = true;
                }

                if (clnSpecs != null && clnSpecs.Count > 0)
                {
                    var clnSum = specAnalyzer.AnalyzeSpecs(
                        clnSpecs,
                        view,
                        playerId,
                        round,
                        effVp,
                        isCleanupContext: true,
                        cacheKey: "char_cln:" + abilityId + ":" + (cardInstanceId ?? string.Empty) + (checkCurrentAffordability ? ":live" : ":intr"),
                        sourceCategory: "character." + mode + ".cleanup",
                        sourceDefinitionId: abilityId,
                        effectRegistry: effectRegistry,
                        previewState: previewState,
                        ignoreCurrentAffordability: !checkCurrentAffordability,
                        overflowActionValue: overflowVal);
                    EffectSpecValuationAnalyzer.MergeSummary(combined, clnSum);
                    if (clnSum.CoverageLevel != ValuationCoverageLevel.Uncovered) anyFull = true;
                }

                if (anyFull)
                {
                    resolvedSum = combined;
                }
            }

            // 1.5 若实时预览失败/为空（如草拟阶段无实例 ID 的多段续体/载体牌），查询 Lua/配置侧结构化估值预览协议
            if (resolvedSum == null && effectRegistry != null && previewState != null && !string.IsNullOrEmpty(abilityId) &&
                effectRegistry.TryPreviewStructuredValuation(previewState, playerId, abilityId, out var modePreview, sourceItemId: cardInstanceId ?? string.Empty))
            {
                var pvSum = specAnalyzer.AnalyzePreviewNode(
                    modePreview,
                    view,
                    playerId,
                    round,
                    effVp,
                    isCleanupContext: false,
                    cacheKey: "char_vp:" + abilityId + ":" + (cardInstanceId ?? string.Empty) + (checkCurrentAffordability ? ":live" : ":intr"),
                    sourceCategory: "character." + mode,
                    sourceDefinitionId: abilityId,
                    effectRegistry: effectRegistry,
                    previewState: previewState,
                    ignoreCurrentAffordability: !checkCurrentAffordability,
                    overflowActionValue: overflowVal);
                if (pvSum != null && pvSum.CoverageLevel != ValuationCoverageLevel.Uncovered)
                {
                    resolvedSum = pvSum;
                }
            }

            if (resolvedSum != null)
            {
                if (checkCurrentAffordability && !EffectSpecValuationAnalyzer.CanAffordDelta(self?.Resources, resolvedSum.SelfDelta))
                    return 0.0;

                double val = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(resolvedSum, effVp, view, playerId, round, overflowVal, lostVal);

                int remOwn = Math.Max(0, resolvedSum.SelfDelta.RemoveOwnInfluenceCount) +
                             Math.Max(0, resolvedSum.SelfDelta.DelayedRemoveOwnInfluenceCount);
                if (checkCurrentAffordability && remOwn > 0 &&
                    effVp.DynamicPricing == null &&
                    strategicContext?.ComboSynergy != null &&
                    strategicContext.ComboSynergy.RemoveOwnTriggerBonusPerUse > 0.0)
                {
                    val += remOwn * strategicContext.ComboSynergy.RemoveOwnTriggerBonusPerUse;
                }

                if (checkCurrentAffordability && resolvedSum.SelfDelta.EnterpriseSpecialCount > 0)
                {
                    double staticSpec = resolvedSum.SelfDelta.EnterpriseSpecialCount * effVp.GetEffectValue("enterprise.special", round);
                    var allEntStates = EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(view, playerId);
                    double realSpec = entFacValuation.EvaluateBestAffordableEnterpriseSpecialValue(
                        previewState, view, playerId, allEntStates, effVp, strategicContext, out _,
                        topCount: resolvedSum.SelfDelta.EnterpriseSpecialCount,
                        bonusLevelsBeforeSpecial: resolvedSum.SelfDelta.EnterpriseUpgradeCount);
                    val = val - staticSpec + realSpec;
                }

                if (resolvedSum.SelfDelta.EnterpriseUpgradeCount > 0)
                {
                    var allEntStates = EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(view, playerId);
                    if (allEntStates.Count > 0)
                    {
                        bool hasOfficeSynergy = (strategicContext?.CardTracker?.SupplyEnterpriseSpecialFacilityCount ?? 0) > 0;
                        double estRemBudget = strategicContext?.EnterpriseFocus?.EstimatedRemainingUpgrades ?? -1.0;
                        val += entFacValuation.EvaluateBestEnterpriseUpgradeProgressionDelta(
                            previewState, view, playerId, allEntStates, effVp, resolvedSum.SelfDelta.EnterpriseUpgradeCount,
                            overflowVal, hasOfficeSynergy,
                            estimatedRemainingUpgrades: estRemBudget,
                            isExtraAcquisition: isExtraUpgradeAcquisition,
                            isImmediateExecution: checkCurrentAffordability);
                    }
                }

                var consChar = strategicContext?.Consumption;
                if (checkCurrentAffordability && consChar != null && consChar.ScoreConversionBoost > 0.0 &&
                    (resolvedSum.SelfDelta.Score > 0 || resolvedSum.SelfDelta.PureOriginium > 0) &&
                    (resolvedSum.SelfDelta.GoldVoucher < 0 || resolvedSum.SelfDelta.Originium < 0 || resolvedSum.SelfDelta.Iron < 0 || resolvedSum.SelfDelta.OriginiumShard < 0))
                {
                    val += consChar.ScoreConversionBoost;
                }

                // 若为持续性订阅且单次净值为正，按剩余回合温和放大
                bool isPersistent = def?.PersistentModes?.Any(m => m != null && string.Equals(m.Mode, mode, StringComparison.OrdinalIgnoreCase)) == true;
                if (isPersistent && val > 0)
                {
                    double persSlope = vp?.Profile?.FormulaTuning?.PersistentCharacterRoundSlope ?? 0.12;
                    val *= Math.Min(1.6, 1.0 + Math.Max(0, 8 - round) * persSlope);
                }

                return val;
            }

            return 0.0;
        }

        public double EstimateCharacterDefinitionValue(
            GameState previewState,
            GameStateView view,
            int playerId,
            string cardDefId,
            ValueProfileService vp,
            StrategicContext strategicContext = null,
            bool checkCurrentAffordability = true,
            bool isExtraUpgradeAcquisition = false)
        {
            double s = EstimateCharacterModeValue(previewState, view, playerId, cardDefId, CharacterEffectModes.Strategy, vp, strategicContext, string.Empty, checkCurrentAffordability, isExtraUpgradeAcquisition);
            double t = EstimateCharacterModeValue(previewState, view, playerId, cardDefId, CharacterEffectModes.Tactic, vp, strategicContext, string.Empty, checkCurrentAffordability, isExtraUpgradeAcquisition);
            double maxMode = Math.Max(s, t);
            double minMode = Math.Min(s, t);

            var ftChar = vp?.Profile?.FormulaTuning;
            double dblCost = ftChar?.CharacterDoubleUseConsumeCost ?? 4.00;
            double secW = ftChar?.CharacterSecondaryModeWeight ?? 0.25;

            // 若持续区存在未消耗的双发角色牌（如阿米娅计谋），策略与计谋双优的角色牌可通过弃置双发源一次打出两面（扣除一次性双发源机会成本）
            if (checkCurrentAffordability && minMode > dblCost && HasActivePersistentCharacterDoubleUse(view, playerId, vp, strategicContext, excludeCardDefId: cardDefId))
            {
                double doubleUseSecondGain = Math.Max(minMode * secW, minMode - dblCost);
                return maxMode + doubleUseSecondGain;
            }

            return maxMode + minMode * secW;
        }

        public bool HasActivePersistentCharacterDoubleUse(
            GameStateView view,
            int playerId,
            ValueProfileService vp = null,
            StrategicContext strategicContext = null,
            string excludeCardDefId = "")
        {
            if (view?.ItemZones?.Zones == null || view.ItemZones.Items == null || playerId <= 0)
                return false;

            var persistZones = new HashSet<string>(
                view.ItemZones.Zones
                    .Where(z => z?.Zone != null &&
                                z.Zone.OwnerPlayerId == playerId &&
                                (z.Zone.TemplateId == "core.zone.character_persistent" || z.Zone.LocalZoneId == "persistent"))
                    .Select(z => z.Zone.ZoneId),
                StringComparer.Ordinal);
            if (persistZones.Count == 0) return false;

            foreach (var item in view.ItemZones.Items)
            {
                if (item == null || !persistZones.Contains(item.ZoneId) || string.IsNullOrEmpty(item.DefinitionId))
                    continue;
                if (!string.IsNullOrEmpty(excludeCardDefId) &&
                    string.Equals(item.DefinitionId, excludeCardDefId, StringComparison.Ordinal))
                {
                    continue;
                }

                var def = definitions?.Characters?.FirstOrDefault(c => c != null && string.Equals(c.CardId, item.DefinitionId, StringComparison.Ordinal))
                       ?? CharacterCardDatabase.Get(item.DefinitionId);
                string tacticAb = def?.TacticAbilityId ?? (item.DefinitionId + ".tactic");
                string stratAb = def?.StrategyAbilityId ?? (item.DefinitionId + ".strategy");
                if (effectRegistry != null)
                {
                    if ((effectRegistry.CharacterAbilityContracts.TryGetValue(tacticAb, out var tc) &&
                         tc != null &&
                         string.Equals(tc.SettlementActionId, CharacterSettlementOptionQuery.DoubleUseActionId, StringComparison.Ordinal)) ||
                        (effectRegistry.CharacterAbilityContracts.TryGetValue(stratAb, out var sc) &&
                         sc != null &&
                         string.Equals(sc.SettlementActionId, CharacterSettlementOptionQuery.DoubleUseActionId, StringComparison.Ordinal)))
                    {
                        return true;
                    }
                }
            }

            if (string.IsNullOrEmpty(excludeCardDefId))
            {
                if (vp?.DynamicPricing?.HasActivePersistentDoubleUse == true) return true;
                if (strategicContext?.DynamicBoardEngines?.HasActivePersistentDoubleUse == true) return true;
            }
            return false;
        }

        public bool CharacterContainsEnterpriseSpecial(
            GameState previewState,
            GameStateView view,
            int playerId,
            string cardDefId,
            ValueProfileService vp)
        {
            if (string.IsNullOrEmpty(cardDefId)) return false;
            bool canCache = effectRegistry == null || previewState != null;
            string entSpecialKey = canCache
                ? ((view?.GameId ?? string.Empty) + "|" +
                   (view?.ContentPackHash ?? string.Empty) + "|" +
                   (view?.StateRevision ?? 0).ToString(CultureInfo.InvariantCulture) + "|" +
                   Math.Max(1, view?.Round ?? 1).ToString(CultureInfo.InvariantCulture) + "|" +
                   playerId.ToString(CultureInfo.InvariantCulture) + "|" +
                   cardDefId)
                : string.Empty;
            if (canCache)
            {
                lock (staticCacheLock)
                {
                    if (charEntSpecialCache.TryGetValue(entSpecialKey, out bool cachedSpecial))
                        return cachedSpecial;
                }
            }

            var def = definitions?.Characters?.FirstOrDefault(c => c != null && string.Equals(c.CardId, cardDefId, StringComparison.Ordinal))
                   ?? CharacterCardDatabase.Get(cardDefId);

            bool found = false;
            foreach (string mode in new[] { CharacterEffectModes.Strategy, CharacterEffectModes.Tactic })
            {
                string abilityId = mode == CharacterEffectModes.Strategy
                    ? (def?.StrategyAbilityId ?? ("character." + cardDefId + ".strategy"))
                    : (def?.TacticAbilityId ?? ("character." + cardDefId + ".tactic"));

                if (effectRegistry != null && previewState != null &&
                    effectRegistry.TryPreviewCharacterModeSpecs(previewState, playerId, string.Empty, abilityId, out _, out var imm, out var cln))
                {
                    if ((imm != null && ContainsEnterpriseSpecialSpec(imm)) || (cln != null && ContainsEnterpriseSpecialSpec(cln)))
                    {
                        found = true;
                        break;
                    }
                }
            }

            if (canCache)
            {
                lock (staticCacheLock)
                {
                    if (charEntSpecialCache.Count >= 512)
                        charEntSpecialCache.Clear();
                    charEntSpecialCache[entSpecialKey] = found;
                }
            }
            return found;
        }

        public void InspectCharacterUpgradePotential(
            GameState previewState,
            GameStateView view,
            int playerId,
            string cardDefId,
            out int strategyUpgrades,
            out int tacticUpgrades,
            out int persistentUpgrades,
            out bool hasAllPlayersUpgrade,
            out bool hasEnterpriseSpecialTrigger,
            string cardInstanceId = "")
        {
            strategyUpgrades = 0;
            tacticUpgrades = 0;
            persistentUpgrades = 0;
            hasAllPlayersUpgrade = false;
            hasEnterpriseSpecialTrigger = false;
            if (string.IsNullOrEmpty(cardDefId)) return;

            bool canCache = effectRegistry != null && previewState != null && view != null && !string.IsNullOrEmpty(view.GameId);
            string cacheKey = canCache
                ? $"{view.ContentPackHash ?? string.Empty}|{view.GameId}|{view.StateRevision}|{playerId}|{cardInstanceId ?? string.Empty}|{cardDefId}"
                : string.Empty;
            if (canCache)
            {
                lock (staticCacheLock)
                {
                    if (charUpgradeCapCache.TryGetValue(cacheKey, out var cached))
                    {
                        strategyUpgrades = cached.StrategyUpg;
                        tacticUpgrades = cached.TacticUpg;
                        persistentUpgrades = cached.PersistentUpg;
                        hasAllPlayersUpgrade = cached.HasAllPlayers;
                        hasEnterpriseSpecialTrigger = cached.HasSpecialTrigger;
                        return;
                    }
                }
            }

            var def = definitions?.Characters?.FirstOrDefault(c => c != null && string.Equals(c.CardId, cardDefId, StringComparison.Ordinal))
                   ?? CharacterCardDatabase.Get(cardDefId);

            bool allModesSucceeded = false;
            if (effectRegistry != null && previewState != null)
            {
                allModesSucceeded = true;
                foreach (string mode in new[] { CharacterEffectModes.Strategy, CharacterEffectModes.Tactic })
                {
                    string abilityId = mode == CharacterEffectModes.Strategy
                        ? (def?.StrategyAbilityId ?? ("character." + cardDefId + ".strategy"))
                        : (def?.TacticAbilityId ?? ("character." + cardDefId + ".tactic"));
                    if (!effectRegistry.TryPreviewCharacterModeSpecs(previewState, playerId, cardInstanceId ?? string.Empty, abilityId, out _, out var imm, out var cln))
                    {
                        allModesSucceeded = false;
                        continue;
                    }

                    int immUpg = CountEnterpriseUpgradesInSpecs(imm, out bool immAll, playerId);
                    int clnUpg = CountEnterpriseUpgradesInSpecs(cln, out bool clnAll, playerId);
                    hasAllPlayersUpgrade |= immAll || clnAll;
                    if (ContainsEnterpriseSpecialSpec(imm) || ContainsEnterpriseSpecialSpec(cln))
                        hasEnterpriseSpecialTrigger = true;

                    bool isPersist = def?.PersistentModes?.Any(m => m != null && string.Equals(m.Mode, mode, StringComparison.OrdinalIgnoreCase)) == true;
                    if (isPersist && clnUpg > persistentUpgrades)
                        persistentUpgrades = clnUpg;

                    int totalModeUpg = immUpg + clnUpg;
                    if (mode == CharacterEffectModes.Strategy) strategyUpgrades = Math.Max(strategyUpgrades, totalModeUpg);
                    else tacticUpgrades = Math.Max(tacticUpgrades, totalModeUpg);
                }
            }

            if (canCache && allModesSucceeded)
            {
                lock (staticCacheLock)
                {
                    if (charUpgradeCapCache.Count >= 512) charUpgradeCapCache.Clear();
                    charUpgradeCapCache[cacheKey] = (strategyUpgrades, tacticUpgrades, persistentUpgrades, hasAllPlayersUpgrade, hasEnterpriseSpecialTrigger);
                }
            }
        }

        public int EstimateCityStyleSpecialUpgrades(
            GameState previewState,
            GameStateView view,
            int playerId,
            string cityStyleId)
        {
            if (string.IsNullOrEmpty(cityStyleId) || effectRegistry == null || previewState == null)
                return 0;

            bool canCache = view != null && !string.IsNullOrEmpty(view.GameId);
            string cacheKey = canCache
                ? $"{view.ContentPackHash ?? string.Empty}|{view.GameId}|{view.StateRevision}|{playerId}|{cityStyleId}"
                : string.Empty;
            if (canCache)
            {
                lock (staticCacheLock)
                {
                    if (styleUpgradeCapCache.TryGetValue(cacheKey, out int cached))
                        return cached;
                }
            }

            int bestUpg = 0;
            int checkedActions = 0;
            bool allActionsSucceeded = true;
            var decls = effectRegistry.GetAbilityDeclarationsForDefinition(cityStyleId);
            if (decls != null)
            {
                for (int i = 0; i < decls.Count; i++)
                {
                    var decl = decls[i];
                    if (decl?.Actions == null) continue;
                    for (int j = 0; j < decl.Actions.Count; j++)
                    {
                        var act = decl.Actions[j];
                        if (act == null || string.IsNullOrEmpty(act.ActionId)) continue;
                        checkedActions++;
                        var srcRef = new AbilitySourceRef
                        {
                            SourceKey = "ai-style-upg:" + cityStyleId,
                            AbilityId = decl.AbilityId ?? string.Empty,
                            DefinitionId = cityStyleId,
                            AuthorizedPlayerId = playerId
                        };
                        if (effectRegistry.TryPreviewAbilityActionSpecs(previewState, srcRef, act.ActionId, null, out _, out var body, out var after))
                        {
                            int u = CountEnterpriseUpgradesInSpecs(body, out _, playerId) + CountEnterpriseUpgradesInSpecs(after, out _, playerId);
                            if (u > bestUpg) bestUpg = u;
                        }
                        else
                        {
                            allActionsSucceeded = false;
                        }
                    }
                }
            }

            if (canCache && checkedActions > 0 && allActionsSucceeded)
            {
                lock (staticCacheLock)
                {
                    if (styleUpgradeCapCache.Count >= 256) styleUpgradeCapCache.Clear();
                    styleUpgradeCapCache[cacheKey] = bestUpg;
                }
            }
            return bestUpg;
        }

        public static int CountEnterpriseUpgradesInSpecs(IList<EffectSpec> specs, out bool hasAllPlayersUpgrade, int selfPlayerId = -1)
        {
            hasAllPlayersUpgrade = false;
            if (specs == null || specs.Count == 0) return 0;
            int total = 0;
            for (int i = 0; i < specs.Count; i++)
            {
                var sp = specs[i];
                if (sp == null) continue;
                string tid = sp.EffectTypeId ?? string.Empty;
                if (tid == LuaDomainEffectTypeIds.UpgradeEnterprise || tid == EnterpriseEffectExecutor.ChangeLevelTypeId)
                {
                    int targetPid = EffectSpecValuationAnalyzer.ResolveTargetPlayerArg(sp.NormalizedArguments, -1);
                    if (selfPlayerId > 0 && targetPid > 0 && targetPid != selfPlayerId)
                    {
                        // 仅给其他玩家升级不计入本人升级预算
                    }
                    else
                    {
                        int lv = ReadInt(sp.NormalizedArguments, "levels",
                            ReadInt(sp.NormalizedArguments, "levelDelta", 1));
                        if (lv > 0) total += lv;
                    }
                }
                else if (tid == EnterpriseDistinctUpgradeFlow.TypeId)
                {
                    int targetPid = EffectSpecValuationAnalyzer.ResolveTargetPlayerArg(sp.NormalizedArguments, -1);
                    if (!(selfPlayerId > 0 && targetPid > 0 && targetPid != selfPlayerId))
                    {
                        int cnt = ReadInt(sp.NormalizedArguments, "count", 1);
                        int lv = ReadInt(sp.NormalizedArguments, "levels", 1);
                        if (cnt > 0 && lv > 0) total += cnt * lv;
                    }
                }
                else if (tid == EnterpriseEffectExecutor.UpgradeAllPlayersTypeId)
                {
                    int lv = ReadInt(sp.NormalizedArguments, "levels", 1);
                    if (lv > 0)
                    {
                        total += lv;
                        hasAllPlayersUpgrade = true;
                    }
                }
                else if (tid == EnterpriseSpecialSelectionExecutor.UpgradeThenActivateTypeId)
                {
                    int targetPid = EffectSpecValuationAnalyzer.ResolveTargetPlayerArg(sp.NormalizedArguments, -1);
                    if (!(selfPlayerId > 0 && targetPid > 0 && targetPid != selfPlayerId))
                    {
                        int lv = ReadInt(sp.NormalizedArguments, "levels", 1);
                        if (lv > 0) total += lv;
                    }
                }

                if (sp.Children != null && sp.Children.Count > 0)
                {
                    total += CountEnterpriseUpgradesInSpecs(sp.Children, out bool chAll, selfPlayerId);
                    hasAllPlayersUpgrade |= chAll;
                }

                if (sp.NestedEffectGroups != null && sp.NestedEffectGroups.Count > 0)
                {
                    if (tid == LuaDomainEffectTypeIds.Choice || tid == "effect.choice")
                    {
                        int bestBranch = 0;
                        bool branchAll = false;
                        for (int g = 0; g < sp.NestedEffectGroups.Count; g++)
                        {
                            int bu = CountEnterpriseUpgradesInSpecs(sp.NestedEffectGroups[g], out bool ba, selfPlayerId);
                            if (bu > bestBranch) bestBranch = bu;
                            branchAll |= ba;
                        }
                        total += bestBranch;
                        hasAllPlayersUpgrade |= branchAll;
                    }
                    else if (tid == AllocationEffects.TypeId)
                    {
                        int totalExec = Math.Max(0, ReadInt(sp.NormalizedArguments, "totalExecutions", 1));
                        if (totalExec > 0)
                        {
                            var rowGains = new List<(int UpgPerExec, int MaxExec, bool AllFlag)>();
                            for (int g = 0; g < sp.NestedEffectGroups.Count; g++)
                            {
                                int rowUpg = CountEnterpriseUpgradesInSpecs(sp.NestedEffectGroups[g], out bool ra, selfPlayerId);
                                if (rowUpg <= 0) continue;
                                int rowCap = sp.AllocationOptions != null && g < sp.AllocationOptions.Count && sp.AllocationOptions[g] != null
                                    ? Math.Max(0, sp.AllocationOptions[g].MaxExecutions)
                                    : totalExec;
                                if (rowCap <= 0) continue;
                                rowCap = Math.Min(totalExec, rowCap);
                                rowGains.Add((rowUpg, rowCap, ra));
                            }
                            rowGains.Sort((a, b) => b.UpgPerExec.CompareTo(a.UpgPerExec));
                            int rem = totalExec;
                            for (int r = 0; r < rowGains.Count && rem > 0; r++)
                            {
                                int take = Math.Min(rem, rowGains[r].MaxExec);
                                total += take * rowGains[r].UpgPerExec;
                                if (take > 0 && rowGains[r].AllFlag) hasAllPlayersUpgrade = true;
                                rem -= take;
                            }
                        }
                    }
                    else
                    {
                        for (int g = 0; g < sp.NestedEffectGroups.Count; g++)
                        {
                            total += CountEnterpriseUpgradesInSpecs(sp.NestedEffectGroups[g], out bool ga, selfPlayerId);
                            hasAllPlayersUpgrade |= ga;
                        }
                    }
                }
            }
            return total;
        }

        public void InspectCharacterDeckCapabilities(
            GameState previewState,
            GameStateView view,
            int playerId,
            int round,
            ValueProfileService vp,
            string cardDefId,
            out bool isEarlyEconomyOrDeploy,
            out bool isHighGoldFinisher,
            out int goldTarget,
            out bool hasSelfRemoveSource,
            out double removeTriggerBonusPerUse,
            string profileFingerprint = null)
        {
            isEarlyEconomyOrDeploy = false;
            isHighGoldFinisher = false;
            goldTarget = 0;
            hasSelfRemoveSource = false;
            removeTriggerBonusPerUse = 0.0;
            if (string.IsNullOrEmpty(cardDefId)) return;

            var effVp = (vp ?? new ValueProfileService()).WithoutDynamicPricing();
            bool canCache = effectRegistry == null || previewState != null;
            string effFp = canCache
                ? (!string.IsNullOrEmpty(profileFingerprint)
                    ? profileFingerprint
                    : YC.AI.Config.BotConfigResolver.ComputeProfileFingerprint(effVp.Profile))
                : string.Empty;
            string capCacheKey = canCache
                ? ((view?.GameId ?? string.Empty) + "|" +
                   (view?.ContentPackHash ?? string.Empty) + "|" +
                   (view?.StateRevision ?? 0).ToString(CultureInfo.InvariantCulture) + "|" +
                   round.ToString(CultureInfo.InvariantCulture) + "|" +
                   playerId.ToString(CultureInfo.InvariantCulture) + "|" +
                   cardDefId + "|" +
                   effFp)
                : string.Empty;
            if (canCache)
            {
                lock (staticCacheLock)
                {
                    if (charDeckCapCache.TryGetValue(capCacheKey, out var cachedCap))
                    {
                        isEarlyEconomyOrDeploy = cachedCap.EarlyEco;
                        isHighGoldFinisher = cachedCap.HighGold;
                        goldTarget = cachedCap.GoldTarget;
                        hasSelfRemoveSource = cachedCap.SelfRemove;
                        removeTriggerBonusPerUse = cachedCap.RemoveBonus;
                        return;
                    }
                }
            }

            var def = definitions?.Characters?.FirstOrDefault(c => c != null && string.Equals(c.CardId, cardDefId, StringComparison.Ordinal))
                   ?? CharacterCardDatabase.Get(cardDefId);

            // 1. 检查两个模式的效果结构
            foreach (string mode in new[] { CharacterEffectModes.Strategy, CharacterEffectModes.Tactic })
            {
                string abId = mode == CharacterEffectModes.Strategy
                    ? (def?.StrategyAbilityId ?? ("character." + cardDefId + ".strategy"))
                    : (def?.TacticAbilityId ?? ("character." + cardDefId + ".tactic"));

                CandidateEffectSummary sum = null;
                IList<EffectSpec> allModeSpecs = null;
                if (effectRegistry != null && previewState != null &&
                    effectRegistry.TryPreviewCharacterModeSpecs(previewState, playerId, string.Empty, abId, out _, out var imm, out var cln))
                {
                    var merged = new List<EffectSpec>();
                    if (imm != null) merged.AddRange(imm);
                    if (cln != null) merged.AddRange(cln);
                    allModeSpecs = merged;
                    sum = specAnalyzer.AnalyzeSpecs(merged, view, playerId, round, effVp, cacheKey: "char_cap:" + abId, sourceDefinitionId: abId,
                        effectRegistry: effectRegistry, previewState: previewState, ignoreCurrentAffordability: true);
                }

                if (sum != null)
                {
                    if (sum.SelfDelta.RemoveOwnInfluenceCount > 0 || sum.SelfDelta.DelayedRemoveOwnInfluenceCount > 0)
                        hasSelfRemoveSource = true;

                    if ((sum.SelfDelta.GoldVoucher >= 3 || sum.SelfDelta.PlaceInfluenceCount >= 1 || sum.SelfDelta.Originium + sum.SelfDelta.OriginiumShard + sum.SelfDelta.Iron >= 2) &&
                        sum.SelfDelta.GoldVoucher >= 0)
                        isEarlyEconomyOrDeploy = true;

                    int goldCost = 0;
                    if (allModeSpecs != null)
                    {
                        goldCost = ExtractMaxGoldConditionCost(allModeSpecs);
                    }
                    else if (sum.SelfDelta.GoldVoucher < 0)
                    {
                        goldCost = -sum.SelfDelta.GoldVoucher;
                    }

                    if (goldCost >= 8 && (sum.SelfDelta.PureOriginium > 0 || sum.SelfDelta.Score > 0 || (allModeSpecs != null && ContainsAnyScoreOrBuild(allModeSpecs))))
                    {
                        isHighGoldFinisher = true;
                        goldTarget = Math.Max(goldTarget, goldCost);
                    }
                }
            }

            // 2. 检查作为持续事件订阅者时是否响应 InfluenceRemoved / InfluenceReplaced
            if (effectRegistry != null)
            {
                var decls = effectRegistry.GetAbilityDeclarationsForDefinition(cardDefId);
                foreach (var decl in decls)
                {
                    if (decl?.ObservedEvents == null) continue;
                    bool listensRemove = decl.ObservedEvents.Contains(InfluenceEventTypeIds.InfluenceRemoved) ||
                                         decl.ObservedEvents.Contains(InfluenceEventTypeIds.InfluenceReplaced);
                    if (!listensRemove) continue;

                    double placeRef = effVp.GetEffectReferenceValue("influence.place");
                    double bonus = 0.0;
                    if (previewState != null && !string.IsNullOrEmpty(decl.HandlerRef) &&
                        effectRegistry.TryPreviewAbilitySourceHandlerSpecs(previewState, decl.AbilityId, playerId, string.Empty, decl.ActiveFaceId, out var handlerSpecs) &&
                        handlerSpecs != null && handlerSpecs.Count > 0)
                    {
                        var hSum = specAnalyzer.AnalyzeSpecs(handlerSpecs, view, playerId, round, effVp, cacheKey: "trig_rem:" + decl.AbilityId,
                            effectRegistry: effectRegistry, previewState: previewState, ignoreCurrentAffordability: true);
                        double net = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(hSum, effVp, view, playerId, round);
                        if (net > 0.0)
                        {
                            bonus = Math.Min(placeRef, net * 0.7);
                        }
                        else if (hSum.SelfDelta.PlaceInfluenceCount > 0)
                        {
                            bonus = placeRef * 0.7;
                        }
                    }
                    else if (decl.Actions != null && decl.Actions.Count > 0 && previewState != null)
                    {
                        // 持续牌积累标记后再靠 action 兑现（如多萝西计谋积累标记换放置影响力）
                        foreach (var act in decl.Actions)
                        {
                            var srcRef = new AbilitySourceRef { AbilityId = decl.AbilityId, DefinitionId = decl.DefinitionId, AuthorizedPlayerId = playerId };
                            if (effectRegistry.TryPreviewAbilityActionSpecs(previewState, srcRef, act.ActionId, null, out var c, out var b, out var a))
                            {
                                var all = new List<EffectSpec>();
                                if (c != null) all.AddRange(c);
                                if (b != null) all.AddRange(b);
                                if (a != null) all.AddRange(a);
                                var actSum = specAnalyzer.AnalyzeSpecs(all, view, playerId, round, effVp, cacheKey: "trig_act:" + act.ActionId,
                                    effectRegistry: effectRegistry, previewState: previewState, ignoreCurrentAffordability: true);
                                if (actSum.SelfDelta.PlaceInfluenceCount > 0)
                                {
                                    bonus = Math.Max(bonus, placeRef * 0.5);
                                }
                            }
                        }
                    }
                    removeTriggerBonusPerUse = Math.Max(removeTriggerBonusPerUse, bonus);
                }

                // 2b. 检查角色持续模式（CharacterCardLuaCatalog 注册在 Abilities 上的 InfluenceRemoved / InfluenceReplaced，如多萝西计谋）
                string tacticAbId = def?.TacticAbilityId ?? (cardDefId + ".tactic");
                string stratAbId = def?.StrategyAbilityId ?? (cardDefId + ".strategy");
                foreach (string charAbId in new[] { tacticAbId, stratAbId })
                {
                    if (string.IsNullOrEmpty(charAbId)) continue;
                    bool charListensRemove =
                        effectRegistry.HasCharacterPersistentEventObserver(charAbId, InfluenceEventTypeIds.InfluenceRemoved) ||
                        effectRegistry.HasCharacterPersistentEventObserver(charAbId, InfluenceEventTypeIds.InfluenceReplaced);
                    if (!charListensRemove) continue;

                    double placeRef = effVp.GetEffectReferenceValue("influence.place");
                    var ftObs = effVp.Profile?.FormulaTuning;
                    double obsBaseR = ftObs?.RemoveOwnObserverBaseRatio ?? 0.52;
                    double obsClnR = ftObs?.RemoveOwnObserverCleanupNetRatio ?? 0.55;
                    double charBonus = placeRef * obsBaseR;
                    if (previewState != null &&
                        effectRegistry.TryPreviewCharacterModeSpecs(previewState, playerId, string.Empty, charAbId, out _, out _, out var charClnSpecs) &&
                        charClnSpecs != null && charClnSpecs.Count > 0)
                    {
                        var clnSum = specAnalyzer.AnalyzeSpecs(charClnSpecs, view, playerId, round, effVp, isCleanupContext: true,
                            cacheKey: "trig_char_cln:" + charAbId, effectRegistry: effectRegistry, previewState: previewState, ignoreCurrentAffordability: true);
                        double clnNet = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(clnSum, effVp, view, playerId, round);
                        if (clnSum.SelfDelta.PlaceInfluenceCount > 0)
                        {
                            charBonus = Math.Max(charBonus, placeRef * obsBaseR);
                        }
                        else if (clnNet > 0.0)
                        {
                            charBonus = Math.Max(charBonus, Math.Min(placeRef, clnNet * obsClnR));
                        }
                    }
                    removeTriggerBonusPerUse = Math.Max(removeTriggerBonusPerUse, charBonus);
                }
            }

            if (canCache)
            {
                lock (staticCacheLock)
                {
                    if (charDeckCapCache.Count >= 512)
                        charDeckCapCache.Clear();
                    charDeckCapCache[capCacheKey] = (isEarlyEconomyOrDeploy, isHighGoldFinisher, goldTarget, hasSelfRemoveSource, removeTriggerBonusPerUse);
                }
            }
        }

        public bool HasActivePaymentSubstitution(GameStateView view, int playerId)
        {
            if (view?.ItemZones?.Zones == null || view.ItemZones.Items == null || playerId <= 0)
                return false;

            var activeModZones = new HashSet<string>(
                view.ItemZones.Zones
                    .Where(z => z?.Zone != null &&
                                (z.Zone.TemplateId == "core.zone.character_persistent" ||
                                 z.Zone.TemplateId == "core.zone.player_rewards" ||
                                 z.Zone.TemplateId == "core.zone.entrepreneur_active" ||
                                 z.Zone.TemplateId == "core.zone.entrepreneur_cards"))
                    .Select(z => z.Zone.ZoneId),
                StringComparer.Ordinal);
            if (activeModZones.Count == 0) return false;

            foreach (var item in view.ItemZones.Items)
            {
                if (item == null || !activeModZones.Contains(item.ZoneId)) continue;
                if (item.ControllerSubject == null ||
                    item.ControllerSubject.Kind != ItemSubjectKind.Player ||
                    item.ControllerSubject.PlayerId != playerId)
                    continue;

                if (string.IsNullOrEmpty(item.DefinitionId)) continue;

                if (effectRegistry != null)
                {
                    var decls = effectRegistry.GetAbilityDeclarationsForDefinition(item.DefinitionId);
                    foreach (var d in decls)
                    {
                        if (d?.QueryKinds != null && d.QueryKinds.Contains(ResourcePaymentSourceService.QueryKind))
                            return true;
                    }
                }
                else
                {
                    // 无 EffectRegistry 时查定义中的 RuleQuery 声明
                    if (definitions?.AbilitySources != null &&
                        definitions.AbilitySources.Any(d =>
                            d != null &&
                            string.Equals(d.DefinitionId, item.DefinitionId, StringComparison.Ordinal) &&
                            d.QueryKinds != null &&
                            d.QueryKinds.Contains(ResourcePaymentSourceService.QueryKind)))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        public EntrepreneurCapabilityFeatures InspectEntrepreneur(
            GameState previewState,
            GameStateView view,
            int playerId,
            string entrepreneurDefId,
            ValueProfileService vp)
        {
            var feat = new EntrepreneurCapabilityFeatures { DefinitionId = entrepreneurDefId ?? string.Empty };
            if (string.IsNullOrEmpty(entrepreneurDefId)) return feat;

            var entDef = definitions?.Entrepreneurs?.FirstOrDefault(e => e != null && string.Equals(e.DefinitionId, entrepreneurDefId, StringComparison.Ordinal));
            var effVp = (vp ?? new ValueProfileService()).WithoutDynamicPricing();
            int round = Math.Max(1, view?.Round ?? 1);

            var entPlayer = view?.Entrepreneurs?.Players?.FirstOrDefault(p => p != null && p.PlayerId == playerId);
            var activeFaceIds = new HashSet<string>(StringComparer.Ordinal);
            if (entPlayer?.RoundSlots != null)
            {
                foreach (var sl in entPlayer.RoundSlots)
                {
                    if (sl == null) continue;
                    if (!string.IsNullOrEmpty(sl.ActiveFaceId)) activeFaceIds.Add(sl.ActiveFaceId);
                    if (!string.IsNullOrEmpty(sl.SelectedCandidateId)) activeFaceIds.Add(sl.SelectedCandidateId);
                }
            }
            if (view?.ItemZones?.Zones != null && view.ItemZones.Items != null)
            {
                var entCardZones = new HashSet<string>(
                    view.ItemZones.Zones
                        .Where(z => z?.Zone != null && z.Zone.OwnerPlayerId == playerId &&
                                    (z.Zone.TemplateId == "core.zone.entrepreneur_cards" ||
                                     z.Zone.TemplateId == "core.zone.entrepreneur_active"))
                        .Select(z => z.Zone.ZoneId),
                    StringComparer.Ordinal);
                if (entCardZones.Count > 0)
                {
                    foreach (var it in view.ItemZones.Items)
                    {
                        if (it == null || !entCardZones.Contains(it.ZoneId)) continue;
                        string af = it.LocalState?.Properties?.FirstOrDefault(p => p.Name == "activeFaceId")?.Value?.StringValue ?? string.Empty;
                        if (!string.IsNullOrEmpty(af)) activeFaceIds.Add(af);
                        if (!string.IsNullOrEmpty(it.DefinitionId)) activeFaceIds.Add(it.DefinitionId);
                    }
                }
            }

            bool IsFaceActive(string faceId, string defId)
            {
                if (!string.IsNullOrEmpty(faceId) &&
                    (activeFaceIds.Contains(faceId) ||
                     activeFaceIds.Any(a => a.EndsWith(":" + faceId, StringComparison.Ordinal))))
                {
                    return true;
                }
                if (string.IsNullOrEmpty(faceId) && !string.IsNullOrEmpty(defId) && activeFaceIds.Contains(defId))
                    return true;
                return false;
            }

            if (entDef != null)
            {
                // 1. 组件识别：载体蓄能指示物 / 自定义非标准影响力指示物
                bool componentHasCarrier = false;
                if (entDef.Components != null)
                {
                    foreach (var comp in entDef.Components)
                    {
                        if (comp == null || string.IsNullOrEmpty(comp.TypeId)) continue;
                        if (string.Equals(comp.DestinationRole, "ability_card", StringComparison.Ordinal) ||
                            !string.IsNullOrEmpty(comp.CarrierLocalZoneId))
                        {
                            componentHasCarrier = true;
                        }
                        if (!string.Equals(comp.TypeId, "core.player_marker", StringComparison.Ordinal) &&
                            (BuiltInItemTypes.HasOperationProfile(comp.TypeId, "core.influence_cube") ||
                             string.Equals(comp.DestinationRole, "supply", StringComparison.Ordinal)))
                        {
                            feat.CustomInfluenceTokenTypeId = comp.TypeId;
                        }
                    }
                }

                // 检查已实例化 ItemZones 中是否存在属于该玩家且可放置影响力的非标准 Token（例如 P09 帮派标记）
                if (view?.ItemZones?.Items != null)
                {
                    foreach (var it in view.ItemZones.Items)
                    {
                        if (it != null &&
                            it.OwnerSubject?.PlayerId == playerId &&
                            !string.IsNullOrEmpty(it.TypeId) &&
                            !string.Equals(it.TypeId, "core.player_marker", StringComparison.Ordinal) &&
                            BuiltInItemTypes.HasOperationProfile(it.TypeId, "core.influence_cube"))
                        {
                            feat.CustomInfluenceTokenTypeId = it.TypeId;
                            break;
                        }
                    }
                }

                // 统计企业家主体卡载体上的当前指示物数量（分别供给 A01 指令 / D09 声望 / T09 保管标记）
                if (!string.IsNullOrEmpty(entPlayer?.AbilityItemId) &&
                    view?.ItemZones?.Zones != null && view.ItemZones.Items != null)
                {
                    var carrierZoneIds = new HashSet<string>(
                        view.ItemZones.Zones
                            .Where(z => z?.Zone != null && z.Zone.ParentKind == ZoneParentKind.Item && z.Zone.ParentId == entPlayer.AbilityItemId)
                            .Select(z => z.Zone.ZoneId),
                        StringComparer.Ordinal);
                    if (carrierZoneIds.Count > 0)
                    {
                        feat.CurrentCarrierTokenCount = view.ItemZones.Items.Count(i => i != null && carrierZoneIds.Contains(i.ZoneId));
                    }
                }

                // 2. 扫描主体与回合抉择面的结构声明，彻底拆分 A01 / D09 / T09 / P09 / M13 五类引擎
                bool listensInfluenceRemoval = false;
                bool usesFacilityTransfer = false;
                bool baseHasCharCoverLoad = false;
                bool baseHasCleanupLoad = false;
                bool baseHasRemovalStore = false;
                bool baseHasCleanupTransfer = false;
                bool baseHasFinalCheck = false;
                int countedQuickSpecialActions = 0;

                if (effectRegistry != null)
                {
                    foreach (var d in effectRegistry.GetAbilityDeclarationsForDefinition(entrepreneurDefId))
                    {
                        if (d == null) continue;
                        if (d.ObservedEvents != null &&
                            d.ObservedEvents.Contains(InfluenceEventTypeIds.InfluenceRemoved))
                        {
                            listensInfluenceRemoval = true;
                        }
                        if (d.QueryKinds != null &&
                            (d.QueryKinds.Contains("facility.build.slot.v1") ||
                             d.QueryKinds.Contains("facility.build.sources.v1")))
                        {
                            usesFacilityTransfer = true;
                        }
                        bool hasLoad = d.AllowedOperations != null && d.AllowedOperations.Any(op => !string.IsNullOrEmpty(op) && op.StartsWith("carrier.load:", StringComparison.Ordinal));
                        bool hasStore = d.AllowedOperations != null && d.AllowedOperations.Any(op => !string.IsNullOrEmpty(op) && op.StartsWith("carrier.store:", StringComparison.Ordinal));
                        bool hasTransfer = d.AllowedOperations != null && d.AllowedOperations.Any(op => !string.IsNullOrEmpty(op) && op.StartsWith("carrier.transfer.original_supply:", StringComparison.Ordinal));
                        if (hasLoad && d.ObservedEvents != null && d.ObservedEvents.Contains("CharacterCoverCompleted"))
                            baseHasCharCoverLoad = true;
                        if (hasLoad && string.Equals(d.Kind, "cleanup", StringComparison.OrdinalIgnoreCase))
                            baseHasCleanupLoad = true;
                        if (hasStore && d.ObservedEvents != null && d.ObservedEvents.Contains(InfluenceEventTypeIds.InfluenceRemoved))
                            baseHasRemovalStore = true;
                        if (hasTransfer && string.Equals(d.Kind, "cleanup", StringComparison.OrdinalIgnoreCase))
                            baseHasCleanupTransfer = true;
                        if (d.ObservedEvents != null && d.ObservedEvents.Contains("FinalScoringStarted"))
                            baseHasFinalCheck = true;
                        if ((string.Equals(d.Kind, "quick", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(d.Kind, "special", StringComparison.OrdinalIgnoreCase)) &&
                            d.Actions != null)
                        {
                            countedQuickSpecialActions += d.Actions.Count;
                        }
                    }

                    bool anyDualModeTactic = false;
                    var seenActiveDeclIds = new HashSet<string>(StringComparer.Ordinal);
                    if (entDef.RoundGroups != null)
                    {
                        foreach (var grp in entDef.RoundGroups)
                        {
                            if (grp?.Candidates == null) continue;
                            foreach (var cand in grp.Candidates)
                            {
                                if (cand == null || string.IsNullOrEmpty(cand.EntityDefinitionId)) continue;
                                foreach (var d in effectRegistry.GetAbilityDeclarationsForDefinition(cand.EntityDefinitionId))
                                {
                                    if (d == null) continue;
                                    if (d.QueryKinds != null &&
                                        (d.QueryKinds.Contains("facility.build.slot.v1") ||
                                         d.QueryKinds.Contains("facility.build.sources.v1")))
                                    {
                                        usesFacilityTransfer = true;
                                    }
                                    if (d.ObservedEvents != null &&
                                        (d.ObservedEvents.Contains(InfluenceEventTypeIds.InfluenceRemoved) ||
                                         d.ObservedEvents.Contains(InfluenceEventTypeIds.InfluenceReplaced)))
                                    {
                                        listensInfluenceRemoval = true;
                                    }
                                    if (d.Actions != null && d.Actions.Count >= 2 &&
                                        d.Actions.Any(a => a != null && !string.IsNullOrEmpty(a.ActionId) && a.ActionId.EndsWith(".quick", StringComparison.OrdinalIgnoreCase)) &&
                                        d.Actions.Any(a => a != null && !string.IsNullOrEmpty(a.ActionId) && a.ActionId.EndsWith(".special", StringComparison.OrdinalIgnoreCase)))
                                    {
                                        anyDualModeTactic = true;
                                    }
                                    if (!string.IsNullOrEmpty(d.ActiveFaceId) && !string.IsNullOrEmpty(cand.FaceId) &&
                                        !string.Equals(d.ActiveFaceId, cand.FaceId, StringComparison.Ordinal))
                                    {
                                        continue;
                                    }

                                    bool faceActive = IsFaceActive(cand.FaceId, cand.EntityDefinitionId);
                                    if (!faceActive) continue;

                                    string declKey = (d.AbilityId ?? string.Empty) + "|" + (d.ActiveFaceId ?? cand.FaceId ?? string.Empty);
                                    if (!seenActiveDeclIds.Add(declKey)) continue;

                                    if ((string.Equals(d.Kind, "quick", StringComparison.OrdinalIgnoreCase) ||
                                         string.Equals(d.Kind, "special", StringComparison.OrdinalIgnoreCase)) &&
                                        d.Actions != null)
                                    {
                                        countedQuickSpecialActions += d.Actions.Count;
                                    }

                                    if (d.Actions != null && previewState != null)
                                    {
                                        foreach (var act in d.Actions)
                                        {
                                            var sref = new AbilitySourceRef
                                            {
                                                AbilityId = d.AbilityId,
                                                DefinitionId = d.DefinitionId,
                                                ActiveFaceId = d.ActiveFaceId,
                                                AuthorizedPlayerId = playerId
                                            };
                                            if (effectRegistry.TryPreviewAbilityActionSpecs(previewState, sref, act.ActionId, null, out var c, out var b, out var a))
                                            {
                                                var merged = new List<EffectSpec>();
                                                if (c != null) merged.AddRange(c);
                                                if (b != null) merged.AddRange(b);
                                                if (a != null) merged.AddRange(a);
                                                if (ContainsFacilityBlueprintSpec(merged)) usesFacilityTransfer = true;
                                                if (d.Kind == "cleanup" && c != null && b != null && ContainsCarrierSpendDiscount(c, b))
                                                {
                                                    feat.HasActiveTokenDiscount = true;
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }

                    feat.HasTacticalCommandEngine = baseHasCharCoverLoad || anyDualModeTactic;
                    feat.HasInfluenceMajorityFinalCheck = baseHasFinalCheck && feat.HasTacticalCommandEngine;
                    feat.HasPrestigeInvestmentEngine = baseHasCleanupLoad && !feat.HasTacticalCommandEngine;
                    feat.HasRemovalStorageEngine = baseHasRemovalStore && baseHasCleanupTransfer &&
                                                   !feat.HasPrestigeInvestmentEngine && !feat.HasTacticalCommandEngine;
                    if (!feat.HasPrestigeInvestmentEngine && !feat.HasTacticalCommandEngine && !feat.HasRemovalStorageEngine && componentHasCarrier)
                    {
                        feat.HasPrestigeInvestmentEngine = true;
                    }
                    feat.HasCarrierTokenEngine = feat.HasPrestigeInvestmentEngine;
                    feat.HasCustomInfluenceRecycleLoop = !string.IsNullOrEmpty(feat.CustomInfluenceTokenTypeId) && listensInfluenceRemoval;
                    feat.HasFacilityStackCarrier = usesFacilityTransfer;
                    feat.ActiveEntrepreneurActionCount = countedQuickSpecialActions;

                    // 3. 扫描已激活回合面，提取五位企业家各自的阶段细化状态（兼容 DIY 结构化声明）
                    if (entDef.RoundGroups != null)
                    {
                        int goldReserve = 4;
                        int basicReserve = 0;
                        int prestigeGain = 1;

                        foreach (var grp in entDef.RoundGroups)
                        {
                            if (grp?.Candidates == null) continue;
                            foreach (var cand in grp.Candidates)
                            {
                                if (cand == null) continue;
                                if (!IsFaceActive(cand.FaceId, cand.EntityDefinitionId)) continue;
                                string faceId = cand.FaceId ?? string.Empty;
                                var decls = !string.IsNullOrEmpty(cand.EntityDefinitionId)
                                    ? effectRegistry.GetAbilityDeclarationsForDefinition(cand.EntityDefinitionId)
                                        .Where(d => d != null && (string.IsNullOrEmpty(faceId) || string.IsNullOrEmpty(d.ActiveFaceId) || string.Equals(d.ActiveFaceId, faceId, StringComparison.Ordinal)))
                                        .ToList()
                                    : new List<AbilitySourceDeclaration>();

                                if (feat.HasTacticalCommandEngine)
                                {
                                    if (decls.Any(d => string.Equals(d.Kind, "cleanup", StringComparison.OrdinalIgnoreCase)))
                                        feat.HasCleanupTacticReplay = true;
                                }
                                if (feat.HasPrestigeInvestmentEngine)
                                {
                                    if (decls.Any(d => string.Equals(d.Kind, "quick", StringComparison.OrdinalIgnoreCase) && d.Actions != null && d.Actions.Count > 0))
                                        feat.HasQuickInvestmentAction = true;
                                    if (string.Equals(faceId, "D01", StringComparison.Ordinal)) goldReserve -= 2;
                                    else if (string.Equals(faceId, "D03", StringComparison.Ordinal)) { goldReserve += 4; prestigeGain += 2; }
                                    else if (string.Equals(faceId, "D04", StringComparison.Ordinal)) { basicReserve += 1; prestigeGain += 1; }
                                    else if (string.Equals(faceId, "D05", StringComparison.Ordinal)) { basicReserve += 1; feat.HasActiveTokenDiscount = true; }
                                    else if (string.Equals(faceId, "D06", StringComparison.Ordinal)) { goldReserve += 4; prestigeGain += 1; }
                                }
                                if (feat.HasRemovalStorageEngine)
                                {
                                    if (string.Equals(faceId, "T01", StringComparison.Ordinal))
                                        feat.HasPureOriginiumFinalBonus = true;
                                    else if (string.Equals(faceId, "T02", StringComparison.Ordinal))
                                        feat.HasRegionControlFinalBonus = true;
                                    else if (previewState != null)
                                    {
                                        foreach (var d in decls.Where(d => d.ObservedEvents != null && d.ObservedEvents.Contains("FinalScoringStarted")))
                                        {
                                            if (effectRegistry.TryPreviewStructuredValuation(previewState, playerId, d.AbilityId, out var pv, activeFaceId: d.ActiveFaceId))
                                            {
                                                var pvSum = specAnalyzer.AnalyzePreviewNode(pv, view, playerId, round, effVp, ignoreCurrentAffordability: true);
                                                if (pvSum.SelfDelta.PureOriginium > 0) feat.HasPureOriginiumFinalBonus = true;
                                            }
                                        }
                                    }
                                }
                                if (feat.HasCustomInfluenceRecycleLoop)
                                {
                                    if (decls.Any(d => string.Equals(d.Kind, "quick", StringComparison.OrdinalIgnoreCase) && grp.RoundNumber >= 5 && d.Actions != null && d.Actions.Count > 0))
                                        feat.HasGangHarvestAction = true;
                                    if (string.Equals(faceId, "P07", StringComparison.Ordinal) ||
                                        (grp.RoundNumber >= 7 && decls.Any(d => d.QueryKinds != null && d.QueryKinds.Contains("scoringModifiers.v1") &&
                                            (d.ObservedEvents == null || !d.ObservedEvents.Contains("FinalScoringStarted")))))
                                    {
                                        feat.HasGangResourceEndgameOverride = true;
                                    }
                                    if (string.Equals(faceId, "P05", StringComparison.Ordinal) ||
                                        string.Equals(faceId, "P08", StringComparison.Ordinal) ||
                                        decls.Any(d => d.ObservedEvents != null && d.ObservedEvents.Contains("FinalScoringStarted")))
                                    {
                                        feat.HasGangRegionScoringBonus = true;
                                    }
                                }
                                if (feat.HasFacilityStackCarrier)
                                {
                                    if (string.Equals(faceId, "M08", StringComparison.Ordinal))
                                        feat.PreferTallSingleStack = true;
                                    else if (string.Equals(faceId, "M07", StringComparison.Ordinal))
                                        feat.PreferWideMultipleStacks = true;
                                }
                            }
                        }

                        if (feat.HasPrestigeInvestmentEngine)
                        {
                            feat.CleanupInvestmentGoldReserve = Math.Max(2, Math.Min(12, goldReserve));
                            feat.CleanupInvestmentBasicReserve = Math.Max(0, basicReserve);
                            feat.PrestigeGainPerInvestment = Math.Max(1, prestigeGain);
                        }
                    }
                }
                else
                {
                    feat.HasPrestigeInvestmentEngine = componentHasCarrier;
                    feat.HasCarrierTokenEngine = componentHasCarrier;
                    feat.HasCustomInfluenceRecycleLoop = !string.IsNullOrEmpty(feat.CustomInfluenceTokenTypeId);
                }
            }

            return feat;
        }

        public double EvaluateEntrepreneurFaceSynergyScore(
            GameState previewState,
            GameStateView view,
            int playerId,
            int round,
            string faceDefId,
            string faceId,
            ValueProfileService vp,
            out CandidateEffectSummary analyzedSummary)
        {
            analyzedSummary = new CandidateEffectSummary
            {
                SourceCategory = EntrepreneurFlow.FaceInteraction,
                SourceDefinitionId = faceDefId ?? faceId ?? string.Empty
            };
            if (effectRegistry == null || previewState == null) return 0.0;

            var effVp = (vp ?? new ValueProfileService()).WithoutDynamicPricing();
            var decls = new List<AbilitySourceDeclaration>();
            if (!string.IsNullOrEmpty(faceDefId))
                decls.AddRange(effectRegistry.GetAbilityDeclarationsForDefinition(faceDefId));
            if (decls.Count == 0 && !string.IsNullOrEmpty(faceId))
            {
                decls.AddRange(effectRegistry.GetAllAbilityDeclarationsSummary()
                    .Where(d => d != null &&
                                (string.Equals(d.ActiveFaceId, faceId, StringComparison.Ordinal) ||
                                 string.Equals(d.DefinitionId, faceId, StringComparison.Ordinal))));
            }

            bool anyQuantified = false;
            var previewedKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var d in decls)
            {
                if (d == null) continue;
                if (!string.IsNullOrEmpty(faceId) && !string.IsNullOrEmpty(d.ActiveFaceId) &&
                    !string.Equals(d.ActiveFaceId, faceId, StringComparison.Ordinal))
                    continue;
                if (!string.IsNullOrEmpty(d.AbilityId) && previewedKeys.Add(d.AbilityId) &&
                    effectRegistry.TryPreviewStructuredValuation(previewState, playerId, d.AbilityId, out var declPreview, activeFaceId: d.ActiveFaceId))
                {
                    var ps = specAnalyzer.AnalyzePreviewNode(
                        declPreview,
                        view,
                        playerId,
                        round,
                        effVp,
                        isCleanupContext: string.Equals(d.Kind, "cleanup", StringComparison.OrdinalIgnoreCase),
                        cacheKey: "ent_face_vp:" + d.AbilityId + ":" + (d.ActiveFaceId ?? string.Empty),
                        sourceCategory: EntrepreneurFlow.FaceInteraction,
                        sourceDefinitionId: d.AbilityId,
                        effectRegistry: effectRegistry,
                        previewState: previewState,
                        ignoreCurrentAffordability: true);
                    EffectSpecValuationAnalyzer.MergeSummary(analyzedSummary, ps);
                    if (ps.CoverageLevel != ValuationCoverageLevel.Uncovered) anyQuantified = true;
                }
                else if (effectRegistry.TryPreviewAbilitySourceHandlerSpecs(previewState, d.AbilityId, playerId, string.Empty, d.ActiveFaceId, out var hSpecs) &&
                    hSpecs != null && hSpecs.Count > 0)
                {
                    var hs = specAnalyzer.AnalyzeSpecs(hSpecs, view, playerId, round, effVp, cacheKey: "ent_face_h:" + d.AbilityId,
                        effectRegistry: effectRegistry, previewState: previewState);
                    EffectSpecValuationAnalyzer.MergeSummary(analyzedSummary, hs);
                    if (hs.CoverageLevel != ValuationCoverageLevel.Uncovered) anyQuantified = true;
                }
                if (d.Actions != null)
                {
                    foreach (var act in d.Actions)
                    {
                        if (!string.IsNullOrEmpty(act.ActionId) && previewedKeys.Add(act.ActionId) &&
                            effectRegistry.TryPreviewStructuredValuation(previewState, playerId, act.ActionId, out var actPreview, activeFaceId: d.ActiveFaceId))
                        {
                            var aps = specAnalyzer.AnalyzePreviewNode(
                                actPreview,
                                view,
                                playerId,
                                round,
                                effVp,
                                cacheKey: "ent_face_avp:" + act.ActionId,
                                sourceCategory: EntrepreneurFlow.FaceInteraction,
                                sourceDefinitionId: act.ActionId,
                                effectRegistry: effectRegistry,
                                previewState: previewState,
                                ignoreCurrentAffordability: true);
                            EffectSpecValuationAnalyzer.MergeSummary(analyzedSummary, aps);
                            if (aps.CoverageLevel != ValuationCoverageLevel.Uncovered) anyQuantified = true;
                            continue;
                        }
                        var sref = new AbilitySourceRef { AbilityId = d.AbilityId, DefinitionId = d.DefinitionId, ActiveFaceId = d.ActiveFaceId, AuthorizedPlayerId = playerId };
                        if (effectRegistry.TryPreviewAbilityActionSpecs(previewState, sref, act.ActionId, null, out var c, out var b, out var a))
                        {
                            var merged = new List<EffectSpec>();
                            if (c != null) merged.AddRange(c);
                            if (b != null) merged.AddRange(b);
                            if (a != null) merged.AddRange(a);
                            if (merged.Count > 0)
                            {
                                var actSum = specAnalyzer.AnalyzeSpecs(merged, view, playerId, round, effVp, cacheKey: "ent_face_a:" + act.ActionId,
                                    effectRegistry: effectRegistry, previewState: previewState);
                                EffectSpecValuationAnalyzer.MergeSummary(analyzedSummary, actSum);
                                if (actSum.CoverageLevel != ValuationCoverageLevel.Uncovered) anyQuantified = true;
                            }
                        }
                    }
                }
                // 结构化被动触发协同：例如观察移除影响力、终局计分倍率提升、资源支付替代、免扣采/异地迁城与替身投放
                var ftFace = effVp.Profile?.FormulaTuning ?? new TacticalFormulaParams();
                if (d.ObservedEvents != null &&
                    (d.ObservedEvents.Contains(InfluenceEventTypeIds.InfluenceRemoved) || d.ObservedEvents.Contains(InfluenceEventTypeIds.InfluenceReplaced)))
                {
                    double synScale = effVp.Profile?.ActiveEntrepreneurTuning?.RoundFaceSynergyScale ?? 1.0;
                    analyzedSummary.MechanismScoreBonus += ftFace.EntrepreneurFaceRemoveObserverBonus * synScale;
                    anyQuantified = true;
                }
                if (d.QueryKinds != null)
                {
                    if (d.QueryKinds.Contains("scoringModifiers.v1"))
                    {
                        analyzedSummary.MechanismScoreBonus += ftFace.EntrepreneurFaceScoringModBonus;
                        anyQuantified = true;
                    }
                    if (d.QueryKinds.Contains("collection_free_locations.v1"))
                    {
                        analyzedSummary.MechanismScoreBonus += ftFace.EntrepreneurFaceFreeCollectBonus;
                        anyQuantified = true;
                    }
                    if (d.QueryKinds.Contains("city_destination.v1"))
                    {
                        analyzedSummary.MechanismScoreBonus += ftFace.EntrepreneurFaceCityDestBonus;
                        anyQuantified = true;
                    }
                }
            }
            if (!anyQuantified && !string.IsNullOrEmpty(faceId) &&
                effectRegistry.TryPreviewStructuredValuation(previewState, playerId, faceId, out var directFacePreview, activeFaceId: faceId))
            {
                var dps = specAnalyzer.AnalyzePreviewNode(
                    directFacePreview,
                    view,
                    playerId,
                    round,
                    effVp,
                    cacheKey: "ent_face_direct_vp:" + faceId,
                    sourceCategory: EntrepreneurFlow.FaceInteraction,
                    sourceDefinitionId: faceId,
                    effectRegistry: effectRegistry,
                    previewState: previewState,
                    ignoreCurrentAffordability: true);
                EffectSpecValuationAnalyzer.MergeSummary(analyzedSummary, dps);
                if (dps.CoverageLevel != ValuationCoverageLevel.Uncovered) anyQuantified = true;
            }

            if (!string.IsNullOrEmpty(faceDefId) &&
                faceDefId.StartsWith("entrepreneur.round.P.", StringComparison.Ordinal) &&
                analyzedSummary.SelfDelta.RemoveOwnInfluenceCount > 0)
            {
                // 保罗替身棋子离场后自动在城市补充普通棋子（抵消 P01/P02 自我移除的影响力净损）
                double gangRefund = effVp.Profile?.FormulaTuning?.EntrepreneurGangReplaceRefundUnit ?? 9.50;
                analyzedSummary.MechanismScoreBonus += gangRefund * analyzedSummary.SelfDelta.RemoveOwnInfluenceCount;
                anyQuantified = true;
            }

            if (anyQuantified)
                analyzedSummary.CoverageLevel = ValuationCoverageLevel.Full;

            return EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(analyzedSummary, effVp, view, playerId, round);
        }

        public bool HasActiveEndgameScoringModifier(GameStateView view, int playerId)
        {
            if (view?.ItemZones?.Zones == null || view.ItemZones.Items == null || playerId <= 0)
                return false;

            var activeZones = new HashSet<string>(
                view.ItemZones.Zones
                    .Where(z => z?.Zone != null &&
                                (z.Zone.TemplateId == "core.zone.entrepreneur_active" ||
                                 z.Zone.TemplateId == "core.zone.player_rewards" ||
                                 z.Zone.TemplateId == "core.zone.character_persistent"))
                    .Select(z => z.Zone.ZoneId),
                StringComparer.Ordinal);

            var fallbackDecls = effectRegistry == null ? definitions?.AbilitySources : null;
            if (effectRegistry == null && (fallbackDecls == null || fallbackDecls.Count == 0)) return false;

            foreach (var it in view.ItemZones.Items)
            {
                if (it == null || string.IsNullOrEmpty(it.DefinitionId) || !activeZones.Contains(it.ZoneId)) continue;
                if (it.ControllerSubject?.PlayerId != playerId && it.OwnerSubject?.PlayerId != playerId) continue;
                string face = it.LocalState?.Properties?.FirstOrDefault(p => p.Name == "activeFaceId")?.Value?.StringValue ?? string.Empty;
                var itemDecls = effectRegistry != null ? effectRegistry.GetAbilityDeclarationsForDefinition(it.DefinitionId) : fallbackDecls;
                foreach (var d in itemDecls)
                {
                    if (d == null || !string.Equals(d.DefinitionId, it.DefinitionId, StringComparison.Ordinal)) continue;
                    if (!string.IsNullOrEmpty(d.ActiveFaceId) && !string.IsNullOrEmpty(face) && d.ActiveFaceId != face) continue;
                    if (d.QueryKinds != null && d.QueryKinds.Contains("scoringModifiers.v1"))
                        return true;
                }
            }
            return false;
        }

        public double ScoreEntrepreneurT0Baseline(
            GameState previewState,
            GameStateView view,
            int playerId,
            string entrepreneurDefId,
            int seatOrderIdx,
            ValueProfileService vp,
            List<string> gaps)
        {
            if (string.IsNullOrEmpty(entrepreneurDefId))
            {
                gaps?.Add("missing_entrepreneur_id");
                return 0.0;
            }

            var effVp = (vp ?? new ValueProfileService()).WithoutDynamicPricing();
            var entDef = definitions?.Entrepreneurs?.FirstOrDefault(e => e != null && string.Equals(e.DefinitionId, entrepreneurDefId, StringComparison.Ordinal));
            if (entDef == null)
            {
                gaps?.Add("entrepreneur_def_missing:" + entrepreneurDefId);
                return 30.0 + (seatOrderIdx == 0 ? 1.5 : 0.0);
            }

            double total = 18.0;
            // 1. 评估初始技能（AbilityCard 声明；优先消费 Lua/配置侧结构化估值预览，不按组件/特征词打补丁）
            if (effectRegistry != null)
            {
                var baseDecls = effectRegistry.GetAbilityDeclarationsForDefinition(entrepreneurDefId);
                foreach (var d in baseDecls)
                {
                    if (d == null) continue;
                    if (d.ObservedEvents != null && d.ObservedEvents.Count > 0) total += 4.0;
                    if (d.QueryKinds != null && d.QueryKinds.Contains("influence_place_attaching.v1"))
                        total += 6.0;
                    if (d.ObservedEvents != null &&
                        d.ObservedEvents.Contains(InfluenceEventTypeIds.InfluenceRemoved) &&
                        d.ResponseKinds != null &&
                        d.ResponseKinds.Count > 0)
                    {
                        total += 4.5;
                    }
                    if (d.Actions != null && d.Actions.Count > 0)
                    {
                        total += d.Actions.Count * 4.5;
                    }
                    if (previewState != null && !string.IsNullOrEmpty(d.AbilityId) &&
                        effectRegistry.TryPreviewStructuredValuation(previewState, playerId, d.AbilityId, out var basePreview, activeFaceId: d.ActiveFaceId))
                    {
                        var baseSum = specAnalyzer.AnalyzePreviewNode(
                            basePreview,
                            view,
                            playerId,
                            round: 2,
                            effVp,
                            isCleanupContext: string.Equals(d.Kind, "cleanup", StringComparison.OrdinalIgnoreCase),
                            cacheKey: "ent_base_vp:" + d.AbilityId,
                            sourceCategory: "entrepreneur.base",
                            sourceDefinitionId: d.AbilityId,
                            effectRegistry: effectRegistry,
                            previewState: previewState,
                            ignoreCurrentAffordability: true);
                        double baseNet = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(baseSum, effVp, view, playerId, round: 2);
                        if (baseNet > 0.0)
                        {
                            total += Math.Min(12.0, baseNet * 0.45);
                        }
                    }
                }
            }

            // 2. 评估 4 个回合组的最优候选抉择面折现期望（R1/R3/R5/R7 权重递减）
            if (entDef.RoundGroups != null && entDef.RoundGroups.Count > 0)
            {
                foreach (var grp in entDef.RoundGroups)
                {
                    if (grp?.Candidates == null || grp.Candidates.Count == 0) continue;
                    double bestFace = 6.0;
                    foreach (var cand in grp.Candidates)
                    {
                        if (cand == null) continue;
                        double v = EvaluateEntrepreneurFaceSynergyScore(
                            previewState, view, playerId, Math.Max(1, grp.RoundNumber),
                            cand.EntityDefinitionId, cand.FaceId, effVp, out var faceSummary);
                        if (effectRegistry != null && previewState != null && cand.ImmediateHandlerRefs != null && cand.ImmediateHandlerRefs.Count > 0)
                        {
                            // 避免对已在 EvaluateEntrepreneurFaceSynergyScore 中通过 abilitySources 评估过的 handlerRef 重复叠加
                            var alreadyEvaluatedHandlerRefs = new HashSet<string>(StringComparer.Ordinal);
                            if (!string.IsNullOrEmpty(cand.EntityDefinitionId))
                            {
                                foreach (var d in effectRegistry.GetAbilityDeclarationsForDefinition(cand.EntityDefinitionId))
                                {
                                    if (d == null || string.IsNullOrEmpty(d.HandlerRef)) continue;
                                    if (!string.IsNullOrEmpty(cand.FaceId) && !string.IsNullOrEmpty(d.ActiveFaceId) &&
                                        !string.Equals(d.ActiveFaceId, cand.FaceId, StringComparison.Ordinal))
                                        continue;
                                    alreadyEvaluatedHandlerRefs.Add(d.HandlerRef);
                                }
                            }
                            bool addedAnyImm = false;
                            foreach (string href in cand.ImmediateHandlerRefs)
                            {
                                if (string.IsNullOrEmpty(href) || alreadyEvaluatedHandlerRefs.Contains(href)) continue;
                                if (effectRegistry.TryPreviewAbilityBodyByHandlerRef(previewState, href, playerId, string.Empty, NormalizedValue.CreateObject(new List<NormalizedValueEntry>()), out var immSpecs) &&
                                    immSpecs != null && immSpecs.Count > 0)
                                {
                                    var immSum = specAnalyzer.AnalyzeSpecs(immSpecs, view, playerId, Math.Max(1, grp.RoundNumber), effVp,
                                        cacheKey: "ent_imm:" + href, effectRegistry: effectRegistry, previewState: previewState);
                                    if (faceSummary == null) faceSummary = new CandidateEffectSummary();
                                    EffectSpecValuationAnalyzer.MergeSummary(faceSummary, immSum);
                                    faceSummary.CoverageLevel = ValuationCoverageLevel.Full;
                                    addedAnyImm = true;
                                }
                            }
                            if (addedAnyImm)
                                v = Math.Max(v, EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(faceSummary, effVp, view, playerId, Math.Max(1, grp.RoundNumber)));
                        }
                        if (v > bestFace) bestFace = v;
                    }
                    double roundWeight = grp.RoundNumber <= 1 ? 0.45 : grp.RoundNumber <= 3 ? 0.35 : grp.RoundNumber <= 5 ? 0.25 : 0.18;
                    total += Math.Min(35.0, bestFace) * roundWeight;
                }
            }

            if (seatOrderIdx == 0) total += 1.5;
            return total;
        }

        public double ScoreEntrepreneurEnterpriseComboSynergy(
            EntrepreneurCapabilityFeatures entFeat,
            EnterpriseCapabilityFeatures empFeat)
        {
            if (entFeat == null || empFeat == null) return 0.0;
            double syn = 0.0;
            // 蓝图/设施载体流配建设型或防御影响力型企业形成联动
            if (entFeat.HasFacilityStackCarrier && (empFeat.HasBuildSpecial || empFeat.HasDefenseOrInfluenceSynergy))
                syn += 5.5;
            // 自定义可回收影响力令牌流配防卫/影响力放置型企业或公共池企业协同
            if (entFeat.HasCustomInfluenceRecycleLoop && (empFeat.HasDefenseOrInfluenceSynergy || empFeat.IsSharedMarkerPool))
                syn += 5.0;
            // 蓄能/消耗型载体配高金券转化出口或经济型企业协同
            if (entFeat.HasCarrierTokenEngine && (empFeat.HasGoldToScoreOutlet || empFeat.HasResourceEconomySynergy))
                syn += 4.5;
            return syn;
        }

        public FacilityStructuralFeatures ClassifyFacility(
            GameState previewState,
            GameStateView view,
            int playerId,
            int round,
            string facilityDefId,
            ValueProfileService vp,
            out FacilityCardDefinition facDef,
            string profileFingerprint = null)
        {
            var feat = new FacilityStructuralFeatures();
            facDef = null;
            if (string.IsNullOrEmpty(facilityDefId)) return feat;

            var effVp = (vp ?? new ValueProfileService()).WithoutDynamicPricing();
            bool canCache = effectRegistry == null || previewState != null;
            string effFp = canCache
                ? (!string.IsNullOrEmpty(profileFingerprint)
                    ? profileFingerprint
                    : YC.AI.Config.BotConfigResolver.ComputeProfileFingerprint(effVp.Profile))
                : string.Empty;
            string facCacheKey = canCache
                ? ((view?.GameId ?? string.Empty) + "|" +
                   (view?.ContentPackHash ?? string.Empty) + "|" +
                   (view?.StateRevision ?? 0).ToString(CultureInfo.InvariantCulture) + "|" +
                   Math.Max(1, round).ToString(CultureInfo.InvariantCulture) + "|" +
                   playerId.ToString(CultureInfo.InvariantCulture) + "|" +
                   facilityDefId + "|" +
                   effFp)
                : string.Empty;
            if (canCache)
            {
                lock (staticCacheLock)
                {
                    if (facilityFeatureCache.TryGetValue(facCacheKey, out var cachedFac))
                    {
                        facDef = cachedFac.Def;
                        return cachedFac.Feat;
                    }
                }
            }

            facDef = definitions?.Facilities?.FirstOrDefault(f => f != null && string.Equals(f.FacilityId, facilityDefId, StringComparison.Ordinal));
            if (facDef == null) FacilityCardDatabase.TryGet(facilityDefId, out facDef);

            if (facDef != null)
            {
                feat.IsBlueprintPreferredColor =
                    string.Equals(facDef.Color, "red", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(facDef.Color, "blue", StringComparison.OrdinalIgnoreCase);

                bool isRainbow = string.Equals(facDef.Color?.Trim(), "rainbow", StringComparison.OrdinalIgnoreCase);
                if (isRainbow && string.Equals(facDef.EffectType, "declaration", StringComparison.OrdinalIgnoreCase))
                {
                    feat.IsWildcardRetirable = true;
                }
                if (string.Equals(facDef.EffectId, FacilityCardEffectIds.CopyAdjacentEntryEffect, StringComparison.Ordinal) ||
                    string.Equals(facDef.EffectId, FacilityCardEffectIds.GainGoldPerCoreAdjacentFacility, StringComparison.Ordinal) ||
                    string.Equals(facDef.EffectId, FacilityCardEffectIds.SetupCoreCommandTower, StringComparison.Ordinal) ||
                    string.Equals(facDef.EffectId, FacilityCardEffectIds.BuildExtensionHub, StringComparison.Ordinal))
                {
                    feat.HasAdjacencySynergy = true;
                }
                if (facDef.OnBuiltReward != null)
                {
                    int basicBuilt = facDef.OnBuiltReward.Originium + facDef.OnBuiltReward.OriginiumShard + facDef.OnBuiltReward.Iron + facDef.OnBuiltReward.PureOriginium;
                    if (basicBuilt > 0 || facDef.OnBuiltReward.GoldVoucher > 0)
                        feat.IsResourceProducer = true;
                }
            }

            // 1. 预览入场 EffectSpec
            if (effectRegistry != null && previewState != null &&
                effectRegistry.TryPreviewFacilityEntrySpecs(previewState, playerId, facilityDefId, out var entrySpecs) &&
                entrySpecs != null && entrySpecs.Count > 0)
            {
                InspectFacilitySpecs(entrySpecs, feat);
                var entrySum = specAnalyzer.AnalyzeSpecs(entrySpecs, view, playerId, Math.Max(1, round), effVp,
                    cacheKey: "fac_cap:" + facilityDefId, effectRegistry: effectRegistry, previewState: previewState, ignoreCurrentAffordability: true);
                if (entrySum != null &&
                    (entrySum.SelfDelta.Originium + entrySum.SelfDelta.OriginiumShard + entrySum.SelfDelta.Iron >= 3 ||
                     entrySum.SelfDelta.GoldVoucher >= 8))
                {
                    feat.IsResourceProducer = true;
                }
            }

            // 2. 查该设施绑定持续声明（如宣告退环境）
            if (effectRegistry != null)
            {
                foreach (var d in effectRegistry.GetAbilityDeclarationsForDefinition(facilityDefId))
                {
                    if (d?.CompletedEffectTypes != null && d.CompletedEffectTypes.Contains(ContentLifecycleEffectExecutor.RetireFacilityTypeId))
                    {
                        if (facDef != null && string.Equals(facDef.Color?.Trim(), "rainbow", StringComparison.OrdinalIgnoreCase))
                            feat.IsWildcardRetirable = true;
                    }
                    if (d != null && previewState != null && !string.IsNullOrEmpty(d.HandlerRef) &&
                        effectRegistry.TryPreviewAbilitySourceHandlerSpecs(previewState, d.AbilityId, playerId, string.Empty, d.ActiveFaceId, out var hSpecs))
                    {
                        InspectFacilitySpecs(hSpecs, feat);
                    }
                }
            }

            // 3. 当未传入 EffectRegistry（如纯静态枚举回退）时依据结构化 FacilityCardEffectIds 识别
            if (effectRegistry == null && facDef != null)
            {
                if (string.Equals(facDef.EffectId, FacilityCardEffectIds.EnterpriseOffice, StringComparison.Ordinal))
                    feat.HasEnterpriseSpecialTrigger = true;
                if (string.Equals(facDef.EffectId, FacilityCardEffectIds.FreeCityMoveAndDeployRouteInfluence, StringComparison.Ordinal) ||
                    string.Equals(facDef.EffectId, FacilityCardEffectIds.SetupCoreCommandTower, StringComparison.Ordinal))
                    feat.HasFreeCityMove = true;
                if (string.Equals(facDef.EffectId, FacilityCardEffectIds.BuildAdditionalFacility, StringComparison.Ordinal))
                    feat.HasExtraBuild = true;
            }

            if (canCache)
            {
                lock (staticCacheLock)
                {
                    if (facilityFeatureCache.Count >= 512)
                        facilityFeatureCache.Clear();
                    facilityFeatureCache[facCacheKey] = (feat, facDef);
                }
            }

            return feat;
        }

        public CityStyleStructuralFeatures InspectCityStyle(
            GameState previewState,
            GameStateView view,
            int playerId,
            int round,
            string styleId,
            ValueProfileService vp,
            double overflowActionValue = 10.0)
        {
            var feat = new CityStyleStructuralFeatures { StyleId = styleId ?? string.Empty };
            if (string.IsNullOrEmpty(styleId)) return feat;

            var effVp = (vp ?? new ValueProfileService()).WithoutDynamicPricing();
            int effRound = Math.Max(1, round);
            var effectiveDefs = previewState?.ContentDefinitions ?? definitions;

            CityStyleDefinition styleDef = null;
            if (effectiveDefs?.CityStyles != null)
                styleDef = effectiveDefs.CityStyles.FirstOrDefault(s => s != null && string.Equals(s.CityStyleId, styleId, StringComparison.Ordinal));
            if (styleDef == null && CityStyleDatabase.IsInitialized)
                CityStyleDatabase.TryGet(styleId, out styleDef);
            if (styleDef == null) return feat;

            feat.Level = Math.Max(1, styleDef.Level);
            feat.Score = styleDef.Score;
            int reqCells = styleDef.DeclarationRequirement?.RequiredPatternCells?.Count ?? 0;
            feat.RequiredCellCount = reqCells > 0 ? reqCells : Math.Max(1, styleDef.DeclarationRequirement?.RequiredFacilityCount ?? 3);
            feat.MaxDeclarationsPerPlayer = Math.Max(1, styleDef.MaxDeclarationsPerPlayer);

            if (styleDef.DeclarationReward != null)
            {
                var rewDelta = new AssetDelta();
                int matSum = 0;
                foreach (var kv in styleDef.DeclarationReward.Enumerate())
                {
                    if (kv.Value <= 0) continue;
                    rewDelta.AddResource(kv.Key, kv.Value);
                    if (kv.Key != ResourceType.GoldVoucher && kv.Key != ResourceType.PureOriginium)
                        matSum += kv.Value;
                }
                feat.ProvidesMaterialReward = matSum >= 2;
                feat.DeclarationRewardValue = effVp.EvaluateDelta(rewDelta, effRound, false).TotalValue;
            }

            // 检查有限次 UsageTrack（如 II 级城市样式 initialSlotId = "2" -> 2 次）
            var usageTracks = effectiveDefs?.UsageTracks ?? effectRegistry?.ContentDefinitions?.UsageTracks;
            if (usageTracks != null)
            {
                foreach (var tr in usageTracks)
                {
                    if (tr == null) continue;
                    bool matchesStyle = string.Equals(tr.DefinitionId, styleId, StringComparison.Ordinal) ||
                                        string.Equals(tr.TrackId, "usage." + styleId, StringComparison.Ordinal);
                    if (!matchesStyle) continue;
                    if (int.TryParse(tr.InitialSlotId, NumberStyles.None, CultureInfo.InvariantCulture, out int initUses) && initUses > 0)
                    {
                        feat.HasFiniteUsageTrack = true;
                        feat.InitialUsageCharges = initUses;
                        break;
                    }
                }
            }
            if (!feat.HasFiniteUsageTrack && feat.Level >= 2)
            {
                feat.HasFiniteUsageTrack = true;
                feat.InitialUsageCharges = 2;
            }

            var spDef = effectiveDefs?.SpecialActions?.FirstOrDefault(sa =>
                sa != null && (string.Equals(sa.CityStyleId, styleId, StringComparison.Ordinal) ||
                               (!string.IsNullOrEmpty(styleDef.SpecialActionId) && string.Equals(sa.SpecialActionId, styleDef.SpecialActionId, StringComparison.Ordinal))));
            if (spDef != null)
            {
                feat.LocksCharacterCard = spDef.LocksCharacterCard;
                if (spDef.FixedCost != null)
                {
                    feat.SpecialOriginiumCost = Math.Max(feat.SpecialOriginiumCost, spDef.FixedCost.Originium);
                    feat.SpecialShardCost = Math.Max(feat.SpecialShardCost, spDef.FixedCost.OriginiumShard);
                    feat.SpecialIronCost = Math.Max(feat.SpecialIronCost, spDef.FixedCost.Iron);
                }
                feat.SpecialFlexibleBasicCost = Math.Max(0, spDef.FlexibleOriginiumAndIronCost);
            }

            var decls = effectRegistry != null
                ? effectRegistry.GetAbilityDeclarationsForDefinition(styleId)
                : (effectiveDefs?.AbilitySources?.Where(d => d != null && string.Equals(d.DefinitionId, styleId, StringComparison.Ordinal)).ToList()
                   ?? (IReadOnlyList<AbilitySourceDeclaration>)Array.Empty<AbilitySourceDeclaration>());

            foreach (var d in decls)
            {
                if (d == null) continue;
                if (string.Equals(d.Kind, "declared", StringComparison.OrdinalIgnoreCase))
                    feat.HasDeclaredTrigger = true;
                if (d.Actions == null) continue;
                foreach (var act in d.Actions)
                {
                    if (act == null || !string.Equals(act.EntryKind, "special", StringComparison.OrdinalIgnoreCase))
                        continue;
                    feat.HasSpecialAction = true;
                    if (string.Equals(act.LockPolicy, "character_action_round", StringComparison.OrdinalIgnoreCase))
                        feat.LocksCharacterCard = true;

                    if (effectRegistry != null && previewState != null && !string.IsNullOrEmpty(act.ActionId))
                    {
                        var sref = new AbilitySourceRef
                        {
                            AbilityId = d.AbilityId,
                            DefinitionId = styleId,
                            AuthorizedPlayerId = playerId
                        };
                        if (effectRegistry.TryPreviewAbilityActionSpecs(previewState, sref, act.ActionId, null, out var c, out var b, out var a))
                        {
                            var mergedSum = new CandidateEffectSummary { ConsumesMainAction = true };
                            if (c != null && c.Count > 0)
                            {
                                EffectSpecValuationAnalyzer.MergeSummary(mergedSum, specAnalyzer.AnalyzeSpecs(
                                    c, view, playerId, effRound, effVp, defaultAsCost: true,
                                    cacheKey: "style_c:" + styleId, effectRegistry: effectRegistry, previewState: previewState,
                                    ignoreCurrentAffordability: true, overflowActionValue: overflowActionValue));
                            }
                            if (b != null && b.Count > 0)
                            {
                                EffectSpecValuationAnalyzer.MergeSummary(mergedSum, specAnalyzer.AnalyzeSpecs(
                                    b, view, playerId, effRound, effVp,
                                    cacheKey: "style_b:" + styleId, effectRegistry: effectRegistry, previewState: previewState,
                                    ignoreCurrentAffordability: true, overflowActionValue: overflowActionValue, outerConsumesMainAction: true));
                            }
                            if (a != null && a.Count > 0)
                            {
                                EffectSpecValuationAnalyzer.MergeSummary(mergedSum, specAnalyzer.AnalyzeSpecs(
                                    a, view, playerId, effRound, effVp,
                                    cacheKey: "style_a:" + styleId, effectRegistry: effectRegistry, previewState: previewState,
                                    ignoreCurrentAffordability: true, overflowActionValue: overflowActionValue));
                            }
                            feat.SpecialActionSummary = mergedSum;
                            feat.EstimatedSpecialNetValue = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(
                                mergedSum, effVp, view, playerId, effRound, overflowActionValue);
                            if (mergedSum.SelfDelta.Originium < 0)
                                feat.SpecialOriginiumCost = Math.Max(feat.SpecialOriginiumCost, -mergedSum.SelfDelta.Originium);
                            if (mergedSum.SelfDelta.OriginiumShard < 0)
                                feat.SpecialShardCost = Math.Max(feat.SpecialShardCost, -mergedSum.SelfDelta.OriginiumShard);
                            if (mergedSum.SelfDelta.Iron < 0)
                                feat.SpecialIronCost = Math.Max(feat.SpecialIronCost, -mergedSum.SelfDelta.Iron);
                            if (mergedSum.GrantsActionRoundCharacterDoubleUse)
                                feat.GrantsActionRoundCharacterDoubleUse = true;
                        }
                    }
                    break;
                }
            }

            if (!feat.HasSpecialAction && !string.IsNullOrEmpty(styleDef.SpecialActionId))
                feat.HasSpecialAction = true;

            var sum = feat.SpecialActionSummary;
            int placeCnt = sum?.SelfDelta?.PlaceInfluenceCount ?? 0;
            int moveCnt = sum?.SelfDelta?.MoveInfluenceCount ?? 0;
            int unboundMoves = sum?.UnboundCityMoveCount ?? 0;
            bool hasRoutePlace = sum?.HasTraversedRoutePlacement == true;
            bool wholeBudget = sum?.IncludesWholeActionBudget == true;
            int scoreCost = sum?.SelfDelta?.Score ?? 0;

            if (sum == null && spDef != null)
            {
                if (spDef.FreeMoveCount >= 2) unboundMoves = spDef.FreeMoveCount;
                if (spDef.ExtraMainActionCount >= 1) wholeBudget = true;
                if (spDef.MaximumTargetCount >= 3) placeCnt = Math.Max(placeCnt, 1);
                if (feat.EstimatedSpecialNetValue <= 0.0 && feat.HasSpecialAction)
                {
                    feat.EstimatedSpecialNetValue = spDef.FreeMoveCount > 0 ? 14.0
                        : spDef.ExtraMainActionCount > 0 ? 20.0
                        : spDef.MaximumTargetCount >= 3 ? 16.0
                        : 12.0;
                }
            }

            feat.IsMobilityWithRoutePlacementStyle = unboundMoves >= 1 && hasRoutePlace;
            feat.IsMultiMoveStyle = unboundMoves >= 2 || (spDef != null && spDef.FreeMoveCount >= 2);
            feat.IsRepeatableMarkerScalingStyle =
                feat.HasSpecialAction &&
                feat.MaxDeclarationsPerPlayer > 1 &&
                ((spDef != null && spDef.MaximumTargetCount >= 3) || (placeCnt >= 1 && moveCnt == 0 && feat.MaxDeclarationsPerPlayer > 10));
            feat.IsCitySelfOutpostStyle =
                feat.HasSpecialAction &&
                !feat.IsRepeatableMarkerScalingStyle &&
                feat.RequiredCellCount <= 3 &&
                placeCnt >= 2 &&
                !feat.IsMobilityWithRoutePlacementStyle;

            // 如城建开拓区（5 分 L1、特动 -1 分洗牌重建）：高分纯/半纯宣告样式，宣了不用是合理收益
            feat.IsDeclareOnlyStyle =
                !feat.HasSpecialAction ||
                (feat.Score >= 5 && feat.Level == 1 && (scoreCost < 0 || feat.EstimatedSpecialNetValue < 4.0));

            feat.IsEngineStyle =
                feat.HasSpecialAction &&
                !feat.IsDeclareOnlyStyle &&
                (feat.IsRepeatableMarkerScalingStyle ||
                 feat.IsMobilityWithRoutePlacementStyle ||
                 feat.IsMultiMoveStyle ||
                 feat.GrantsActionRoundCharacterDoubleUse ||
                 wholeBudget ||
                 feat.EstimatedSpecialNetValue >= 12.0 ||
                 (sum != null && (sum.SelfDelta.EnterpriseUpgradeCount >= 2 || sum.SelfDelta.ReplaceInfluenceCount >= 1)));

            return feat;
        }

        private static void InspectFacilitySpecs(IList<EffectSpec> specs, FacilityStructuralFeatures feat)
        {
            if (specs == null) return;
            foreach (var sp in specs)
            {
                if (sp == null) continue;
                string tid = sp.EffectTypeId ?? string.Empty;
                if (tid == LuaDomainEffectTypeIds.ActivateEnterpriseSpecial ||
                    tid == EnterpriseSpecialSelectionExecutor.UpgradeThenActivateTypeId ||
                    tid == EnterpriseSpecialSelectionExecutor.ActivateAllTypeId)
                {
                    feat.HasEnterpriseSpecialTrigger = true;
                }
                else if (tid == CityMoveEffectTypeIds.Move)
                {
                    if (ReadBool(sp.NormalizedArguments, "waiveBaseCost", false))
                        feat.HasFreeCityMove = true;
                }
                else if (tid == FacilityEntryEffectTypeIds.Build)
                {
                    feat.HasExtraBuild = true;
                }
                else if (tid == ContentLifecycleEffectExecutor.RetireFacilityTypeId)
                {
                    feat.IsWildcardRetirable = true;
                }

                InspectFacilitySpecs(sp.Children, feat);
                if (sp.NestedEffectGroups != null)
                {
                    foreach (var g in sp.NestedEffectGroups) InspectFacilitySpecs(g, feat);
                }
            }
        }

        private static bool ContainsAnyScoreOrBuild(IList<EffectSpec> specs)
        {
            if (specs == null) return false;
            foreach (var sp in specs)
            {
                if (sp == null) continue;
                string tid = sp.EffectTypeId ?? string.Empty;
                if (tid == ResourceEffectTypeIds.GainScore || tid == FacilityEntryEffectTypeIds.Build)
                    return true;
                if (tid == ResourceEffectTypeIds.Gain &&
                    string.Equals(ReadString(sp.NormalizedArguments, "resourceType"), ResourceType.PureOriginium.ToString(), StringComparison.OrdinalIgnoreCase))
                    return true;
                if (ContainsAnyScoreOrBuild(sp.Children)) return true;
                if (sp.NestedEffectGroups != null && sp.NestedEffectGroups.Any(ContainsAnyScoreOrBuild)) return true;
            }
            return false;
        }

        private static bool ContainsBuildSpec(IList<EffectSpec> specs)
        {
            if (specs == null) return false;
            foreach (var sp in specs)
            {
                if (sp == null) continue;
                if (sp.EffectTypeId == FacilityEntryEffectTypeIds.Build) return true;
                if (ContainsBuildSpec(sp.Children)) return true;
                if (sp.NestedEffectGroups != null && sp.NestedEffectGroups.Any(ContainsBuildSpec)) return true;
            }
            return false;
        }

        private static bool ContainsEnterpriseSpecialSpec(IList<EffectSpec> specs)
        {
            if (specs == null) return false;
            foreach (var sp in specs)
            {
                if (sp == null) continue;
                if (sp.EffectTypeId == LuaDomainEffectTypeIds.ActivateEnterpriseSpecial ||
                    sp.EffectTypeId == EnterpriseSpecialSelectionExecutor.UpgradeThenActivateTypeId ||
                    sp.EffectTypeId == EnterpriseSpecialSelectionExecutor.ActivateAllTypeId)
                    return true;
                if (ContainsEnterpriseSpecialSpec(sp.Children)) return true;
                if (sp.NestedEffectGroups != null && sp.NestedEffectGroups.Any(ContainsEnterpriseSpecialSpec)) return true;
            }
            return false;
        }

        private static bool ContainsResourceCost(IList<EffectSpec> specs, out int originium, out int shard, out int iron, out int gold, out bool usesGold)
        {
            originium = 0;
            shard = 0;
            iron = 0;
            gold = 0;
            usesGold = false;
            if (specs == null) return false;

            bool any = false;
            foreach (var sp in specs)
            {
                if (sp == null) continue;
                if (sp.EffectTypeId == ResourceEffectTypeIds.Pay)
                {
                    var args = sp.NormalizedArguments;
                    var costObj = GetProp(args, "cost");
                    if (costObj?.Kind == NormalizedValueKind.Object && costObj.Properties != null)
                    {
                        foreach (var p in costObj.Properties)
                        {
                            if (!EffectSpecValuationAnalyzer.TryParseResourceType(p.Name, out var rt)) continue;
                            int amt = p.Value?.Kind == NormalizedValueKind.Integer ? (int)p.Value.IntegerValue : 0;
                            if (amt <= 0) continue;
                            any = true;
                            if (rt == ResourceType.Originium) originium += amt;
                            else if (rt == ResourceType.OriginiumShard) shard += amt;
                            else if (rt == ResourceType.Iron) iron += amt;
                            else if (rt == ResourceType.GoldVoucher) { gold += amt; usesGold = true; }
                        }
                    }
                    else if (EffectSpecValuationAnalyzer.TryParseResourceType(ReadString(args, "resourceType"), out var rt))
                    {
                        int amt = ReadInt(args, "amount", 0);
                        if (amt > 0)
                        {
                            any = true;
                            if (rt == ResourceType.Originium) originium += amt;
                            else if (rt == ResourceType.OriginiumShard) shard += amt;
                            else if (rt == ResourceType.Iron) iron += amt;
                            else if (rt == ResourceType.GoldVoucher) { gold += amt; usesGold = true; }
                        }
                    }
                }
            }
            return any;
        }

        private static bool ContainsFacilityBlueprintSpec(IList<EffectSpec> specs)
        {
            if (specs == null) return false;
            foreach (var sp in specs)
            {
                if (sp == null) continue;
                if (sp.EffectTypeId == LuaDomainEffectTypeIds.MoveFacilityCard) return true;
                if (sp.EffectTypeId == ItemTransferEffectExecutor.TypeId &&
                    string.Equals(ReadString(sp.NormalizedArguments, "operationProfileId"), "core.facility_card_transfer", StringComparison.Ordinal))
                    return true;
                if (ContainsFacilityBlueprintSpec(sp.Children)) return true;
                if (sp.NestedEffectGroups != null && sp.NestedEffectGroups.Any(ContainsFacilityBlueprintSpec)) return true;
            }
            return false;
        }

        private static bool ContainsCarrierSpendDiscount(IList<EffectSpec> costSpecs, IList<EffectSpec> bodySpecs)
        {
            bool spendsMarker = costSpecs.Any(c => c != null && c.EffectTypeId == ItemTransferEffectExecutor.TypeId);
            bool hasDiscount = bodySpecs.Any(b => b != null && (b.EffectTypeId == LuaDomainEffectTypeIds.ResourceDiscount || b.EffectTypeId == ResourceEffectTypeIds.GainScore));
            return spendsMarker && hasDiscount;
        }

        private static int ExtractMaxGoldConditionCost(IList<EffectSpec> specs)
        {
            int maxGold = 0;
            void Visit(IList<EffectSpec> list)
            {
                if (list == null) return;
                foreach (var sp in list)
                {
                    if (sp == null) continue;
                    if (sp.EffectTypeId == ResourceEffectTypeIds.Pay)
                    {
                        var costObj = GetProp(sp.NormalizedArguments, "cost");
                        if (costObj?.Kind == NormalizedValueKind.Object && costObj.Properties != null)
                        {
                            foreach (var p in costObj.Properties)
                            {
                                if (EffectSpecValuationAnalyzer.TryParseResourceType(p.Name, out var rt) && rt == ResourceType.GoldVoucher)
                                    maxGold = Math.Max(maxGold, (int)(p.Value?.IntegerValue ?? 0));
                            }
                        }
                        else if (EffectSpecValuationAnalyzer.TryParseResourceType(ReadString(sp.NormalizedArguments, "resourceType"), out var rt) && rt == ResourceType.GoldVoucher)
                        {
                            maxGold = Math.Max(maxGold, ReadInt(sp.NormalizedArguments, "amount", 0));
                        }
                    }
                    Visit(sp.Children);
                    if (sp.NestedEffectGroups != null)
                    {
                        foreach (var g in sp.NestedEffectGroups) Visit(g);
                    }
                }
            }
            Visit(specs);
            return maxGold;
        }

        private static NormalizedValue GetProp(NormalizedValue obj, string name)
        {
            if (obj?.Kind != NormalizedValueKind.Object || obj.Properties == null) return null;
            for (int i = 0; i < obj.Properties.Count; i++)
            {
                if (string.Equals(obj.Properties[i].Name, name, StringComparison.Ordinal))
                    return obj.Properties[i].Value;
            }
            return null;
        }

        private static string ReadString(NormalizedValue obj, string name, string fallback = "")
        {
            var v = GetProp(obj, name);
            if (v == null) return fallback;
            if (v.Kind == NormalizedValueKind.String) return v.StringValue ?? fallback;
            if (v.Kind == NormalizedValueKind.StableReference) return v.ReferenceId ?? fallback;
            return fallback;
        }

        private static int ReadInt(NormalizedValue obj, string name, int fallback = 0)
        {
            var v = GetProp(obj, name);
            return v?.Kind == NormalizedValueKind.Integer ? unchecked((int)v.IntegerValue) : fallback;
        }

        private static bool ReadBool(NormalizedValue obj, string name, bool fallback = false)
        {
            var v = GetProp(obj, name);
            return v?.Kind == NormalizedValueKind.Boolean ? v.BooleanValue : fallback;
        }
    }
}
