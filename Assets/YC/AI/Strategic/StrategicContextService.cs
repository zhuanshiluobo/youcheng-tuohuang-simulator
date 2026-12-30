using System;
using System.Collections.Generic;
using System.Linq;
using YC.AI.Adapters;
using YC.AI.Contracts;
using YC.AI.Valuation;
using YC.Domain.CityStyles;
using YC.Domain.Effects;
using YC.Domain.Facilities;
using YC.Domain.Items;
using YC.Domain.Maps;
using YC.Domain.Presentation;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.AI.Strategic
{
    /// <summary>
    /// 第三层长期战略决策服务（0 正则、0 中文规则散文、0 硬编码卡牌 ID）：
    /// 管理 T0-T6 关键节点更新，基于 ContentCapabilityInspector 提供的结构化能力特征与 EffectSpec 预览，
    /// 统一决策路线姿态（RedZone vs Camp）、主攻/次选企业与加速引擎、样式方向、资源消费预期与构筑协同。
    /// </summary>
    public sealed class StrategicContextService
    {
        private static readonly ItemTypeRegistry BuiltInItemTypes = ItemTypeRegistry.CreateBuiltIn();
        private static readonly StrategicTuningParams DefaultTuning = new StrategicTuningParams();

        private readonly IMapQueryService mapQuery;
        private readonly ValueProfileService valueProfile;
        private readonly GameContentDefinitions publicDefinitions;
        private readonly EffectRegistry effectRegistry;
        private readonly EffectSpecValuationAnalyzer specAnalyzer;
        private readonly EnterpriseAndFacilityValuationService entFacValuation;
        private readonly ContentCapabilityInspector capabilityInspector;
        private readonly Dictionary<string, int> redZoneDistances;
        private ValueProfileService activeProfile;
        private string activeProfileFingerprint;

        private ValueProfileService ActiveProfile => activeProfile ?? valueProfile;
        private string ActiveProfileFingerprint => !string.IsNullOrEmpty(activeProfileFingerprint)
            ? activeProfileFingerprint
            : YC.AI.Config.BotConfigResolver.ComputeProfileFingerprint(ActiveProfile.Profile);
        private StrategicTuningParams ActiveTuning => ActiveProfile.Profile?.StrategicTuning ?? DefaultTuning;
        private static readonly TacticalFormulaParams DefaultFormula = new TacticalFormulaParams();
        private TacticalFormulaParams ActiveFormula => ActiveProfile.Profile?.FormulaTuning ?? DefaultFormula;

        public StrategicContextService(
            IMapQueryService mapQuery,
            ValueProfileService valueProfile = null,
            IGameplayTextCatalog textCatalog = null,
            EffectRegistry effectRegistry = null,
            GameContentDefinitions publicDefinitions = null)
        {
            this.mapQuery = mapQuery ?? throw new ArgumentNullException(nameof(mapQuery));
            this.valueProfile = valueProfile ?? new ValueProfileService();
            this.effectRegistry = effectRegistry;
            this.publicDefinitions = publicDefinitions ?? effectRegistry?.ContentDefinitions ?? new GameContentDefinitions();
            specAnalyzer = new EffectSpecValuationAnalyzer();
            entFacValuation = new EnterpriseAndFacilityValuationService(this.effectRegistry, specAnalyzer);
            capabilityInspector = new ContentCapabilityInspector(this.publicDefinitions, this.effectRegistry, specAnalyzer, entFacValuation);
            redZoneDistances = ComputeRedZoneDistances(this.mapQuery);
        }

        private GameState TryCreatePreviewState(GameStateView view)
        {
            if (effectRegistry == null || view == null) return null;
            try
            {
                var state = GameStateViewProjector.ToClientState(view);
                if (state.ContentDefinitions == null) state.ContentDefinitions = publicDefinitions;
                if (state.EffectRuntime == null) state.EffectRuntime = new EffectRuntimeState();
                return state;
            }
            catch
            {
                var fallback = new GameState
                {
                    GameId = view.GameId ?? string.Empty,
                    MapId = view.MapId ?? string.Empty,
                    Round = Math.Max(1, view.Round),
                    ActionRound = view.Phase == GamePhase.ActionRound2 ? 2 : Math.Max(1, view.ActionRound),
                    Phase = view.Phase,
                    CurrentPlayerId = view.CurrentPlayerId > 0 ? view.CurrentPlayerId : (view.ViewerPlayerId > 0 ? view.ViewerPlayerId : 1),
                    StartPlayerId = view.StartPlayerId,
                    ContentDefinitions = publicDefinitions,
                    EffectRuntime = new EffectRuntimeState()
                };
                if (view.Players != null)
                {
                    foreach (var pv in view.Players)
                    {
                        if (pv == null) continue;
                        fallback.Players.Add(new PlayerState
                        {
                            PlayerId = pv.PlayerId,
                            CityLocationId = pv.CityLocationId ?? string.Empty,
                            InfluenceSupply = pv.InfluenceSupply,
                            Resources = pv.Resources != null ? pv.Resources.Clone() : new ResourceSet()
                        });
                    }
                }
                return fallback;
            }
        }

        private static Dictionary<string, int> ComputeRedZoneDistances(IMapQueryService mq)
        {
            var dist = new Dictionary<string, int>(StringComparer.Ordinal);
            var queue = new Queue<string>();
            if (mq?.Map?.Locations == null) return dist;
            foreach (var loc in mq.Map.Locations)
            {
                if (loc != null && loc.IsRedZone && !dist.ContainsKey(loc.LocationId))
                {
                    dist[loc.LocationId] = 0;
                    queue.Enqueue(loc.LocationId);
                }
            }
            while (queue.Count > 0)
            {
                string cur = queue.Dequeue();
                int d = dist[cur];
                try
                {
                    foreach (var adj in mq.GetAdjacentLocations(cur))
                    {
                        if (adj != null && !dist.ContainsKey(adj.LocationId))
                        {
                            dist[adj.LocationId] = d + 1;
                            queue.Enqueue(adj.LocationId);
                        }
                    }
                }
                catch (ArgumentException) { }
            }
            return dist;
        }

        public StrategicTriggerNode DetectTriggerNode(StrategicContext ctx, BotObservation obs)
        {
            if (ctx == null || obs == null) return StrategicTriggerNode.None;
            var view = obs.View;
            int round = Math.Max(0, obs.Round);

            if (round >= 7 && !ctx.EndgameModeActive)
                return StrategicTriggerNode.T6_EndgameTransition;

            if (obs.OpenRequests.Any(r => r.Kind == EntrepreneurFlow.ChooseInteraction))
                return StrategicTriggerNode.T0_BeforeEntrepreneur;

            if (obs.OpenRequests.Any(r => r.Kind == ExpansionSetupFlow.EnterpriseChoiceInteraction))
                return StrategicTriggerNode.T1_EnterpriseSelectionAndReveal;

            if (obs.OpenRequests.Any(r => r.Kind == "entrance.location"))
                return StrategicTriggerNode.T2_BeforeEntrance;

            if (obs.Phase == GamePhase.Entrance && ctx.LastTriggerNode == StrategicTriggerNode.T2_BeforeEntrance &&
                obs.OpenRequests.Count == 0 && !string.IsNullOrEmpty(obs.Self?.CityLocationId))
                return StrategicTriggerNode.T2b_AfterEntrance;

            if (obs.OpenRequests.Any(r => r.Kind == EntrepreneurFlow.FaceInteraction || r.Kind == ExpansionSetupFlow.SupplyRetirementInteraction))
                return StrategicTriggerNode.T3_RoundPrepare;

            if (obs.OpenRequests.Any(r => r.Kind == "character.cover.card"))
                return StrategicTriggerNode.T3b_BeforeCover;

            if (obs.OpenRequests.Any(r => r.Kind == "operator.dispatch.choose"))
                return StrategicTriggerNode.T4_OperatorDispatchReveal;

            if (ctx.PrimaryStyleDirection != null && !string.IsNullOrEmpty(ctx.PrimaryStyleDirection.CityStyleId))
            {
                if (!IsStyleInPublicSupply(view, ctx.PrimaryStyleDirection.CityStyleId))
                    return StrategicTriggerNode.T5_ConditionInvalidated;
            }
            if (ctx.TempoVariation != null && !ctx.TempoVariation.StopLossTriggered && !string.IsNullOrEmpty(ctx.TempoVariation.TargetStyleId))
            {
                bool alreadyDecl = obs.Self?.DeclaredCityStyles?.Any(d =>
                    d != null && string.Equals(d.CityStyleId, ctx.TempoVariation.TargetStyleId, StringComparison.Ordinal)) == true;
                if ((ctx.TempoVariation.Kind == TempoVariationKind.CompositePowerRush && round >= 4 && !alreadyDecl) ||
                    (ctx.TempoVariation.Kind == TempoVariationKind.Level2TimedEngine && round >= 6 && !alreadyDecl))
                {
                    return StrategicTriggerNode.T5_ConditionInvalidated;
                }
            }
            if (ctx.EnterpriseFocus != null && !string.IsNullOrEmpty(ctx.EnterpriseFocus.PrimaryEnterpriseDefId))
            {
                var entStates = EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(view, obs.SeatPlayerId);
                var primary = entStates.FirstOrDefault(e => string.Equals(e.DefId, ctx.EnterpriseFocus.PrimaryEnterpriseDefId, StringComparison.Ordinal));
                if (!string.IsNullOrEmpty(primary.DefId) && primary.Level >= 5 && entStates.Any(e => e.Level < 5))
                    return StrategicTriggerNode.T5_ConditionInvalidated;
            }
            int curOwnFacCount = view?.Map?.Facilities?.Count(f => f != null && f.PlayerId == obs.SeatPlayerId && f.CityBoardSlotIndex >= 0) ?? 0;
            int curOwnDeclCount = obs.Self?.DeclaredCityStyles?.Count(d => d != null) ?? 0;
            if (ctx.LastOwnFacilityInstanceCount >= 0 &&
                (curOwnFacCount != ctx.LastOwnFacilityInstanceCount || curOwnDeclCount != ctx.LastOwnDeclaredStyleCount))
            {
                return StrategicTriggerNode.T5_ConditionInvalidated;
            }

            if (ctx.RouteStance == StrategicRouteStance.Undecided && !string.IsNullOrEmpty(obs.Self?.CityLocationId))
                return StrategicTriggerNode.T2b_AfterEntrance;

            if (ctx.Dirty || round > ctx.LastUpdatedRound)
                return round >= 7 ? StrategicTriggerNode.T6_EndgameTransition : StrategicTriggerNode.T3_RoundPrepare;

            string curBoardSig = DynamicMarginalPricingService.BuildBoardEngineSignature(view, obs.SeatPlayerId);
            if (!string.IsNullOrEmpty(ctx.LastOwnBoardEngineSignature) &&
                !string.Equals(curBoardSig, ctx.LastOwnBoardEngineSignature, StringComparison.Ordinal))
            {
                return StrategicTriggerNode.T4b_CharacterSetChanged;
            }

            return StrategicTriggerNode.None;
        }

        public StrategicContext UpdateIfNeeded(StrategicContext ctx, BotObservation obs, ValueProfileService activeProfileOverride = null)
        {
            if (ctx == null) ctx = new StrategicContext { SeatPlayerId = obs.SeatPlayerId };
            if (obs == null) return ctx;

            ctx.SeatPlayerId = obs.SeatPlayerId;
            if (ctx.LastUpdatedRevision == obs.StateRevision && !ctx.Dirty) return ctx;

            var trigger = DetectTriggerNode(ctx, obs);
            if (trigger == StrategicTriggerNode.None) return ctx;

            var prevActive = activeProfile;
            var prevFp = activeProfileFingerprint;
            activeProfile = activeProfileOverride ?? valueProfile;
            activeProfileFingerprint = YC.AI.Config.BotConfigResolver.ComputeProfileFingerprint(ActiveProfile.Profile);
            var previewState = TryCreatePreviewState(obs.View);
            try
            {
                switch (trigger)
                {
                    case StrategicTriggerNode.T0_BeforeEntrepreneur:
                        EvaluateT0EntrepreneurCombos(ctx, obs, previewState);
                        break;
                    case StrategicTriggerNode.T1_EnterpriseSelectionAndReveal:
                        EvaluatePublicCardTracker(ctx, obs, previewState);
                        EvaluateT1EnterpriseSelection(ctx, obs, previewState);
                        EvaluateEntrepreneurPlan(ctx, obs, previewState);
                        RefreshEstimatedRemainingUpgradeBudget(ctx, obs, previewState);
                        EvaluateOverflowActionPlan(ctx, obs, previewState);
                        EvaluateEnterpriseFocus(ctx, obs, previewState);
                        EvaluateConsumptionExpectation(ctx, obs, previewState);
                        EvaluateComboSynergyPlan(ctx, obs, previewState);
                        EvaluateDynamicBoardEngines(ctx, obs, previewState);
                        EvaluateCharacterTimingPlan(ctx, obs);
                        break;
                    case StrategicTriggerNode.T2_BeforeEntrance:
                    case StrategicTriggerNode.T2b_AfterEntrance:
                        EvaluatePublicCardTracker(ctx, obs, previewState);
                        EvaluateEntrepreneurPlan(ctx, obs, previewState);
                        RefreshEstimatedRemainingUpgradeBudget(ctx, obs, previewState);
                        EvaluateOverflowActionPlan(ctx, obs, previewState);
                        EvaluateCityStyleBoardPlan(ctx, obs, previewState);
                        EvaluateTempoVariationPlan(ctx, obs, previewState);
                        EvaluateRouteStance(ctx, obs, previewState);
                        EvaluateEnterpriseFocus(ctx, obs, previewState);
                        EvaluateConsumptionExpectation(ctx, obs, previewState);
                        EvaluateComboSynergyPlan(ctx, obs, previewState);
                        EvaluateDynamicBoardEngines(ctx, obs, previewState);
                        EvaluateCharacterTimingPlan(ctx, obs);
                        break;
                    case StrategicTriggerNode.T3_RoundPrepare:
                    case StrategicTriggerNode.T3b_BeforeCover:
                    case StrategicTriggerNode.T4_OperatorDispatchReveal:
                        EvaluatePublicCardTracker(ctx, obs, previewState);
                        EvaluateEntrepreneurPlan(ctx, obs, previewState);
                        RefreshEstimatedRemainingUpgradeBudget(ctx, obs, previewState);
                        EvaluateOverflowActionPlan(ctx, obs, previewState);
                        EvaluateCityStyleBoardPlan(ctx, obs, previewState);
                        EvaluateTempoVariationPlan(ctx, obs, previewState);
                        EvaluateRouteStance(ctx, obs, previewState);
                        EvaluateEnterpriseFocus(ctx, obs, previewState);
                        EvaluateConsumptionExpectation(ctx, obs, previewState);
                        EvaluateComboSynergyPlan(ctx, obs, previewState);
                        EvaluateDynamicBoardEngines(ctx, obs, previewState);
                        EvaluateCharacterTimingPlan(ctx, obs);
                        break;
                    case StrategicTriggerNode.T4b_CharacterSetChanged:
                        EvaluatePublicCardTracker(ctx, obs, previewState);
                        EvaluateEntrepreneurPlan(ctx, obs, previewState);
                        RefreshEstimatedRemainingUpgradeBudget(ctx, obs, previewState);
                        EvaluateOverflowActionPlan(ctx, obs, previewState);
                        EvaluateEnterpriseFocus(ctx, obs, previewState);
                        EvaluateConsumptionExpectation(ctx, obs, previewState);
                        EvaluateComboSynergyPlan(ctx, obs, previewState);
                        EvaluateDynamicBoardEngines(ctx, obs, previewState);
                        EvaluateCharacterTimingPlan(ctx, obs);
                        break;
                    case StrategicTriggerNode.T5_ConditionInvalidated:
                        EvaluatePublicCardTracker(ctx, obs, previewState);
                        EvaluateEntrepreneurPlan(ctx, obs, previewState);
                        RefreshEstimatedRemainingUpgradeBudget(ctx, obs, previewState);
                        EvaluateOverflowActionPlan(ctx, obs, previewState);
                        HandleT5StyleInvalidation(ctx, obs, previewState);
                        EvaluateTempoVariationPlan(ctx, obs, previewState);
                        EvaluateRouteStance(ctx, obs, previewState);
                        EvaluateEnterpriseFocus(ctx, obs, previewState);
                        EvaluateConsumptionExpectation(ctx, obs, previewState);
                        EvaluateComboSynergyPlan(ctx, obs, previewState);
                        EvaluateDynamicBoardEngines(ctx, obs, previewState);
                        EvaluateCharacterTimingPlan(ctx, obs);
                        break;
                    case StrategicTriggerNode.T6_EndgameTransition:
                        EvaluatePublicCardTracker(ctx, obs, previewState);
                        EvaluateEntrepreneurPlan(ctx, obs, previewState);
                        RefreshEstimatedRemainingUpgradeBudget(ctx, obs, previewState);
                        EvaluateOverflowActionPlan(ctx, obs, previewState);
                        ActivateT6EndgameTransition(ctx, obs);
                        EvaluateCityStyleBoardPlan(ctx, obs, previewState);
                        EvaluateTempoVariationPlan(ctx, obs, previewState);
                        EvaluateEnterpriseFocus(ctx, obs, previewState);
                        EvaluateConsumptionExpectation(ctx, obs, previewState);
                        EvaluateComboSynergyPlan(ctx, obs, previewState);
                        EvaluateDynamicBoardEngines(ctx, obs, previewState);
                        EvaluateCharacterTimingPlan(ctx, obs);
                        break;
                }
            }
            finally
            {
                activeProfile = prevActive;
                activeProfileFingerprint = prevFp;
            }

            ctx.LastTriggerNode = trigger;
            ctx.LastUpdatedRound = obs.Round;
            ctx.LastUpdatedRevision = obs.StateRevision;
            ctx.LastOwnFacilityInstanceCount = obs.View?.Map?.Facilities?.Count(f => f != null && f.PlayerId == obs.SeatPlayerId && f.CityBoardSlotIndex >= 0) ?? 0;
            ctx.LastOwnDeclaredStyleCount = obs.Self?.DeclaredCityStyles?.Count(d => d != null) ?? 0;
            ctx.LastOwnBoardEngineSignature = ctx.DynamicBoardEngines?.BoardSignature
                ?? DynamicMarginalPricingService.BuildBoardEngineSignature(obs.View, obs.SeatPlayerId);
            ctx.Dirty = false;
            return ctx;
        }

        private static List<(string ItemId, string DefId)> CollectOwnEnterpriseCandidates(BotObservation obs)
        {
            var view = obs?.View;
            var result = new List<(string ItemId, string DefId)>();
            var seenDefs = new HashSet<string>(StringComparer.Ordinal);

            void AddCandidate(string itemId, string defId)
            {
                if (string.IsNullOrEmpty(defId) || !seenDefs.Add(defId))
                    return;
                result.Add((itemId ?? string.Empty, defId));
            }

            var entChoiceReq = obs?.OpenRequests?.FirstOrDefault(r => r != null && r.Kind == ExpansionSetupFlow.EnterpriseChoiceInteraction);
            if (entChoiceReq?.CandidateIds != null)
            {
                foreach (string cid in entChoiceReq.CandidateIds)
                {
                    if (string.IsNullOrEmpty(cid)) continue;
                    string resolvedDef = BotCandidateAdapter.ResolveCandidateDefinitionId(view, entChoiceReq, cid);
                    AddCandidate(cid, !string.IsNullOrEmpty(resolvedDef) ? resolvedDef : cid);
                }
            }

            if (view?.Preparation?.OwnEnterpriseCandidates != null)
            {
                foreach (var c in view.Preparation.OwnEnterpriseCandidates)
                {
                    if (c != null) AddCandidate(c.ItemId, c.DefinitionId);
                }
            }

            if (view?.Entrepreneurs?.OwnEnterpriseCandidates != null)
            {
                foreach (var c in view.Entrepreneurs.OwnEnterpriseCandidates)
                {
                    if (c != null) AddCandidate(c.ItemId, c.DefinitionId);
                }
            }

            return result;
        }

        private void EvaluateT0EntrepreneurCombos(StrategicContext ctx, BotObservation obs, GameState previewState)
        {
            var view = obs.View;
            var entReq = obs.OpenRequests.FirstOrDefault(r => r.Kind == EntrepreneurFlow.ChooseInteraction);
            if (entReq == null) return;

            var ownEnterpriseCandidates = CollectOwnEnterpriseCandidates(obs);
            if (ownEnterpriseCandidates.Count == 0)
                ownEnterpriseCandidates.Add((string.Empty, "enterprise.none"));

            var entrepreneurDefs = entReq.CandidateIds
                .Select(id => BotCandidateAdapter.ResolveCandidateDefinitionId(view, entReq, id))
                .Select((def, idx) => string.IsNullOrEmpty(def) ? entReq.CandidateIds[idx] : def)
                .ToList();

            var opponentCount = Math.Max(1, (view.Players?.Count ?? 4) - 1);
            var scenarios = new List<int> { 0, 1, 2, 3, 4, 5 };

            int seatOrderIdx = view.LaunchPlayerOrder?.IndexOf(obs.SeatPlayerId) ?? 0;
            if (seatOrderIdx < 0) seatOrderIdx = 0;

            double dispatchUnit = EstimateOperatorDispatchForRound(1);

            ctx.EnterpriseComboScores.Clear();
            ctx.EnterpriseOpeningScores.Clear();
            foreach (string entDef in entrepreneurDefs)
            {
                var gapsEnt = new List<string>();
                double entBase = capabilityInspector.ScoreEntrepreneurT0Baseline(
                    previewState, view, obs.SeatPlayerId, entDef, seatOrderIdx, ActiveProfile, gapsEnt);
                var entFeat = capabilityInspector.InspectEntrepreneur(previewState, view, obs.SeatPlayerId, entDef, ActiveProfile);

                foreach (var (empItemId, empDef) in ownEnterpriseCandidates)
                {
                    var scenarioScores = new List<double>(scenarios.Count);
                    var gaps = new List<string>(gapsEnt);

                    double empPlusSyn;
                    if (string.IsNullOrEmpty(empDef) || empDef == "enterprise.none")
                    {
                        gaps.Add("missing_enterprise_id");
                        empPlusSyn = 0.0;
                    }
                    else
                    {
                        empPlusSyn = capabilityInspector.ScoreEnterpriseT1OpeningValue(
                            previewState, view, obs.SeatPlayerId, empItemId, empDef, ActiveProfile, dispatchUnit, entFeat, out _);
                    }

                    foreach (int sc in scenarios)
                    {
                        double competitionNoise = ((sc % 3) - 1) * 3.5 - opponentCount * 0.5;
                        scenarioScores.Add(entBase + empPlusSyn + competitionNoise);
                    }

                    scenarioScores.Sort();
                    ctx.EnterpriseComboScores.Add(new EnterpriseComboEvaluation
                    {
                        EntrepreneurDefinitionId = entDef,
                        EnterpriseDefinitionId = empDef,
                        ExpectedScore = scenarioScores.Average(),
                        ScenarioP10 = scenarioScores[0],
                        ScenarioP90 = scenarioScores[scenarioScores.Count - 1],
                        ScenarioCoverage = 1.0,
                        ValuationGaps = gaps.Distinct(StringComparer.Ordinal).ToList()
                    });
                }
            }

            var best = ctx.EnterpriseComboScores
                .OrderByDescending(c => c.ExpectedScore)
                .ThenBy(c => c.EntrepreneurDefinitionId, StringComparer.Ordinal)
                .FirstOrDefault();
            if (best != null)
            {
                ctx.SelectedEntrepreneurId = best.EntrepreneurDefinitionId;
                var bestCombos = ctx.EnterpriseComboScores
                    .Where(c => c.EntrepreneurDefinitionId == best.EntrepreneurDefinitionId)
                    .OrderByDescending(c => c.ExpectedScore)
                    .ToList();
                foreach (var c in bestCombos)
                {
                    if (!string.IsNullOrEmpty(c.EnterpriseDefinitionId) && c.EnterpriseDefinitionId != "enterprise.none")
                        ctx.EnterpriseOpeningScores[c.EnterpriseDefinitionId] = c.ExpectedScore;
                }
                ctx.PreferredEnterpriseIds = bestCombos
                    .Select(c => c.EnterpriseDefinitionId)
                    .Where(d => !string.IsNullOrEmpty(d) && d != "enterprise.none")
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
            }
        }

        private void EvaluateT1EnterpriseSelection(StrategicContext ctx, BotObservation obs, GameState previewState)
        {
            var view = obs.View;
            var ownEnterpriseCandidates = CollectOwnEnterpriseCandidates(obs);
            if (ownEnterpriseCandidates.Count == 0) return;

            string currentEnt = view.Entrepreneurs?.Players?.FirstOrDefault(p => p.PlayerId == obs.SeatPlayerId)?.DefinitionId ?? ctx.SelectedEntrepreneurId;
            var entFeat = !string.IsNullOrEmpty(currentEnt)
                ? capabilityInspector.InspectEntrepreneur(previewState, view, obs.SeatPlayerId, currentEnt, ActiveProfile)
                : null;
            double dispatchUnit = EstimateOperatorDispatchForRound(1);

            ctx.EnterpriseOpeningScores.Clear();
            foreach (var (empItemId, empDef) in ownEnterpriseCandidates)
            {
                double score = capabilityInspector.ScoreEnterpriseT1OpeningValue(
                    previewState, view, obs.SeatPlayerId, empItemId, empDef, ActiveProfile, dispatchUnit, entFeat, out _);
                ctx.EnterpriseOpeningScores[empDef] = score;
            }

            ctx.PreferredEnterpriseIds = ownEnterpriseCandidates
                .Select(c => c.DefId)
                .OrderByDescending(defId => ctx.EnterpriseOpeningScores.TryGetValue(defId, out double sc) ? sc : double.NegativeInfinity)
                .ThenBy(defId => defId, StringComparer.Ordinal)
                .ToList();
        }

        private void EvaluateCityStyleBoardPlan(StrategicContext ctx, BotObservation obs, GameState previewState)
        {
            var view = obs?.View;
            var self = obs?.Self;
            var effectiveDefs = obs?.PublicDefinitions ?? publicDefinitions;
            int round = Math.Max(1, obs?.Round ?? 1);
            var styles = CollectPublicStyleIds(view);

            var boardPlan = new CityStyleBoardPlan { TargetLevel2LatestRound = 5 };
            if (styles.Count == 0 || view == null || self == null)
            {
                ctx.PrimaryStyleDirection = null;
                ctx.BackupStyleDirection = null;
                ctx.StyleBoardPlan = boardPlan;
                return;
            }

            // 1. 临时聚集点（万能可回盒过渡设施）数量预估：0 / 1 / >=2
            int wildcardExpected = 0;
            if (ctx.CardTracker != null && ctx.CardTracker.HasWildcardRetirableFacilityInGame)
            {
                int builtW = ctx.CardTracker.OwnBuiltWildcardRetirableCount;
                int supplyW = ctx.CardTracker.SupplyWildcardRetirableCount;
                int futureW = round <= 5 ? Math.Min(2, (supplyW + 1) / 2) : Math.Min(1, supplyW);
                wildcardExpected = Math.Min(3, builtW + futureW);
            }
            boardPlan.ExpectedWildcardCount = wildcardExpected;
            bool wildcardReshape = wildcardExpected > 0;
            bool allowOverlay = ctx.EntrepreneurPlan?.HasBlueprintStackPlan == true;
            int occupiedBoardSlots = view.Map?.Facilities?
                .Where(f => f != null && f.PlayerId == self.PlayerId && f.CityBoardSlotIndex >= 0)
                .Select(f => f.CityBoardSlotIndex)
                .Distinct()
                .Count() ?? 0;
            int emptyBoardSlots = Math.Max(0, BuildFacilityService.CityBoardSlotCount - occupiedBoardSlots);

            double overflowVal = ctx.OverflowAction?.MarginalActionValue ?? 10.0;
            double scoreUnit = ActiveProfile.GetBaseUnitPrice(AssetValueKind.Score);
            var tuning = ActiveTuning;
            double cellPenalty = wildcardReshape ? tuning.WildcardStyleCellPenalty : tuning.StyleCellPenalty;

            var ranked = new List<(string Id, double Score, YC.AI.Tactical.PatternPlacementMatch Match, CityStyleStructuralFeatures Feat)>();

            // 纯函数重建当前样式目标假设（每次清空重写，避免旧目标残留）
            ctx.ActiveGoals.RemoveAll(g => g == null || g.Category == "city_style");

            foreach (string id in styles)
            {
                if (!YC.AI.Tactical.OneStepCityStyleEvaluator.TryResolveCityStyleDefinition(view, id, out var def, effectiveDefs) || def == null)
                    continue;

                int alreadyDecl = self.DeclaredCityStyles?.Count(d =>
                    d != null && (string.Equals(d.CityStyleId, id, StringComparison.Ordinal) ||
                                  string.Equals(d.CityStyleId, def.CityStyleId, StringComparison.Ordinal))) ?? 0;
                if (def.MaxDeclarationsPerPlayer > 0 && alreadyDecl >= def.MaxDeclarationsPerPlayer)
                    continue;

                var feat = capabilityInspector.InspectCityStyle(previewState, view, self.PlayerId, round, id, ActiveProfile, overflowVal);
                var match = YC.AI.Tactical.OneStepCityStyleEvaluator.FindBestPatternPlacement(view, self.PlayerId, def, effectiveDefs, allowOverlay);

                if (feat.IsDeclareOnlyStyle)
                    boardPlan.DeclareOnlyStyleIds.Add(id);
                else if (feat.IsEngineStyle)
                    boardPlan.PriorityEngineStyleIds.Add(id);

                bool physicallyReachable = (allowOverlay || match.BlockedSlots <= wildcardExpected) &&
                                           (allowOverlay || emptyBoardSlots + wildcardExpected >= match.Missing);
                if (!physicallyReachable)
                    continue;

                // 单一目标源：统一区分可重复样式的最终目标次数（FinalTargetCount）、已完成次数与下一步
                int plannedFinalCount = Math.Max(1, alreadyDecl + 1);
                if (feat.IsRepeatableMarkerScalingStyle && round <= 5 && self.InfluenceSupply >= 10)
                {
                    int maxAllowed = def.MaxDeclarationsPerPlayer > 0 ? def.MaxDeclarationsPerPlayer : 3;
                    bool canSupportTriple = maxAllowed >= 3 && round <= 4 && self.InfluenceSupply >= 12 &&
                                            (allowOverlay || emptyBoardSlots + wildcardExpected >= match.Missing);
                    if (alreadyDecl >= 2 && canSupportTriple)
                    {
                        plannedFinalCount = 3;
                        boardPlan.TargetDeclareCounts[def.CityStyleId] = 3;
                    }
                    else if (alreadyDecl == 1 || (alreadyDecl == 0 && match.Missing <= 1 && round <= 4 && self.InfluenceSupply >= 12))
                    {
                        plannedFinalCount = canSupportTriple ? 3 : Math.Min(2, maxAllowed);
                        boardPlan.TargetDeclareCounts[def.CityStyleId] = plannedFinalCount;
                    }
                }

                ctx.ActiveGoals.Add(new StrategicGoalHypothesis
                {
                    GoalKey = "city_style:" + def.CityStyleId,
                    Category = "city_style",
                    DefinitionId = def.CityStyleId,
                    FinalTargetCount = plannedFinalCount,
                    CompletedCount = alreadyDecl,
                    NextStep = match.Missing == 0 ? $"declare:{def.CityStyleId}#{alreadyDecl + 1}" : $"build_missing_{match.Missing}:{def.CityStyleId}",
                    MissingCells = match.Missing,
                    LatestUsefulRound = feat.Level >= 2 ? 6 : 8,
                    IsFeasible = physicallyReachable,
                    RequiredBoardSlots = new List<int>(match.TargetSlots),
                    InvalidationConditions = new List<string> { "supply_exhausted", "board_blocked", "window_passed" }
                });

                // 估算样式生命周期收益（首次解锁计全额发动机折现；已宣告过的同款样式仅计边际增量，达上限或尾盘不再虚加发动机分，促使其转向 4~6 分高级样式）
                var ftPlan = ActiveFormula;
                int estFinishRound = Math.Min(8, round + Math.Max(0, match.Missing / 2));
                double engineLifetimeVal = 0.0;
                if (feat.IsEngineStyle)
                {
                    int availRounds = feat.HasFiniteUsageTrack
                        ? Math.Min(Math.Max(1, feat.InitialUsageCharges), Math.Max(0, 9 - estFinishRound))
                        : Math.Max(0, 9 - estFinishRound);
                    double perUse = Math.Max(0.0, feat.EstimatedSpecialNetValue);
                    engineLifetimeVal = perUse * Math.Min(ftPlan.StylePlanEngineUseCap, ftPlan.StylePlanEngineUseRate * availRounds);
                    if (alreadyDecl >= 1)
                    {
                        if (feat.IsRepeatableMarkerScalingStyle)
                        {
                            engineLifetimeVal = (alreadyDecl >= 3 || round >= 6) ? 0.0 : engineLifetimeVal * ftPlan.StylePlanRepeatDiscount;
                        }
                        else
                        {
                            engineLifetimeVal *= ftPlan.StylePlanRedeclareDiscount;
                        }
                    }
                }

                bool missLevel2Window = feat.Level >= 2 && round >= 6 && match.Missing >= 2 && wildcardExpected == 0;
                if (missLevel2Window)
                    engineLifetimeVal *= ftPlan.StylePlanMissedL2Discount;

                double effectiveMissing = Math.Max(0.0, match.Missing - Math.Min(match.Missing, wildcardExpected) * ftPlan.WildcardMissingCellRatio);
                double highStyleBonus = (wildcardReshape && def.Score >= 4) ? tuning.WildcardHighStyleBonus : 0.0;
                double styleOvBias = ActiveProfile.Profile?.ResolveCityStyleOverlay(def.CityStyleId)?.TargetPlanPriorityBias ?? 0.0;
                double styleScore = def.Score * scoreUnit + feat.DeclarationRewardValue + engineLifetimeVal - effectiveMissing * cellPenalty + highStyleBonus + styleOvBias;

                ranked.Add((id, styleScore, match, feat));
            }

            ranked.Sort((a, b) => b.Score.CompareTo(a.Score));
            // 选定最优物理可达 II 级（或 >=5 分高分多格）样式与窗口止损判定
            var bestL2 = ranked.FirstOrDefault(x => x.Feat.Level >= 2 || x.Feat.Score >= 5);
            int totalAlreadyDeclared = self.DeclaredCityStyles?.Count(d => d != null) ?? 0;
            int maxFeasibleL2Missing = round <= 2 ? 6 : round <= 4 ? 5 : round == 5 ? 4 : round == 6 ? 2 : 1;
            if (!string.IsNullOrEmpty(bestL2.Id))
            {
                boardPlan.TargetLevel2StyleId = bestL2.Id;
                boardPlan.Level2WindowMissed = (bestL2.Match.Missing > maxFeasibleL2Missing && wildcardExpected == 0) ||
                                               (round >= 8 && bestL2.Match.Missing >= 1);
            }
            else
            {
                boardPlan.Level2WindowMissed = true;
            }

            if (ranked.Count > 0)
            {
                var top = ranked[0];
                // 从 R1 起只要存在物理无冲突且在剩余回合建造窗口内的 II 级/5+ 分高分样式，优先锁定其靠边 6 格阶梯为主攻方向（仅 R1-R2 首张复合动力抢红区变奏例外）
                bool earlyMobilityRush = round <= 2 && totalAlreadyDeclared == 0 &&
                                         top.Feat.IsMobilityWithRoutePlacementStyle && top.Match.Missing <= 2;
                if (!string.IsNullOrEmpty(bestL2.Id) &&
                    !boardPlan.Level2WindowMissed &&
                    top.Feat.Level < 2 &&
                    top.Feat.Score < 5 &&
                    bestL2.Match.Missing <= maxFeasibleL2Missing &&
                    !earlyMobilityRush)
                {
                    top = bestL2;
                }

                boardPlan.PrimaryPlannedStyleId = top.Id;
                boardPlan.ReservedPrimarySlots = new List<int>(top.Match.TargetSlots);

                bool protectTop = (top.Feat.Level >= 2 || top.Feat.Score >= 4 || (top.Feat.IsEngineStyle && top.Feat.Score >= 3)) &&
                                  top.Match.TargetSlots.Count >= 3 &&
                                  top.Match.BlockedSlots <= wildcardExpected &&
                                  top.Match.Missing <= maxFeasibleL2Missing;
                bool protectL2 = !string.IsNullOrEmpty(bestL2.Id) &&
                                 !boardPlan.Level2WindowMissed &&
                                 bestL2.Match.TargetSlots.Count >= 3 &&
                                 bestL2.Match.BlockedSlots <= wildcardExpected &&
                                 bestL2.Match.Missing <= maxFeasibleL2Missing;
                boardPlan.ProtectBoardFromSmallConsume = !allowOverlay && wildcardExpected == 0 && round <= 7 && (protectTop || protectL2);

                ctx.PrimaryStyleDirection = new StyleDirectionPlan
                {
                    CityStyleId = top.Id,
                    RotationDegrees = top.Match.RotationDegrees,
                    TargetSlots = new List<int>(top.Match.TargetSlots),
                    MissingFacilityCount = top.Match.Missing,
                    EnableWildcardPanelReshaping = wildcardReshape,
                    SwitchCondition = "target_style_unavailable"
                };
            }
            if (ranked.Count > 1)
            {
                var bak = ranked.FirstOrDefault(x => x.Id != boardPlan.PrimaryPlannedStyleId);
                if (!string.IsNullOrEmpty(bak.Id))
                {
                    ctx.BackupStyleDirection = new StyleDirectionPlan
                    {
                        CityStyleId = bak.Id,
                        RotationDegrees = bak.Match.RotationDegrees,
                        TargetSlots = new List<int>(bak.Match.TargetSlots),
                        MissingFacilityCount = bak.Match.Missing,
                        EnableWildcardPanelReshaping = wildcardReshape,
                        SwitchCondition = "primary_style_invalidated"
                    };
                }
            }

            // 2. 给核塔/附属协同设施保留 4x3 面板正交邻接位
            bool shouldReserveAdjacency = round <= 5 &&
                ((ctx.CardTracker?.BuiltFreeMoveFacilityCount ?? 0) > 0 || (ctx.CardTracker?.SupplyFreeMoveFacilityCount ?? 0) > 0);
            if (!shouldReserveAdjacency && view.Map?.Facilities != null)
            {
                foreach (var f in view.Map.Facilities)
                {
                    if (f == null || f.PlayerId != self.PlayerId || string.IsNullOrEmpty(f.FacilityCardId)) continue;
                    var fFeat = capabilityInspector.ClassifyFacility(previewState, view, self.PlayerId, round, f.FacilityCardId, ActiveProfile, out _, profileFingerprint: ActiveProfileFingerprint);
                    if (fFeat.HasAdjacencySynergy) { shouldReserveAdjacency = true; break; }
                }
            }
            if (shouldReserveAdjacency && view.Map?.Facilities != null)
            {
                var occupiedBySelf = new HashSet<int>();
                var anchors = new List<int>();
                foreach (var f in view.Map.Facilities)
                {
                    if (f == null || f.PlayerId != self.PlayerId || f.CityBoardSlotIndex < 0) continue;
                    occupiedBySelf.Add(f.CityBoardSlotIndex);
                    var fFeat = capabilityInspector.ClassifyFacility(previewState, view, self.PlayerId, round, f.FacilityCardId, ActiveProfile, out _, profileFingerprint: ActiveProfileFingerprint);
                    if (fFeat.HasAdjacencySynergy || fFeat.HasFreeCityMove)
                        anchors.Add(f.CityBoardSlotIndex);
                }
                int cols = BuildFacilityService.CityBoardSlotCountPerRow;
                int rows = BuildFacilityService.CityBoardSlotCount / cols;
                var adjReserve = new HashSet<int>();
                foreach (int slot in anchors)
                {
                    int r = slot / cols;
                    int c = slot % cols;
                    int[] dr = { -1, 1, 0, 0 };
                    int[] dc = { 0, 0, -1, 1 };
                    for (int k = 0; k < 4; k++)
                    {
                        int nr = r + dr[k];
                        int nc = c + dc[k];
                        if (nr < 0 || nr >= rows || nc < 0 || nc >= cols) continue;
                        int nSlot = nr * cols + nc;
                        if (!occupiedBySelf.Contains(nSlot))
                            adjReserve.Add(nSlot);
                    }
                }
                boardPlan.AdjacencyReserveSlots.AddRange(adjReserve.OrderBy(s => s));
            }

            // 3. 马丁（图纸叠放载体）面板叠放前先宣告规划
            if (ctx.EntrepreneurPlan?.HasBlueprintStackPlan == true)
            {
                boardPlan.PreferDeclareBeforeOverlay = true;
                int bpRemain = 0;
                if (view.ItemZones?.Zones != null && view.ItemZones.Items != null)
                {
                    var bpZones = new HashSet<string>(
                        view.ItemZones.Zones
                            .Where(z => z?.Zone != null && z.Zone.OwnerPlayerId == self.PlayerId &&
                                        (string.Equals(z.Zone.LocalZoneId, "blueprints", StringComparison.Ordinal) ||
                                         string.Equals(z.Zone.TemplateId, "core.zone.card_facility_storage", StringComparison.Ordinal)))
                            .Select(z => z.Zone.ZoneId),
                        StringComparer.Ordinal);
                    if (bpZones.Count > 0)
                        bpRemain = view.ItemZones.Items.Count(it => it != null && bpZones.Contains(it.ZoneId));
                }
                boardPlan.BlueprintRemainingCount = bpRemain;
                boardPlan.HoldLowScoreUrbanizationForDualTowers = ctx.EntrepreneurPlan.WaitForCoreTowersBeforeBlueprintBuild;
            }

            boardPlan.Summary = $"w={wildcardExpected},pri={boardPlan.PrimaryPlannedStyleId},prot={boardPlan.ProtectBoardFromSmallConsume},l2={boardPlan.TargetLevel2StyleId}(miss={boardPlan.Level2WindowMissed})";
            ctx.StyleBoardPlan = boardPlan;
        }

        private void EvaluateTempoVariationPlan(StrategicContext ctx, BotObservation obs, GameState previewState)
        {
            var view = obs?.View;
            var self = obs?.Self;
            var plan = new TempoVariationPlan();
            if (view == null || self == null)
            {
                ctx.TempoVariation = plan;
                return;
            }

            int round = Math.Max(1, obs.Round);
            var effectiveDefs = obs.PublicDefinitions ?? publicDefinitions;
            double overflowVal = ctx.OverflowAction?.MarginalActionValue ?? 10.0;
            var supplyStyles = CollectPublicStyleIds(view);
            var declaredIds = new HashSet<string>(self.DeclaredCityStyleIds ?? new List<string>(), StringComparer.Ordinal);

            int cityDistToRed = 99;
            if (!string.IsNullOrEmpty(self.CityLocationId) && redZoneDistances.TryGetValue(self.CityLocationId, out int d))
                cityDistToRed = d;

            int unrevealedRed = ctx.CardTracker?.UnrevealedRedLocations ?? 0;
            int shards = self.Resources?.OriginiumShard ?? 0;
            int basicRes = (self.Resources?.Originium ?? 0) + shards + (self.Resources?.Iron ?? 0);

            int builtResourceProducers = 0;
            if (view.Map?.Facilities != null)
            {
                foreach (var f in view.Map.Facilities)
                {
                    if (f == null || f.PlayerId != self.PlayerId || string.IsNullOrEmpty(f.FacilityCardId)) continue;
                    var ff = capabilityInspector.ClassifyFacility(previewState, view, self.PlayerId, round, f.FacilityCardId, ActiveProfile, out _, profileFingerprint: ActiveProfileFingerprint);
                    if (ff.IsResourceProducer) builtResourceProducers++;
                }
            }

            var entStates = EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(view, self.PlayerId);
            bool hasExtraActionEnterprise = false;
            bool hasResourceEnterprise = false;
            foreach (var st in entStates)
            {
                var ef = capabilityInspector.InspectEnterprise(previewState, view, self.PlayerId, round, st.ItemId, st.DefId, st.Level, ActiveProfile, EstimateOperatorDispatchForRound(round), overflowVal);
                if (ef.HasBuildSpecial || ef.HasExtraActionSpecial) hasExtraActionEnterprise = true;
                if (ef.HasResourceEconomySynergy) hasResourceEnterprise = true;
            }

            CityStyleStructuralFeatures compStyle = null;
            int compMissing = 99;
            CityStyleStructuralFeatures milStyle = null;
            int milMissing = 99;
            CityStyleStructuralFeatures outpostStyle = null;
            int outpostMissing = 99;
            bool hasMaterialStyle = false;

            var candidateStyles = new HashSet<string>(supplyStyles, StringComparer.Ordinal);
            foreach (string decId in declaredIds) candidateStyles.Add(decId);

            foreach (string sId in candidateStyles)
            {
                if (!YC.AI.Tactical.OneStepCityStyleEvaluator.TryResolveCityStyleDefinition(view, sId, out var sDef, effectiveDefs) || sDef == null)
                    continue;
                var feat = capabilityInspector.InspectCityStyle(previewState, view, self.PlayerId, round, sId, ActiveProfile, overflowVal);
                var match = declaredIds.Contains(sId)
                    ? new YC.AI.Tactical.PatternPlacementMatch { Missing = 0 }
                    : YC.AI.Tactical.OneStepCityStyleEvaluator.FindBestPatternPlacement(view, self.PlayerId, sDef, effectiveDefs);

                if (feat.IsMobilityWithRoutePlacementStyle && (compStyle == null || match.Missing < compMissing))
                {
                    compStyle = feat;
                    compMissing = match.Missing;
                }
                if (feat.IsRepeatableMarkerScalingStyle && supplyStyles.Contains(sId) && (milStyle == null || match.Missing < milMissing))
                {
                    milStyle = feat;
                    milMissing = match.Missing;
                }
                if (feat.IsCitySelfOutpostStyle && (outpostStyle == null || match.Missing < outpostMissing))
                {
                    outpostStyle = feat;
                    outpostMissing = match.Missing;
                }
                if (feat.ProvidesMaterialReward)
                    hasMaterialStyle = true;
            }

            bool entStrongTempo = ctx.EntrepreneurPlan != null &&
                (ctx.EntrepreneurPlan.HasTacticalCommandEngine || ctx.EntrepreneurPlan.ActiveEntrepreneurActionCount >= 2);
            bool compActive = compStyle != null && round <= 3 && unrevealedRed >= 2 && cityDistToRed >= 2 &&
                              (declaredIds.Contains(compStyle.StyleId) || compMissing <= 2);
            int milDeclaredCount = (milStyle != null && self.DeclaredCityStyles != null)
                ? self.DeclaredCityStyles.Count(d => d != null && string.Equals(d.CityStyleId, milStyle.StyleId, StringComparison.Ordinal))
                : 0;
            var boardPlan = ctx.StyleBoardPlan;
            bool level2Active = boardPlan != null && !string.IsNullOrEmpty(boardPlan.TargetLevel2StyleId) && !boardPlan.Level2WindowMissed && round >= 2 && round <= 6;
            // 单一事实源：三军工变奏直接消费 StyleBoardPlan.TargetDeclareCounts 的最终目标判定，撤掉第二套平行判断
            int milTargetCount = 0;
            bool hasPlannedTripleMil = milStyle != null &&
                                       boardPlan?.TargetDeclareCounts != null &&
                                       boardPlan.TargetDeclareCounts.TryGetValue(milStyle.StyleId, out milTargetCount) &&
                                       milTargetCount >= 3;
            bool milActive = !level2Active && hasPlannedTripleMil && milDeclaredCount < milTargetCount &&
                             (!entStrongTempo || milDeclaredCount >= 1);
            bool outpostActive = !compActive && !entStrongTempo && outpostStyle != null && round <= 3 && shards <= 2 && cityDistToRed >= 2 &&
                                 (declaredIds.Contains(outpostStyle.StyleId) || outpostMissing <= 2);

            int rivalCitiesInRed = 0;
            if (view.Players != null && mapQuery?.Map?.Locations != null)
            {
                var redLocs = new HashSet<string>(mapQuery.Map.Locations.Where(l => l != null && l.IsRedZone).Select(l => l.LocationId), StringComparer.Ordinal);
                rivalCitiesInRed = view.Players.Count(p => p != null && p.PlayerId != self.PlayerId && !string.IsNullOrEmpty(p.CityLocationId) && redLocs.Contains(p.CityLocationId));
            }
            bool campSmooth = (cityDistToRed >= 2 || rivalCitiesInRed >= 2) &&
                              (builtResourceProducers >= 1 || (round <= 2 && basicRes >= 6)) &&
                              (overflowVal >= 12.5 || hasExtraActionEnterprise) &&
                              (hasMaterialStyle || hasResourceEnterprise);

            if (compActive)
            {
                int uses = round <= 2 ? 2 : 1;
                plan.Kind = TempoVariationKind.CompositePowerRush;
                plan.TargetStyleId = compStyle.StyleId;
                plan.TargetDeclareRound = 2;
                plan.TargetDeclareActionRound = 1;
                plan.PlannedUsesRemaining = uses;
                plan.ReservedOriginium = Math.Max(compStyle.SpecialOriginiumCost, 2) * uses;
                plan.ReservedShard = Math.Max(compStyle.SpecialShardCost, 1) * uses;
                plan.ReservedIron = Math.Max(compStyle.SpecialIronCost, 1) * uses;
                plan.RedZoneApproachBoost = ActiveFormula.TempoCompositeRedApproachBoost;
                plan.Reason = $"R{round}:composite_rush(dist={cityDistToRed},miss={compMissing},uses={uses})";
            }
            else if (level2Active)
            {
                plan.Kind = TempoVariationKind.Level2TimedEngine;
                plan.TargetStyleId = boardPlan.TargetLevel2StyleId;
                plan.TargetDeclareRound = 6;
                plan.PlannedUsesRemaining = 2;
                plan.Reason = $"R{round}:level2_timed({boardPlan.TargetLevel2StyleId})";
            }
            else if (milActive)
            {
                plan.Kind = TempoVariationKind.TripleMilitaryEngine;
                plan.TargetStyleId = milStyle.StyleId;
                plan.TargetDeclareRound = Math.Min(5, Math.Max(round, 4));
                plan.TargetDeclareActionRound = 0;
                plan.PlannedUsesRemaining = Math.Max(1, 9 - Math.Max(round, 6));
                plan.Reason = $"R{round}:triple_military(sup={self.InfluenceSupply},miss={milMissing})";
            }
            else if (outpostActive)
            {
                plan.Kind = TempoVariationKind.ShardStarvedOutpost;
                plan.TargetStyleId = outpostStyle.StyleId;
                plan.TargetDeclareRound = 2;
                plan.TargetDeclareActionRound = 0;
                plan.PlannedUsesRemaining = 2;
                plan.StrandedCityTokenDispatchBonus = ActiveFormula.TempoOutpostDispatchBonus;
                plan.Reason = $"R{round}:shard_starved_outpost(shards={shards},miss={outpostMissing})";
            }
            else if (campSmooth && !compActive)
            {
                plan.Kind = TempoVariationKind.ResourceSmoothCamp;
                plan.Reason = $"R{round}:resource_smooth_camp(prod={builtResourceProducers},ov={overflowVal:F1})";
            }
            else
            {
                plan.Kind = TempoVariationKind.Standard;
                plan.StopLossTriggered = boardPlan?.Level2WindowMissed == true;
                plan.Reason = $"R{round}:standard";
            }

            ctx.TempoVariation = plan;
        }

        private void HandleT5StyleInvalidation(StrategicContext ctx, BotObservation obs, GameState previewState)
        {
            if (ctx.PrimaryStyleDirection != null && !IsStyleInPublicSupply(obs.View, ctx.PrimaryStyleDirection.CityStyleId))
            {
                ctx.InvalidationConditions.Add($"R{obs.Round}:primary_style_invalidated:{ctx.PrimaryStyleDirection?.CityStyleId}");
                if (ctx.BackupStyleDirection != null && IsStyleInPublicSupply(obs.View, ctx.BackupStyleDirection.CityStyleId))
                {
                    ctx.PrimaryStyleDirection = ctx.BackupStyleDirection;
                    ctx.BackupStyleDirection = null;
                }
            }
            EvaluateCityStyleBoardPlan(ctx, obs, previewState);
        }

        private void RebuildBaseRolePreferences(StrategicContext ctx, BotObservation obs, GameState previewState)
        {
            ctx.BaseRolePreferences.Clear();
            ctx.SynergyRolePreferences.Clear();
            ctx.RolePreferences.Clear();
            if (ctx.EndgameModeActive) return;

            int round = Math.Max(1, obs.Round);
            ctx.ValueAdjustments.RemoveAll(a => round > a.ValidUntilRound);

            var view = obs.View;
            var self = obs.Self;
            if (view?.ItemZones?.Zones != null && view.ItemZones.Items != null && self != null)
            {
                var ownDeckZones = new HashSet<string>(
                    view.ItemZones.Zones
                        .Where(z => z?.Zone != null &&
                                    z.Zone.OwnerPlayerId == self.PlayerId &&
                                    IsCharacterDeckZone(z.Zone.TemplateId, z.Zone.LocalZoneId))
                        .Select(z => z.Zone.ZoneId),
                    StringComparer.Ordinal);

                var inspectedDefs = new HashSet<string>(StringComparer.Ordinal);
                string windowProfileFp = YC.AI.Config.BotConfigResolver.ComputeProfileFingerprint((ActiveProfile ?? new ValueProfileService()).WithoutDynamicPricing().Profile);
                foreach (var it in view.ItemZones.Items)
                {
                    if (it == null || !ownDeckZones.Contains(it.ZoneId) || string.IsNullOrEmpty(it.DefinitionId))
                        continue;
                    if (!inspectedDefs.Add(it.DefinitionId)) continue;

                    capabilityInspector.InspectCharacterDeckCapabilities(
                        previewState, view, self.PlayerId, round, ActiveProfile, it.DefinitionId,
                        out bool isEarlyEco, out bool isHighGoldFinisher, out _, out _, out _,
                        profileFingerprint: windowProfileFp);

                    if (round <= 3 && isEarlyEco)
                    {
                        ctx.BaseRolePreferences[it.DefinitionId] = ActiveFormula.RolePrefEarlyEcoBonus;
                    }
                    else if (round >= 5 && isHighGoldFinisher)
                    {
                        ctx.BaseRolePreferences[it.DefinitionId] = ActiveFormula.RolePrefLateGoldFinisherBonus;
                    }
                }
            }

            foreach (var kv in ctx.BaseRolePreferences)
            {
                ctx.RolePreferences[kv.Key] = kv.Value;
            }
        }

        /// <summary>
        /// 全量纯函数战略重建：保证冷启动、重算、不同触发顺序与读档恢复在相同可见事实下得到逐项一致的长期偏好与目标。
        /// </summary>
        public StrategicContext RebuildFromFacts(BotObservation obs, ValueProfileService activeProfileOverride = null)
        {
            var fresh = new StrategicContext
            {
                SeatPlayerId = obs?.SeatPlayerId ?? -1,
                Dirty = true
            };
            return UpdateIfNeeded(fresh, obs, activeProfileOverride);
        }

        private void ActivateT6EndgameTransition(StrategicContext ctx, BotObservation obs)
        {
            ctx.EndgameModeActive = true;
            ctx.RolePreferences.Clear();
            ctx.SynergyTags.Clear();
            ctx.ValueAdjustments.RemoveAll(a => a.ValidUntilRound < 7 || a.InvalidationCondition == "endgame_cancel");
            ctx.InvalidationConditions.Add($"R{obs.Round}:T6_endgame_activated");
        }

        private static bool IsStyleInPublicSupply(GameStateView view, string styleId)
        {
            if (view == null || string.IsNullOrEmpty(styleId)) return false;
            return CollectPublicStyleIds(view).Contains(styleId);
        }

        private static List<string> CollectPublicStyleIds(GameStateView view)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (view?.Decks?.PublicCityStyleSupplyIds != null)
            {
                foreach (var id in view.Decks.PublicCityStyleSupplyIds)
                    if (!string.IsNullOrEmpty(id)) ids.Add(id);
            }
            if (view?.ItemZones?.Zones != null && view.ItemZones.Items != null)
            {
                var zones = new HashSet<string>(
                    view.ItemZones.Zones
                        .Where(z => z?.Zone != null &&
                                    (z.Zone.TemplateId == "core.zone.city_style_supply" ||
                                     z.Zone.TemplateId == "core.zone.city_style_display" ||
                                     (z.Zone.LocalZoneId ?? string.Empty).Contains("city_style_supply") ||
                                     (z.Zone.LocalZoneId ?? string.Empty).Contains("city_style_display")))
                        .Select(z => z.Zone.ZoneId),
                    StringComparer.Ordinal);
                foreach (var item in view.ItemZones.Items)
                {
                    if (item != null && zones.Contains(item.ZoneId) && !string.IsNullOrEmpty(item.DefinitionId))
                        ids.Add(item.DefinitionId);
                }
            }
            return ids.ToList();
        }

        private void EvaluateRouteStance(StrategicContext ctx, BotObservation obs, GameState previewState)
        {
            var view = obs?.View;
            var self = obs?.Self;
            if (view == null || self == null) return;

            int round = Math.Max(1, obs.Round);
            double redScore = 0.0;
            double campScore = 0.0;

            int unrevealedRedCount = 0;
            int rivalCitiesInRed = 0;
            int rivalInfInRed = 0;
            bool selfInRed = false;
            var redIds = new HashSet<string>(StringComparer.Ordinal);
            if (mapQuery?.Map?.Locations != null)
            {
                foreach (var loc in mapQuery.Map.Locations)
                {
                    if (loc == null || !loc.IsRedZone) continue;
                    redIds.Add(loc.LocationId);
                    bool revealed = view.Map?.ResourceTokens?.Any(t => t.LocationId == loc.LocationId) == true;
                    if (!revealed) unrevealedRedCount++;
                }
            }
            if (view.Players != null)
            {
                foreach (var p in view.Players)
                {
                    if (p == null || string.IsNullOrEmpty(p.CityLocationId)) continue;
                    if (!redIds.Contains(p.CityLocationId)) continue;
                    if (p.PlayerId == self.PlayerId) selfInRed = true;
                    else rivalCitiesInRed++;
                }
            }
            if (view.Map?.Influences != null)
            {
                foreach (var inf in view.Map.Influences)
                {
                    if (inf != null && inf.PlayerId != self.PlayerId && redIds.Contains(inf.LocationId))
                        rivalInfInRed++;
                }
            }

            var ftRs = ActiveFormula;
            redScore += Math.Min(11.0, unrevealedRedCount * ftRs.RouteStanceUnrevRedWeight);
            redScore -= rivalCitiesInRed * ftRs.RouteStanceRivalCityPenalty + Math.Min(6.0, rivalInfInRed * ftRs.RouteStanceRivalInfWeight);
            if (selfInRed) redScore += ftRs.RouteStanceSelfInRedBonus;
            if (rivalCitiesInRed >= 2) campScore += ftRs.RouteStanceCrowdedRedCampBonus;

            if (!string.IsNullOrEmpty(self.CityLocationId) && redZoneDistances.TryGetValue(self.CityLocationId, out int dist))
            {
                if (dist == 0) redScore += 4.0;
                else if (dist == 1) redScore += 5.0;
                else if (dist == 2) redScore += 3.0;
                else if (dist == 3) redScore += 0.5;
                else { redScore -= 2.5; campScore += 3.5; }
            }
            else
            {
                redScore += 2.0;
            }

            int shards = self.Resources?.OriginiumShard ?? 0;
            int gold = self.Resources?.GoldVoucher ?? 0;
            int basicRes = (self.Resources?.Originium ?? 0) + (self.Resources?.Iron ?? 0) + shards;
            if (shards >= 4) redScore += ftRs.RouteStanceHighShardBonus;
            else if (shards >= 2) redScore += ftRs.RouteStanceMidShardBonus;
            else if (round <= 2 && unrevealedRedCount <= 2) campScore += 2.0;

            int builtCount = view.Map?.Facilities?.Count(f => f != null && f.PlayerId == self.PlayerId) ?? 0;
            int builtResourceProducers = 0;
            if (view.Map?.Facilities != null)
            {
                foreach (var f in view.Map.Facilities)
                {
                    if (f == null || f.PlayerId != self.PlayerId || string.IsNullOrEmpty(f.FacilityCardId)) continue;
                    var ff = capabilityInspector.ClassifyFacility(previewState, view, self.PlayerId, round, f.FacilityCardId, ActiveProfile, out _, profileFingerprint: ActiveProfileFingerprint);
                    if (ff.IsResourceProducer) builtResourceProducers++;
                }
            }
            int emptySlots = Math.Max(0, BuildFacilityService.CityBoardSlotCount - builtCount);
            if (round >= 3 && emptySlots >= 4 && builtResourceProducers >= 1 && (gold >= 14 || basicRes >= 7)) campScore += ftRs.RouteStanceRichBoardCampBonus;
            if (builtCount >= 6) redScore += ftRs.RouteStanceFullBoardRedBonus;

            int styleMissing = ctx.PrimaryStyleDirection != null && ctx.PrimaryStyleDirection.MissingFacilityCount > 0
                ? ctx.PrimaryStyleDirection.MissingFacilityCount
                : EstimateStyleMissingCount(view, self, ctx.PrimaryStyleDirection?.CityStyleId, obs.PublicDefinitions ?? publicDefinitions);
            if (styleMissing > 0 && styleMissing <= 2) campScore += ftRs.RouteStanceStyleCloseCampBonus;
            else if (styleMissing == 3 && round >= 4) campScore += 2.5;

            if (ctx.TempoVariation?.Kind == TempoVariationKind.CompositePowerRush)
                redScore += ftRs.RouteStanceCompositeRedBonus;
            else if (ctx.TempoVariation?.Kind == TempoVariationKind.ResourceSmoothCamp)
                campScore += ftRs.RouteStanceSmoothCampBonus;
            else if (basicRes < 4 && gold < 10 && builtResourceProducers == 0)
                campScore -= ftRs.RouteStancePoorCampPenalty;

            if (round <= 5 && unrevealedRedCount > 0) redScore += 2.2;
            redScore += ActiveTuning.RouteStanceRedZoneBias;

            double diff = redScore - campScore;
            double hyst = ftRs.RouteStanceSwitchHysteresis;
            StrategicRouteStance nextStance;
            if (ctx.RouteStance == StrategicRouteStance.Undecided)
            {
                nextStance = diff >= 0.0 ? StrategicRouteStance.RedZone : StrategicRouteStance.Camp;
            }
            else if (ctx.RouteStance == StrategicRouteStance.RedZone)
            {
                nextStance = diff < -hyst ? StrategicRouteStance.Camp : StrategicRouteStance.RedZone;
            }
            else
            {
                nextStance = diff > hyst ? StrategicRouteStance.RedZone : StrategicRouteStance.Camp;
            }

            if (ctx.RouteStance != StrategicRouteStance.Undecided && nextStance != ctx.RouteStance)
            {
                ctx.InvalidationConditions.Add($"R{round}:route_switched:{ctx.RouteStance}->{nextStance}(diff={diff:F1})");
            }
            ctx.RouteStance = nextStance;
            ctx.RouteConfidence = Math.Abs(diff);
            ctx.RouteReason = $"R{round}:red={redScore:F1},camp={campScore:F1},unrevRed={unrevealedRedCount},rivalRed={rivalCitiesInRed},styleGap={styleMissing},shards={shards}";
        }

        private static int EstimateStyleMissingCount(GameStateView view, PlayerStateView self, string styleId, GameContentDefinitions contentDefs)
        {
            if (self == null || string.IsNullOrEmpty(styleId)) return 99;
            if (!YC.AI.Tactical.OneStepCityStyleEvaluator.TryResolveCityStyleDefinition(view, styleId, out var def, contentDefs) || def == null) return 99;
            int req = def.DeclarationRequirement?.RequiredPatternCells?.Count ?? 0;
            if (req <= 0) req = Math.Max(1, def.DeclarationRequirement?.RequiredFacilityCount ?? 3);
            int built = view?.Map?.Facilities?.Count(f => f != null && f.PlayerId == self.PlayerId) ?? 0;
            return Math.Max(1, req - Math.Min(req - 1, built / 2));
        }

        private void EvaluateEnterpriseFocus(StrategicContext ctx, BotObservation obs, GameState previewState)
        {
            var view = obs?.View;
            if (view == null) return;
            var states = EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(view, obs.SeatPlayerId);
            if (states.Count == 0) return;

            int round = Math.Max(1, obs.Round);
            var plan = new EnterpriseFocusPlan
            {
                SwitchCondition = "enterprise_max_level_or_accelerator_unlocked"
            };

            var ranked = new List<(string DefId, int Level, double Score)>();
            string bestAccelDef = string.Empty;
            int bestAccelLevel = 0;
            double bestAccelScore = -1.0;

            bool hasOtherNonFull = states.Count(s => s.Level < 5) >= 2;
            double dispatchUnit = EstimateOperatorDispatchForRound(round);
            double overflowVal = ctx.OverflowAction?.MarginalActionValue ?? 10.0;

            foreach (var st in states)
            {
                if (string.IsNullOrEmpty(st.DefId)) continue;
                var feat = capabilityInspector.InspectEnterprise(
                    previewState, view, obs.SeatPlayerId, round, st.ItemId, st.DefId, st.Level, ActiveProfile, dispatchUnit, overflowVal);

                double trackScore = feat.RemainingTrackScore;
                double coopScale = ActiveTuning.EnterpriseCoopBonusScale;
                var ftEntFoc = ActiveFormula;

                if (ctx.CardTracker != null && feat.IsSharedMarkerPool)
                {
                    ctx.CardTracker.OpponentEnterpriseActiveCounts.TryGetValue(st.DefId, out int oppActive);
                    if (oppActive >= 1)
                        trackScore += Math.Min(14.0, ftEntFoc.EnterpriseSharedPoolBaseBonus + oppActive * 4.0) * coopScale;
                    else if (round >= 2)
                        trackScore -= ftEntFoc.EnterpriseSharedPoolSoloPenalty * coopScale;
                }
                if (ctx.CardTracker != null && ctx.CardTracker.SupplyEnterpriseSpecialFacilityCount > 0 &&
                    (feat.HasBuildSpecial || feat.HasExtraActionSpecial))
                {
                    trackScore += Math.Max(0.0, overflowVal * 0.55) * coopScale;
                }
                if (ctx.EntrepreneurPlan != null &&
                    ctx.EntrepreneurPlan.HasBlueprintStackPlan &&
                    feat.IsSharedMarkerPool)
                {
                    trackScore += 6.5;
                }
                var entOvFocus = ActiveProfile.Profile?.ResolveEnterpriseOverlay(st.DefId);
                if (entOvFocus != null)
                {
                    trackScore += entOvFocus.UpgradeFocusBias;
                }
                if (ActiveProfile.Profile != null && states.Count >= 2)
                {
                    foreach (var otherSt in states)
                    {
                        if (!string.IsNullOrEmpty(otherSt.DefId) && !string.Equals(otherSt.DefId, st.DefId, StringComparison.Ordinal))
                        {
                            trackScore += ftEntFoc.EnterpriseFocusPairSynergyWeight * ActiveProfile.Profile.ResolveEnterprisePairSynergy(st.DefId, otherSt.DefId);
                        }
                    }
                }

                plan.EnterpriseTrackScores[st.DefId] = Math.Round(trackScore, 2);
                if (st.Level < 5)
                {
                    ranked.Add((st.DefId, st.Level, trackScore));
                }

                if (round <= 5 && hasOtherNonFull && feat.IsEarlyUpgradeAccelerator)
                {
                    double accelScore = (feat.AcceleratorLevel == 1 ? 10.0 : 6.0) + (st.Level < feat.AcceleratorLevel ? 2.0 : 0.0);
                    if (accelScore > bestAccelScore)
                    {
                        bestAccelScore = accelScore;
                        bestAccelDef = st.DefId;
                        bestAccelLevel = feat.AcceleratorLevel;
                    }
                }
            }

            ranked.Sort((a, b) => b.Score.CompareTo(a.Score));
            if (ranked.Count > 0)
            {
                if (!string.IsNullOrEmpty(bestAccelDef) &&
                    ranked.Count > 1 &&
                    string.Equals(ranked[0].DefId, bestAccelDef, StringComparison.Ordinal) &&
                    bestAccelLevel == 1)
                {
                    plan.PrimaryEnterpriseDefId = ranked[1].DefId;
                    plan.SecondaryEnterpriseDefId = ranked[0].DefId;
                }
                else
                {
                    plan.PrimaryEnterpriseDefId = ranked[0].DefId;
                    if (ranked.Count > 1) plan.SecondaryEnterpriseDefId = ranked[1].DefId;
                }
            }

            if (!string.IsNullOrEmpty(bestAccelDef) &&
                !string.Equals(bestAccelDef, plan.PrimaryEnterpriseDefId, StringComparison.Ordinal))
            {
                plan.OpeningAcceleratorDefId = bestAccelDef;
                plan.AcceleratorTargetLevel = bestAccelLevel;
            }

            EstimateRemainingUpgradeBudget(plan, obs, previewState, states);
            ctx.EnterpriseFocus = plan;
        }

        private void RefreshEstimatedRemainingUpgradeBudget(StrategicContext ctx, BotObservation obs, GameState previewState)
        {
            if (ctx == null || obs?.View == null) return;
            var states = EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(obs.View, obs.SeatPlayerId);
            if (ctx.EnterpriseFocus == null)
                ctx.EnterpriseFocus = new EnterpriseFocusPlan();
            EstimateRemainingUpgradeBudget(ctx.EnterpriseFocus, obs, previewState, states);
        }

        private void EstimateRemainingUpgradeBudget(
            EnterpriseFocusPlan plan,
            BotObservation obs,
            GameState previewState,
            IReadOnlyList<EnterpriseSeatState> enterpriseStates)
        {
            if (plan == null || obs?.View == null) return;
            var view = obs.View;
            int playerId = obs.SeatPlayerId;
            int round = Math.Max(1, obs.Round);
            var phase = obs.Phase;
            var self = view.Players?.FirstOrDefault(p => p != null && p.PlayerId == playerId);

            // 1. 规则固定里程碑（红区开启全员 +1 升级）与对手全员升级保守溢出
            var ftBudget = ActiveProfile?.Profile?.FormulaTuning;
            double oppSpillRate = Math.Max(0.0, ftBudget?.EnterpriseOppSpilloverRate ?? 0.18);
            double budgetScale = Math.Max(0.20, ftBudget?.EnterpriseUpgradeBudgetScale ?? 1.00);
            int playerCount = Math.Max(2, view.Players?.Count ?? 4);
            int openRound = playerCount == 4 ? 4 : (playerCount == 3 ? 5 : 6);
            double ruleAndSpill = 0.0;
            if (round < openRound)
            {
                ruleAndSpill += 1.0;
            }
            if (round < 8)
            {
                // 同桌其余玩家可能打出全员升级（如玛恩纳战略）的保守期望，随剩余回合自然归零
                ruleAndSpill += (playerCount - 1) * oppSpillRate * Math.Max(0, 8 - round) / 7.0;
            }

            // 2. 本人已知角色牌组（手牌 / 盖牌 / 弃牌 / 持续区）循环升级期望
            double fromChars = 0.0;
            double specialTriggerExpected = 0.0;
            if (view.ItemZones?.Zones != null && view.ItemZones.Items != null)
            {
                var handZones = new HashSet<string>(StringComparer.Ordinal);
                var coveredZones = new HashSet<string>(StringComparer.Ordinal);
                var discardZones = new HashSet<string>(StringComparer.Ordinal);
                var persistZones = new HashSet<string>(StringComparer.Ordinal);
                foreach (var z in view.ItemZones.Zones)
                {
                    if (z?.Zone == null || z.Zone.OwnerPlayerId != playerId) continue;
                    string loc = z.Zone.LocalZoneId ?? string.Empty;
                    string tpl = z.Zone.TemplateId ?? string.Empty;
                    if (tpl == "core.zone.character_hand" || loc == "hand" || loc == "character_hand") handZones.Add(z.Zone.ZoneId);
                    else if (tpl == "core.zone.character_covered" || loc == "character_covered") coveredZones.Add(z.Zone.ZoneId);
                    else if (tpl == "core.zone.character_discard" || loc == "discard" || loc == "character_discard") discardZones.Add(z.Zone.ZoneId);
                    else if (tpl == "core.zone.character_persistent" || loc == "persistent") persistZones.Add(z.Zone.ZoneId);
                }

                var handDefs = new List<string>();
                var handItems = new List<(string ItemId, string DefId)>();
                var coveredItems = new List<(string ItemId, string DefId)>();
                var discardItems = new List<(string ItemId, string DefId)>();
                var persistItems = new List<(string ItemId, string DefId)>();
                foreach (var it in view.ItemZones.Items)
                {
                    if (it == null || string.IsNullOrEmpty(it.DefinitionId)) continue;
                    if (handZones.Contains(it.ZoneId)) handItems.Add((it.ItemId, it.DefinitionId));
                    else if (coveredZones.Contains(it.ZoneId)) coveredItems.Add((it.ItemId, it.DefinitionId));
                    else if (discardZones.Contains(it.ZoneId)) discardItems.Add((it.ItemId, it.DefinitionId));
                    else if (persistZones.Contains(it.ZoneId)) persistItems.Add((it.ItemId, it.DefinitionId));
                }

                int remFutureCovers = Math.Max(0, 8 - round) + (phase <= GamePhase.CharacterCover ? 1 : 0);
                int handCnt = handItems.Count;
                int totalCycle = Math.Max(1, handCnt + discardItems.Count + coveredItems.Count);
                double extraAfterHand = Math.Max(0.0, remFutureCovers - handCnt);
                double pHandPlay = Math.Min(1.0, remFutureCovers / (double)Math.Max(1, handCnt))
                                 + (extraAfterHand > 0.0 ? Math.Min(1.2, extraAfterHand / totalCycle) : 0.0);
                double pDiscardPlay = extraAfterHand > 0.0 ? Math.Min(1.5, extraAfterHand / totalCycle) : 0.0;

                var ftBud = ActiveFormula;
                double singleFaceProb = Math.Max(0.10, Math.Min(1.0, ftBud.EnterpriseBudgetSingleFaceProb));
                double persistUpgFac = Math.Max(0.05, ftBud.EnterpriseBudgetPersistUpgFactor);
                double ExpectedCardUpgrade(string itemId, string defId, out bool hasSpecTrig)
                {
                    capabilityInspector.InspectCharacterUpgradePotential(
                        previewState, view, playerId, defId,
                        out int sUpg, out int tUpg, out _, out _, out hasSpecTrig,
                        cardInstanceId: itemId ?? string.Empty);
                    if (sUpg <= 0 && tUpg <= 0) return 0.0;
                    if (sUpg > 0 && tUpg > 0) return 0.5 * (sUpg + tUpg) * 0.92;
                    return Math.Max(sUpg, tUpg) * singleFaceProb;
                }

                foreach (var cov in coveredItems)
                {
                    double cardUpg = ExpectedCardUpgrade(cov.ItemId, cov.DefId, out bool hasTrig);
                    bool canUseNow = phase <= GamePhase.ActionRound2 &&
                                     (view.Characters?.Any(c => c != null && string.Equals(c.ItemId, cov.ItemId, StringComparison.Ordinal) && c.CanUse) ?? false);
                    double plays = (canUseNow ? 1.0 : 0.0) + pDiscardPlay;
                    fromChars += cardUpg * plays;
                    if (hasTrig) specialTriggerExpected += plays;
                }
                for (int i = 0; i < handItems.Count; i++)
                {
                    double cardUpg = ExpectedCardUpgrade(handItems[i].ItemId, handItems[i].DefId, out bool hasTrig);
                    fromChars += cardUpg * pHandPlay;
                    if (hasTrig) specialTriggerExpected += pHandPlay;
                }
                for (int i = 0; i < discardItems.Count; i++)
                {
                    double cardUpg = ExpectedCardUpgrade(discardItems[i].ItemId, discardItems[i].DefId, out bool hasTrig);
                    fromChars += cardUpg * pDiscardPlay;
                    if (hasTrig) specialTriggerExpected += pDiscardPlay;
                }
                for (int i = 0; i < persistItems.Count; i++)
                {
                    capabilityInspector.InspectCharacterUpgradePotential(
                        previewState, view, playerId, persistItems[i].DefId,
                        out _, out _, out int pUpg, out _, out bool hasTrig,
                        cardInstanceId: persistItems[i].ItemId ?? string.Empty);
                    int remCleanups = Math.Max(0, 9 - round) - (phase > GamePhase.Cleanup ? 1 : 0);
                    if (pUpg > 0 && remCleanups > 0)
                        fromChars += pUpg * remCleanups * persistUpgFac;
                    if (hasTrig && remCleanups > 0)
                        specialTriggerExpected += remCleanups * 0.50;
                }
            }

            // 3. 已宣告城市样式剩余升级次数 + 已解锁升级类企业特效（如罗德岛 L1 / 岩蹄 L2）
            double fromStylesAndSpecials = 0.0;
            var ftBudSty = ActiveFormula;
            if (self?.DeclaredCityStyles != null)
            {
                int remActionRounds = Math.Max(0, 8 - round) * 2 + (phase <= GamePhase.ActionRound1 ? 2 : (phase == GamePhase.ActionRound2 ? 1 : 0));
                foreach (var st in self.DeclaredCityStyles)
                {
                    if (st == null || st.RemainingSpecialActionUses <= 0 || string.IsNullOrEmpty(st.CityStyleId)) continue;
                    int styleUpg = capabilityInspector.EstimateCityStyleSpecialUpgrades(previewState, view, playerId, st.CityStyleId);
                    if (styleUpg > 0)
                    {
                        int usable = Math.Min(st.RemainingSpecialActionUses, Math.Max(0, remActionRounds));
                        fromStylesAndSpecials += styleUpg * usable * Math.Max(0.10, ftBudSty.EnterpriseBudgetStyleUpgFactor);
                    }
                }
            }

            if (enterpriseStates != null && effectRegistry != null && previewState != null && specialTriggerExpected > 0.0)
            {
                int maxUnlockedUpgSpecial = 0;
                for (int i = 0; i < enterpriseStates.Count; i++)
                {
                    var est = enterpriseStates[i];
                    if (est.Level <= 0) continue;
                    var entDef = effectRegistry.EnterpriseDefinitions?.FindEnterprise(est.DefId);
                    if (entDef?.Levels == null) continue;
                    for (int lv = 1; lv <= est.Level && lv <= 5; lv++)
                    {
                        var lvDef = entDef.Levels.FirstOrDefault(x => x != null && x.Level == lv);
                        if (lvDef == null || !string.Equals(lvDef.Kind, "special", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(lvDef.AbilityId))
                            continue;
                        if (effectRegistry.TryPreviewEnterpriseAbilitySpecs(previewState, playerId, est.ItemId ?? string.Empty, lvDef.AbilityId, out var sSpecs))
                        {
                            int u = ContentCapabilityInspector.CountEnterpriseUpgradesInSpecs(sSpecs, out _, playerId);
                            if (u > maxUnlockedUpgSpecial) maxUnlockedUpgSpecial = u;
                        }
                    }
                }
                if (maxUnlockedUpgSpecial > 0)
                {
                    fromStylesAndSpecials += maxUnlockedUpgSpecial * Math.Min(specialTriggerExpected * Math.Max(0.05, ftBudSty.EnterpriseBudgetSpecialTrigFactor), Math.Max(0, 8 - round) * 0.70);
                }
            }

            // 4. 企业家模式可见能力/回合卡的升级能力估算
            if (view.Entrepreneurs?.Players != null && effectRegistry != null && previewState != null)
            {
                var epView = view.Entrepreneurs.Players.FirstOrDefault(p => p != null && p.PlayerId == playerId);
                if (epView != null && !string.IsNullOrEmpty(epView.DefinitionId))
                {
                    int entDefUpg = capabilityInspector.EstimateCityStyleSpecialUpgrades(previewState, view, playerId, epView.DefinitionId);
                    if (entDefUpg > 0 && round < 8)
                    {
                        fromStylesAndSpecials += Math.Min(2.5, entDefUpg * Math.Max(0, 8 - round) * 0.25);
                    }
                }
            }

            plan.UpgradeBudgetFromCharacters = Math.Round(fromChars, 2);
            plan.UpgradeBudgetFromStylesAndSpecials = Math.Round(fromStylesAndSpecials, 2);
            plan.UpgradeBudgetFromRuleAndSpillover = Math.Round(ruleAndSpill, 2);
            plan.EstimatedRemainingUpgrades = Math.Round(
                Math.Max(0.0, Math.Min(20.0, (fromChars + fromStylesAndSpecials + ruleAndSpill) * budgetScale)), 2);
        }

        private double EstimateOperatorDispatchForRound(int estRound)
        {
            double baseRef = ActiveProfile.GetEffectValue("operator.dispatch", estRound);
            double tf = GetOperatorDispatchTimeFactor(estRound, GamePhase.RoundStart, ActiveFormula);
            return baseRef * tf;
        }

        internal static double GetOperatorDispatchTimeFactor(int round, GamePhase phase, TacticalFormulaParams ft = null)
        {
            double early = Math.Max(0.20, ft?.DispatchTimeCurveEarlyScale ?? 1.50);
            double r7 = Math.Max(0.05, ft?.DispatchTimeCurveR7Scale ?? 0.45);
            if (round <= 1) return early;
            if (round <= 7)
            {
                // 保持默认锚点曲线形状（R1=1.50, R2=1.40, R3=1.25, R4=1.10, R5=0.90, R6=0.70, R7=0.45），随 early/r7 两个可训端锚点平滑缩放
                double t;
                switch (round)
                {
                    case 2: t = 0.095238; break;
                    case 3: t = 0.238095; break;
                    case 4: t = 0.380952; break;
                    case 5: t = 0.571429; break;
                    case 6: t = 0.761905; break;
                    default: t = 1.0; break;
                }
                return early + (r7 - early) * t;
            }
            bool beforeCover = phase == GamePhase.RoundStart || phase == GamePhase.CharacterCover;
            return beforeCover ? Math.Max(0.05, r7 * 0.7778) : 0.05;
        }

        /// <summary>
        /// 统一建房过剩金券清算补贴（供 BotActionRoundCandidateBuilder 与 BotInteractionCandidateBuilder 共用）。
        /// </summary>
        internal static double ComputeExcessBuildGoldLiquidationBonus(
            ConsumptionExpectation cons,
            TacticalFormulaParams ft,
            ValueProfileService vp,
            int round,
            int curGold,
            int facilityGoldCost,
            int facilityScore)
        {
            if (ft == null || vp == null || facilityGoldCost <= 0) return 0.0;
            int withOutBase = (int)Math.Round(Math.Max(0.0, ft.BuildGoldReserveWithOutlet));
            int noOutBase = (int)Math.Round(Math.Max(0.0, ft.BuildGoldReserveNoOutlet));
            int consTgt = cons?.HasGoldToScoreOutlet == true
                ? (cons.GoldReserveTarget > 0 ? cons.GoldReserveTarget : withOutBase)
                : noOutBase;
            int baseResTgt = cons?.HasGoldToScoreOutlet == true ? Math.Max(withOutBase, consTgt) : noOutBase;
            int effectiveReserve = round >= 8
                ? (cons?.HasGoldToScoreOutlet == true
                    ? (cons.GoldReserveTarget > 0 ? Math.Min(cons.GoldReserveTarget, Math.Max(0, withOutBase / 2)) : Math.Max(0, withOutBase / 2))
                    : 0)
                : round == 7
                    ? (cons?.HasGoldToScoreOutlet == true && cons.GoldReserveTarget > 0
                        ? Math.Min(cons.GoldReserveTarget, baseResTgt / 2)
                        : baseResTgt / 2)
                    : baseResTgt;
            int excessPortion = Math.Max(0, Math.Min(facilityGoldCost, curGold - effectiveReserve));
            if (excessPortion <= 0) return 0.0;

            double earlyCap = Math.Max(0.05, Math.Min(1.0, ft.BuildEarlySurplusGoldRatioCap));
            double expiringGoldRatio = round >= 8
                ? ft.ExcessGoldRatioR8
                : round == 7
                    ? ft.ExcessGoldRatioR7
                    : round == 6
                        ? ft.ExcessGoldRatioR6
                        : Math.Min(earlyCap, (curGold - effectiveReserve) / 36.0);
            if (facilityScore <= 0)
                expiringGoldRatio *= ft.ExcessGoldZeroVpDiscount;
            double effGoldUnit = Math.Max(0.0, vp.GetEffectiveUnitPrice(AssetValueKind.GoldVoucher, round));
            return excessPortion * effGoldUnit * expiringGoldRatio * ft.ExcessGoldBuildLiquidationScale;
        }

        internal static double GetOperatorDispatchExpectedUses(int round, GamePhase phase, int totalDeckCards = 6)
        {
            bool beforeCover = phase == GamePhase.RoundStart || phase == GamePhase.CharacterCover;
            if (round >= 8) return beforeCover ? 0.70 : 0.05;
            double baseUses = 0.75 + Math.Max(0, 8 - round) * 0.45;
            double deckScale = 6.0 / Math.Max(5.0, totalDeckCards > 0 ? totalDeckCards : 6.0);
            return Math.Max(0.40, baseUses * Math.Min(1.15, Math.Max(0.65, deckScale)));
        }

        private void EvaluateConsumptionExpectation(StrategicContext ctx, BotObservation obs, GameState previewState)
        {
            var view = obs?.View;
            var self = obs?.Self;
            if (view == null || self == null) return;

            int round = Math.Max(1, obs.Round);
            var exp = new ConsumptionExpectation();

            int maxRounds = view.MaxRounds > 0 ? view.MaxRounds : (obs.MaxRounds > 0 ? obs.MaxRounds : 8);
            bool beforeThisRoundCover = obs.Phase == GamePhase.RoundStart || obs.Phase == GamePhase.CharacterCover;
            int remCoverPhases = Math.Max(0, maxRounds - round) + (beforeThisRoundCover ? 1 : 0);

            // 1. 扫描自己手牌/盖牌/弃牌中是否有本局剩余回合真实可打出的高额度金券转化终结技（结构化识别，无卡名特判）
            bool hasHighGoldConvertCard = false;
            int finisherGoldTarget = 0;
            if (view.ItemZones?.Zones != null && view.ItemZones.Items != null)
            {
                var coveredZones = new HashSet<string>(StringComparer.Ordinal);
                var handZones = new HashSet<string>(StringComparer.Ordinal);
                var discardZones = new HashSet<string>(StringComparer.Ordinal);
                foreach (var z in view.ItemZones.Zones)
                {
                    var zn = z?.Zone;
                    if (zn == null || zn.OwnerPlayerId != self.PlayerId) continue;
                    string tpl = zn.TemplateId ?? string.Empty;
                    string loc = zn.LocalZoneId ?? string.Empty;
                    if (tpl == "core.zone.character_covered" || loc == "character_covered")
                        coveredZones.Add(zn.ZoneId);
                    else if (tpl == "core.zone.character_hand" || loc == "hand" || loc == "character_hand")
                        handZones.Add(zn.ZoneId);
                    else if (tpl == "core.zone.character_discard" || loc == "discard" || loc == "character_discard")
                        discardZones.Add(zn.ZoneId);
                }

                int actualHandCount = 0;
                for (int i = 0; i < view.ItemZones.Items.Count; i++)
                {
                    var it = view.ItemZones.Items[i];
                    if (it != null && handZones.Contains(it.ZoneId))
                        actualHandCount++;
                }
                bool handReachable = remCoverPhases >= 1;
                // 盖牌阶段仅当无手牌时才将弃牌区回手：若剩余盖牌轮数 <= 当前手牌数，弃牌堆角色在本局结束前不可能回手打出
                bool discardReachable = remCoverPhases > actualHandCount;

                var checkedDefs = new HashSet<string>(StringComparer.Ordinal);
                string resWindowProfileFp = YC.AI.Config.BotConfigResolver.ComputeProfileFingerprint((ActiveProfile ?? new ValueProfileService()).WithoutDynamicPricing().Profile);
                foreach (var it in view.ItemZones.Items)
                {
                    if (it == null || string.IsNullOrEmpty(it.DefinitionId))
                        continue;
                    bool cardReachable = coveredZones.Contains(it.ZoneId) ||
                                         (handReachable && handZones.Contains(it.ZoneId)) ||
                                         (discardReachable && discardZones.Contains(it.ZoneId));
                    if (!cardReachable || !checkedDefs.Add(it.DefinitionId)) continue;

                    capabilityInspector.InspectCharacterDeckCapabilities(
                        previewState, view, self.PlayerId, round, ActiveProfile, it.DefinitionId,
                        out _, out bool isHighGold, out int gTarget, out _, out _,
                        profileFingerprint: resWindowProfileFp);
                    if (isHighGold)
                    {
                        hasHighGoldConvertCard = true;
                        finisherGoldTarget = Math.Max(finisherGoldTarget, gTarget);
                    }
                }
            }

            // 2. 检测己方企业能力出口与预留资源（尾盘严格校验金券换分等级是否可达及剩余可发动次数）
            var entStates = EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(view, self.PlayerId);
            bool hasGoldToScoreEnt = false;
            int maxEntSingleGoldCost = 0;
            bool hasBasicToScoreEnt = false;
            bool hasPendingBuildMilestone = false;
            double dispatchUnit = EstimateOperatorDispatchForRound(round);
            double overflowVal = ctx.OverflowAction?.MarginalActionValue ?? 10.0;

            foreach (var st in entStates)
            {
                if (string.IsNullOrEmpty(st.DefId)) continue;
                var feat = capabilityInspector.InspectEnterprise(
                    previewState, view, self.PlayerId, round, st.ItemId, st.DefId, st.Level, ActiveProfile, dispatchUnit, overflowVal);
                if (feat.HasGoldToScoreOutlet)
                {
                    int maxReachableLv = round <= 5
                        ? 5
                        : round == 6
                            ? Math.Min(5, st.Level + 2)
                            : round == 7
                                ? Math.Min(5, st.Level + 1)
                                : st.Level;
                    int reqLv = feat.MinGoldOutletLevel > 0 ? feat.MinGoldOutletLevel : 1;
                    if (maxReachableLv >= reqLv)
                    {
                        hasGoldToScoreEnt = true;
                        maxEntSingleGoldCost = Math.Max(maxEntSingleGoldCost, feat.MaxSingleGoldOutletCost > 0 ? feat.MaxSingleGoldOutletCost : 8);
                    }
                }
                if (feat.HasBasicToScoreOutlet) hasBasicToScoreEnt = true;
                if (feat.HasBuildSpecial)
                {
                    hasPendingBuildMilestone = true;
                    exp.ReservedOriginium = Math.Max(exp.ReservedOriginium, feat.ReservedOriginium);
                    exp.ReservedShard = Math.Max(exp.ReservedShard, feat.ReservedShard);
                    exp.ReservedIron = Math.Max(exp.ReservedIron, feat.ReservedIron);
                }
                var entDef = effectRegistry?.EnterpriseDefinitions?.FindEnterprise(st.DefId);
                int maxCheckLv = Math.Min(5, st.Level + 1);
                for (int lv = 3; lv <= maxCheckLv; lv++)
                {
                    var lvDef = entDef?.Levels?.FirstOrDefault(x => x != null && x.Level == lv);
                    if (lvDef != null && string.Equals(lvDef.Kind, "department_reward", StringComparison.OrdinalIgnoreCase))
                        hasPendingBuildMilestone = true;
                }
            }

            double entSaleSum = 0.0;
            int entSaleCnt = 0;
            foreach (var st in entStates)
            {
                if (!string.IsNullOrEmpty(st.DefId))
                {
                    var ovSale = ActiveProfile.Profile?.ResolveEnterpriseOverlay(st.DefId);
                    if (ovSale != null)
                    {
                        entSaleSum += ovSale.SaleAggressionMult;
                        entSaleCnt++;
                    }
                }
            }
            double entSaleAvg = entSaleCnt > 0 ? (entSaleSum / entSaleCnt) : 1.0;
            double seatSaleMult = ActiveProfile.Profile?.ActiveSeatEnterpriseOverlay?.SaleAggressionMult ?? entSaleAvg;
            double effectiveSaleMult = Math.Max(0.35, entSaleCnt > 0 ? 0.5 * (entSaleAvg + seatSaleMult) : seatSaleMult);

            var ftCons = ActiveFormula;
            exp.HasGoldToScoreOutlet = hasHighGoldConvertCard || hasGoldToScoreEnt;
            exp.HasBasicToScoreOutlet = hasBasicToScoreEnt;
            exp.ReachableCardFinisherGoldTarget = hasHighGoldConvertCard ? Math.Max(12, finisherGoldTarget) : 0;
            if (hasHighGoldConvertCard)
            {
                exp.GoldReserveTarget = Math.Max(25, (int)Math.Round(Math.Max(25, finisherGoldTarget) * Math.Max(1.0, effectiveSaleMult * 0.85)));
            }
            else if (hasGoldToScoreEnt)
            {
                int fullEntReserve = Math.Max(20, (int)Math.Round(ftCons.EnterpriseOutletGoldReserveBase * effectiveSaleMult));
                if (round <= 5)
                {
                    exp.GoldReserveTarget = fullEntReserve;
                }
                else
                {
                    int singleCall = Math.Max(6, maxEntSingleGoldCost);
                    int estRemTriggers = round == 6
                        ? 3
                        : round == 7
                            ? 2
                            : (obs.Phase >= GamePhase.ResourceCollection ? 0 : ((!self.UsedCharacterThisRound && (self.HasCoveredCharacterCard || beforeThisRoundCover)) ? 1 : 0));
                    double paramScale = Math.Max(0.60, Math.Min(1.35, (ftCons.EnterpriseOutletGoldReserveBase / 28.0) * effectiveSaleMult));
                    int lateCap = (int)Math.Round(estRemTriggers * singleCall * paramScale);
                    exp.GoldReserveTarget = Math.Min(fullEntReserve, Math.Max(0, lateCap));
                    if (round >= 8 && exp.GoldReserveTarget <= 0)
                        exp.HasGoldToScoreOutlet = false;
                }
            }
            else
            {
                exp.GoldReserveTarget = Math.Max(1, (int)Math.Round(ftCons.DefaultGoldReserveTarget));
            }

            var tracker = ctx.CardTracker;
            if (round <= 7 && tracker != null &&
                (tracker.SupplyFreeMoveFacilityCount > 0 || tracker.SupplyEnterpriseSpecialFacilityCount > 0 || tracker.SupplyExtraBuildFacilityCount > 0) &&
                (hasPendingBuildMilestone || (round >= 2 && round <= 4 && tracker.SupplyFreeMoveFacilityCount > 0)))
            {
                exp.ReservedOriginium = Math.Max(exp.ReservedOriginium, Math.Min(6, tracker.SupplyHighlightOriginiumCost));
                exp.ReservedShard = Math.Max(exp.ReservedShard, Math.Min(4, tracker.SupplyHighlightShardCost));
                exp.ReservedIron = Math.Max(exp.ReservedIron, Math.Min(3, tracker.SupplyHighlightIronCost));
                if (round >= 2 && round <= 4 && hasPendingBuildMilestone)
                {
                    exp.ReservedOriginium = Math.Max(exp.ReservedOriginium, 3);
                }
            }

            if (ctx.TempoVariation != null)
            {
                exp.ReservedOriginium = Math.Max(exp.ReservedOriginium, ctx.TempoVariation.ReservedOriginium);
                exp.ReservedShard = Math.Max(exp.ReservedShard, ctx.TempoVariation.ReservedShard);
                exp.ReservedIron = Math.Max(exp.ReservedIron, ctx.TempoVariation.ReservedIron);
            }
            if (ctx.EntrepreneurPlan?.HasPrestigeEngine == true)
            {
                exp.ReservedGold = Math.Max(exp.ReservedGold, ctx.EntrepreneurPlan.CleanupInvestmentGoldReserve);
                if (ctx.EntrepreneurPlan.CleanupInvestmentBasicReserve > 0)
                    exp.ReservedOriginium = Math.Max(exp.ReservedOriginium, 1);
            }

            int ori = self.Resources?.Originium ?? 0;
            int shard = self.Resources?.OriginiumShard ?? 0;
            int iron = self.Resources?.Iron ?? 0;
            int gold = self.Resources?.GoldVoucher ?? 0;
            int basicBook = ori * 3 + shard * 3 + iron * 4;

            bool hasImprovedEndgameRatio = capabilityInspector.HasActiveEndgameScoringModifier(view, self.PlayerId);
            if (ctx.EntrepreneurPlan?.HasGangResourceEndgameOverride == true && round >= 6)
            {
                hasImprovedEndgameRatio = true;
                exp.GoldReserveTarget = Math.Max(exp.GoldReserveTarget, 25);
            }

            double pressure = 0.0;
            if (round >= 5)
            {
                double earlySlp = Math.Max(0.05, Math.Min(0.95, ftCons.LiquidationEarlyRoundSlope));
                double roundFactor = round >= 8
                    ? 1.00
                    : earlySlp + (round - 5) * ((1.00 - earlySlp) / 3.0);
                if (exp.HasGoldToScoreOutlet && gold < exp.GoldReserveTarget && basicBook >= ftCons.LiquidationOutletBasicThreshold)
                {
                    pressure = Math.Min(1.0, roundFactor + ftCons.LiquidationOutletPressureBoost);
                }
                else if (basicBook >= ftCons.LiquidationNoOutletBasicThreshold && !hasImprovedEndgameRatio)
                {
                    pressure = roundFactor * ftCons.LiquidationNoOutletMult;
                }
                else if (round >= 7 && !hasImprovedEndgameRatio && (ori % 9 >= 3 || shard % 8 >= 3 || iron % 6 >= 2))
                {
                    pressure = Math.Max(pressure, Math.Max(0.0, Math.Min(1.0, ftCons.LiquidationEndgameRemainderPressure)));
                }
            }
            var tuningCons = ActiveTuning;
            exp.ExcessBasicLiquidationPressure = Math.Round(Math.Min(ftCons.LiquidationPressureCap, pressure * tuningCons.LiquidationPressureScale * effectiveSaleMult), 3);
            exp.ScoreConversionBoost = round >= 5
                ? Math.Round((ftCons.ScoreConversionBaseBoost + pressure * ftCons.ScoreConversionPressureSlope + (exp.HasGoldToScoreOutlet && gold >= 25 ? ftCons.ScoreConversionRichOutletBonus : 0.0)) * tuningCons.ScoreConversionScale, 2)
                : 0.0;
            exp.Summary = $"R{round}:goldOut={exp.HasGoldToScoreOutlet},basicOut={exp.HasBasicToScoreOutlet},liq={exp.ExcessBasicLiquidationPressure:F2},convBoost={exp.ScoreConversionBoost:F1}";
            ctx.Consumption = exp;
        }

        private void EvaluateEntrepreneurPlan(StrategicContext ctx, BotObservation obs, GameState previewState)
        {
            var view = obs?.View;
            var self = obs?.Self;
            if (view == null || self == null) return;

            var entPlayer = view.Entrepreneurs?.Players?.FirstOrDefault(p => p.PlayerId == self.PlayerId);
            string entDefId = entPlayer?.DefinitionId ?? ctx.SelectedEntrepreneurId ?? string.Empty;
            if (string.IsNullOrEmpty(entDefId))
            {
                ctx.EntrepreneurPlan = null;
                return;
            }

            int round = Math.Max(1, obs.Round);
            var plan = new EntrepreneurStrategicPlan { EntrepreneurDefId = entDefId };
            var feat = capabilityInspector.InspectEntrepreneur(previewState, view, self.PlayerId, entDefId, ActiveProfile);
            plan.ActiveEntrepreneurActionCount = feat.ActiveEntrepreneurActionCount;

            if (feat.HasTacticalCommandEngine)
            {
                plan.HasTacticalCommandEngine = true;
                plan.CurrentCommandCount = feat.CurrentCarrierTokenCount;
                plan.HasCleanupTacticReplay = feat.HasCleanupTacticReplay;
                plan.HasInfluenceMajorityFinalCheck = feat.HasInfluenceMajorityFinalCheck;
                if (feat.HasInfluenceMajorityFinalCheck && view.Map?.Influences != null)
                {
                    var byPlayer = new Dictionary<int, int>();
                    foreach (var inf in view.Map.Influences)
                    {
                        if (inf == null || inf.PlayerId <= 0) continue;
                        byPlayer.TryGetValue(inf.PlayerId, out int cnt);
                        byPlayer[inf.PlayerId] = cnt + 1;
                    }
                    int ownInf = byPlayer.TryGetValue(self.PlayerId, out int oc) ? oc : 0;
                    int maxOppInf = 0;
                    foreach (var kv in byPlayer)
                    {
                        if (kv.Key != self.PlayerId && kv.Value > maxOppInf) maxOppInf = kv.Value;
                    }
                    plan.OwnBoardInfluenceCount = ownInf;
                    plan.MaxOpponentBoardInfluenceCount = maxOppInf;
                    int gap = ownInf - maxOppInf;
                    plan.NeedInfluenceMajoritySprint = round >= 6 && gap >= -3 && gap <= 2;
                }
            }

            if (feat.HasPrestigeInvestmentEngine)
            {
                plan.HasPrestigeEngine = true;
                plan.HasPrestigeDiscount = feat.HasActiveTokenDiscount;
                plan.CurrentPrestigeCount = feat.CurrentCarrierTokenCount;
                plan.CleanupInvestmentGoldReserve = feat.CleanupInvestmentGoldReserve > 0 ? feat.CleanupInvestmentGoldReserve : 4;
                plan.CleanupInvestmentBasicReserve = feat.CleanupInvestmentBasicReserve;
                plan.PrestigeGainPerInvestment = Math.Max(1, feat.PrestigeGainPerInvestment);
                plan.HasQuickInvestmentAction = feat.HasQuickInvestmentAction;
                plan.HoldPrestigeForDiscount = round <= 4 && !feat.HasActiveTokenDiscount && feat.CurrentCarrierTokenCount < 6;
            }

            if (feat.HasRemovalStorageEngine)
            {
                plan.HasRemovalStorageEngine = true;
                plan.StoredRemovalTokenCount = feat.CurrentCarrierTokenCount;
                int pureCount = self.Resources?.PureOriginium ?? 0;
                if (feat.HasPureOriginiumFinalBonus)
                {
                    plan.PreferPureOriginiumFromStorage = true;
                    plan.PreferDeployFromStorage = self.InfluenceSupply <= 3;
                }
                else if (feat.HasRegionControlFinalBonus)
                {
                    plan.PreferDeployFromStorage = true;
                    plan.PreferPureOriginiumFromStorage = false;
                }
                else
                {
                    plan.PreferPureOriginiumFromStorage = pureCount % 4 >= 2 || self.InfluenceSupply >= 6;
                    plan.PreferDeployFromStorage = !plan.PreferPureOriginiumFromStorage;
                }
            }

            if (feat.HasCustomInfluenceRecycleLoop && !string.IsNullOrEmpty(feat.CustomInfluenceTokenTypeId))
            {
                var customItemIds = new HashSet<string>(StringComparer.Ordinal);
                if (view.ItemZones?.Items != null)
                {
                    foreach (var it in view.ItemZones.Items)
                    {
                        if (it != null &&
                            it.OwnerSubject?.PlayerId == self.PlayerId &&
                            string.Equals(it.TypeId, feat.CustomInfluenceTokenTypeId, StringComparison.Ordinal))
                        {
                            customItemIds.Add(it.ItemId);
                        }
                    }
                }
                int deployedCustom = 0;
                int standardAtCity = 0;
                var gangRegions = new HashSet<string>(StringComparer.Ordinal);
                if (view.Map?.Influences != null)
                {
                    foreach (var inf in view.Map.Influences)
                    {
                        if (inf == null || inf.PlayerId != self.PlayerId) continue;
                        if (customItemIds.Contains(inf.InfluenceId))
                        {
                            deployedCustom++;
                            string regId = !string.IsNullOrEmpty(inf.LocationId)
                                ? (mapQuery?.GetLocation(inf.LocationId)?.RegionId ?? string.Empty)
                                : string.Empty;
                            if (!string.IsNullOrEmpty(regId)) gangRegions.Add(regId);
                        }
                        else if (!string.IsNullOrEmpty(self.CityLocationId) && string.Equals(inf.LocationId, self.CityLocationId, StringComparison.Ordinal))
                        {
                            standardAtCity++;
                        }
                    }
                }
                plan.HasGangRecycleLoop = customItemIds.Count > 0;
                plan.DeployedGangCount = deployedCustom;
                plan.NonGangAtCityCount = standardAtCity;
                plan.GangDistinctRegionCount = gangRegions.Count;
                plan.HasGangHarvestAction = feat.HasGangHarvestAction;
                plan.HasGangResourceEndgameOverride = feat.HasGangResourceEndgameOverride;
                plan.HasGangRegionScoringBonus = feat.HasGangRegionScoringBonus;
            }

            if (feat.HasFacilityStackCarrier)
            {
                plan.HasBlueprintStackPlan = true;
                int freeMoveBuilt = 0;
                if (view.Map?.Facilities != null)
                {
                    foreach (var bf in view.Map.Facilities)
                    {
                        if (bf == null || bf.PlayerId != self.PlayerId || string.IsNullOrEmpty(bf.FacilityCardId)) continue;
                        var fFeat = capabilityInspector.ClassifyFacility(previewState, view, self.PlayerId, round, bf.FacilityCardId, ActiveProfile, out _, profileFingerprint: ActiveProfileFingerprint);
                        if (fFeat.HasFreeCityMove) freeMoveBuilt++;
                    }
                }
                plan.CoreTowerCount = freeMoveBuilt;
                plan.WaitForCoreTowersBeforeBlueprintBuild = round <= 2 && freeMoveBuilt < 2;
                plan.PreferUrbanizationRedBlueInBlueprint = true;
                plan.PreferResourceFacilitiesForStackBase = true;
                plan.PreferTallSingleStack = feat.PreferTallSingleStack;
                plan.PreferWideMultipleStacks = feat.PreferWideMultipleStacks;
            }

            ctx.EntrepreneurPlan = plan;
        }

        private void EvaluateCharacterTimingPlan(StrategicContext ctx, BotObservation obs)
        {
            var view = obs?.View;
            var self = obs?.Self;
            if (view == null || self == null)
            {
                ctx.CharacterTiming = new CharacterTimingPlan();
                return;
            }

            int round = Math.Max(1, obs.Round);
            var ftHold = ActiveFormula;
            double scale = Math.Max(0.0, ActiveProfile?.Profile?.Ar1CharacterHoldThresholdScale ?? 1.0);
            var order = (view.CurrentRoundPlayerOrder != null && view.CurrentRoundPlayerOrder.Count > 0)
                ? view.CurrentRoundPlayerOrder
                : view.LaunchPlayerOrder;
            int selfIdx = order != null ? order.IndexOf(self.PlayerId) : -1;
            int playersAfterSelf = (order != null && selfIdx >= 0) ? Math.Max(0, order.Count - 1 - selfIdx) : 0;

            var plan = new CharacterTimingPlan
            {
                PlayersAfterSelfInRound = playersAfterSelf,
                BaseAr1HoldThreshold = (round >= 7 ? ftHold.Ar1HoldBaseLate : ftHold.Ar1HoldBaseEarly) * scale
            };

            var entStates = EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(view, self.PlayerId);
            if (entStates.Count > 0)
            {
                bool hasAnyUnlockedSpec = false;
                bool oneStepFromHighSpec = false;
                bool oneStepFromAnySpec = false;

                foreach (var st in entStates)
                {
                    var entDef = effectRegistry?.EnterpriseDefinitions?.FindEnterprise(st.DefId);
                    if (entDef?.Levels == null) continue;

                    for (int lv = 1; lv <= st.Level && lv <= 5; lv++)
                    {
                        var lvDef = entDef.Levels.FirstOrDefault(x => x != null && x.Level == lv);
                        if (lvDef != null && string.Equals(lvDef.Kind, "special", StringComparison.OrdinalIgnoreCase))
                            hasAnyUnlockedSpec = true;
                    }

                    int nextLv = st.Level + 1;
                    if (nextLv >= 1 && nextLv <= 5)
                    {
                        var nextDef = entDef.Levels.FirstOrDefault(x => x != null && x.Level == nextLv);
                        if (nextDef != null && string.Equals(nextDef.Kind, "special", StringComparison.OrdinalIgnoreCase))
                        {
                            oneStepFromAnySpec = true;
                            if (nextLv >= 3) oneStepFromHighSpec = true;
                        }
                    }
                }

                plan.HasAnyUnlockedEnterpriseSpecial = hasAnyUnlockedSpec;
                plan.OneStepFromNextEnterpriseSpecial = oneStepFromAnySpec;

                if (!hasAnyUnlockedSpec)
                {
                    plan.EnterpriseSpecialWaitBonus = (ftHold.Ar1HoldNoEntSpecBonus + playersAfterSelf * 1.5) * scale;
                    plan.Reason = "wait_first_enterprise_special";
                }
                else if (oneStepFromHighSpec)
                {
                    double sharedBoost = (ctx.CardTracker?.OpponentEnterpriseActiveCounts?.Values.Any(c => c > 0) == true) ? 2.0 : 0.0;
                    plan.EnterpriseSpecialWaitBonus = (ftHold.Ar1HoldHighEntSpecBonus + playersAfterSelf * 2.0 + sharedBoost) * scale;
                    plan.Reason = "wait_high_enterprise_special_upgrade";
                }
                else if (oneStepFromAnySpec)
                {
                    plan.EnterpriseSpecialWaitBonus = (ftHold.Ar1HoldAnyEntSpecBonus + playersAfterSelf * 1.5) * scale;
                    plan.Reason = "wait_next_enterprise_special_upgrade";
                }
            }

            var cons = ctx.Consumption;
            if (cons != null && cons.GoldReserveTarget > 0 && (self.Resources?.GoldVoucher ?? 0) < cons.GoldReserveTarget)
            {
                plan.ConsumptionWaitBonus = (ftHold.Ar1HoldConsumptionWaitBonus + playersAfterSelf * 0.5) * scale;
                if (string.IsNullOrEmpty(plan.Reason)) plan.Reason = "wait_consumption_gold";
            }

            ctx.CharacterTiming = plan;
        }

        private void EvaluateComboSynergyPlan(StrategicContext ctx, BotObservation obs, GameState previewState)
        {
            var view = obs?.View;
            var self = obs?.Self;
            // 每次协同评估前从当前可见事实纯重建基础角色偏好，并清除派生协同标签，彻底根除跨触发器累加漂移（T04）
            RebuildBaseRolePreferences(ctx, obs, previewState);
            ctx.SynergyTags.RemoveAll(tag => tag == "synergy:remove_own_engine" || tag == "synergy:remove_own_active");
            var plan = new ComboSynergyPlan();
            if (view == null || self == null)
            {
                ctx.ComboSynergy = plan;
                return;
            }

            int round = Math.Max(1, obs.Round);
            double placeRef = valueProfile?.GetEffectReferenceValue("influence.place") ?? 10.0;

            var activeZoneIds = new HashSet<string>(StringComparer.Ordinal);
            var deckZoneIds = new HashSet<string>(StringComparer.Ordinal);
            if (view.ItemZones?.Zones != null)
            {
                foreach (var z in view.ItemZones.Zones)
                {
                    if (z?.Zone == null || z.Zone.OwnerPlayerId != self.PlayerId) continue;
                    string tpl = z.Zone.TemplateId ?? string.Empty;
                    string loc = z.Zone.LocalZoneId ?? string.Empty;
                    if (tpl == "core.zone.character_persistent" || tpl == "core.zone.player_rewards" || tpl == "core.zone.entrepreneur_cards")
                    {
                        activeZoneIds.Add(z.Zone.ZoneId);
                    }
                    else if (IsCharacterDeckZone(tpl, loc))
                    {
                        deckZoneIds.Add(z.Zone.ZoneId);
                    }
                }
            }

            var inactiveEngineIds = new List<string>();
            var selfRemoveCardIds = new List<string>();

            if (view.ItemZones?.Items != null)
            {
                string remWindowProfileFp = YC.AI.Config.BotConfigResolver.ComputeProfileFingerprint((ActiveProfile ?? new ValueProfileService()).WithoutDynamicPricing().Profile);
                foreach (var it in view.ItemZones.Items)
                {
                    if (it == null || string.IsNullOrEmpty(it.DefinitionId)) continue;
                    string defId = it.DefinitionId;
                    bool inActive = activeZoneIds.Contains(it.ZoneId);
                    bool inDeck = deckZoneIds.Contains(it.ZoneId);
                    if (!inActive && !inDeck) continue;

                    capabilityInspector.InspectCharacterDeckCapabilities(
                        previewState, view, self.PlayerId, round, ActiveProfile, defId,
                        out _, out _, out _, out bool isSelfRem, out double remTriggerBonus,
                        profileFingerprint: remWindowProfileFp);

                    if (inActive && remTriggerBonus > 0.0)
                    {
                        plan.HasActiveRemoveOwnEngine = true;
                        plan.RemoveOwnTriggerBonusPerUse += remTriggerBonus;
                    }
                    else if (inDeck)
                    {
                        if (remTriggerBonus > 0.0)
                        {
                            plan.HasInactiveRemoveOwnEngineInDeck = true;
                            if (!inactiveEngineIds.Contains(defId)) inactiveEngineIds.Add(defId);
                        }
                        if (isSelfRem)
                        {
                            plan.SelfRemoveSourceCount++;
                            if (!selfRemoveCardIds.Contains(defId)) selfRemoveCardIds.Add(defId);
                        }
                    }
                }
            }

            if (ctx.EntrepreneurPlan != null && ctx.EntrepreneurPlan.HasGangRecycleLoop && ctx.EntrepreneurPlan.DeployedGangCount > 0)
            {
                plan.HasActiveRemoveOwnEngine = true;
                plan.RemoveOwnTriggerBonusPerUse = Math.Max(plan.RemoveOwnTriggerBonusPerUse, placeRef);
            }
            if (ctx.EntrepreneurPlan != null && ctx.EntrepreneurPlan.HasRemovalStorageEngine)
            {
                plan.HasActiveRemoveOwnEngine = true;
                plan.RemoveOwnTriggerBonusPerUse = Math.Max(plan.RemoveOwnTriggerBonusPerUse, ActiveFormula.EntrepreneurStorageRemoveOwnBonus);
            }

            if (!ctx.EndgameModeActive && plan.HasInactiveRemoveOwnEngineInDeck && plan.SelfRemoveSourceCount >= 1 && round <= 6)
            {
                foreach (string engId in inactiveEngineIds)
                {
                    ctx.SynergyRolePreferences[engId] = ctx.SynergyRolePreferences.TryGetValue(engId, out double prevSyn)
                        ? Math.Max(prevSyn, 6.0)
                        : 6.0;
                }
                if (!ctx.SynergyTags.Contains("synergy:remove_own_engine"))
                    ctx.SynergyTags.Add("synergy:remove_own_engine");
                plan.Summary = "prioritize_activate_remove_engine";
            }
            if (!ctx.EndgameModeActive && plan.HasActiveRemoveOwnEngine && selfRemoveCardIds.Count > 0)
            {
                double bonus = Math.Min(6.0, plan.RemoveOwnTriggerBonusPerUse);
                foreach (string srcId in selfRemoveCardIds)
                {
                    ctx.SynergyRolePreferences[srcId] = ctx.SynergyRolePreferences.TryGetValue(srcId, out double prevSyn)
                        ? Math.Max(prevSyn, bonus)
                        : bonus;
                }
                if (!ctx.SynergyTags.Contains("synergy:remove_own_active"))
                    ctx.SynergyTags.Add("synergy:remove_own_active");
                plan.Summary = $"active_remove_bonus={plan.RemoveOwnTriggerBonusPerUse:F1}";
            }

            // 由 BaseRolePreferences + SynergyRolePreferences 单源合成 RolePreferences，每个来源只计一次
            ctx.RolePreferences.Clear();
            foreach (var kv in ctx.BaseRolePreferences)
                ctx.RolePreferences[kv.Key] = kv.Value;
            foreach (var kv in ctx.SynergyRolePreferences)
            {
                ctx.RolePreferences.TryGetValue(kv.Key, out double b);
                ctx.RolePreferences[kv.Key] = b + kv.Value;
            }

            int basicCharCount = 0;
            if (view.ItemZones?.Items != null)
            {
                foreach (var it in view.ItemZones.Items)
                {
                    if (it != null && deckZoneIds.Contains(it.ZoneId) &&
                        BuiltInItemTypes.IsAssignableTo(it.TypeId, "core.basic_character_card"))
                    {
                        basicCharCount++;
                    }
                }
            }
            double dilution = basicCharCount >= 2 ? 1.00 : (basicCharCount == 1 ? 0.85 : 0.65);
            if (plan.RemoveOwnTriggerBonusPerUse > 0.0)
            {
                plan.RemoveOwnTriggerBonusPerUse *= ActiveTuning.RemoveOwnSynergyScale;
            }
            double timeFactor = GetOperatorDispatchTimeFactor(round, obs.Phase);
            double baseDispatchRef = ActiveProfile.GetEffectValue("operator.dispatch", round);
            plan.OperatorDispatchUsesFactor = timeFactor;
            plan.OperatorDispatchExpectedValue = baseDispatchRef * timeFactor * dilution;

            ctx.ComboSynergy = plan;
        }

        private void EvaluateDynamicBoardEngines(StrategicContext ctx, BotObservation obs, GameState previewState)
        {
            if (obs?.View == null)
            {
                ctx.DynamicBoardEngines = new DynamicBoardEnginePlan();
                return;
            }

            var boardPlan = DynamicMarginalPricingService.ExtractOrGetCachedBoardEnginePlan(
                previewState,
                obs.View,
                obs.SeatPlayerId,
                Math.Max(1, obs.Round),
                effectRegistry,
                obs.PublicDefinitions ?? publicDefinitions,
                specAnalyzer,
                ActiveProfile,
                ctx);

            ctx.DynamicBoardEngines = boardPlan;
            if (ctx.ComboSynergy != null && boardPlan.ActiveRemoveOwnTriggerBonusPerUse > 0.0)
            {
                ctx.ComboSynergy.HasActiveRemoveOwnEngine = true;
                if (boardPlan.ActiveRemoveOwnTriggerBonusPerUse > ctx.ComboSynergy.RemoveOwnTriggerBonusPerUse)
                {
                    ctx.ComboSynergy.RemoveOwnTriggerBonusPerUse = boardPlan.ActiveRemoveOwnTriggerBonusPerUse;
                }
            }
        }

        private void EvaluatePublicCardTracker(StrategicContext ctx, BotObservation obs, GameState previewState)
        {
            var view = obs?.View;
            var self = obs?.Self;
            var tracker = new PublicCardTracker();
            if (view == null || self == null)
            {
                ctx.CardTracker = tracker;
                return;
            }

            int round = Math.Max(1, obs.Round);
            var enabledExpansions = view.RuleConfiguration?.EnabledExpansionIds;
            if (enabledExpansions != null &&
                enabledExpansions.Any(e => string.Equals(e, "infected", StringComparison.OrdinalIgnoreCase)))
            {
                tracker.HasWildcardRetirableFacilityInGame = true;
            }

            if (view.ItemZones?.Zones != null && view.ItemZones.Items != null)
            {
                var supplyZoneIds = new HashSet<string>(
                    view.ItemZones.Zones
                        .Where(z => z?.Zone != null &&
                                    (z.Zone.TemplateId == "core.zone.facility_supply" ||
                                     (z.Zone.LocalZoneId ?? string.Empty).StartsWith("facility_supply", StringComparison.Ordinal)))
                        .Select(z => z.Zone.ZoneId),
                    StringComparer.Ordinal);

                foreach (var it in view.ItemZones.Items)
                {
                    if (it == null || string.IsNullOrEmpty(it.DefinitionId)) continue;
                    if (supplyZoneIds.Contains(it.ZoneId))
                    {
                        var feat = capabilityInspector.ClassifyFacility(previewState, view, self.PlayerId, round, it.DefinitionId, ActiveProfile, out var fDef, profileFingerprint: ActiveProfileFingerprint);
                        if (feat.HasEnterpriseSpecialTrigger) tracker.SupplyEnterpriseSpecialFacilityCount++;
                        if (feat.HasFreeCityMove) tracker.SupplyFreeMoveFacilityCount++;
                        if (feat.HasExtraBuild) tracker.SupplyExtraBuildFacilityCount++;
                        if (feat.IsWildcardRetirable)
                        {
                            tracker.SupplyWildcardRetirableCount++;
                            tracker.HasWildcardRetirableFacilityInGame = true;
                        }
                        if ((feat.HasEnterpriseSpecialTrigger || feat.HasFreeCityMove || feat.HasExtraBuild || feat.IsWildcardRetirable) &&
                            fDef?.ResourceCost != null)
                        {
                            tracker.SupplyHighlightOriginiumCost = Math.Max(tracker.SupplyHighlightOriginiumCost, fDef.ResourceCost.Originium);
                            tracker.SupplyHighlightShardCost = Math.Max(tracker.SupplyHighlightShardCost, fDef.ResourceCost.OriginiumShard);
                            tracker.SupplyHighlightIronCost = Math.Max(tracker.SupplyHighlightIronCost, fDef.ResourceCost.Iron);
                        }
                    }
                }

                var ownHandZones = new HashSet<string>(StringComparer.Ordinal);
                var ownDiscardZones = new HashSet<string>(StringComparer.Ordinal);
                var ownCoveredZones = new HashSet<string>(StringComparer.Ordinal);
                var ownPersistZones = new HashSet<string>(StringComparer.Ordinal);
                foreach (var z in view.ItemZones.Zones)
                {
                    if (z?.Zone == null || z.Zone.OwnerPlayerId != self.PlayerId) continue;
                    string loc = z.Zone.LocalZoneId ?? string.Empty;
                    string tpl = z.Zone.TemplateId ?? string.Empty;
                    if (tpl == "core.zone.character_hand" || loc == "hand" || loc == "character_hand") ownHandZones.Add(z.Zone.ZoneId);
                    else if (tpl == "core.zone.character_discard" || loc == "discard" || loc == "character_discard") ownDiscardZones.Add(z.Zone.ZoneId);
                    else if (tpl == "core.zone.character_covered" || loc == "character_covered") ownCoveredZones.Add(z.Zone.ZoneId);
                    else if (tpl == "core.zone.character_persistent" || loc == "persistent") ownPersistZones.Add(z.Zone.ZoneId);
                }
                foreach (var it in view.ItemZones.Items)
                {
                    if (it == null) continue;
                    if (ownHandZones.Contains(it.ZoneId)) tracker.OwnHandCount++;
                    else if (ownDiscardZones.Contains(it.ZoneId)) tracker.OwnDiscardCount++;
                    else if (ownCoveredZones.Contains(it.ZoneId)) tracker.OwnCoveredCount++;
                    else if (ownPersistZones.Contains(it.ZoneId)) tracker.OwnPersistentCount++;
                }
                tracker.OwnTotalCharacterCount = tracker.OwnHandCount + tracker.OwnDiscardCount + tracker.OwnCoveredCount + tracker.OwnPersistentCount;
            }

            if (view.Map?.Facilities != null)
            {
                var ownOccupiedSlots = new HashSet<int>();
                foreach (var f in view.Map.Facilities)
                {
                    if (f == null || string.IsNullOrEmpty(f.FacilityCardId)) continue;
                    var feat = capabilityInspector.ClassifyFacility(previewState, view, self.PlayerId, round, f.FacilityCardId, ActiveProfile, out _, profileFingerprint: ActiveProfileFingerprint);
                    if (feat.HasEnterpriseSpecialTrigger) tracker.BuiltEnterpriseSpecialFacilityCount++;
                    if (feat.HasFreeCityMove) tracker.BuiltFreeMoveFacilityCount++;
                    if (f.PlayerId == self.PlayerId)
                    {
                        if (f.CityBoardSlotIndex >= 0) ownOccupiedSlots.Add(f.CityBoardSlotIndex);
                        if (feat.IsWildcardRetirable)
                        {
                            tracker.OwnBuiltWildcardRetirableCount++;
                            tracker.HasWildcardRetirableFacilityInGame = true;
                        }
                    }
                }
                tracker.OwnOccupiedBoardSlots = ownOccupiedSlots.Count;
            }

            if (mapQuery?.Map?.Locations != null)
            {
                foreach (var loc in mapQuery.Map.Locations)
                {
                    if (loc == null) continue;
                    bool revealed = view.Map?.ResourceTokens?.Any(t => t != null && string.Equals(t.LocationId, loc.LocationId, StringComparison.Ordinal)) == true;
                    if (revealed)
                    {
                        tracker.RevealedEventCount++;
                    }
                    else
                    {
                        if (loc.IsRedZone || loc.EventColor == EventColor.Red) tracker.UnrevealedRedLocations++;
                        else if (loc.EventColor == EventColor.Yellow) tracker.UnrevealedYellowLocations++;
                        else tracker.UnrevealedGreenLocations++;
                    }
                }
            }

            if (view.Players != null)
            {
                foreach (var pl in view.Players)
                {
                    if (pl == null || pl.PlayerId == self.PlayerId) continue;
                    var oppEnts = EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(view, pl.PlayerId);
                    foreach (var oe in oppEnts)
                    {
                        if (string.IsNullOrEmpty(oe.DefId) || oe.Level <= 0) continue;
                        tracker.OpponentEnterpriseActiveCounts.TryGetValue(oe.DefId, out int cnt);
                        tracker.OpponentEnterpriseActiveCounts[oe.DefId] = cnt + 1;
                    }
                }
            }
            if (view.Map?.Influences != null)
            {
                tracker.TotalSharedSecurityMarkersOnBoard = view.Map.Influences.Count(inf => inf != null && inf.PlayerId <= 0);
            }

            ctx.CardTracker = tracker;
        }

        private void EvaluateOverflowActionPlan(StrategicContext ctx, BotObservation obs, GameState previewState)
        {
            var view = obs?.View;
            var self = obs?.Self;
            if (view == null || self == null)
            {
                ctx.OverflowAction = new OverflowActionPlan();
                return;
            }

            int round = Math.Max(1, obs.Round);
            var ftOvf = ActiveFormula;
            double bestVal = ftOvf.OverflowActionFloor;
            string bestPurpose = "floor";

            bool hasFreeMapSlot = false;
            if (mapQuery?.Map?.Locations != null)
            {
                foreach (var loc in mapQuery.Map.Locations)
                {
                    if (loc == null || loc.InfluenceSlotCount <= 0) continue;
                    int occupied = view.Map?.Influences?.Count(inf => inf != null && string.Equals(inf.LocationId, loc.LocationId, StringComparison.Ordinal)) ?? 0;
                    if (occupied < loc.InfluenceSlotCount)
                    {
                        hasFreeMapSlot = true;
                        break;
                    }
                }
            }
            if (self.InfluenceSupply > 0 && hasFreeMapSlot)
            {
                double deployVal = ActiveProfile.GetEffectValue("influence.place", round) * (round >= 7 ? 0.72 : 0.88);
                if (deployVal > bestVal)
                {
                    bestVal = deployVal;
                    bestPurpose = "deploy_influence";
                }
            }

            int ownOnBoard = view.Map?.Influences?.Count(inf =>
                inf != null && inf.PlayerId == self.PlayerId && inf.OwnerSubject?.SubjectType != "company") ?? 0;
            if (ownOnBoard > 0)
            {
                double dispatchVal = ActiveProfile.GetEffectValue("influence.move", round);
                if (dispatchVal > bestVal)
                {
                    bestVal = dispatchVal;
                    bestPurpose = "dispatch_influence";
                }
            }

            var tracker = ctx.CardTracker;
            int unrevealedTotal = tracker != null
                ? tracker.UnrevealedRedLocations + tracker.UnrevealedYellowLocations + tracker.UnrevealedGreenLocations
                : 0;
            if (self.InfluenceSupply > 0 && unrevealedTotal > 0)
            {
                double exploreVal = round <= 6 ? 10.0 : 7.0;
                if (exploreVal > bestVal)
                {
                    bestVal = exploreVal;
                    bestPurpose = "explore";
                }
            }

            // 以当前基础边际行动值为基准，同步派生统一的边际亏动价值，再检查己方已激活的可重复特殊行动（排除 1 换 1 主行动外壳）
            double lostActionMult = Math.Max(0.85, Math.Min(1.50, ftOvf.LostActionValueMultiplier));
            double baseMarginal = Math.Min(ftOvf.OverflowMarginalValueCap, Math.Max(0.0, bestVal));
            ctx.OverflowAction = new OverflowActionPlan
            {
                MarginalActionValue = baseMarginal,
                LostActionValue = Math.Min(ftOvf.LostActionValueCap, baseMarginal * lostActionMult),
                BestOverflowPurpose = bestPurpose
            };

            if (obs.AbilityActions != null && obs.AbilityActions.Count > 0)
            {
                var entStates = EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(view, self.PlayerId);
                foreach (var ability in obs.AbilityActions)
                {
                    if (ability == null || !string.Equals(ability.EntryKind, "special", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string defId = ability.SourceRef?.DefinitionId ?? string.Empty;
                    string abilityId = ability.SourceRef?.AbilityId ?? string.Empty;
                    string actionId = ability.ActionId ?? string.Empty;
                    bool isCityStyle = defId.IndexOf("city_style", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool isUpgrade = !isCityStyle &&
                                     (actionId.IndexOf("upgrade", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                      abilityId.IndexOf("upgrade", StringComparison.OrdinalIgnoreCase) >= 0);
                    bool isEntSpecial = !isCityStyle &&
                                        (abilityId.IndexOf(".special", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                         actionId.IndexOf("enterprise.special", StringComparison.OrdinalIgnoreCase) >= 0) &&
                                        defId.IndexOf("enterprise", StringComparison.OrdinalIgnoreCase) >= 0;

                    double spVal = 0.0;
                    bool hasOfficeSynergy = (ctx.CardTracker?.SupplyEnterpriseSpecialFacilityCount ?? 0) > 0;
                    double curOverflow = Math.Max(0.0, bestVal);
                    if (isUpgrade)
                    {
                        double baseUpg = ActiveProfile.EvaluateDelta(new AssetDelta { EnterpriseUpgradeCount = 1 }, round, false).TotalValue;
                        double prog = entFacValuation.EvaluateBestEnterpriseUpgradeProgressionDelta(
                            previewState, view, self.PlayerId, entStates, ActiveProfile, 1, curOverflow, hasOfficeSynergy,
                            estimatedRemainingUpgrades: ctx.EnterpriseFocus?.EstimatedRemainingUpgrades ?? -1.0,
                            isExtraAcquisition: false);
                        spVal = (baseUpg + prog) * 0.85;
                    }
                    else if (isEntSpecial)
                    {
                        double entSpec = entFacValuation.EvaluateBestAffordableEnterpriseSpecialValue(
                            previewState, view, self.PlayerId, entStates, ActiveProfile, ctx, out bool hasSpec, topCount: 1);
                        if (hasSpec) spVal = entSpec * 0.85;
                    }
                    else if (effectRegistry != null && previewState != null && ability.SourceRef != null && !string.IsNullOrEmpty(actionId) &&
                             effectRegistry.TryPreviewAbilityActionSpecs(previewState, ability.SourceRef, actionId, null, out var costSpecs, out var bodySpecs, out var afterSpecs))
                    {
                        var combined = new CandidateEffectSummary();
                        if (costSpecs != null && costSpecs.Count > 0)
                            EffectSpecValuationAnalyzer.MergeSummary(combined, specAnalyzer.AnalyzeSpecs(costSpecs, view, self.PlayerId, round, ActiveProfile, defaultAsCost: true, effectRegistry: effectRegistry, previewState: previewState, overflowActionValue: curOverflow));
                        if (bodySpecs != null && bodySpecs.Count > 0)
                            EffectSpecValuationAnalyzer.MergeSummary(combined, specAnalyzer.AnalyzeSpecs(bodySpecs, view, self.PlayerId, round, ActiveProfile, effectRegistry: effectRegistry, previewState: previewState, overflowActionValue: curOverflow, outerConsumesMainAction: true));
                        if (afterSpecs != null && afterSpecs.Count > 0)
                            EffectSpecValuationAnalyzer.MergeSummary(combined, specAnalyzer.AnalyzeSpecs(afterSpecs, view, self.PlayerId, round, ActiveProfile, effectRegistry: effectRegistry, previewState: previewState, overflowActionValue: curOverflow));

                        // 跳过“1 换 1 包装主行动”（自身并没有补出额外溢出行动）
                        if (combined.IncludesWholeActionBudget && combined.SelfDelta.MainActionCount <= 1 && combined.ExtraActionCount == 0)
                            continue;
                        if (combined.CoverageLevel == ValuationCoverageLevel.Uncovered ||
                            !EffectSpecValuationAnalyzer.CanAffordDelta(self.Resources, combined.SelfDelta))
                            continue;

                        double net = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(combined, ActiveProfile, view, self.PlayerId, round, bestVal);
                        if (combined.SelfDelta.EnterpriseUpgradeCount > 0)
                        {
                            net += entFacValuation.EvaluateBestEnterpriseUpgradeProgressionDelta(
                                previewState, view, self.PlayerId, entStates, ActiveProfile, combined.SelfDelta.EnterpriseUpgradeCount,
                                curOverflow, hasOfficeSynergy,
                                estimatedRemainingUpgrades: ctx.EnterpriseFocus?.EstimatedRemainingUpgrades ?? -1.0,
                                isExtraAcquisition: false);
                        }
                        if (combined.SelfDelta.EnterpriseSpecialCount > 0)
                        {
                            double staticSpec = combined.SelfDelta.EnterpriseSpecialCount * ActiveProfile.GetEffectValue("enterprise.special", round);
                            double realSpec = entFacValuation.EvaluateBestAffordableEnterpriseSpecialValue(
                                previewState, view, self.PlayerId, entStates, ActiveProfile, ctx, out bool hasS,
                                topCount: combined.SelfDelta.EnterpriseSpecialCount,
                                bonusLevelsBeforeSpecial: combined.SelfDelta.EnterpriseUpgradeCount);
                            if (hasS) net = net - staticSpec + realSpec;
                        }
                        spVal = net * 0.85;
                    }

                    if (spVal > bestVal)
                    {
                        bestVal = spVal;
                        bestPurpose = string.IsNullOrEmpty(actionId) ? defId : actionId;
                    }
                }

                double finalMarginal = Math.Min(ftOvf.OverflowMarginalValueCap, Math.Max(0.0, bestVal));
                ctx.OverflowAction.MarginalActionValue = finalMarginal;
                ctx.OverflowAction.LostActionValue = Math.Min(ftOvf.LostActionValueCap, finalMarginal * lostActionMult);
                ctx.OverflowAction.BestOverflowPurpose = bestPurpose;
            }
        }

        private static bool IsCharacterDeckZone(string templateId, string localZoneId)
        {
            return templateId == "core.zone.character_hand" ||
                   templateId == "core.zone.character_discard" ||
                   templateId == "core.zone.character_covered" ||
                   localZoneId == "hand" ||
                   localZoneId == "discard" ||
                   localZoneId == "character_hand" ||
                   localZoneId == "character_discard" ||
                   localZoneId == "character_covered";
        }
    }
}
