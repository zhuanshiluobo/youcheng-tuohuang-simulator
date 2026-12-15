using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using YC.AI.Contracts;
using YC.AI.Ledger;
using YC.AI.Policies;
using YC.AI.Strategic;
using YC.AI.Valuation;
using YC.Domain.Maps;
using YC.Domain.State;

namespace YC.AI.Tactical
{
    [Serializable]
    public sealed class RouteStanceOverlayParams
    {
        public double ActionOpportunityCostScale = 1.45;
        public double RedZoneApproachPotential = 9.20;
        public double RedZoneEntryBonus = 12.13;
        public double CityMoveBaseBonus = 1.9996;
        public double UnrevealedCityMoveEventScale = 1.10;
        public double HarvestSpatialScale = 0.70;
        public double RegionControlScale = 0.68;
        public double CityStyleGapScale = 0.9724;
        public double BuildFacilityBoardProgressBonus = 13.67;
        public double SpecialActionScale = 1.08;

        public static RouteStanceOverlayParams CreateDefaultRedZone() => new RouteStanceOverlayParams();

        public static RouteStanceOverlayParams CreateDefaultCamp() => new RouteStanceOverlayParams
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
        };
    }

    public sealed class TacticalScoringOptions
    {
        public bool EnableConversionCurve = true;
        public bool EnableLocalSpatialEval = true;
        public bool EnableOneStepStyleEval = true;
        public bool EnableConditionPairEval = true;
        public bool EnableEndgameRoundingEval = false;
        public bool EnableStrategicBonus = true;
        public bool EnableDynamicRouteStance = false;
        /// <summary>关闭动态路线姿态时，若显式指定红区/蹲坑路线，仍复用对应规则环境的第三层训练路线参数。</summary>
        public StrategicRouteStance FixedRouteStance = StrategicRouteStance.Undecided;
        public bool EnableRelationBonus = true;
        public double RelationLambda = 5.0;
        public double RelationHalfScale = 30.0;
        public double RelationClampLimit = 12.0;
        public double Temperature = 0.0;
        public RouteStanceOverlayParams RedZoneOverlay = RouteStanceOverlayParams.CreateDefaultRedZone();
        public RouteStanceOverlayParams CampOverlay = RouteStanceOverlayParams.CreateDefaultCamp();
    }

    /// <summary>
    /// P3 即时操作评分器与策略实现：
    /// 统一整合基础净值 + 转化修正 + 局部估值（空间 / 一步样式 / 条件式成对 / T6取整） + 长期修正 + 关系修正 - 行动机会成本。
    /// 严禁状态克隆与未来行动序列搜索；已付成本与整体预算绝不重复计值。
    /// </summary>
    public sealed class TacticalDecisionService : IBotPolicy
    {
        private readonly ValueProfileService valueProfileService;
        private readonly ValueProfileService fixedReferenceOverlay;
        private readonly ValueProfileService redZoneRouteOverlay;
        private readonly ValueProfileService campRouteOverlay;
        private readonly Dictionary<string, ValueProfileService> effectiveProfileCache = new Dictionary<string, ValueProfileService>(StringComparer.Ordinal);
        private readonly object profileCacheLock = new object();
        private readonly SpatialValuationService spatialService;
        private readonly OneStepCityStyleEvaluator styleEvaluator;
        private readonly PhaseDecisionService phaseDecisionService;
        private readonly TacticalScoringOptions options;

        public string PolicyId { get; }
        public string Version => "1.0.0";
        public ValueProfileService ValueProfile => valueProfileService;
        public TacticalScoringOptions Options => options;

        public TacticalDecisionService(
            IMapQueryService mapQuery,
            ValueProfile profile = null,
            TacticalScoringOptions options = null,
            string policyId = "tactical_heuristic")
        {
            this.options = options ?? new TacticalScoringOptions();
            valueProfileService = new ValueProfileService(profile);
            fixedReferenceOverlay = new ValueProfileService(BuildFixedReferenceOverlay(valueProfileService.Profile));
            redZoneRouteOverlay = new ValueProfileService(BuildRouteOverlay(valueProfileService.Profile, this.options.RedZoneOverlay ?? RouteStanceOverlayParams.CreateDefaultRedZone()));
            campRouteOverlay = new ValueProfileService(BuildRouteOverlay(valueProfileService.Profile, this.options.CampOverlay ?? RouteStanceOverlayParams.CreateDefaultCamp()));
            spatialService = new SpatialValuationService(mapQuery);
            styleEvaluator = new OneStepCityStyleEvaluator();
            PolicyId = policyId;
            phaseDecisionService = new PhaseDecisionService(this);
        }

        private static ValueProfile BuildFixedReferenceOverlay(ValueProfile src)
        {
            // 保留第一层 ReferencePrices 与玩家自定义 EffectReferenceValues，仅清零回合转化曲线与第三层分流曲线（供简单档与固定参考基线复用）
            var zeroCurves = new Dictionary<AssetValueKind, double[]>();
            foreach (AssetValueKind kind in Enum.GetValues(typeof(AssetValueKind)))
            {
                zeroCurves[kind] = new double[8];
            }
            var zeroEffCurves = new Dictionary<string, double[]>(StringComparer.Ordinal);
            if (src.EffectReferenceValues != null)
            {
                foreach (string key in src.EffectReferenceValues.Keys)
                {
                    zeroEffCurves[key] = new double[8];
                }
            }
            return new ValueProfile
            {
                ProfileVersion = src.ProfileVersion + ":fixed_ref",
                ReferencePrices = src.ReferencePrices,
                RoundConversionCurves = zeroCurves,
                EffectRoundCurves = zeroEffCurves,
                EffectReferenceValues = src.EffectReferenceValues,
                SpecialMarkerValues = src.SpecialMarkerValues,
                LuaSummaryBindings = src.LuaSummaryBindings,
                ScoringConfig = src.ScoringConfig,
                OpponentHarmWeight = src.OpponentHarmWeight,
                RegionEarlyWeight = src.RegionEarlyWeight,
                RegionAbandonDeficit = src.RegionAbandonDeficit,
                RegionSafeLead = src.RegionSafeLead,
                ActionOpportunityCostScale = src.ActionOpportunityCostScale,
                RedZoneApproachPotential = src.RedZoneApproachPotential,
                RedZoneEntryBonus = src.RedZoneEntryBonus,
                CityMoveBaseBonus = src.CityMoveBaseBonus,
                UnrevealedCityMoveEventScale = src.UnrevealedCityMoveEventScale,
                HarvestSpatialScale = src.HarvestSpatialScale,
                RegionControlScale = src.RegionControlScale,
                CityStyleGapScale = src.CityStyleGapScale,
                BuildFacilityBoardProgressBonus = src.BuildFacilityBoardProgressBonus,
                SpecialActionScale = src.SpecialActionScale,
                Ar1CharacterHoldThresholdScale = src.Ar1CharacterHoldThresholdScale,
                StrategicTuning = new StrategicTuningParams(),
                FormulaTuning = (src.FormulaTuning ?? new TacticalFormulaParams()).Clone(),
                EnvironmentProfiles = new Dictionary<string, RuleEnvironmentProfile>(StringComparer.OrdinalIgnoreCase),
                EntrepreneurProfiles = new Dictionary<string, EntrepreneurLayer3Params>(StringComparer.OrdinalIgnoreCase)
            };
        }

        private static ValueProfile BuildRouteOverlay(ValueProfile src, RouteStanceOverlayParams p)
        {
            // 仅覆盖路线姿态参数，100% 共享第一层 ReferencePrices / RoundConversionCurves / EffectReferenceValues
            return new ValueProfile
            {
                ProfileVersion = src.ProfileVersion,
                ReferencePrices = src.ReferencePrices,
                RoundConversionCurves = src.RoundConversionCurves,
                EffectRoundCurves = src.EffectRoundCurves,
                EffectReferenceValues = src.EffectReferenceValues,
                SpecialMarkerValues = src.SpecialMarkerValues,
                LuaSummaryBindings = src.LuaSummaryBindings,
                ScoringConfig = src.ScoringConfig,
                OpponentHarmWeight = src.OpponentHarmWeight,
                RegionEarlyWeight = src.RegionEarlyWeight,
                RegionAbandonDeficit = src.RegionAbandonDeficit,
                RegionSafeLead = src.RegionSafeLead,
                ActionOpportunityCostScale = p.ActionOpportunityCostScale,
                RedZoneApproachPotential = p.RedZoneApproachPotential,
                RedZoneEntryBonus = p.RedZoneEntryBonus,
                CityMoveBaseBonus = p.CityMoveBaseBonus,
                UnrevealedCityMoveEventScale = p.UnrevealedCityMoveEventScale,
                HarvestSpatialScale = p.HarvestSpatialScale,
                RegionControlScale = p.RegionControlScale,
                CityStyleGapScale = p.CityStyleGapScale,
                BuildFacilityBoardProgressBonus = p.BuildFacilityBoardProgressBonus,
                SpecialActionScale = p.SpecialActionScale,
                Ar1CharacterHoldThresholdScale = src.Ar1CharacterHoldThresholdScale,
                StrategicTuning = src.StrategicTuning,
                FormulaTuning = src.FormulaTuning ?? new TacticalFormulaParams(),
                EnvironmentProfiles = src.EnvironmentProfiles,
                EntrepreneurProfiles = src.EntrepreneurProfiles
            };
        }

        /// <summary>
        /// 按「统一二层姿态 -> 规则环境第三层 -> 企业家第三层」解析生效的 ValueProfileService（缓存复用）。
        /// 一层静态参考价与二层即时战术权重全模式统一，仅第三层规划、资源曲线与效果价值曲线按模式和企业家分流。
        /// </summary>
        public ValueProfileService ResolveProfileForObservation(BotObservation observation, StrategicContext strategicContext)
        {
            if (!options.EnableConversionCurve && !options.EnableStrategicBonus)
            {
                return fixedReferenceOverlay;
            }

            var routeBaseSvc = ResolveRouteProfile(strategicContext);
            var routeBase = routeBaseSvc.Profile;
            string envKey = ValueProfileFactory.ResolveRuleEnvironmentKey(observation?.View);
            string entId = string.Equals(envKey, "entrepreneur", StringComparison.OrdinalIgnoreCase)
                ? ValueProfileFactory.ResolveEntrepreneurId(observation?.View, observation?.SeatPlayerId ?? -1, strategicContext)
                : string.Empty;

            StrategicRouteStance effectiveStance = StrategicRouteStance.Undecided;
            if (options.EnableDynamicRouteStance && strategicContext != null && strategicContext.RouteStance != StrategicRouteStance.Undecided)
                effectiveStance = strategicContext.RouteStance;
            else if (!options.EnableDynamicRouteStance && options.FixedRouteStance != StrategicRouteStance.Undecided)
                effectiveStance = options.FixedRouteStance;

            bool useRoute = effectiveStance != StrategicRouteStance.Undecided;
            string stanceKey = useRoute ? (effectiveStance == StrategicRouteStance.Camp ? "camp" : "redzone") : "base";

            bool hasEnvOverride = !string.IsNullOrEmpty(envKey) && routeBase.EnvironmentProfiles != null && routeBase.EnvironmentProfiles.ContainsKey(envKey);
            bool hasEntOverride = string.Equals(envKey, "entrepreneur", StringComparison.OrdinalIgnoreCase) &&
                                  routeBase.EntrepreneurProfiles != null &&
                                  (routeBase.EntrepreneurProfiles.ContainsKey(entId) || routeBase.EntrepreneurProfiles.ContainsKey("default"));

            if (!hasEnvOverride && !hasEntOverride)
            {
                return options.EnableConversionCurve
                    ? DynamicMarginalPricingService.BindObservation(routeBaseSvc, observation, strategicContext)
                    : routeBaseSvc;
            }

            string primEntId = strategicContext?.EnterpriseFocus?.PrimaryEnterpriseDefId ?? string.Empty;
            string secEntId = strategicContext?.EnterpriseFocus?.SecondaryEnterpriseDefId ?? string.Empty;
            string primStyleId = strategicContext?.PrimaryStyleDirection?.CityStyleId ?? string.Empty;

            string cacheKey = $"{envKey}|{stanceKey}|{entId}|{primEntId}|{secEntId}|{primStyleId}";
            ValueProfileService staticComposedSvc;
            lock (profileCacheLock)
            {
                if (!effectiveProfileCache.TryGetValue(cacheKey, out staticComposedSvc))
                {
                    bool useCamp = effectiveStance == StrategicRouteStance.Camp;
                    var composed = ValueProfileFactory.ComposeEffectiveProfile(
                        routeBase,
                        envKey,
                        entId,
                        useRouteOverlay: useRoute,
                        useCampOverlay: useCamp,
                        primaryEnterpriseId: primEntId,
                        secondaryEnterpriseId: secEntId,
                        primaryCityStyleId: primStyleId);
                    staticComposedSvc = new ValueProfileService(composed);
                    effectiveProfileCache[cacheKey] = staticComposedSvc;
                }
            }

            return options.EnableConversionCurve
                ? DynamicMarginalPricingService.BindObservation(staticComposedSvc, observation, strategicContext)
                : staticComposedSvc;
        }

        private ValueProfileService ResolveRouteProfile(StrategicContext strategicContext)
        {
            if (!options.EnableDynamicRouteStance || strategicContext == null)
                return valueProfileService;
            if (strategicContext.RouteStance == StrategicRouteStance.Camp)
                return campRouteOverlay;
            if (strategicContext.RouteStance == StrategicRouteStance.RedZone)
                return redZoneRouteOverlay;
            return valueProfileService;
        }

        public ScoreBreakdown ScoreCandidate(
            BotObservation observation,
            BotCandidate candidate,
            StrategicContext strategicContext,
            InteractionLedger ledger,
            CurrentOperationIntent operationIntent)
        {
            var breakdown = new ScoreBreakdown();
            if (observation == null || candidate == null) return breakdown;

            int round = Math.Max(1, observation.Round);
            var summary = candidate.EffectSummary ?? new CandidateEffectSummary();
            var routeProfileSvc = ResolveProfileForObservation(observation, strategicContext);

            // 若属于同一次已进行中操作且该步支付已被记录在 CurrentOperationIntent 中，则不再重复扣除已付部分
            bool costAlreadyCommitted = false;
            if (operationIntent != null && operationIntent.IsActive && !string.IsNullOrEmpty(candidate.RequestId))
            {
                if (operationIntent.RequestId == candidate.RequestId &&
                    operationIntent.SelectedSteps.Contains(candidate.CandidateId))
                {
                    costAlreadyCommitted = true;
                }
                else if (!string.IsNullOrEmpty(operationIntent.SourceEffectId) &&
                         operationIntent.CommittedCost != null &&
                         !operationIntent.CommittedCost.IsZero() &&
                         observation.OpenRequests != null &&
                         observation.OpenRequests.Any(r => r != null &&
                             r.InteractionId == candidate.RequestId &&
                             (r.OwnerEffectId == operationIntent.SourceEffectId ||
                              r.SourceNodeId == operationIntent.SourceEffectId)))
                {
                    costAlreadyCommitted = true;
                }
            }

            // 1. 统一核心评估：基础资产（全程统一 8 回合曲线） + 补动 + 机制奖励 + 对抗损益
            double overflowActionVal = strategicContext?.OverflowAction?.MarginalActionValue ?? 0.0;
            var oppTags = new List<string>();
            var core = EffectSpecValuationAnalyzer.EvaluateSummaryCore(
                summary,
                options.EnableConversionCurve ? routeProfileSvc : fixedReferenceOverlay,
                observation.View,
                observation.SeatPlayerId,
                round,
                overflowActionValue: overflowActionVal,
                useEndgameRounding: false,
                useConversionCurve: true,
                opponentImpactTags: oppTags);

            breakdown.BaseNetValue = core.BaseNetValue + core.ExtraBudgetValue + core.MechanismScoreBonus + core.OpponentImpactValue;
            breakdown.ConversionDelta = core.ConversionDelta;
            if (core.UsedEndgameRounding)
            {
                breakdown.Sources.Add("valuation:endgame_rounding");
            }

            if (costAlreadyCommitted && candidate.KnownCost != null && !candidate.KnownCost.IsZero())
            {
                var refund = routeProfileSvc.EvaluateDelta(candidate.KnownCost, round, false);
                breakdown.BaseNetValue += refund.BaseNetValue;
                breakdown.Sources.Add("intent:skip_duplicate_committed_cost");
            }

            if (!string.IsNullOrEmpty(core.ExtraBudgetSourceTag) && Math.Abs(core.ExtraBudgetValue) > 1e-9)
            {
                breakdown.Sources.Add(core.ExtraBudgetSourceTag);
            }

            // 2. 未完全解析的效果不再给任何先验保底分（按已解析真实值计，0 就是 0），仅记录未覆盖诊断标签显式暴露
            if (summary.CoverageLevel != ValuationCoverageLevel.Full && !summary.IsDeclineOrEnd)
            {
                breakdown.PriorFallbackValue = 0.0;
                breakdown.Sources.Add("uncovered:" + summary.SourceCategory);
            }

            if (Math.Abs(core.MechanismScoreBonus) > 1e-9)
            {
                breakdown.Sources.Add("mechanism_bonus");
            }

            if (oppTags.Count > 0)
            {
                breakdown.Sources.AddRange(oppTags);
            }

            // 4. 轻量空间估值（按本局环境/企业家/动态路线姿态生效）
            if (options.EnableDynamicRouteStance && strategicContext != null && strategicContext.RouteStance != StrategicRouteStance.Undecided)
            {
                breakdown.Sources.Add(strategicContext.RouteStance == StrategicRouteStance.Camp ? "strategic_route:camp" : "strategic_route:redzone");
            }
            else if (!options.EnableDynamicRouteStance && options.FixedRouteStance != StrategicRouteStance.Undecided)
            {
                breakdown.Sources.Add(options.FixedRouteStance == StrategicRouteStance.Camp ? "fixed_route:camp" : "fixed_route:redzone");
            }
            if (options.EnableLocalSpatialEval)
            {
                breakdown.LocalSpatialBonus = spatialService.EvaluateCandidateSpatialDelta(observation, candidate, routeProfileSvc);
                if (Math.Abs(breakdown.LocalSpatialBonus) > 1e-9)
                    breakdown.Sources.Add("local_spatial");
            }

            var ft = routeProfileSvc.Profile.FormulaTuning ?? new TacticalFormulaParams();

            // 5. 一步可达城市样式匹配（同时覆盖主动建设、额外/免费建设选牌与建造落位）
            if (options.EnableOneStepStyleEval && !string.IsNullOrEmpty(summary.FacilityDefinitionId))
            {
                string preferredStyle = strategicContext?.PrimaryStyleDirection?.CityStyleId ?? string.Empty;
                var boardPlan = strategicContext?.StyleBoardPlan;
                StyleMatchEvaluationResult styleRes = summary.CityBoardSlotIndex >= 0
                    ? styleEvaluator.EvaluatePlacement(observation.View, observation.SeatPlayerId, summary.FacilityDefinitionId, summary.CityBoardSlotIndex, preferredStyle, observation.PublicDefinitions, boardPlan, ft)
                    : summary.CityBoardSlotIndex == -2
                        ? styleEvaluator.EvaluateBestSlotForFacility(observation.View, observation.SeatPlayerId, summary.FacilityDefinitionId, preferredStyle, observation.PublicDefinitions, boardPlan, ft)
                        : null;
                if (styleRes != null)
                {
                    double styleScale = styleRes.ImmediateDeclarationReady ? 1.0 : routeProfileSvc.Profile.CityStyleGapScale;
                    breakdown.StyleMatchBonus = styleRes.BonusScore * styleScale;
                    if (Math.Abs(breakdown.StyleMatchBonus) > 1e-9)
                        breakdown.Sources.Add(styleRes.ImmediateDeclarationReady ? "style_match:immediate_declare" : "style_match:gap_reduced");
                }
            }

            if (candidate.Category == "build_facility")
            {
                // 具体建房行动（build_facility）已逐项精确计入设施直分、建成奖励、实际支付成本、样式逼近分与建房进度加成；
                // 不再叠加面向抽象未知建设效果（delta.BuildFacilityCount，参考基数 30 分）的 facility.build 曲线折算，避免重复计价压垮早中期建房。
                if (!summary.IsOverlayBuild && Math.Abs(routeProfileSvc.Profile.BuildFacilityBoardProgressBonus) > 1e-9)
                {
                    breakdown.BaseNetValue += routeProfileSvc.Profile.BuildFacilityBoardProgressBonus;
                    breakdown.Sources.Add("profile:build_board_progress");
                }
            }

            if (candidate.CommandKind == YC.Domain.Rules.GameCommandKind.MoveCity)
            {
                double moveEffRatio = routeProfileSvc.GetEffectConversionRatio("city.move", round);
                if (Math.Abs(moveEffRatio) > 1e-6)
                {
                    breakdown.StrategicBonus += routeProfileSvc.GetEffectReferenceValue("city.move") * moveEffRatio;
                    breakdown.Sources.Add("l3_effect_curve:city.move");
                }
            }

            if ((candidate.Category == "ability_action" || candidate.Category == "use_special_action") &&
                summary.ConsumesMainAction &&
                Math.Abs(routeProfileSvc.Profile.SpecialActionScale - 1.0) > 1e-6)
            {
                double scale = routeProfileSvc.Profile.SpecialActionScale;
                breakdown.BaseNetValue *= scale;
                breakdown.ConversionDelta *= scale;
                breakdown.Sources.Add("profile:special_action_scale");
            }

            // 6. 条件式左右成对评估
            if (options.EnableConditionPairEval)
            {
                var condEval = ConditionPairEvaluator.Evaluate(observation, candidate, routeProfileSvc);
                if (condEval.IsConditionEntry)
                {
                    breakdown.BaseNetValue = condEval.NetPairedValue;
                    breakdown.ConversionDelta = 0.0;
                    breakdown.PriorFallbackValue = 0.0;
                    breakdown.Sources.Add(condEval.RightSideEmptyOrUnachievable ? "condition_pair:right_empty" : "condition_pair:paired");
                }
            }

            // 7. 长期倾向修正（若存在；弃牌/退还场景取反号，避免把高偏好角色优先弃掉）
            if (options.EnableStrategicBonus && strategicContext != null)
            {
                bool isDiscardOrReturn = candidate.RequestKind == YC.Domain.Rules.ExpansionSetupFlow.BasicCharacterInteraction ||
                                         candidate.RequestKind == "operator.dispatch.return" ||
                                         (!string.IsNullOrEmpty(candidate.RequestKind) &&
                                          candidate.RequestKind.IndexOf("discard", StringComparison.OrdinalIgnoreCase) >= 0);
                if (!isDiscardOrReturn &&
                    !string.IsNullOrEmpty(summary.SourceDefinitionId) &&
                    strategicContext.RolePreferences.TryGetValue(summary.SourceDefinitionId, out double rolePref))
                {
                    breakdown.StrategicBonus += rolePref;
                    breakdown.Sources.Add("strategic:role_pref");
                }
                else if (isDiscardOrReturn && candidate.OptionIds != null && candidate.OptionIds.Count > 0)
                {
                    foreach (string optId in candidate.OptionIds)
                    {
                        var item = observation.View?.ItemZones?.Items?.FirstOrDefault(i => i.ItemId == optId);
                        string defKey = item?.DefinitionId ?? string.Empty;
                        if (!string.IsNullOrEmpty(defKey) &&
                            strategicContext.RolePreferences.TryGetValue(defKey, out double discPref))
                        {
                            breakdown.StrategicBonus -= discPref;
                            breakdown.Sources.Add("strategic:keep_role_pref");
                        }
                    }
                }
                if (!string.IsNullOrEmpty(summary.CityStyleId) &&
                    strategicContext.PrimaryStyleDirection?.CityStyleId == summary.CityStyleId)
                {
                    breakdown.StrategicBonus += ft.PrimaryStyleActionBonus;
                    breakdown.Sources.Add("strategic:primary_style");
                }
                if (strategicContext.ValueAdjustments != null)
                {
                    foreach (var adj in strategicContext.ValueAdjustments)
                    {
                        if (round <= adj.ValidUntilRound &&
                            (adj.TargetKey == summary.SourceDefinitionId || adj.TargetKey == candidate.Category))
                        {
                            breakdown.StrategicBonus += adj.Delta;
                            breakdown.Sources.Add("strategic_adj:" + adj.SourceId);
                        }
                    }
                }
                // 第三层已激活持续区触发器协同：例如持续区存在“影响力被移除时叠标记/返利”或帮派循环时，
                // 每次真实发生的移除己方影响力按第三层动态修饰补偿收益
                int totalRemOwn = Math.Max(0, summary.SelfDelta.RemoveOwnInfluenceCount) +
                                  Math.Max(0, summary.SelfDelta.DelayedRemoveOwnInfluenceCount);
                if (totalRemOwn > 0 && routeProfileSvc.DynamicPricing != null && routeProfileSvc.DynamicPricing.RemoveOwnTriggerBonusPerUse > 0.0)
                {
                    // 已由 routeProfileSvc.EvaluateDelta 在一二层全链路统一计入动态自拆返利，此处仅记录诊断标签，不重复累加
                    breakdown.Sources.Add("strategic:remove_own_trigger_synergy");
                }
                else if (totalRemOwn > 0 && strategicContext.ComboSynergy != null && strategicContext.ComboSynergy.RemoveOwnTriggerBonusPerUse > 0.0)
                {
                    breakdown.StrategicBonus += totalRemOwn * strategicContext.ComboSynergy.RemoveOwnTriggerBonusPerUse;
                    breakdown.Sources.Add("strategic:remove_own_trigger_synergy");
                }
                var variation = strategicContext.TempoVariation;
                if (variation != null && !variation.StopLossTriggered)
                {
                    if (variation.Kind == TempoVariationKind.CompositePowerRush &&
                        round <= 3 &&
                        variation.RedZoneApproachBoost > 0.0 &&
                        candidate.CommandKind == YC.Domain.Rules.GameCommandKind.MoveCity &&
                        !string.IsNullOrEmpty(candidate.TargetId))
                    {
                        string curCity = observation.Self?.CityLocationId ?? string.Empty;
                        int curDist = ComputeMinDistanceToRedZone(curCity);
                        int destDist = ComputeMinDistanceToRedZone(candidate.TargetId);
                        if (destDist < curDist)
                        {
                            breakdown.StrategicBonus += variation.RedZoneApproachBoost;
                            breakdown.Sources.Add("strategic:tempo_composite_red_approach");
                        }
                    }
                    else if (variation.Kind == TempoVariationKind.ShardStarvedOutpost &&
                             variation.StrandedCityTokenDispatchBonus > 0.0 &&
                             candidate.CommandKind == YC.Domain.Rules.GameCommandKind.DispatchInfluence &&
                             !string.IsNullOrEmpty(candidate.SourceId) &&
                             !string.IsNullOrEmpty(observation.Self?.CityLocationId))
                    {
                        var movedInf = observation.View?.Map?.Influences?.FirstOrDefault(i =>
                            i != null && i.PlayerId == observation.SeatPlayerId &&
                            (string.Equals(i.InfluenceId, candidate.SourceId, StringComparison.Ordinal) ||
                             string.Equals(i.SlotId, candidate.SourceId, StringComparison.Ordinal)));
                        if (movedInf != null &&
                            string.Equals(movedInf.LocationId, observation.Self.CityLocationId, StringComparison.Ordinal) &&
                            !string.IsNullOrEmpty(candidate.TargetId))
                        {
                            string destLoc = SpatialValuationService.ExtractLocationIdFromSlotId(candidate.TargetId);
                            if (!string.Equals(destLoc, observation.Self.CityLocationId, StringComparison.Ordinal))
                            {
                                breakdown.StrategicBonus += variation.StrandedCityTokenDispatchBonus;
                                breakdown.Sources.Add("strategic:tempo_outpost_clear_city_token");
                            }
                        }
                    }
                }
                var entPlan = strategicContext.EntrepreneurPlan;
                if (entPlan != null)
                {
                    if (entPlan.NeedInfluenceMajoritySprint)
                    {
                        if (candidate.CommandKind == YC.Domain.Rules.GameCommandKind.DeployInfluence ||
                            summary.SelfDelta.PlaceInfluenceCount > 0 ||
                            summary.SelfDelta.RemoveInfluenceCount > 0)
                        {
                            breakdown.StrategicBonus += 4.5;
                            breakdown.Sources.Add("strategic:ent_influence_majority_sprint");
                        }
                        int remOwn = Math.Max(0, summary.SelfDelta.RemoveOwnInfluenceCount) +
                                     Math.Max(0, summary.SelfDelta.DelayedRemoveOwnInfluenceCount);
                        if (round >= 8 && remOwn > 0)
                        {
                            breakdown.StrategicBonus -= 5.0;
                            breakdown.Sources.Add("strategic:ent_r8_protect_influence");
                        }
                    }
                    if (entPlan.HasPrestigeEngine &&
                        round <= 6 &&
                        candidate.CommandKind == YC.Domain.Rules.GameCommandKind.DeployInfluence &&
                        (observation.Self?.InfluenceSupply ?? 20) <= entPlan.PrestigeGainPerInvestment + 1)
                    {
                        breakdown.StrategicBonus -= 4.5;
                        breakdown.Sources.Add("strategic:ent_preserve_prestige_token");
                    }
                }
            }

            // 8. 对象关系加项（P4：f(R) = R / (H + |R|)，有界 [-L, L]，统一复用 InteractionLedgerService.ComputeRelationBonus）
            double effRelLambda = options.RelationLambda > 0.0 ? ft.RelationLambda * (options.RelationLambda / 5.0) : 0.0;
            if (options.EnableRelationBonus && ledger != null && effRelLambda > 0.0 &&
                summary.DirectPlayerImpacts != null && summary.DirectPlayerImpacts.Count > 0)
            {
                breakdown.RelationBonus = InteractionLedgerService.ComputeRelationBonus(
                    ledger,
                    observation.SeatPlayerId,
                    summary.DirectPlayerImpacts,
                    routeProfileSvc,
                    round,
                    effRelLambda,
                    ft.RelationHalfScale,
                    ft.RelationClampLimit);
                if (Math.Abs(breakdown.RelationBonus) > 1e-9)
                    breakdown.Sources.Add("relation_ledger");
            }

            // 9. 尚未计入的行动机会成本（仅当本次消耗主要行动额度时计入）
            if (summary.ConsumesMainAction && !summary.IsDeclineOrEnd)
            {
                // 若存在不耗主行动的免费宣告，自然让免费宣告净分更高；在耗主行动动作间比较时为统一常数偏移
                breakdown.ActionOpportunityCost = ft.MainActionOpportunityBaseCost * routeProfileSvc.Profile.ActionOpportunityCostScale;
            }

            breakdown.CoverageRatio = summary.CoverageLevel == ValuationCoverageLevel.Full ? 1.0 :
                summary.CoverageLevel == ValuationCoverageLevel.Partial ? 0.5 : 0.0;
            if (summary.CoverageGaps != null) breakdown.CoverageGaps.AddRange(summary.CoverageGaps);

            breakdown.FinalScore = breakdown.BaseNetValue
                                 + breakdown.ConversionDelta
                                 + breakdown.PriorFallbackValue
                                 + breakdown.LocalSpatialBonus
                                 + breakdown.StyleMatchBonus
                                 + breakdown.StrategicBonus
                                 + breakdown.RelationBonus
                                 - breakdown.ActionOpportunityCost;

            return breakdown;
        }

        public BotDecision SelectDecision(
            BotObservation observation,
            IReadOnlyList<BotCandidate> candidates,
            StrategicContext strategicContext,
            InteractionLedger ledger,
            CurrentOperationIntent operationIntent,
            Random botRandom)
        {
            if (observation == null) throw new ArgumentNullException(nameof(observation));
            if (candidates == null || candidates.Count == 0) return null;

            var sw = Stopwatch.StartNew();
            if (options.EnableStrategicBonus && observation.OpenRequests.Count > 0 &&
                phaseDecisionService.TrySelectPhaseCandidate(observation, candidates, strategicContext, ledger, out var phaseChosen, out var phaseBreakdown))
            {
                sw.Stop();
                return new BotDecision
                {
                    GameId = observation.GameId,
                    PlayerId = observation.SeatPlayerId,
                    Round = observation.Round,
                    Phase = observation.Phase.ToString(),
                    StateRevision = observation.StateRevision,
                    RequestId = phaseChosen.RequestId,
                    SelectedCandidateId = phaseChosen.CandidateId,
                    CommandKind = phaseChosen.CommandKind.ToString(),
                    ProfileVersion = ResolveProfileForObservation(observation, strategicContext).Profile.ProfileVersion,
                    StrategyVersion = strategicContext?.StrategyVersion ?? "none",
                    DifficultyId = PolicyId,
                    StyleId = ResolveStyleLabel(),
                    Breakdown = phaseBreakdown,
                    SelectionProbability = 1.0,
                    ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds
                };
            }

            bool hasPlayableAccept = candidates.Any(x =>
                x?.EffectSummary != null &&
                !x.EffectSummary.IsDeclineOrEnd &&
                x.Category != "settlement.optional_insertion");
            var scored = new List<(BotCandidate Candidate, ScoreBreakdown Breakdown)>(candidates.Count);
            foreach (var c in candidates)
            {
                if (c.Category == "route_select.cancel" && candidates.Count > 1) continue;
                if (hasPlayableAccept && c.Category == "interaction.decline" &&
                    (c.RequestKind == "effect.resource.payment_choice" ||
                     c.RequestKind == "effect.resource.payment_confirmation" ||
                     c.RequestKind == "effect.resource.payment_substitution_allocation") &&
                    !ShouldKeepPaymentDeclineCandidate(observation, c))
                {
                    continue;
                }
                scored.Add((c, ScoreCandidate(observation, c, strategicContext, ledger, operationIntent)));
            }
            if (scored.Count == 0)
            {
                foreach (var c in candidates)
                    scored.Add((c, ScoreCandidate(observation, c, strategicContext, ledger, operationIntent)));
            }

            // 复合特殊行动动态主行动对齐：若某特殊行动附带“白嫖收益 + 立即/额外执行 1 次指定主行动”，
            // 按其允许的主行动类别在当前允许池中取实际最高分并补足与静态 action.main 的差值（不设 18 分硬封顶），
            // 确保核心商业区等严格占优特殊行动在要建房/开车/探索时不会被高分裸动作反向压过。
            if (observation.OpenRequests.Count == 0 && scored.Count > 1)
            {
                string MapAllowedActionCategory(string actType)
                {
                    if (string.IsNullOrEmpty(actType)) return string.Empty;
                    switch (actType.Trim().ToLowerInvariant())
                    {
                        case "build": return "build_facility";
                        case "explore": return "explore_location";
                        case "move_city": return "move_city";
                        case "deploy": return "deploy_influence";
                        case "dispatch": return "dispatch_influence";
                        default: return string.Empty;
                    }
                }

                bool IsBasicMainCategory(string cat) =>
                    cat == "build_facility" || cat == "explore_location" || cat == "move_city" ||
                    cat == "deploy_influence" || cat == "dispatch_influence";

                double mainRef = valueProfileService.Profile.EffectReferenceValues.TryGetValue("action.main", out var mainRefEntry) && mainRefEntry != null
                    ? mainRefEntry.DefaultValue
                    : 20.0;

                for (int i = 0; i < scored.Count; i++)
                {
                    var cand = scored[i].Candidate;
                    var sum = cand.EffectSummary;
                    if ((cand.Category != "ability_action" && cand.Category != "use_special_action") ||
                        sum == null || !sum.ConsumesMainAction || sum.SelfDelta == null || sum.SelfDelta.MainActionCount <= 0)
                    {
                        continue;
                    }

                    HashSet<string> allowedCats = null;
                    if (sum.AllowedWrappedMainActions != null && sum.AllowedWrappedMainActions.Count > 0)
                    {
                        allowedCats = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var actType in sum.AllowedWrappedMainActions)
                        {
                            string mapped = MapAllowedActionCategory(actType);
                            if (!string.IsNullOrEmpty(mapped)) allowedCats.Add(mapped);
                        }
                        if (allowedCats.Count == 0) allowedCats = null;
                    }

                    double bestAllowedGross = double.NegativeInfinity;
                    for (int j = 0; j < scored.Count; j++)
                    {
                        string cat = scored[j].Candidate.Category;
                        if (allowedCats != null ? !allowedCats.Contains(cat) : !IsBasicMainCategory(cat))
                            continue;
                        // 使用扣除 ActionOpportunityCost 之前的毛值，避免“外层特殊行动 + 被包装主行动”双扣机会成本
                        double gross = scored[j].Breakdown.FinalScore + scored[j].Breakdown.ActionOpportunityCost;
                        if (gross > bestAllowedGross)
                            bestAllowedGross = gross;
                    }

                    double specialScale = scored[i].Breakdown.Sources.Contains("profile:special_action_scale")
                        ? ResolveProfileForObservation(observation, strategicContext).Profile.SpecialActionScale
                        : 1.0;
                    double currentMainContrib = mainRef * specialScale;

                    if (bestAllowedGross > currentMainContrib)
                    {
                        double uplift = bestAllowedGross - currentMainContrib;
                        scored[i].Breakdown.BaseNetValue += uplift;
                        scored[i].Breakdown.FinalScore += uplift;
                        scored[i].Breakdown.Sources.Add("composite_special:best_main_floor");
                    }
                }
            }

            int chosenIdx = 0;
            double prob = 1.0;

            if (options.Temperature <= 1e-6 || scored.Count == 1)
            {
                double bestScore = double.NegativeInfinity;
                var ties = new List<int>();
                for (int i = 0; i < scored.Count; i++)
                {
                    double s = scored[i].Breakdown.FinalScore;
                    if (s > bestScore + 1e-6)
                    {
                        bestScore = s;
                        ties.Clear();
                        ties.Add(i);
                    }
                    else if (Math.Abs(s - bestScore) <= 1e-6)
                    {
                        ties.Add(i);
                    }
                }
                chosenIdx = ties.Count == 1 ? ties[0] : ties[(botRandom ?? new Random()).Next(ties.Count)];
                prob = 1.0 / ties.Count;
            }
            else
            {
                // 采样前过滤显著劣于“放弃/结束”基准的净负收益可选分支，避免非零温度主动执行自毁可选操作
                var samplingPool = scored;
                bool hasDeclineFloor = false;
                double declineFloor = double.NegativeInfinity;
                for (int i = 0; i < scored.Count; i++)
                {
                    if (scored[i].Candidate.EffectSummary != null && scored[i].Candidate.EffectSummary.IsDeclineOrEnd)
                    {
                        hasDeclineFloor = true;
                        if (scored[i].Breakdown.FinalScore > declineFloor)
                            declineFloor = scored[i].Breakdown.FinalScore;
                    }
                }
                if (hasDeclineFloor)
                {
                    var filtered = scored
                        .Where(x => (x.Candidate.EffectSummary != null && x.Candidate.EffectSummary.IsDeclineOrEnd) ||
                                    x.Breakdown.FinalScore >= declineFloor - 1.5)
                        .ToList();
                    if (filtered.Count > 0)
                        samplingPool = filtered;
                }

                // 二阶段类别分层 Softmax：先按动作类别/命令分组竞争，再在选中组内采样，防止同构大数量候选稀释稀有高价值类别
                var rng = botRandom ?? new Random();
                var groupIndices = new List<List<int>>();
                var groupKeyToIndex = new Dictionary<string, int>(StringComparer.Ordinal);
                for (int i = 0; i < samplingPool.Count; i++)
                {
                    var cand = samplingPool[i].Candidate;
                    string groupKey = !string.IsNullOrEmpty(cand.Category) ? cand.Category : cand.CommandKind.ToString();
                    if (!groupKeyToIndex.TryGetValue(groupKey, out int gIdx))
                    {
                        gIdx = groupIndices.Count;
                        groupKeyToIndex[groupKey] = gIdx;
                        groupIndices.Add(new List<int>());
                    }
                    groupIndices[gIdx].Add(i);
                }

                double[] groupMax = new double[groupIndices.Count];
                double globalMax = double.NegativeInfinity;
                for (int g = 0; g < groupIndices.Count; g++)
                {
                    double maxG = double.NegativeInfinity;
                    foreach (int idx in groupIndices[g])
                    {
                        double s = samplingPool[idx].Breakdown.FinalScore;
                        if (s > maxG) maxG = s;
                    }
                    groupMax[g] = maxG;
                    if (maxG > globalMax) globalMax = maxG;
                }

                double[] groupWeights = new double[groupIndices.Count];
                double totalGroupWeight = 0.0;
                for (int g = 0; g < groupIndices.Count; g++)
                {
                    double wg = Math.Exp(Math.Max(-20.0, Math.Min(0.0, (groupMax[g] - globalMax) / options.Temperature)));
                    groupWeights[g] = wg;
                    totalGroupWeight += wg;
                }

                double pickGroup = rng.NextDouble() * totalGroupWeight;
                double accGroup = 0.0;
                int chosenGroup = groupIndices.Count - 1;
                for (int g = 0; g < groupIndices.Count; g++)
                {
                    accGroup += groupWeights[g];
                    if (pickGroup <= accGroup || g == groupIndices.Count - 1)
                    {
                        chosenGroup = g;
                        break;
                    }
                }

                double probGroup = groupWeights[chosenGroup] / Math.Max(1e-9, totalGroupWeight);
                var members = groupIndices[chosenGroup];
                if (members.Count == 1)
                {
                    chosenIdx = scored.IndexOf(samplingPool[members[0]]);
                    prob = probGroup;
                }
                else
                {
                    double maxInGroup = groupMax[chosenGroup];
                    double[] intraWeights = new double[members.Count];
                    double totalIntra = 0.0;
                    for (int m = 0; m < members.Count; m++)
                    {
                        double wi = Math.Exp(Math.Max(-20.0, Math.Min(0.0, (samplingPool[members[m]].Breakdown.FinalScore - maxInGroup) / options.Temperature)));
                        intraWeights[m] = wi;
                        totalIntra += wi;
                    }
                    double pickMember = rng.NextDouble() * totalIntra;
                    double accMember = 0.0;
                    int chosenMember = members.Count - 1;
                    for (int m = 0; m < members.Count; m++)
                    {
                        accMember += intraWeights[m];
                        if (pickMember <= accMember || m == members.Count - 1)
                        {
                            chosenMember = m;
                            break;
                        }
                    }
                    chosenIdx = scored.IndexOf(samplingPool[members[chosenMember]]);
                    prob = probGroup * (intraWeights[chosenMember] / Math.Max(1e-9, totalIntra));
                }
            }

            var chosen = scored[chosenIdx];
            sw.Stop();
            return new BotDecision
            {
                GameId = observation.GameId,
                PlayerId = observation.SeatPlayerId,
                Round = observation.Round,
                Phase = observation.Phase.ToString(),
                StateRevision = observation.StateRevision,
                RequestId = chosen.Candidate.RequestId,
                SelectedCandidateId = chosen.Candidate.CandidateId,
                CommandKind = chosen.Candidate.CommandKind.ToString(),
                ProfileVersion = valueProfileService.Profile.ProfileVersion,
                StrategyVersion = strategicContext?.StrategyVersion ?? "none",
                DifficultyId = PolicyId,
                StyleId = ResolveStyleLabel(),
                Breakdown = chosen.Breakdown,
                SelectionProbability = prob,
                ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds
            };
        }

        private string ResolveStyleLabel()
        {
            if (!options.EnableRelationBonus || options.RelationLambda <= 1e-9) return "neutral";
            return options.RelationLambda >= 9.0 ? "vindictive" : "balanced";
        }

        private int ComputeMinDistanceToRedZone(string startLocId)
        {
            if (string.IsNullOrEmpty(startLocId) || spatialService == null) return 99;
            return spatialService.GetDistanceToRedZone(startLocId);
        }

        private static bool ShouldKeepPaymentDeclineCandidate(BotObservation observation, BotCandidate declineCandidate)
        {
            if (declineCandidate == null || declineCandidate.RequestKind != "effect.resource.payment_confirmation")
                return false;
            var req = observation?.OpenRequests?.FirstOrDefault(r => r != null && r.InteractionId == declineCandidate.RequestId);
            var props = req?.PromptParameters?.Properties;
            if (props == null) return false;

            var canPayVal = props.FirstOrDefault(p => p.Name == "canPay")?.Value;
            if (canPayVal?.Kind == NormalizedValueKind.Boolean && !canPayVal.BooleanValue)
                return true;

            string sourceKind = props.FirstOrDefault(p => p.Name == "sourceKind")?.Value?.StringValue;
            if (string.Equals(sourceKind, "condition", StringComparison.OrdinalIgnoreCase))
                return true;

            string ruleCondOwnerId = props.FirstOrDefault(p => p.Name == "ruleConditionOwnerEffectId")?.Value?.StringValue;
            return !string.IsNullOrEmpty(ruleCondOwnerId);
        }
    }
}
