using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using YC.AI.Config;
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
        /// <summary>房间关系风格倍率（Neutral=0, Balanced=1, Vindictive=2）；非空时唯一生效，不再与 FormulaTuning.RelationLambda 重复相乘。</summary>
        public double? RelationStyleScale;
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
        private readonly IMapQueryService mapQuery;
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
            this.mapQuery = mapQuery;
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
                    ? DynamicMarginalPricingService.BindObservation(routeBaseSvc, observation, strategicContext, mapQuery)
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
                ? DynamicMarginalPricingService.BindObservation(staticComposedSvc, observation, strategicContext, mapQuery)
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

        public string ComputeEffectiveConfigFingerprint(BotObservation observation, StrategicContext strategicContext)
        {
            var resolved = ResolveProfileForObservation(observation, strategicContext);
            string envKey = ValueProfileFactory.ResolveRuleEnvironmentKey(observation?.View);
            return BotConfigResolver.ComputeConfigFingerprint(resolved?.Profile, options, envKey, Version, PolicyId);
        }

        public ScoreBreakdown ScoreCandidate(
            BotObservation observation,
            BotCandidate candidate,
            StrategicContext strategicContext,
            InteractionLedger ledger,
            CurrentOperationIntent operationIntent)
        {
            return ScoreCandidateCore(observation, candidate, strategicContext, ledger, operationIntent, compositeMainFloorByCategory: null, freezeBreakdown: true, preResolvedProfileSvc: null);
        }

        private ScoreBreakdown ScoreCandidateCore(
            BotObservation observation,
            BotCandidate candidate,
            StrategicContext strategicContext,
            InteractionLedger ledger,
            CurrentOperationIntent operationIntent,
            IReadOnlyDictionary<string, double> compositeMainFloorByCategory,
            bool freezeBreakdown,
            ValueProfileService preResolvedProfileSvc = null)
        {
            var breakdown = new ScoreBreakdown();
            if (observation == null || candidate == null) return breakdown;

            int round = Math.Max(1, observation.Round);
            var summary = candidate.EffectSummary ?? new CandidateEffectSummary();
            var routeProfileSvc = preResolvedProfileSvc ?? ResolveProfileForObservation(observation, strategicContext);

            // 严格按付款人、独立操作边界与具体费用步骤核对投影已确认收据：
            // 兄弟条件式、其他玩家、未提交/失败/已取消步骤及同操作下的另一笔独立费用绝不抵扣当前候选
            AssetDelta confirmedPaidForCurrentRoot = null;
            bool hasUnreconciledLegacyReceipt = false;
            if (operationIntent != null && operationIntent.IsActive)
            {
                var reqView = !string.IsNullOrEmpty(candidate.RequestId)
                    ? observation.OpenRequests?.FirstOrDefault(r => r != null && r.InteractionId == candidate.RequestId)
                    : null;
                if (operationIntent.TryGetApplicableConfirmedPaid(
                    observation.View, observation.SeatPlayerId, candidate, reqView, out var paidDelta))
                {
                    confirmedPaidForCurrentRoot = paidDelta;
                }
                // 混合收据（同根并存已核实 + 待核实旧收据）必须独立记录缺口标记，绝不因存在已核实收据而静默跳过
                if (operationIntent.HasApplicableUnreconciledLegacyReceipts(
                    observation.View, observation.SeatPlayerId, candidate, reqView))
                {
                    hasUnreconciledLegacyReceipt = true;
                }
            }

            // 1. 统一核心评估：基础资产（全程统一 8 回合曲线） + 补动/亏动 + 机制奖励 + 对抗损益
            double overflowActionVal = EffectSpecValuationAnalyzer.ResolveMarginalActionValue(strategicContext, routeProfileSvc);
            double lostActionVal = EffectSpecValuationAnalyzer.ResolveLostActionValue(strategicContext, routeProfileSvc);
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
                opponentImpactTags: oppTags,
                lostActionValue: lostActionVal);

            breakdown.BaseNetValue = core.BaseNetValue + core.ExtraBudgetValue + core.MechanismScoreBonus + core.OpponentImpactValue;
            breakdown.ConversionDelta = core.ConversionDelta;
            if (core.UsedEndgameRounding)
            {
                breakdown.Sources.Add("valuation:endgame_rounding");
            }

            if (confirmedPaidForCurrentRoot != null && candidate.KnownCost != null && !candidate.KnownCost.IsZero())
            {
                // 仅按投影已确认付款收据与当前候选待付成本的交集移除已付部分，避免重复扣款或超额虚退
                var overlappedPaid = new AssetDelta
                {
                    Originium = Math.Min(Math.Max(0, candidate.KnownCost.Originium), Math.Max(0, confirmedPaidForCurrentRoot.Originium)),
                    OriginiumShard = Math.Min(Math.Max(0, candidate.KnownCost.OriginiumShard), Math.Max(0, confirmedPaidForCurrentRoot.OriginiumShard)),
                    Iron = Math.Min(Math.Max(0, candidate.KnownCost.Iron), Math.Max(0, confirmedPaidForCurrentRoot.Iron)),
                    PureOriginium = Math.Min(Math.Max(0, candidate.KnownCost.PureOriginium), Math.Max(0, confirmedPaidForCurrentRoot.PureOriginium)),
                    GoldVoucher = Math.Min(Math.Max(0, candidate.KnownCost.GoldVoucher), Math.Max(0, confirmedPaidForCurrentRoot.GoldVoucher)),
                    Score = Math.Min(Math.Max(0, candidate.KnownCost.Score), Math.Max(0, confirmedPaidForCurrentRoot.Score))
                };
                if (!overlappedPaid.IsZero())
                {
                    var alreadyPaidVal = routeProfileSvc.EvaluateDelta(overlappedPaid, round, false);
                    breakdown.BaseNetValue += alreadyPaidVal.BaseNetValue;
                    breakdown.Sources.Add("intent:exclude_confirmed_paid_receipt");
                }
            }
            if (hasUnreconciledLegacyReceipt)
            {
                breakdown.Sources.Add("intent:legacy_receipt_unreconciled_gap");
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
                breakdown.LocalSpatialBonus = spatialService.EvaluateCandidateSpatialDelta(observation, candidate, routeProfileSvc, strategicContext);
                if (Math.Abs(breakdown.LocalSpatialBonus) > 1e-9)
                    breakdown.Sources.Add("local_spatial");
            }

            var ft = routeProfileSvc.Profile.FormulaTuning ?? new TacticalFormulaParams();

            // 5. 一步可达城市样式匹配（同时覆盖主动建设、额外/免费建设选牌、建造落位与互斥样式宣告机会成本）
            int estRemainingBuildOpps = EstimateRemainingBuildOpportunities(observation);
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
                    int buildsAfterThis = Math.Max(0, estRemainingBuildOpps - (summary.ConsumesMainAction ? 1 : 0));
                    if (!styleRes.ImmediateDeclarationReady && buildsAfterThis <= 0)
                    {
                        // 本次建设后已无任何后续补建机会，未成型样式的缺格推进价值归零，禁止给不可达样式加分
                        breakdown.StyleMatchBonus = 0.0;
                        breakdown.Sources.Add("style_match:unreachable_last_build");
                    }
                    else
                    {
                        double styleScale = styleRes.ImmediateDeclarationReady ? 1.0 : routeProfileSvc.Profile.CityStyleGapScale;
                        breakdown.StyleMatchBonus = styleRes.BonusScore * styleScale;
                        if (Math.Abs(breakdown.StyleMatchBonus) > 1e-9)
                            breakdown.Sources.Add(styleRes.ImmediateDeclarationReady ? "style_match:immediate_declare" : "style_match:gap_reduced");
                    }
                }
            }

            // 5b. 宣告城市样式的设施互斥机会成本评估：直接接入 EvaluateMutuallyExclusiveStyleChoices 与 ActiveGoals（若构建器已核算则只记诊断不双扣）
            if (options.EnableOneStepStyleEval &&
                candidate.Category == "declare_city_style" &&
                !string.IsNullOrEmpty(summary.CityStyleId))
            {
                if (summary.StyleExclusivityEvaluated)
                {
                    if (summary.StyleExclusivityOpportunityPenalty > 1e-6 && !string.IsNullOrEmpty(summary.StyleExclusivityForegoneId))
                    {
                        breakdown.Sources.Add($"style_exclusivity:foregone:{summary.StyleExclusivityForegoneId}=-{summary.StyleExclusivityOpportunityPenalty:F2}");
                    }
                    if (summary.StyleExclusivityRemainingStyles != null && summary.StyleExclusivityRemainingStyles.Count > 0)
                    {
                        breakdown.Sources.Add("style_exclusivity:remaining=" + string.Join(",", summary.StyleExclusivityRemainingStyles));
                    }
                }
                else
                {
                    var candidateStyleIds = CollectCompetingCityStyleIds(observation, strategicContext, summary.CityStyleId);
                    if (candidateStyleIds.Count > 1)
                    {
                        double scoreUnitVal = routeProfileSvc.GetBaseUnitPrice(AssetValueKind.Score);
                        double estBuildNetCost = ComputeStyleExclusivitySlotFrictionCost(routeProfileSvc, ft);
                        int maxFeasibleLargeMissing = GetMaxFeasibleLargeStyleMissingForRound(Math.Max(1, observation.Round));
                        bool allowOverlay = strategicContext?.StyleBoardPlan?.PreferDeclareBeforeOverlay == true;
                        Dictionary<string, IReadOnlyList<int>> explicitSlotsMap = null;
                        if (candidate.Command?.Parameters != null &&
                            candidate.Command.Parameters.TryGetValue("usedCityBoardSlotIndexes", out string rawSlotCsv))
                        {
                            var parsedSlots = new List<int>();
                            var seenSlots = new HashSet<int>();
                            bool allTokensValid = !string.IsNullOrWhiteSpace(rawSlotCsv);
                            if (allTokensValid)
                            {
                                foreach (string tok in rawSlotCsv.Split(','))
                                {
                                    string trimmed = tok.Trim();
                                    if (!int.TryParse(trimmed, out int sIdx) || !seenSlots.Add(sIdx))
                                    {
                                        allTokensValid = false;
                                        break;
                                    }
                                    parsedSlots.Add(sIdx);
                                }
                            }
                            explicitSlotsMap = new Dictionary<string, IReadOnlyList<int>>(StringComparer.Ordinal)
                            {
                                [summary.CityStyleId] = (allTokensValid && parsedSlots.Count > 0)
                                    ? (IReadOnlyList<int>)parsedSlots
                                    : Array.Empty<int>()
                            };
                        }
                        var exclusives = styleEvaluator.EvaluateMutuallyExclusiveStyleChoices(
                            observation.View,
                            observation.SeatPlayerId,
                            candidateStyleIds,
                            scoreUnitVal,
                            estRemainingBuildOpps,
                            estBuildNetCost,
                            observation.PublicDefinitions,
                            allowOverlay,
                            explicitSlotsMap,
                            firstUnlockEngineBonusesByStyleId: null,
                            maxFeasibleLargeStyleMissing: maxFeasibleLargeMissing);
                        var selfEval = exclusives.FirstOrDefault(e =>
                            e != null && string.Equals(e.StyleId, summary.CityStyleId, StringComparison.Ordinal));
                        if (selfEval != null && selfEval.ImmediateReady)
                        {
                            if (selfEval.ForegoneAlternativeValue > 1e-6)
                            {
                                // 净机会成本：扣除消耗共享设施对竞争样式造成的精确净值损失（可被剩余并行可达替代收益部分冲抵）
                                double oppPenalty = Math.Max(0.0, selfEval.ForegoneAlternativeValue - selfEval.RemainingAlternativeValue);
                                if (oppPenalty > 1e-6)
                                {
                                    breakdown.StyleMatchBonus -= oppPenalty;
                                    breakdown.Sources.Add($"style_exclusivity:foregone:{selfEval.ForegoneAlternativeStyleId}=-{oppPenalty:F2}");
                                }
                            }
                            if (selfEval.RemainingReachableStyleIds != null && selfEval.RemainingReachableStyleIds.Count > 0)
                            {
                                breakdown.Sources.Add("style_exclusivity:remaining=" + string.Join(",", selfEval.RemainingReachableStyleIds));
                            }
                        }
                    }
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

            bool hasEmbeddedMainAction =
                (candidate.Category == "ability_action" || candidate.Category == "use_special_action") &&
                summary.ConsumesMainAction &&
                summary.SelfDelta != null &&
                summary.SelfDelta.MainActionCount > 0 &&
                (summary.IncludesWholeActionBudget ||
                 summary.ExtraActionCount <= 0 ||
                 summary.SelfDelta.MainActionCount > summary.ExtraActionCount);
            double embeddedMainContrib = hasEmbeddedMainAction
                ? routeProfileSvc.GetEffectValue("action.main", round)
                : 0.0;

            if ((candidate.Category == "ability_action" || candidate.Category == "use_special_action") &&
                summary.ConsumesMainAction &&
                Math.Abs(routeProfileSvc.Profile.SpecialActionScale - 1.0) > 1e-6)
            {
                double scale = routeProfileSvc.Profile.SpecialActionScale;
                if (hasEmbeddedMainAction)
                {
                    // 内嵌主行动本体不参与特殊行动倍率缩放，仅缩放特动自身增量部分
                    breakdown.BaseNetValue = embeddedMainContrib + (breakdown.BaseNetValue - embeddedMainContrib) * scale;
                }
                else
                {
                    breakdown.BaseNetValue *= scale;
                }
                breakdown.ConversionDelta *= scale;
                breakdown.Sources.Add("profile:special_action_scale");
            }

            // 6. 条件式左右成对评估（仅补全缺口或右式不可达修正，不再一刀切覆盖对手影响/兄弟收益/转化明细）
            if (options.EnableConditionPairEval)
            {
                var condEval = ConditionPairEvaluator.Evaluate(observation, candidate, routeProfileSvc);
                if (condEval.IsConditionEntry)
                {
                    if (condEval.RightSideEmptyOrUnachievable)
                    {
                        double currentSelfPart = core.BaseNetValue + core.ConversionDelta;
                        double targetSelfPart = condEval.NetPairedValue;
                        double delta = targetSelfPart - currentSelfPart;
                        breakdown.BaseNetValue += delta;
                        breakdown.Sources.Add("condition_pair:right_empty_adjusted");
                    }
                    else if (summary.CoverageLevel != ValuationCoverageLevel.Full &&
                             summary.SelfDelta.IsZero() &&
                             Math.Abs(core.MechanismScoreBonus) <= 1e-6)
                    {
                        breakdown.BaseNetValue += condEval.NetPairedValue;
                        breakdown.Sources.Add("condition_pair:paired_supplement");
                    }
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
                bool appliedActiveStyleGoal = false;
                if (!string.IsNullOrEmpty(summary.CityStyleId) && strategicContext.ActiveGoals != null)
                {
                    var matchedGoal = strategicContext.ActiveGoals.FirstOrDefault(g =>
                        g != null &&
                        g.IsFeasible &&
                        string.Equals(g.Category, "city_style", StringComparison.Ordinal) &&
                        string.Equals(g.DefinitionId, summary.CityStyleId, StringComparison.Ordinal) &&
                        round <= g.LatestUsefulRound &&
                        g.CompletedCount < g.FinalTargetCount);
                    if (matchedGoal != null)
                    {
                        // 同一战略目标收益严格只进一次总分（不再与旧版 primary_style 或候选构建器固定分重复累加）
                        double goalBonus = ft.PrimaryStyleActionBonus;
                        if (matchedGoal.ExpectedMarginalValue > 1e-6)
                            goalBonus = Math.Max(goalBonus, Math.Min(ft.ActiveStyleGoalCap, matchedGoal.ExpectedMarginalValue * ft.ActiveStyleGoalMarginalScale));
                        breakdown.StrategicBonus += goalBonus;
                        breakdown.Sources.Add("strategic:active_goal:" + matchedGoal.GoalKey);
                        appliedActiveStyleGoal = true;
                    }
                }
                if (!appliedActiveStyleGoal &&
                    !string.IsNullOrEmpty(summary.CityStyleId) &&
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
                            breakdown.StrategicBonus += ft.EntrepreneurMajoritySprintBonus;
                            breakdown.Sources.Add("strategic:ent_influence_majority_sprint");
                        }
                        int remOwn = Math.Max(0, summary.SelfDelta.RemoveOwnInfluenceCount) +
                                     Math.Max(0, summary.SelfDelta.DelayedRemoveOwnInfluenceCount);
                        if (round >= 8 && remOwn > 0)
                        {
                            breakdown.StrategicBonus -= ft.EntrepreneurR8ProtectInfPenalty;
                            breakdown.Sources.Add("strategic:ent_r8_protect_influence");
                        }
                    }
                    if (entPlan.HasPrestigeEngine &&
                        round <= 6 &&
                        candidate.CommandKind == YC.Domain.Rules.GameCommandKind.DeployInfluence &&
                        (observation.Self?.InfluenceSupply ?? 20) <= entPlan.PrestigeGainPerInvestment + 1)
                    {
                        breakdown.StrategicBonus -= ft.EntrepreneurPreservePrestigePenalty;
                        breakdown.Sources.Add("strategic:ent_preserve_prestige_token");
                    }
                }
            }

            // 7b. 阶段特征贡献（T0 企业家组合 / T1 选企偏置 / T4 基础卡退还），统一纳入唯一评分入口，不再绕过选择器
            if (options.EnableStrategicBonus)
            {
                double phaseAdj = phaseDecisionService.ComputePhaseAdjustment(observation, candidate, strategicContext, routeProfileSvc, out string phaseTag);
                if (Math.Abs(phaseAdj) > 1e-9)
                {
                    breakdown.StrategicBonus += phaseAdj;
                    if (!string.IsNullOrEmpty(phaseTag))
                        breakdown.Sources.Add(phaseTag);
                }
            }

            // 7c. 复合特殊行动内嵌主行动基准精确对齐（在评分冻结前完成，禁止选择后二次篡改 ScoreBreakdown）
            // 扣除实际通过 routeProfileSvc.GetEffectValue("action.main", round) 计入的第 1 动估值，并双向精确替换为盘面最优允许主行动毛分 bestAllowedGross
            if (compositeMainFloorByCategory != null && hasEmbeddedMainAction)
            {
                double bestAllowedGross = ResolveBestAllowedMainGross(summary, compositeMainFloorByCategory);
                if (!double.IsNegativeInfinity(bestAllowedGross))
                {
                    double alignDelta = bestAllowedGross - embeddedMainContrib;
                    if (Math.Abs(alignDelta) > 1e-9)
                    {
                        breakdown.BaseNetValue += alignDelta;
                        breakdown.Sources.Add("composite_special:best_main_floor");
                    }
                }
            }

            // 8. 对象关系加项（P4：f(R) = R / (H + |R|)，有界 [-L, L]，关系公式只读一次模型系数再乘风格倍率）
            double effRelLambda = BotConfigResolver.ResolveEffectiveRelationLambda(routeProfileSvc.Profile, options);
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
                    ft.RelationClampLimit,
                    observation.View);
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

            int selfPid = observation.SeatPlayerId;
            var certainty = summary.CoverageLevel == ValuationCoverageLevel.Full
                ? ScoreValueCertainty.Confirmed
                : (summary.CoverageLevel == ValuationCoverageLevel.Partial ? ScoreValueCertainty.Estimated : ScoreValueCertainty.Unknown);
            if (Math.Abs(breakdown.BaseNetValue) > 1e-12)
                breakdown.AddEntry("core.base_net", selfPid, "base_net", breakdown.BaseNetValue, isDirectScore: summary.SelfDelta?.Score != 0, certainty: certainty);
            if (Math.Abs(breakdown.ConversionDelta) > 1e-12)
                breakdown.AddEntry("core.conversion_delta", selfPid, "conversion", breakdown.ConversionDelta, certainty: ScoreValueCertainty.Estimated);
            if (Math.Abs(breakdown.PriorFallbackValue) > 1e-12)
                breakdown.AddEntry("core.prior_fallback", selfPid, "fallback", breakdown.PriorFallbackValue, certainty: ScoreValueCertainty.Approximate);
            if (Math.Abs(breakdown.LocalSpatialBonus) > 1e-12)
                breakdown.AddEntry("spatial.local_delta", selfPid, "spatial", breakdown.LocalSpatialBonus, certainty: ScoreValueCertainty.Estimated);
            if (Math.Abs(breakdown.StyleMatchBonus) > 1e-12)
                breakdown.AddEntry("style.one_step_match", selfPid, "style", breakdown.StyleMatchBonus, certainty: ScoreValueCertainty.Estimated);
            if (Math.Abs(breakdown.StrategicBonus) > 1e-12)
                breakdown.AddEntry("strategic.context_delta", selfPid, "strategic", breakdown.StrategicBonus, certainty: ScoreValueCertainty.Estimated);
            if (Math.Abs(breakdown.RelationBonus) > 1e-12)
                breakdown.AddEntry("ledger.relation_bias", selfPid, "relation", breakdown.RelationBonus, certainty: ScoreValueCertainty.Confirmed);
            if (Math.Abs(breakdown.ActionOpportunityCost) > 1e-12)
                breakdown.AddEntry("budget.main_action_opportunity_cost", selfPid, "opportunity_cost", -breakdown.ActionOpportunityCost, certainty: ScoreValueCertainty.Estimated);

            if (freezeBreakdown)
            {
                breakdown.Freeze();
                if (!breakdown.ValidateIntegrity(out string integrityErr))
                {
                    throw new InvalidOperationException("ScoreBreakdown 完整性校验失败: " + integrityErr);
                }
            }

            return breakdown;
        }

        private static string MapAllowedMainActionCategory(string actType)
        {
            if (string.IsNullOrEmpty(actType)) return string.Empty;
            switch (actType.Trim().ToLowerInvariant())
            {
                case "build": return "build_facility";
                case "explore": return "explore_location";
                case "move_city": return "move_city";
                case "deploy": return "deploy_influence";
                case "dispatch": return "dispatch_influence";
                case "special": return "non_composite_special";
                default: return string.Empty;
            }
        }

        private static bool IsBasicMainActionCategory(string cat) =>
            cat == "build_facility" || cat == "explore_location" || cat == "move_city" ||
            cat == "deploy_influence" || cat == "dispatch_influence";

        private static bool IsAllowedWrappedMainCategory(string cat) =>
            IsBasicMainActionCategory(cat) || cat == "non_composite_special";

        private static bool IsNonCompositeMainSpecialCandidate(BotCandidate c) =>
            c != null &&
            (c.Category == "ability_action" || c.Category == "use_special_action") &&
            c.EffectSummary != null &&
            c.EffectSummary.ConsumesMainAction &&
            (c.EffectSummary.SelfDelta == null || c.EffectSummary.SelfDelta.MainActionCount <= 0);

        private static double ResolveBestAllowedMainGross(
            CandidateEffectSummary summary,
            IReadOnlyDictionary<string, double> bestGrossByCategory)
        {
            if (bestGrossByCategory == null || bestGrossByCategory.Count == 0)
                return double.NegativeInfinity;

            HashSet<string> allowedCats = null;
            if (summary?.AllowedWrappedMainActions != null && summary.AllowedWrappedMainActions.Count > 0)
            {
                allowedCats = new HashSet<string>(StringComparer.Ordinal);
                foreach (var actType in summary.AllowedWrappedMainActions)
                {
                    string mapped = MapAllowedMainActionCategory(actType);
                    if (!string.IsNullOrEmpty(mapped)) allowedCats.Add(mapped);
                }
                if (allowedCats.Count == 0) allowedCats = null;
            }

            double best = double.NegativeInfinity;
            foreach (var kv in bestGrossByCategory)
            {
                if (allowedCats != null ? !allowedCats.Contains(kv.Key) : !IsAllowedWrappedMainCategory(kv.Key))
                    continue;
                if (kv.Value > best) best = kv.Value;
            }
            return best;
        }

        private static bool IsRuleUnpayablePaymentAccept(BotObservation observation, BotCandidate candidate)
        {
            if (candidate == null || candidate.EffectSummary?.IsDeclineOrEnd == true)
                return false;
            if (candidate.RequestKind != "effect.resource.payment_confirmation" &&
                candidate.RequestKind != "effect.resource.payment_choice")
                return false;
            var req = observation?.OpenRequests?.FirstOrDefault(r => r != null && r.InteractionId == candidate.RequestId);
            var canPayVal = req?.PromptParameters?.Properties?.FirstOrDefault(p => p.Name == "canPay")?.Value;
            return canPayVal?.Kind == NormalizedValueKind.Boolean && !canPayVal.BooleanValue;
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

            // 规则可行性过滤：不可用负分冒充规则校验；对 canPay==false 的支付确认项仅在无其他合法替代时保留
            bool hasOtherLegalOption = candidates.Any(x =>
                x != null && !IsRuleUnpayablePaymentAccept(observation, x));
            bool hasPlayableAccept = candidates.Any(x =>
                x?.EffectSummary != null &&
                !x.EffectSummary.IsDeclineOrEnd &&
                x.Category != "settlement.optional_insertion" &&
                !IsRuleUnpayablePaymentAccept(observation, x));

            var eligible = new List<BotCandidate>(candidates.Count);
            foreach (var c in candidates)
            {
                if (c == null) continue;
                if (c.Category == "route_select.cancel" && candidates.Count > 1) continue;
                if (hasOtherLegalOption && IsRuleUnpayablePaymentAccept(observation, c)) continue;
                if (hasPlayableAccept && c.Category == "interaction.decline" &&
                    (c.RequestKind == "effect.resource.payment_choice" ||
                     c.RequestKind == "effect.resource.payment_confirmation" ||
                     c.RequestKind == "effect.resource.payment_substitution_allocation") &&
                    !ShouldKeepPaymentDeclineCandidate(observation, c))
                {
                    continue;
                }
                eligible.Add(c);
            }
            if (eligible.Count == 0)
            {
                foreach (var c in candidates)
                    if (c != null) eligible.Add(c);
            }

            // 规范序排序确保同分与采样结果与输入候选乱序完全无关（T13）
            eligible.Sort((a, b) => string.CompareOrdinal(a.CandidateId, b.CandidateId));

            // 同一决策窗口内配置、动态定价快照与指纹只需解析一次，严禁在逐候选循环中重复构图与反射求哈希
            var windowProfileSvc = ResolveProfileForObservation(observation, strategicContext);

            // 在冻结前先评估基础主行动毛值，供复合特殊行动在 ScoreCandidateCore 内一次完成基准对齐（无选择后二次抬分）
            Dictionary<string, double> bestMainGrossByCat = null;
            bool hasCompositeSpecial = observation.OpenRequests.Count == 0 && eligible.Any(c =>
                (c.Category == "ability_action" || c.Category == "use_special_action") &&
                c.EffectSummary != null && c.EffectSummary.ConsumesMainAction &&
                c.EffectSummary.SelfDelta != null && c.EffectSummary.SelfDelta.MainActionCount > 0);
            var preScoredBasic = hasCompositeSpecial ? new Dictionary<string, ScoreBreakdown>(StringComparer.Ordinal) : null;
            if (hasCompositeSpecial)
            {
                bestMainGrossByCat = new Dictionary<string, double>(StringComparer.Ordinal);
                for (int i = 0; i < eligible.Count; i++)
                {
                    var c = eligible[i];
                    bool isBasicMain = IsBasicMainActionCategory(c.Category);
                    bool isNonCompSpecial = !isBasicMain && IsNonCompositeMainSpecialCandidate(c);
                    if (!isBasicMain && !isNonCompSpecial) continue;
                    var bd = ScoreCandidateCore(observation, c, strategicContext, ledger, operationIntent, null, freezeBreakdown: true, preResolvedProfileSvc: windowProfileSvc);
                    preScoredBasic[c.CandidateId] = bd;
                    double gross = bd.FinalScore + bd.ActionOpportunityCost;
                    string catKey = isBasicMain ? c.Category : "non_composite_special";
                    if (!bestMainGrossByCat.TryGetValue(catKey, out double prev) || gross > prev)
                        bestMainGrossByCat[catKey] = gross;
                }
            }

            var scored = new List<(BotCandidate Candidate, ScoreBreakdown Breakdown)>(eligible.Count);
            for (int i = 0; i < eligible.Count; i++)
            {
                var c = eligible[i];
                if (preScoredBasic != null && preScoredBasic.TryGetValue(c.CandidateId, out var cachedBd))
                {
                    scored.Add((c, cachedBd));
                }
                else
                {
                    var bd = ScoreCandidateCore(observation, c, strategicContext, ledger, operationIntent, bestMainGrossByCat, freezeBreakdown: true, preResolvedProfileSvc: windowProfileSvc);
                    scored.Add((c, bd));
                }
            }

            int chosenIdx = 0;
            double prob = 1.0;

            if (options.Temperature <= 1e-6 || scored.Count == 1)
            {
                // 困难模式按确定顺序择优（FinalScore 降序，同分按 CandidateId 规范字典序升序），不消费随机数
                double bestScore = double.NegativeInfinity;
                int tieCount = 0;
                for (int i = 0; i < scored.Count; i++)
                {
                    double s = scored[i].Breakdown.FinalScore;
                    if (s > bestScore + 1e-6)
                    {
                        bestScore = s;
                        chosenIdx = i;
                        tieCount = 1;
                    }
                    else if (Math.Abs(s - bestScore) <= 1e-6)
                    {
                        tieCount++;
                    }
                }
                prob = 1.0 / Math.Max(1, tieCount);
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
            if (!options.EnableRelationBonus) return "neutral";
            if (options.RelationStyleScale.HasValue)
            {
                if (options.RelationStyleScale.Value <= 1e-9) return "neutral";
                return options.RelationStyleScale.Value >= 1.8 ? "vindictive" : "balanced";
            }
            if (options.RelationLambda <= 1e-9) return "neutral";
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

        internal static double ComputeStyleExclusivitySlotFrictionCost(ValueProfileService vp, TacticalFormulaParams ft)
        {
            double scoreUnitVal = vp?.GetBaseUnitPrice(AssetValueKind.Score) ?? 5.5;
            double ratio = Math.Max(0.10, Math.Min(1.60, ft?.StyleExclBuildCostRatio ?? 0.65));
            return Math.Max(1.5, scoreUnitVal * (0.50 + 0.55 * ratio));
        }

        internal static int GetMaxFeasibleLargeStyleMissingForRound(int round)
        {
            return round <= 2 ? 6 : round <= 4 ? 5 : round == 5 ? 4 : round == 6 ? 2 : round == 7 ? 1 : 0;
        }

        internal static int EstimateRemainingBuildOpportunities(BotObservation observation)
        {
            if (observation == null) return 0;
            int maxRounds = observation.MaxRounds > 0 ? observation.MaxRounds : (observation.View?.MaxRounds > 0 ? observation.View.MaxRounds : 8);
            int round = Math.Max(1, observation.Round);
            int futureRounds = Math.Max(0, maxRounds - round);
            int curRoundBuilds = 0;
            var budget = observation.ActionBudget;
            if (budget != null)
            {
                if (!budget.ActedMainActionThisTurn && budget.CurrentBatches != null)
                {
                    for (int i = 0; i < budget.CurrentBatches.Count; i++)
                    {
                        var b = budget.CurrentBatches[i];
                        if (b == null || b.Remaining <= 0) continue;
                        if (b.Allows(YC.Domain.Rules.MainActionBudgetService.Build))
                        {
                            curRoundBuilds += b.Remaining;
                        }
                    }
                }
                curRoundBuilds += Math.Max(0, budget.FutureRegularOpportunitiesThisRound);
                if (budget.NonRegularOpportunities != null)
                {
                    for (int i = 0; i < budget.NonRegularOpportunities.Count; i++)
                    {
                        var nr = budget.NonRegularOpportunities[i];
                        if (nr != null && nr.RemainingUses > 0 &&
                            !string.IsNullOrEmpty(nr.Kind) &&
                            nr.Kind.IndexOf("build", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            curRoundBuilds += nr.RemainingUses;
                        }
                    }
                }
            }
            else if (observation.Phase == YC.Domain.Rules.GamePhase.ActionRound1)
            {
                curRoundBuilds = 2;
            }
            else if (observation.Phase == YC.Domain.Rules.GamePhase.ActionRound2)
            {
                curRoundBuilds = Math.Max(0, observation.Self?.RemainingMainActionsThisTurn ?? 0);
            }
            return Math.Max(0, curRoundBuilds + futureRounds * 2);
        }

        internal static List<string> CollectCompetingCityStyleIds(
            BotObservation observation,
            StrategicContext strategicContext,
            string currentStyleId)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(currentStyleId))
                ids.Add(currentStyleId);

            bool hasLiveSupplyFacts = false;
            var liveSupplySet = new HashSet<string>(StringComparer.Ordinal);

            if (observation?.View?.Decks?.PublicCityStyleSupplyIds != null &&
                observation.View.Decks.PublicCityStyleSupplyIds.Count > 0)
            {
                hasLiveSupplyFacts = true;
                foreach (string stId in observation.View.Decks.PublicCityStyleSupplyIds)
                {
                    if (!string.IsNullOrEmpty(stId))
                    {
                        liveSupplySet.Add(stId);
                        ids.Add(stId);
                    }
                }
            }
            if (observation?.View?.ItemZones?.Items != null && observation.View.ItemZones.Zones != null)
            {
                var styleSupplyZones = new HashSet<string>(
                    observation.View.ItemZones.Zones
                        .Where(z => z?.Zone != null &&
                                    ((z.Zone.TemplateId != null && z.Zone.TemplateId.IndexOf("city_style", StringComparison.OrdinalIgnoreCase) >= 0) ||
                                     (z.Zone.LocalZoneId != null && z.Zone.LocalZoneId.IndexOf("city_style", StringComparison.OrdinalIgnoreCase) >= 0)))
                        .Select(z => z.Zone.ZoneId),
                    StringComparer.Ordinal);
                if (styleSupplyZones.Count > 0)
                {
                    hasLiveSupplyFacts = true;
                    foreach (var it in observation.View.ItemZones.Items)
                    {
                        if (it != null && styleSupplyZones.Contains(it.ZoneId) && !string.IsNullOrEmpty(it.DefinitionId))
                        {
                            liveSupplySet.Add(it.DefinitionId);
                            ids.Add(it.DefinitionId);
                        }
                    }
                }
            }

            // 仅当观测视图中未携带实际样式供应信息（如轻量合成视图）时，才回退扫描 PublicDefinitions.CityStyles
            if (!hasLiveSupplyFacts && observation?.PublicDefinitions?.CityStyles != null)
            {
                foreach (var st in observation.PublicDefinitions.CityStyles)
                {
                    if (st != null && !string.IsNullOrEmpty(st.CityStyleId))
                        ids.Add(st.CityStyleId);
                }
            }

            bool AllowedBySupply(string styleId) => !hasLiveSupplyFacts || liveSupplySet.Contains(styleId);
            if (strategicContext?.ActiveGoals != null)
            {
                foreach (var g in strategicContext.ActiveGoals)
                {
                    if (g != null && g.IsFeasible && string.Equals(g.Category, "city_style", StringComparison.Ordinal) &&
                        !string.IsNullOrEmpty(g.DefinitionId) && AllowedBySupply(g.DefinitionId))
                    {
                        ids.Add(g.DefinitionId);
                    }
                }
            }
            if (!string.IsNullOrEmpty(strategicContext?.PrimaryStyleDirection?.CityStyleId) &&
                AllowedBySupply(strategicContext.PrimaryStyleDirection.CityStyleId))
                ids.Add(strategicContext.PrimaryStyleDirection.CityStyleId);
            if (!string.IsNullOrEmpty(strategicContext?.StyleBoardPlan?.TargetLevel2StyleId) &&
                AllowedBySupply(strategicContext.StyleBoardPlan.TargetLevel2StyleId))
                ids.Add(strategicContext.StyleBoardPlan.TargetLevel2StyleId);

            return ids.OrderBy(s => s, StringComparer.Ordinal).ToList();
        }
    }
}
