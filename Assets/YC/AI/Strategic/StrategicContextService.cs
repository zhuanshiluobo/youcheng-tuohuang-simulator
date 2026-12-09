using System;
using System.Collections.Generic;
using System.Linq;
using YC.AI.Adapters;
using YC.AI.Contracts;
using YC.AI.Valuation;
using YC.Domain.CityStyles;
using YC.Domain.Effects;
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

        private ValueProfileService ActiveProfile => activeProfile ?? valueProfile;
        private StrategicTuningParams ActiveTuning => ActiveProfile.Profile?.StrategicTuning ?? DefaultTuning;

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
                return null;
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
            if (ctx.EnterpriseFocus != null && !string.IsNullOrEmpty(ctx.EnterpriseFocus.PrimaryEnterpriseDefId))
            {
                var entStates = EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(view, obs.SeatPlayerId);
                var primary = entStates.FirstOrDefault(e => string.Equals(e.DefId, ctx.EnterpriseFocus.PrimaryEnterpriseDefId, StringComparison.Ordinal));
                if (!string.IsNullOrEmpty(primary.DefId) && primary.Level >= 5 && entStates.Any(e => e.Level < 5))
                    return StrategicTriggerNode.T5_ConditionInvalidated;
            }

            if (ctx.RouteStance == StrategicRouteStance.Undecided && !string.IsNullOrEmpty(obs.Self?.CityLocationId))
                return StrategicTriggerNode.T2b_AfterEntrance;

            if (ctx.Dirty || round > ctx.LastUpdatedRound)
                return round >= 7 ? StrategicTriggerNode.T6_EndgameTransition : StrategicTriggerNode.T3_RoundPrepare;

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
            activeProfile = activeProfileOverride ?? valueProfile;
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
                        EvaluateEnterpriseFocus(ctx, obs, previewState);
                        EvaluateConsumptionExpectation(ctx, obs, previewState);
                        EvaluateComboSynergyPlan(ctx, obs, previewState);
                        EvaluateOverflowActionPlan(ctx, obs, previewState);
                        EvaluateCharacterTimingPlan(ctx, obs);
                        break;
                    case StrategicTriggerNode.T2_BeforeEntrance:
                    case StrategicTriggerNode.T2b_AfterEntrance:
                        EvaluatePublicCardTracker(ctx, obs, previewState);
                        EvaluateStyleDirections(ctx, obs);
                        EvaluateRouteStance(ctx, obs);
                        EvaluateEntrepreneurPlan(ctx, obs, previewState);
                        EvaluateEnterpriseFocus(ctx, obs, previewState);
                        EvaluateConsumptionExpectation(ctx, obs, previewState);
                        EvaluateComboSynergyPlan(ctx, obs, previewState);
                        EvaluateOverflowActionPlan(ctx, obs, previewState);
                        EvaluateCharacterTimingPlan(ctx, obs);
                        break;
                    case StrategicTriggerNode.T3_RoundPrepare:
                    case StrategicTriggerNode.T3b_BeforeCover:
                    case StrategicTriggerNode.T4_OperatorDispatchReveal:
                    case StrategicTriggerNode.T4b_CharacterSetChanged:
                        EvaluatePublicCardTracker(ctx, obs, previewState);
                        EvaluateRoundAndRolePreferences(ctx, obs, previewState);
                        EvaluateRouteStance(ctx, obs);
                        EvaluateEntrepreneurPlan(ctx, obs, previewState);
                        EvaluateEnterpriseFocus(ctx, obs, previewState);
                        EvaluateConsumptionExpectation(ctx, obs, previewState);
                        EvaluateComboSynergyPlan(ctx, obs, previewState);
                        EvaluateOverflowActionPlan(ctx, obs, previewState);
                        EvaluateCharacterTimingPlan(ctx, obs);
                        break;
                    case StrategicTriggerNode.T5_ConditionInvalidated:
                        EvaluatePublicCardTracker(ctx, obs, previewState);
                        HandleT5StyleInvalidation(ctx, obs);
                        EvaluateRouteStance(ctx, obs);
                        EvaluateEntrepreneurPlan(ctx, obs, previewState);
                        EvaluateEnterpriseFocus(ctx, obs, previewState);
                        EvaluateConsumptionExpectation(ctx, obs, previewState);
                        EvaluateComboSynergyPlan(ctx, obs, previewState);
                        EvaluateOverflowActionPlan(ctx, obs, previewState);
                        EvaluateCharacterTimingPlan(ctx, obs);
                        break;
                    case StrategicTriggerNode.T6_EndgameTransition:
                        EvaluatePublicCardTracker(ctx, obs, previewState);
                        ActivateT6EndgameTransition(ctx, obs);
                        EvaluateEntrepreneurPlan(ctx, obs, previewState);
                        EvaluateEnterpriseFocus(ctx, obs, previewState);
                        EvaluateConsumptionExpectation(ctx, obs, previewState);
                        EvaluateComboSynergyPlan(ctx, obs, previewState);
                        EvaluateOverflowActionPlan(ctx, obs, previewState);
                        EvaluateCharacterTimingPlan(ctx, obs);
                        break;
                }
            }
            finally
            {
                activeProfile = prevActive;
            }

            ctx.LastTriggerNode = trigger;
            ctx.LastUpdatedRound = obs.Round;
            ctx.LastUpdatedRevision = obs.StateRevision;
            ctx.Dirty = false;
            return ctx;
        }

        private void EvaluateT0EntrepreneurCombos(StrategicContext ctx, BotObservation obs, GameState previewState)
        {
            var view = obs.View;
            var entReq = obs.OpenRequests.FirstOrDefault(r => r.Kind == EntrepreneurFlow.ChooseInteraction);
            if (entReq == null) return;

            var ownEnterpriseDefs = view.Entrepreneurs?.OwnEnterpriseCandidates?
                .Select(c => c.DefinitionId)
                .Where(d => !string.IsNullOrEmpty(d))
                .Distinct(StringComparer.Ordinal)
                .ToList() ?? new List<string>();
            if (ownEnterpriseDefs.Count == 0) ownEnterpriseDefs.Add("enterprise.none");

            var entrepreneurDefs = entReq.CandidateIds
                .Select(id => BotCandidateAdapter.ResolveCandidateDefinitionId(view, entReq, id))
                .Select((def, idx) => string.IsNullOrEmpty(def) ? entReq.CandidateIds[idx] : def)
                .ToList();

            var opponentCount = Math.Max(1, (view.Players?.Count ?? 4) - 1);
            var scenarios = new List<int> { 0, 1, 2, 3, 4, 5 };

            int seatOrderIdx = view.LaunchPlayerOrder?.IndexOf(obs.SeatPlayerId) ?? 0;
            if (seatOrderIdx < 0) seatOrderIdx = 0;

            double dispatchUnit = EstimateOperatorDispatchForRound(1);
            var empFeatMap = new Dictionary<string, EnterpriseCapabilityFeatures>(StringComparer.Ordinal);
            foreach (string empDef in ownEnterpriseDefs)
            {
                if (empDef == "enterprise.none") continue;
                empFeatMap[empDef] = capabilityInspector.InspectEnterprise(
                    previewState, view, obs.SeatPlayerId, 1, string.Empty, empDef, 0, ActiveProfile, dispatchUnit);
            }

            ctx.EnterpriseComboScores.Clear();
            foreach (string entDef in entrepreneurDefs)
            {
                var gapsEnt = new List<string>();
                double entBase = capabilityInspector.ScoreEntrepreneurT0Baseline(
                    previewState, view, obs.SeatPlayerId, entDef, seatOrderIdx, ActiveProfile, gapsEnt);
                var entFeat = capabilityInspector.InspectEntrepreneur(previewState, view, obs.SeatPlayerId, entDef, ActiveProfile);

                foreach (string empDef in ownEnterpriseDefs)
                {
                    var scenarioScores = new List<double>(scenarios.Count);
                    var gaps = new List<string>(gapsEnt);

                    double empBase;
                    double syn = 0.0;
                    if (string.IsNullOrEmpty(empDef) || empDef == "enterprise.none")
                    {
                        gaps.Add("missing_enterprise_id");
                        empBase = 0.0;
                    }
                    else if (empFeatMap.TryGetValue(empDef, out var empFeat))
                    {
                        empBase = empFeat.RemainingTrackScore > 0.0 ? empFeat.RemainingTrackScore * 0.55 : 25.0;
                        syn = capabilityInspector.ScoreEntrepreneurEnterpriseComboSynergy(entFeat, empFeat);
                    }
                    else
                    {
                        empBase = 25.0;
                    }

                    foreach (int sc in scenarios)
                    {
                        double competitionNoise = ((sc % 3) - 1) * 3.5 - opponentCount * 0.5;
                        scenarioScores.Add(entBase + empBase + syn + competitionNoise);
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
                ctx.PreferredEnterpriseIds = ctx.EnterpriseComboScores
                    .Where(c => c.EntrepreneurDefinitionId == best.EntrepreneurDefinitionId)
                    .OrderByDescending(c => c.ExpectedScore)
                    .Select(c => c.EnterpriseDefinitionId)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
            }
        }

        private void EvaluateT1EnterpriseSelection(StrategicContext ctx, BotObservation obs, GameState previewState)
        {
            var view = obs.View;
            var ownEnterpriseDefs = view.Entrepreneurs?.OwnEnterpriseCandidates?
                .Select(c => c.DefinitionId)
                .Where(d => !string.IsNullOrEmpty(d))
                .Distinct(StringComparer.Ordinal)
                .ToList() ?? new List<string>();

            if (ownEnterpriseDefs.Count == 0) return;

            string currentEnt = view.Entrepreneurs?.Players?.FirstOrDefault(p => p.PlayerId == obs.SeatPlayerId)?.DefinitionId ?? ctx.SelectedEntrepreneurId;
            var entFeat = capabilityInspector.InspectEntrepreneur(previewState, view, obs.SeatPlayerId, currentEnt, ActiveProfile);
            double dispatchUnit = EstimateOperatorDispatchForRound(1);

            ctx.PreferredEnterpriseIds = ownEnterpriseDefs
                .OrderByDescending(e =>
                {
                    var empFeat = capabilityInspector.InspectEnterprise(
                        previewState, view, obs.SeatPlayerId, 1, string.Empty, e, 0, ActiveProfile, dispatchUnit);
                    double baseScore = empFeat.RemainingTrackScore > 0.0 ? empFeat.RemainingTrackScore * 0.55 : 25.0;
                    double syn = capabilityInspector.ScoreEntrepreneurEnterpriseComboSynergy(entFeat, empFeat);
                    return baseScore + syn;
                })
                .ToList();
        }

        private void EvaluateStyleDirections(StrategicContext ctx, BotObservation obs)
        {
            var view = obs.View;
            var styles = CollectPublicStyleIds(view);
            if (styles.Count == 0)
            {
                ctx.PrimaryStyleDirection = null;
                ctx.BackupStyleDirection = null;
                return;
            }

            bool wildcardReshape = ctx.CardTracker?.HasWildcardRetirableFacilityInGame == true;
            var ranked = new List<(string Id, double Score, int Missing)>();
            var effectiveDefs = obs.PublicDefinitions ?? publicDefinitions;
            foreach (string id in styles)
            {
                if (!YC.AI.Tactical.OneStepCityStyleEvaluator.TryResolveCityStyleDefinition(view, id, out var def, effectiveDefs) || def == null) continue;
                int reqCount = def.DeclarationRequirement?.RequiredPatternCells?.Count ?? 0;
                if (reqCount <= 0) reqCount = Math.Max(1, def.DeclarationRequirement?.RequiredFacilityCount ?? 3);

                var tuning = ActiveTuning;
                double cellPenalty = wildcardReshape ? tuning.WildcardStyleCellPenalty : tuning.StyleCellPenalty;
                double highStyleBonus = (wildcardReshape && def.Score >= 4) ? tuning.WildcardHighStyleBonus : 0.0;
                double score = def.Score * ActiveProfile.GetBaseUnitPrice(AssetValueKind.Score) - reqCount * cellPenalty + highStyleBonus;
                ranked.Add((id, score, reqCount));
            }

            ranked.Sort((a, b) => b.Score.CompareTo(a.Score));
            if (ranked.Count > 0)
            {
                ctx.PrimaryStyleDirection = new StyleDirectionPlan
                {
                    CityStyleId = ranked[0].Id,
                    MissingFacilityCount = ranked[0].Missing,
                    EnableWildcardPanelReshaping = wildcardReshape,
                    SwitchCondition = "target_style_unavailable"
                };
            }
            if (ranked.Count > 1)
            {
                ctx.BackupStyleDirection = new StyleDirectionPlan
                {
                    CityStyleId = ranked[1].Id,
                    MissingFacilityCount = ranked[1].Missing,
                    EnableWildcardPanelReshaping = wildcardReshape,
                    SwitchCondition = "primary_style_invalidated"
                };
            }
        }

        private void HandleT5StyleInvalidation(StrategicContext ctx, BotObservation obs)
        {
            ctx.InvalidationConditions.Add($"R{obs.Round}:primary_style_invalidated:{ctx.PrimaryStyleDirection?.CityStyleId}");
            if (ctx.BackupStyleDirection != null && IsStyleInPublicSupply(obs.View, ctx.BackupStyleDirection.CityStyleId))
            {
                ctx.PrimaryStyleDirection = ctx.BackupStyleDirection;
                ctx.BackupStyleDirection = null;
            }
            EvaluateStyleDirections(ctx, obs);
        }

        private void EvaluateRoundAndRolePreferences(StrategicContext ctx, BotObservation obs, GameState previewState)
        {
            if (ctx.EndgameModeActive) return;

            int round = Math.Max(1, obs.Round);
            ctx.RolePreferences.Clear();
            ctx.ValueAdjustments.RemoveAll(a => round > a.ValidUntilRound);

            var view = obs.View;
            var self = obs.Self;
            if (view?.ItemZones?.Zones != null && view.ItemZones.Items != null && self != null)
            {
                var ownDeckZones = new HashSet<string>(
                    view.ItemZones.Zones
                        .Where(z => z?.Zone != null &&
                                    z.Zone.OwnerPlayerId == self.PlayerId &&
                                    (z.Zone.LocalZoneId == "character_hand" ||
                                     z.Zone.LocalZoneId == "character_covered" ||
                                     z.Zone.LocalZoneId == "character_discard"))
                        .Select(z => z.Zone.ZoneId),
                    StringComparer.Ordinal);

                var inspectedDefs = new HashSet<string>(StringComparer.Ordinal);
                foreach (var it in view.ItemZones.Items)
                {
                    if (it == null || !ownDeckZones.Contains(it.ZoneId) || string.IsNullOrEmpty(it.DefinitionId))
                        continue;
                    if (!inspectedDefs.Add(it.DefinitionId)) continue;

                    capabilityInspector.InspectCharacterDeckCapabilities(
                        previewState, view, self.PlayerId, round, ActiveProfile, it.DefinitionId,
                        out bool isEarlyEco, out bool isHighGoldFinisher, out _, out _, out _);

                    if (round <= 3 && isEarlyEco)
                    {
                        ctx.RolePreferences[it.DefinitionId] = 4.5;
                    }
                    else if (round >= 5 && isHighGoldFinisher)
                    {
                        ctx.RolePreferences[it.DefinitionId] = 6.5;
                    }
                }
            }

            if (ctx.PrimaryStyleDirection == null || !IsStyleInPublicSupply(obs.View, ctx.PrimaryStyleDirection.CityStyleId))
            {
                EvaluateStyleDirections(ctx, obs);
            }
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
                        .Where(z => z?.Zone != null && (z.Zone.TemplateId == "core.zone.city_style_supply" || z.Zone.LocalZoneId.Contains("city_style_supply")))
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

        private void EvaluateRouteStance(StrategicContext ctx, BotObservation obs)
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

            redScore += Math.Min(11.0, unrevealedRedCount * 2.0);
            redScore -= rivalCitiesInRed * 3.0 + Math.Min(6.0, rivalInfInRed * 0.75);
            if (selfInRed) redScore += 6.0;
            if (rivalCitiesInRed >= 2) campScore += 4.5;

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
            if (shards >= 4) redScore += 4.5;
            else if (shards >= 2) redScore += 2.5;
            else if (round <= 2) campScore += 2.5;

            int builtCount = view.Map?.Facilities?.Count(f => f != null && f.PlayerId == self.PlayerId) ?? 0;
            int emptySlots = Math.Max(0, 9 - builtCount);
            if (emptySlots >= 4 && (gold >= 10 || basicRes >= 4)) campScore += 4.0;
            if (builtCount >= 6) redScore += 3.0;

            int styleMissing = EstimateStyleMissingCount(view, self, ctx.PrimaryStyleDirection?.CityStyleId, obs.PublicDefinitions ?? publicDefinitions);
            if (styleMissing > 0 && styleMissing <= 2) campScore += 6.5;
            else if (styleMissing == 3) campScore += 3.0;

            if (round >= 3 && round <= 5 && unrevealedRedCount > 0) redScore += 2.2;
            if (round <= 2) campScore += 1.5;
            redScore += ActiveTuning.RouteStanceRedZoneBias;

            double diff = redScore - campScore;
            StrategicRouteStance nextStance;
            if (ctx.RouteStance == StrategicRouteStance.Undecided)
            {
                nextStance = diff >= 0.0 ? StrategicRouteStance.RedZone : StrategicRouteStance.Camp;
            }
            else if (ctx.RouteStance == StrategicRouteStance.RedZone)
            {
                nextStance = diff < -2.5 ? StrategicRouteStance.Camp : StrategicRouteStance.RedZone;
            }
            else
            {
                nextStance = diff > 2.5 ? StrategicRouteStance.RedZone : StrategicRouteStance.Camp;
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

            foreach (var st in states)
            {
                if (string.IsNullOrEmpty(st.DefId)) continue;
                var feat = capabilityInspector.InspectEnterprise(
                    previewState, view, obs.SeatPlayerId, round, st.ItemId, st.DefId, st.Level, ActiveProfile, dispatchUnit);

                double trackScore = feat.RemainingTrackScore;
                double coopScale = ActiveTuning.EnterpriseCoopBonusScale;

                if (ctx.CardTracker != null && feat.IsSharedMarkerPool)
                {
                    ctx.CardTracker.OpponentEnterpriseActiveCounts.TryGetValue(st.DefId, out int oppActive);
                    if (oppActive >= 1)
                        trackScore += Math.Min(14.0, 6.0 + oppActive * 4.0) * coopScale;
                    else if (round >= 2)
                        trackScore -= 4.0 * coopScale;
                }
                if (ctx.CardTracker != null && ctx.CardTracker.SupplyEnterpriseSpecialFacilityCount > 0 && feat.HasBuildSpecial)
                {
                    trackScore += 5.0 * coopScale;
                }
                if (ctx.EntrepreneurPlan != null &&
                    ctx.EntrepreneurPlan.HasBlueprintStackPlan &&
                    feat.IsSharedMarkerPool)
                {
                    trackScore += 6.5;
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

            ctx.EnterpriseFocus = plan;
        }

        private double EstimateOperatorDispatchForRound(int estRound)
        {
            double baseRef = valueProfile?.GetEffectReferenceValue("operator.dispatch") ?? 15.0;
            double scoreFloor = valueProfile?.GetBaseUnitPrice(AssetValueKind.Score) ?? 12.0;
            double tf = GetOperatorDispatchTimeFactor(estRound, GamePhase.RoundStart);
            return Math.Max(scoreFloor, baseRef * tf);
        }

        internal static double GetOperatorDispatchTimeFactor(int round, GamePhase phase)
        {
            if (round <= 1) return 1.50;
            if (round == 2) return 1.40;
            if (round == 3) return 1.25;
            if (round == 4) return 1.10;
            if (round == 5) return 0.90;
            if (round == 6) return 0.70;
            if (round == 7) return 0.45;
            bool beforeCover = phase == GamePhase.RoundStart || phase == GamePhase.CharacterCover;
            return beforeCover ? 0.35 : 0.05;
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

            // 1. 扫描自己手牌/盖牌/弃牌中是否有高额度金券转化终结技（结构化识别，无卡名特判）
            bool hasHighGoldConvertCard = false;
            int finisherGoldTarget = 0;
            if (view.ItemZones?.Zones != null && view.ItemZones.Items != null)
            {
                var ownCardZones = new HashSet<string>(
                    view.ItemZones.Zones
                        .Where(z => z?.Zone != null &&
                                    z.Zone.OwnerPlayerId == self.PlayerId &&
                                    (z.Zone.LocalZoneId == "character_hand" ||
                                     z.Zone.LocalZoneId == "character_covered" ||
                                     z.Zone.LocalZoneId == "character_discard"))
                        .Select(z => z.Zone.ZoneId),
                    StringComparer.Ordinal);
                var checkedDefs = new HashSet<string>(StringComparer.Ordinal);
                foreach (var it in view.ItemZones.Items)
                {
                    if (it == null || !ownCardZones.Contains(it.ZoneId) || string.IsNullOrEmpty(it.DefinitionId))
                        continue;
                    if (!checkedDefs.Add(it.DefinitionId)) continue;

                    capabilityInspector.InspectCharacterDeckCapabilities(
                        previewState, view, self.PlayerId, round, ActiveProfile, it.DefinitionId,
                        out _, out bool isHighGold, out int gTarget, out _, out _);
                    if (isHighGold)
                    {
                        hasHighGoldConvertCard = true;
                        finisherGoldTarget = Math.Max(finisherGoldTarget, gTarget);
                    }
                }
            }

            // 2. 检测己方企业能力出口与预留资源
            var entStates = EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(view, self.PlayerId);
            bool hasGoldToScoreEnt = false;
            bool hasBasicToScoreEnt = false;
            bool hasPendingBuildMilestone = false;
            double dispatchUnit = EstimateOperatorDispatchForRound(round);

            foreach (var st in entStates)
            {
                if (string.IsNullOrEmpty(st.DefId)) continue;
                var feat = capabilityInspector.InspectEnterprise(
                    previewState, view, self.PlayerId, round, st.ItemId, st.DefId, st.Level, ActiveProfile, dispatchUnit);
                if (feat.HasGoldToScoreOutlet) hasGoldToScoreEnt = true;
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

            exp.HasGoldToScoreOutlet = hasHighGoldConvertCard || hasGoldToScoreEnt;
            exp.HasBasicToScoreOutlet = hasBasicToScoreEnt;
            if (hasHighGoldConvertCard) exp.GoldReserveTarget = Math.Max(25, finisherGoldTarget);
            else if (hasGoldToScoreEnt) exp.GoldReserveTarget = 25;
            else exp.GoldReserveTarget = 18;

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

            int ori = self.Resources?.Originium ?? 0;
            int shard = self.Resources?.OriginiumShard ?? 0;
            int iron = self.Resources?.Iron ?? 0;
            int gold = self.Resources?.GoldVoucher ?? 0;
            int basicBook = ori * 3 + shard * 3 + iron * 4;

            bool hasImprovedEndgameRatio = capabilityInspector.HasActiveEndgameScoringModifier(view, self.PlayerId);

            double pressure = 0.0;
            if (round >= 5)
            {
                double roundFactor = round == 5 ? 0.35 : round == 6 ? 0.60 : round == 7 ? 0.85 : 1.00;
                if (exp.HasGoldToScoreOutlet && gold < exp.GoldReserveTarget && basicBook >= 12)
                {
                    pressure = Math.Min(1.0, roundFactor + 0.25);
                }
                else if (basicBook >= 20 && !hasImprovedEndgameRatio)
                {
                    pressure = roundFactor * 0.75;
                }
                else if (round >= 7 && !hasImprovedEndgameRatio && (ori % 9 >= 3 || shard % 8 >= 3 || iron % 6 >= 2))
                {
                    pressure = Math.Max(pressure, 0.55);
                }
            }
            var tuningCons = ActiveTuning;
            exp.ExcessBasicLiquidationPressure = Math.Round(Math.Min(1.5, pressure * tuningCons.LiquidationPressureScale), 3);
            exp.ScoreConversionBoost = round >= 5
                ? Math.Round((2.5 + pressure * 5.5 + (exp.HasGoldToScoreOutlet && gold >= 25 ? 2.5 : 0.0)) * tuningCons.ScoreConversionScale, 2)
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

            if (feat.HasCarrierTokenEngine)
            {
                plan.HasPrestigeEngine = true;
                plan.HasPrestigeDiscount = feat.HasActiveTokenDiscount;
                plan.CurrentPrestigeCount = feat.CurrentCarrierTokenCount;
                plan.HoldPrestigeForDiscount = round <= 4 && !feat.HasActiveTokenDiscount && feat.CurrentCarrierTokenCount < 6;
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
                if (view.Map?.Influences != null)
                {
                    foreach (var inf in view.Map.Influences)
                    {
                        if (inf == null || inf.PlayerId != self.PlayerId) continue;
                        if (customItemIds.Contains(inf.InfluenceId)) deployedCustom++;
                        else if (!string.IsNullOrEmpty(self.CityLocationId) && string.Equals(inf.LocationId, self.CityLocationId, StringComparison.Ordinal))
                            standardAtCity++;
                    }
                }
                plan.HasGangRecycleLoop = customItemIds.Count > 0;
                plan.DeployedGangCount = deployedCustom;
                plan.NonGangAtCityCount = standardAtCity;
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
                        var fFeat = capabilityInspector.ClassifyFacility(previewState, view, self.PlayerId, round, bf.FacilityCardId, ActiveProfile, out _);
                        if (fFeat.HasFreeCityMove) freeMoveBuilt++;
                    }
                }
                plan.CoreTowerCount = freeMoveBuilt;
                plan.WaitForCoreTowersBeforeBlueprintBuild = round <= 2 && freeMoveBuilt < 2;
                plan.PreferUrbanizationRedBlueInBlueprint = true;
                plan.PreferResourceFacilitiesForStackBase = true;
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
            double scale = Math.Max(0.0, valueProfile?.Profile?.Ar1CharacterHoldThresholdScale ?? 1.0);
            var order = (view.CurrentRoundPlayerOrder != null && view.CurrentRoundPlayerOrder.Count > 0)
                ? view.CurrentRoundPlayerOrder
                : view.LaunchPlayerOrder;
            int selfIdx = order != null ? order.IndexOf(self.PlayerId) : -1;
            int playersAfterSelf = (order != null && selfIdx >= 0) ? Math.Max(0, order.Count - 1 - selfIdx) : 0;

            var plan = new CharacterTimingPlan
            {
                PlayersAfterSelfInRound = playersAfterSelf,
                BaseAr1HoldThreshold = (round >= 7 ? 6.0 : 8.0) * scale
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
                    plan.EnterpriseSpecialWaitBonus = (10.0 + playersAfterSelf * 1.5) * scale;
                    plan.Reason = "wait_first_enterprise_special";
                }
                else if (oneStepFromHighSpec)
                {
                    double sharedBoost = (ctx.CardTracker?.OpponentEnterpriseActiveCounts?.Values.Any(c => c > 0) == true) ? 2.0 : 0.0;
                    plan.EnterpriseSpecialWaitBonus = (5.0 + playersAfterSelf * 2.0 + sharedBoost) * scale;
                    plan.Reason = "wait_high_enterprise_special_upgrade";
                }
                else if (oneStepFromAnySpec)
                {
                    plan.EnterpriseSpecialWaitBonus = (3.0 + playersAfterSelf * 1.5) * scale;
                    plan.Reason = "wait_next_enterprise_special_upgrade";
                }
            }

            var cons = ctx.Consumption;
            if (cons != null && cons.GoldReserveTarget > 0 && (self.Resources?.GoldVoucher ?? 0) < cons.GoldReserveTarget)
            {
                plan.ConsumptionWaitBonus = (4.0 + playersAfterSelf * 0.5) * scale;
                if (string.IsNullOrEmpty(plan.Reason)) plan.Reason = "wait_consumption_gold";
            }

            ctx.CharacterTiming = plan;
        }

        private void EvaluateComboSynergyPlan(StrategicContext ctx, BotObservation obs, GameState previewState)
        {
            var view = obs?.View;
            var self = obs?.Self;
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
                    else if (loc == "character_hand" || loc == "character_discard" || loc == "character_covered")
                    {
                        deckZoneIds.Add(z.Zone.ZoneId);
                    }
                }
            }

            var inactiveEngineIds = new List<string>();
            var selfRemoveCardIds = new List<string>();

            if (view.ItemZones?.Items != null)
            {
                foreach (var it in view.ItemZones.Items)
                {
                    if (it == null || string.IsNullOrEmpty(it.DefinitionId)) continue;
                    string defId = it.DefinitionId;
                    bool inActive = activeZoneIds.Contains(it.ZoneId);
                    bool inDeck = deckZoneIds.Contains(it.ZoneId);
                    if (!inActive && !inDeck) continue;

                    capabilityInspector.InspectCharacterDeckCapabilities(
                        previewState, view, self.PlayerId, round, ActiveProfile, defId,
                        out _, out _, out _, out bool isSelfRem, out double remTriggerBonus);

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

            if (plan.HasInactiveRemoveOwnEngineInDeck && plan.SelfRemoveSourceCount >= 1 && round <= 6)
            {
                foreach (string engId in inactiveEngineIds)
                {
                    ctx.RolePreferences.TryGetValue(engId, out double prev);
                    ctx.RolePreferences[engId] = prev + 6.0;
                }
                if (!ctx.SynergyTags.Contains("synergy:remove_own_engine"))
                    ctx.SynergyTags.Add("synergy:remove_own_engine");
                plan.Summary = "prioritize_activate_remove_engine";
            }
            if (plan.HasActiveRemoveOwnEngine && selfRemoveCardIds.Count > 0)
            {
                foreach (string srcId in selfRemoveCardIds)
                {
                    ctx.RolePreferences.TryGetValue(srcId, out double prev);
                    ctx.RolePreferences[srcId] = prev + Math.Min(6.0, plan.RemoveOwnTriggerBonusPerUse);
                }
                if (!ctx.SynergyTags.Contains("synergy:remove_own_active"))
                    ctx.SynergyTags.Add("synergy:remove_own_active");
                plan.Summary = $"active_remove_bonus={plan.RemoveOwnTriggerBonusPerUse:F1}";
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
            double scoreFloor = ActiveProfile.GetBaseUnitPrice(AssetValueKind.Score);
            plan.OperatorDispatchUsesFactor = timeFactor;
            plan.OperatorDispatchExpectedValue = Math.Max(scoreFloor, baseDispatchRef * timeFactor * dilution);

            ctx.ComboSynergy = plan;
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
                        var feat = capabilityInspector.ClassifyFacility(previewState, view, self.PlayerId, round, it.DefinitionId, ActiveProfile, out var fDef);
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
                    if (loc == "character_hand") ownHandZones.Add(z.Zone.ZoneId);
                    else if (loc == "character_discard") ownDiscardZones.Add(z.Zone.ZoneId);
                    else if (loc == "character_covered") ownCoveredZones.Add(z.Zone.ZoneId);
                    else if (tpl == "core.zone.character_persistent") ownPersistZones.Add(z.Zone.ZoneId);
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
                    var feat = capabilityInspector.ClassifyFacility(previewState, view, self.PlayerId, round, f.FacilityCardId, ActiveProfile, out _);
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
            double bestVal = 5.0;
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

            // 以当前基础边际行动值为基准，再检查己方已激活的可重复特殊行动（排除 1 换 1 主行动外壳）
            ctx.OverflowAction = new OverflowActionPlan
            {
                MarginalActionValue = Math.Max(5.0, Math.Min(22.0, bestVal)),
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
                    if (isUpgrade)
                    {
                        double baseUpg = ActiveProfile.EvaluateDelta(new AssetDelta { EnterpriseUpgradeCount = 1 }, round, false).TotalValue;
                        double prog = entFacValuation.EvaluateBestEnterpriseUpgradeProgressionDelta(
                            previewState, view, self.PlayerId, entStates, ActiveProfile, 1);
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
                            EffectSpecValuationAnalyzer.MergeSummary(combined, specAnalyzer.AnalyzeSpecs(costSpecs, view, self.PlayerId, round, ActiveProfile, defaultAsCost: true, effectRegistry: effectRegistry, previewState: previewState));
                        if (bodySpecs != null && bodySpecs.Count > 0)
                            EffectSpecValuationAnalyzer.MergeSummary(combined, specAnalyzer.AnalyzeSpecs(bodySpecs, view, self.PlayerId, round, ActiveProfile, effectRegistry: effectRegistry, previewState: previewState));
                        if (afterSpecs != null && afterSpecs.Count > 0)
                            EffectSpecValuationAnalyzer.MergeSummary(combined, specAnalyzer.AnalyzeSpecs(afterSpecs, view, self.PlayerId, round, ActiveProfile, effectRegistry: effectRegistry, previewState: previewState));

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
                                previewState, view, self.PlayerId, entStates, ActiveProfile, combined.SelfDelta.EnterpriseUpgradeCount);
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

                ctx.OverflowAction.MarginalActionValue = Math.Max(5.0, Math.Min(22.0, bestVal));
                ctx.OverflowAction.BestOverflowPurpose = bestPurpose;
            }
        }
    }
}
