using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using YC.AI.Contracts;
using YC.AI.Tactical;
using YC.AI.Valuation;
using YC.Application.Interactions;
using YC.Domain.Cards;
using YC.Domain.Commands;
using YC.Domain.Effects;
using YC.Domain.Influence;
using YC.Domain.Interactions;
using YC.Domain.Items;
using YC.Domain.Maps;
using YC.Domain.Movement;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Domain.Travel;

namespace YC.AI.Adapters
{
    /// <summary>
    /// 单次 EnumerateCandidates 调用的线程安全只读求值上下文：
    /// 隔离 ValueProfile / StrategicContext 等临时状态，确保同步最多仅投影 1 次 ClientState，
    /// 并缓存常用只读查询服务与企业状态摘要。
    /// </summary>
    internal sealed class CandidateEvaluationContext
    {
        public static readonly ItemTypeRegistry BuiltInItemTypes = ItemTypeRegistry.CreateBuiltIn();

        public BotObservation Observation { get; }
        public GameStateView View { get; }
        public int PlayerId { get; }
        public PlayerStateView Self { get; }
        public int Round { get; }

        public IMapQueryService MapQuery { get; }
        public GameContentDefinitions PublicDefinitions { get; }
        public EffectRegistry EffectRegistry { get; }
        public IReadOnlyDictionary<string, (EventCardDefinition Card, EventCardChoice Choice, int Index)> EventOptionIndex { get; }

        public ValueProfileService ValueProfile { get; private set; }
        public StrategicContext StrategicContext { get; }

        public void EnsureDynamicPricingBound()
        {
            if (ValueProfile == null || Observation?.View == null || Self == null)
                return;
            if (ValueProfile.Profile?.ProfileVersion != null &&
                ValueProfile.Profile.ProfileVersion.EndsWith(":fixed_ref", StringComparison.Ordinal))
            {
                return;
            }
            string configKey = YC.AI.Config.BotConfigResolver.ComputeProfileFingerprint(ValueProfile.Profile);
            int observerId = Observation.Frame?.ObserverPlayerId ?? View.ViewerPlayerId;
            if (ValueProfile.DynamicPricing != null &&
                ValueProfile.DynamicPricing.MatchesWindowIdentity(
                    Observation.GameId,
                    observerId,
                    PlayerId,
                    Round,
                    View.Phase,
                    Observation.StateRevision,
                    configKey,
                    Observation.ContentPackHash))
            {
                // 若尚未提取盘面引擎缓存且本处持有 EffectRegistry，顺手预热缓存供无 StrategicContext 的二层独立调用复用
                if (StrategicContext?.DynamicBoardEngines == null && EffectRegistry != null &&
                    View.Phase != GamePhase.Setup &&
                    View.Phase != GamePhase.Entrance &&
                    !DynamicMarginalPricingService.TryLookupCachedBoardEnginePlan(View, PlayerId, ValueProfile, out _, StrategicContext))
                {
                    var warmed = DynamicMarginalPricingService.ExtractOrGetCachedBoardEnginePlan(
                        PreviewStateOrNull, View, PlayerId, Round, EffectRegistry, PublicDefinitions, SpecAnalyzer, ValueProfile, StrategicContext);
                    ValueProfile = ValueProfile.WithDynamicPricing(
                        DynamicMarginalPricingService.BuildSnapshotFromBoardPlan(ValueProfile, Observation, StrategicContext, warmed, MapQuery));
                }
                return;
            }

            var boardPlan = StrategicContext?.DynamicBoardEngines;
            if (boardPlan == null &&
                !DynamicMarginalPricingService.TryLookupCachedBoardEnginePlan(View, PlayerId, ValueProfile, out boardPlan, StrategicContext) &&
                EffectRegistry != null &&
                View.Phase != GamePhase.Setup &&
                View.Phase != GamePhase.Entrance)
            {
                boardPlan = DynamicMarginalPricingService.ExtractOrGetCachedBoardEnginePlan(
                    PreviewStateOrNull, View, PlayerId, Round, EffectRegistry, PublicDefinitions, SpecAnalyzer, ValueProfile, StrategicContext);
            }

            var snapshot = DynamicMarginalPricingService.BuildSnapshotFromBoardPlan(ValueProfile, Observation, StrategicContext, boardPlan, MapQuery);
            ValueProfile = ValueProfile.WithDynamicPricing(snapshot);
        }
        public CurrentOperationIntent Intent { get; }
        public bool AllowOptionalInsertions { get; }

        public EffectSpecValuationAnalyzer SpecAnalyzer { get; }
        public EnterpriseAndFacilityValuationService EntFacValuation { get; }
        public ContentCapabilityInspector CapabilityInspector { get; }
        public OneStepCityStyleEvaluator StyleEvaluator { get; }

        public InfluenceService InfluenceQuery { get; }
        public TravelCostService TravelCost { get; }
        public RouteResourceSelectionService RouteService { get; }
        public RouteSelectionSessionAuthority RouteAuthority { get; }

        private readonly Lazy<GameState> clientStateLazy;
        private List<EnterpriseSeatState> cachedEnterpriseStates;
        private EnterpriseAndFacilityValuationService.EnterpriseTrackPlan cachedEnterpriseTrackPlan;
        private readonly Dictionary<int, double> cachedUpgradeProgDeltas = new Dictionary<int, double>();
        private readonly Dictionary<string, double> cachedTargetedUpgradeProgDeltas = new Dictionary<string, double>(StringComparer.Ordinal);
        private bool? cachedHasSpecialTrigger;

        public GameState ClientState => clientStateLazy.Value;

        public GameState PreviewStateOrNull
        {
            get
            {
                if (EffectRegistry == null) return null;
                try { return ClientState; }
                catch { return null; }
            }
        }

        public CandidateEvaluationContext(
            BotObservation observation,
            IMapQueryService mapQuery,
            GameContentDefinitions publicDefinitions,
            EffectRegistry effectRegistry,
            IReadOnlyDictionary<string, (EventCardDefinition Card, EventCardChoice Choice, int Index)> eventOptionIndex,
            EffectSpecValuationAnalyzer specAnalyzer,
            EnterpriseAndFacilityValuationService entFacValuation,
            ContentCapabilityInspector capabilityInspector,
            OneStepCityStyleEvaluator styleEvaluator,
            ValueProfileService valueProfile,
            StrategicContext strategicContext,
            CurrentOperationIntent intent,
            bool allowOptionalInsertions)
        {
            Observation = observation ?? throw new ArgumentNullException(nameof(observation));
            View = observation.View;
            PlayerId = observation.SeatPlayerId;
            Self = observation.Self ?? View?.Players?.FirstOrDefault(p => p != null && p.PlayerId == PlayerId);
            Round = Math.Max(1, View?.Round ?? observation.Round);

            MapQuery = mapQuery;
            PublicDefinitions = publicDefinitions ?? new GameContentDefinitions();
            EffectRegistry = effectRegistry;
            EventOptionIndex = eventOptionIndex;

            SpecAnalyzer = specAnalyzer;
            EntFacValuation = entFacValuation;
            CapabilityInspector = capabilityInspector;
            StyleEvaluator = styleEvaluator;

            ValueProfile = valueProfile ?? new ValueProfileService();
            StrategicContext = strategicContext;
            Intent = intent;
            AllowOptionalInsertions = allowOptionalInsertions;

            InfluenceQuery = new InfluenceService(mapQuery);
            TravelCost = new TravelCostService(mapQuery);
            RouteService = new RouteResourceSelectionService(mapQuery);
            RouteAuthority = new RouteSelectionSessionAuthority(mapQuery);

            clientStateLazy = new Lazy<GameState>(() =>
            {
                var s = GameStateViewProjector.ToClientState(View);
                if (s.ContentDefinitions == null) s.ContentDefinitions = PublicDefinitions;
                if (s.EffectRuntime == null) s.EffectRuntime = new EffectRuntimeState();
                return s;
            });
        }

        public IReadOnlyList<EnterpriseSeatState> GetPlayerEnterpriseStates()
        {
            if (cachedEnterpriseStates == null)
            {
                cachedEnterpriseStates = EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(View, PlayerId);
            }
            return cachedEnterpriseStates;
        }

        public EnterpriseAndFacilityValuationService.EnterpriseTrackPlan GetEnterpriseTrackPlan()
        {
            if (cachedEnterpriseTrackPlan == null)
            {
                var states = GetPlayerEnterpriseStates();
                double overflowVal = StrategicContext?.OverflowAction?.MarginalActionValue ?? 10.0;
                bool hasOfficeSynergy = (StrategicContext?.CardTracker?.SupplyEnterpriseSpecialFacilityCount ?? 0) > 0;
                cachedEnterpriseTrackPlan = EntFacValuation.BuildUpgradeTrackPlan(
                    PreviewStateOrNull, View, PlayerId, states, ValueProfile, overflowVal, hasOfficeSynergy);
            }
            return cachedEnterpriseTrackPlan;
        }

        public double GetEnterpriseUpgradeProgressionDelta(int upgradeCount, bool isExtraAcquisition = false)
        {
            if (upgradeCount <= 0) return 0.0;
            int cacheKey = isExtraAcquisition ? -upgradeCount : upgradeCount;
            if (cachedUpgradeProgDeltas.TryGetValue(cacheKey, out double cached))
                return cached;

            var states = GetPlayerEnterpriseStates();
            double overflowVal = EffectSpecValuationAnalyzer.ResolveMarginalActionValue(StrategicContext, ValueProfile);
            bool hasOfficeSynergy = (StrategicContext?.CardTracker?.SupplyEnterpriseSpecialFacilityCount ?? 0) > 0;
            double estRemBudget = StrategicContext?.EnterpriseFocus?.EstimatedRemainingUpgrades ?? -1.0;
            double val = EntFacValuation.EvaluateBestEnterpriseUpgradeProgressionDelta(
                PreviewStateOrNull, View, PlayerId, states, ValueProfile, upgradeCount,
                overflowVal, hasOfficeSynergy,
                estimatedRemainingUpgrades: estRemBudget,
                isExtraAcquisition: isExtraAcquisition,
                precomputedPlan: GetEnterpriseTrackPlan());
            cachedUpgradeProgDeltas[cacheKey] = val;
            return val;
        }

        public double GetTargetedEnterpriseUpgradeProgressionDelta(string targetEnterpriseId, int upgradeCount)
        {
            if (upgradeCount <= 0 || string.IsNullOrEmpty(targetEnterpriseId)) return 0.0;
            string key = targetEnterpriseId + "|" + upgradeCount.ToString(CultureInfo.InvariantCulture);
            if (cachedTargetedUpgradeProgDeltas.TryGetValue(key, out double cached))
                return cached;

            var states = GetPlayerEnterpriseStates();
            double overflowVal = EffectSpecValuationAnalyzer.ResolveMarginalActionValue(StrategicContext, ValueProfile);
            bool hasOfficeSynergy = (StrategicContext?.CardTracker?.SupplyEnterpriseSpecialFacilityCount ?? 0) > 0;
            double estRemBudget = StrategicContext?.EnterpriseFocus?.EstimatedRemainingUpgrades ?? -1.0;
            double val = EntFacValuation.EvaluateTargetedEnterpriseUpgradeProgressionDelta(
                PreviewStateOrNull, View, PlayerId, states, ValueProfile,
                targetEnterpriseId, upgradeCount, overflowVal, hasOfficeSynergy,
                estimatedRemainingUpgrades: estRemBudget,
                precomputedPlan: GetEnterpriseTrackPlan());
            cachedTargetedUpgradeProgDeltas[key] = val;
            return val;
        }

        public double GetEnterpriseUpgradeProgressionDeltaForSummary(
            CandidateEffectSummary summary,
            bool isExtraAcquisition = false,
            bool isImmediateExecution = true)
        {
            if (summary == null || summary.SelfDelta.EnterpriseUpgradeCount <= 0)
                return 0.0;
            int totalCount = summary.SelfDelta.EnterpriseUpgradeCount;
            bool hasDictTargets = summary.TargetedEnterpriseUpgradeSteps != null && summary.TargetedEnterpriseUpgradeSteps.Count > 0;
            if (!hasDictTargets && string.IsNullOrEmpty(summary.TargetEnterpriseUpgradeId))
            {
                return GetEnterpriseUpgradeProgressionDelta(totalCount, isExtraAcquisition);
            }

            var states = GetPlayerEnterpriseStates();
            double overflowVal = EffectSpecValuationAnalyzer.ResolveMarginalActionValue(StrategicContext, ValueProfile);
            bool hasOfficeSynergy = (StrategicContext?.CardTracker?.SupplyEnterpriseSpecialFacilityCount ?? 0) > 0;
            double estRemBudget = StrategicContext?.EnterpriseFocus?.EstimatedRemainingUpgrades ?? -1.0;
            return EntFacValuation.EvaluateEnterpriseUpgradeSummaryDelta(
                PreviewStateOrNull, View, PlayerId, states, ValueProfile,
                totalCount, summary.TargetedEnterpriseUpgradeSteps, summary.TargetEnterpriseUpgradeId,
                overflowVal, hasOfficeSynergy, estRemBudget,
                isExtraAcquisition: isExtraAcquisition,
                isImmediateExecution: isImmediateExecution,
                precomputedPlan: GetEnterpriseTrackPlan());
        }

        public bool HasEnterpriseSpecialTriggerInHandOrCovered()
        {
            if (cachedHasSpecialTrigger.HasValue) return cachedHasSpecialTrigger.Value;
            bool found = false;
            if (View?.ItemZones?.Zones != null && View.ItemZones.Items != null && PlayerId > 0)
            {
                var handOrCoveredZones = new HashSet<string>(
                    View.ItemZones.Zones
                        .Where(z => z?.Zone != null &&
                                    z.Zone.OwnerPlayerId == PlayerId &&
                                    (z.Zone.TemplateId == "core.zone.character_hand" ||
                                     z.Zone.TemplateId == "core.zone.character_covered" ||
                                     z.Zone.LocalZoneId == "hand" ||
                                     z.Zone.LocalZoneId == "character_hand" ||
                                     z.Zone.LocalZoneId == "character_covered"))
                        .Select(z => z.Zone.ZoneId),
                    StringComparer.Ordinal);
                if (handOrCoveredZones.Count > 0)
                {
                    var preview = PreviewStateOrNull;
                    foreach (var item in View.ItemZones.Items)
                    {
                        if (item == null || string.IsNullOrEmpty(item.DefinitionId) || !handOrCoveredZones.Contains(item.ZoneId))
                            continue;
                        if (CapabilityInspector.CharacterContainsEnterpriseSpecial(preview, View, PlayerId, item.DefinitionId, ValueProfile))
                        {
                            found = true;
                            break;
                        }
                    }
                }
            }
            cachedHasSpecialTrigger = found;
            return found;
        }

        public static GameCommand CreateBaseAnswerCommand(InteractionView request, int playerId)
        {
            var cmd = new GameCommand
            {
                PlayerId = playerId,
                Kind = GameCommandKind.AnswerInteraction
            };
            cmd.Parameters[AnswerInteractionCommandHandler.InteractionIdParameter] = request.InteractionId;
            cmd.Parameters[AnswerInteractionCommandHandler.ExpectedRevisionParameter] =
                request.StateRevision.ToString(CultureInfo.InvariantCulture);
            return cmd;
        }

        public static void AddBooleanOrDeclineAnswer(
            InteractionView request,
            int playerId,
            string answerValue,
            string label,
            List<BotCandidate> output)
        {
            var cmd = CreateBaseAnswerCommand(request, playerId);
            cmd.Parameters[AnswerInteractionCommandHandler.AnswerValueParameter] = answerValue;
            bool isDecline = string.Equals(answerValue, "false", StringComparison.OrdinalIgnoreCase);
            output.Add(new BotCandidate
            {
                CandidateId = $"{label}:{request.InteractionId}",
                Category = isDecline ? "interaction.decline" : "interaction.accept",
                CommandKind = GameCommandKind.AnswerInteraction,
                Command = cmd,
                RequestId = request.InteractionId,
                RequestKind = request.Kind,
                EffectSummary = new CandidateEffectSummary
                {
                    SourceCategory = request.Kind,
                    IsDeclineOrEnd = isDecline,
                    IsOptional = isDecline,
                    CoverageLevel = isDecline ? ValuationCoverageLevel.Full : ValuationCoverageLevel.Partial,
                    CoverageGaps = isDecline ? new List<string>() : new List<string> { "boolean_accept:" + request.Kind }
                }
            });
        }

        public static long ReadParamInt(InteractionView request, string key, long fallback)
        {
            var val = request?.PromptParameters?.Properties.FirstOrDefault(p => p.Name == key)?.Value;
            return val?.Kind == NormalizedValueKind.Integer ? val.IntegerValue : fallback;
        }

        public static string ResolveCandidateDefinitionId(GameStateView view, InteractionView request, string candidateId)
        {
            if (request.Kind == "event_card.option" && request.CandidateIds.Contains(candidateId)) return candidateId;
            var item = view?.ItemZones?.Items?.FirstOrDefault(i => i.ItemId == candidateId);
            if (item != null) return item.DefinitionId;
            int index = request.CandidateIds.IndexOf(candidateId);
            var values = request.PromptParameters?.Properties.FirstOrDefault(v => v.Name == "candidateDefinitionIds")?.Value;
            return index >= 0 && values?.Kind == NormalizedValueKind.Array && index < values.Items.Count &&
                   values.Items[index]?.Kind == NormalizedValueKind.String
                ? values.Items[index].StringValue
                : string.Empty;
        }

        public static string ResolveItemDefinitionId(GameStateView view, string itemId)
        {
            return view?.ItemZones?.Items?.FirstOrDefault(i => i.ItemId == itemId)?.DefinitionId ?? itemId;
        }

        public static string ResolveActiveCharacterDefinitionId(GameStateView view, InteractionView request, int playerId, out string cardInstanceId)
        {
            var cardParam = request?.PromptParameters?.Properties?.FirstOrDefault(p => p.Name == "cardInstanceId")?.Value;
            cardInstanceId = cardParam?.Kind == NormalizedValueKind.StableReference
                ? cardParam.ReferenceId
                : cardParam?.Kind == NormalizedValueKind.String ? cardParam.StringValue : string.Empty;
            if (!string.IsNullOrEmpty(cardInstanceId))
                return ResolveItemDefinitionId(view, cardInstanceId);

            var use = view?.CharacterUses?.FirstOrDefault(u => u != null && u.OwnerEffectId == request?.OwnerEffectId)
                   ?? view?.CharacterUses?.LastOrDefault(u => u != null && u.ExecutingPlayerId == playerId && !u.Finished);
            if (use == null || string.IsNullOrEmpty(use.CardInstanceId)) return string.Empty;
            cardInstanceId = use.CardInstanceId;
            return ResolveItemDefinitionId(view, use.CardInstanceId);
        }

        public static bool LooksLikeLocationId(string id)
        {
            return !string.IsNullOrEmpty(id) && id.Length >= 3 && char.IsLetter(id[0]) && id.Contains("-");
        }

        public static AssetDelta NegateDelta(AssetDelta source)
        {
            if (source == null) return new AssetDelta();
            return new AssetDelta
            {
                Originium = -source.Originium,
                OriginiumShard = -source.OriginiumShard,
                Iron = -source.Iron,
                PureOriginium = -source.PureOriginium,
                GoldVoucher = -source.GoldVoucher,
                Score = -source.Score
            };
        }
    }
}
